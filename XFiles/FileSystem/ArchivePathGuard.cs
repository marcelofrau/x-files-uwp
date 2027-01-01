using System;
using System.IO;

namespace XFiles.FileSystem
{
    /// <summary>
    /// Pure path safety helpers for archive extraction, zip creation, and
    /// copy/move guards. Zero UWP/SharpCompress dependencies so desktop unit
    /// tests can exercise every edge case directly.
    /// </summary>
    public static class ArchivePathGuard
    {
        /// <summary>
        /// Resolves <paramref name="entryKey"/> beneath <paramref name="destDir"/>
        /// and verifies the canonical path stays strictly inside <paramref name="destDir"/>
        /// (Zip-slip / path-traversal protection).
        /// </summary>
        public static bool TryResolveSafeDestPath(string destDir, string entryKey, out string fullDestPath)
        {
            fullDestPath = null;
            if (string.IsNullOrWhiteSpace(destDir) || string.IsNullOrWhiteSpace(entryKey))
                return false;

            string normalizedKey = entryKey.Replace('/', Path.DirectorySeparatorChar)
                                           .Replace('\\', Path.DirectorySeparatorChar);

            // Reject absolute, rooted, UNC, or drive-qualified archive keys.
            if (Path.IsPathRooted(normalizedKey))
                return false;
            if (normalizedKey.IndexOf(':') >= 0)
                return false;

            try
            {
                string fullDestDir = Path.GetFullPath(destDir)
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                string rootPrefix = fullDestDir + Path.DirectorySeparatorChar;

                string candidate = Path.GetFullPath(Path.Combine(fullDestDir, normalizedKey));

                if (!candidate.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
                    return false;

                fullDestPath = candidate;
                return true;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// True when two filesystem paths refer to the same canonical location
        /// (case-insensitive, trailing-separator insensitive).
        /// </summary>
        public static bool IsSamePath(string pathA, string pathB)
        {
            if (string.IsNullOrWhiteSpace(pathA) || string.IsNullOrWhiteSpace(pathB))
                return false;

            try
            {
                string a = NormalizeFullPath(pathA);
                string b = NormalizeFullPath(pathB);
                return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// True when <paramref name="destPath"/> is the same directory as
        /// <paramref name="sourceDir"/> or any descendant beneath it.
        /// Prevents infinite copy/move-into-self recursion.
        /// </summary>
        public static bool IsSameOrDescendantDirectory(string sourceDir, string destPath)
        {
            if (string.IsNullOrWhiteSpace(sourceDir) || string.IsNullOrWhiteSpace(destPath))
                return false;

            try
            {
                string src = NormalizeFullPath(sourceDir);
                string dst = NormalizeFullPath(destPath);
                if (string.Equals(src, dst, StringComparison.OrdinalIgnoreCase))
                    return true;

                string srcPrefix = src + Path.DirectorySeparatorChar;
                return dst.StartsWith(srcPrefix, StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Computes a normalized forward-slash zip entry name for a file under
        /// <paramref name="sourceRootDir"/>. When <paramref name="includeRootFolderName"/>
        /// is true (multi-source zip), prefixes entries with the root folder name
        /// so sibling directories do not collide.
        /// </summary>
        public static string BuildRelativeZipEntryName(string sourceRootDir, string filePath, bool includeRootFolderName)
        {
            if (string.IsNullOrEmpty(filePath)) return string.Empty;
            if (string.IsNullOrEmpty(sourceRootDir))
                return Path.GetFileName(filePath);

            string normRoot = sourceRootDir.TrimEnd('\\', '/');
            string relative;
            if (filePath.Length > normRoot.Length + 1 &&
                filePath.StartsWith(normRoot, StringComparison.OrdinalIgnoreCase) &&
                (filePath[normRoot.Length] == '\\' || filePath[normRoot.Length] == '/'))
            {
                relative = filePath.Substring(normRoot.Length + 1);
            }
            else
            {
                relative = Path.GetFileName(filePath);
            }

            relative = relative.Replace('\\', '/').TrimStart('/');
            if (!includeRootFolderName)
                return relative;

            string rootName = Path.GetFileName(normRoot);
            if (string.IsNullOrEmpty(rootName))
                return relative;

            return rootName + "/" + relative;
        }

        private static string NormalizeFullPath(string path)
        {
            string full = Path.GetFullPath(path);
            string root = Path.GetPathRoot(full);
            if (!string.IsNullOrEmpty(root) && string.Equals(full, root, StringComparison.OrdinalIgnoreCase))
                return full;
            return full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
    }
}
