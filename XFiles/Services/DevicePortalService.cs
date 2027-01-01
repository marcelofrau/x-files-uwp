using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Windows.Data.Json;
using Windows.Security.Cryptography.Certificates;
using Windows.Storage.Streams;
using Windows.Web.Http;
using Windows.Web.Http.Filters;
using Windows.Web.Http.Headers;
using XFiles.FileSystem;

namespace XFiles.Services
{
    /// <summary>
    /// Client for the Xbox Developer Mode Device Portal REST API.
    /// Probe phase: tries the HTTPS/HTTP portal endpoints on 127.0.0.1 to determine
    /// whether the app running on the console can reach its own portal.
    /// Credentials come from runtime state (SQLite settings), set via SetCredentials.
    /// </summary>
    internal static class DevicePortalService
    {
        private const int HttpsPort = 11443;
        private const int HttpPort = 80;
        private const string KnownFoldersPath = "/api/filesystem/apps/knownfolders";
        private const int DirectHttpsTimeoutMs = 1300;
        private const int DirectHttpTimeoutMs = 700;
        private const int RelayDiscoveryTimeoutMs = 1300;

        private static readonly object Sync = new object();
        private static bool _probeRan;
        private static bool _probeRunning;
        private static bool _probeRerun;
        private static string _baseUrl;
        private static string _probeStatus = "not run";
        private static PortalTransportMode _transportMode = PortalTransportMode.None;
        private static CompanionRelayInfo _activeRelay;
        private static bool _relayWithoutFilesystem;
        private static string _relayWithoutFilesystemHost;

        private static string _runtimeUser;
        private static string _runtimePass;
        private static Windows.Web.Http.HttpClient _client;
        private static HttpBaseProtocolFilter _filter;
        private static string _csrfToken;
        private static bool _accessDeniedRaised;

        public static event Action ProbeCompleted;

        /// <summary>
        /// Raised when the portal returns HTTP 401 (credentials rejected) and the app
        /// has no usable credentials. MillerColumnsPage opens the credentials dialog.
        /// Guarded — fires at most once until ResetAccessDenied() is called.
        /// </summary>
        public static event Action CredentialsRequired;

        public static bool HasCredentials =>
            !string.IsNullOrEmpty(_runtimeUser) && !string.IsNullOrEmpty(_runtimePass);

        public static string BaseUrl => _baseUrl;

        public static string ProbeStatus => _probeStatus;

        public static bool IsPortalConnected => !string.IsNullOrEmpty(_baseUrl);

        public static PortalTransportMode TransportMode => _transportMode;

        public static bool IsUsingRelay => _transportMode == PortalTransportMode.CompanionRelay;

        public static CompanionRelayInfo ActiveRelay => _activeRelay;

        public static bool RelayDetectedWithoutFilesystem => _relayWithoutFilesystem;

        public static string RelayHostLabel =>
            _activeRelay?.DisplayLabel ?? _relayWithoutFilesystemHost ?? "";

        private static string CurrentUser => _runtimeUser;
        private static string CurrentPassword => _runtimePass;

        /// <summary>
        /// Sets the portal credentials in memory. Takes precedence over nothing else —
        /// credentials come exclusively from the SQLite settings (PortalUser/PortalPass),
        /// never from a build-time .env. Rebuilds the portal client so the new
        /// credentials apply immediately.
        /// </summary>
        public static void SetCredentials(string user, string pass)
        {
            lock (Sync)
            {
                _runtimeUser = user;
                _runtimePass = pass;
                _csrfToken = null;
                ResetPortalClient();
            }
            Log.Dbg("DevicePortal.SetCredentials: runtime credentials set (user={User})", user);
        }

        /// <summary>
        /// Re-arms the CredentialsRequired event so a new 401 after fixing credentials
        /// can prompt again. Called on portal drill-in.
        /// </summary>
        public static void ResetAccessDenied()
        {
            _accessDeniedRaised = false;
        }

        /// <summary>
        /// Clears stored runtime credentials and resets the probe state so a later
        /// drill-in re-prompts for credentials and re-probes from scratch.
        /// </summary>
        public static void ClearPortalCredentials()
        {
            lock (Sync)
            {
                _runtimeUser = string.Empty;
                _runtimePass = string.Empty;
                _csrfToken = null;
                _accessDeniedRaised = false;
                if (_transportMode != PortalTransportMode.CompanionRelay)
                {
                    _baseUrl = null;
                    _transportMode = PortalTransportMode.None;
                    _probeRan = false;
                    _probeStatus = "not run";
                    ResetPortalClient();
                }
            }
            Log.Info("DevicePortal.ClearPortalCredentials: runtime credentials cleared (transport={Mode})", _transportMode);
        }

        /// <summary>
        /// Clears an active Companion Relay connection (for example after the Companion app
        /// closes on the PC/Android) so the next User Folders open triggers fresh discovery.
        /// </summary>
        public static void InvalidateRelayConnection(string reason)
        {
            lock (Sync)
            {
                if (_transportMode != PortalTransportMode.CompanionRelay) return;
                _baseUrl = null;
                _transportMode = PortalTransportMode.None;
                _activeRelay = null;
                _probeRan = false;
                _probeStatus = string.IsNullOrEmpty(reason) ? "relay disconnected" : reason;
                ResetPortalClient();
            }
            Log.Warn("DevicePortal.Relay: connection invalidated ({Reason})", reason ?? "unknown");
        }

        /// <summary>
        /// Fire-and-forget probe, safe to call repeatedly. Logs results to the
        /// central log viewer. Runs once per process unless force is set (About + Y).
        /// </summary>
        public static void ProbeAsync(bool force = false)
        {
            lock (Sync)
            {
                if (_probeRunning)
                {
                    // A probe is in flight (e.g. a previous dialog run still finishing).
                    // Queue a rerun so the new subscriber still gets a completion event.
                    _probeRerun = true;
                    Log.Dbg("DevicePortal.Probe: already running, queuing rerun");
                    return;
                }
                if (_probeRan && !force)
                {
                    Log.Dbg("DevicePortal.Probe: already ran, skipping");
                    return;
                }
                _probeRan = true;
                _probeRunning = true;
            }

            _probeStatus = "probing…";
            _ = ProbeCoreAsync();
        }

