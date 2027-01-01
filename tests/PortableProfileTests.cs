using System;
using System.IO;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SQLite;
using XFiles.Metadata;
using XFiles.Settings;

namespace XFiles.Tests
{
    [TestClass]
    public class PortableProfileTests
    {
        private string _local;
        private string _external;

        [TestInitialize]
        public void SetUp()
        {
            string root = Path.Combine(Path.GetTempPath(), "XFiles.ProfileTests", Guid.NewGuid().ToString("N"));
            _local = Path.Combine(root, "local");
            _external = Path.Combine(root, "external");
            Directory.CreateDirectory(_local);
            Directory.CreateDirectory(_external);
        }

        [TestCleanup]
        public void TearDown() => Directory.Delete(Path.GetDirectoryName(_local), recursive: true);

        [TestMethod]
        public void FirstUseCopiesSettingsNetworkLocationsAndMusicButKeepsPortalCredentialsLocal()
        {
            using (var local = new SQLiteConnection(PortableProfile.DatabasePath(_local)))
            {
                local.CreateTable<AppSettingEntry>();
                local.CreateTable<NetworkServerEntry>();
                local.Insert(new AppSettingEntry { Key = "MediaVolume", Value = "40" });
                local.Insert(new AppSettingEntry { Key = "Favorites", Value = "[{\"path\":\"E:\\\\Music\"}]" });
                local.Insert(new AppSettingEntry { Key = "BgmFileName", Value = "bgm.wav" });
                local.Insert(new AppSettingEntry { Key = "PortalUser", Value = "private-user" });
                local.Insert(new AppSettingEntry { Key = "PortalPass", Value = "private-test-value" });
                local.Execute("INSERT INTO NetworkServerEntry (Id, CanonicalUrl) VALUES (?, ?)", 17, "smb://nas");
            }
            Directory.CreateDirectory(Path.Combine(_local, "BGM"));
            File.WriteAllText(Path.Combine(_local, "BGM", "bgm.wav"), "track data");

            Assert.AreEqual(_external, PortableProfile.SelectRoot(_local, _external, out var error));
            Assert.IsNull(error);

            using var portable = new SQLiteConnection(PortableProfile.DatabasePath(_external));
            Assert.AreEqual("40", portable.Find<AppSettingEntry>("MediaVolume")?.Value);
            Assert.AreEqual("[{\"path\":\"E:\\\\Music\"}]", portable.Find<AppSettingEntry>("Favorites")?.Value);
            Assert.AreEqual("smb://nas", portable.Find<NetworkServerEntry>(17)?.CanonicalUrl);
            Assert.IsNull(portable.Find<AppSettingEntry>("PortalUser"));
            Assert.IsNull(portable.Find<AppSettingEntry>("PortalPass"));
            Assert.AreEqual("track data", File.ReadAllText(Path.Combine(_external, "BGM", "bgm.wav")));
            using var original = new SQLiteConnection(PortableProfile.DatabasePath(_local));
            Assert.AreEqual("private-test-value", original.Find<AppSettingEntry>("PortalPass")?.Value);
        }

        [TestMethod]
        public void ExistingExternalProfileWinsAfterReinstall()
        {
            Assert.AreEqual(_external, PortableProfile.SelectRoot(_local, _external, out _));
            using (var portable = new SQLiteConnection(PortableProfile.DatabasePath(_external)))
                portable.Insert(new AppSettingEntry { Key = "MediaVolume", Value = "25" });
            Directory.Delete(_local, recursive: true);
            Directory.CreateDirectory(_local);

            Assert.AreEqual(_external, PortableProfile.SelectRoot(_local, _external, out _));
            using var restored = new SQLiteConnection(PortableProfile.DatabasePath(_external));
            Assert.AreEqual("25", restored.Find<AppSettingEntry>("MediaVolume")?.Value);
        }

        [TestMethod]
        public void UnavailableOrInvalidExternalProfileFallsBackWithoutReplacingData()
        {
            Assert.AreEqual(_local, PortableProfile.SelectRoot(_local, null, out var missingError));
            Assert.IsNull(missingError);
            string blocked = Path.Combine(_external, "blocked");
            File.WriteAllText(blocked, "not a directory");
            Assert.AreEqual(_local, PortableProfile.SelectRoot(_local, blocked, out var blockedError));
            Assert.IsNotNull(blockedError);

            string invalid = PortableProfile.DatabasePath(_external);
            File.WriteAllText(invalid, "not a database");
            Assert.AreEqual(_local, PortableProfile.SelectRoot(_local, _external, out var corruptError));
            Assert.IsNotNull(corruptError);
            Assert.AreEqual("not a database", File.ReadAllText(invalid));
        }

        [TestMethod]
        public void InterruptedMigrationDoesNotPublishAProfileAndCanRetry()
        {
            using (var local = new SQLiteConnection(PortableProfile.DatabasePath(_local)))
            {
                local.CreateTable<AppSettingEntry>();
                local.Insert(new AppSettingEntry { Key = "BgmFileName", Value = "bgm.mp3" });
            }
            Directory.CreateDirectory(Path.Combine(_local, "BGM"));
            File.WriteAllText(Path.Combine(_local, "BGM", "bgm.mp3"), "track data");
            string blocked = Path.Combine(_external, "BGM");
            File.WriteAllText(blocked, "not a directory");

            Assert.AreEqual(_local, PortableProfile.SelectRoot(_local, _external, out var error));
            Assert.IsNotNull(error);
            Assert.IsFalse(File.Exists(PortableProfile.DatabasePath(_external)));
            File.Delete(blocked);

            Assert.AreEqual(_external, PortableProfile.SelectRoot(_local, _external, out _));
            Assert.AreEqual("track data", File.ReadAllText(Path.Combine(_external, "BGM", "bgm.mp3")));
        }

        [TestMethod]
        public void MusicCopyCanReplaceThePlaybackCacheWithoutLeavingStagingFiles()
        {
            string source = Path.Combine(_external, "bgm.wav");
            string destination = Path.Combine(_local, "BGM", "bgm.wav");
            File.WriteAllText(source, "original");
            PortableProfile.CopyMusic(source, destination);
            File.WriteAllText(source, "updated");
            PortableProfile.CopyMusic(source, destination);

            Assert.AreEqual("updated", File.ReadAllText(destination));
            CollectionAssert.AreEqual(new[] { destination }, Directory.GetFiles(Path.GetDirectoryName(destination)));
        }

        [DataTestMethod]
        [DataRow("bgm.wav", true)]
        [DataRow("bgm-d37629441d39451dae4c54554e942367.flac", true)]
        [DataRow(@"..\bgm.wav", false)]
        [DataRow(@"E:\bgm.wav", false)]
        [DataRow("bgm.wav:other", false)]
        public void PortableMusicReferencesOnlyAcceptGeneratedTrackNames(string name, bool expected) =>
            Assert.AreEqual(expected, PortableProfile.IsMusicFileName(name));
    }
}
