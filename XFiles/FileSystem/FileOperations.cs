using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using SharpCompress.Archives;
using SharpCompress.Common;
using SharpCompress.Readers;

namespace XFiles.FileSystem
{
    /// <summary>
    /// File operations using Win32 *FromApp P/Invoke variants.
    /// System.IO.File.* works with broadFileSystemAccess in UWP.
    /// Inside archives, only Extract is supported (via SharpCompress).
    /// </summary>
    public static partial class FileOperations
    {
        #region P/Invoke

        [DllImport("api-ms-win-core-file-fromapp-l1-1-0.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool CopyFileFromAppW(string lpExistingFileName, string lpNewFileName, bool bFailIfExists);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool CopyFileW(string lpExistingFileName, string lpNewFileName, bool bFailIfExists);

        [DllImport("api-ms-win-core-file-fromapp-l1-1-0.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool MoveFileFromAppW(string lpExistingFileName, string lpNewFileName);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool MoveFileW(string lpExistingFileName, string lpNewFileName);

        [DllImport("api-ms-win-core-file-fromapp-l1-1-0.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool DeleteFileFromAppW(string lpFileName);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool DeleteFileW(string lpFileName);

        [DllImport("api-ms-win-core-file-fromapp-l1-1-0.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool RemoveDirectoryFromAppW(string lpPathName);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool RemoveDirectoryW(string lpPathName);

        [DllImport("api-ms-win-core-file-fromapp-l1-1-0.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool CreateDirectoryFromAppW(string lpPathName, IntPtr lpSecurityAttributes);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool CreateDirectoryW(string lpPathName, IntPtr lpSecurityAttributes);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool GetDiskFreeSpaceExW(
            string lpDirectoryName,
            out ulong lpFreeBytesAvailableToCaller,
            out ulong lpTotalNumberOfBytes,
            out ulong lpTotalNumberOfFreeBytes);

        [DllImport("api-ms-win-core-file-l1-1-0.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
        private static extern bool GetFileAttributesExFromAppW(string lpFileName, int fInfoLevelId, out WIN32_FILE_ATTRIBUTE_DATA lpFileInformation);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
        private static extern bool GetFileAttributesExW(string lpFileName, int fInfoLevelId, out WIN32_FILE_ATTRIBUTE_DATA lpFileInformation);

        [StructLayout(LayoutKind.Sequential)]
        private struct WIN32_FILE_ATTRIBUTE_DATA
        {
            public uint dwFileAttributes;
            public System.Runtime.InteropServices.ComTypes.FILETIME ftCreationTime;
            public System.Runtime.InteropServices.ComTypes.FILETIME ftLastAccessTime;
            public System.Runtime.InteropServices.ComTypes.FILETIME ftLastWriteTime;
            public uint nFileSizeHigh;
            public uint nFileSizeLow;
        }

        private const uint INVALID_FILE_ATTRIBUTES = 0xFFFFFFFF;

        [DllImport("api-ms-win-core-file-fromapp-l1-1-0.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr FindFirstFileExFromAppW(
            string lpFileName,
            int fInfoLevelId,
            out WIN32_FIND_DATA lpFindFileData,
            int fSearchOp,
            IntPtr lpSearchFilter,
            uint dwAdditionalFlags);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr FindFirstFileExW(
            string lpFileName,
            int fInfoLevelId,
            out WIN32_FIND_DATA lpFindFileData,
            int fSearchOp,
            IntPtr lpSearchFilter,
            uint dwAdditionalFlags);

        private static bool MoveFileCompat(string src, string dst) => MoveFileFromAppW(src, dst) || MoveFileW(src, dst);
        private static bool DeleteFileCompat(string path)
        {
            if (DeleteFileFromAppW(path) || DeleteFileW(path)) return true;
            if (Marshal.GetLastWin32Error() == 5) // ERROR_ACCESS_DENIED — may be FILE_ATTRIBUTE_READONLY
            {
                const uint FILE_ATTRIBUTE_NORMAL = 0x80;
                if (SetFileAttributesFromAppW(path, FILE_ATTRIBUTE_NORMAL) || SetFileAttributesW(path, FILE_ATTRIBUTE_NORMAL))
                    return DeleteFileFromAppW(path) || DeleteFileW(path);
            }
            return false;
        }
        private static bool RemoveDirectoryCompat(string path) => RemoveDirectoryFromAppW(path) || RemoveDirectoryW(path);
        private static bool CreateDirectoryCompat(string path) => CreateDirectoryFromAppW(path, IntPtr.Zero) || CreateDirectoryW(path, IntPtr.Zero);

        /// <summary>
        /// Ensures <paramref name="dirPath"/> and all missing ancestor directories exist.
        /// Win32 CreateDirectory only creates a single level, so nested archive entries
        /// without explicit parent directory entries require walking ancestors top-down.
        /// </summary>
        private static bool EnsureDirectoryTreeCompat(string dirPath)
        {
            if (string.IsNullOrWhiteSpace(dirPath)) return false;
            if (CheckPathType(dirPath) == "directory") return true;

            var toCreate = new Stack<string>();
            string current = dirPath.TrimEnd('\\', '/');
            while (!string.IsNullOrEmpty(current))
            {
                string type = CheckPathType(current);
                if (type == "directory") break;
                if (type == "file") return false;

                toCreate.Push(current);
                string parent = Path.GetDirectoryName(current);
                if (string.IsNullOrEmpty(parent) || string.Equals(parent, current, StringComparison.OrdinalIgnoreCase))
                    break;
                current = parent.TrimEnd('\\', '/');
            }

            while (toCreate.Count > 0)
            {
                string next = toCreate.Pop();
                if (!CreateDirectoryCompat(next) && CheckPathType(next) != "directory")
                    return false;
            }
            return true;
        }
        private static bool GetFileAttributesExCompat(string path, out WIN32_FILE_ATTRIBUTE_DATA attr)
            => GetFileAttributesExFromAppW(path, 0, out attr) || GetFileAttributesExW(path, 0, out attr);
        private static IntPtr FindFirstCompat(string pattern, out WIN32_FIND_DATA findData)
        {
            IntPtr h = FindFirstFileExFromAppW(pattern, 0, out findData, 0, IntPtr.Zero, 0);
            if (h == new IntPtr(-1))
                h = FindFirstFileExW(pattern, 0, out findData, 0, IntPtr.Zero, 0);
            return h;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool FindNextFileW(IntPtr hFindFile, out WIN32_FIND_DATA lpFindFileData);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool FindClose(IntPtr hFindFile);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WIN32_FIND_DATA
        {
            public uint dwFileAttributes;
            public System.Runtime.InteropServices.ComTypes.FILETIME ftCreationTime;
            public System.Runtime.InteropServices.ComTypes.FILETIME ftLastAccessTime;
            public System.Runtime.InteropServices.ComTypes.FILETIME ftLastWriteTime;
            public uint nFileSizeHigh;
            public uint nFileSizeLow;
            public uint dwReserved0;
            public uint dwReserved1;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
            public string cFileName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 14)]
            public string cAlternateFileName;
        }

        private static List<string> EnumerateFilesRecursive(string rootDir)
        {
            var files = new List<string>();
            var stack = new Stack<string>();
            stack.Push(rootDir);

            while (stack.Count > 0)
            {
                string dir = stack.Pop();
                try
                {
                    IntPtr hFind = FindFirstCompat(dir + "\\*", out WIN32_FIND_DATA findData);
                    if (hFind == new IntPtr(-1)) continue;

                    try
                    {
                        do
                        {
                            if (findData.cFileName == "." || findData.cFileName == "..") continue;
                            string fullPath = dir + "\\" + findData.cFileName;
                            bool isDir = (findData.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) != 0;
                            bool isReparse = (findData.dwFileAttributes & FILE_ATTRIBUTE_REPARSE_POINT) != 0;
                            if (isDir)
                            {
                                if (!isReparse)
                                    stack.Push(fullPath);
                            }
                            else
                            {
                                files.Add(fullPath);
                            }
                        }
                        while (FindNextFileW(hFind, out findData));
                    }
                    finally
                    {
                        FindClose(hFind);
                    }
                }
                catch (Exception ex)
                {
                    Log.Warn("EnumerateFilesRecursive: {Dir} error", ex, dir);
                }
            }
            return files;
        }
        private const uint FILE_ATTRIBUTE_DIRECTORY = 0x10;
        private const uint FILE_ATTRIBUTE_REPARSE_POINT = 0x400;

        public const uint FILE_ATTRIBUTE_READONLY = 0x1;
        public const uint FILE_ATTRIBUTE_HIDDEN = 0x2;

        [DllImport("api-ms-win-core-file-fromapp-l1-1-0.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
        private static extern bool SetFileAttributesFromAppW(string lpFileName, uint dwFileAttributes);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
        private static extern bool SetFileAttributesW(string lpFileName, uint dwFileAttributes);

        private static bool SetFileAttributesCompat(string path, uint attributes)
            => SetFileAttributesFromAppW(path, attributes) || SetFileAttributesW(path, attributes);

        /// <summary>Reads the Win32 file attribute flags (READONLY/HIDDEN/...). Returns false on failure.</summary>
        public static bool TryGetFileAttributes(string path, out uint attributes)
        {
            attributes = 0;
            try
            {
                return GetFileAttributesExCompat(path, out var attr) && ((attributes = attr.dwFileAttributes) != INVALID_FILE_ATTRIBUTES);
            }
            catch (Exception ex)
            {
                Log.Warn("FileOperations.TryGetFileAttributes: {Path} error", ex, path);
                return false;
            }
        }

        /// <summary>Reads the last-write time via GetFileAttributesExFromAppW (FILETIME). Returns null on failure.</summary>
        public static DateTimeOffset? TryGetLastWriteTime(string path)
        {
            try
            {
                if (!GetFileAttributesExCompat(path, out var attr)) return null;
                long raw = ((long)attr.ftLastWriteTime.dwHighDateTime << 32) | (uint)attr.ftLastWriteTime.dwLowDateTime;
                if (raw <= 0) return null;
                return DateTimeOffset.FromFileTime(raw);
            }
            catch (Exception ex)
            {
                Log.Warn("FileOperations.TryGetLastWriteTime: {Path} error", ex, path);
                return null;
            }
        }

        /// <summary>Combined attributes + timestamps in a single P/Invoke.</summary>
        public static (uint Attributes, DateTimeOffset? Created, DateTimeOffset? LastWrite, DateTimeOffset? LastAccess) TryGetItemInfo(string path)
        {
            try
            {
                if (!GetFileAttributesExCompat(path, out var attr) || attr.dwFileAttributes == INVALID_FILE_ATTRIBUTES)
                    return (0, null, null, null);
                return (
                    attr.dwFileAttributes,
                    ToDateTimeOffset(attr.ftCreationTime),
                    ToDateTimeOffset(attr.ftLastWriteTime),
                    ToDateTimeOffset(attr.ftLastAccessTime));
            }
            catch (Exception ex)
            {
                Log.Warn("FileOperations.TryGetItemInfo: {Path} error", ex, path);
                return (0, null, null, null);
            }
        }

        private static DateTimeOffset? ToDateTimeOffset(System.Runtime.InteropServices.ComTypes.FILETIME ft)
        {
            long raw = ((long)ft.dwHighDateTime << 32) | (uint)ft.dwLowDateTime;
            return raw > 0 ? DateTimeOffset.FromFileTime(raw) : (DateTimeOffset?)null;
        }

        /// <summary>Write the Win32 file attribute flags. Returns false on failure.</summary>
        public static bool TrySetFileAttributes(string path, uint attributes)
        {
            try
            {
                bool ok = SetFileAttributesCompat(path, attributes);
                if (!ok) Log.Warn("FileOperations.TrySetFileAttributes: {Path} failed (err {Err})", path, System.Runtime.InteropServices.Marshal.GetLastWin32Error());
                return ok;
            }
            catch (Exception ex)
            {
                Log.Warn("FileOperations.TrySetFileAttributes: {Path} error", ex, path);
                return false;
            }
        }

        /// <summary>
        /// Applies the given attribute flags to the entry itself and, optionally, to
        /// every file and folder below it (recursive P/Invoke walk, never blocks the UI).
        /// </summary>
        public static void ApplyAttributesRecursive(string root, uint attributes, bool applyToChildren, int maxEntries = 500000)
        {
            int scanned = 0;
            try
            {
                if (!TrySetFileAttributes(root, attributes)) return;
                if (!applyToChildren) return;

                var pending = new Stack<string>();
                pending.Push(root);
                while (pending.Count > 0)
                {
                    if (++scanned > maxEntries) return;
                    string dir = pending.Pop();
                    IntPtr hFind = FindFirstCompat(dir + "\\*", out WIN32_FIND_DATA findData);
                    if (hFind == new IntPtr(-1)) continue;
                    try
                    {
                        do
                        {
                            if (findData.cFileName == "." || findData.cFileName == "..") continue;
                            string fullPath = dir + "\\" + findData.cFileName;
                            if (!TrySetFileAttributes(fullPath, attributes)) continue;
                            if ((findData.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) != 0 &&
                                (findData.dwFileAttributes & FILE_ATTRIBUTE_REPARSE_POINT) == 0)
                                pending.Push(fullPath);
                        }
                        while (FindNextFileW(hFind, out findData));
                    }
                    finally
                    {
                        FindClose(hFind);
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Warn("FileOperations.ApplyAttributesRecursive: {Root} error", ex, root);
            }
        }

        /// <summary>
        /// P/Invoke-based path existence check. Works in UWP with broadFileSystemAccess
        /// where System.IO.File.Exists / Directory.Exists may fail.
        /// Returns: "file", "directory", or null.
        /// </summary>
        internal static string CheckPathType(string path)
        {
            if (GetFileAttributesExCompat(path, out var attr))
            {
                if ((attr.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) != 0)
                    return "directory";
                return "file";
            }
            return null;
        }

        #endregion

        public enum OperationResult
        {
            Success,
            Failed,
            Cancelled
        }

        /// <summary>
        /// Result of an archive extraction: outcome plus a human-readable failure
        /// reason so the UI can tell the user exactly why the extraction failed.
        /// </summary>
        public class ExtractResult
        {
            public OperationResult Result { get; set; }
            public string ErrorMessage { get; set; }

            /// <summary>
            /// True when the archive is encrypted and the password was missing or
            /// wrong — the UI prompts for the password and retries.
            /// </summary>
            public bool PasswordRequired { get; set; }
        }

        /// <summary>
        /// Result of extracting a single entry from an archive: outcome plus the
        /// password-required flag so the UI can prompt and retry.
        /// </summary>
        public class ExtractFileResult
        {
            public OperationResult Result { get; set; }
            public bool PasswordRequired { get; set; }
        }

        /// <summary>
        /// Human-readable reason for the most recent failed operation. Set by Fail()
        /// at every failure site and consumed by UI handlers so they can explain WHY an
        /// operation failed. Only one file operation runs at a time (single progress
        /// dialog), so a single slot is sufficient; it is always set by the failing
        /// operation itself and never cleared by successful ones.
        /// </summary>
        private static string _lastFailure;
        public static string LastFailure => _lastFailure;

        private static OperationResult Fail(string reason)
        {
            _lastFailure = reason;
            Log.Warn("FileOperations: {Reason}", reason);
            return OperationResult.Failed;
        }

        /// <summary>
        /// Friendly text for a common Win32 error code so failure messages read like
        /// "access is denied (read-only or insufficient permissions)" instead of an
        /// opaque number.
        /// </summary>
        private static string Win32ErrorHint(int err)
        {
            switch (err)
            {
                case 2: return "the specified file was not found";
                case 3: return "the path was not found (a parent folder may be missing)";
                case 5: return "access is denied (read-only or insufficient permissions)";
                case 13:
                case 32: return "the file is in use by another program";
                case 145: return "the folder is not empty";
                case 183: return "an item with that name already exists";
                case 206: return "the file name or path is too long";
                case 2063: return "the path is too deep";
                default: return "Win32 error " + err;
            }
        }

        /// <summary>
        /// Pre-flight probe: checks whether a path is writable before attempting
        /// a write operation. For files, tries opening for write; for directories,
        /// tries creating a temporary file. Returns null on success, or a
        /// user-facing reason string on failure.
        /// </summary>
        public static string CheckWritable(string path, bool isDirectory)
        {
            try
            {
                if (isDirectory)
                {
                    // Probe: can we create a temp file in this directory?
                    string probe = System.IO.Path.Combine(path, "~xfiles_probe.tmp");
                    using (var fs = new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    { }
                    File.Delete(probe);
                    return null;
                }
                else
                {
                    // Probe: can we open the file for write access?
                    using (var fs = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.None))
                    { }
                    return null;
                }
            }
            catch (UnauthorizedAccessException)
            {
                return "Access denied — the item is read-only or you don't have permission to modify it.";
            }
            catch (IOException ex) when ((ex.HResult & 0xFFFF) == 32)
            {
                return "The file is in use by another program.";
            }
            catch (Exception ex)
            {
                return "Cannot write: " + ex.Message;
            }
        }

        // OperationProgress extracted to OperationProgress.cs (partial class)

        public class ScanResult
        {
            public int FileCount;
            public long TotalBytes;
        }

        private const int CopyChunkSize = 4 * 1024 * 1024; // 4MB sequential copy buffer (NVMe/USB3)
        private const int ArchiveChunkSize = 1024 * 1024; // 1MB archive extract/zip buffer

        // Per-file summary goes to Info level when the file is large or the copy is
        // slow enough to be interesting; small/fast files log the same line at Debug.
        private const long NotableSummaryBytes = 50L * 1024 * 1024;
        private const double NotableSummaryMs = 2000;

        /// <summary>
        /// Stream wrapper that counts bytes written and invokes a throttled callback.
        /// Used to report real bytes-written progress while a zip archive is saved.
        /// </summary>
        private sealed class CountingWriteStream : System.IO.Stream
        {
            private const long ReportThrottle = 256 * 1024; // report every 256KB
            private readonly System.IO.Stream _inner;
            private readonly Action<long> _onWrite;
            private readonly CancellationToken _token;
            private long _lastReport;

            public long BytesWritten { get; private set; }

            public CountingWriteStream(System.IO.Stream inner, Action<long> onWrite, CancellationToken token)
            {
                _inner = inner;
                _onWrite = onWrite;
                _token = token;
                _lastReport = -ReportThrottle;
            }

            public override void Write(byte[] buffer, int offset, int count)
            {
                if (_token.IsCancellationRequested)
                    throw new OperationCanceledException(_token);
                _inner.Write(buffer, offset, count);
                BytesWritten += count;
                if (_onWrite != null && BytesWritten - _lastReport >= ReportThrottle)
                {
                    _lastReport = BytesWritten;
                    _onWrite(BytesWritten);
                }
            }

            public override void Flush() => _inner.Flush();
            public override bool CanRead => false;
            public override bool CanSeek => false;
            public override bool CanWrite => true;
            public override long Length => _inner.Length;
            public override long Position { get => _inner.Position; set => throw new NotSupportedException(); }
            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override long Seek(long offset, System.IO.SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
        }

        /// <summary>
        /// Saves a zip archive while reporting bytes written as progress. Returns false
        /// when the destination file cannot be created.
        /// </summary>
        private static bool SaveZipWithProgress(
            SharpCompress.Archives.Zip.ZipArchive archive, string zipPath,
            long totalBytes, IProgress<OperationProgress> progress,
            CancellationToken token = default)
        {
            using (var writeStream = Win32FileWriteStream.Create(zipPath))
            {
                if (writeStream == null)
                {
                    Log.Warn("FileOperations.SaveZipWithProgress: cannot create zip file {Path}", zipPath);
                    return false;
                }

                // SharpCompress's ZipWriter emits Deflate output in ~8KB chunks; buffer
                // them so Win32 WriteFile calls are 1MB instead of thousands of small ones.
                using (var buffered = new BufferedStream(writeStream, 1024 * 1024))
                {
                    var counting = new CountingWriteStream(buffered, written =>
                    {
                        progress?.Report(new OperationProgress
                        {
                            FileName = "Writing ZIP...",
                            BytesCopied = written,
                            TotalBytes = totalBytes,
                            PercentComplete = totalBytes > 0
                                ? Math.Min(100.0, (double)written / totalBytes * 100.0)
                                : -1
                        });
                    }, token);

                    archive.SaveTo(counting,
                        new SharpCompress.Writers.WriterOptions(SharpCompress.Common.CompressionType.Deflate));
                    counting.Flush();
                    buffered.Flush();

                    progress?.Report(new OperationProgress
                    {
                        FileName = "Finalizing...",
                        BytesCopied = counting.BytesWritten,
                        TotalBytes = totalBytes,
                        PercentComplete = totalBytes > 0
                            ? Math.Min(100.0, (double)counting.BytesWritten / totalBytes * 100.0)
                            : -1
                    });
                    return true;
                }
            }
        }

        private static void CleanupFailedZip(string zipPath)
        {
            try
            {
                if (DeleteFileCompat(zipPath))
                    Log.Dbg("FileOperations.CleanupFailedZip: removed partial zip {Path}", zipPath);
            }
            catch (Exception ex)
            {
                Log.Warn("FileOperations.CleanupFailedZip: could not remove partial zip {Path}", ex, zipPath);
            }
        }

        /// <summary>
        /// Streaming file copy using Win32 P/Invoke streams.
        /// Supports per-chunk cancel and byte-level progress reporting.
        /// </summary>
        private static OperationResult CopyFileStreaming(
            string sourcePath, string destPath,
            IProgress<OperationProgress> progress, string fileName,
            long fileBytesCopied, long fileTotalBytes,
            CancellationToken token)
        {
            try
            {
                bool cancelled = false;
                using (var readStream = Win32FileStream.OpenRead(sourcePath, out int readErr))
                {
                    if (readStream == null)
                    {
                        Log.Warn("FileOperations.CopyFileStreaming: cannot open source {Path}", sourcePath);
                        return Fail($"Cannot open source \"{sourcePath}\" for reading ({Win32ErrorHint(readErr)}).");
                    }

                    using (var writeStream = Win32FileWriteStream.Create(destPath, out int writeErr))
                    {
                        if (writeStream == null)
                        {
                            Log.Warn("FileOperations.CopyFileStreaming: cannot create dest {Path}", destPath);
                            return Fail($"Cannot create \"{destPath}\" ({Win32ErrorHint(writeErr)}). The destination folder may not exist or may be read-only.");
                        }

                        var buffer = ArrayPool<byte>.Shared.Rent(CopyChunkSize);
                        long totalCopied = 0;
                        int bytesRead;
                        var lastReport = Stopwatch.GetTimestamp();
                        var stats = new TransferMeter
                        {
                            BufferSize = CopyChunkSize,
                            Source = sourcePath,
                            Dest = destPath
                        };
                        stats.Start();

                        try
                        {
                            do
                            {
                                if (token.IsCancellationRequested)
                                {
                                    cancelled = true;
                                    break;
                                }

                                long readStart = Stopwatch.GetTimestamp();
                                bytesRead = readStream.Read(buffer, 0, CopyChunkSize);
                                long readTicks = Stopwatch.GetTimestamp() - readStart;

                                if (bytesRead > 0)
                                {
                                    long writeStart = Stopwatch.GetTimestamp();
                                    writeStream.Write(buffer, 0, bytesRead);
                                    long writeTicks = Stopwatch.GetTimestamp() - writeStart;
                                    totalCopied += bytesRead;
                                    stats.TrackChunk(bytesRead, readTicks, writeTicks);

#if TRANSFER_CHUNK_DEBUG
                                    Log.Verb("Transfer.Copy: {File} chunk #{Chunks} {Bytes}B read {ReadMs:0.00}ms write {WriteMs:0.00}ms",
                                        fileName, stats.ChunkCount, bytesRead,
                                        readTicks * 1000.0 / Stopwatch.Frequency, writeTicks * 1000.0 / Stopwatch.Frequency);
#endif

                                    long now = Stopwatch.GetTimestamp();
                                    double elapsedMs = (now - lastReport) * 1000.0 / Stopwatch.Frequency;
                                    long overallCopied = fileBytesCopied + totalCopied;
                                    long overallTotal = fileTotalBytes > 0 ? fileTotalBytes : overallCopied;
                                    if (overallTotal > 0 && (elapsedMs >= 100 || overallCopied >= overallTotal))
                                    {
                                        lastReport = now;
                                        if (elapsedMs >= 1000 || overallCopied >= overallTotal)
                                            stats.LogProgress("Copy", fileName);
                                        progress?.Report(new OperationProgress
                                        {
                                            FileName = fileName,
                                            PercentComplete = Math.Min(100.0, (double)overallCopied / overallTotal * 100.0),
                                            BytesCopied = overallCopied,
                                            TotalBytes = overallTotal
                                        });
                                    }
                                }
                            }
                            while (bytesRead > 0);

                            if (totalCopied > 0)
                            {
                                if (stats.TotalBytes >= NotableSummaryBytes || stats.ElapsedMs >= NotableSummaryMs)
                                    stats.LogSummary("Copy", fileName);
                                else
                                    stats.LogSummaryDbg("Copy", fileName);
                            }
                        }
                        finally
                        {
                            ArrayPool<byte>.Shared.Return(buffer);
                        }
                    }
                }
                if (cancelled)
                {
                    try { DeleteFileCompat(destPath); } catch { }
                    return OperationResult.Cancelled;
                }
                return OperationResult.Success;
            }
            catch (Exception ex)
            {
                Log.Warn("FileOperations.CopyFileStreaming exception: {File}", ex, sourcePath);
                try { DeleteFileCompat(destPath); } catch { }
                return Fail($"Error while copying \"{sourcePath}\": {ex.Message}");
            }
        }

        /// <summary>
        /// Pre-scan source paths to count total files and total bytes.
        /// Used to show accurate progress before starting the actual operation.
        /// </summary>
        public static async Task<ScanResult> ScanPathsAsync(List<string> paths)
        {
            return await Task.Run(() =>
            {
                var result = new ScanResult();
                foreach (var path in paths)
                {
                    var pathType = CheckPathType(path);
                    if (pathType == "file")
                    {
                        result.FileCount++;
                        result.TotalBytes += GetFileSizePInvoke(path);
                    }
                    else if (pathType == "directory")
                    {
                        ScanDirectoryRecursive(path, result);
                    }
                }
                return result;
            });
        }

        /// <summary>
        /// Scans a set of already-listed entries to compute file count and total bytes.
        /// Fast path: when every entry is a single file, sizes are already known from the
        /// directory listing — no disk I/O, no thread hop. Directories fall back to a
        /// recursive pre-scan (needed because listing sizes don't include subtree contents).
        /// </summary>
        public static async Task<ScanResult> ScanEntriesAsync(IReadOnlyList<FileEntry> entries)
        {
            if (entries.All(e => !e.IsDirectory))
            {
                return new ScanResult
                {
                    FileCount = entries.Count,
                    TotalBytes = entries.Sum(e => Math.Max(0, e.SizeBytes))
                };
            }

            return await ScanPathsAsync(entries.Select(e => e.FullPath).ToList());
        }

        private static void ScanDirectoryRecursive(string rootDir, ScanResult result)
        {
            var stack = new Stack<string>();
            stack.Push(rootDir);

            while (stack.Count > 0)
            {
                string dir = stack.Pop();
                try
                {
                    IntPtr hFind = FindFirstCompat(dir + "\\*", out WIN32_FIND_DATA findData);
                    if (hFind == new IntPtr(-1)) continue;

                    try
                    {
                        do
                        {
                            if (findData.cFileName == "." || findData.cFileName == "..") continue;
                            bool isDir = (findData.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) != 0;
                            bool isReparse = (findData.dwFileAttributes & FILE_ATTRIBUTE_REPARSE_POINT) != 0;
                            if (isDir)
                            {
                                if (!isReparse)
                                    stack.Push(dir + "\\" + findData.cFileName);
                            }
                            else
                            {
                                result.FileCount++;
                                long fileSize = ((long)findData.nFileSizeHigh << 32) | findData.nFileSizeLow;
                                result.TotalBytes += fileSize;
                            }
                        }
                        while (FindNextFileW(hFind, out findData));
                    }
                    finally
                    {
                        FindClose(hFind);
                    }
                }
                catch (Exception ex)
                {
                    Log.Warn("ScanDirectoryRecursive: {Dir} error", ex, dir);
                }
            }
        }

        private static long GetFileSizePInvoke(string path)
        {
            if (GetFileAttributesExCompat(path, out var attr))
            {
                return ((long)attr.nFileSizeHigh << 32) | attr.nFileSizeLow;
            }
            return 0;
        }

        /// <summary>
        /// Queries free + total bytes for the volume containing path (e.g. "E:\").
        /// Returns null when the query fails. Uses the plain kernel32 export — the
        /// file API-set DLL has no *FromApp variant for this function, and volume
        /// queries are not restricted in app containers.
        ///
        /// In the app container, volume ROOTS the app has no ACL over (e.g. "Q:\",
        /// "C:\" on Xbox) return ERROR_ACCESS_DENIED even though GetDiskFreeSpaceExW
        /// is permitted. Accessible SUB-paths still resolve to their volume, so this
        /// tries the given path first, then the path root, then — for the Q:\ portal
        /// volume — the app's own LocalFolder as an anchor (the app always has access
        /// to its own sandbox under Q:\).
        /// </summary>
        public static (ulong FreeBytes, ulong TotalBytes)? GetDriveFreeSpace(string path)
        {
            try
            {
                if (string.IsNullOrEmpty(path)) return null;
                string root = Path.GetPathRoot(path) ?? path;
                Log.Verb("FileOperations.GetDriveFreeSpace: path={Path} root={Root} (thread {Thread})",
                    path, root, Environment.CurrentManagedThreadId);

                var candidates = new List<string> { path };
                if (!string.Equals(root, path, StringComparison.OrdinalIgnoreCase))
                    candidates.Add(root);
                if (string.Equals(root, "Q:\\", StringComparison.OrdinalIgnoreCase))
                {
                    string anchor = Windows.Storage.ApplicationData.Current?.LocalFolder?.Path;
                    if (!string.IsNullOrEmpty(anchor))
                        candidates.Add(anchor);
                }

                foreach (var c in candidates)
                {
                    if (QueryDriveFreeSpace(c, out ulong free, out ulong total))
                    {
                        Log.Dbg("FileOperations.GetDriveFreeSpace: {Path} (via {Anchor}) free={Free} total={Total}",
                            path, c, free, total);
                        return (free, total);
                    }
                }
                return null;
            }
            catch (Exception ex)
            {
                Log.Warn("FileOperations.GetDriveFreeSpace exception", ex);
                return null;
            }
        }

        private static bool QueryDriveFreeSpace(string path, out ulong free, out ulong total)
        {
            if (GetDiskFreeSpaceExW(path, out free, out total, out ulong totalFree))
                return true;
            Log.Warn("FileOperations.GetDriveFreeSpace: failed for {Path} (err {Err})",
                path, Marshal.GetLastWin32Error());
            free = 0;
            total = 0;
            return false;
        }

        /// <summary>
        /// First-pass sum of the uncompressed sizes of all non-directory entries in an
        /// archive. Used to pre-check free space before extraction.
        /// </summary>
        public static async Task<long> GetArchiveUncompressedSizeAsync(string archivePath)
        {
            return await Task.Run(() =>
            {
                try
                {
                    using (var stream = Win32FileStream.OpenRead(archivePath))
                    {
                        if (stream == null) return 0L;
                        using (var archive = SharpCompress.Archives.ArchiveFactory.Open(stream))
                        {
                            long total = 0;
                            foreach (var entry in archive.Entries)
                            {
                                if (!entry.IsDirectory)
                                    total += (long)entry.Size;
                            }
                            return total;
                        }
                    }
                }
                catch (Exception ex)
                {
                    Log.Warn("FileOperations.GetArchiveUncompressedSize exception", ex);
                    return 0;
                }
            });
        }

        /// <summary>
        /// First-pass sum of the uncompressed sizes of all non-directory entries in an
        /// archive already open as a stream. Used to pre-check free space before a
        /// stream-based (on-demand, no local cache) remote extraction. The stream is
        /// NOT disposed here and is left rewinded to position 0 for reuse.
        /// </summary>
        public static async Task<long> GetArchiveUncompressedSizeFromStreamAsync(Stream stream, string archiveName)
        {
            return await Task.Run(() =>
            {
                try
                {
                    stream.Seek(0, SeekOrigin.Begin);
                    using (var archive = SharpCompress.Archives.ArchiveFactory.Open(stream))
                    {
                        long total = 0;
                        foreach (var entry in archive.Entries)
                        {
                            if (!entry.IsDirectory)
                                total += (long)entry.Size;
                        }
                        return total;
                    }
                }
                catch (Exception ex)
                {
                    Log.Warn("FileOperations.GetArchiveUncompressedSizeFromStream exception for '{Archive}'", ex, archiveName ?? "(stream)");
                    return 0;
                }
            });
        }

        /// <summary>
        /// Copy file from source to destination directory.
        /// If sameDir is true, uses "Copy N" naming to avoid overwriting in same directory.
        /// Uses streaming copy with cancel support and per-file byte progress.
        /// If fileBytesOffset is provided, progress reports are offset (for multi-file overall tracking).
        /// </summary>
        public static async Task<OperationResult> CopyAsync(
            string sourcePath, string destDir,
            IProgress<OperationProgress> progress = null,
            bool sameDir = false, CancellationToken token = default,
            long fileBytesOffset = 0, long overallTotalBytes = 0,
            Func<string, Task<ConflictDecision>> conflict = null)
        {
            var pathType = CheckPathType(sourcePath);
            if (pathType == "directory")
            {
                return await CopyDirectoryAsync(sourcePath, destDir, progress, sameDir, token, conflict);
            }

            return await Task.Run(async () =>
            {
                try
                {
                    if (token.IsCancellationRequested) return OperationResult.Cancelled;

                    string fileName = Path.GetFileName(sourcePath);
                    string destPath = Path.Combine(destDir, fileName);
                    if (sameDir)
                    {
                        destPath = GetCopyName(destPath);
                    }
                    else if (conflict != null && CheckPathType(destPath) != null)
                    {
                        destPath = await ResolveConflictAsync(destPath, conflict, token);
                    }
                    else
                    {
                        destPath = GetUniqueFilePath(destPath);
                    }

                    if (ArchivePathGuard.IsSamePath(sourcePath, destPath))
                    {
                        Log.Warn("FileOperations.Copy: refusing self-overwrite for {Path}", sourcePath);
                        return Fail($"Cannot copy \"{fileName}\" onto itself.");
                    }

                    long fileSize = GetFileSizePInvoke(sourcePath);
                    Log.Info("FileOperations.Copy: {Source} -> {Dest} ({Size} bytes)", sourcePath, destPath, fileSize);

                    var result = CopyFileStreaming(sourcePath, destPath, progress, fileName,
                        fileBytesOffset, overallTotalBytes > 0 ? overallTotalBytes : fileSize, token);

                    if (result == OperationResult.Success)
                    {
                        progress?.Report(new OperationProgress
                        {
                            FileName = fileName,
                            PercentComplete = 100,
                            BytesCopied = overallTotalBytes > 0 ? fileBytesOffset + fileSize : fileSize,
                            TotalBytes = overallTotalBytes > 0 ? overallTotalBytes : fileSize
                        });
                    }

                    return result;
                }
                catch (OperationCanceledException)
                {
                    return OperationResult.Cancelled;
                }
                catch (Exception ex)
                {
                    Log.Warn("FileOperations.Copy exception", ex);
                    return Fail($"Failed to copy \"{sourcePath}\": {ex.Message}");
                }
            });
        }

        /// <summary>
        /// Copy directory recursively from source to destination.
        /// If sameDir is true, uses "Copy N" naming to avoid overwriting in same directory.
        /// Pre-scans for accurate file count + total bytes before starting.
        /// </summary>
        public static async Task<OperationResult> CopyDirectoryAsync(string sourceDir, string destDir, IProgress<OperationProgress> progress = null, bool sameDir = false, CancellationToken token = default, Func<string, Task<ConflictDecision>> conflict = null)
        {
            return await Task.Run(async () =>
            {
                try
                {
                    string dirName = Path.GetFileName(sourceDir.TrimEnd('\\', '/'));
                    string destPath = Path.Combine(destDir, dirName);
                    if (sameDir)
                    {
                        destPath = GetCopyName(destPath);
                    }
                    else if (conflict != null && CheckPathType(destPath) != null)
                    {
                        destPath = await ResolveConflictAsync(destPath, conflict, token);
                    }
                    else
                    {
                        destPath = GetUniqueDirectoryPath(destPath);
                    }

                    if (ArchivePathGuard.IsSameOrDescendantDirectory(sourceDir, destPath))
                    {
                        Log.Warn("FileOperations.CopyDirectory: refusing copy into self/descendant {Source} -> {Dest}", sourceDir, destPath);
                        return Fail($"Cannot copy folder \"{dirName}\" into itself.");
                    }

                    Log.Info("FileOperations.CopyDirectory: {Source} -> {Dest}", sourceDir, destPath);
                    CreateDirectoryCompat(destPath);

                    // Pre-scan for accurate progress
                    var scan = new ScanResult();
                    var dirSw = Stopwatch.StartNew();
                    ScanDirectoryRecursive(sourceDir, scan);

                    int completedFiles = 0;
                    long completedBytes = 0;

                    progress?.Report(new OperationProgress
                    {
                        FileName = dirName,
                        PercentComplete = 0,
                        FileIndex = 0,
                        FileTotal = scan.FileCount,
                        BytesCopied = 0,
                        TotalBytes = scan.TotalBytes
                    });

                    var result = CopyDirectoryRecursive(sourceDir, destPath, progress, token,
                        ref completedFiles, scan.FileCount, ref completedBytes, scan.TotalBytes, conflict);

                    dirSw.Stop();
                    double mbps = dirSw.Elapsed.TotalSeconds > 0
                        ? completedBytes / (1024.0 * 1024.0) / dirSw.Elapsed.TotalSeconds
                        : 0;
                    Log.Info("FileOperations.CopyDirectory: {Source} -> {Dest} COMPLETE — {Files}/{Total} files, {Bytes} bytes in {Elapsed:0.0}s ({Mbps:0.00} MB/s avg)",
                        sourceDir, destPath, completedFiles, scan.FileCount, completedBytes,
                        dirSw.Elapsed.TotalSeconds, mbps);

                    return result;
                }
                catch (OperationCanceledException)
                {
                    return OperationResult.Cancelled;
                }
                catch (Exception ex)
                {
                    Log.Warn("FileOperations.CopyDirectory exception", ex);
                    return Fail($"Failed to copy folder \"{sourceDir}\": {ex.Message}");
                }
            });
        }

        private static OperationResult CopyDirectoryRecursive(
            string rootSourceDir, string rootDestDir,
            IProgress<OperationProgress> progress, CancellationToken token,
            ref int completedFiles, long totalFiles, ref long completedBytes, long totalBytes,
            Func<string, Task<ConflictDecision>> conflict = null)
        {
            var stack = new Stack<(string src, string dst)>();
            stack.Push((rootSourceDir, rootDestDir));

            while (stack.Count > 0)
            {
                if (token.IsCancellationRequested) return OperationResult.Cancelled;
                var (sourceDir, destDir) = stack.Pop();

                try
                {
                    IntPtr hFind = FindFirstCompat(sourceDir + "\\*", out WIN32_FIND_DATA findData);
                    if (hFind == new IntPtr(-1)) continue;

                    try
                    {
                        do
                        {
                            if (token.IsCancellationRequested) return OperationResult.Cancelled;

                            if (findData.cFileName == "." || findData.cFileName == "..") continue;
                            string fullPath = sourceDir + "\\" + findData.cFileName;
                            bool isDir = (findData.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) != 0;
                            bool isReparse = (findData.dwFileAttributes & FILE_ATTRIBUTE_REPARSE_POINT) != 0;

                            if (isDir)
                            {
                                if (isReparse) continue;
                                string destSubDir = destDir + "\\" + findData.cFileName;
                                CreateDirectoryCompat(destSubDir);
                                stack.Push((fullPath, destSubDir));
                            }
                            else
                            {
                                string destFile = destDir + "\\" + findData.cFileName;
                                if (conflict != null && CheckPathType(destFile) != null)
                                {
                                    destFile = ResolveConflictAsync(destFile, conflict, token).GetAwaiter().GetResult();
                                }
                                if (ArchivePathGuard.IsSamePath(fullPath, destFile))
                                {
                                    Log.Warn("FileOperations.CopyDirectoryRecursive: skipping self-copy {Path}", fullPath);
                                    continue;
                                }

                                long fileSize = ((long)findData.nFileSizeHigh << 32) | findData.nFileSizeLow;

                                var result = CopyFileStreaming(fullPath, destFile, progress, findData.cFileName,
                                    completedBytes, totalBytes, token);

                                if (result != OperationResult.Cancelled)
                                {
                                    completedFiles++;
                                    completedBytes += fileSize;

                                    progress?.Report(new OperationProgress
                                    {
                                        FileName = findData.cFileName,
                                        PercentComplete = totalFiles > 0 ? (double)completedFiles / totalFiles * 100.0 : -1,
                                        FileIndex = completedFiles,
                                        FileTotal = (int)totalFiles,
                                        BytesCopied = completedBytes,
                                        TotalBytes = totalBytes
                                    });
                                }

                                if (result == OperationResult.Cancelled) return OperationResult.Cancelled;
                                if (result == OperationResult.Failed) return OperationResult.Failed;
                            }
                        }
                        while (FindNextFileW(hFind, out findData));
                    }
                    finally
                    {
                        FindClose(hFind);
                    }
                }
                catch (OperationCanceledException)
                {
                    return OperationResult.Cancelled;
                }
                catch (Exception ex)
                {
                    Log.Warn("FileOperations.CopyDirectoryRecursive: {Dir} error", ex, sourceDir);
                    return Fail($"Error while copying folder \"{sourceDir}\": {ex.Message}");
                }
            }

            return OperationResult.Success;
        }

        /// <summary>
        /// Move file or directory from source to destination directory.
        /// </summary>
        public static async Task<OperationResult> MoveAsync(string sourcePath, string destDir, IProgress<OperationProgress> progress = null, CancellationToken token = default, Func<string, Task<ConflictDecision>> conflict = null)
        {
            var pathType = CheckPathType(sourcePath);
            if (pathType == "directory")
            {
                return await MoveDirectoryAsync(sourcePath, destDir, progress, token, conflict);
            }

            return await Task.Run(async () =>
            {
                try
                {
                    if (token.IsCancellationRequested) return OperationResult.Cancelled;

                    string fileName = Path.GetFileName(sourcePath);
                    string destPath = Path.Combine(destDir, fileName);
                    if (ArchivePathGuard.IsSamePath(sourcePath, destPath))
                    {
                        Log.Dbg("FileOperations.Move: source and destination are the same path ({Path}), no-op", sourcePath);
                        return OperationResult.Success;
                    }

                    if (conflict != null && CheckPathType(destPath) != null)
                    {
                        destPath = await ResolveConflictAsync(destPath, conflict, token);
                    }
                    else
                    {
                        destPath = GetUniqueFilePath(destPath);
                    }

                    if (ArchivePathGuard.IsSamePath(sourcePath, destPath))
                    {
                        Log.Dbg("FileOperations.Move: source and destination are the same path ({Path}), no-op", sourcePath);
                        return OperationResult.Success;
                    }

                    Log.Info("FileOperations.Move: {Source} -> {Dest}", sourcePath, destPath);

                    progress?.Report(new OperationProgress
                    {
                        FileName = fileName,
                        PercentComplete = 0
                    });

                    var moveSw = Stopwatch.StartNew();
                    bool ok = MoveFileCompat(sourcePath, destPath);
                    if (ok)
                    {
                        moveSw.Stop();
                        Log.Info("FileOperations.Move: {File} => {Dest} native rename in {Elapsed:0.0}ms",
                            fileName, destPath, moveSw.Elapsed.TotalMilliseconds);
                    }
                    else
                    {
                        int err = Marshal.GetLastWin32Error();
                        Log.Warn("FileOperations.Move failed: error {Error}", err);

                        // Fallback: streaming copy + delete (MoveFile fails across volumes)
                        Log.Dbg("FileOperations.Move: trying streaming copy+delete fallback");
                        long fileSize = GetFileSizePInvoke(sourcePath);
                        var copyResult = CopyFileStreaming(sourcePath, destPath, progress, fileName, 0, fileSize, token);
                        if (copyResult != OperationResult.Success)
                        {
                            return copyResult;
                        }
                        bool deleted = DeleteFileCompat(sourcePath);
                        if (!deleted)
                        {
                            int delErr = Marshal.GetLastWin32Error();
                            Log.Warn("FileOperations.Move: copy succeeded but delete failed (source still exists): error {Error}", delErr);
                            return Fail($"Copied \"{sourcePath}\" to the destination but could not remove the original ({Win32ErrorHint(delErr)}).");
                        }
                        moveSw.Stop();
                        Log.Info("FileOperations.Move: {File} => {Dest} copy+delete fallback in {Elapsed:0.0}s ({Size} bytes)",
                            fileName, destPath, moveSw.Elapsed.TotalSeconds, fileSize);
                    }

                    progress?.Report(new OperationProgress
                    {
                        FileName = fileName,
                        PercentComplete = 100
                    });

                    return OperationResult.Success;
                }
                catch (OperationCanceledException)
                {
                    return OperationResult.Cancelled;
                }
                catch (Exception ex)
                {
                    Log.Warn("FileOperations.Move exception", ex);
                    return Fail($"Failed to move \"{sourcePath}\": {ex.Message}");
                }
            });
        }

        /// <summary>
        /// Move directory recursively from source to destination.
        /// </summary>
        public static async Task<OperationResult> MoveDirectoryAsync(string sourceDir, string destDir, IProgress<OperationProgress> progress = null, CancellationToken token = default, Func<string, Task<ConflictDecision>> conflict = null)
        {
            return await Task.Run(async () =>
            {
                try
                {
                    string dirName = Path.GetFileName(sourceDir.TrimEnd('\\', '/'));
                    string destPath = Path.Combine(destDir, dirName);
                    if (conflict != null && CheckPathType(destPath) != null)
                    {
                        destPath = await ResolveConflictAsync(destPath, conflict, token);
                    }
                    else
                    {
                        destPath = GetUniqueDirectoryPath(destPath);
                    }

                    if (ArchivePathGuard.IsSamePath(sourceDir, destPath))
                    {
                        Log.Dbg("FileOperations.MoveDirectory: source and destination are the same path ({Path}), no-op", sourceDir);
                        return OperationResult.Success;
                    }
                    if (ArchivePathGuard.IsSameOrDescendantDirectory(sourceDir, destPath))
                    {
                        Log.Warn("FileOperations.MoveDirectory: refusing move into self/descendant {Source} -> {Dest}", sourceDir, destPath);
                        return Fail($"Cannot move folder \"{dirName}\" into itself.");
                    }

                    Log.Info("FileOperations.MoveDirectory: {Source} -> {Dest}", sourceDir, destPath);

                    progress?.Report(new OperationProgress
                    {
                        FileName = dirName,
                        PercentComplete = 0
                    });

                    var moveSw = Stopwatch.StartNew();

                    // Try native move first (same volume)
                    bool ok = MoveFileCompat(sourceDir, destPath);
                    if (ok)
                    {
                        moveSw.Stop();
                        Log.Info("FileOperations.MoveDirectory: {Source} -> {Dest} native rename in {Elapsed:0.0}ms",
                            sourceDir, destPath, moveSw.Elapsed.TotalMilliseconds);
                        progress?.Report(new OperationProgress
                        {
                            FileName = dirName,
                            PercentComplete = 100
                        });
                        return OperationResult.Success;
                    }

                    // Fallback: move each file individually with progress
                    Log.Dbg("FileOperations.MoveDirectory: native move failed, using per-file fallback");
                    CreateDirectoryCompat(destPath);

                    var result = MoveDirectoryRecursive(sourceDir, destPath, progress, token, conflict);
                    moveSw.Stop();
                    Log.Info("FileOperations.MoveDirectory: {Source} -> {Dest} per-file fallback COMPLETE in {Elapsed:0.0}s (result={Result})",
                        sourceDir, destPath, moveSw.Elapsed.TotalSeconds, result);

                    if (result == OperationResult.Success)
                    {
                        // Source should be empty after moving all files — remove it
                        bool removed = RemoveDirectoryCompat(sourceDir);
                        if (!removed)
                        {
                            int rmErr = Marshal.GetLastWin32Error();
                            Log.Warn("FileOperations.MoveDirectory: files moved but source directory cleanup failed: {Dir} error {Error}", sourceDir, rmErr);
                        }
                    }

                    return result;
                }
                catch (OperationCanceledException)
                {
                    return OperationResult.Cancelled;
                }
                catch (Exception ex)
                {
                    Log.Warn("FileOperations.MoveDirectory exception", ex);
                    return Fail($"Failed to move folder \"{sourceDir}\": {ex.Message}");
                }
            });
        }

        private static OperationResult MoveDirectoryRecursive(string rootSourceDir, string rootDestDir, IProgress<OperationProgress> progress, CancellationToken token = default, Func<string, Task<ConflictDecision>> conflict = null)
        {
            var stack = new Stack<(string src, string dst)>();
            var emptySrcDirs = new List<string>();
            stack.Push((rootSourceDir, rootDestDir));

            while (stack.Count > 0)
            {
                if (token.IsCancellationRequested) return OperationResult.Cancelled;
                var (sourceDir, destDir) = stack.Pop();

                try
                {
                    IntPtr hFind = FindFirstCompat(sourceDir + "\\*", out WIN32_FIND_DATA findData);
                    if (hFind == new IntPtr(-1)) continue;

                    try
                    {
                        do
                        {
                            if (token.IsCancellationRequested) return OperationResult.Cancelled;

                            if (findData.cFileName == "." || findData.cFileName == "..") continue;
                            string fullPath = sourceDir + "\\" + findData.cFileName;
                            bool isDir = (findData.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) != 0;
                            bool isReparse = (findData.dwFileAttributes & FILE_ATTRIBUTE_REPARSE_POINT) != 0;

                            if (isDir)
                            {
                                if (isReparse) continue;
                                string destSubDir = destDir + "\\" + findData.cFileName;
                                CreateDirectoryCompat(destSubDir);
                                stack.Push((fullPath, destSubDir));
                                emptySrcDirs.Add(fullPath);
                            }
                            else
                            {
                                string destFile = destDir + "\\" + findData.cFileName;
                                if (conflict != null && CheckPathType(destFile) != null)
                                {
                                    destFile = ResolveConflictAsync(destFile, conflict, token).GetAwaiter().GetResult();
                                }
                                if (ArchivePathGuard.IsSamePath(fullPath, destFile))
                                    continue;

                                bool ok = MoveFileCompat(fullPath, destFile);
                                if (!ok)
                                {
                                    // Fallback: streaming copy + delete
                                    long fileSize = ((long)findData.nFileSizeHigh << 32) | findData.nFileSizeLow;
                                    var copyResult = CopyFileStreaming(fullPath, destFile, progress, findData.cFileName, 0, fileSize, token);
                                    if (copyResult != OperationResult.Success)
                                    {
                                        Log.Warn("FileOperations.MoveDirectoryRecursive: failed to move {File}", fullPath);
                                        return copyResult;
                                    }
                                    bool deleted = DeleteFileCompat(fullPath);
                                    if (!deleted)
                                    {
                                        int delErr = Marshal.GetLastWin32Error();
                                        Log.Warn("FileOperations.MoveDirectoryRecursive: copy succeeded but delete failed for {File}: error {Error}", fullPath, delErr);
                                        return Fail($"Copied \"{fullPath}\" but could not remove the original ({Win32ErrorHint(delErr)}).");
                                    }
                                }

                                progress?.Report(new OperationProgress
                                {
                                    FileName = findData.cFileName,
                                    PercentComplete = -1
                                });
                            }
                        }
                        while (FindNextFileW(hFind, out findData));
                    }
                    finally
                    {
                        FindClose(hFind);
                    }
                }
                catch (OperationCanceledException)
                {
                    return OperationResult.Cancelled;
                }
                catch (Exception ex)
                {
                    Log.Warn("FileOperations.MoveDirectoryRecursive: {Dir} error", ex, sourceDir);
                    return Fail($"Error while moving folder \"{sourceDir}\": {ex.Message}");
                }
            }

            // Clean up now-empty source subdirectories bottom-up
            for (int i = emptySrcDirs.Count - 1; i >= 0; i--)
                RemoveDirectoryCompat(emptySrcDirs[i]);

            return OperationResult.Success;
        }

        /// <summary>
        /// Rename file or directory.
        /// </summary>
        public static async Task<OperationResult> RenameAsync(string path, string newName)
        {
            return await Task.Run(() =>
            {
                try
                {
                    string dir = Path.GetDirectoryName(path);
                    string newPath = Path.Combine(dir, newName);

                    if (string.Equals(path, newPath, StringComparison.Ordinal))
                        return OperationResult.Success;

                    Log.Info("FileOperations.Rename: {Old} -> {New}", path, newPath);

                    bool ok = MoveFileCompat(path, newPath);
                    if (!ok && string.Equals(path, newPath, StringComparison.OrdinalIgnoreCase))
                    {
                        // Case-only rename on FAT32/exFAT/NTFS: hop through a temporary name.
                        string tempPath = Path.Combine(dir, $".xfiles_ren_{Guid.NewGuid():N}");
                        if (MoveFileCompat(path, tempPath))
                        {
                            ok = MoveFileCompat(tempPath, newPath);
                            if (!ok) MoveFileCompat(tempPath, path);
                        }
                    }
                    if (!ok)
                    {
                        int err = Marshal.GetLastWin32Error();
                        Log.Warn("FileOperations.Rename failed: error {Error}", err);
                        return Fail($"Cannot rename \"{path}\" to \"{newName}\" ({Win32ErrorHint(err)}).");
                    }

                    return OperationResult.Success;
                }
                catch (Exception ex)
                {
                    Log.Warn("FileOperations.Rename exception", ex);
                    return Fail($"Failed to rename \"{path}\": {ex.Message}");
                }
            });
        }

        /// <summary>
        /// Delete file. Caller must confirm before calling.
        /// </summary>
        public static async Task<OperationResult> DeleteAsync(string path)
        {
            return await Task.Run(() =>
            {
                try
                {
                    Log.Info("FileOperations.Delete: {Path}", path);

                    var pathType = CheckPathType(path);
                    if (pathType == "file")
                    {
                        bool ok = DeleteFileCompat(path);
                        if (!ok)
                        {
                            int err = Marshal.GetLastWin32Error();
                            Log.Warn("FileOperations.Delete failed: error {Error}", err);
                            return Fail($"Cannot delete \"{path}\" ({Win32ErrorHint(err)}).");
                        }
                    }
                    else if (pathType == "directory")
                    {
                        bool ok = RemoveDirectoryCompat(path);
                        if (!ok)
                        {
                            int err = Marshal.GetLastWin32Error();
                            Log.Warn("FileOperations.DeleteDirectory failed: error {Error}", err);
                            return Fail($"Cannot delete folder \"{path}\" ({Win32ErrorHint(err)}).");
                        }
                    }

                    return OperationResult.Success;
                }
                catch (Exception ex)
                {
                    Log.Warn("FileOperations.Delete exception", ex);
                    return Fail($"Failed to delete \"{path}\": {ex.Message}");
                }
            });
        }

        /// <summary>
        /// Delete directory recursively. Caller must confirm before calling.
        /// </summary>
        public static async Task<OperationResult> DeleteDirectoryAsync(string path)
        {
            return await Task.Run(() =>
            {
                try
                {
                    Log.Info("FileOperations.DeleteDirectory: {Path}", path);

                    // Recursively delete contents via P/Invoke, then remove the directory itself
                    var files = EnumerateFilesRecursive(path);
                    foreach (var file in files)
                    {
                        bool ok = DeleteFileCompat(file);
                        if (!ok)
                        {
                            int err = Marshal.GetLastWin32Error();
                            Log.Warn("FileOperations.DeleteDirectory: failed to delete file {File}, error {Error}", file, err);
                            return Fail($"Cannot delete \"{file}\" ({Win32ErrorHint(err)}).");
                        }
                    }

                    // Remove subdirectories bottom-up
                    RemoveDirectoriesRecursive(path);

                    // Remove the root directory
                    if (CheckPathType(path) == "directory")
                    {
                        bool ok = RemoveDirectoryCompat(path);
                        if (!ok)
                        {
                            int err = Marshal.GetLastWin32Error();
                            Log.Warn("FileOperations.DeleteDirectory: failed to remove root {Path}, error {Error}", path, err);
                            return Fail($"Cannot remove the folder \"{path}\" itself ({Win32ErrorHint(err)}).");
                        }
                    }

                    return OperationResult.Success;
                }
                catch (Exception ex)
                {
                    Log.Warn("FileOperations.DeleteDirectory exception", ex);
                    return Fail($"Failed to delete the folder \"{path}\": {ex.Message}");
                }
            });
        }

        private static void RemoveDirectoriesRecursive(string rootDir)
        {
            var stack = new Stack<string>();
            var toRemove = new List<string>();
            stack.Push(rootDir);

            while (stack.Count > 0)
            {
                string dir = stack.Pop();
                try
                {
                    IntPtr hFind = FindFirstCompat(dir + "\\*", out WIN32_FIND_DATA findData);
                    if (hFind == new IntPtr(-1)) continue;

                    try
                    {
                        do
                        {
                            if (findData.cFileName == "." || findData.cFileName == "..") continue;
                            bool isDir = (findData.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) != 0;
                            bool isReparse = (findData.dwFileAttributes & FILE_ATTRIBUTE_REPARSE_POINT) != 0;
                            if (isDir)
                            {
                                string subDir = dir + "\\" + findData.cFileName;
                                toRemove.Add(subDir);
                                // Remove junction itself without descending into its target.
                                if (!isReparse)
                                    stack.Push(subDir);
                            }
                        }
                        while (FindNextFileW(hFind, out findData));
                    }
                    finally
                    {
                        FindClose(hFind);
                    }
                }
                catch (Exception ex)
                {
                    Log.Warn("RemoveDirectoriesRecursive: {Dir} error", ex, dir);
                }
            }

            for (int i = toRemove.Count - 1; i >= 0; i--)
                RemoveDirectoryCompat(toRemove[i]);
        }

        /// <summary>
        /// Check if archive has a single root folder containing all entries.
        /// Returns the root folder name if single-root, or null otherwise.
        /// E.g. "myarchive.zip" with "folder/file1.txt", "folder/file2.txt" → "folder".
        /// But "file1.txt", "folder/file2.txt" → null (mixed root).
        /// </summary>
        public static string GetSingleRootFolder(string archivePath)
        {
            try
            {
                using (var stream = Win32FileStream.OpenRead(archivePath))
                {
                    if (stream == null) return null;

                    using (var archive = SharpCompress.Archives.ArchiveFactory.Open(stream))
                    {
                        string rootFolder = null;
                        foreach (var entry in archive.Entries)
                        {
                            if (entry.IsDirectory) continue;
                            string key = entry.Key;
                            int sep = key.IndexOf('/');
                            if (sep < 0) sep = key.IndexOf('\\');
                            if (sep < 0) return null; // file at root level

                            string folder = key.Substring(0, sep);
                            if (rootFolder == null)
                                rootFolder = folder;
                            else if (!string.Equals(rootFolder, folder, StringComparison.OrdinalIgnoreCase))
                                return null; // multiple root folders
                        }
                        return rootFolder;
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Warn("GetSingleRootFolder error", ex);
                return null;
            }
        }

        /// <summary>
        /// Extract archive to destination directory.
        /// conflictCallback receives the conflicting filename and returns:
        ///   0=Skip, 1=Overwrite, 2=OverwriteAll.
        /// If null, files are overwritten silently (existing behavior).
        /// Pre-scans archive entries for accurate progress.
        /// </summary>
        public static async Task<ExtractResult> ExtractAsync(
            string archivePath, string destDir,
            IProgress<OperationProgress> progress = null,
            Func<string, Task<int>> conflictCallback = null,
            CancellationToken token = default)
        {
            return await ExtractAsync(archivePath, destDir, null, progress, conflictCallback, token);
        }

        /// <summary>
        /// Extract password-protected archive to destination directory.
        /// </summary>
        public static async Task<ExtractResult> ExtractAsync(
            string archivePath, string destDir, string password,
            IProgress<OperationProgress> progress = null,
            Func<string, Task<int>> conflictCallback = null,
            CancellationToken token = default)
        {
            try
            {
                Log.Info("FileOperations.Extract: {Archive} -> {Dest}{Pwd}", archivePath, destDir, string.IsNullOrEmpty(password) ? "" : " [with password]");

                using (var stream = Win32FileStream.OpenRead(archivePath))
                {
                    if (stream == null)
                    {
                        string err = "Cannot open archive \"" + archivePath + "\" for reading.";
                        Log.Warn("FileOperations.Extract: {Reason}", err);
                        return new ExtractResult { Result = OperationResult.Failed, ErrorMessage = err };
                    }

                    return await ExtractCoreAsync(stream, archivePath, destDir, progress, conflictCallback, token, true, password);
                }
            }
            catch (Exception ex)
            {
                Log.Warn("FileOperations.Extract exception", ex);
                return new ExtractResult
                {
                    Result = OperationResult.Failed,
                    ErrorMessage = "Archive could not be read: " + ex.Message
                };
            }
        }

        /// <summary>
        /// Extracts an archive from an already-open, seekable stream into a destination
        /// directory. The stream stays owned by the caller and is NOT disposed here —
        /// used by the network path to extract remote archives on demand (on the wire)
        /// without downloading the whole file to the local cache first.
        /// conflictCallback receives the conflicting filename and returns:
        ///   0=Skip, 1=Overwrite, 2=OverwriteAll.
        /// If null, files are overwritten silently (existing behavior).
        /// Pre-scans archive entries for accurate progress unless <paramref name="preScanSizes"/>
        /// is false (remote RAR/7z: the per-entry header seeks are expensive over the wire,
        /// so trade the file-count/% progress and disk-space pre-check for speed).
        /// </summary>
        public static async Task<ExtractResult> ExtractFromStreamAsync(
            Stream stream, string archiveName, string destDir,
            IProgress<OperationProgress> progress = null,
            Func<string, Task<int>> conflictCallback = null,
            CancellationToken token = default,
            bool preScanSizes = true)
        {
            return await ExtractFromStreamAsync(stream, archiveName, destDir, null, progress, conflictCallback, token, preScanSizes);
        }

        /// <summary>
        /// Extracts a password-protected archive from an already-open, seekable stream.
        /// </summary>
        public static async Task<ExtractResult> ExtractFromStreamAsync(
            Stream stream, string archiveName, string destDir, string password,
            IProgress<OperationProgress> progress = null,
            Func<string, Task<int>> conflictCallback = null,
            CancellationToken token = default,
            bool preScanSizes = true)
        {
            try
            {
                Log.Info("FileOperations.ExtractFromStream: {Archive} -> {Dest}{Pwd}", archiveName, destDir, string.IsNullOrEmpty(password) ? "" : " [with password]");
                return await ExtractCoreAsync(stream, archiveName, destDir, progress, conflictCallback, token, preScanSizes, password);
            }
            catch (Exception ex)
            {
                Log.Warn("FileOperations.ExtractFromStream exception", ex);
                return new ExtractResult
                {
                    Result = OperationResult.Failed,
                    ErrorMessage = "Archive could not be read: " + ex.Message
                };
            }
        }

        /// <summary>
        /// Shared extraction core. <paramref name="stream"/> must be seekable (SharpCompress
        /// re-opens the archive after the pre-scan); it is NOT disposed by this method.
        /// </summary>
        /// <summary>
        /// Shared extraction core. <paramref name="stream"/> must be seekable (SharpCompress
        /// re-opens the archive after the pre-scan); it is NOT disposed by this method.
        /// With <paramref name="preScanSizes"/> false the pre-scan is skipped (no file-count
        /// progress, no disk-space totals) — used for remote RAR/7z streams where each entry
        /// header costs a seek over the wire.
        /// </summary>
        private static async Task<ExtractResult> ExtractCoreAsync(
            Stream stream, string archiveName, string destDir,
            IProgress<OperationProgress> progress, Func<string, Task<int>> conflictCallback,
            CancellationToken token, bool preScanSizes, string password = null)
        {
            return await Task.Run(async () =>
            {
                int failedEntries = 0;
                string firstError = null;

                try
                {
                    string destType = CheckPathType(destDir);
                    if (destType == "file")
                    {
                        string err = "Destination \"" + destDir + "\" is occupied by a file, not a folder.";
                        Log.Warn("FileOperations.Extract: {Reason}", err);
                        return new ExtractResult { Result = OperationResult.Failed, ErrorMessage = err };
                    }
                    if (destType == null)
                    {
                        Log.Info("FileOperations.Extract: creating dest dir {Dir}", destDir);
                        bool ok = CreateDirectoryCompat(destDir);
                        if (!ok)
                        {
                            int errCode = Marshal.GetLastWin32Error();
                            string err = "Could not create destination folder \"" + destDir + "\" (Win32 error " + errCode + ").";
                            Log.Warn("FileOperations.Extract: {Reason}", err);
                            return new ExtractResult { Result = OperationResult.Failed, ErrorMessage = err };
                        }
                    }

                    if (!stream.CanSeek)
                    {
                        string err = "Archive stream is not seekable.";
                        Log.Warn("FileOperations.Extract: {Reason}", err);
                        return new ExtractResult { Result = OperationResult.Failed, ErrorMessage = err };
                    }

                    // The caller may have already read the stream (e.g. to pre-check
                    // uncompressed size) leaving the position at the tail — reset so the
                    // signature sniff at the beginning of the archive works.
                    stream.Seek(0, SeekOrigin.Begin);

// Total counts needed for the % progress; the pre-scan pass costs one
                    // read through the archive headers. For remote RAR/7z each header seeks
                    // the wire connection, so the caller may opt out (filename-only progress).
                    int totalFiles = 0;
                    long totalBytes = 0;
                    if (preScanSizes)
                    {
                        using (var archive = OpenArchive(stream, password))
                        {
                            foreach (var entry in archive.Entries)
                            {
                                if (!entry.IsDirectory)
                                {
                                    totalFiles++;
                                    totalBytes += (long)entry.Size;
                                }
                            }
                        }
}

                        int completedFiles = 0;
                        long completedBytes = 0;
                        bool overwriteAll = conflictCallback == null;

                        // Reset stream for extraction pass
                        stream.Seek(0, SeekOrigin.Begin);
                        var createdDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        var extractBuffer = ArrayPool<byte>.Shared.Rent(ArchiveChunkSize);
                        try
                        {
                        using (var archive2 = OpenArchive(stream, password))
                        {
                            foreach (var entry in archive2.Entries)
                            {
                                if (token.IsCancellationRequested)
                                    return new ExtractResult { Result = OperationResult.Cancelled };

                                if (entry.IsDirectory) continue;

                                // Zip-slip guard: ensure extracted entry stays strictly inside destDir.
                                if (!ArchivePathGuard.TryResolveSafeDestPath(destDir, entry.Key, out string entryDestPath))
                                {
                                    failedEntries++;
                                    if (firstError == null)
                                        firstError = "Skipped unsafe archive entry \"" + entry.Key + "\" (path traversal).";
                                    Log.Warn("Extract: blocked unsafe archive entry path {Key}", entry.Key);
                                    continue;
                                }

                                if (!overwriteAll && conflictCallback != null)
                                {
                                    if (CheckPathType(entryDestPath) == "file")
                                    {
                                        int decision = await conflictCallback(entry.Key);
                                        switch (decision)
                                        {
                                            case 0: // Skip
                                                Log.Dbg("Extract: skipping {File}", entry.Key);
                                                completedFiles++;
                                                completedBytes += (long)entry.Size;
                                                continue;
                                            case 1: // Overwrite this one
                                                Log.Dbg("Extract: overwriting {File}", entry.Key);
                                                break;
                                            case 2: // Overwrite all remaining
                                                Log.Dbg("Extract: overwrite all remaining");
                                                overwriteAll = true;
                                                break;
                                        }
                                    }
                                }

                                progress?.Report(new OperationProgress
                                {
                                    FileName = entry.Key,
                                    PercentComplete = totalFiles > 0 ? (double)completedFiles / totalFiles * 100.0 : -1,
                                    FileIndex = completedFiles,
                                    FileTotal = totalFiles,
                                    BytesCopied = completedBytes,
                                    TotalBytes = totalBytes
                                });

                                // Ensure full parent directory tree exists (cached to skip repeated P/Invokes)
                                string entryParentDir = System.IO.Path.GetDirectoryName(entryDestPath);
                                if (entryParentDir != null && createdDirs.Add(entryParentDir))
                                {
                                    if (CheckPathType(entryParentDir) == null)
                                        EnsureDirectoryTreeCompat(entryParentDir);
                                }

                                // Extract with cancel support via chunked copy
                                bool cancelledEntry = false;
                                using (var entryStream = entry.OpenEntryStream())
                                {
                                    if (entryStream == null)
                                    {
                                        failedEntries++;
                                        if (firstError == null)
                                            firstError = "Cannot open archive entry \"" + entry.Key + "\" for reading.";
                                        Log.Warn("Extract: cannot open entry stream {File}", entry.Key);
                                        continue;
                                    }

                                    using (var writeStream = Win32FileWriteStream.Create(entryDestPath, out int errCode))
                                    {
                                        if (writeStream == null)
                                        {
                                            failedEntries++;
                                            if (firstError == null)
                                                firstError = "Could not create \"" + entryDestPath + "\" (Win32 error " + errCode + "). Check that the destination folder exists and is writable.";
                                            Log.Warn("Extract: cannot create dest file {Path} (Win32 error {Error})", entryDestPath, errCode);
                                            continue;
                                        }

                                        long entryCopied = 0;
                                        long entrySize = (long)entry.Size;
                                        int bytesRead;
                                        var lastReport = Stopwatch.GetTimestamp();

                                        do
                                        {
                                            if (token.IsCancellationRequested)
                                            {
                                                cancelledEntry = true;
                                                break;
                                            }

                                            bytesRead = entryStream.Read(extractBuffer, 0, ArchiveChunkSize);
                                            if (bytesRead > 0)
                                            {
                                                writeStream.Write(extractBuffer, 0, bytesRead);
                                                entryCopied += bytesRead;

                                                long now = Stopwatch.GetTimestamp();
                                                double elapsedMs = (now - lastReport) * 1000.0 / Stopwatch.Frequency;
                                                if (elapsedMs >= 100 || entryCopied >= entrySize)
                                                {
                                                    lastReport = now;
                                                    progress?.Report(new OperationProgress
                                                    {
                                                        FileName = entry.Key,
                                                        PercentComplete = totalFiles > 0 ? (double)(completedFiles) / totalFiles * 100.0 : -1,
                                                        FileIndex = completedFiles,
                                                        FileTotal = totalFiles,
                                                        BytesCopied = completedBytes + entryCopied,
                                                        TotalBytes = totalBytes
                                                    });
                                                }
                                            }
                                        }
                                        while (bytesRead > 0);
                                    }
                                }

                                if (cancelledEntry)
                                {
                                    try { DeleteFileCompat(entryDestPath); } catch { }
                                    return new ExtractResult { Result = OperationResult.Cancelled };
                                }

                                completedFiles++;
                                completedBytes += (long)entry.Size;
                            }
                        }
                        }
                        finally
                        {
                            ArrayPool<byte>.Shared.Return(extractBuffer);
                        }

                    progress?.Report(new OperationProgress
                    {
                        FileName = "",
                        PercentComplete = 100
                    });

                    if (failedEntries > 0)
                    {
                        string err = $"Extraction finished with {failedEntries} failed entr{(failedEntries == 1 ? "y" : "ies")}. " + (firstError ?? "");
                        Log.Warn("FileOperations.Extract: {Reason}", err);
                        return new ExtractResult { Result = OperationResult.Failed, ErrorMessage = err };
                    }

                    return new ExtractResult { Result = OperationResult.Success };
                }
                catch (CryptographicException ex)
                {
                    // Encrypted archive (header or entries) with a missing/wrong password.
                    Log.Warn("FileOperations.Extract: password required for {Archive}: {Error}", archiveName, ex.Message);
                    return new ExtractResult
                    {
                        Result = OperationResult.Failed,
                        PasswordRequired = true,
                        ErrorMessage = "This archive is password-protected. Enter the correct password to continue."
                    };
                }
                catch (Exception ex)
                {
                    Log.Warn("FileOperations.Extract exception", ex);
                    return new ExtractResult
                    {
                        Result = OperationResult.Failed,
                        ErrorMessage = "Archive could not be read: " + ex.Message
                    };
                }
            });
        }

        /// <summary>
        /// Opens an archive stream with optional password support.
        /// SharpCompress takes the password through <see cref="ReaderOptions.Password"/>.
        /// </summary>
        private static IArchive OpenArchive(Stream stream, string password)
        {
            if (string.IsNullOrEmpty(password))
                return ArchiveFactory.Open(stream);

            return ArchiveFactory.Open(stream, new ReaderOptions { Password = password });
        }

        /// <summary>
        /// Uncompressed size of a single non-directory entry inside an archive.
        /// </summary>
        public static async Task<long> GetArchiveEntryUncompressedSizeAsync(
            string archivePath, string internalPath, string password = null)
        {
            return await Task.Run(() =>
            {
                try
                {
                    using (var stream = Win32FileStream.OpenRead(archivePath))
                    {
                        if (stream == null) return 0L;
                        using (var archive = OpenArchive(stream, password))
                        {
                            foreach (var entry in archive.Entries)
                            {
                                if (entry.IsDirectory) continue;
                                if (string.Equals(entry.Key, internalPath, StringComparison.OrdinalIgnoreCase))
                                    return (long)entry.Size;
                            }
                            return 0L;
                        }
                    }
                }
                catch (CryptographicException ex)
                {
                    Log.Warn("FileOperations.GetArchiveEntryUncompressedSize: password required for {Archive}: {Error}",
                        archivePath, ex.Message);
                    return 0;
                }
                catch (Exception ex)
                {
                    Log.Warn("FileOperations.GetArchiveEntryUncompressedSize exception", ex);
                    return 0;
                }
            });
        }

        public static async Task<OperationResult> ExtractFileAsync(
            string archivePath, string internalPath, string destDir,
            Func<string, Task<int>> conflictCallback = null,
            CancellationToken token = default,
            IProgress<OperationProgress> progress = null)
        {
            var extracted = await ExtractFileAsync(archivePath, internalPath, destDir, null,
                conflictCallback, token, progress);
            return extracted.Result;
        }

        /// <summary>
        /// Extracts a single entry from an archive with password support.
        /// The returned result carries PasswordRequired when the archive is
        /// encrypted and the password was missing or wrong (the UI then prompts
        /// for the password and retries).
        /// </summary>
        public static async Task<ExtractFileResult> ExtractFileAsync(
            string archivePath, string internalPath, string destDir, string password,
            Func<string, Task<int>> conflictCallback = null,
            CancellationToken token = default,
            IProgress<OperationProgress> progress = null)
        {
            bool needsPassword = false;
            OperationResult result = await Task.Run(async () =>
            {
                try
                {
                    if (token.IsCancellationRequested) return OperationResult.Cancelled;

                    Log.Info("FileOperations.ExtractFile: {Archive}|{Internal} -> {Dest}",
                        archivePath, internalPath, destDir);

                    if (CheckPathType(destDir) == null)
                        CreateDirectoryCompat(destDir);

                    using (var stream = Win32FileStream.OpenRead(archivePath))
                    {
                        if (stream == null)
                        {
                            Log.Warn("ExtractFile: cannot open archive {Path}", archivePath);
                            return Fail($"Cannot open the archive \"{archivePath}\" for reading.");
                        }

                        using (var archive = OpenArchive(stream, password))
                        {
                            string normalizedInternal = internalPath.Replace('\\', '/').Trim('/');
                            var entry = archive.Entries.FirstOrDefault(e =>
                                !string.IsNullOrEmpty(e.Key) &&
                                string.Equals(e.Key.Replace('\\', '/').Trim('/'), normalizedInternal, StringComparison.OrdinalIgnoreCase));

                            if (entry == null || entry.IsDirectory)
                            {
                                Log.Warn("ExtractFile: entry not found or is directory: {Internal}", internalPath);
                                return Fail($"The item \"{internalPath}\" was not found inside \"{Path.GetFileName(archivePath)}\".");
                            }

                            string fileName = Path.GetFileName(entry.Key);
                            string destPath = Path.Combine(destDir, fileName);

                            if (CheckPathType(destPath) == "file" && conflictCallback != null)
                            {
                                int decision = await conflictCallback(fileName);
                                if (decision == 0)
                                {
                                    Log.Dbg("ExtractFile: skipping {File}", fileName);
                                    return OperationResult.Success;
                                }
                            }

                            // Extract via OpenEntryStream + Win32FileWriteStream (no WriteToDirectory)
                            bool cancelledSingle = false;
                            using (var entryStream = entry.OpenEntryStream())
                            {
                                if (entryStream == null)
                                {
                                    Log.Warn("ExtractFile: cannot open entry stream {File}", internalPath);
                                    return Fail($"Cannot read the entry \"{internalPath}\" inside the archive.");
                                }

                                using (var writeStream = Win32FileWriteStream.Create(destPath, out int err))
                                {
                                    if (writeStream == null)
                                    {
                                        Log.Warn("ExtractFile: cannot create dest file {Path}", destPath);
                                        return Fail($"Cannot create \"{destPath}\" ({Win32ErrorHint(err)}). The destination folder may not exist or may be read-only.");
                                    }

                                    var buffer = ArrayPool<byte>.Shared.Rent(ArchiveChunkSize);
                                    try
                                    {
                                    long entryCopied = 0;
                                    long entrySize = (long)entry.Size;
                                    int bytesRead;
                                    var lastReport = Stopwatch.GetTimestamp();

                                    do
                                    {
                                        if (token.IsCancellationRequested)
                                        {
                                            cancelledSingle = true;
                                            break;
                                        }

                                        bytesRead = entryStream.Read(buffer, 0, ArchiveChunkSize);
                                        if (bytesRead > 0)
                                        {
                                            writeStream.Write(buffer, 0, bytesRead);
                                            entryCopied += bytesRead;

                                            long now = Stopwatch.GetTimestamp();
                                            double elapsedMs = (now - lastReport) * 1000.0 / Stopwatch.Frequency;
                                            if (elapsedMs >= 100 || entryCopied >= entrySize)
                                            {
                                                lastReport = now;
                                                progress?.Report(new OperationProgress
                                                {
                                                    FileName = fileName,
                                                    PercentComplete = entrySize > 0 ? (double)entryCopied / entrySize * 100.0 : -1,
                                                    BytesCopied = entryCopied,
                                                    TotalBytes = entrySize
                                                });
                                            }
                                        }
                                    }
                                    while (bytesRead > 0);
                                    }
                                    finally
                                    {
                                        ArrayPool<byte>.Shared.Return(buffer);
                                    }
                                }
                            }

                            if (cancelledSingle)
                            {
                                try { DeleteFileCompat(destPath); } catch { }
                                return OperationResult.Cancelled;
                            }

                            Log.Info("ExtractFile: extracted {File} -> {Dest}", fileName, destPath);
                        }
                    }

                    return OperationResult.Success;
                }
                catch (CryptographicException ex)
                {
                    needsPassword = true;
                    Log.Warn("FileOperations.ExtractFile: password required for {Archive}: {Error}", archivePath, ex.Message);
                    return Fail("This archive is password-protected. Enter the correct password to continue.");
                }
                catch (Exception ex)
                {
                    Log.Warn("FileOperations.ExtractFile exception", ex);
                    return Fail($"Failed to extract \"{internalPath}\": {ex.Message}");
                }
            });
            return new ExtractFileResult { Result = result, PasswordRequired = needsPassword };
        }

        /// <summary>
        /// Asks the user how to resolve a name collision via the conflict callback.
        /// ReplaceAll → keep the destination path (overwrite); RenameAll → next free "name (N)";
        /// Cancel (or callback failure) → OperationCanceledException so the op aborts cleanly.
        /// </summary>
        private static async Task<string> ResolveConflictAsync(string destPath,
            Func<string, Task<ConflictDecision>> conflict, CancellationToken token)
        {
            ConflictDecision decision;
            try
            {
                decision = await conflict(destPath);
            }
            catch (Exception ex)
            {
                Log.Warn("FileOperations.ResolveConflict: conflict callback failed — aborting", ex);
                decision = ConflictDecision.Cancel;
            }

            switch (decision)
            {
                case ConflictDecision.ReplaceAll:
                    Log.Verb("FileOperations.ResolveConflict: replace {Path}", destPath);
                    return destPath;
                case ConflictDecision.RenameAll:
                    Log.Verb("FileOperations.ResolveConflict: rename {Path}", destPath);
                    return CheckPathType(destPath) == "directory"
                        ? GetUniqueDirectoryPath(destPath)
                        : GetUniqueFilePath(destPath);
                default:
                    Log.Dbg("FileOperations.ResolveConflict: cancelled on {Path}", destPath);
                    token.ThrowIfCancellationRequested();
                    throw new OperationCanceledException(token);
            }
        }

        public static string GetUniqueFilePath(string path)
        {
            if (CheckPathType(path) == null) return path;

            string dir = Path.GetDirectoryName(path);
            string nameNoExt = Path.GetFileNameWithoutExtension(path);
            string ext = Path.GetExtension(path);

            // Detect "file (N)" pattern — increment N instead of nesting
            var match = System.Text.RegularExpressions.Regex.Match(nameNoExt, @"^(.+?)\s*\((\d+)\)$");
            string baseName;
            int startIdx;
            if (match.Success && int.TryParse(match.Groups[2].Value, out int parsed) && parsed < int.MaxValue - 10000)
            {
                baseName = match.Groups[1].Value;
                startIdx = parsed + 1;
            }
            else
            {
                baseName = nameNoExt;
                startIdx = 1;
            }

            int maxAttempts = 10000;
            for (int i = startIdx; i < startIdx + maxAttempts; i++)
            {
                string candidate = Path.Combine(dir, $"{baseName} ({i}){ext}");
                if (CheckPathType(candidate) == null) return candidate;
            }
            return path;
        }

        public static string GetUniqueDirectoryPath(string path)
        {
            if (CheckPathType(path) == null) return path;

            string parent = Path.GetDirectoryName(path);
            string name = Path.GetFileName(path);

            // Detect "folder (N)" pattern — increment N instead of nesting
            var match = System.Text.RegularExpressions.Regex.Match(name, @"^(.+?)\s*\((\d+)\)$");
            string baseName;
            int startIdx;
            if (match.Success && int.TryParse(match.Groups[2].Value, out int parsed) && parsed < int.MaxValue - 10000)
            {
                baseName = match.Groups[1].Value;
                startIdx = parsed + 1;
            }
            else
            {
                baseName = name;
                startIdx = 1;
            }

            int maxAttempts = 10000;
            for (int i = startIdx; i < startIdx + maxAttempts; i++)
            {
                string candidate = Path.Combine(parent, $"{baseName} ({i})");
                if (CheckPathType(candidate) == null) return candidate;
            }
            return path;
        }

        /// <summary>
        /// Returns <paramref name="path"/> when it is free or already a directory, or a
        /// "path (N)" variant when a FILE currently occupies that name. Used by the
        /// extract-to-folder flow so the destination folder never collides with an
        /// existing file (which would otherwise make extraction fail silently).
        /// </summary>
        public static string GetAvailableFolderPath(string path)
        {
            string type = CheckPathType(path);
            if (type != "file") return path;

            string parent = Path.GetDirectoryName(path);
            string name = Path.GetFileName(path);

            var match = System.Text.RegularExpressions.Regex.Match(name, @"^(.+?)\s*\((\d+)\)$");
            string baseName;
            int startIdx;
            if (match.Success && int.TryParse(match.Groups[2].Value, out int parsed) && parsed < int.MaxValue - 10000)
            {
                baseName = match.Groups[1].Value;
                startIdx = parsed + 1;
            }
            else
            {
                baseName = name;
                startIdx = 1;
            }

            for (int i = startIdx; i < startIdx + 10000; i++)
            {
                string candidate = Path.Combine(parent, $"{baseName} ({i})");
                if (CheckPathType(candidate) == null) return candidate;
            }
            return path;
        }

        /// <summary>
        /// Generate a copy name like "file (Copy 1).ext" or "folder (Copy 1)".
        /// Used when pasting in the same directory to avoid overwriting.
        /// </summary>
        public static string GetCopyName(string path)
        {
            if (CheckPathType(path) == null) return path;

            string dir = Path.GetDirectoryName(path);
            string nameNoExt = Path.GetFileNameWithoutExtension(path);
            string ext = Path.GetExtension(path);

            // Detect "file (Copy N)" pattern — increment N instead of nesting
            var match = System.Text.RegularExpressions.Regex.Match(nameNoExt, @"^(.+?)\s*\(Copy\s+(\d+)\)$");
            string baseName;
            int startIdx;
            if (match.Success && int.TryParse(match.Groups[2].Value, out int parsed) && parsed < int.MaxValue - 10000)
            {
                baseName = match.Groups[1].Value;
                startIdx = parsed + 1;
            }
            else
            {
                baseName = nameNoExt;
                startIdx = 1;
            }

            int maxAttempts = 10000;
            for (int i = startIdx; i < startIdx + maxAttempts; i++)
            {
                string candidate = Path.Combine(dir, $"{baseName} (Copy {i}){ext}");
                if (CheckPathType(candidate) == null) return candidate;
            }
            return path;
        }

        private static long GetFileSize(string path)
        {
            try
            {
                var info = new FileInfo(path);
                return info.Exists ? info.Length : 0;
            }
            catch
            {
                return 0;
            }
        }

        public static async Task<OperationResult> CreateFolderAsync(string folderPath)
        {
            return await Task.Run(() =>
            {
                try
                {
                    folderPath = GetUniqueDirectoryPath(folderPath);
                    Log.Info("FileOperations.CreateFolder: {Path}", folderPath);
                    bool ok = CreateDirectoryCompat(folderPath);
                    if (!ok)
                    {
                        int err = Marshal.GetLastWin32Error();
                        Log.Warn("FileOperations.CreateFolder: CreateDirectoryFromAppW failed, Win32 error={Error}", err);
                        return Fail($"Cannot create the folder \"{folderPath}\" ({Win32ErrorHint(err)}).");
                    }
                    return OperationResult.Success;
                }
                catch (Exception ex)
                {
                    Log.Warn("FileOperations.CreateFolder exception", ex);
                    return Fail($"Failed to create the folder \"{folderPath}\": {ex.Message}");
                }
            });
        }

        private static readonly HashSet<string> PreCompressedExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".zip", ".7z", ".rar", ".gz", ".bz2", ".xz", ".zst", ".lz4", ".cab",
            ".mp4", ".mkv", ".m4v", ".webm", ".mov", ".avi", ".wmv",
            ".mp3", ".aac", ".m4a", ".ogg", ".opus", ".flac", ".wma",
            ".jpg", ".jpeg", ".png", ".webp", ".gif", ".heic", ".avif",
            ".chd", ".rvz", ".cso", ".pbp", ".rsn", ".apk", ".msix", ".appx", ".docx", ".xlsx", ".pptx", ".pdf"
        };

        private static System.IO.Compression.CompressionLevel PickZipCompressionLevel(string filePath)
        {
            string ext = Path.GetExtension(filePath);
            return !string.IsNullOrEmpty(ext) && PreCompressedExtensions.Contains(ext)
                ? System.IO.Compression.CompressionLevel.NoCompression
                : System.IO.Compression.CompressionLevel.Fastest;
        }

        private static OperationResult WriteZipStreaming(
            List<(string FullPath, string EntryName, long Size)> entries,
            string zipPath,
            IProgress<OperationProgress> progress,
            CancellationToken token)
        {
            long totalBytes = 0;
            for (int i = 0; i < entries.Count; i++)
                totalBytes += Math.Max(0, entries[i].Size);

            using (var writeStream = Win32FileWriteStream.Create(zipPath, out int writeErr))
            {
                if (writeStream == null)
                {
                    Log.Warn("FileOperations.WriteZipStreaming: cannot create zip file {Path} (Win32 {Err})", zipPath, writeErr);
                    return Fail($"Cannot write the ZIP file \"{zipPath}\" ({Win32ErrorHint(writeErr)}). Check that the destination is writable and has enough free space.");
                }

                var buffer = ArrayPool<byte>.Shared.Rent(ArchiveChunkSize);
                try
                {
                    using (var bufferedOut = new BufferedStream(writeStream, ArchiveChunkSize))
                    using (var zip = new System.IO.Compression.ZipArchive(bufferedOut, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true))
                    {
                        long processedBytes = 0;
                        var lastReport = Stopwatch.GetTimestamp();

                        for (int i = 0; i < entries.Count; i++)
                        {
                            if (token.IsCancellationRequested)
                                throw new OperationCanceledException(token);

                            var item = entries[i];
                            string entryName = item.EntryName.Replace('\\', '/').TrimStart('/');
                            var level = PickZipCompressionLevel(item.FullPath);

                            using (var srcStream = Win32FileStream.OpenRead(item.FullPath))
                            {
                                if (srcStream == null)
                                {
                                    Log.Warn("FileOperations.WriteZipStreaming: cannot read {Path}", item.FullPath);
                                    continue;
                                }

                                var zipEntry = zip.CreateEntry(entryName, level);
                                using (var dstStream = zipEntry.Open())
                                {
                                    int bytesRead;
                                    while ((bytesRead = srcStream.Read(buffer, 0, ArchiveChunkSize)) > 0)
                                    {
                                        if (token.IsCancellationRequested)
                                            throw new OperationCanceledException(token);

                                        dstStream.Write(buffer, 0, bytesRead);
                                        processedBytes += bytesRead;

                                        long now = Stopwatch.GetTimestamp();
                                        double elapsedMs = (now - lastReport) * 1000.0 / Stopwatch.Frequency;
                                        if (elapsedMs >= 100 || processedBytes >= totalBytes)
                                        {
                                            lastReport = now;
                                            progress?.Report(new OperationProgress
                                            {
                                                FileName = entryName,
                                                FileIndex = i + 1,
                                                FileTotal = entries.Count,
                                                BytesCopied = processedBytes,
                                                TotalBytes = totalBytes,
                                                PercentComplete = totalBytes > 0
                                                    ? Math.Min(100.0, (double)processedBytes / totalBytes * 100.0)
                                                    : (double)(i + 1) / Math.Max(1, entries.Count) * 100.0
                                            });
                                        }
                                    }
                                }
                            }
                        }

                        progress?.Report(new OperationProgress
                        {
                            FileName = "Finalizing...",
                            FileIndex = entries.Count,
                            FileTotal = entries.Count,
                            BytesCopied = processedBytes,
                            TotalBytes = totalBytes,
                            PercentComplete = 100.0
                        });
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }
            }

            return OperationResult.Success;
        }

        public static async Task<OperationResult> CreateZipAsync(string sourcePath, string zipPath, IProgress<OperationProgress> progress = null, CancellationToken token = default)
        {
            return await Task.Run(() =>
            {
                try
                {
                    if (token.IsCancellationRequested) return OperationResult.Cancelled;

                    zipPath = GetUniqueFilePath(zipPath);
                    Log.Info("FileOperations.CreateZip: {Source} -> {Zip}", sourcePath, zipPath);
                    var started = DateTime.UtcNow;

                    var pathType = CheckPathType(sourcePath);
                    Log.Info("FileOperations.CreateZip: pathType={Type}", pathType ?? "null");

                    var entries = new List<(string FullPath, string EntryName, long Size)>();
                    if (pathType == "file")
                    {
                        entries.Add((sourcePath, Path.GetFileName(sourcePath), GetFileSizePInvoke(sourcePath)));
                    }
                    else if (pathType == "directory")
                    {
                        var files = EnumerateFilesRecursive(sourcePath);
                        Log.Info("FileOperations.CreateZip: enumerated {Count} files from {Source}", files.Count, sourcePath);
                        string trimmedSource = sourcePath.TrimEnd('\\', '/');
                        foreach (var file in files)
                        {
                            if (token.IsCancellationRequested) return OperationResult.Cancelled;
                            string entryName = file.Substring(trimmedSource.Length + 1);
                            entries.Add((file, entryName, GetFileSizePInvoke(file)));
                        }
                    }
                    else
                    {
                        Log.Warn("FileOperations.CreateZip: source not found {Source}", sourcePath);
                        return Fail($"Source \"{sourcePath}\" was not found, so nothing was zipped.");
                    }

                    var result = WriteZipStreaming(entries, zipPath, progress, token);
                    if (result != OperationResult.Success)
                    {
                        CleanupFailedZip(zipPath);
                        return result;
                    }

                    Log.Info("FileOperations.CreateZip: done — {Zip} ({Size} bytes) in {Ms:0}ms",
                        zipPath, GetFileSizePInvoke(zipPath), (DateTime.UtcNow - started).TotalMilliseconds);
                    return OperationResult.Success;
                }
                catch (OperationCanceledException)
                {
                    Log.Info("FileOperations.CreateZip: cancelled");
                    CleanupFailedZip(zipPath);
                    return OperationResult.Cancelled;
                }
                catch (Exception ex)
                {
                    Log.Warn("FileOperations.CreateZip exception", ex);
                    CleanupFailedZip(zipPath);
                    return Fail($"Failed to create the ZIP \"{zipPath}\": {ex.Message}");
                }
            });
        }

        /// <summary>
        /// Create a ZIP archive from multiple source paths (files and/or directories).
        /// Streams one file handle at a time using native zlib Deflate (Store for already-compressed files).
        /// </summary>
        public static async Task<OperationResult> CreateZipAsync(List<string> sourcePaths, string zipPath, IProgress<OperationProgress> progress = null, CancellationToken token = default)
        {
            return await Task.Run(() =>
            {
                try
                {
                    if (token.IsCancellationRequested) return OperationResult.Cancelled;

                    zipPath = GetUniqueFilePath(zipPath);
                    Log.Info("FileOperations.CreateZip(multi): {Count} sources -> {Zip}", sourcePaths.Count, zipPath);
                    var started = DateTime.UtcNow;

                    var entries = new List<(string FullPath, string EntryName, long Size)>();
                    foreach (var sourcePath in sourcePaths)
                    {
                        if (token.IsCancellationRequested) return OperationResult.Cancelled;
                        var pathType = CheckPathType(sourcePath);
                        Log.Verb("FileOperations.CreateZip(multi): source {Source} type={Type}", sourcePath, pathType ?? "null");
                        if (pathType == "file")
                        {
                            entries.Add((sourcePath, Path.GetFileName(sourcePath), GetFileSizePInvoke(sourcePath)));
                        }
                        else if (pathType == "directory")
                        {
                            foreach (var f in EnumerateFilesRecursive(sourcePath))
                            {
                                string relName = ArchivePathGuard.BuildRelativeZipEntryName(sourcePath, f, includeRootFolderName: true);
                                entries.Add((f, relName, GetFileSizePInvoke(f)));
                            }
                        }
                        else
                        {
                            Log.Warn("FileOperations.CreateZip(multi): source not found {Source}", sourcePath);
                        }
                    }

                    Log.Info("FileOperations.CreateZip(multi): {Count} files to compress", entries.Count);
                    var result = WriteZipStreaming(entries, zipPath, progress, token);
                    if (result != OperationResult.Success)
                    {
                        CleanupFailedZip(zipPath);
                        return result;
                    }

                    Log.Info("FileOperations.CreateZip(multi): done — {Zip} ({Size} bytes) in {Ms:0}ms",
                        zipPath, GetFileSizePInvoke(zipPath), (DateTime.UtcNow - started).TotalMilliseconds);
                    return OperationResult.Success;
                }
                catch (OperationCanceledException)
                {
                    Log.Info("FileOperations.CreateZip(multi): cancelled");
                    CleanupFailedZip(zipPath);
                    return OperationResult.Cancelled;
                }
                catch (Exception ex)
                {
                    Log.Warn("FileOperations.CreateZip(multi) exception", ex);
                    CleanupFailedZip(zipPath);
                    return Fail($"Failed to create the ZIP \"{zipPath}\": {ex.Message}");
                }
            });
        }

        /// <summary>
        /// Read all bytes from a file using Win32 P/Invoke (Xbox-safe).
        /// </summary>
        private static byte[] ReadAllBytesWin32(string filePath)
        {
            using (var stream = Win32FileStream.OpenRead(filePath))
            {
                if (stream == null) return null;
                byte[] data = new byte[stream.Length];
                int offset = 0;
                int remaining = data.Length;
                while (remaining > 0)
                {
                    int read = stream.Read(data, offset, remaining);
                    if (read == 0) break;
                    offset += read;
                    remaining -= read;
                }
                return data;
            }
        }

        /// <summary>
        /// Recursively list all files and folders under path.
        /// Returns (files, folderCount). For a single file, returns just that file.
        /// </summary>
        public static async Task<(List<string> entries, int folderCount)> ListRecursiveAsync(string path)
        {
            return await Task.Run(() =>
            {
                var entries = new List<string>();
                int folderCount = 0;

                try
                {
                    var pathType = CheckPathType(path);
                    if (pathType == "file")
                    {
                        entries.Add(path);
                    }
                    else if (pathType == "directory")
                    {
                        entries.Add(path + "\\");
                        folderCount++;
                        ListDirectoryRecursive(path, entries, ref folderCount);
                    }
                }
                catch (Exception ex)
                {
                    Log.Warn("FileOperations.ListRecursiveAsync error", ex);
                }

                return (entries, folderCount);
            });
        }

        private static void ListDirectoryRecursive(string rootDir, List<string> entries, ref int folderCount)
        {
            var stack = new Stack<string>();
            stack.Push(rootDir);

            while (stack.Count > 0)
            {
                string dir = stack.Pop();
                try
                {
                    IntPtr hFind = FindFirstCompat(dir + "\\*", out WIN32_FIND_DATA findData);
                    if (hFind == new IntPtr(-1)) continue;

                    try
                    {
                        do
                        {
                            if (findData.cFileName == "." || findData.cFileName == "..") continue;
                            string fullPath = dir + "\\" + findData.cFileName;
                            bool isDir = (findData.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) != 0;
                            bool isReparse = (findData.dwFileAttributes & FILE_ATTRIBUTE_REPARSE_POINT) != 0;
                            if (isDir)
                            {
                                entries.Add(fullPath + "\\");
                                folderCount++;
                                if (!isReparse)
                                    stack.Push(fullPath);
                            }
                            else
                            {
                                entries.Add(fullPath);
                            }
                        }
                        while (FindNextFileW(hFind, out findData));
                    }
                    finally
                    {
                        FindClose(hFind);
                    }
                }
                catch (Exception ex)
                {
                    Log.Warn("FileOperations.ListDirectoryRecursive: {Dir} error", ex, dir);
                }
            }
        }
    }
}



