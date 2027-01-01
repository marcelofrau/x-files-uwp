using System;
using System.IO;
using System.Linq;
using SQLite;
using XFiles.FileSystem;
using XFiles.Metadata;

namespace XFiles.Settings
{
    internal static class PortableProfile
    {
        internal const string PortalUserKey = "PortalUser";
        internal const string PortalPasswordKey = "PortalPass";

        internal static string DatabasePath(string root) => Path.Combine(root, "metadata.db");
        internal static string MusicFolder(string root) => Path.Combine(root, "BGM");

        internal static bool IsPrivateSetting(string key) =>
            key == PortalUserKey || key == PortalPasswordKey;

        internal static bool IsMusicFileName(string name)
        {
            if (string.IsNullOrEmpty(name) || name.IndexOfAny(Path.GetInvalidFileNameChars()) != -1 ||
                Path.GetFileName(name) != name || !MusicFormatClassifier.IsStandardAudio(Path.GetExtension(name)))
                return false;

            string stem = Path.GetFileNameWithoutExtension(name);
            return stem == "bgm" ||
                (stem.StartsWith("bgm-", StringComparison.Ordinal) && Guid.TryParseExact(stem.Substring(4), "N", out _));
        }

        // A complete database marks a successful import. The local profile remains intact.
        internal static string SelectRoot(string localRoot, string externalRoot, out Exception error)
        {
            error = null;
            if (string.IsNullOrEmpty(externalRoot)) return localRoot;

            try
            {
                Directory.CreateDirectory(externalRoot);
                string destination = DatabasePath(externalRoot);
                if (!File.Exists(destination))
                    Import(localRoot, externalRoot, destination);

                using (var db = new SQLiteConnection(destination, SQLiteOpenFlags.ReadWrite))
                {
                    db.Execute("PRAGMA trusted_schema = OFF");
                    db.ExecuteScalar<int>("SELECT count(*) FROM AppSettingEntry");
                    // Opening alone doesn't prove the SQLite VFS can write its rollback journal.
                    db.BeginTransaction();
                    try { db.Execute("PRAGMA user_version = 1"); }
                    finally { db.Rollback(); }
                }
                return externalRoot;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is SQLiteException)
            {
                error = ex;
                return localRoot;
            }
        }

        private static void Import(string localRoot, string externalRoot, string destination)
        {
            string staged = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var db = new SQLiteConnection(staged))
                {
                    db.CreateTable<SchemaVersionEntry>();
                    db.CreateTable<AppSettingEntry>();
                    db.CreateTable<NetworkServerEntry>();
                    db.CreateTable<MetadataCacheEntry>();
                    db.CreateTable<CoverArtEntry>();
                    db.CreateTable<LibRetroThumbnailEntry>();

                    string source = DatabasePath(localRoot);
                    if (File.Exists(source))
                    {
                        db.Execute("ATTACH DATABASE ? AS legacy", source);
                        db.RunInTransaction(() =>
                        {
                            CopyTable<SchemaVersionEntry>(db);
                            CopyTable<AppSettingEntry>(db, "WHERE [Key] NOT IN (?, ?)", PortalUserKey, PortalPasswordKey);
                            CopyTable<NetworkServerEntry>(db);
                            CopyTable<MetadataCacheEntry>(db);
                            CopyTable<CoverArtEntry>(db);
                            CopyTable<LibRetroThumbnailEntry>(db);
                        });
                        db.Execute("DETACH DATABASE legacy");

                        string music = db.Find<AppSettingEntry>("BgmFileName")?.Value;
                        if (IsMusicFileName(music))
                        {
                            string track = Path.Combine(MusicFolder(localRoot), music);
                            if (File.Exists(track))
                                CopyMusic(track, Path.Combine(MusicFolder(externalRoot), music));
                        }
                    }
                }
                File.Move(staged, destination);
            }
            finally
            {
                DeleteStagedFile(staged);
            }
        }

        private static void CopyTable<T>(SQLiteConnection db, string filter = "", params object[] args)
        {
            var mapping = db.GetMapping(typeof(T));
            string table = "[" + mapping.TableName + "]";
            var sourceColumns = db.QueryScalars<string>("SELECT name FROM pragma_table_info(?, 'legacy')", mapping.TableName);
            string columns = string.Join(", ", mapping.Columns
                .Where(column => sourceColumns.Contains(column.Name, StringComparer.OrdinalIgnoreCase))
                .Select(column => "[" + column.Name + "]"));
            if (columns.Length != 0)
                db.Execute($"INSERT INTO main.{table} ({columns}) SELECT {columns} FROM legacy.{table} {filter}", args);
        }

        internal static void CopyMusic(string source, string destination)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(destination));
            string staged = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.Copy(source, staged);
                if (File.Exists(destination))
                    File.Replace(staged, destination, null);
                else
                    File.Move(staged, destination);
            }
            finally
            {
                DeleteStagedFile(staged);
            }
        }

        private static void DeleteStagedFile(string path)
        {
            try { File.Delete(path); }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                System.Diagnostics.Debug.WriteLine($"PortableProfile: could not remove staging file '{path}': {ex.Message}");
            }
        }
    }
}
