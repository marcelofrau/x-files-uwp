using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using SharpCompress.Archives;
using SharpCompress.Common;
using SharpCompress.Readers;

namespace XFiles.FileSystem
{
    /// <summary>
    /// Outcome of an archive open attempt — tells the UI whether to prompt for
    /// a password or to report a generic failure.
    /// </summary>
    public enum ArchiveOpenStatus
    {
        /// <summary>Archive opened.</summary>
        Ok = 0,

        /// <summary>Archive is encrypted and the password is missing or wrong.</summary>
        PasswordRequired = 1,

        /// <summary>Archive could not be opened (missing, empty, corrupt, unsupported).</summary>
        Failed = 2
    }

    // Archive parsing is synchronous. Bound new reads and seeks during indexing;
    // an already running I/O call still uses the transport's own timeout.
    internal sealed class ArchiveReadBudget : Stream
    {
        private readonly Stream _stream;
        private readonly TimeSpan _limit;
        private readonly Stopwatch _elapsed = Stopwatch.StartNew();
        private bool _disposed;

        public ArchiveReadBudget(Stream stream, TimeSpan limit)
        {
            _stream = stream;
            _limit = limit;
        }

        public void Complete() { CheckTime(); _elapsed.Stop(); }
        private void CheckTime()
        {
            if (_elapsed.IsRunning && _elapsed.Elapsed >= _limit)
                throw new TimeoutException("Timed out reading archive headers.");
        }

