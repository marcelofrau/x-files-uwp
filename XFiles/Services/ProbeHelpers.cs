using System;
using System.Collections.Generic;
using System.Text;

namespace XFiles.Services
{
    /// <summary>
    /// Pure-C# HTTP request/query/auth/log helpers for <see cref="ProbeServer"/>
    /// (decoupled from WinRT so they are desktop unit-testable).
    /// </summary>
    public static class ProbeHelpers
    {
        public const int DefaultPort = 8765;
        public const string ControlHeaderName = "X-XFiles-Control";

        public static void SplitHttpTarget(string rawTarget, out string path, out string query)
        {
            if (string.IsNullOrEmpty(rawTarget))
            {
                path = "/";
                query = "";
                return;
            }

            int q = rawTarget.IndexOf('?');
            if (q < 0)
            {
                path = rawTarget;
                query = "";
            }
            else
            {
                path = q == 0 ? "/" : rawTarget.Substring(0, q);
                query = rawTarget.Substring(q + 1);
            }
        }

        public static string QueryParam(string query, string key)
        {
            if (string.IsNullOrEmpty(query) || string.IsNullOrEmpty(key))
                return "";

            int pos = 0;
            while (pos <= query.Length)
            {
                int amp = query.IndexOf('&', pos);
                string pair = amp < 0 ? query.Substring(pos) : query.Substring(pos, amp - pos);
                int eq = pair.IndexOf('=');
                string k = eq < 0 ? pair : pair.Substring(0, eq);
                if (string.Equals(k, key, StringComparison.OrdinalIgnoreCase))
                {
                    string rawVal = eq < 0 ? "" : pair.Substring(eq + 1);
                    return UrlDecode(rawVal);
                }
                if (amp < 0) break;
                pos = amp + 1;
            }

            return "";
        }

        public static string UrlDecode(string value)
        {
            if (string.IsNullOrEmpty(value)) return "";
            try
            {
                return Uri.UnescapeDataString(value.Replace('+', ' '));
            }
            catch
            {
                return value;
            }
        }

        /// <summary>
        /// Control routes require HTTP POST and the explicit <c>X-XFiles-Control: 1</c>
        /// header so stray browser requests or GET prefetches can never trigger actions.
        /// </summary>
        public static bool IsControlAuthorized(string method, string rawHeaders)
        {
            if (!string.Equals(method, "POST", StringComparison.OrdinalIgnoreCase))
                return false;
            if (string.IsNullOrEmpty(rawHeaders))
                return false;

            string[] lines = rawHeaders.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 1; i < lines.Length; i++)
            {
                int colon = lines[i].IndexOf(':');
                if (colon <= 0) continue;
                string name = lines[i].Substring(0, colon).Trim();
                if (!string.Equals(name, ControlHeaderName, StringComparison.OrdinalIgnoreCase))
                    continue;
                string val = lines[i].Substring(colon + 1).Trim();
                return val == "1" || string.Equals(val, "true", StringComparison.OrdinalIgnoreCase);
            }
            return false;
        }

        public static string TailLines(string text, int maxLines)
        {
            if (string.IsNullOrEmpty(text) || maxLines <= 0)
                return "";

            int found = 0;
            int idx = text.Length - 1;
            if (idx >= 0 && text[idx] == '\n') idx--;
            while (idx >= 0)
            {
                if (text[idx] == '\n')
                {
                    found++;
                    if (found >= maxLines)
                        return text.Substring(idx + 1);
                }
                idx--;
            }
            return text;
        }

        /// <summary>
        /// Parses an input sequence like <c>"down:120,a:100,x:500"</c> into (key, delayMs) steps.
        /// Default delay when omitted is 120ms; clamped to [0, 10000].
        /// </summary>
        public static List<(string Key, int DelayMs)> ParseInputSequence(string seq)
        {
            var steps = new List<(string Key, int DelayMs)>();
            if (string.IsNullOrWhiteSpace(seq))
                return steps;

            string[] parts = seq.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (string raw in parts)
            {
                string part = raw.Trim();
                if (part.Length == 0) continue;

                int colon = part.IndexOf(':');
                string key = (colon < 0 ? part : part.Substring(0, colon)).Trim().ToLowerInvariant();
                if (key.Length == 0) continue;

                int delayMs = 120;
                if (colon >= 0 && int.TryParse(part.Substring(colon + 1).Trim(), out int parsed))
                    delayMs = Math.Max(0, Math.Min(10000, parsed));

                steps.Add((key, delayMs));
            }
            return steps;
        }

        public static string JsonEscape(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            var sb = new StringBuilder(s.Length + 8);
            foreach (char c in s)
            {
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
                            sb.Append("\\u").Append(((int)c).ToString("x4"));
                        else
                            sb.Append(c);
                        break;
                }
            }
            return sb.ToString();
        }
    }
}
