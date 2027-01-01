using Microsoft.VisualStudio.TestTools.UnitTesting;
using XFiles.Services;

namespace XFiles.Tests
{
    [TestClass]
    public class ProbeHelpersTests
    {
        [TestMethod]
        public void SplitHttpTarget_SeparatesPathAndQuery()
        {
            ProbeHelpers.SplitHttpTarget("/logs?tail=80&file=main", out string path, out string query);
            Assert.AreEqual("/logs", path);
            Assert.AreEqual("tail=80&file=main", query);

            ProbeHelpers.SplitHttpTarget("/status", out path, out query);
            Assert.AreEqual("/status", path);
            Assert.AreEqual("", query);
        }

        [TestMethod]
        public void QueryParam_DecodesUrlValuesCaseInsensitively()
        {
            string q = "name=A+Era+do+Gelo&Index=3&seq=down%3A120%2Ca%3A100";
            Assert.AreEqual("A Era do Gelo", ProbeHelpers.QueryParam(q, "NAME"));
            Assert.AreEqual("3", ProbeHelpers.QueryParam(q, "index"));
            Assert.AreEqual("down:120,a:100", ProbeHelpers.QueryParam(q, "seq"));
            Assert.AreEqual("", ProbeHelpers.QueryParam(q, "missing"));
        }

        [TestMethod]
        public void IsControlAuthorized_RequiresPostAndHeader()
        {
            string validReq = "POST /key?name=a HTTP/1.1\r\nHost: 10.0.0.98:8765\r\nX-XFiles-Control: 1\r\n\r\n";
            Assert.IsTrue(ProbeHelpers.IsControlAuthorized("POST", validReq));
            Assert.IsFalse(ProbeHelpers.IsControlAuthorized("GET", validReq));

            string missingHeader = "POST /key?name=a HTTP/1.1\r\nHost: 10.0.0.98:8765\r\n\r\n";
            Assert.IsFalse(ProbeHelpers.IsControlAuthorized("POST", missingHeader));

            string wrongValue = "POST /key?name=a HTTP/1.1\r\nX-XFiles-Control: 0\r\n\r\n";
            Assert.IsFalse(ProbeHelpers.IsControlAuthorized("POST", wrongValue));
        }

        [TestMethod]
        public void TailLines_ReturnsLastNLines()
        {
            string text = "line1\nline2\nline3\nline4\n";
            Assert.AreEqual("line3\nline4\n", ProbeHelpers.TailLines(text, 2));
            Assert.AreEqual(text, ProbeHelpers.TailLines(text, 10));
        }

        [TestMethod]
        public void ParseInputSequence_ParsesKeysAndClampsDelays()
        {
            var steps = ProbeHelpers.ParseInputSequence("down:150, A , x:99999, wait:50");
            Assert.AreEqual(4, steps.Count);
            Assert.AreEqual(("down", 150), steps[0]);
            Assert.AreEqual(("a", 120), steps[1]);
            Assert.AreEqual(("x", 10000), steps[2]);
            Assert.AreEqual(("wait", 50), steps[3]);
        }
    }
}
