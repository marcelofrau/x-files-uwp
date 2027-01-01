using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Windows.Foundation.Metadata;
using Windows.Graphics.Display.Core;
using Windows.Media.Playback;
using Windows.System.Profile;

namespace XFiles.Services
{
    /// <summary>
    /// Selects the Xbox HDMI output mode for the active native video player.
    /// On an SDR display, the Windows media pipeline handles HDR10 tone mapping.
    /// </summary>
    public sealed class HdmiDisplayModeService
    {
        public static HdmiDisplayModeService Instance { get; } = new HdmiDisplayModeService();

        private readonly SemaphoreSlim _gate = new SemaphoreSlim(1, 1);
        private bool _hdrModeEnabledByApp;

        private HdmiDisplayModeService() { }

        public bool IsHdrModeActive => _hdrModeEnabledByApp;

        /// <summary>
        /// Inspects the active video track of <paramref name="playbackItem"/> and switches
        /// the Xbox HDMI output into HDR10 (SMPTE 2084 / BT.2020) when HDR content is
        /// detected, or restores default SDR mode if the app previously enabled HDR and
        /// the new video is SDR.
        /// Returns the detected <see cref="VideoDynamicRange"/> and whether HDMI HDR mode
        /// is now active.
        /// </summary>
        public async Task<(VideoDynamicRange Range, bool HdrDisplayActive)> ApplyForVideoAsync(
            MediaPlaybackItem playbackItem,
            string fileNameOrPath)
        {
            if (AnalyticsInfo.VersionInfo.DeviceFamily != "Windows.Xbox")
                return (VideoDynamicRange.Sdr, false);

            var range = playbackItem == null ? VideoDynamicRange.Sdr : DetectDynamicRange(playbackItem, fileNameOrPath);
            if (range == VideoDynamicRange.Hdr10)
            {
                bool active = await EnableHdr10Async();
                if (!active)
                    Log.Info("HdmiDisplayMode: using native MediaPlayer HDR10 playback on SDR output");
                return (range, active);
            }

            await RestoreDefaultModeAsync();

            return (range, false);
        }

        /// <summary>
        /// Inspects <paramref name="playbackItem"/>'s first video track encoding properties
        /// and logs full colorimetry diagnostics so real-Xbox logs show exactly what Media
        /// Foundation reported.
        /// </summary>
        public static VideoDynamicRange DetectDynamicRange(MediaPlaybackItem playbackItem, string fileNameOrPath)
        {
            try
            {
                if (playbackItem == null || playbackItem.VideoTracks == null || playbackItem.VideoTracks.Count == 0)
                {
                    Log.Dbg("HdmiDisplayMode.DetectDynamicRange: no video tracks yet for {File}", fileNameOrPath ?? "(null)");
                    return VideoDynamicRange.Sdr;
                }

                var track = playbackItem.VideoTracks[0];
                var props = track.GetEncodingProperties();
                if (props == null)
                {
                    Log.Dbg("HdmiDisplayMode.DetectDynamicRange: null VideoEncodingProperties for {File}", fileNameOrPath ?? "(null)");
                    return VideoDynamicRange.Sdr;
                }

                var range = VideoHdrDetector.Classify(
                    props.Properties,
                    props.Subtype,
                    props.ProfileId,
                    fileNameOrPath,
                    out string reason);

                Log.Info(
                    "HdmiDisplayMode.DetectDynamicRange: {Range} — {Width}x{Height} {Subtype} profile={Profile} ({Reason})",
                    range, props.Width, props.Height, props.Subtype ?? "?", props.ProfileId, reason);

                return range;
            }
            catch (Exception ex)
            {
                Log.Warn("HdmiDisplayMode.DetectDynamicRange: failed inspecting video track", ex);
                return VideoDynamicRange.Sdr;
            }
        }

