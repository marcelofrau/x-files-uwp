using System;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Windows.ApplicationModel.Activation;
using Windows.Data.Json;
using Windows.Foundation.Collections;
using Windows.Storage;
using XFiles.Network;
using XFiles.Settings;

namespace XFiles.Services
{
    internal static class AppImportService
    {
        private const string TrustedPackageSetting = "TrustedImportPackageFamily";
        private const int MaxPayloadLength = 32 * 1024;
        private static bool _requestPending; // Accessed only by the UI dispatcher.

        internal static string TrustedPackageFamily
        {
            get
            {
                var values = ApplicationData.Current.LocalSettings.Values;
                return values.TryGetValue(TrustedPackageSetting, out var value) ? value as string : null;
            }
            set
            {
                var values = ApplicationData.Current.LocalSettings.Values;
                if (string.IsNullOrEmpty(value))
                    values.Remove(TrustedPackageSetting);
                else if (AppImportRequest.IsPackageFamilyName(value))
                    values[TrustedPackageSetting] = value;
                else
                    throw new ArgumentException("Expected a package family name.", nameof(value));
            }
        }

        internal static async Task<ValueSet> ExportAsync(ProtocolForResultsActivatedEventArgs activation,
            Func<string, Task<bool?>> confirmAsync)
        {
            string caller = activation.CallerPackageFamilyName;
            if (!AppImportRequest.IsAuthorized(caller, TrustedPackageFamily))
            {
                Log.Warn("AppImportService: rejected an unapproved caller");
                return Result("unauthorized");
            }

            var input = activation.Data;
            object Read(string key) => input != null && input.TryGetValue(key, out var value) ? value : null;

            string status = AppImportRequest.Parse(activation.Uri, Read("scope"), Read("afterId"), Read("locationId"),
                out var request);
            if (request == null) return Result(status);
            if (_requestPending) return Result("busy");

            _requestPending = true;
            try
            {
                string text = $"Share with this app?\n{caller}\n\n";
                if (request.Scope == AppImportRequest.Preferences)
                {
                    return await AuthorizeAndExportAsync(caller, confirmAsync,
                        text + "Media preferences: playback volume and last visualizer.", ExportPreferencesAsync);
                }

                await ProfileStorage.InitializeAsync();
                var locations = request.SelectLocations(await NetworkServerManager.LoadAllAsync(), out int nextAfterId);
                if (request.LocationId != 0 && locations.Count == 0) return Result("not-found");
                string contents = request.IncludesPasswords ? "Network locations and saved passwords" : "Network locations only";
                text += $"{contents} ({locations.Count})";
                foreach (var location in locations)
                    text += "\n• " + AddressForConsent(location);

                return await AuthorizeAndExportAsync(caller, confirmAsync, text, async () =>
                {
                    var entries = new JsonArray();
                    foreach (var location in locations)
                    {
                        var entry = new JsonObject
                        {
                            ["id"] = JsonValue.CreateNumberValue(location.Id),
                            ["protocol"] = JsonValue.CreateStringValue(location.Protocol.ToString().ToLowerInvariant()),
                            ["name"] = JsonValue.CreateStringValue(location.DisplayName ?? ""),
                            ["host"] = JsonValue.CreateStringValue(location.Host ?? ""),
                            ["port"] = JsonValue.CreateNumberValue(location.Port),
                            ["username"] = JsonValue.CreateStringValue(location.Username ?? ""),
                            ["share"] = JsonValue.CreateStringValue(location.Share ?? "")
                        };

                        if (request.IncludesPasswords)
                        {
                            string password = await NetworkServerManager.GetPasswordAsync(location);
                            if (password != null)
                                entry["password"] = JsonValue.CreateStringValue(password);
                        }
                        entries.Add(entry);
                    }

                    var data = new JsonObject { ["locations"] = entries };
                    if (nextAfterId != 0) data["nextAfterId"] = JsonValue.CreateNumberValue(nextAfterId);
                    return data;
                });
            }
            finally
            {
                _requestPending = false;
            }
        }

        private static async Task<ValueSet> AuthorizeAndExportAsync(string caller, Func<string, Task<bool?>> confirmAsync,
            string message, Func<Task<JsonObject>> readPayload)
        {
            bool? approved = await confirmAsync(message);
            if (!approved.HasValue) return Result("busy");
            if (!approved.Value)
            {
                Log.Dbg("AppImportService: request cancelled by the user or timed out");
                return Result("cancelled");
            }
            if (!AppImportRequest.IsAuthorized(caller, TrustedPackageFamily)) return Result("unauthorized");

            string json = (await readPayload()).Stringify();
            // Leave room for ValueSet overhead under the WinRT app-to-app payload limit.
            if (json.Length > MaxPayloadLength) return Result("too-large");
            Log.Info("AppImportService: approved export to {PackageFamily}", caller);
            var result = Result("ok");
            result["payload"] = json;
            return result;
        }

        private static async Task<JsonObject> ExportPreferencesAsync() => new JsonObject
        {
            ["mediaVolume"] = JsonValue.CreateNumberValue(await XFilesSettings.GetMediaVolumeAsync()),
            ["lastVisualizer"] = JsonValue.CreateStringValue(await XFilesSettings.GetLastVisualizerAsync())
        };

        private static string AddressForConsent(NetworkServerConfig location)
        {
            string url = NetworkUrl.Compose(location) ?? "(unknown address)";
            // Do not display embedded line breaks or bidirectional formatting from saved addresses.
            var text = new string(url.Select(c =>
                char.IsControl(c) || char.GetUnicodeCategory(c) == UnicodeCategory.Format ? ' ' : c).ToArray());
            return text.Length > 75 ? text.Substring(0, 72) + "…" : text;
        }

        internal static ValueSet Result(string status) => new ValueSet { ["version"] = 1, ["status"] = status };
    }
}
