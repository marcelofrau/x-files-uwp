using System;
using System.IO;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;
using Windows.Foundation;
using Windows.Storage.Streams;

namespace XFiles.Network
{
    /// <summary>
    /// A seekable <see cref="IRandomAccessStream"/> over a remote (SMB/SFTP/WebDAV)
    /// stream. Every read pulls on demand from the server (backed by SmbReadStream's
    /// read-ahead buffer) — no full download. The underlying stream is disposed with
    /// this stream (the SMB session itself stays pooled).
    /// </summary>
    public sealed class RemoteStream : IRandomAccessStream, IDisposable
    {
        private readonly Stream _underlying;
        private readonly object _gate = new object();
        private readonly Func<Stream> _reopener;
        private readonly ulong _length;
        private volatile bool _disposed;

        public RemoteStream(Stream underlying)
            : this(underlying, null)
        {
        }

        /// <summary>
        /// Creates a stream that can also be cloned. The media pipeline (video
        /// especially) clones the source stream to probe properties (duration,
        /// thumbnails) while playback uses the original; without a reopen factory
        /// the clone would share state and corrupt the read position.
        /// <paramref name="reopener"/> must return a fresh, independent stream over
        /// the same remote file at position 0. It runs on a background media thread,
        /// never the UI thread.
        /// </summary>
        public RemoteStream(Stream underlying, Func<Stream> reopener)
        {
            _underlying = underlying ?? throw new ArgumentNullException(nameof(underlying));
            _reopener = reopener;
            _length = (ulong)Math.Max(0L, underlying.Length);
        }

        public bool CanRead => true;

        public bool CanWrite => false;

        public ulong Size
        {
            get
            {
                ThrowIfDisposed();
                return _length;
            }
            set
            {
                throw new NotSupportedException("RemoteStream is read-only.");
            }
        }

        public ulong Position
        {
            get
            {
                ThrowIfDisposed();
                lock (_gate)
                {
                    return (ulong)_underlying.Position;
                }
            }
        }

        public void Seek(ulong position)
        {
            ThrowIfDisposed();
            lock (_gate)
            {
                _underlying.Seek((long)position, SeekOrigin.Begin);
            }
        }

        public IInputStream GetInputStreamAt(ulong position)
        {
            Seek(position);
            return this;
        }

        public IOutputStream GetOutputStreamAt(ulong position)
        {
            throw new NotSupportedException("RemoteStream is read-only.");
        }

        public IRandomAccessStream CloneStream()
        {
            ThrowIfDisposed();
            if (_reopener == null)
                throw new NotSupportedException("RemoteStream cannot be cloned without a reopen factory.");
            Stream clone = _reopener();
            if (clone == null)
            {
                Log.Warn("RemoteStream.CloneStream: reopener returned null");
                throw new NotSupportedException("RemoteStream clone failed to reopen the remote file.");
            }
            return new RemoteStream(clone, _reopener);
        }

        public IAsyncOperationWithProgress<IBuffer, uint> ReadAsync(
            IBuffer buffer, uint count, InputStreamOptions options)
        {
            ThrowIfDisposed();
            return new ReadOperation(this, buffer, count, options);
        }

        /// <summary>
        /// Thread-safe WinRT IAsyncOperationWithProgress implementation for ReadAsync.
        /// Properly synchronizes Completed handler registration vs completion so fast
        /// LAN reads that finish before Media Foundation attaches Completed still
        /// deliver the callback (preventing permanent IMFByteStream hangs), writes
        /// directly into the caller's IBuffer per WinRT contract, and honors
        /// InputStreamOptions.Partial and Cancel().
        /// </summary>
        private sealed class ReadOperation : IAsyncOperationWithProgress<IBuffer, uint>
        {
            private static int _nextId;

            private readonly RemoteStream _owner;
            private readonly IBuffer _callerBuffer;
            private readonly uint _count;
            private readonly InputStreamOptions _options;
            private readonly object _sync = new object();
            private readonly TaskCompletionSource<IBuffer> _tcs =
                new TaskCompletionSource<IBuffer>(TaskCreationOptions.RunContinuationsAsynchronously);

            private AsyncStatus _status = AsyncStatus.Started;
            private IBuffer _result;
            private Exception _error;
            private AsyncOperationWithProgressCompletedHandler<IBuffer, uint> _completedHandler;
            private AsyncOperationProgressHandler<IBuffer, uint> _progressHandler;
            private bool _completedInvoked;
            private volatile bool _cancelRequested;

            public ReadOperation(RemoteStream owner, IBuffer callerBuffer, uint count, InputStreamOptions options)
            {
                _owner = owner;
                _callerBuffer = callerBuffer;
                _count = count;
                _options = options;
                Id = (uint)Interlocked.Increment(ref _nextId);
                Task.Run(Run);
            }

            public uint Id { get; }

            public AsyncStatus Status
            {
                get { lock (_sync) return _status; }
            }

            public Exception ErrorCode
            {
                get { lock (_sync) return _error; }
            }

            public void Cancel()
            {
                _cancelRequested = true;
            }

            public void Close() { }

            public IBuffer GetResults()
            {
                lock (_sync)
                {
                    if (_status != AsyncStatus.Started)
                    {
                        if (_status == AsyncStatus.Error && _error != null)
                            throw _error;
                        if (_status == AsyncStatus.Canceled)
                            throw new OperationCanceledException();
                        return _result;
                    }
                }
                return _tcs.Task.GetAwaiter().GetResult();
            }

