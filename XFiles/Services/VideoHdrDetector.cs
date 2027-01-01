using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;

namespace XFiles.Services
{
    /// <summary>
    /// Dynamic range classification of a video stream.
    /// </summary>
    public enum VideoDynamicRange
    {
        Sdr = 0,
        Hdr10 = 1,
        Hlg = 2,
    }

    /// <summary>
    /// Pure-C# representation of an HDMI display mode candidate (decoupled from WinRT
    /// <c>HdmiDisplayMode</c> so selection logic is desktop unit-testable).
    /// </summary>
    public readonly struct DisplayModeCandidate
    {
        public int Index { get; }
        public uint Width { get; }
        public uint Height { get; }
        public double RefreshRate { get; }
        public ushort BitsPerPixel { get; }
        public bool IsBt2020 { get; }
        public bool IsSmpte2084Supported { get; }
        public bool StereoEnabled { get; }

        public DisplayModeCandidate(
            int index,
            uint width,
            uint height,
            double refreshRate,
            ushort bitsPerPixel,
            bool isBt2020,
            bool isSmpte2084Supported,
            bool stereoEnabled = false)
        {
            Index = index;
            Width = width;
            Height = height;
            RefreshRate = refreshRate;
            BitsPerPixel = bitsPerPixel;
            IsBt2020 = isBt2020;
            IsSmpte2084Supported = isSmpte2084Supported;
            StereoEnabled = stereoEnabled;
        }
    }

    /// <summary>
    /// Detects HDR10 / HLG video streams from Media Foundation encoding properties
    /// (with a conservative filename fallback when MKV/MP4 demuxers omit color metadata)
    /// and selects the best Xbox HDMI HDR10 display mode.
    /// </summary>
    public static class VideoHdrDetector
    {
        // Media Foundation media type attribute GUIDs (mfapi.h / mfobjects.h)
        public static readonly Guid MfMtTransferFunction = new Guid("5fb0fce9-be5c-4935-a811-ec838f8eed93");
        public static readonly Guid MfMtVideoPrimaries = new Guid("dbfbe4d7-0740-4ee0-8192-850ab0e21935");
        public static readonly Guid MfMtYuvMatrix = new Guid("3e23d450-2c75-4d25-a00e-b91670b50327");

        // MFVideoTransferFunction enum values (mfobjects.h)
        public const uint MfVideoTransFuncUnknown = 0;
        public const uint MfVideoTransFunc2084 = 15; // SMPTE ST.2084 (PQ / HDR10)
        public const uint MfVideoTransFuncHlg = 16;  // ARIB STD-B67 (HLG)

        // MFVideoPrimaries enum values (mfobjects.h)
        public const uint MfVideoPrimariesUnknown = 0;
        public const uint MfVideoPrimariesBt2020 = 9;

        // MFVideoTransferMatrix enum values (mfobjects.h)
        public const uint MfVideoTransferMatrixBt2020_10 = 4;
        public const uint MfVideoTransferMatrixBt2020_12 = 5;

        // HEVC Main10 profile ID (HevcProfileIds.MainChromaSubsampling420BitDepth10 / H.265 profile_idc = 2)
        public const int HevcMain10ProfileId = 2;

