using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using XFiles.FileSystem;
using XFiles.Settings;

namespace XFiles
{
    public static class Log
    {
        private const uint GENERIC_READ = 0x80000000;
        private const uint FILE_SHARE_READ = 0x00000001;
        private const uint FILE_SHARE_WRITE = 0x00000002;
        private const uint FILE_SHARE_DELETE = 0x00000004;
        private const uint OPEN_EXISTING = 3;
        private const uint FILE_ATTRIBUTE_NORMAL = 128;
        private static readonly IntPtr INVALID_HANDLE_VALUE = new IntPtr(-1);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool ReadFile(
            IntPtr hFile, byte[] lpBuffer, uint nNumberOfBytesToRead,
            out uint lpNumberOfBytesRead, IntPtr lpOverlapped);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetFileSizeEx(IntPtr hFile, out long lpFileSize);

        [DllImport("kernel32.dll")]
        private static extern bool CloseHandle(IntPtr hObject);

        private static Logger _logger;
        private static LoggingLevelSwitch _levelSwitch;
        private static string _currentLogFile;
        private static string _portableLogsDirectory;
        private const int MaxArchivedSessions = 5;
        private const string ActiveLogFile = "xfiles.log";
        private const string FileTemplate = "[{Timestamp:yyyy-MM-dd HH:mm:ss.fff} {Level:u3}] {Message:lj}{NewLine}{Exception}";

        public static Logger Logger => _logger;

        public static void Init()
        {
            string logsDir = LocalLogsDirectory;
            Directory.CreateDirectory(logsDir);

            ArchivePreviousSession(logsDir);
            CleanupOldLogs(logsDir);

            _currentLogFile = Path.Combine(logsDir, ActiveLogFile);

            _levelSwitch = new LoggingLevelSwitch(LogEventLevel.Information);

            var config = new LoggerConfiguration()
                .MinimumLevel.ControlledBy(_levelSwitch)
                .WriteTo.Debug(
                    outputTemplate: "[{Timestamp:HH:mm:ss.fff} {Level:u3}] {Message:lj}{NewLine}{Exception}")
                .WriteTo.File(_currentLogFile, outputTemplate: FileTemplate, shared: true);

            Exception portableLogError = null;
            if (ProfileStorage.PortableRoot != null)
            {
                string portableDir = Path.Combine(ProfileStorage.PortableRoot, "logs");
                try
                {
                    if (!Directory.Exists(portableDir))
                    {
                        Directory.CreateDirectory(portableDir);
                        foreach (var archive in Directory.EnumerateFiles(logsDir, "xfiles-*.log*"))
                            File.Copy(archive, Path.Combine(portableDir, Path.GetFileName(archive)));
                    }
                    ArchivePreviousSession(portableDir);
                    CleanupOldLogs(portableDir);
                    string path = Path.Combine(portableDir, ActiveLogFile);
                    using (new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite)) { }
                    config.WriteTo.Logger(sub => sub.MinimumLevel.Verbose()
                        .WriteTo.File(path, outputTemplate: FileTemplate, shared: true));
                    _portableLogsDirectory = portableDir;
                }
                catch (Exception ex)
                {
                    portableLogError = ex;
                }
            }

            _logger = config.CreateLogger();
            if (portableLogError != null)
                Warn("Log.Init: could not mirror logs to the external drive", portableLogError);
            _logger.Information("Log system initialized. File: {File}", _currentLogFile);
        }

        private static void ArchivePreviousSession(string logsDir)
        {
            try
            {
                string activeFile = Path.Combine(logsDir, ActiveLogFile);
                if (File.Exists(activeFile) && new FileInfo(activeFile).Length > 0)
                {
                    string archiveName = $"xfiles-{DateTime.Now:yyyyMMdd-HHmmss}-prev.log";
                    string archivePath = Path.Combine(logsDir, archiveName);
                    File.Move(activeFile, archivePath);
                    CompressLogFile(archivePath);
                }

                string legacyFile = Path.Combine(logsDir, "xfiles-.log");
                if (File.Exists(legacyFile) && new FileInfo(legacyFile).Length > 0)
                {
                    string archiveName = $"xfiles-{DateTime.Now:yyyyMMdd-HHmmss}-legacy.log";
                    string archivePath = Path.Combine(logsDir, archiveName);
                    File.Move(legacyFile, archivePath);
                    CompressLogFile(archivePath);
                }
            }
            catch { }
        }