        private static async Task ProbeCoreAsync()
        {
            try
            {
                lock (Sync)
                {
                    _baseUrl = null;
                    _transportMode = PortalTransportMode.None;
                    _activeRelay = null;
                    _relayWithoutFilesystem = false;
                    _relayWithoutFilesystemHost = null;
                    _csrfToken = null;
                    ResetPortalClient();
                }

                // Run direct loopback probe (if credentials exist) and LAN XB Homebrew Vault
                // Companion Relay discovery in parallel. Direct loopback wins if reachable
                // (lowest latency); otherwise Companion Relay provides zero-SSH, zero-loopback-exempt
                // access even when no Device Portal credentials are saved in X-Files.
                using (var relayCts = new CancellationTokenSource())
                {
                    var relayTask = DiscoverAndVerifyRelayAsync(relayCts.Token);
                    string directBaseUrl = null;

                    if (HasCredentials)
                    {
                        var hosts = GetCandidateHosts();
                        Log.Info("DevicePortal.Probe: probing direct loopback ({Hosts}) + XBVault Companion Relay (UDP :{Port})",
                            string.Join(", ", hosts), CompanionRelayCore.DefaultDiscoveryUdpPort);

                        foreach (var host in hosts)
                        {
                            directBaseUrl = await TestHttpGetAsync(host, HttpsPort, useTls: true, DirectHttpsTimeoutMs);
                            if (directBaseUrl != null) break;

                            // Skip HTTP :80 fallback wait if Companion Relay already verified cleanly.
                            if (relayTask.IsCompleted && relayTask.Status == TaskStatus.RanToCompletion &&
                                relayTask.Result != null && relayTask.Result.Success)
                                break;

                            directBaseUrl = await TestHttpGetAsync(host, HttpPort, useTls: false, DirectHttpTimeoutMs);
                            if (directBaseUrl != null) break;
                        }
                    }
                    else
                    {
                        Log.Info("DevicePortal.Probe: no direct portal credentials — scanning LAN for XBVault Companion Relay (UDP :{Port})",
                            CompanionRelayCore.DefaultDiscoveryUdpPort);
                    }

                    if (directBaseUrl != null)
                    {
                        relayCts.Cancel();
                        lock (Sync)
                        {
                            _baseUrl = directBaseUrl;
                            _transportMode = PortalTransportMode.DirectLoopback;
                            _activeRelay = null;
                            ResetPortalClient();
                        }
                        _probeStatus = "Direct: " + directBaseUrl;
                        Log.Info("DevicePortal.Probe: WORKING direct base URL: {BaseUrl}", directBaseUrl);
                        await DeepProbeAsync(directBaseUrl);
                        return;
                    }

                    var relayResult = await relayTask;
                    if (relayResult != null && relayResult.Success)
                    {
                        string relayBaseUrl = CompanionRelayCore.BuildWdpRelayBaseUrl(relayResult.Info.RelayUrl);
                        lock (Sync)
                        {
                            _baseUrl = relayBaseUrl;
                            _transportMode = PortalTransportMode.CompanionRelay;
                            _activeRelay = relayResult.Info;
                            ResetPortalClient();
                        }
                        _probeStatus = CompanionRelayCore.FormatRelayStatus(relayResult.Info);
                        Log.Info("DevicePortal.Probe: WORKING Companion Relay ({Status}) => {BaseUrl}",
                            _probeStatus, relayBaseUrl);
                        return;
                    }

                    if (relayResult != null && relayResult.Forbidden)
                    {
                        _relayWithoutFilesystem = true;
                        _relayWithoutFilesystemHost = relayResult.Info?.DisplayLabel ?? "XB Homebrew Vault";
                        _probeStatus = "XBVault found (" + _relayWithoutFilesystemHost + "), but filesystem relay was denied (HTTP 403)";
                        Log.Warn("DevicePortal.Probe: {Status}", _probeStatus);
                        return;
                    }

                    if (!HasCredentials)
                    {
                        _probeStatus = "no XBVault relay found; portal credentials not set";
                        Log.Warn("DevicePortal.Probe: no XBVault Companion Relay found on LAN and no direct portal credentials configured");
                    }
                    else
                    {
                        _probeStatus = "portal unreachable (no loopback or XBVault relay)";
                        Log.Warn("DevicePortal.Probe: neither direct loopback nor XBVault Companion Relay reachable");
                    }
                }
            }
            catch (Exception ex)
            {
                _probeStatus = "probe error";
                Log.Err("DevicePortal.Probe: exception: {Message}", ex);
            }
            finally
            {
                bool rerun;
                lock (Sync)
                {
                    _probeRunning = false;
                    rerun = _probeRerun;
                    _probeRerun = false;
                    if (rerun) _probeRunning = true;
                }
                ProbeCompleted?.Invoke();
                if (rerun)
                {
                    _probeStatus = "probing…";
                    _ = ProbeCoreAsync();
                }
            }
        }

        private sealed class RelayProbeResult
        {
            public bool Success;
            public bool Forbidden;
            public CompanionRelayInfo Info;
        }

        private static string GetAppVersionString()
        {
            try
            {
                var v = Windows.ApplicationModel.Package.Current.Id.Version;
                return $"{v.Major}.{v.Minor}.{v.Build}.{v.Revision}";
            }
            catch
            {
                return "2.0.0";
            }
        }

        private static async Task<RelayProbeResult> DiscoverAndVerifyRelayAsync(CancellationToken ct)
        {
            try
            {
                var offer = await CompanionRelayDiscovery.DiscoverAsync(
                    GetAppVersionString(), RelayDiscoveryTimeoutMs, ct);
                if (offer == null || ct.IsCancellationRequested)
                    return null;

                var filter = new HttpBaseProtocolFilter();
                filter.CacheControl.ReadBehavior = HttpCacheReadBehavior.MostRecent;
                filter.IgnorableServerCertificateErrors.Add(ChainValidationResult.Untrusted);
                filter.IgnorableServerCertificateErrors.Add(ChainValidationResult.InvalidName);
                filter.IgnorableServerCertificateErrors.Add(ChainValidationResult.Expired);
                filter.IgnorableServerCertificateErrors.Add(ChainValidationResult.RevocationFailure);

                using (filter)
                using (var client = new HttpClient(filter))
                {
                    client.DefaultRequestHeaders.TryAppendWithoutValidation(CompanionRelayCore.RelayTokenHeader, offer.Token);

                    // 1. Verify /relay/ping (confirms token + Companion connected to Xbox Device Portal)
                    var pingUrl = offer.RelayUrl + CompanionRelayCore.PingPath;
                    using (var pingTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(3)))
                    using (var linked = CancellationTokenSource.CreateLinkedTokenSource(pingTimeout.Token, ct))
                    using (var pingResp = await client.GetAsync(new Uri(pingUrl)).AsTask(linked.Token))
                    {
                        var pingBody = await pingResp.Content.ReadAsStringAsync();
                        if (!pingResp.IsSuccessStatusCode)
                        {
                            Log.Warn("DevicePortal.Relay: ping {Url} => HTTP {Status}", pingUrl, (int)pingResp.StatusCode);
                            return null;
                        }
                        if (!CompanionRelayCore.TryParsePingResponse(pingBody, offer))
                        {
                            Log.Warn("DevicePortal.Relay: ping rejected (Companion not connected to Xbox): {Body}", Truncate(pingBody, 240));
                            return null;
                        }
                    }

                    // 2. Verify filesystem endpoint (/relay/wdp/api/filesystem/apps/knownfolders)
                    var kfUrl = CompanionRelayCore.BuildWdpRelayBaseUrl(offer.RelayUrl) + KnownFoldersPath;
                    var sw = Stopwatch.StartNew();
                    using (var kfTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(4)))
                    using (var linked = CancellationTokenSource.CreateLinkedTokenSource(kfTimeout.Token, ct))
                    using (var kfResp = await client.GetAsync(new Uri(kfUrl)).AsTask(linked.Token))
                    {
                        sw.Stop();
                        if (kfResp.IsSuccessStatusCode)
                        {
                            var body = await kfResp.Content.ReadAsStringAsync();
                            Log.Info("DevicePortal.Relay: {Url} => HTTP {Status} in {Ms}ms — KnownFolders: {Body}",
                                kfUrl, (int)kfResp.StatusCode, sw.ElapsedMilliseconds, Truncate(body, 200));
                            return new RelayProbeResult { Success = true, Info = offer };
                        }
                        if (kfResp.StatusCode == HttpStatusCode.Forbidden)
                        {
                            Log.Warn("DevicePortal.Relay: {Url} => HTTP 403 (Companion Relay blocked filesystem route)", kfUrl);
                            return new RelayProbeResult { Forbidden = true, Info = offer };
                        }
                        Log.Warn("DevicePortal.Relay: {Url} => HTTP {Status} in {Ms}ms",
                            kfUrl, (int)kfResp.StatusCode, sw.ElapsedMilliseconds);
                        return null;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                return null;
            }
            catch (Exception ex)
            {
                Log.Warn("DevicePortal.Relay: discovery/verification failed: {Message}", ex.Message);
                return null;
            }
        }