        // Match PQ markers only. BT.2020 describes gamut, not dynamic range.
        private static readonly Regex FilenameHdrRegex = new Regex(
            @"(?:^|[\s._\-\[\(])(?:HDR10(?:\+|Plus)?|PQ|SMPTE2084)(?:$|[\s._\-\]\)])",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        /// <summary>
        /// Classifies a video track's dynamic range from its Media Foundation property bag,
        /// codec subtype/profile, and optional filename/path.
        /// </summary>
        public static VideoDynamicRange Classify(
            IDictionary<Guid, object> properties,
            string subtype,
            int profileId,
            string fileNameOrPath,
            out string reason)
        {
            uint transferFunc = TryGetUInt32(properties, MfMtTransferFunction);
            uint primaries = TryGetUInt32(properties, MfMtVideoPrimaries);
            uint yuvMatrix = TryGetUInt32(properties, MfMtYuvMatrix);

            // 1. Authoritative: Media Foundation transfer function
            if (transferFunc == MfVideoTransFunc2084)
            {
                reason = $"MF_MT_TRANSFER_FUNCTION=2084 (primaries={primaries}, matrix={yuvMatrix})";
                return VideoDynamicRange.Hdr10;
            }
            if (transferFunc == MfVideoTransFuncHlg)
            {
                reason = $"MF_MT_TRANSFER_FUNCTION=HLG (primaries={primaries}, matrix={yuvMatrix})";
                return VideoDynamicRange.Hlg;
            }

            // Explicit SDR metadata takes precedence over filenames.
            if (transferFunc != MfVideoTransFuncUnknown ||
                (primaries != MfVideoPrimariesUnknown && primaries != MfVideoPrimariesBt2020))
            {
                reason = $"explicit SDR metadata (tf={transferFunc}, primaries={primaries}, matrix={yuvMatrix})";
                return VideoDynamicRange.Sdr;
            }

            // Some demuxers omit the transfer function. Use an explicit PQ filename marker.
            if (!string.IsNullOrEmpty(fileNameOrPath) &&
                IsHdrCapableCodec(subtype, profileId) &&
                FilenameHdrRegex.IsMatch(Path.GetFileName(fileNameOrPath)))
            {
                reason = $"filename HDR token with {subtype ?? "unknown"} (profile={profileId}) and missing MF color metadata";
                return VideoDynamicRange.Hdr10;
            }

            reason = $"default SDR (subtype={subtype ?? "unknown"}, profile={profileId}, tf={transferFunc}, primaries={primaries})";
            return VideoDynamicRange.Sdr;
        }

        public static bool IsHdrCapableCodec(string subtype, int profileId)
        {
            if (profileId == HevcMain10ProfileId) return true;
            if (string.IsNullOrEmpty(subtype)) return false;

            return subtype.IndexOf("HEVC", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   subtype.IndexOf("HVC1", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   subtype.IndexOf("HEV1", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   subtype.IndexOf("VP9", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   subtype.IndexOf("VP09", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   subtype.IndexOf("AV01", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   subtype.IndexOf("AV1", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        /// <summary>
        /// Picks the best SMPTE 2084 (HDR10) display mode from the supported HDMI modes,
        /// preserving the current display resolution and refresh rate when available.
        /// Returns the selected candidate's <see cref="DisplayModeCandidate.Index"/> or -1 if none.
        /// </summary>
        public static int SelectBestHdr10ModeIndex(
            IReadOnlyList<DisplayModeCandidate> supportedModes,
            DisplayModeCandidate currentMode)
        {
            if (supportedModes == null || supportedModes.Count == 0)
                return -1;

            int bestIndex = -1;
            int bestScore = int.MinValue;

            for (int i = 0; i < supportedModes.Count; i++)
            {
                var mode = supportedModes[i];
                if (mode.StereoEnabled || !mode.IsSmpte2084Supported)
                    continue;

                int score = 0;

                // Strongly prefer matching current resolution (avoid jarring resolution drops/switches).
                if (mode.Width == currentMode.Width && mode.Height == currentMode.Height)
                    score += 100_000;
                else
                    score += (int)Math.Min(50_000, (mode.Width * mode.Height) / 1000);

                // Strongly prefer BT.2020 wide color gamut for HDR10.
                if (mode.IsBt2020)
                    score += 20_000;

                // Strongly prefer matching current refresh rate (avoids unnecessary HDMI sync changes).
                double hzDiff = Math.Abs(mode.RefreshRate - currentMode.RefreshRate);
                if (hzDiff < 0.15)
                    score += 10_000;
                else
                    score += Math.Max(0, 5_000 - (int)(hzDiff * 100));

                // Prefer higher bit depth (30-bit / 36-bit over 24-bit).
                score += mode.BitsPerPixel * 10;

                if (score > bestScore)
                {
                    bestScore = score;
                    bestIndex = mode.Index;
                }
            }

            return bestIndex;
        }

        private static uint TryGetUInt32(IDictionary<Guid, object> properties, Guid key)
        {
            if (properties == null || !properties.TryGetValue(key, out object value) || value == null)
                return 0;

            try
            {
                if (value is uint u) return u;
                if (value is int i && i >= 0) return (uint)i;
                return Convert.ToUInt32(value);
            }
            catch
            {
                return 0;
            }
        }
    }
}