        public override bool CanRead => _stream.CanRead;
        public override bool CanSeek => _stream.CanSeek;
        public override bool CanWrite => false;
        public override long Length => _stream.Length;
        public override long Position { get => _stream.Position; set => Seek(value, SeekOrigin.Begin); }
        public override int Read(byte[] buffer, int offset, int count) { CheckTime(); return _stream.Read(buffer, offset, count); }
        public override long Seek(long offset, SeekOrigin origin) { CheckTime(); return _stream.Seek(offset, origin); }
        public override void Flush() => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            if (disposing && !_disposed)
            {
                _disposed = true;
                _stream.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    /// <summary>
    /// Browse compressed archives (zip/7z/rar) as virtual folders.
    /// Uses SharpCompress for format-agnostic reading.
    ///
    /// Encrypted archives: the password is supplied by the caller (or cached
    /// from an earlier successful open) and passed to SharpCompress through
    /// <see cref="ReaderOptions.Password"/>. 7z/rar with an encrypted header
    /// fail at open time; zip entries fail when their stream is opened.
    /// </summary>
    public class ArchiveBrowser : IDisposable
    {
        private sealed class ArchiveIndex
        {
            public readonly Dictionary<string, IArchiveEntry> EntriesByPath =
                new Dictionary<string, IArchiveEntry>(StringComparer.OrdinalIgnoreCase);
            public readonly List<(string path, bool isDir, long size, DateTimeOffset? modified)> AllEntryPaths =
                new List<(string path, bool isDir, long size, DateTimeOffset? modified)>();
            public readonly HashSet<string> AllDirs =
                new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            public bool HasEncryptedFiles;
            public bool HasPassword;
        }

        private readonly Dictionary<string, IArchive> _archiveCache = new Dictionary<string, IArchive>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<IArchive, ArchiveIndex> _indexCache = new Dictionary<IArchive, ArchiveIndex>();

        /// <summary>
        /// Passwords entered by the user, keyed by archive path. Kept in memory
        /// only (never logged, never persisted) so a second operation on the
        /// same archive does not prompt again.
        /// </summary>
        private readonly Dictionary<string, string> _passwords = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        private readonly object _lock = new object();

        /// <summary>
        /// Check if file is a supported archive by extension.
        /// </summary>
        public static bool IsArchiveFile(string filePath)
        {
            if (string.IsNullOrEmpty(filePath)) return false;
            string ext = Path.GetExtension(filePath);
            return string.Equals(ext, ".zip", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(ext, ".7z", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(ext, ".rar", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(ext, ".rsn", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Remember the password for an archive so later operations on it do not
        /// prompt again. Pass null/empty to forget it.
        /// </summary>
        public void SetPassword(string archivePath, string password)
        {
            if (string.IsNullOrEmpty(archivePath)) return;
            lock (_lock)
            {
                if (string.IsNullOrEmpty(password))
                    _passwords.Remove(archivePath);
                else
                    _passwords[archivePath] = password;
            }
        }

        public void ClearPassword(string archivePath)
        {
            if (string.IsNullOrEmpty(archivePath)) return;
            lock (_lock)
            {
                _passwords.Remove(archivePath);
                EvictArchiveLocked(archivePath);
            }
        }

        private void EvictArchiveLocked(string archivePath)
        {
            string pwdPrefix = archivePath + "|pwd:";
            var keysToRemove = new List<string>();
            foreach (var key in _archiveCache.Keys)
            {
                if (string.Equals(key, archivePath, StringComparison.OrdinalIgnoreCase) ||
                    key.StartsWith(pwdPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    keysToRemove.Add(key);
                }
            }

            foreach (var key in keysToRemove)
            {
                if (_archiveCache.TryGetValue(key, out IArchive arch))
                {
                    _archiveCache.Remove(key);
                    _indexCache.Remove(arch);
                    try { arch.Dispose(); } catch { }
                }
            }
        }

        /// <summary>
        /// List entries (files and folders) at internal path within archive.
        /// internalPath == "" lists archive root.
        /// Handles archives both with and without explicit directory entries
        /// by inferring directories from file paths.
        /// Returns an empty list when the archive cannot be opened.
        /// </summary>
        public IReadOnlyList<FileEntry> ListEntries(string archivePath, string internalPath)
        {
            return ListEntriesCore(archivePath, internalPath, null, out ArchiveOpenStatus _);
        }

        /// <summary>
        /// List entries with password support. <paramref name="status"/> reports
        /// whether the archive needed a password (missing or wrong) so the caller
        /// can prompt and retry.
        /// </summary>
        public IReadOnlyList<FileEntry> ListEntries(
            string archivePath, string internalPath, string password, out ArchiveOpenStatus status)
        {
            return ListEntriesCore(archivePath, internalPath, password, out status);
        }

        private IReadOnlyList<FileEntry> ListEntriesCore(
            string archivePath, string internalPath, string password, out ArchiveOpenStatus status)
        {
            status = ArchiveOpenStatus.Ok;
            var entries = new List<FileEntry>();

            IArchive archive = GetOrCreateArchive(archivePath, password, out status);
            if (archive == null) return entries;

            try
            {
                internalPath = NormalizeInternalPath(internalPath);
                ArchiveIndex idx = GetIndex(archive);
                if (idx.HasEncryptedFiles && !idx.HasPassword)
                    status = ArchiveOpenStatus.PasswordRequired;
                var allEntryPaths = idx.AllEntryPaths;
                var allDirs = idx.AllDirs;

                // Now list items at the requested level
                var seenEntries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                // Add directories at this level
                foreach (string dirPath in allDirs)
                {
                    string normalizedDir = dirPath.TrimEnd('/');
                    string parentDir = GetParentPath(normalizedDir);
                    string dirName = GetFileName(normalizedDir);

                    if (string.IsNullOrEmpty(dirName)) continue;

                    bool matches;
                    if (string.IsNullOrEmpty(internalPath))
                    {
                        matches = string.IsNullOrEmpty(parentDir);
                    }
                    else
                    {
                        matches = string.Equals(parentDir, internalPath, StringComparison.OrdinalIgnoreCase);
                    }

                    if (!matches) continue;

                    if (seenEntries.Add(dirName))
                    {
                        entries.Add(new FileEntry
                        {
                            Name = dirName,
                            SizeBytes = 0,
                            IsDirectory = true,
                            FullPath = $"{archivePath}|{normalizedDir}",
                            ArchiveRootPath = archivePath,
                            ArchiveInternalPath = normalizedDir
                        });
                    }
                }

                // Add files at this level
                foreach (var item in allEntryPaths)
                {
                    if (item.isDir) continue;

                    string entryDir = GetParentPath(item.path);
                    string fileName = GetFileName(item.path);

                    bool matches;
                    if (string.IsNullOrEmpty(entryDir))
                    {
                        matches = string.IsNullOrEmpty(internalPath);
                    }
                    else
                    {
                        matches = string.Equals(entryDir, internalPath, StringComparison.OrdinalIgnoreCase);
                    }

                    if (!matches) continue;

                    if (seenEntries.Add(fileName))
                    {
                        entries.Add(new FileEntry
                        {
                            Name = fileName,
                            SizeBytes = item.size,
                            LastModified = item.modified,
                            IsDirectory = false,
                            FullPath = $"{archivePath}|{item.path}",
                            ArchiveRootPath = archivePath,
                            ArchiveInternalPath = item.path
                        });
                    }
                }

                entries = entries
                    .OrderBy(e => e.IsDirectory ? 0 : 1)
                    .ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                Log.Dbg("ArchiveBrowser.ListEntries: archive={Archive} internal={Internal} count={Count}",
                    archivePath, internalPath ?? "", entries.Count);
            }
            catch (CryptographicException ex)
            {
                status = ArchiveOpenStatus.PasswordRequired;
                Log.Dbg("ArchiveBrowser.ListEntries: password required for {Archive}: {Error}", archivePath, ex.Message);
                return new List<FileEntry>();
            }
            catch (Exception ex)
            {
                Log.Dbg("ArchiveBrowser.ListEntries failed: {Error}", ex.Message);
                if (status == ArchiveOpenStatus.Ok) status = ArchiveOpenStatus.Failed;
            }

            return entries;
        }

        private static string GetParentPath(string path)
        {
            if (string.IsNullOrEmpty(path)) return "";
            int lastSlash = path.LastIndexOf('/');
            return lastSlash >= 0 ? path.Substring(0, lastSlash) : "";
        }

        /// <summary>
        /// Recursive stats (file count, folder count, total bytes) for the entry
        /// subtree under <paramref name="internalPath"/> — computed entirely from
        /// the in-memory entry list, zero I/O. Returns all-zeroes when the archive
        /// cannot be opened.
        /// </summary>
        public ArchiveSubtreeStats.Stats ComputeSubtreeStats(string archivePath, string internalPath, string password = null)
        {
            IArchive archive = GetOrCreateArchive(archivePath, password, out ArchiveOpenStatus _);
            if (archive == null) return default;

            try
            {
                string normalized = string.IsNullOrEmpty(internalPath)
                    ? ""
                    : internalPath.Replace('\\', '/').Trim('/');

                ArchiveIndex idx = GetIndex(archive);
                var flat = new List<(string path, bool isDir, long size)>(idx.AllEntryPaths.Count);
                foreach (var item in idx.AllEntryPaths)
                {
                    flat.Add((item.path, item.isDir, item.size));
                }

                var stats = ArchiveSubtreeStats.Compute(flat, normalized);
                Log.Dbg("ArchiveBrowser.ComputeSubtreeStats: archive={Archive} internal={Internal} files={Files} folders={Folders} bytes={Bytes}",
                    archivePath, normalized, stats.FileCount, stats.FolderCount, stats.TotalBytes);
                return stats;
            }
            catch (Exception ex)
            {
                Log.Warn("ArchiveBrowser.ComputeSubtreeStats failed: {Error}", ex.Message);
                return default;
            }
        }

        private static string GetFileName(string path)
        {
            if (string.IsNullOrEmpty(path)) return "";
            int lastSlash = path.LastIndexOf('/');
            return lastSlash >= 0 ? path.Substring(lastSlash + 1) : path;
        }

        /// <summary>
        /// List subdirectories at internal path within archive.
        /// </summary>
        public IReadOnlyList<FileEntry> ListDirectories(string archivePath, string internalPath, string password = null)
        {
            var dirs = new List<FileEntry>();
            IArchive archive = GetOrCreateArchive(archivePath, password, out ArchiveOpenStatus _);
            if (archive == null) return dirs;

            try
            {
                internalPath = NormalizeInternalPath(internalPath);
                ArchiveIndex idx = GetIndex(archive);
                var seenDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                foreach (string dirPath in idx.AllDirs)
                {
                    string normalizedDir = dirPath.TrimEnd('/');
                    string parentDir = GetParentPath(normalizedDir);
                    string dirName = GetFileName(normalizedDir);
                    if (string.IsNullOrEmpty(dirName)) continue;

                    bool matchesPath = string.IsNullOrEmpty(internalPath)
                        ? string.IsNullOrEmpty(parentDir)
                        : string.Equals(parentDir, internalPath, StringComparison.OrdinalIgnoreCase);

                    if (!matchesPath) continue;
                    if (!seenDirs.Add(dirName)) continue;

                    dirs.Add(new FileEntry
                    {
                        Name = dirName,
                        SizeBytes = 0,
                        IsDirectory = true,
                        FullPath = $"{archivePath}|{normalizedDir}",
                        ArchiveRootPath = archivePath,
                        ArchiveInternalPath = normalizedDir
                    });
                }

                dirs = dirs.OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase).ToList();

                Log.Dbg("ArchiveBrowser.ListDirectories: archive={Archive} internal={Internal} count={Count}",
                    archivePath, internalPath ?? "", dirs.Count);
            }
            catch (Exception ex)
            {
                Log.Dbg("ArchiveBrowser.ListDirectories failed: {Error}", ex.Message);
            }

            return dirs;
        }

        /// <summary>
        /// Open a read stream for a specific entry inside the archive.
        /// Used by FilePreviewService for text/image preview.
        /// Returns null when the archive/entry cannot be opened.
        /// </summary>
        public Stream OpenEntryStream(string archivePath, string internalEntryPath)
        {
            return OpenEntryStreamCore(archivePath, internalEntryPath, null, out ArchiveOpenStatus _);
        }

        /// <summary>
        /// Open a read stream with password support. <paramref name="status"/>
        /// reports PasswordRequired when the entry is encrypted and the password
        /// is missing or wrong (the caller then prompts and retries).
        /// </summary>
        public Stream OpenEntryStream(
            string archivePath, string internalEntryPath, string password, out ArchiveOpenStatus status)
        {
            return OpenEntryStreamCore(archivePath, internalEntryPath, password, out status);
        }

        private Stream OpenEntryStreamCore(
            string archivePath, string internalEntryPath, string password, out ArchiveOpenStatus status)
        {
            status = ArchiveOpenStatus.Ok;

            IArchive archive = GetOrCreateArchive(archivePath, password, out status);
            if (archive == null) return null;

            lock (_lock)
            {
                try
                {
                    // Normalize path
                    internalEntryPath = internalEntryPath.Replace('\\', '/').Trim('/');

                    // Find the entry via cached O(1) index
                    ArchiveIndex idx = GetIndex(archive);
                    if (!idx.EntriesByPath.TryGetValue(internalEntryPath, out IArchiveEntry entry) || entry == null)
                    {
                        Log.Warn("ArchiveBrowser.OpenEntryStream: entry not found: {Path}", internalEntryPath);
                        status = ArchiveOpenStatus.Failed;
                        return null;
                    }

                    Log.Info("ArchiveBrowser.OpenEntryStream: {Path} size={Size}", internalEntryPath, entry.Size);
                    return entry.OpenEntryStream();
                }
                catch (CryptographicException ex)
                {
                    // Encrypted entry: the archive opened (names are visible) but the
                    // content needs the password. Evict any bad password cache entry.
                    status = ArchiveOpenStatus.PasswordRequired;
                    if (!string.IsNullOrEmpty(password))
                    {
                        string badKey = CacheKey(archivePath, password);
                        if (_archiveCache.TryGetValue(badKey, out IArchive badArch))
                        {
                            _archiveCache.Remove(badKey);
                            _indexCache.Remove(badArch);
                            try { badArch.Dispose(); } catch { }
                        }
                    }
                    Log.Dbg("ArchiveBrowser.OpenEntryStream: password required for {Path}: {Error}", internalEntryPath, ex.Message);
                    return null;
                }
                catch (Exception ex)
                {
                    Log.Dbg("ArchiveBrowser.OpenEntryStream failed: {Error}", ex.Message);
                    if (status == ArchiveOpenStatus.Ok) status = ArchiveOpenStatus.Failed;
                    return null;
                }
            }
        }

        /// <summary>
        /// Check if path points to an entry inside an archive.
        /// Format: "archivePath|internalPath"
        /// </summary>
        public static bool IsArchiveEntryPath(string fullPath)
        {
            return fullPath != null && fullPath.Contains("|");
        }

        /// <summary>
        /// Parse an archive entry path into archive path and internal path.
        /// </summary>
        public static void ParseArchiveEntryPath(string fullPath, out string archivePath, out string internalPath)
        {
            if (fullPath == null || !fullPath.Contains("|"))
            {
                archivePath = null;
                internalPath = null;
                return;
            }

            int pipeIndex = fullPath.IndexOf('|');
            archivePath = fullPath.Substring(0, pipeIndex);
            internalPath = fullPath.Substring(pipeIndex + 1);
        }

        /// <summary>
        /// Registers an already-open stream as the archive for a virtual key
        /// (e.g. a remote SMB file). The stream must be seekable; the archive is
        /// opened lazily and cached under <paramref name="archiveKey"/> so later
        /// ListEntries/OpenEntryStream calls resolve through the cache. On success
        /// the caller must NOT dispose the stream — SharpCompress owns it for the
        /// archive's lifetime. On failure (or cache hit) the stream is disposed here.
        /// </summary>
        public bool TryOpenArchiveFromStream(string archiveKey, Stream stream)
        {
            return TryOpenArchiveFromStream(archiveKey, stream, null, out ArchiveOpenStatus _);
        }

        /// <summary>
        /// Registers an already-open stream as the archive for a virtual key with
        /// password support. <paramref name="status"/> reports PasswordRequired
        /// when the archive has an encrypted header.
        /// </summary>
        public bool TryOpenArchiveFromStream(
            string archiveKey, Stream stream, string password, out ArchiveOpenStatus status)
        {
            status = ArchiveOpenStatus.Failed;
            if (stream == null) return false;
            if (TryGetCachedArchive(archiveKey, ref password, out _))
            {
                DisposeArchiveResource(stream);
                status = ArchiveOpenStatus.Ok;
                return true;
            }

            return OpenAndCacheArchive(archiveKey, stream, password, out status, allowLockedListing: false) != null;
        }

        public void Dispose()
        {
            lock (_lock)
            {
                foreach (var archive in _archiveCache.Values)
                {
                    try { archive.Dispose(); } catch { }
                }
                _archiveCache.Clear();
                _indexCache.Clear();
                _passwords.Clear();
            }
        }

        private ArchiveIndex GetIndex(IArchive archive)
        {
            lock (_lock)
                return _indexCache[archive];
        }

        private static ArchiveIndex BuildIndex(IArchive archive)
        {
            var idx = new ArchiveIndex();
            var explicitDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in archive.Entries)
            {
                string entryPath = entry.Key;
                if (string.IsNullOrEmpty(entryPath)) continue;

                entryPath = entryPath.Replace('\\', '/').Trim('/');
                if (string.IsNullOrEmpty(entryPath)) continue;

                idx.AllEntryPaths.Add((entryPath, entry.IsDirectory, (long)entry.Size, entry.LastModifiedTime));
                idx.HasEncryptedFiles |= !entry.IsDirectory && entry.IsEncrypted;

                if (entry.IsDirectory)
                {
                    explicitDirs.Add(entryPath.TrimEnd('/'));
                }
                else if (!idx.EntriesByPath.ContainsKey(entryPath))
                {
                    idx.EntriesByPath[entryPath] = entry;
                }
            }

            var inferredDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in idx.AllEntryPaths)
            {
                if (item.isDir) continue;

                string dir = item.path;
                int lastSlash = dir.LastIndexOf('/');
                while (lastSlash >= 0)
                {
                    dir = dir.Substring(0, lastSlash);
                    if (string.IsNullOrEmpty(dir)) break;

                    string normalized = dir.TrimEnd('/');
                    if (!inferredDirs.Add(normalized) && explicitDirs.Contains(normalized))
                        break;
                    lastSlash = dir.LastIndexOf('/');
                }
            }

            foreach (var d in explicitDirs) idx.AllDirs.Add(d);
            foreach (var d in inferredDirs) idx.AllDirs.Add(d);

            return idx;
        }

        /// <summary>
        /// Cache key for an archive handle. The password is folded in (hashed) so
        /// a no-password handle is never reused for an encrypted archive.
        /// </summary>
        private static string CacheKey(string archivePath, string password)
        {
            if (string.IsNullOrEmpty(password)) return archivePath;
            return archivePath + "|pwd:" + HashPassword(password);
        }

        /// <summary>
        /// FNV-1a hash — keeps the plaintext password out of the cache key and
        /// out of the logs.
        /// </summary>
        private static string HashPassword(string password)
        {
            unchecked
            {
                uint hash = 2166136261;
                foreach (char c in password)
                {
                    hash ^= c;
                    hash *= 16777619;
                }
                return hash.ToString("X8");
            }
        }

        /// <summary>
        /// Read a small encrypted entry to EOF when available so formats that verify
        /// at EOF can reject a bad password. Limit the probe for larger entries.
        /// </summary>
        private static void VerifyArchivePassword(IArchive archive, ArchiveIndex index, string password)
        {
            if (!index.HasEncryptedFiles || string.IsNullOrEmpty(password)) return;

            const int MaxProbeBytes = 64 * 1024;
            IArchiveEntry entry = null;
            foreach (var candidate in index.EntriesByPath.Values)
            {
                if (!candidate.IsEncrypted) continue;
                entry = candidate;
                // In a solid archive, probing a later file can decompress all earlier files.
                if (archive.IsSolid || entry.Size <= MaxProbeBytes) break;
            }
            if (entry == null) return;

            try
            {
                using (var es = entry.OpenEntryStream())
                {
                    if (entry.Size > MaxProbeBytes)
                        es.ReadByte();
                    else
                    {
                        var buffer = new byte[4096];
                        int remaining = MaxProbeBytes + 1;
                        while (remaining > 0)
                        {
                            int read = es.Read(buffer, 0, Math.Min(buffer.Length, remaining));
                            if (read == 0) break;
                            remaining -= read;
                        }
                        if (remaining == 0)
                            throw new IOException("Archive entry exceeds its declared size.");
                    }
                }
            }
            catch (InvalidFormatException ex) when (archive.Type == ArchiveType.Zip ||
                (archive.Type == ArchiveType.Rar && ex.Message == "file crc mismatch"))
            {
                throw new CryptographicException("Could not verify the archive password.");
            }
        }

        private static IArchive OpenArchive(Stream stream, string password)
        {
            var options = new ReaderOptions { Password = password, LeaveStreamOpen = false };
            return ArchiveFactory.Open(stream, options);
        }

        private IArchive GetOrCreateArchive(string archivePath, string password, out ArchiveOpenStatus status)
        {
            status = ArchiveOpenStatus.Ok;
            if (TryGetCachedArchive(archivePath, ref password, out var cached))
                return cached;

            // Win32 P/Invoke supports Xbox paths outside the app sandbox.
            try
            {
                var stream = Win32FileStream.OpenRead(archivePath);
                if (stream != null)
                    return OpenAndCacheArchive(archivePath, stream, password, out status);
                Log.Warn("ArchiveBrowser: file not found or unreadable: {Path}", archivePath);
            }
            catch (Exception ex)
            {
                Log.Warn("ArchiveBrowser: could not open file {Path}", archivePath, ex);
            }
            status = ArchiveOpenStatus.Failed;
            return null;
        }

        private bool TryGetCachedArchive(string archivePath, ref string password, out IArchive archive)
        {
            lock (_lock)
            {
                if (string.IsNullOrEmpty(password) && _passwords.TryGetValue(archivePath, out string saved))
                    password = saved;
                return _archiveCache.TryGetValue(CacheKey(archivePath, password), out archive);
            }
        }

        private IArchive OpenAndCacheArchive(string archivePath, Stream stream, string password,
            out ArchiveOpenStatus status, bool allowLockedListing = true)
        {
            IArchive archive = null;
            status = ArchiveOpenStatus.Failed;
            try
            {
                if (!stream.CanSeek || stream.Length == 0)
                {
                    Log.Warn("ArchiveBrowser: archive is empty or not seekable: {Path}", archivePath);
                    return null;
                }

                archive = OpenArchive(stream, password);
                // Reading headers and verifying the password may do network I/O.
                // Publish only a fully indexed archive, without holding the cache lock.
                var index = BuildIndex(archive);
                if (!allowLockedListing && index.HasEncryptedFiles && string.IsNullOrEmpty(password))
                {
                    status = ArchiveOpenStatus.PasswordRequired;
                    Log.Dbg("ArchiveBrowser: encrypted stream requires a password for {Path}", archivePath);
                    return null;
                }
                VerifyArchivePassword(archive, index, password);
                (stream as ArchiveReadBudget)?.Complete();
                index.HasPassword = !string.IsNullOrEmpty(password);
                string key = CacheKey(archivePath, password);
                lock (_lock)
                {
                    status = ArchiveOpenStatus.Ok;
                    if (_archiveCache.TryGetValue(key, out var existing)) return existing;
                    _archiveCache[key] = archive;
                    _indexCache[archive] = index;
                    if (index.HasPassword) _passwords[archivePath] = password;
                    var opened = archive;
                    archive = null;
                    stream = null;
                    Log.Info("ArchiveBrowser: opened archive {Path} ({Count} entries)", archivePath, index.AllEntryPaths.Count);
                    return opened;
                }
            }
            catch (CryptographicException)
            {
                status = ArchiveOpenStatus.PasswordRequired;
                Log.Dbg("ArchiveBrowser: password required or incorrect for {Path}", archivePath);
                return null;
            }
            catch (InvalidOperationException ex) when (!string.IsNullOrEmpty(password) &&
                string.Equals(Path.GetExtension(archivePath), ".7z", StringComparison.OrdinalIgnoreCase) &&
                ex.Message == "Decoded stream does not match expected CRC.")
            {
                // SharpCompress 0.34.2 reports a wrong 7z header password as a decoded CRC mismatch.
                status = ArchiveOpenStatus.PasswordRequired;
                Log.Dbg("ArchiveBrowser: could not decrypt 7z headers for {Path}", archivePath);
                return null;
            }
            catch (InvalidFormatException ex) when (!string.IsNullOrEmpty(password) &&
                string.Equals(Path.GetExtension(archivePath), ".rar", StringComparison.OrdinalIgnoreCase) &&
                ex.Message == "rar header crc mismatch")
            {
                status = ArchiveOpenStatus.PasswordRequired;
                Log.Dbg("ArchiveBrowser: could not decrypt RAR headers for {Path}", archivePath);
                return null;
            }
            catch (Exception ex)
            {
                Log.Warn("ArchiveBrowser: failed to open {Path}", archivePath, ex);
                return null;
            }
            finally
            {
                DisposeArchiveResource((IDisposable)archive ?? stream);
            }
        }

        private static void DisposeArchiveResource(IDisposable resource)
        {
            try { resource?.Dispose(); }
            catch (Exception ex) { Log.Warn("ArchiveBrowser: archive resource cleanup failed", ex); }
        }

        private static string NormalizeInternalPath(string internalPath)
        {
            if (string.IsNullOrEmpty(internalPath)) return "";
            return internalPath.Replace('\\', '/').Trim('/');
        }
    }
}