        private static async Task<bool> TryRefreshRelaySessionAsync(CancellationToken ct = default)
        {
            Log.Info("DevicePortal.Relay: attempting transparent session refresh via UDP discovery");
            var refreshed = await DiscoverAndVerifyRelayAsync(ct);
            if (refreshed != null && refreshed.Success)
            {
                string relayBaseUrl = CompanionRelayCore.BuildWdpRelayBaseUrl(refreshed.Info.RelayUrl);
                lock (Sync)
                {
                    _baseUrl = relayBaseUrl;
                    _transportMode = PortalTransportMode.CompanionRelay;
                    _activeRelay = refreshed.Info;
                    ResetPortalClient();
                }
                _probeStatus = CompanionRelayCore.FormatRelayStatus(refreshed.Info);
                Log.Info("DevicePortal.Relay: session refreshed ({Status})", _probeStatus);
                return true;
            }
            InvalidateRelayConnection("XBVault Companion Relay disconnected");
            return false;
        }

        /// <summary>
        /// HTTP GET against the portal, both HTTPS (with cert-ignore filter) and
        /// plain HTTP variants. Returns the working base URL on success, null otherwise.
        /// </summary>
        private static async Task<string> TestHttpGetAsync(string host, int port, bool useTls, int timeoutMs)
        {
            var scheme = useTls ? "https" : "http";
            var uriHost = useTls && host == "::1" ? "[::1]" : host;
            var url = $"{scheme}://{uriHost}:{port}{KnownFoldersPath}";

            Windows.Web.Http.HttpClient client;
            HttpBaseProtocolFilter filter = null;
            if (useTls)
            {
                filter = new HttpBaseProtocolFilter();
                // Dev portal uses a self-signed cert; connecting by IP also trips name validation.
                filter.IgnorableServerCertificateErrors.Add(ChainValidationResult.Untrusted);
                filter.IgnorableServerCertificateErrors.Add(ChainValidationResult.InvalidName);
                filter.IgnorableServerCertificateErrors.Add(ChainValidationResult.Expired);
                filter.IgnorableServerCertificateErrors.Add(ChainValidationResult.RevocationFailure);
                client = new HttpClient(filter);
            }
            else
            {
                client = new HttpClient();
            }

            var auth = Convert.ToBase64String(
                Encoding.UTF8.GetBytes($"{CurrentUser}:{CurrentPassword}"));
            client.DefaultRequestHeaders.Authorization = new HttpCredentialsHeaderValue("Basic", auth);

            var sw = Stopwatch.StartNew();
            try
            {
                using (var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(timeoutMs)))
                using (var resp = await client.GetAsync(new Uri(url)).AsTask(cts.Token))
                {
                    sw.Stop();
                    if (resp.IsSuccessStatusCode)
                    {
                        var body = await resp.Content.ReadAsStringAsync();
                        string hostForUrl = host.Contains(":") ? $"[{host}]" : host;
                        string working = $"{scheme}://{hostForUrl}:{port}";
                        Log.Info("DevicePortal.Probe: {Url} => HTTP {Status} in {Elapsed}ms — CONNECTED. KnownFolders: {Body}",
                            url, (int)resp.StatusCode, sw.ElapsedMilliseconds, body.Trim());
                        return working;
                    }
                    Log.Warn("DevicePortal.Probe: {Url} => HTTP {Status} in {Elapsed}ms",
                        url, (int)resp.StatusCode, sw.ElapsedMilliseconds);
                }
            }
            catch (OperationCanceledException)
            {
                sw.Stop();
                Log.Warn("DevicePortal.Probe: {Url} TIMEOUT after {Elapsed}ms", url, sw.ElapsedMilliseconds);
            }
            catch (Exception ex)
            {
                sw.Stop();
                Log.Warn("DevicePortal.Probe: {Url} FAILED in {Elapsed}ms: {Message}", url, sw.ElapsedMilliseconds, ex.Message);
            }
            finally
            {
                client.Dispose();
                filter?.Dispose();
            }
            return null;
        }

        /// <summary>
        /// Deep probe: once a base URL works, validate the actual portal REST endpoints
        /// used to browse another app's AppData — list packages, list LocalAppData of a
        /// non-system package, and read one small config file. This proves the full
        /// elevated path (auth + endpoint shape) works before we build the feature on it.
        /// </summary>
        private static async Task DeepProbeAsync(string baseUrl)
        {
            bool useTls = baseUrl.StartsWith("https:", StringComparison.Ordinal);
            HttpBaseProtocolFilter filter;
            var client = CreatePortalClient(useTls, out filter);
            using (client)
            using (filter)
            {
                await ProbePackagesAsync(client, baseUrl);
            }
        }

        private static Windows.Web.Http.HttpClient CreatePortalClient(bool useTls, out HttpBaseProtocolFilter filter)
        {
            filter = null;
            if (useTls)
            {
                filter = new HttpBaseProtocolFilter();
                filter.IgnorableServerCertificateErrors.Add(ChainValidationResult.Untrusted);
                filter.IgnorableServerCertificateErrors.Add(ChainValidationResult.InvalidName);
                filter.IgnorableServerCertificateErrors.Add(ChainValidationResult.Expired);
                filter.IgnorableServerCertificateErrors.Add(ChainValidationResult.RevocationFailure);
            }
            var client = new HttpClient(filter);
            var auth = Convert.ToBase64String(
                Encoding.UTF8.GetBytes($"{CurrentUser}:{CurrentPassword}"));
            client.DefaultRequestHeaders.Authorization = new HttpCredentialsHeaderValue("Basic", auth);
            return client;
        }