        private static void CompressLogFile(string logPath)
        {
            try
            {
                string gzPath = logPath + ".gz";
                using (var inFile = File.OpenRead(logPath))
                using (var outFile = File.Create(gzPath))
                using (var gz = new GZipStream(outFile, CompressionLevel.Optimal))
                {
                    inFile.CopyTo(gz);
                }
                File.Delete(logPath);
            }
            catch { }
        }

        public static void CompressExistingLogs()
        {
            try
            {
                string logsDir = GetLogsDirectory();
                if (!Directory.Exists(logsDir)) return;
                foreach (var f in Directory.GetFiles(logsDir, "xfiles-*.log"))
                {
                    CompressLogFile(f);
                }
            }
            catch { }
        }

        private static void CleanupOldLogs(string logsDir)
        {
            try
            {
                var files = Directory.GetFiles(logsDir, "xfiles-*.log")
                    .Concat(Directory.GetFiles(logsDir, "xfiles-*.log.gz"))
                    .OrderByDescending(f => new FileInfo(f).LastWriteTime)
                    .Skip(MaxArchivedSessions)
                    .ToArray();
                foreach (var f in files)
                {
                    try { File.Delete(f); } catch { }
                }
            }
            catch { }
        }

        public static void SetLogLevel(string level)
        {
            if (_levelSwitch == null) return;
            if (Enum.TryParse<LogEventLevel>(level, true, out var logLevel))
            {
                _levelSwitch.MinimumLevel = logLevel;
                _logger?.Information("Log level changed to {Level}", logLevel);
            }
        }

        public static string GetCurrentLevel()
        {
            return _levelSwitch?.MinimumLevel.ToString() ?? "Information";
        }

        public static void Verb(string message, params object[] args)
        {
            if (_logger == null) return;
            _logger.Verbose(message, args);
        }

        public static void Dbg(string message, params object[] args)
        {
            if (_logger == null) return;
            _logger.Debug(message, args);
        }

        public static void Info(string message, params object[] args)
        {
            if (_logger == null) return;
            _logger.Information(message, args);
        }

        public static void Warn(string message, params object[] args)
        {
            if (_logger == null) return;
            _logger.Warning(message, args);
        }

        public static void Warn(string message, Exception ex, params object[] args)
        {
            if (_logger == null) return;
            _logger.Warning(ex, message, args);
        }

        public static void Err(string message, Exception ex = null, params object[] args)
        {
            if (_logger == null) return;
            if (ex != null)
                _logger.Error(ex, message, args);
            else
                _logger.Error(message, args);
        }

        private static string LocalLogsDirectory => Path.Combine(ProfileStorage.LocalRoot, "logs");

        public static string GetLogsDirectory() =>
            Directory.Exists(_portableLogsDirectory) ? _portableLogsDirectory : LocalLogsDirectory;

        public static string GetCurrentLogPath()
        {
            if (_portableLogsDirectory != null)
            {
                string portableFile = Path.Combine(_portableLogsDirectory, ActiveLogFile);
                if (File.Exists(portableFile)) return portableFile;
            }
            return _currentLogFile;
        }

        private static string ReadFileWin32(string path)
        {
            IntPtr hFile = NativeFs.OpenFile(path, GENERIC_READ,
                FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
                OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, out _, out int error);
            if (hFile == INVALID_HANDLE_VALUE)
                return $"[Could not open: {error}]";

            try
            {
                if (!GetFileSizeEx(hFile, out long fileSize))
                    return "[Could not get file size]";

                int size = (int)Math.Min(fileSize, 4 * 1024 * 1024);
                if (size <= 0) return string.Empty;

                byte[] buf = new byte[size];
                uint totalRead = 0;
                while (totalRead < size)
                {
                    uint chunk = (uint)(size - totalRead);
                    if (!ReadFile(hFile, buf, chunk, out uint bytesRead, IntPtr.Zero) || bytesRead == 0)
                        break;
                    totalRead += bytesRead;
                }
                return System.Text.Encoding.UTF8.GetString(buf, 0, (int)totalRead);
            }
            finally
            {
                CloseHandle(hFile);
            }
        }

