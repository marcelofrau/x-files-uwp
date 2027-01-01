using System;
using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using XFiles.Network;
using XFiles.Services;

namespace XFiles.Tests
{
    [TestClass]
    public class AppImportRequestTests
    {
        private const string TrustedPackage = "XAmp.Xbox_jgz7qwhvc5jpc";

        [DataTestMethod]
        [DataRow("XAmp.Xbox_jgz7qwhvc5jpc", true)]
        [DataRow("xamp.xbox_jgz7qwhvc5jpc", true)]
        [DataRow("XAmp.Xbox_aaaaaaaaaaaaa", false)]
        [DataRow("Another.Xbox_jgz7qwhvc5jpc", false)]
        [DataRow("", false)]
        public void AuthorizationMatchesTheWholeOperatingSystemPackageFamily(string caller, bool allowed)
        {
            Assert.AreEqual(allowed, AppImportRequest.IsAuthorized(caller, TrustedPackage));
            Assert.IsFalse(AppImportRequest.IsAuthorized(caller, null));
        }

        [DataTestMethod]
        [DataRow("xfiles-import://export/v2", "network-locations", null, null, "unsupported-version")]
        [DataRow("xfiles-import://export/v1?passwords=true", "network-locations", null, null, "invalid-request")]
        [DataRow("xfiles-import://other/v1", "network-locations", null, null, "invalid-request")]
        [DataRow("xfiles-import://export/v1", "unknown", null, null, "invalid-request")]
        [DataRow("xfiles-import://export/v1", "network-locations", "-1", null, "invalid-request")]
        [DataRow("xfiles-import://export/v1", "network-locations", -1, null, "invalid-request")]
        [DataRow("xfiles-import://export/v1", "network-locations", 1, 2, "invalid-request")]
        [DataRow("xfiles-import://export/v1", "media-preferences", null, 2, "invalid-request")]
        public void InvalidInputDoesNotProduceAnExportRequest(string uri, string scope, object afterId,
            object locationId, string expected)
        {
            Assert.AreEqual(expected, AppImportRequest.Parse(new Uri(uri), scope, afterId, locationId, out var request));
            Assert.IsNull(request);
        }

        [DataTestMethod]
        [DataRow("network-locations", false)]
        [DataRow("network-locations-with-passwords", true)]
        [DataRow("media-preferences", false)]
        public void OnlyTheExplicitPasswordScopeEnablesPasswordAccess(string scope, bool includesPasswords)
        {
            Assert.AreEqual("ok", AppImportRequest.Parse(new Uri(AppImportRequest.ExportUri), scope, null, null, out var request));
            Assert.AreEqual(includesPasswords, request.IncludesPasswords);
        }

        [TestMethod]
        public void PaginationReturnsOnlyTheEntriesTheUserWillBeAskedToShare()
        {
            var locations = Enumerable.Range(1, 12).Reverse().Select(id => new NetworkServerConfig { Id = id });
            AppImportRequest.Parse(new Uri(AppImportRequest.ExportUri), AppImportRequest.Locations, 5, null, out var request);

            var page = request.SelectLocations(locations, out int cursor);
            CollectionAssert.AreEqual(new[] { 6, 7, 8, 9, 10 }, page.Select(location => location.Id).ToArray());
            Assert.AreEqual(10, cursor);
        }

        [TestMethod]
        public void SelectedLocationDoesNotIncludeOtherCredentials()
        {
            var locations = Enumerable.Range(1, 4).Select(id => new NetworkServerConfig { Id = id });
            AppImportRequest.Parse(new Uri(AppImportRequest.ExportUri), AppImportRequest.LocationsWithPasswords,
                null, 3, out var request);

            Assert.AreEqual(3, request.SelectLocations(locations, out int cursor).Single().Id);
            Assert.AreEqual(0, cursor);
        }
    }
}