        /// <summary>
        /// Requests an HDMI SMPTE 2084 (HDR10) display mode on Xbox. No-op on desktop
        /// or on SDR-only displays.
        /// </summary>
        public async Task<bool> EnableHdr10Async()
        {
            if (!ApiInformation.IsTypePresent("Windows.Graphics.Display.Core.HdmiDisplayInformation"))
                return false;

            await _gate.WaitAsync();
            try
            {
                var hdmi = HdmiDisplayInformation.GetForCurrentView();
                if (hdmi == null)
                {
                    Log.Dbg("HdmiDisplayMode.EnableHdr10Async: HdmiDisplayInformation unavailable (non-Xbox view)");
                    return false;
                }

                var current = hdmi.GetCurrentDisplayMode();
                if (current == null)
                {
                    Log.Warn("HdmiDisplayMode.EnableHdr10Async: GetCurrentDisplayMode returned null");
                    return false;
                }

                Log.Info(
                    "HdmiDisplayMode.EnableHdr10Async: current={W}x{H}@{Hz:F2}Hz {Bpp}bpp {Space} smpte2084={Hdr}",
                    current.ResolutionWidthInRawPixels,
                    current.ResolutionHeightInRawPixels,
                    current.RefreshRate,
                    current.BitsPerPixel,
                    current.ColorSpace,
                    current.IsSmpte2084Supported);

                if (_hdrModeEnabledByApp && current.IsSmpte2084Supported)
                    return true;

                var supported = hdmi.GetSupportedDisplayModes();
                if (supported == null || supported.Count == 0)
                {
                    Log.Info("HdmiDisplayMode.EnableHdr10Async: no supported HDMI modes reported");
                    return false;
                }

                var candidates = new List<DisplayModeCandidate>(supported.Count);
                for (int i = 0; i < supported.Count; i++)
                {
                    var m = supported[i];
                    candidates.Add(new DisplayModeCandidate(
                        i,
                        m.ResolutionWidthInRawPixels,
                        m.ResolutionHeightInRawPixels,
                        m.RefreshRate,
                        m.BitsPerPixel,
                        m.ColorSpace == HdmiDisplayColorSpace.BT2020,
                        m.IsSmpte2084Supported,
                        m.StereoEnabled));
                }

                var currentCandidate = new DisplayModeCandidate(
                    -1,
                    current.ResolutionWidthInRawPixels,
                    current.ResolutionHeightInRawPixels,
                    current.RefreshRate,
                    current.BitsPerPixel,
                    current.ColorSpace == HdmiDisplayColorSpace.BT2020,
                    current.IsSmpte2084Supported,
                    current.StereoEnabled);

                int bestIdx = VideoHdrDetector.SelectBestHdr10ModeIndex(candidates, currentCandidate);
                if (bestIdx < 0)
                {
                    Log.Info("HdmiDisplayMode.EnableHdr10Async: display has no SMPTE 2084 HDR10 modes — staying in SDR");
                    return false;
                }

                var target = supported[bestIdx];
                Log.Info(
                    "HdmiDisplayMode.EnableHdr10Async: requesting HDR10 mode {W}x{H}@{Hz:F2}Hz {Bpp}bpp {Space}",
                    target.ResolutionWidthInRawPixels,
                    target.ResolutionHeightInRawPixels,
                    target.RefreshRate,
                    target.BitsPerPixel,
                    target.ColorSpace);

                bool switched = await hdmi.RequestSetCurrentDisplayModeAsync(target, HdmiDisplayHdrOption.Eotf2084);
                _hdrModeEnabledByApp |= switched;
                Log.Info("HdmiDisplayMode.EnableHdr10Async: RequestSetCurrentDisplayModeAsync returned {Switched}", switched);
                return switched;
            }
            catch (Exception ex)
            {
                Log.Warn("HdmiDisplayMode.EnableHdr10Async: failed to switch display to HDR10", ex);
                return false;
            }
            finally
            {
                _gate.Release();
            }
        }

        /// <summary>
        /// Restores the Xbox default SDR display mode if this app previously switched to HDR10.
        /// </summary>
        public async Task RestoreDefaultModeAsync()
        {
            if (!ApiInformation.IsTypePresent("Windows.Graphics.Display.Core.HdmiDisplayInformation"))
            {
                _hdrModeEnabledByApp = false;
                return;
            }

            await _gate.WaitAsync();
            try
            {
                if (!_hdrModeEnabledByApp)
                    return;

                var hdmi = HdmiDisplayInformation.GetForCurrentView();
                if (hdmi != null)
                {
                    Log.Info("HdmiDisplayMode.RestoreDefaultModeAsync: restoring default SDR display mode");
                    await hdmi.SetDefaultDisplayModeAsync();
                }
                _hdrModeEnabledByApp = false;
            }
            catch (Exception ex)
            {
                Log.Warn("HdmiDisplayMode.RestoreDefaultModeAsync: failed to restore default display mode", ex);
            }
            finally
            {
                _gate.Release();
            }
        }
    }
}
