using System;
using System.IO;
using System.IO.Compression;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using XFiles.FileSystem;

namespace XFiles.Tests
{
    [TestClass]
    public class ArchiveBrowserTests
    {
        // Generated from a short text file with 7-Zip, using AES-256 ZIP and
        // 7z with encrypted headers respectively. Both use "test-password".
        private const string EncryptedZip =
            "UEsDBDMAAQBjAHWrIV4AAAAAMQAAABUAAAAaAAsAeGZpbGVzLWFyY2hpdmUtZml4dHVyZS50eHQBmQcAAgBBRQMAAOGO2ZulWrpFOArj67K3Nd1EjyboOYCbJxcvRe9sou5c2DpoeJzdiV1qUGoCgum/7I1QSwECPwAzAAEAYwB1qyFeAAAAADEAAAAVAAAAGgAvAAAAAAAAACAgAAAAAAAAeGZpbGVzLWFyY2hpdmUtZml4dHVyZS50eHQKACAAAAAAAAEAGAC36FaMLprdAQAAAAAAAAAAAAAAAAAAAAABmQcAAgBBRQMAAFBLBQYAAAAAAQABAHcAAAB0AAAAAAA=";
        private const string EncryptedSevenZip =
            "N3q8ryccAARdO6BswAAAAAAAAAAwAAAAAAAAAMtsqKlFYjG32jdcopsPJFXIDW7HUFCZ7iOiYbc26vxq9mDXVy39W1xWCRwzW3DX8OxZAewVC45lHoawDtYF7TaR7WuDMpOQ7F6O/re5v2LJuFSHuTNB13iimkktXeKDyiGOT+RQXUwNjwB1HcWtLFrhPX1hQ2X5zLE70MArGtIeiYPA+rjuq/PrhH0aNjizen4dYuiJG0/AtrxNOHSNdI13yVlFvakUz/HqKA+UlHiZ1s0WgnQYWmhXYxBeMgJ+e83uYREXBiABCYCgAAcLAQABJAbxBwESUw+TN4E9Aj9Cv9c7IiIBevtxDICSCgGu8hMDAAA=";

        [DataTestMethod]
        [DataRow(".zip", EncryptedZip)]
        [DataRow(".7z", EncryptedSevenZip)]
        public void RemoteArchive_RejectsWrongPasswordAndRemembersCorrectPassword(string extension, string fixture)
        {
            using var browser = new ArchiveBrowser();
            string key = "net~1~~fixture" + extension;
            var bytes = Convert.FromBase64String(fixture);

            ArchiveOpenStatus TryList(string password)
            {
                if (!browser.TryOpenArchiveFromStream(key, new MemoryStream(bytes), password, out var status))
                    return status;
                browser.ListEntries(key, "", password, out status);
                return status;
            }

            Assert.AreEqual(ArchiveOpenStatus.PasswordRequired, TryList(null));
            Assert.AreEqual(ArchiveOpenStatus.PasswordRequired, TryList("incorrect"));
            Assert.AreEqual(ArchiveOpenStatus.Ok, TryList("test-password"));
            var entries = browser.ListEntries(key, "", null, out var result);
            Assert.AreEqual(ArchiveOpenStatus.Ok, result);
            using var stream = browser.OpenEntryStream(key, entries[0].ArchiveInternalPath);
            using var reader = new StreamReader(stream);
            Assert.AreEqual("test archive contents", reader.ReadToEnd());
        }

        [TestMethod]
        public void LocalArchive_PromptsWithoutPasswordAndCanBeReadAfterUnlocking()
        {
            using var browser = new ArchiveBrowser();
            string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".zip");
            try
            {
                File.WriteAllBytes(path, Convert.FromBase64String(EncryptedZip));
                browser.ListEntries(path, "", null, out var locked);
                Assert.AreEqual(ArchiveOpenStatus.PasswordRequired, locked);
                browser.ListEntries(path, "", "incorrect", out var rejected);
                Assert.AreEqual(ArchiveOpenStatus.PasswordRequired, rejected);
                var entries = browser.ListEntries(path, "", "test-password", out var unlocked);
                Assert.AreEqual(ArchiveOpenStatus.Ok, unlocked);
                Assert.AreEqual(1, entries.Count);
            }
            finally
            {
                browser.Dispose();
                File.Delete(path);
            }
        }

        [TestMethod]
        public void RemoteArchive_DistinguishesEmptyZipFromUnreadableData()
        {
            using var browser = new ArchiveBrowser();
            var emptyZip = new MemoryStream();
            using (new ZipArchive(emptyZip, ZipArchiveMode.Create, leaveOpen: true)) { }
            emptyZip.Position = 0;

            Assert.IsTrue(browser.TryOpenArchiveFromStream("empty.zip", emptyZip, null, out var opened));
            Assert.AreEqual(ArchiveOpenStatus.Ok, opened);
            Assert.AreEqual(0, browser.ListEntries("empty.zip", "", null, out var listed).Count);
            Assert.AreEqual(ArchiveOpenStatus.Ok, listed);

            using var invalid = new MemoryStream(new byte[64]);
            Assert.IsFalse(browser.TryOpenArchiveFromStream("broken.zip", invalid, null, out var failed));
            Assert.AreEqual(ArchiveOpenStatus.Failed, failed);
            Assert.IsFalse(invalid.CanRead);
        }

        [TestMethod]
        public void TimedOutIndexing_DoesNotCacheOrKeepTheTransportOpen()
        {
            using var browser = new ArchiveBrowser();
            using var transport = new MemoryStream(Convert.FromBase64String(EncryptedZip));
            var stream = new ArchiveReadBudget(transport, TimeSpan.Zero);
            Assert.IsFalse(browser.TryOpenArchiveFromStream("expired.zip", stream, null, out var status));
            Assert.AreEqual(ArchiveOpenStatus.Failed, status);
            Assert.IsFalse(transport.CanRead);
        }
    }
}
