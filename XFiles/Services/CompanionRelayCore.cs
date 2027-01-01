using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace XFiles.Services
{
    /// <summary>
    /// Active transport used by DevicePortalService to reach the Xbox Device Portal.
    /// </summary>
    public enum PortalTransportMode
    {
        None = 0,
        DirectLoopback = 1,
        CompanionRelay = 2
    }

    /// <summary>
    /// Metadata for a discovered XB Homebrew Vault Companion Relay (Desktop / Android >= 3.0.0).
    /// </summary>
    public sealed class CompanionRelayInfo
    {
        public string RelayUrl { get; set; } = "";
        public string Token { get; set; } = "";
        public string HostName { get; set; } = "";
        public string Platform { get; set; } = "";
        public string Version { get; set; } = "";
        public string XboxIp { get; set; } = "";
        public bool FullWdp { get; set; }
        public string Mode { get; set; } = "";
        public List<string> Capabilities { get; set; } = new List<string>();

        public bool SupportsFilesystem
        {
            get
            {
                if (FullWdp) return true;
                if (string.Equals(Mode, "full-wdp", StringComparison.OrdinalIgnoreCase)) return true;
                if (Capabilities != null)
                {
                    for (int i = 0; i < Capabilities.Count; i++)
                    {
                        var cap = Capabilities[i];
                        if (string.Equals(cap, "filesystem", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(cap, "wdp-full", StringComparison.OrdinalIgnoreCase))
                            return true;
                    }
                }
                return false;
            }
        }

        public string DisplayLabel
        {
            get
            {
                if (!string.IsNullOrWhiteSpace(HostName))
                    return HostName.Trim();
                if (!string.IsNullOrWhiteSpace(RelayUrl) &&
                    Uri.TryCreate(RelayUrl, UriKind.Absolute, out var uri) &&
                    !string.IsNullOrWhiteSpace(uri.Host))
                    return uri.Host;
                return RelayUrl ?? "";
            }
        }
    }

    /// <summary>
    /// Pure Companion Relay protocol helpers (UDP discovery packet, offer/ping parsing,
    /// URL normalization). Zero UWP/WinRT or reflection-JSON dependencies so it runs
    /// identically under .NET Native (Xbox UWP Release) and net8.0 MSTest unit tests.
    /// Spec: H:\Workspace\xb-homebrew-vault-uwp\docs\relay-protocol.md
    /// </summary>
    public static class CompanionRelayCore
    {
        public const int DefaultRelayTcpPort = 8766;
        public const int DefaultDiscoveryUdpPort = 8767;
        public const string RelayTokenHeader = "X-Relay-Token";
        public const string WdpRelayPrefix = "/relay/wdp";
        public const string PingPath = "/relay/ping";

        /// <summary>
        /// Builds the UDP broadcast discovery payload sent to port 8767.
        /// Sends xboxPort=0 so X-Files does not claim XB Homebrew Vault UWP's port 8765
        /// and Companion replies directly via UDP unicast without pushing to :8765.
        /// </summary>
        public static string BuildDiscoverPacket(string appVersion)
        {
            string ver = EscapeJsonString(appVersion ?? "");
            return "{\"type\":\"xbv-discover\",\"xboxPort\":0,\"version\":\"" + ver + "\",\"app\":\"x-files\"}";
        }

        /// <summary>
        /// Normalizes a relay URL (adds http:// if scheme is missing, trims whitespace
        /// and trailing slashes). Returns null if the URL is empty or invalid.
        /// </summary>
        public static string NormalizeRelayUrl(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return null;
            string s = raw.Trim();
            if (s.IndexOf("://", StringComparison.Ordinal) < 0)
                s = "http://" + s;
            while (s.Length > 0 && s[s.Length - 1] == '/')
                s = s.Substring(0, s.Length - 1);

            if (!Uri.TryCreate(s, UriKind.Absolute, out var uri))
                return null;
            if (!string.Equals(uri.Scheme, "http", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(uri.Scheme, "https", StringComparison.OrdinalIgnoreCase))
                return null;
            if (string.IsNullOrWhiteSpace(uri.Host))
                return null;
            return s;
        }

        /// <summary>
        /// Builds the base URL for Device Portal requests forwarded through Companion Relay,
        /// e.g. "http://10.0.0.42:8766/relay/wdp".
        /// </summary>
        public static string BuildWdpRelayBaseUrl(string relayUrl)
        {
            string normalized = NormalizeRelayUrl(relayUrl);
            if (normalized == null) return null;
            if (normalized.EndsWith(WdpRelayPrefix, StringComparison.OrdinalIgnoreCase))
                return normalized;
            return normalized + WdpRelayPrefix;
        }

        /// <summary>
        /// Formats a concise human-readable relay status string for About / OSD.
        /// </summary>
        public static string FormatRelayStatus(CompanionRelayInfo info)
        {
            if (info == null) return "Relay connected";
            string label = info.DisplayLabel;
            if (string.IsNullOrEmpty(label)) label = "XB Homebrew Vault";
            if (!string.IsNullOrWhiteSpace(info.Platform) && !string.IsNullOrWhiteSpace(info.Version))
                return "Relay: " + label + " (" + info.Platform + " v" + info.Version + ")";
            if (!string.IsNullOrWhiteSpace(info.Platform))
                return "Relay: " + label + " (" + info.Platform + ")";
            return "Relay: " + label;
        }

        /// <summary>
        /// Parses a UDP <c>xbv-relay-offer</c> (or <c>xbv-relay-register</c>) JSON payload.
        /// Requires a valid HTTP(S) <c>relayUrl</c> and a non-empty <c>token</c>.
        /// </summary>
        public static bool TryParseRelayOffer(string json, out CompanionRelayInfo info)
        {
            info = null;
            if (!TryParseFlatJsonObject(json, out var obj))
                return false;

            if (obj.Strings.TryGetValue("type", out var type))
            {
                if (!string.Equals(type, "xbv-relay-offer", StringComparison.Ordinal) &&
                    !string.Equals(type, "xbv-relay-register", StringComparison.Ordinal))
                    return false;
            }

            if (!obj.Strings.TryGetValue("relayUrl", out var rawUrl))
                return false;
            string normalizedUrl = NormalizeRelayUrl(rawUrl);
            if (normalizedUrl == null)
                return false;

            if (!obj.Strings.TryGetValue("token", out var token) || string.IsNullOrWhiteSpace(token))
                return false;

            var parsed = new CompanionRelayInfo
            {
                RelayUrl = normalizedUrl,
                Token = token.Trim()
            };
            ApplyMetadata(obj, parsed);
            info = parsed;
            return true;
        }

        /// <summary>
        /// Parses a <c>GET /relay/ping</c> JSON response. Returns true only when
        /// <c>ok == true</c> and <c>xboxConnected</c> is not explicitly false.
        /// Updates metadata on <paramref name="target"/> in place when present.
        /// </summary>
        public static bool TryParsePingResponse(string json, CompanionRelayInfo target)
        {
            if (target == null) return false;
            if (!TryParseFlatJsonObject(json, out var obj))
                return false;

            if (!obj.Bools.TryGetValue("ok", out var ok) || !ok)
                return false;
            if (obj.Bools.TryGetValue("xboxConnected", out var xboxConnected) && !xboxConnected)
                return false;

            ApplyMetadata(obj, target);
            return true;
        }

        private static void ApplyMetadata(ParsedJsonObject obj, CompanionRelayInfo target)
        {
            if (obj.Strings.TryGetValue("hostName", out var host) && !string.IsNullOrWhiteSpace(host))
                target.HostName = host.Trim();
            if (obj.Strings.TryGetValue("platform", out var platform) && !string.IsNullOrWhiteSpace(platform))
                target.Platform = platform.Trim();
            if (obj.Strings.TryGetValue("version", out var ver) && !string.IsNullOrWhiteSpace(ver))
                target.Version = ver.Trim();
            if (obj.Strings.TryGetValue("xboxIp", out var xip) && !string.IsNullOrWhiteSpace(xip))
                target.XboxIp = xip.Trim();
            if (obj.Strings.TryGetValue("mode", out var mode) && !string.IsNullOrWhiteSpace(mode))
                target.Mode = mode.Trim();
            if (obj.Bools.TryGetValue("fullWdp", out var fullWdp))
                target.FullWdp = fullWdp;
            if (obj.StringArrays.TryGetValue("capabilities", out var caps) && caps != null)
                target.Capabilities = new List<string>(caps);
        }

        private static string EscapeJsonString(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            var sb = new StringBuilder(s.Length);
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\b': sb.Append("\\b"); break;
                    case '\f': sb.Append("\\f"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < 0x20)
                            sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                        else
                            sb.Append(c);
                        break;
                }
            }
            return sb.ToString();
        }

        // ---- Minimal zero-reflection JSON object parser (AOT/.NET Native safe) ----

        private sealed class ParsedJsonObject
        {
            public readonly Dictionary<string, string> Strings = new Dictionary<string, string>(StringComparer.Ordinal);
            public readonly Dictionary<string, bool> Bools = new Dictionary<string, bool>(StringComparer.Ordinal);
            public readonly Dictionary<string, List<string>> StringArrays = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        }

        private static bool TryParseFlatJsonObject(string json, out ParsedJsonObject result)
        {
            result = null;
            if (string.IsNullOrWhiteSpace(json)) return false;

            int pos = 0;
            SkipWs(json, ref pos);
            if (pos >= json.Length || json[pos] != '{') return false;
            pos++;

            var parsed = new ParsedJsonObject();
            SkipWs(json, ref pos);
            if (pos < json.Length && json[pos] == '}')
            {
                result = parsed;
                return true;
            }

            while (pos < json.Length)
            {
                SkipWs(json, ref pos);
                if (!TryReadJsonString(json, ref pos, out var key)) return false;

                SkipWs(json, ref pos);
                if (pos >= json.Length || json[pos] != ':') return false;
                pos++;
                SkipWs(json, ref pos);
                if (pos >= json.Length) return false;

                char ch = json[pos];
                if (ch == '"')
                {
                    if (!TryReadJsonString(json, ref pos, out var strVal)) return false;
                    parsed.Strings[key] = strVal;
                }
                else if (ch == 't' && MatchLiteral(json, ref pos, "true"))
                {
                    parsed.Bools[key] = true;
                }
                else if (ch == 'f' && MatchLiteral(json, ref pos, "false"))
                {
                    parsed.Bools[key] = false;
                }
                else if (ch == 'n' && MatchLiteral(json, ref pos, "null"))
                {
                    // ignore null
                }
                else if (ch == '[')
                {
                    if (!TryReadStringArrayOrSkip(json, ref pos, out var arr)) return false;
                    if (arr != null) parsed.StringArrays[key] = arr;
                }
                else if (ch == '{')
                {
                    if (!SkipBalanced(json, ref pos, '{', '}')) return false;
                }
                else if (ch == '-' || (ch >= '0' && ch <= '9'))
                {
                    if (!SkipNumber(json, ref pos)) return false;
                }
                else
                {
                    return false;
                }

                SkipWs(json, ref pos);
                if (pos >= json.Length) return false;
                if (json[pos] == ',')
                {
                    pos++;
                    continue;
                }
                if (json[pos] == '}')
                {
                    result = parsed;
                    return true;
                }
                return false;
            }
            return false;
        }

        private static void SkipWs(string s, ref int pos)
        {
            while (pos < s.Length)
            {
                char c = s[pos];
                if (c == ' ' || c == '\t' || c == '\r' || c == '\n') pos++;
                else break;
            }
        }

        private static bool MatchLiteral(string s, ref int pos, string lit)
        {
            if (pos + lit.Length > s.Length) return false;
            if (string.CompareOrdinal(s, pos, lit, 0, lit.Length) != 0) return false;
            pos += lit.Length;
            return true;
        }

        private static bool TryReadJsonString(string s, ref int pos, out string value)
        {
            value = null;
            if (pos >= s.Length || s[pos] != '"') return false;
            pos++;
            var sb = new StringBuilder();
            while (pos < s.Length)
            {
                char c = s[pos++];
                if (c == '"')
                {
                    value = sb.ToString();
                    return true;
                }
                if (c == '\\')
                {
                    if (pos >= s.Length) return false;
                    char esc = s[pos++];
                    switch (esc)
                    {
                        case '"': sb.Append('"'); break;
                        case '\\': sb.Append('\\'); break;
                        case '/': sb.Append('/'); break;
                        case 'b': sb.Append('\b'); break;
                        case 'f': sb.Append('\f'); break;
                        case 'n': sb.Append('\n'); break;
                        case 'r': sb.Append('\r'); break;
                        case 't': sb.Append('\t'); break;
                        case 'u':
                            if (pos + 4 > s.Length) return false;
                            if (!int.TryParse(s.Substring(pos, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int code))
                                return false;
                            sb.Append((char)code);
                            pos += 4;
                            break;
                        default:
                            return false;
                    }
                }
                else
                {
                    sb.Append(c);
                }
            }
            return false;
        }

        private static bool TryReadStringArrayOrSkip(string s, ref int pos, out List<string> strings)
        {
            strings = null;
            int start = pos;
            if (pos >= s.Length || s[pos] != '[') return false;
            pos++;
            var list = new List<string>();
            bool allStrings = true;

            SkipWs(s, ref pos);
            if (pos < s.Length && s[pos] == ']')
            {
                pos++;
                strings = list;
                return true;
            }

            while (pos < s.Length)
            {
                SkipWs(s, ref pos);
                if (pos >= s.Length) return false;
                if (s[pos] == '"')
                {
                    if (!TryReadJsonString(s, ref pos, out var item)) return false;
                    list.Add(item);
                }
                else
                {
                    allStrings = false;
                    pos = start;
                    return SkipBalanced(s, ref pos, '[', ']');
                }

                SkipWs(s, ref pos);
                if (pos >= s.Length) return false;
                if (s[pos] == ',') { pos++; continue; }
                if (s[pos] == ']')
                {
                    pos++;
                    if (allStrings) strings = list;
                    return true;
                }
                return false;
            }
            return false;
        }

        private static bool SkipBalanced(string s, ref int pos, char open, char close)
        {
            if (pos >= s.Length || s[pos] != open) return false;
            int depth = 0;
            bool inStr = false;
            while (pos < s.Length)
            {
                char c = s[pos++];
                if (inStr)
                {
                    if (c == '\\') { if (pos < s.Length) pos++; }
                    else if (c == '"') inStr = false;
                }
                else
                {
                    if (c == '"') inStr = true;
                    else if (c == open) depth++;
                    else if (c == close)
                    {
                        depth--;
                        if (depth == 0) return true;
                    }
                }
            }
            return false;
        }

        private static bool SkipNumber(string s, ref int pos)
        {
            int start = pos;
            if (pos < s.Length && s[pos] == '-') pos++;
            while (pos < s.Length && s[pos] >= '0' && s[pos] <= '9') pos++;
            if (pos < s.Length && s[pos] == '.')
            {
                pos++;
                while (pos < s.Length && s[pos] >= '0' && s[pos] <= '9') pos++;
            }
            if (pos < s.Length && (s[pos] == 'e' || s[pos] == 'E'))
            {
                pos++;
                if (pos < s.Length && (s[pos] == '+' || s[pos] == '-')) pos++;
                while (pos < s.Length && s[pos] >= '0' && s[pos] <= '9') pos++;
            }
            return pos > start;
        }
    }
}
