using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using SMBLibrary;
using SMBLibrary.Client;

namespace XFiles.Network
{
    /// <summary>
    /// Read-only, seekable Stream backed by an SMB file handle with a read-ahead
    /// buffer. Small sequential reads and nearby seeks (e.g. MKV/MP4 header &amp; cue
    /// parsing by Media Foundation) are served from RAM without hitting the SMB
    /// session gate on every tiny read. CloseFile runs off-thread on Dispose so
    /// UI-thread Stop() calls never stall on network I/O.
    /// </summary>
    public class SmbReadStream : Stream
    {
        public const int DefaultReadAheadSize = 256 * 1024;

        private readonly Func<long, int, byte[]> _readChunk;
        private readonly Action _closeHandle;
        private readonly int _maxReadSize;
        private readonly int _readAheadSize;

        private byte[] _buf;
        private long _bufStart;
        private int _bufLen;
        private long _position;
        private int _disposed;

        public SmbReadStream(SmbSession session, ISMBFileStore store, object handle, long length)
            : this(
                readChunk: (pos, size) => ReadFromStore(session, store, handle, pos, size),
                closeHandle: () => CloseInStore(session, store, handle),
                length: length,
                maxReadSize: store != null ? (int)Math.Min(int.MaxValue, store.MaxReadSize) : 65536)
        {
        }

        internal SmbReadStream(Func<long, int, byte[]> readChunk, Action closeHandle, long length, int maxReadSize)
        {
            _readChunk = readChunk ?? throw new ArgumentNullException(nameof(readChunk));
            _closeHandle = closeHandle;
            Length = Math.Max(0, length);
            _maxReadSize = Math.Max(1, maxReadSize);
            _readAheadSize = Math.Min(DefaultReadAheadSize, _maxReadSize);
        }

        private static byte[] ReadFromStore(SmbSession session, ISMBFileStore store, object handle, long position, int count)
        {
            byte[] data = null;
            NTStatus status = session.WithStoreLock(() =>
                store.ReadFile(out data, handle, position, count));
            if (status == NTStatus.STATUS_END_OF_FILE) return Array.Empty<byte>();
            if (status != NTStatus.STATUS_SUCCESS)
                throw SmbSession.ExceptionFromStatus(status, "read file");
            return data ?? Array.Empty<byte>();
        }

        private static void CloseInStore(SmbSession session, ISMBFileStore store, object handle)
        {
            try
            {
                session.TryWithStoreLock(3000, () => store.CloseFile(handle));
            }
            catch
            {
                // Best-effort handle release; pooled session survives regardless.
            }
        }

        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override bool CanTimeout => false;
        public override long Length { get; }
        public override long Position
        {
            get => _position;
            set
            {
                if (value < 0) throw new ArgumentOutOfRangeException(nameof(value));
                _position = value;
            }
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (buffer == null) throw new ArgumentNullException(nameof(buffer));
            if (offset < 0 || count < 0 || offset + count > buffer.Length)
                throw new ArgumentOutOfRangeException(nameof(count));
            if (Volatile.Read(ref _disposed) != 0) throw new ObjectDisposedException(nameof(SmbReadStream));
            if (count == 0 || _position >= Length) return 0;

            // Fast path: serve directly from the read-ahead buffer if the current
            // position falls inside [_bufStart, _bufStart + _bufLen).
            if (_buf != null && _position >= _bufStart && _position < _bufStart + _bufLen)
            {
                int bufOffset = (int)(_position - _bufStart);
                int available = _bufLen - bufOffset;
                int toCopy = Math.Min(count, available);
                Array.Copy(_buf, bufOffset, buffer, offset, toCopy);
                _position += toCopy;
                return toCopy;
            }

            long remaining = Length - _position;
            if (remaining <= 0) return 0;

            // Large bulk reads (bigger than our read-ahead window) bypass the cache
            // to avoid an extra copy.
            if (count >= _readAheadSize)
            {
                int directSize = (int)Math.Min(Math.Min(count, remaining), _maxReadSize);
                if (directSize <= 0) return 0;
                byte[] direct = _readChunk(_position, directSize);
                if (direct == null || direct.Length == 0) return 0;
                int copied = Math.Min(direct.Length, count);
                Array.Copy(direct, 0, buffer, offset, copied);
                _position += copied;
                return copied;
            }

            // Fill the read-ahead buffer from the current position so subsequent small
            // reads (e.g. MKV EBML headers, ID3 tags) are instant RAM hits.
            int fetchSize = (int)Math.Min(remaining, _readAheadSize);
            if (fetchSize <= 0) return 0;

            byte[] fetched = _readChunk(_position, fetchSize);
            if (fetched == null || fetched.Length == 0)
            {
                _buf = null;
                _bufLen = 0;
                return 0;
            }

            _buf = fetched;
            _bufStart = _position;
            _bufLen = fetched.Length;

            int n = Math.Min(count, _bufLen);
            Array.Copy(_buf, 0, buffer, offset, n);
            _position += n;
            return n;
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            long target;
            switch (origin)
            {
                case SeekOrigin.Begin: target = offset; break;
                case SeekOrigin.Current: target = _position + offset; break;
                case SeekOrigin.End: target = Length + offset; break;
                default: throw new ArgumentOutOfRangeException(nameof(origin));
            }
            if (target < 0) throw new IOException("Seek before start of stream.");
            _position = target;
            return _position;
        }

        public override void Flush() { }

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            _buf = null;
            _bufLen = 0;
            if (disposing && _closeHandle != null)
            {
                // Offload SMB CloseFile so UI-thread Stop()/Dispose() never waits on the
                // SMB session gate.
                var close = _closeHandle;
                Task.Run(close);
            }
            base.Dispose(disposing);
        }
    }
}
