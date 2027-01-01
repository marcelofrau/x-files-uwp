using System.IO;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using XFiles.FileSystem;

namespace XFiles.Tests
{
    [TestClass]
    public class ArchivePathGuardTests
    {
        [TestMethod]
        public void TryResolveSafeDestPath_NormalEntries_Succeed()
        {
            string dest = Path.Combine(Path.GetTempPath(), "xfiles_dest");

            Assert.IsTrue(ArchivePathGuard.TryResolveSafeDestPath(dest, "file.txt", out string p1));
            Assert.AreEqual(Path.GetFullPath(Path.Combine(dest, "file.txt")), p1);

            Assert.IsTrue(ArchivePathGuard.TryResolveSafeDestPath(dest, "a/b/c/file.txt", out string p2));
            Assert.AreEqual(Path.GetFullPath(Path.Combine(dest, "a", "b", "c", "file.txt")), p2);

            Assert.IsTrue(ArchivePathGuard.TryResolveSafeDestPath(dest, @"sub\inner\..\ok.txt", out string p3));
            Assert.AreEqual(Path.GetFullPath(Path.Combine(dest, "sub", "ok.txt")), p3);
        }

        [TestMethod]
        public void TryResolveSafeDestPath_TraversalAndRootedPaths_Rejected()
        {
            string dest = Path.Combine(Path.GetTempPath(), "xfiles_dest");

            Assert.IsFalse(ArchivePathGuard.TryResolveSafeDestPath(dest, "../evil.txt", out _));
            Assert.IsFalse(ArchivePathGuard.TryResolveSafeDestPath(dest, @"..\..\evil.txt", out _));
            Assert.IsFalse(ArchivePathGuard.TryResolveSafeDestPath(dest, "sub/../../evil.txt", out _));
            Assert.IsFalse(ArchivePathGuard.TryResolveSafeDestPath(dest, "../xfiles_dest_sibling/evil.txt", out _));
            Assert.IsFalse(ArchivePathGuard.TryResolveSafeDestPath(dest, "/absolute/path.txt", out _));
            Assert.IsFalse(ArchivePathGuard.TryResolveSafeDestPath(dest, @"\Windows\win.ini", out _));
            Assert.IsFalse(ArchivePathGuard.TryResolveSafeDestPath(dest, @"C:\evil.txt", out _));
            Assert.IsFalse(ArchivePathGuard.TryResolveSafeDestPath(dest, @"\\server\share\evil.txt", out _));
            Assert.IsFalse(ArchivePathGuard.TryResolveSafeDestPath(dest, "", out _));
            Assert.IsFalse(ArchivePathGuard.TryResolveSafeDestPath("", "file.txt", out _));
        }

        [TestMethod]
        public void IsSamePath_CaseAndTrailingSeparatorInsensitive()
        {
            string a = Path.Combine(Path.GetTempPath(), "XFilesSame", "File.txt");
            string b = Path.Combine(Path.GetTempPath(), "xfilessame", "file.txt");
            Assert.IsTrue(ArchivePathGuard.IsSamePath(a, b));

            string dirA = Path.Combine(Path.GetTempPath(), "XFilesDir");
            string dirB = dirA + Path.DirectorySeparatorChar;
            Assert.IsTrue(ArchivePathGuard.IsSamePath(dirA, dirB));

            Assert.IsFalse(ArchivePathGuard.IsSamePath(dirA, dirA + "2"));
        }

        [TestMethod]
        public void IsSameOrDescendantDirectory_DetectsSelfAndChildButNotPrefixSibling()
        {
            string src = Path.Combine(Path.GetTempPath(), "folder");
            Assert.IsTrue(ArchivePathGuard.IsSameOrDescendantDirectory(src, src));
            Assert.IsTrue(ArchivePathGuard.IsSameOrDescendantDirectory(src, Path.Combine(src, "sub")));
            Assert.IsTrue(ArchivePathGuard.IsSameOrDescendantDirectory(src, Path.Combine(src, "a", "b")));
            Assert.IsFalse(ArchivePathGuard.IsSameOrDescendantDirectory(src, Path.Combine(Path.GetTempPath(), "folder2")));
            Assert.IsFalse(ArchivePathGuard.IsSameOrDescendantDirectory(src, Path.Combine(Path.GetTempPath(), "folder_copy")));
        }

        [TestMethod]
        public void BuildRelativeZipEntryName_PreservesHierarchy()
        {
            string root = @"C:\data\music";
            string file = @"C:\data\music\rock\song.mp3";

            Assert.AreEqual("rock/song.mp3",
                ArchivePathGuard.BuildRelativeZipEntryName(root, file, includeRootFolderName: false));
            Assert.AreEqual("music/rock/song.mp3",
                ArchivePathGuard.BuildRelativeZipEntryName(root, file, includeRootFolderName: true));
        }
    }
}