        private static async Task ProbePackagesAsync(Windows.Web.Http.HttpClient client, string baseUrl)
        {
            var url = baseUrl + "/api/app/packagemanager/packages";
            try
            {
                using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
                using (var resp = await client.GetAsync(new Uri(url)).AsTask(cts.Token))
                {
                    var body = await resp.Content.ReadAsStringAsync();
                    if (!resp.IsSuccessStatusCode)
                    {
                        Log.Warn("DevicePortal.Probe: packages => HTTP {Status}", (int)resp.StatusCode);
                        return;
                    }

                    JsonValue val;
                    try { val = JsonValue.Parse(body); }
                    catch (Exception ex)
                    {
                        Log.Warn("DevicePortal.Probe: packages parse failed: {Message} — body: {Body}",
                            ex.Message, Truncate(body));
                        return;
                    }

                    JsonArray pkgs;
                    if (val.ValueType == JsonValueType.Array)
                    {
                        pkgs = val.GetArray();
                    }
                    else if (val.ValueType == JsonValueType.Object &&
                        (val.GetObject().ContainsKey("Packages") || val.GetObject().ContainsKey("InstalledPackages")))
                    {
                        var obj = val.GetObject();
                        pkgs = obj.ContainsKey("InstalledPackages")
                            ? obj["InstalledPackages"].GetArray()
                            : obj["Packages"].GetArray();
                    }
                    else
                    {
                        Log.Warn("DevicePortal.Probe: packages response unexpected shape — body: {Body}", Truncate(body));
                        return;
                    }

                    var candidates = new List<string>();
                    foreach (var p in pkgs)
                    {
                        var o = p.GetObject();
                        var family = o.ContainsKey("PackageFamilyName") ? o["PackageFamilyName"].GetString() : "";
                        if (family.StartsWith("Microsoft.", StringComparison.OrdinalIgnoreCase)) continue;
                        var isFramework = o.ContainsKey("IsFramework") && o["IsFramework"].GetBoolean();
                        if (isFramework) continue;
                        var full = o.ContainsKey("PackageFullName") ? o["PackageFullName"].GetString() : "";
                        if (full.Length == 0) continue;
                        candidates.Add(full);
                    }

                    Log.Info("DevicePortal.Probe: packages => HTTP 200, {Total} total, {N} non-system: {First}",
                        pkgs.Count, candidates.Count, string.Join(", ", candidates.Take(6)));

                    foreach (var fullName in candidates.Take(2))
                        await ProbeLocalAppDataAsync(client, baseUrl, fullName);
                }
            }
            catch (Exception ex)
            {
                Log.Warn("DevicePortal.Probe: packages FAILED: {Message}", ex.Message);
            }
        }