            public AsyncOperationWithProgressCompletedHandler<IBuffer, uint> Completed
            {
                get { lock (_sync) return _completedHandler; }
                set
                {
                    bool fireNow = false;
                    AsyncStatus statusSnapshot = AsyncStatus.Started;
                    lock (_sync)
                    {
                        _completedHandler = value;
                        if (_status != AsyncStatus.Started && !_completedInvoked && value != null)
                        {
                            _completedInvoked = true;
                            fireNow = true;
                            statusSnapshot = _status;
                        }
                    }

                    if (fireNow)
                    {
                        // Dispatch off the caller's stack to avoid re-entrancy inside
                        // Media Foundation's IMFByteStream critical section.
                        Task.Run(() =>
                        {
                            try { value(this, statusSnapshot); }
                            catch (Exception ex) { Log.Dbg("RemoteStream.ReadOperation: Completed handler threw: {Error}", ex.Message); }
                        });
                    }
                }
            }

            public AsyncOperationProgressHandler<IBuffer, uint> Progress
            {
                get { lock (_sync) return _progressHandler; }
                set { lock (_sync) _progressHandler = value; }
            }

            private void Run()
            {
                try
                {
                    if (_cancelRequested)
                    {
                        Finish(AsyncStatus.Canceled, null, null);
                        return;
                    }

                    uint capacity = _callerBuffer != null ? _callerBuffer.Capacity : _count;
                    int toRead = (int)Math.Min(_count, capacity);
                    if (toRead <= 0)
                    {
                        IBuffer empty = _callerBuffer ?? Array.Empty<byte>().AsBuffer();
                        empty.Length = 0;
                        Finish(AsyncStatus.Completed, empty, null);
                        return;
                    }

                    byte[] tmp = new byte[toRead];
                    int total = 0;
                    bool allowPartial = (_options & InputStreamOptions.Partial) != 0;

                    lock (_owner._gate)
                    {
                        if (_owner._disposed)
                        {
                            Finish(AsyncStatus.Canceled, null, null);
                            return;
                        }

                        while (total < toRead)
                        {
                            if (_cancelRequested || _owner._disposed)
                            {
                                Finish(AsyncStatus.Canceled, null, null);
                                return;
                            }

                            int read = _owner._underlying.Read(tmp, total, toRead - total);
                            if (read <= 0) break;
                            total += read;

                            if (allowPartial) break;
                        }
                    }

                    IBuffer result;
                    if (_callerBuffer != null)
                    {
                        if (total > 0)
                            tmp.CopyTo(0, _callerBuffer, 0, total);
                        _callerBuffer.Length = (uint)total;
                        result = _callerBuffer;
                    }
                    else
                    {
                        result = total == 0 ? Array.Empty<byte>().AsBuffer() : tmp.AsBuffer(0, total);
                    }

                    var progress = Progress;
                    if (progress != null && total > 0)
                    {
                        try { progress(this, (uint)total); } catch { }
                    }

                    Finish(AsyncStatus.Completed, result, null);
                }
                catch (ObjectDisposedException)
                {
                    Finish(AsyncStatus.Canceled, null, null);
                }
                catch (Exception ex)
                {
                    Log.Warn("RemoteStream.ReadOperation failed: {Error}", ex.Message);
                    Finish(AsyncStatus.Error, null, ex);
                }
            }

            private void Finish(AsyncStatus finalStatus, IBuffer result, Exception error)
            {
                AsyncOperationWithProgressCompletedHandler<IBuffer, uint> handler = null;
                lock (_sync)
                {
                    if (_status != AsyncStatus.Started) return;
                    _status = finalStatus;
                    _result = result;
                    _error = error;
                    if (_completedHandler != null && !_completedInvoked)
                    {
                        _completedInvoked = true;
                        handler = _completedHandler;
                    }
                }

                if (finalStatus == AsyncStatus.Completed)
                    _tcs.TrySetResult(result);
                else if (finalStatus == AsyncStatus.Canceled)
                    _tcs.TrySetCanceled();
                else
                    _tcs.TrySetException(error ?? new IOException("RemoteStream read failed."));

                if (handler != null)
                {
                    try { handler(this, finalStatus); }
                    catch (Exception ex) { Log.Dbg("RemoteStream.ReadOperation: Completed handler threw: {Error}", ex.Message); }
                }
            }
        }

        public IAsyncOperation<bool> FlushAsync()
        {
            throw new NotSupportedException("RemoteStream is read-only.");
        }

        public IAsyncOperationWithProgress<uint, uint> WriteAsync(IBuffer buffer)
        {
            throw new NotSupportedException("RemoteStream is read-only.");
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            // Dispose off the caller thread (which may be the UI thread) so SMB
            // CloseFile never blocks XAML input/layout.
            Task.Run(() =>
            {
                lock (_gate)
                {
                    try
                    {
                        _underlying.Dispose();
                    }
                    catch
                    {
                        // The SMB handle release is best-effort; the pooled session
                        // survives regardless.
                    }
                }
            });
        }

        private void ThrowIfDisposed()
        {
            if (_disposed) throw new ObjectDisposedException(nameof(RemoteStream));
        }
    }
}
