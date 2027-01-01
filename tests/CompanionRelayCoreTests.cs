using Microsoft.VisualStudio.TestTools.UnitTesting;
using XFiles.Services;

namespace XFiles.Tests
{
    [TestClass]
    public class CompanionRelayCoreTests
    {
        [TestMethod]
        public void BuildDiscoverPacket_UsesXboxPortZeroAndAppTag()
        {
            string pkt = CompanionRelayCore.BuildDiscoverPacket("2.0.0.1534");
            Assert.IsTrue(pkt.Contains("\"type\":\"xbv-discover\""));
            Assert.IsTrue(pkt.Contains("\"xboxPort\":0"));
            Assert.IsTrue(pkt.Contains("\"version\":\"2.0.0.1534\""));
            Assert.IsTrue(pkt.Contains("\"app\":\"x-files\""));
        }

        [TestMethod]
        public void NormalizeRelayUrl_AddsSchemeAndTrimsSlash()
        {
            Assert.AreEqual("http://10.0.0.42:8766", CompanionRelayCore.NormalizeRelayUrl("  10.0.0.42:8766/  "));
            Assert.AreEqual("http://192.168.1.50:8766", CompanionRelayCore.NormalizeRelayUrl("http://192.168.1.50:8766///"));
            Assert.AreEqual("https://host.local:8766", CompanionRelayCore.NormalizeRelayUrl("https://host.local:8766/"));
            Assert.IsNull(CompanionRelayCore.NormalizeRelayUrl(""));
            Assert.IsNull(CompanionRelayCore.NormalizeRelayUrl("ftp://10.0.0.42:8766"));
        }

        [TestMethod]
        public void BuildWdpRelayBaseUrl_AppendsWdpPrefixOnce()
        {
            Assert.AreEqual("http://10.0.0.42:8766/relay/wdp",
                CompanionRelayCore.BuildWdpRelayBaseUrl("http://10.0.0.42:8766/"));
            Assert.AreEqual("http://10.0.0.42:8766/relay/wdp",
                CompanionRelayCore.BuildWdpRelayBaseUrl("http://10.0.0.42:8766/relay/wdp/"));
            Assert.IsNull(CompanionRelayCore.BuildWdpRelayBaseUrl("   "));
        }

        [TestMethod]
        public void TryParseRelayOffer_ParsesFullV3Offer()
        {
            const string json =
                "{\"type\":\"xbv-relay-offer\",\"relayUrl\":\"http://10.0.0.42:8766/\",\"token\":\"0123456789abcdef0123456789abcdef\"," +
                "\"hostName\":\"Marcelo-PC\",\"platform\":\"desktop\",\"version\":\"3.0.0\",\"xboxIp\":\"10.0.0.98\"," +
                "\"fullWdp\":true,\"mode\":\"full-wdp\",\"capabilities\":[\"packages\",\"filesystem\",\"wdp-full\",\"streaming\",\"smb\"]}";

            Assert.IsTrue(CompanionRelayCore.TryParseRelayOffer(json, out var info));
            Assert.IsNotNull(info);
            Assert.AreEqual("http://10.0.0.42:8766", info.RelayUrl);
            Assert.AreEqual("0123456789abcdef0123456789abcdef", info.Token);
            Assert.AreEqual("Marcelo-PC", info.HostName);
            Assert.AreEqual("desktop", info.Platform);
            Assert.AreEqual("3.0.0", info.Version);
            Assert.AreEqual("10.0.0.98", info.XboxIp);
            Assert.IsTrue(info.FullWdp);
            Assert.AreEqual("full-wdp", info.Mode);
            Assert.IsTrue(info.SupportsFilesystem);
            Assert.AreEqual("Marcelo-PC", info.DisplayLabel);
            Assert.AreEqual("Relay: Marcelo-PC (desktop v3.0.0)", CompanionRelayCore.FormatRelayStatus(info));
        }

        [TestMethod]
        public void TryParseRelayOffer_RejectsWrongTypeMissingTokenOrInvalidUrl()
        {
            Assert.IsFalse(CompanionRelayCore.TryParseRelayOffer(
                "{\"type\":\"other\",\"relayUrl\":\"http://10.0.0.42:8766\",\"token\":\"abc\"}", out _));
            Assert.IsFalse(CompanionRelayCore.TryParseRelayOffer(
                "{\"type\":\"xbv-relay-offer\",\"relayUrl\":\"http://10.0.0.42:8766\",\"token\":\"\"}", out _));
            Assert.IsFalse(CompanionRelayCore.TryParseRelayOffer(
                "{\"type\":\"xbv-relay-offer\",\"relayUrl\":\"\",\"token\":\"abc\"}", out _));
            Assert.IsFalse(CompanionRelayCore.TryParseRelayOffer("not json", out _));
        }

        [TestMethod]
        public void TryParsePingResponse_RequiresOkAndXboxConnected()
        {
            var info = new CompanionRelayInfo { RelayUrl = "http://10.0.0.42:8766", Token = "tok" };

            Assert.IsTrue(CompanionRelayCore.TryParsePingResponse(
                "{\"ok\":true,\"xboxConnected\":true,\"hostName\":\"Pixel 9\",\"platform\":\"android\",\"version\":\"3.0.0\",\"fullWdp\":true,\"capabilities\":[\"filesystem\"]}",
                info));
            Assert.AreEqual("Pixel 9", info.HostName);
            Assert.AreEqual("android", info.Platform);
            Assert.IsTrue(info.SupportsFilesystem);

            Assert.IsFalse(CompanionRelayCore.TryParsePingResponse(
                "{\"ok\":true,\"xboxConnected\":false,\"hostName\":\"Pixel 9\"}",
                info));
            Assert.IsFalse(CompanionRelayCore.TryParsePingResponse(
                "{\"ok\":false,\"xboxConnected\":true}",
                info));
        }

        [TestMethod]
        public void DisplayLabel_FallsBackToHostWhenHostNameEmpty()
        {
            var info = new CompanionRelayInfo { RelayUrl = "http://192.168.1.77:8766", HostName = "" };
            Assert.AreEqual("192.168.1.77", info.DisplayLabel);
        }
    }
}
