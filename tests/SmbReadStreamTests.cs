using System;
using System.IO;
using System.Threading;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using XFiles.Network;

namespace XFiles.Tests
{
    [TestClass]
    public class SmbReadStreamTests
    {
        private static byte[] MakeData(int size)
        {
            var data = new byte[size];
            for (int i = 0; i < size; i++)
                data[i] = (byte)((i * 31 + 7) & 0xFF);
            return data;
        }

        [TestMethod]
        public void SmallSequentialReads_CoalesceIntoSingleBackendFetch()
        {
            byte[] source = MakeData(512 * 1024);
            int backendCalls = 0;

            using var stream = new SmbReadStream(
                readChunk: (pos, count) =>
                {
                    backendCalls++;
                    int take = (int)Math.Min(count, source.Length - pos);
                    var slice = new byte[take];
                    Array.Copy(source, pos, slice, 0, take);
                    return slice;
                },
                closeHandle: null,
                length: source.Length,
                maxReadSize: 64 * 1024);

            // Simulate MKV/EBML header parser issuing 100 tiny 64-byte reads.
            var buf = new byte[64];
            for (int i = 0; i < 100; i++)
            {
                int n = stream.Read(buf, 0, buf.Length);
                Assert.AreEqual(64, n);
                for (int b = 0; b < 64; b++)
                    Assert.AreEqual(source[i * 64 + b], buf[b]);
            }

            Assert.AreEqual(1, backendCalls, "All 100 tiny reads inside 64KB window should hit RAM cache.");
        }

        [TestMethod]
        public void SeekWithinBufferedWindow_UsesCacheWithoutExtraFetch()
        {
            byte[] source = MakeData(128 * 1024);
            int backendCalls = 0;

            using var stream = new SmbReadStream(
                readChunk: (pos, count) =>
                {
                    backendCalls++;
                    int take = (int)Math.Min(count, source.Length - pos);
                    var slice = new byte[take];
                    Array.Copy(source, pos, slice, 0, take);
                    return slice;
                },
                closeHandle: null,
                length: source.Length,
                maxReadSize: 64 * 1024);

            var buf = new byte[16];
            Assert.AreEqual(16, stream.Read(buf, 0, 16));
            Assert.AreEqual(1, backendCalls);

            // Seek forward inside the 64KB window, then backward to offset 0.
            stream.Seek(4096, SeekOrigin.Begin);
            Assert.AreEqual(16, stream.Read(buf, 0, 16));
            Assert.AreEqual(source[4096], buf[0]);

            stream.Seek(0, SeekOrigin.Begin);
            Assert.AreEqual(16, stream.Read(buf, 0, 16));
            Assert.AreEqual(source[0], buf[0]);

            Assert.AreEqual(1, backendCalls, "Seeks within buffered window must not trigger SMB I/O.");

            // Seek outside window -> triggers a second backend fetch.
            stream.Seek(100 * 1024, SeekOrigin.Begin);
            Assert.AreEqual(16, stream.Read(buf, 0, 16));
            Assert.AreEqual(source[100 * 1024], buf[0]);
            Assert.AreEqual(2, backendCalls);
        }

        [TestMethod]
        public void LargeBulkRead_BypassesCacheAndReadsCorrectBytes()
        {
            byte[] source = MakeData(400 * 1024);
            int backendCalls = 0;

            using var stream = new SmbReadStream(
                readChunk: (pos, count) =>
                {
                    backendCalls++;
                    int take = (int)Math.Min(count, source.Length - pos);
                    var slice = new byte[take];
                    Array.Copy(source, pos, slice, 0, take);
                    return slice;
                },
                closeHandle: null,
                length: source.Length,
                maxReadSize: 1024 * 1024);

            var dest = new byte[300 * 1024];
            int n = stream.Read(dest, 0, dest.Length);
            Assert.AreEqual(dest.Length, n);
            Assert.AreEqual(1, backendCalls);
            Assert.AreEqual(source[0], dest[0]);
            Assert.AreEqual(source[dest.Length - 1], dest[dest.Length - 1]);
        }

        [TestMethod]
        public void Dispose_OffloadsCloseHandleAndDoesNotBlockCaller()
        {
            var closeStarted = new ManualResetEventSlim(false);
            var allowCloseFinish = new ManualResetEventSlim(false);

            var stream = new SmbReadStream(
                readChunk: (_, __) => Array.Empty<byte>(),
                closeHandle: () =>
                {
                    closeStarted.Set();
                    allowCloseFinish.Wait(TimeSpan.FromSeconds(5));
                },
                length: 1024,
                maxReadSize: 65536);

            var sw = System.Diagnostics.Stopwatch.StartNew();
            stream.Dispose();
            sw.Stop();

            Assert.IsTrue(sw.ElapsedMilliseconds < 250,
                $"Dispose must return immediately without blocking on SMB CloseFile (took {sw.ElapsedMilliseconds}ms).");
            Assert.IsTrue(closeStarted.Wait(TimeSpan.FromSeconds(2)),
                "CloseFile should run on a background task.");

            allowCloseFinish.Set();
            Assert.ThrowsException<ObjectDisposedException>(() => stream.Read(new byte[4], 0, 4));
        }
    }
}
