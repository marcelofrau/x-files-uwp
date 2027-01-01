using System;
using System.Text;

namespace XFiles.FileSystem
{
    /// <summary>
    /// Pure encoding detection logic (BOM + content heuristics).
    /// Extracted from TextEditorService so it can be unit-tested without UWP
    /// dependencies (linked into tests/XFiles.Tests via <Compile Include>).
    /// </summary>
    public static class EncodingDetector
    {
        /// <summary>
        /// Detect encoding from BOM bytes and content analysis.
        /// </summary>
        public static void Detect(byte[] bytes, out Encoding encoding, out string encodingName)
        {
            Detect(bytes, out encoding, out encodingName, out bool _);
        }

        /// <summary>
        /// Detect encoding from BOM bytes and content analysis, also reporting
        /// whether an actual byte-order mark prefix was present in <paramref name="bytes"/>.
        /// </summary>
        public static void Detect(byte[] bytes, out Encoding encoding, out string encodingName, out bool hasBom)
        {
            hasBom = false;
            if (bytes == null || bytes.Length == 0)
            {
                encoding = new UTF8Encoding(false);
                encodingName = "UTF-8";
                return;
            }

            // 1. BOM detection
            if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            {
                encoding = new UTF8Encoding(true); // UTF-8 with BOM
                encodingName = "UTF-8";
                hasBom = true;
                return;
            }

            if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
            {
                hasBom = true;
                if (bytes.Length >= 4 && bytes[2] == 0x00 && bytes[3] == 0x00)
                {
                    encoding = Encoding.UTF32;
                    encodingName = "UTF-32 LE";
                    return;
                }
                encoding = Encoding.Unicode; // UTF-16 LE
                encodingName = "UTF-16 LE";
                return;
            }

            if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
            {
                encoding = Encoding.BigEndianUnicode; // UTF-16 BE
                encodingName = "UTF-16 BE";
                hasBom = true;
                return;
            }

            if (bytes.Length >= 4 && bytes[0] == 0x00 && bytes[1] == 0x00 && bytes[2] == 0xFE && bytes[3] == 0xFF)
            {
                encoding = Encoding.GetEncoding(12001); // UTF-32 BE
                encodingName = "UTF-32 BE";
                hasBom = true;
                return;
            }

            // 2. Null-byte heuristic → likely BOMless UTF-16 LE
            int nullCount = 0;
            int checkLen = Math.Min(bytes.Length, 512);
            for (int i = 0; i < checkLen; i++)
            {
                if (bytes[i] == 0x00) nullCount++;
            }

            if (nullCount > 0)
            {
                try
                {
                    var utf16le = new UnicodeEncoding(bigEndian: false, byteOrderMark: false);
                    string test = utf16le.GetString(bytes, 0, Math.Min(bytes.Length, 1024));
                    int validCount = 0;
                    foreach (char c in test)
                    {
                        if (c == '\t' || c == '\n' || c == '\r' ||
                            (c >= 0x20 && c <= 0x7E) ||
                            (c >= 0xA0 && c <= 0xFFFD))
                            validCount++;
                    }

                    if (test.Length > 0 && validCount > test.Length * 0.8)
                    {
                        encoding = utf16le;
                        encodingName = "UTF-16 LE";
                        hasBom = false;
                        return;
                    }
                }
                catch { }
            }

            // 3. UTF-8 validation
            if (IsValidUtf8(bytes))
            {
                encoding = new UTF8Encoding(false); // UTF-8 without BOM
                encodingName = "UTF-8";
                return;
            }

            // 4. Fallback: Windows-1252 (safe fallback to ISO-8859-1 if CodePages provider isn't registered)
            try
            {
                encoding = Encoding.GetEncoding(1252);
                encodingName = "Windows-1252";
            }
            catch
            {
                encoding = Encoding.GetEncoding("ISO-8859-1");
                encodingName = "ISO-8859-1";
            }
        }

        /// <summary>
        /// RFC 3629 strict UTF-8 validation (supports full Unicode U+0000..U+10FFFF
        /// including 3-byte U+1000..U+1FFF and 4-byte emojis, rejecting overlongs,
        /// UTF-16 surrogates U+D800..U+DFFF, and code points above U+10FFFF).
        /// </summary>
        public static bool IsValidUtf8(byte[] bytes)
        {
            if (bytes == null) return false;
            int i = 0;
            int len = bytes.Length;
            while (i < len)
            {
                byte b = bytes[i];
                int seqLen;

                if (b <= 0x7F)
                {
                    i++;
                    continue;
                }
                else if (b >= 0xC2 && b <= 0xDF)
                {
                    seqLen = 2;
                }
                else if (b >= 0xE0 && b <= 0xEF)
                {
                    seqLen = 3;
                }
                else if (b >= 0xF0 && b <= 0xF4)
                {
                    seqLen = 4;
                }
                else
                {
                    return false; // Invalid start byte (0x80..0xC1, 0xF5..0xFF)
                }

                if (i + seqLen > len) return false;

                byte b1 = bytes[i + 1];
                if ((b1 & 0xC0) != 0x80) return false;

                if (seqLen == 3)
                {
                    if ((bytes[i + 2] & 0xC0) != 0x80) return false;
                    // Reject overlong (< U+0800) and UTF-16 surrogates (U+D800..U+DFFF)
                    if (b == 0xE0 && b1 < 0xA0) return false;
                    if (b == 0xED && b1 >= 0xA0) return false;
                }
                else if (seqLen == 4)
                {
                    if ((bytes[i + 2] & 0xC0) != 0x80 || (bytes[i + 3] & 0xC0) != 0x80) return false;
                    // Reject overlong (< U+10000) and > U+10FFFF
                    if (b == 0xF0 && b1 < 0x90) return false;
                    if (b == 0xF4 && b1 >= 0x90) return false;
                }

                i += seqLen;
            }

            return true;
        }
    }
}