        private static string ReadFileGzWin32(string path)
        {
            IntPtr hFile = NativeFs.OpenFile(path, GENERIC_READ,
                FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
                OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, out _, out int error);
            if (hFile == INVALID_HANDLE_VALUE)
                return $"[Could not open: {error}]";

            try
            {
                if (!GetFileSizeEx(hFile, out long fileSize))
                    return "[Could not get file size]";

                int size = (int)Math.Min(fileSize, 4 * 1024 * 1024);
                if (size <= 0) return string.Empty;

                byte[] buf = new byte[size];
                uint totalRead = 0;
                while (totalRead < size)
                {
                    uint chunk = (uint)(size - totalRead);
                    if (!ReadFile(hFile, buf, chunk, out uint bytesRead, IntPtr.Zero) || bytesRead == 0)
                        break;
                    totalRead += bytesRead;
                }

                using (var ms = new MemoryStream(buf, 0, (int)totalRead))
                using (var gz = new GZipStream(ms, CompressionMode.Decompress))
                using (var reader = new StreamReader(gz, System.Text.Encoding.UTF8))
                {
                    return reader.ReadToEnd();
                }
            }
            finally
            {
                CloseHandle(hFile);
            }
        }

        public static void ClearAllLogs()
        {
            ClearArchivedLogs(LocalLogsDirectory);
            if (_portableLogsDirectory != null)
                ClearArchivedLogs(_portableLogsDirectory);
        }

        private static void ClearArchivedLogs(string logsDir)
        {
            if (!Directory.Exists(logsDir)) return;
            try
            {
                foreach (var file in Directory.EnumerateFiles(logsDir, "xfiles-*.log")
                    .Concat(Directory.EnumerateFiles(logsDir, "xfiles-*.log.gz")))
                    File.Delete(file);
                Info("Log.ClearAllLogs: cleared archives in {Path}", logsDir);
            }
            catch (Exception ex)
            {
                Warn("Log.ClearAllLogs: could not clear archives in {Path}", ex, logsDir);
                throw;
            }
        }

        public static string GetAllLogContent()
        {
            string logPath = GetCurrentLogPath();
            if (logPath == null) return "No log files found.";
            try
            {
                return ReadFileWin32(logPath);
            }
            catch (Exception ex)
            {
                return $"[Could not read: {ex.Message}]";
            }
        }

        public static string GetAllSessionsContent()
        {
            string logsDir = GetLogsDirectory();
            if (!Directory.Exists(logsDir)) return "No logs directory found.";
            var files = Directory.GetFiles(logsDir, "xfiles*.log")
                .Concat(Directory.GetFiles(logsDir, "xfiles*.log.gz"))
                .OrderByDescending(f => new FileInfo(f).LastWriteTime)
                .ToArray();
            if (files.Length == 0) return "No log files found.";
            Log.Info("GetAllSessionsContent: found {Count} log files in {Dir}", files.Length, logsDir);
            var sb = new System.Text.StringBuilder();
            foreach (var file in files)
            {
                string name = Path.GetFileName(file);
                Log.Info("GetAllSessionsContent: reading {File}", name);
                sb.AppendLine($"=== {name} ===");
                try
                {
                    if (name.EndsWith(".gz", StringComparison.OrdinalIgnoreCase))
                        sb.AppendLine(ReadFileGzWin32(file));
                    else
                        sb.AppendLine(ReadFileWin32(file));
                }
                catch (Exception ex)
                {
                    sb.AppendLine($"[Could not read: {ex.Message}]");
                }
                sb.AppendLine();
            }
            string result = sb.ToString();
            const int MaxShareBytes = 3 * 1024 * 1024;
            if (result.Length > MaxShareBytes)
            {
                Log.Info("GetAllSessionsContent: truncating {Total} chars to {Max} chars", result.Length, MaxShareBytes);
                result = result.Substring(0, MaxShareBytes);
            }
            return result;
        }

        public static void CloseAndFlush()
        {
            _logger?.Information("Log system shutting down");
            _logger?.Dispose();
            _logger = null;
        }
    }
}
