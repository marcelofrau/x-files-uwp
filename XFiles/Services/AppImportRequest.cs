using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using XFiles.Network;

namespace XFiles.Services
{
    internal sealed class AppImportRequest
    {
        internal const string ExportUri = "xfiles-import://export/v1";
        internal const string Locations = "network-locations";
        internal const string LocationsWithPasswords = "network-locations-with-passwords";
        internal const string Preferences = "media-preferences";
        internal const int PageSize = 5;

        private static readonly Regex PackageFamilyPattern =
            new Regex(@"\A[A-Za-z0-9.-]{3,50}_[A-Za-z0-9]{13}\z");

        internal string Scope { get; }
        internal int AfterId { get; }
        internal int LocationId { get; }
        internal bool IncludesPasswords => Scope == LocationsWithPasswords;

        private AppImportRequest(string scope, int afterId, int locationId)
        {
            Scope = scope;
            AfterId = afterId;
            LocationId = locationId;
        }

        internal static bool IsPackageFamilyName(string value) =>
            !string.IsNullOrEmpty(value) && PackageFamilyPattern.IsMatch(value);

        internal static bool IsAuthorized(string caller, string trusted) =>
            IsPackageFamilyName(trusted) && string.Equals(caller, trusted, StringComparison.OrdinalIgnoreCase);

        internal static string Parse(Uri uri, object scopeValue, object afterIdValue, object locationIdValue,
            out AppImportRequest request)
        {
            request = null;
            if (uri == null || !uri.IsAbsoluteUri || uri.Scheme != "xfiles-import" || uri.Host != "export" ||
                uri.Port != -1 || uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
                return "invalid-request";
            if (uri.AbsolutePath != "/v1") return "unsupported-version";

            var scope = scopeValue as string;
            if (scope != Locations && scope != LocationsWithPasswords && scope != Preferences)
                return "invalid-request";
            if ((afterIdValue != null && (!(afterIdValue is int after) || after < 0)) ||
                (locationIdValue != null && (!(locationIdValue is int location) || location <= 0)) ||
                (afterIdValue != null && locationIdValue != null) ||
                (scope == Preferences && (afterIdValue != null || locationIdValue != null)))
                return "invalid-request";

            request = new AppImportRequest(scope, (int?)afterIdValue ?? 0, (int?)locationIdValue ?? 0);
            return "ok";
        }

        internal List<NetworkServerConfig> SelectLocations(IEnumerable<NetworkServerConfig> locations, out int nextAfterId)
        {
            var selected = locations
                .Where(location => LocationId == 0 ? location.Id > AfterId : location.Id == LocationId)
                .OrderBy(location => location.Id)
                .Take(PageSize + 1)
                .ToList();
            nextAfterId = 0;
            if (selected.Count > PageSize)
            {
                selected.RemoveAt(PageSize);
                nextAfterId = selected[PageSize - 1].Id;
            }
            return selected;
        }
    }
}