        private static async Task ProbeLocalAppDataAsync(Windows.Web.Http.HttpClient client, string baseUrl, string packageFullName)
        {
            var url = baseUrl + "/api/filesystem/apps/files?knownfolderid=LocalAppData&packagefullname=" +
                      Uri.EscapeDataString(packageFullName);
            try
            {
                using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
                using (var resp = await client.GetAsync(new Uri(url)).AsTask(cts.Token))
                {
                    var body = await resp.Content.ReadAsStringAsync();
                    if (!resp.IsSuccessStatusCode)
                    {
                        Log.Warn("DevicePortal.Probe: LocalAppData '{Pkg}' => HTTP {Status}",
                            packageFullName, (int)resp.StatusCode);
                        return;
                    }

                    var items = new List<(string Path, string Type, long Size)>();
                    try
                    {
                        var val = JsonValue.Parse(body);
                        JsonArray arr = null;
                        if (val.ValueType == JsonValueType.Array) arr = val.GetArray();
                        else if (val.ValueType == JsonValueType.Object && val.GetObject().ContainsKey("items"))
                            arr = val.GetObject()["items"].GetArray();

                        if (arr == null)
                        {
                            Log.Warn("DevicePortal.Probe: LocalAppData '{Pkg}' unexpected shape — body: {Body}",
                                packageFullName, Truncate(body));
                        }
                        else
                        {
                            foreach (var it in arr)
                            {
                                var o = it.GetObject();
                                string path = o.ContainsKey("path") ? o["path"].GetString() : "?";
                                string type = o.ContainsKey("type") ? o["type"].GetString() : "?";
                                long size = o.ContainsKey("size") ? (long)o["size"].GetNumber() : 0;
                                items.Add((path, type, size));
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        Log.Warn("DevicePortal.Probe: LocalAppData parse failed: {Message} — body: {Body}",
                            ex.Message, Truncate(body));
                    }

                    Log.Info("DevicePortal.Probe: LocalAppData '{Pkg}' => HTTP 200, {N} items: {First}",
                        packageFullName, items.Count,
                        string.Join(", ", items.Select(i => i.Path).Take(10)));

                    var smallFile = items.FirstOrDefault(i =>
                        i.Type.Equals("File", StringComparison.OrdinalIgnoreCase) && i.Size > 0 && i.Size < 512 * 1024);
                    if (smallFile.Path != null)
                        await ProbePortalFileAsync(client, baseUrl, packageFullName, smallFile.Path, smallFile.Size);
                }
            }
            catch (Exception ex)
            {
                Log.Warn("DevicePortal.Probe: LocalAppData '{Pkg}' FAILED: {Message}", packageFullName, ex.Message);
            }
        }

        private static async Task ProbePortalFileAsync(Windows.Web.Http.HttpClient client, string baseUrl,
            string packageFullName, string relativePath, long size)
        {
            var url = baseUrl + "/api/filesystem/apps/file?knownfolderid=LocalAppData&packagefullname=" +
                      Uri.EscapeDataString(packageFullName) + "&filename=" + Uri.EscapeDataString(relativePath);
            try
            {
                using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
                using (var resp = await client.GetAsync(new Uri(url)).AsTask(cts.Token))
                {
                    var body = await resp.Content.ReadAsStringAsync();
                    if (!resp.IsSuccessStatusCode)
                    {
                        Log.Warn("DevicePortal.Probe: file '{Pkg}\\{Path}' => HTTP {Status}",
                            packageFullName, relativePath, (int)resp.StatusCode);
                        return;
                    }
                    string preview = body.Replace("\r", " ").Replace("\n", " ").Trim();
                    if (preview.Length > 120) preview = preview.Substring(0, 120) + "…";
                    Log.Info("DevicePortal.Probe: file '{Pkg}\\{Path}' ({Size} bytes) => HTTP 200: {Preview}",
                        packageFullName, relativePath, size, preview);
                }
            }
            catch (Exception ex)
            {
                Log.Warn("DevicePortal.Probe: file '{Pkg}\\{Path}' FAILED: {Message}", packageFullName, relativePath, ex.Message);
            }
        }

        // ---- Portal browsing / transfer API (runtime credentials + CSRF) ----

        private static void ResetPortalClient()
        {
            _client?.Dispose();
            _filter?.Dispose();
            _client = null;
            _filter = null;
        }

        private static void EnsurePortalClient()
        {
            if (_client != null) return;

            _filter = new HttpBaseProtocolFilter();
            _filter.CacheControl.ReadBehavior = HttpCacheReadBehavior.MostRecent;
            _filter.IgnorableServerCertificateErrors.Add(ChainValidationResult.Untrusted);
            _filter.IgnorableServerCertificateErrors.Add(ChainValidationResult.InvalidName);
            _filter.IgnorableServerCertificateErrors.Add(ChainValidationResult.Expired);
            _filter.IgnorableServerCertificateErrors.Add(ChainValidationResult.RevocationFailure);

            _client = new HttpClient(_filter);
            if (_transportMode == PortalTransportMode.CompanionRelay && _activeRelay != null)
            {
                _client.DefaultRequestHeaders.TryAppendWithoutValidation(
                    CompanionRelayCore.RelayTokenHeader, _activeRelay.Token);
                Log.Dbg("DevicePortal.Client: relay client ready (base={BaseUrl}, host={Host})",
                    _baseUrl, _activeRelay.DisplayLabel);
            }
            else
            {
                var auth = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{CurrentUser}:{CurrentPassword}"));
                _client.DefaultRequestHeaders.Authorization = new HttpCredentialsHeaderValue("Basic", auth);
                Log.Dbg("DevicePortal.Client: direct portal client ready (base={BaseUrl})", _baseUrl);
            }
        }

        private static async Task<Windows.Web.Http.HttpResponseMessage> GetPortalAsync(
            string pathAndQuery, int timeoutSeconds = 30, CancellationToken ct = default,
            HttpCompletionOption completionOption = HttpCompletionOption.ResponseContentRead)
        {
            if (string.IsNullOrEmpty(BaseUrl))
                throw new PortalRequestException(503, "Device Portal is not connected");
            EnsurePortalClient();
            var url = BaseUrl + pathAndQuery;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds)))
            using (var linked = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, ct))
            {
                try
                {
                    var resp = await _client.GetAsync(new Uri(url), completionOption).AsTask(linked.Token);
                    sw.Stop();
                    ulong? len = resp.Content?.Headers?.ContentLength;
                    Log.Info("DevicePortal.Http: GET {Url} => HTTP {Status} in {Elapsed}ms ({Len} bytes)",
                        url, (int)resp.StatusCode, sw.ElapsedMilliseconds, len ?? 0);
                    return resp;
                }
                catch (Exception ex) when (!(ex is OperationCanceledException) && IsUsingRelay)
                {
                    Log.Warn("DevicePortal.Relay: GET {Url} transport error: {Msg}", url, ex.Message);
                    InvalidateRelayConnection("XBVault Companion Relay unreachable");
                    throw;
                }
            }
        }

        private static async Task<string> GetPortalStringAsync(string pathAndQuery)
        {
            for (int attempt = 0; attempt < 2; attempt++)
            {
                using (var resp = await GetPortalAsync(pathAndQuery))
                {
                    if (resp.StatusCode == HttpStatusCode.Unauthorized)
                    {
                        if (IsUsingRelay)
                        {
                            if (attempt == 0 && await TryRefreshRelaySessionAsync())
                                continue;
                            throw new PortalRequestException(401,
                                "Companion Relay token rejected — reconnect XB Homebrew Vault");
                        }
                        HandleAccessDenied();
                    }
                    var body = await resp.Content.ReadAsStringAsync();
                    Log.Info("DevicePortal.Payload: {Query} => {Bytes} bytes body", pathAndQuery, body.Length);
                    Log.Verb("DevicePortal.Payload: {Query} => {Body}", pathAndQuery, Truncate(body, 4000));
                    if (!resp.IsSuccessStatusCode)
                        throw new PortalRequestException((int)resp.StatusCode,
                            "GET " + pathAndQuery + " => HTTP " + (int)resp.StatusCode + " " + Truncate(body, 300));
                    return body;
                }
            }
            throw new PortalRequestException(401, "GET " + pathAndQuery + " => HTTP 401 after relay refresh");
        }

        private static void HandleAccessDenied()
        {
            _probeStatus = "access denied";
            if (_accessDeniedRaised) return;
            _accessDeniedRaised = true;
            Log.Warn("DevicePortal: HTTP 401 — credentials rejected, prompting for new ones");
            CredentialsRequired?.Invoke();
        }

        private static async Task EnsureCsrfAsync()
        {
            if (!string.IsNullOrEmpty(_csrfToken)) return;
            await TryFetchCsrfAsync("/api/os/info");
            if (string.IsNullOrEmpty(_csrfToken))
                await TryFetchCsrfAsync("/");
        }

        private static async Task TryFetchCsrfAsync(string path)
        {
            try
            {
                using (var resp = await GetPortalAsync(path))
                {
                    if (resp.IsSuccessStatusCode)
                    {
                        await resp.Content.ReadAsStringAsync();
                        ExtractCsrfToken();
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Warn("DevicePortal.Csrf: fetch from {Path} failed: {Message}", path, ex.Message);
            }
        }

        private static void ExtractCsrfToken()
        {
            if (_filter == null || string.IsNullOrEmpty(_baseUrl)) return;
            try
            {
                var cookies = _filter.CookieManager.GetCookies(new Uri(_baseUrl));
                foreach (var c in cookies)
                {
                    if (string.Equals(c.Name, "CSRF-Token", StringComparison.OrdinalIgnoreCase) &&
                        !string.IsNullOrEmpty(c.Value))
                    {
                        _csrfToken = c.Value;
                        Log.Dbg("DevicePortal.Csrf: token extracted ({N} chars)", _csrfToken.Length);
                        return;
                    }
                }
                Log.Warn("DevicePortal.Csrf: no CSRF-Token cookie found");
            }
            catch (Exception ex)
            {
                Log.Warn("DevicePortal.Csrf: extraction error: {Message}", ex.Message);
            }
        }

        /// <summary>
        /// Sends a state-changing request with the CSRF token; on HTTP 403 re-fetches the
        /// token and retries once. Throws PortalRequestException on any non-success status.
        /// </summary>
        private static async Task SendWriteWithCsrfAsync(HttpMethod method, string pathAndQuery,
            Func<IHttpContent> contentFactory, int timeoutSeconds = 60, CancellationToken ct = default)
        {
            for (int attempt = 0; attempt < 2; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                if (string.IsNullOrEmpty(BaseUrl))
                    throw new PortalRequestException(503, "Device Portal is not connected");
                bool viaRelay = IsUsingRelay;
                EnsurePortalClient();

                if (!viaRelay)
                    await EnsureCsrfAsync();

                var req = new HttpRequestMessage(method, new Uri(BaseUrl + pathAndQuery));
                var content = contentFactory?.Invoke();
                if (content != null) req.Content = content;
                if (!viaRelay && !string.IsNullOrEmpty(_csrfToken))
                    req.Headers.Append("X-CSRF-Token", _csrfToken);

                try
                {
                    using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds)))
                    using (var linked = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, ct))
                    using (var resp = await _client.SendRequestAsync(req).AsTask(linked.Token))
                    {
                        if (!viaRelay && resp.StatusCode == HttpStatusCode.Forbidden)
                        {
                            Log.Warn("DevicePortal.Write: HTTP 403 — re-fetching CSRF, retrying once");
                            _csrfToken = null;
                            continue;
                        }
                        if (resp.StatusCode == HttpStatusCode.Unauthorized)
                        {
                            if (viaRelay)
                            {
                                if (attempt == 0 && await TryRefreshRelaySessionAsync(ct))
                                    continue;
                                throw new PortalRequestException(401,
                                    "Companion Relay token rejected — reconnect XB Homebrew Vault");
                            }
                            HandleAccessDenied();
                        }
                        if (!resp.IsSuccessStatusCode)
                        {
                            var errBody = await resp.Content.ReadAsStringAsync();
                            throw new PortalRequestException((int)resp.StatusCode,
                                pathAndQuery + " => HTTP " + (int)resp.StatusCode + " " + Truncate(errBody, 300));
                        }
                        return;
                    }
                }
                catch (Exception ex) when (!(ex is OperationCanceledException) && !(ex is PortalRequestException) && viaRelay)
                {
                    Log.Warn("DevicePortal.Relay: {Method} {Path} transport error: {Msg}", method.Method, pathAndQuery, ex.Message);
                    InvalidateRelayConnection("XBVault Companion Relay unreachable");
                    throw;
                }
            }
            throw new PortalRequestException(403, pathAndQuery + " => HTTP 403 after retry");
        }

        /// <summary>
        /// Lists the known folders the portal can browse (DevelopmentFiles, LocalAppData).
        /// </summary>
        public static async Task<List<string>> GetKnownFoldersAsync()
        {
            var body = await GetPortalStringAsync(KnownFoldersPath);
            try
            {
                var val = JsonValue.Parse(body);
                if (val.ValueType != JsonValueType.Object || !val.GetObject().ContainsKey("KnownFolders"))
                {
                    Log.Warn("DevicePortal.KnownFolders: unexpected shape — {Body}", Truncate(body));
                    return new List<string> { "DevelopmentFiles", "LocalAppData" };
                }
                var result = new List<string>();
                foreach (var k in val.GetObject()["KnownFolders"].GetArray())
                    result.Add(k.GetString());
                Log.Info("DevicePortal.KnownFolders: {Count} folders: {Names}", result.Count, string.Join(", ", result));
                return result;
            }
            catch (Exception ex)
            {
                Log.Warn("DevicePortal.KnownFolders: parse failed: {Message} — {Body}", ex.Message, Truncate(body));
                return new List<string> { "DevelopmentFiles", "LocalAppData" };
            }
        }

        /// <summary>
        /// Lists installed packages (non-system, non-framework), newest-first.
        /// </summary>
        public static async Task<List<PortalPackage>> GetInstalledPackagesAsync()
        {
            var body = await GetPortalStringAsync("/api/app/packagemanager/packages");
            var result = new List<PortalPackage>();
            try
            {
                JsonArray pkgs;
                var val = JsonValue.Parse(body);
                if (val.ValueType == JsonValueType.Array) pkgs = val.GetArray();
                else if (val.ValueType == JsonValueType.Object &&
                    (val.GetObject().ContainsKey("Packages") || val.GetObject().ContainsKey("InstalledPackages")))
                {
                    var obj = val.GetObject();
                    pkgs = obj.ContainsKey("InstalledPackages")
                        ? obj["InstalledPackages"].GetArray()
                        : obj["Packages"].GetArray();
                }
                else
                {
                    Log.Warn("DevicePortal.Packages: unexpected shape — {Body}", Truncate(body));
                    return result;
                }

                foreach (var p in pkgs)
                {
                    var o = p.GetObject();
                    var full = o.ContainsKey("PackageFullName") ? o["PackageFullName"].GetString() : "";
                    if (full.Length == 0) continue;
                    if (full.StartsWith("Microsoft.", StringComparison.OrdinalIgnoreCase)) continue;
                    var isFramework = o.ContainsKey("IsFramework") && o["IsFramework"].GetBoolean();
                    if (isFramework) continue;
                    result.Add(new PortalPackage
                    {
                        Name = o.ContainsKey("Name") ? o["Name"].GetString() : full,
                        DisplayName = o.ContainsKey("PackageDisplayName") ? o["PackageDisplayName"].GetString() : full,
                        FamilyName = o.ContainsKey("PackageFamilyName") ? o["PackageFamilyName"].GetString() : "",
                        FullName = full,
                        Origin = o.ContainsKey("PackageOrigin") ? (int)o["PackageOrigin"].GetNumber() : 0
                    });
                }
                result.Sort((a, b) => string.Compare(a.FullName, b.FullName, StringComparison.OrdinalIgnoreCase));
                Log.Info("DevicePortal.Packages: {Count} packages ({First} … {Last})",
                    result.Count,
                    result.Count > 0 ? result[0].FullName : "(none)",
                    result.Count > 1 ? result[result.Count - 1].FullName : "");
            }
            catch (Exception ex)
            {
                Log.Warn("DevicePortal.Packages: parse failed: {Message} — {Body}", ex.Message, Truncate(body));
            }
            return result;
        }

        /// <summary>
        /// Lists entries (files + subdirs) under a portal path. portalPath is the
        /// backslash-quirk format: root = "\", one level = "\\Settings", two = "\\Settings\\Sub".
        /// </summary>
        public static async Task<List<PortalFileEntry>> ListPortalFilesAsync(string knownFolder, string packageFullName, string portalPath)
        {
            var query = PortalCore.BuildListFilesQuery(knownFolder, packageFullName ?? "", portalPath);
            var body = await GetPortalStringAsync(query);
            var result = new List<PortalFileEntry>();
            try
            {
                JsonArray items = null;
                var val = JsonValue.Parse(body);
                if (val.ValueType == JsonValueType.Object && val.GetObject().ContainsKey("Items"))
                    items = val.GetObject()["Items"].GetArray();
                else if (val.ValueType == JsonValueType.Array)
                    items = val.GetArray();

                if (items == null)
                {
                    Log.Warn("DevicePortal.Files: unexpected shape for {Query} — {Body}", query, Truncate(body));
                    return result;
                }

                foreach (var it in items)
                {
                    var o = it.GetObject();
                    var name = o.ContainsKey("Name") ? o["Name"].GetString() : "";
                    if (name.Length == 0) continue;
                    int type = o.ContainsKey("Type") ? (int)o["Type"].GetNumber() : 0;
                    long size = o.ContainsKey("FileSize") ? (long)o["FileSize"].GetNumber() : 0;
                    long date = o.ContainsKey("DateCreated") ? (long)o["DateCreated"].GetNumber() : 0;
                    bool isDir = PortalCore.IsDirectoryType(type);
                    result.Add(new PortalFileEntry
                    {
                        Name = name,
                        IsDirectory = isDir,
                        FileSize = size,
                        DateCreated = date,
                        KnownFolder = knownFolder,
                        PackageFullName = packageFullName ?? "",
                        PortalPath = portalPath
                    });
                    Log.Dbg("DevicePortal.Files: '{Name}' Type=0x{Type:X} dir={Dir} size={Size} date={Date} => PortalPath='{Path}'",
                        name, type, isDir, size, date, portalPath);
                }
                result.Sort((a, b) => PortalCore.CompareDirectoryEntries(a.IsDirectory, a.Name, b.IsDirectory, b.Name));
                Log.Info("DevicePortal.Files: {Query} => {Count} entries ({Dirs} dirs, {Files} files)",
                    query, result.Count, result.Count(x => x.IsDirectory), result.Count(x => !x.IsDirectory));
            }
            catch (Exception ex)
            {
                Log.Warn("DevicePortal.Files: parse failed: {Message} — {Body}", ex.Message, Truncate(body));
            }
            return result;
        }

        /// <summary>
        /// Streams a portal file into <paramref name="dest"/> without buffering it fully.
        /// The filename is a separate query parameter; path is the parent folder only.
        /// </summary>
        public static async Task DownloadPortalFileAsync(PortalFileEntry entry, Stream dest, IProgress<double> progress, CancellationToken ct = default)
        {
            var query = PortalCore.BuildDownloadFileQuery(entry.KnownFolder, entry.PackageFullName, entry.PortalPath, entry.Name);
            Windows.Web.Http.HttpResponseMessage resp = await GetPortalAsync(query, 120, ct, HttpCompletionOption.ResponseHeadersRead);
            if (resp.StatusCode == HttpStatusCode.Unauthorized && IsUsingRelay)
            {
                resp.Dispose();
                if (await TryRefreshRelaySessionAsync(ct))
                    resp = await GetPortalAsync(query, 120, ct, HttpCompletionOption.ResponseHeadersRead);
                else
                    throw new PortalRequestException(401, "Companion Relay token rejected — reconnect XB Homebrew Vault");
            }

            using (resp)
            {
                if (resp.StatusCode == HttpStatusCode.Unauthorized)
                {
                    if (IsUsingRelay)
                    {
                        InvalidateRelayConnection("Companion Relay token rejected");
                        throw new PortalRequestException(401, "Companion Relay token rejected — reconnect XB Homebrew Vault");
                    }
                    HandleAccessDenied();
                    throw new PortalRequestException(401, "portal download: credentials rejected");
                }
                if (!resp.IsSuccessStatusCode)
                {
                    var err = await resp.Content.ReadAsStringAsync();
                    throw new PortalRequestException((int)resp.StatusCode,
                        "portal download failed: " + Truncate(err, 300));
                }

                ulong? total = resp.Content.Headers.ContentLength;
                long copied = 0;
                int gc0 = GC.CollectionCount(0), gc1 = GC.CollectionCount(1), gc2 = GC.CollectionCount(2);
                var stats = new TransferMeter
                {
                    BufferSize = 1024 * 1024,
                    Source = entry.Name,
                    Dest = "local disk"
                };
                stats.Start();

                using (var input = await resp.Content.ReadAsInputStreamAsync())
                using (var reader = new DataReader(input))
                {
                    reader.InputStreamOptions = InputStreamOptions.Partial;
                    while (true)
                    {
                        ct.ThrowIfCancellationRequested();
                        long readStart = Stopwatch.GetTimestamp();
                        uint loaded = await reader.LoadAsync(1024 * 1024);
                        long readTicks = Stopwatch.GetTimestamp() - readStart;
                        if (loaded == 0) break;

                        ct.ThrowIfCancellationRequested();
                        int chunkBytes = (int)reader.UnconsumedBufferLength;
                        var bytes = new byte[chunkBytes];
                        reader.ReadBytes(bytes);
                        long writeStart = Stopwatch.GetTimestamp();
                        await dest.WriteAsync(bytes, 0, bytes.Length);
                        long writeTicks = Stopwatch.GetTimestamp() - writeStart;
                        copied += chunkBytes;
                        stats.TrackChunk(chunkBytes, readTicks, writeTicks);

                        if (stats.ChunkCount == 1)
                            Log.Info("DevicePortal.Download: {Name} first body chunk after {Ms:0.0}ms (headers -> first byte, {Expected} bytes expected)",
                                entry.Name, stats.ElapsedMs, total ?? 0);

                        Log.Verb("Transfer.Download: {Name} chunk #{Chunks} {Bytes}B read {ReadMs:0.00}ms write {WriteMs:0.00}ms",
                            entry.Name, stats.ChunkCount, chunkBytes,
                            readTicks * 1000.0 / Stopwatch.Frequency, writeTicks * 1000.0 / Stopwatch.Frequency);

                        if (stats.ChunkCount % 8 == 0)
                            stats.LogProgress("Download", entry.Name);

                        if (total.HasValue && total.Value > 0)
                            progress?.Report((double)copied / total.Value);
                    }
                    progress?.Report(1.0);
                }
                Log.Info("DevicePortal.Download: {Name} GC delta gen0={G0} gen1={G1} gen2={G2}",
                    entry.Name,
                    GC.CollectionCount(0) - gc0, GC.CollectionCount(1) - gc1, GC.CollectionCount(2) - gc2);
                stats.LogSummary("Download", entry.Name);
            }
        }

        /// <summary>
        /// Deletes an entry (file or directory) on the portal.
        /// </summary>
        public static async Task DeletePortalEntryAsync(PortalFileEntry entry)
        {
            var query = "/api/filesystem/apps/file?knownfolderid=" + Uri.EscapeDataString(entry.KnownFolder) +
                        "&filename=" + Uri.EscapeDataString(entry.Name) +
                        "&packagefullname=" + Uri.EscapeDataString(entry.PackageFullName) +
                        "&path=" + Uri.EscapeDataString(entry.PortalPath);
            await SendWriteWithCsrfAsync(HttpMethod.Delete, query, null);
            Log.Info("DevicePortal.Delete: deleted {Name} ({Query})", entry.Name, query);
        }

        /// <summary>
        /// Renames an entry on the portal. path = parent folder.
        /// </summary>
        public static async Task RenamePortalEntryAsync(PortalFileEntry entry, string newName)
        {
            var query = "/api/filesystem/apps/rename?knownfolderid=" + Uri.EscapeDataString(entry.KnownFolder) +
                        "&filename=" + Uri.EscapeDataString(entry.Name) +
                        "&newfilename=" + Uri.EscapeDataString(newName) +
                        "&packagefullname=" + Uri.EscapeDataString(entry.PackageFullName) +
                        "&path=" + Uri.EscapeDataString(entry.PortalPath);
            await SendWriteWithCsrfAsync(HttpMethod.Post, query, null);
            Log.Info("DevicePortal.Rename: {Name} -> {NewName}", entry.Name, newName);
        }

        /// <summary>
        /// Creates a folder named <paramref name="newFolderName"/> inside portalPath.
        /// </summary>
        public static async Task CreatePortalFolderAsync(string knownFolder, string packageFullName, string portalPath, string newFolderName)
        {
            var query = "/api/filesystem/apps/folder?knownfolderid=" + Uri.EscapeDataString(knownFolder) +
                        "&newfoldername=" + Uri.EscapeDataString(newFolderName) +
                        "&packagefullname=" + Uri.EscapeDataString(packageFullName ?? "") +
                        "&path=" + Uri.EscapeDataString(portalPath);
            await SendWriteWithCsrfAsync(HttpMethod.Post, query, null);
            Log.Info("DevicePortal.Folder: created '{NewFolder}' in {Path}", newFolderName, portalPath);
        }

        /// <summary>
        /// Uploads a file into the portal directory by streaming it from disk. The
        /// multipart body is streamed as a composite (header + file + footer) so the
        /// whole file is never materialized in memory; Content-Length is set explicitly
        /// to match the format the WDP accepts (Content-Disposition first, quoted
        /// name/filename, no filename*, octet-stream). A fresh file stream is opened per
        /// CSRF-retry attempt so a retried request reads the file from the start again.
        /// </summary>
        public static async Task UploadPortalFileAsync(string knownFolder, string packageFullName, string portalPath,
            string fileName, string filePath, IProgress<double> progress, CancellationToken ct = default)
        {
            var query = "/api/filesystem/apps/file?knownfolderid=" + Uri.EscapeDataString(knownFolder) +
                        "&packagefullname=" + Uri.EscapeDataString(packageFullName ?? "") +
                        "&path=" + Uri.EscapeDataString(portalPath) + "&extract=false";

            var boundary = "----XFiles" + Guid.NewGuid().ToString("N");
            string safeName = fileName.Replace("\"", "\\\"");
            var header = Encoding.UTF8.GetBytes(
                "--" + boundary + "\r\n" +
                "Content-Disposition: form-data; name=\"file\"; filename=\"" + safeName + "\"\r\n" +
                "Content-Type: application/octet-stream\r\n\r\n");
            var footer = Encoding.UTF8.GetBytes("\r\n--" + boundary + "--\r\n");

            long fileSize = new FileInfo(filePath).Length;
            long bodyLength = header.Length + fileSize + footer.Length;

            Log.Dbg("DevicePortal.Upload: uploading '{FileName}' ({Bytes} bytes) to {Query}", fileName, fileSize, query);

            var stats = new TransferMeter
            {
                BufferSize = 0, // HTTP transport decides the read request size (see req histogram)
                Source = filePath,
                Dest = knownFolder + portalPath
            };
            stats.Start();

            await SendWriteWithCsrfAsync(HttpMethod.Post, query, () =>
            {
                long totalRead = 0;
                var fileStream = System.IO.File.OpenRead(filePath);
                var progressStream = new ProgressStream(fileStream, bytesRead =>
                {
                    totalRead += bytesRead;
                    if (progress != null && fileSize > 0)
                        progress.Report(Math.Min(1.0, (double)totalRead / fileSize));
                }, stats);
                var composite = new MultipartUploadStream(header, progressStream, fileSize, footer, ct);
                var content = new HttpStreamContent(composite.AsInputStream());
                content.Headers.ContentType = HttpMediaTypeHeaderValue.Parse("multipart/form-data; boundary=" + boundary);
                content.Headers.ContentLength = (ulong)bodyLength;
                return content;
            }, 120, ct);

            stats.LogSummary("Upload", fileName);
            Log.Info("DevicePortal.Upload: '{FileName}' uploaded ({Bytes} bytes)", fileName, fileSize);
            progress?.Report(1.0);
        }

        /// <summary>
        /// Read-only stream that serves header bytes, then the file stream, then footer
        /// bytes as one contiguous body — used to stream a multipart upload from disk.
        /// </summary>
        private sealed class MultipartUploadStream : Stream
        {
            private readonly byte[] _header;
            private readonly byte[] _footer;
            private readonly Stream _file;
            private readonly long _length;
            private readonly CancellationToken _ct;
            private int _headerPos;
            private int _footerPos;
            private int _phase; // 0=header, 1=file, 2=footer, 3=done
            private long _position;

            public MultipartUploadStream(byte[] header, Stream file, long fileSize, byte[] footer, CancellationToken ct = default)
            {
                _header = header;
                _file = file;
                _footer = footer;
                _ct = ct;
                _length = header.Length + fileSize + footer.Length;
            }

            public override int Read(byte[] buffer, int offset, int count)
            {
                if (count <= 0) return 0;

                while (true)
                {
                    _ct.ThrowIfCancellationRequested();
                    if (_phase == 0)
                    {
                        int n = Math.Min(count, _header.Length - _headerPos);
                        if (n <= 0) { _phase = 1; continue; }
                        System.Buffer.BlockCopy(_header, _headerPos, buffer, offset, n);
                        _headerPos += n;
                        _position += n;
                        if (_headerPos == _header.Length) _phase = 1;
                        return n;
                    }
                    if (_phase == 1)
                    {
                        int n = _file.Read(buffer, offset, count);
                        if (n > 0) { _position += n; return n; }
                        _phase = 2;
                        continue;
                    }
                    if (_phase == 2)
                    {
                        int n = Math.Min(count, _footer.Length - _footerPos);
                        if (n <= 0) { _phase = 3; return 0; }
                        System.Buffer.BlockCopy(_footer, _footerPos, buffer, offset, n);
                        _footerPos += n;
                        _position += n;
                        return n;
                    }
                    return 0;
                }
            }

            public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            {
                cancellationToken.ThrowIfCancellationRequested();
                while (true)
                {
                    if (_phase == 0)
                    {
                        int n = Math.Min(count, _header.Length - _headerPos);
                        if (n <= 0) { _phase = 1; continue; }
                        System.Buffer.BlockCopy(_header, _headerPos, buffer, offset, n);
                        _headerPos += n;
                        _position += n;
                        if (_headerPos == _header.Length) _phase = 1;
                        return n;
                    }
                    if (_phase == 1)
                    {
                        int n = await _file.ReadAsync(buffer, offset, count, cancellationToken).ConfigureAwait(false);
                        if (n > 0) { _position += n; return n; }
                        _phase = 2;
                        continue;
                    }
                    if (_phase == 2)
                    {
                        int n = Math.Min(count, _footer.Length - _footerPos);
                        if (n <= 0) { _phase = 3; return 0; }
                        System.Buffer.BlockCopy(_footer, _footerPos, buffer, offset, n);
                        _footerPos += n;
                        _position += n;
                        return n;
                    }
                    return 0;
                }
            }

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => _length;
            public override long Position { get => _position; set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }

        private static string Truncate(string s, int max = 600)        {
            if (s == null) return "<null>";
            string flat = s.Replace("\r", " ").Replace("\n", " ").Trim();
            if (flat.Length <= max) return flat;
            return flat.Substring(0, max) + "…";
        }

        private static List<string> GetCandidateHosts()
        {
            // Windows Device Portal binds to 127.0.0.1 on the local console. The
            // dev-mode loopback exemption covers this address, and it is unambiguous
            // (no IPv6 bracket handling needed). Removed: LAN-IP / localhost / ::1
            // candidates, which added IPv6 URL quirks without extra coverage.
            return new List<string> { "127.0.0.1" };
        }

        private const uint TokenQuery = 0x0008;
        private const int TokenAppContainerSid = 32;
    }
}
