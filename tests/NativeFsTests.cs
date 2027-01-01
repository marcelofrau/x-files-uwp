using System;
using System.IO;
using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using XFiles.FileSystem;

namespace XFiles.Tests
{
    [TestClass]
    public class NativeFsTests
    {
        private string _dir;

        [TestInitialize]
        public void SetUp()
        {
            _dir = Path.Combine(Path.GetTempPath(), "xfiles-nativefs-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_dir);
        }

        [TestCleanup]
        public void TearDown()
        {
            try { Directory.Delete(_dir, true); } catch { }
        }

        [TestMethod]
        public void RootKey_HandlesDriveUncAndExtendedLengthPaths()
        {
            Assert.AreEqual(@"E:\", NativeFs.RootKey(@"e:\games\roms"));
            Assert.AreEqual(@"\\SERVER\SHARE", NativeFs.RootKey(@"\\server\share\sub\file.txt"));
            Assert.AreEqual(@"C:\", NativeFs.RootKey(@"\\?\c:\very\long\path.txt"));
            Assert.AreEqual(@"\\SERVER\SHARE", NativeFs.RootKey(@"\\?\UNC\server\share\dir"));
            Assert.AreEqual(string.Empty, NativeFs.RootKey("relative\\path.txt"));
            Assert.AreEqual(string.Empty, NativeFs.RootKey(""));
        }

        [TestMethod]
        public void ReadWriteBytes_RoundTrip_EmptyAndLargeAndCapped()
        {
            string emptyPath = Path.Combine(_dir, "empty.bin");
            Assert.IsTrue(NativeFs.WriteBytesAtomic(emptyPath, new byte[0]));
            byte[] emptyRead = NativeFs.ReadBytes(emptyPath);
            Assert.IsNotNull(emptyRead);
            Assert.AreEqual(0, emptyRead.Length);

            byte[] large = Enumerable.Range(0, 200_000).Select(i => (byte)(i * 17 % 251)).ToArray();
            string largePath = Path.Combine(_dir, "large.bin");
            Assert.IsTrue(NativeFs.WriteBytesAtomic(largePath, large));

            byte[] fullRead = NativeFs.ReadBytes(largePath);
            Assert.IsNotNull(fullRead);
            Assert.IsTrue(large.SequenceEqual(fullRead));

            byte[] capped = NativeFs.ReadBytes(largePath, 4096);
            Assert.IsNotNull(capped);
            Assert.AreEqual(4096, capped.Length);
            Assert.IsTrue(large.Take(4096).SequenceEqual(capped));
        }
    }
}
