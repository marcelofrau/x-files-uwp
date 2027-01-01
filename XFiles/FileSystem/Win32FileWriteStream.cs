using System;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace XFiles.FileSystem
{
    /// <summary>
    /// System.IO.Stream backed by Win32 P/Invoke (NativeFs + WriteFile).
    /// Required because System.IO.FileStream doesn't work in UWP sandbox on Xbox.
    /// Supports Write + Seek (needed for SharpCompress archive output).
    /// Owns a SafeFileHandle so native handles cannot leak if Dispose is missed.
    /// </summary>
    internal class Win32FileWriteStream : Stream
    {
        private readonly SafeFileHandle _handle;
        private long _position;
        private bool _disposed;

        private const uint GENERIC_WRITE = 0x40000000;
        private const uint FILE_SHARE_READ = 0x00000001;
        private const uint CREATE_ALWAYS = 2;
        private const uint FILE_ATTRIBUTE_NORMAL = 0x80;

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool WriteFile(
            SafeFileHandle hFile, IntPtr lpBuffer, uint nNumberOfBytesToWrite,
            out uint lpNumberOfBytesWritten, IntPtr lpOverlapped);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetFilePointerEx(
            SafeFileHandle hFile, long lDistanceToMove, out long lpNewFilePointer, uint dwMoveMethod);

        private const uint FILE_BEGIN = 0;
        private const uint FILE_CURRENT = 1;
        private const uint FILE_END = 2;

        public static Win32FileWriteStream Create(string filePath)
        {
            return Create(filePath, out int _);
        }

        public static Win32FileWriteStream Create(string filePath, out int win32Error)
        {
            // NativeFs picks the working backend for the volume (see NativeFs).
            IntPtr hFile = NativeFs.OpenFile(
                filePath, GENERIC_WRITE,
                FILE_SHARE_READ,
                CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL,
                out FsBackend backend, out win32Error);

            if (hFile == (IntPtr)(-1))
            {
                Log.Warn("Win32FileWriteStream.Create: cannot open {Path} for write, Win32 error={Error}", filePath, win32Error);
                return null;
            }

            var safeHandle = new SafeFileHandle(hFile, ownsHandle: true);
            Log.Verb("Win32FileWriteStream.Create: {Path} via {Backend}", filePath, NativeFs.BackendName(backend));

            win32Error = 0;
            return new Win32FileWriteStream(safeHandle);
        }

        private Win32FileWriteStream(SafeFileHandle handle)
        {
            _handle = handle;
            _position = 0;
        }

        public override bool CanWrite => !_disposed;
        public override bool CanSeek => !_disposed;
        public override bool CanRead => false;
        public override long Length => throw new NotSupportedException("Length not supported for write-only stream");

        public override long Position
        {
            get => _position;
            set => Seek(value, SeekOrigin.Begin);
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(Win32FileWriteStream));
            if (buffer == null) throw new ArgumentNullException(nameof(buffer));
            if (offset < 0) throw new ArgumentOutOfRangeException(nameof(offset));
            if (count < 0) throw new ArgumentOutOfRangeException(nameof(count));
            if (buffer.Length - offset < count) throw new ArgumentException("Offset and length exceed buffer bounds.");
            if (count == 0) return;

            GCHandle pin = GCHandle.Alloc(buffer, GCHandleType.Pinned);
            try
            {
                int writtenTotal = 0;
                while (writtenTotal < count)
                {
                    int remaining = count - writtenTotal;
                    IntPtr ptr = Marshal.UnsafeAddrOfPinnedArrayElement(buffer, offset + writtenTotal);
                    uint bytesWritten;
                    bool ok = WriteFile(_handle, ptr, (uint)remaining, out bytesWritten, IntPtr.Zero);

                    if (!ok)
                    {
                        int err = Marshal.GetLastWin32Error();
                        Log.Err("Win32FileWriteStream.Write: WriteFile failed, {Count} bytes pending, Win32 error={Error}", null, remaining, err);
                        throw new IOException($"WriteFile failed, Win32 error={err}");
                    }

                    if (bytesWritten == 0)
                        throw new IOException("WriteFile wrote 0 bytes");

                    writtenTotal += (int)bytesWritten;
                }

                _position += count;
            }
            finally
            {
                pin.Free();
            }
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(Win32FileWriteStream));

            uint method;
            switch (origin)
            {
                case SeekOrigin.Begin: method = FILE_BEGIN; break;
                case SeekOrigin.Current: method = FILE_CURRENT; break;
                case SeekOrigin.End: method = FILE_END; break;
                default: throw new ArgumentException("Invalid SeekOrigin");
            }

            long newPos;
            if (!SetFilePointerEx(_handle, offset, out newPos, method))
                throw new IOException("SetFilePointerEx failed");

            _position = newPos;
            return _position;
        }

        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (!_disposed)
            {
                if (disposing)
                    _handle?.Dispose();
                _disposed = true;
            }
            base.Dispose(disposing);
        }
    }
}
