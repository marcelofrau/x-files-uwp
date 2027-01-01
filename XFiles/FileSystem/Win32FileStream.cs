using System;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace XFiles.FileSystem
{
    /// <summary>
    /// System.IO.Stream backed by Win32 P/Invoke (NativeFs + ReadFile).
    /// Required because System.IO.FileStream doesn't work in UWP sandbox on Xbox.
    /// Supports Read + Seek (needed by SharpCompress). Write not implemented.
    /// Owns a SafeFileHandle so native handles cannot leak if Dispose is missed.
    /// </summary>
    internal class Win32FileStream : Stream
    {
        private readonly SafeFileHandle _handle;
        private long _position;
        private readonly long _length;
        private bool _disposed;

        private const uint GENERIC_READ = 0x80000000;
        private const uint FILE_SHARE_READ = 0x00000001;
        private const uint FILE_SHARE_WRITE = 0x00000002;
        private const uint FILE_SHARE_DELETE = 0x00000004;
        private const uint OPEN_EXISTING = 3;
        private const uint FILE_ATTRIBUTE_NORMAL = 0x80;
        private const uint FILE_FLAG_SEQUENTIAL_SCAN = 0x08000000;

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool ReadFile(
            SafeFileHandle hFile, IntPtr lpBuffer, uint nNumberOfBytesToRead,
            out uint lpNumberOfBytesRead, IntPtr lpOverlapped);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetFileSizeEx(SafeFileHandle hFile, out long lpFileSize);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetFilePointerEx(
            SafeFileHandle hFile, long lDistanceToMove, out long lpNewFilePointer, uint dwMoveMethod);

        private const uint FILE_BEGIN = 0;
        private const uint FILE_CURRENT = 1;
        private const uint FILE_END = 2;

        public static Win32FileStream OpenRead(string filePath)
        {
            return OpenRead(filePath, out int _);
        }

        public static Win32FileStream OpenRead(string filePath, out int win32Error)
        {
            // NativeFs picks the working backend for the volume: *FromApp first,
            // then plain kernel32 (full-trust token), then Windows.Storage.
            IntPtr hFile = NativeFs.OpenFile(
                filePath, GENERIC_READ,
                FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
                OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL | FILE_FLAG_SEQUENTIAL_SCAN,
                out FsBackend backend, out win32Error);

            if (hFile == (IntPtr)(-1))
            {
                Log.Warn("Win32FileStream.OpenRead: cannot open {Path} for read, Win32 error={Error}", filePath, win32Error);
                return null;
            }

            var safeHandle = new SafeFileHandle(hFile, ownsHandle: true);
            Log.Verb("Win32FileStream.OpenRead: {Path} via {Backend}", filePath, NativeFs.BackendName(backend));

            long length;
            if (!GetFileSizeEx(safeHandle, out length))
            {
                win32Error = Marshal.GetLastWin32Error();
                Log.Warn("Win32FileStream.OpenRead: GetFileSizeEx failed for {Path}, Win32 error={Error}", filePath, win32Error);
                safeHandle.Dispose();
                return null;
            }

            win32Error = 0;
            return new Win32FileStream(safeHandle, length);
        }

        private Win32FileStream(SafeFileHandle handle, long length)
        {
            _handle = handle;
            _length = length;
            _position = 0;
        }

        public override bool CanRead => !_disposed;
        public override bool CanSeek => !_disposed;
        public override bool CanWrite => false;
        public override long Length => _length;
        public override long Position
        {
            get => _position;
            set => Seek(value, SeekOrigin.Begin);
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(Win32FileStream));
            if (buffer == null) throw new ArgumentNullException(nameof(buffer));
            if (offset < 0) throw new ArgumentOutOfRangeException(nameof(offset));
            if (count < 0) throw new ArgumentOutOfRangeException(nameof(count));
            if (buffer.Length - offset < count) throw new ArgumentException("Offset and length exceed buffer bounds.");
            if (count == 0) return 0;

            GCHandle pin = GCHandle.Alloc(buffer, GCHandleType.Pinned);
            try
            {
                IntPtr ptr = Marshal.UnsafeAddrOfPinnedArrayElement(buffer, offset);
                uint bytesRead;
                bool ok = ReadFile(_handle, ptr, (uint)count, out bytesRead, IntPtr.Zero);

                if (!ok)
                {
                    int err = Marshal.GetLastWin32Error();
                    Log.Err("Win32FileStream.Read: ReadFile failed, Win32 error={Error}", null, err);
                    throw new IOException($"ReadFile failed, Win32 error={err}");
                }

                if (bytesRead == 0)
                    return 0;

                _position += bytesRead;
                return (int)bytesRead;
            }
            finally
            {
                pin.Free();
            }
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(Win32FileStream));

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
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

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
