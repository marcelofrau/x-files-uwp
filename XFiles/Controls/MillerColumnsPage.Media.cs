using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;
using Windows.ApplicationModel;
using Windows.Data.Json;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Storage;
using Windows.UI.Core;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Data;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Media.Animation;
using Windows.System;
using Windows.System.Display;
using XFiles.Audio;
using XFiles.FileSystem;
using XFiles.Metadata;
using XFiles.Navigation;
using XFiles.Network;
using XFiles.Services;
using XFiles.Visualizers;


namespace XFiles.Controls
{
    public sealed partial class MillerColumnsPage
    {
        // --- Fullscreen Video ---

        public async Task OpenFullscreenForFile(string filePath, TimeSpan position, int chiptuneTrack = -1)
        {
            OpenAudioFullscreen(filePath, position, chiptuneTrack);
            await System.Threading.Tasks.Task.CompletedTask;
        }

        private MediaPlayer _activeFsVideoPlayer;
        private IDisposable _fsOwnedVideoRemoteStream;
        private bool _fsExternalSubsAttached;
        private int _fsVideoGen;
        private static readonly Dictionary<string, Windows.UI.Xaml.Media.Imaging.BitmapImage> _osdIconCache =
            new Dictionary<string, Windows.UI.Xaml.Media.Imaging.BitmapImage>(StringComparer.OrdinalIgnoreCase);

        private static Windows.UI.Xaml.Media.Imaging.BitmapImage GetCachedOsdIcon(string uriString)
        {
            if (string.IsNullOrEmpty(uriString)) return null;
            if (!_osdIconCache.TryGetValue(uriString, out var img))
            {
                img = new Windows.UI.Xaml.Media.Imaging.BitmapImage(new Uri(uriString));
                _osdIconCache[uriString] = img;
            }
            return img;
        }

        private void DisposeFsOwnedVideoRemoteStream()
        {
            if (_fsOwnedVideoRemoteStream != null)
            {
                try { _fsOwnedVideoRemoteStream.Dispose(); } catch { }
                _fsOwnedVideoRemoteStream = null;
            }
        }

        private void ShowVideoFullscreenPanelSmoothly(bool wasAlreadyFullscreen)
        {
            VideoFullScreenPanel.Visibility = Visibility.Visible;
            VideoFullScreenPanel.Opacity = 1.0;
            if (wasAlreadyFullscreen)
                return;
            UiTransitions.FullscreenEnter(VideoFullScreenPanel, 240);
        }

        /// <summary>
        /// Zero-gap live handoff of an already-loaded/playing embedded video (local or SMB)
        /// directly into fullscreen via shared MediaPlayer.SetMediaPlayer — zero decoder
        /// restart, zero seek stall, zero SMB reconnect.
        /// </summary>
        public void ShowVideoFullscreenHandoff(string localPath, long locationId = 0, string share = null, string networkPath = null)
        {
            int vgen = ++_fsVideoGen;
            var handoff = MediaPreview.DetachVideoForFullscreenHandoff();
            DisposeFsOwnedVideoRemoteStream();

            _activeFsVideoPlayer = handoff.Player;
            _fsPlaybackItem = handoff.PlaybackItem;
            _fsOwnedVideoRemoteStream = handoff.RemoteStreamOwnership;
            _fsVideoPath = localPath;
            _fsIsNetwork = !string.IsNullOrEmpty(networkPath);
            _fsNetworkLocationId = locationId;
            _fsNetworkShare = share;
            _fsNetworkPath = networkPath;
            _fsSubtitles = new List<SubtitleTrack>();
            _fsSelectedSubtitleIndex = -1;
            _fsSelectedAudioIndex = 0;
            _fsAudioTracks = new List<AudioTrackInfo>();
            _fsExternalSubsAttached = false;
            _fsPendingPosition = TimeSpan.Zero;

            _activeFsVideoPlayer.MediaOpened -= OnFsVideoMediaOpened;
            _activeFsVideoPlayer.MediaEnded -= OnFsVideoMediaEnded;
            _activeFsVideoPlayer.MediaFailed -= OnFsVideoMediaFailed;
            _activeFsVideoPlayer.MediaOpened += OnFsVideoMediaOpened;
            _activeFsVideoPlayer.MediaEnded += OnFsVideoMediaEnded;
            _activeFsVideoPlayer.MediaFailed += OnFsVideoMediaFailed;

            VideoFullScreenPlayer.SetMediaPlayer(_activeFsVideoPlayer);
            _activeFsVideoPlayer.Volume = _fsVolume;
            if (!handoff.WasPlaying)
                _activeFsVideoPlayer.Play();

            _fsVideoPlaying = true;
            FSPlayPauseIcon.Glyph = "\uE769";
            FSVolumeText.Text = $"Vol {(int)(_fsVolume * 100)}%";
            if (handoff.IsOpened)
                EnumerateAllTracks();

            _fullscreenProgressTimer.Start();
            ShowVideoFullscreenPanelSmoothly(wasAlreadyFullscreen: false);
            _openedFullscreenVideo = handoff.IsOpened ? _fsPlaybackItem : null;
            ShowFsControls();
            UpdateMediaPlayerFocusUI();
            UpdateDisplayRequest();
            UpdateBgmDucking();
            ShowFsOsd("PLAY", "ms-appx:///Assets/Views/MillerColumnsPage/osd/osd-play-48.png");
            Log.Info("ShowVideoFullscreenHandoff: instant live video handoff (net={IsNet})", _fsIsNetwork);

            // Detect external subtitles off the UI thread (zero stall on transition).
            if (!string.IsNullOrEmpty(localPath))
            {
                _ = Task.Run(() => SubtitleDetector.FindExternalSubtitles(localPath)).ContinueWith(t =>
                {
                    if (t.IsFaulted || t.Result == null || t.Result.Count == 0) return;
                    _ = Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
                    {
                        if (vgen != _fsVideoGen || VideoFullScreenPanel.Visibility != Visibility.Visible) return;
                        // Prepend external subs (avoiding duplicates) so they appear in Track Menu.
                        foreach (var sub in t.Result)
                        {
                            if (!_fsSubtitles.Any(s => s.IsExternal && string.Equals(s.FilePath, sub.FilePath, StringComparison.OrdinalIgnoreCase)))
                                _fsSubtitles.Add(sub);
                        }
                        Log.Dbg("ShowVideoFullscreenHandoff: discovered {Count} external subs asynchronously", t.Result.Count);
                    });
                });
            }
        }

        public async Task ShowMediaFullscreenAsync(Uri source, bool isVideo, TimeSpan position)
        {
            if (!isVideo) return;

            bool wasAlreadyFullscreen = VideoFullScreenPanel.Visibility == Visibility.Visible;
            int vgen = ++_fsVideoGen;
            string localPath = source.LocalPath;

            // Fast zero-gap path when the embedded player already has this exact video loaded.
            if (!wasAlreadyFullscreen && MediaPreview.CanHandoffLocalVideo(localPath))
            {
                ShowVideoFullscreenHandoff(localPath);
                return;
            }

            // Detect external subtitles off the UI thread (never block UI on disk enumeration).
            var detectedSubs = await Task.Run(() => SubtitleDetector.FindExternalSubtitles(localPath));
            if (vgen != _fsVideoGen) return;

            var player = _activeFsVideoPlayer ?? MediaPreview.DetachVideoPlayerForColdFullscreen();
            var oldOwnership = _fsOwnedVideoRemoteStream;
            _fsOwnedVideoRemoteStream = null;

            _activeFsVideoPlayer = player;
            _fsVideoPath = localPath;
            _fsIsNetwork = false;
            _fsNetworkPath = null;
            _fsSubtitles = detectedSubs ?? new List<SubtitleTrack>();
            _fsSelectedSubtitleIndex = -1;
            _fsSelectedAudioIndex = 0;
            _fsAudioTracks = new List<AudioTrackInfo>();
            _fsSuppressTrackEvent = false;
            _fsExternalSubsAttached = _fsSubtitles.Count > 0;

            // Build MediaSource with external subtitle tracks
            var mediaSource = Windows.Media.Core.MediaSource.CreateFromUri(source);
            foreach (var sub in _fsSubtitles)
            {
                try
                {
                    var tts = TimedTextSource.CreateFromUri(new Uri(sub.FilePath));
                    tts.Resolved += OnExternalSubtitleResolved;
                    mediaSource.ExternalTimedTextSources.Add(tts);
                }
                catch (Exception ex)
                {
                    Log.Warn("ShowMediaFullscreenAsync: failed to add subtitle '{Path}'", sub.FilePath, ex);
                }
            }

            var oldSource = _fsPlaybackItem?.Source;
            _fsPlaybackItem = new Windows.Media.Playback.MediaPlaybackItem(mediaSource);
            player.MediaOpened -= OnFsVideoMediaOpened;
            player.MediaEnded -= OnFsVideoMediaEnded;
            player.MediaFailed -= OnFsVideoMediaFailed;
            player.Source = _fsPlaybackItem;
            try { oldSource?.Dispose(); } catch { }
            oldOwnership?.Dispose();

            VideoFullScreenPlayer.SetMediaPlayer(player);
            player.MediaOpened += OnFsVideoMediaOpened;
            player.MediaEnded += OnFsVideoMediaEnded;
            player.MediaFailed += OnFsVideoMediaFailed;

            _fsPendingPosition = position;
            player.Volume = _fsVolume;
            player.Play();
            _fsVideoPlaying = true;
            FSPlayPauseIcon.Glyph = "\uE769";
            FSVolumeText.Text = $"Vol {(int)(_fsVolume * 100)}%";
            _fullscreenProgressTimer.Start();
            ShowVideoFullscreenPanelSmoothly(wasAlreadyFullscreen);
            ShowFsControls();
            UpdateMediaPlayerFocusUI();
            UpdateDisplayRequest();
            UpdateBgmDucking();
            ShowFsOsd("PLAY", "ms-appx:///Assets/Views/MillerColumnsPage/osd/osd-play-48.png");
            Log.Info("ShowMediaFullscreenAsync: started fullscreen video at {Position}, {SubCount} external subs", position, _fsSubtitles.Count);
        }

        /// <summary>
        /// Fullscreen video from a remote (network) stream. The stream reads on
        /// demand (RemoteStream over SMB), so playback starts without a local
        /// download. External subtitles are skipped (no local files to match).
        /// </summary>
        public async Task ShowMediaFullscreenStreamAsync(
            Windows.Storage.Streams.IRandomAccessStream stream, string mimeType, string title,
            long locationId = 0, string share = null, string path = null,
            TimeSpan position = default)
        {
            bool wasAlreadyFullscreen = VideoFullScreenPanel.Visibility == Visibility.Visible;
            ++_fsVideoGen;

            var player = _activeFsVideoPlayer ?? MediaPreview.DetachVideoPlayerForColdFullscreen();
            var oldOwnership = _fsOwnedVideoRemoteStream;

            _activeFsVideoPlayer = player;
            _fsOwnedVideoRemoteStream = stream as IDisposable;
            _fsVideoPath = null;
            _fsIsNetwork = path != null;
            _fsNetworkLocationId = locationId;
            _fsNetworkShare = share;
            _fsNetworkPath = path;
            _fsSubtitles = new List<SubtitleTrack>();
            _fsSelectedSubtitleIndex = -1;
            _fsSelectedAudioIndex = 0;
            _fsAudioTracks = new List<AudioTrackInfo>();
            _fsSuppressTrackEvent = false;
            _fsExternalSubsAttached = false;

            var mediaSource = Windows.Media.Core.MediaSource.CreateFromStream(stream, mimeType);

            var oldSource = _fsPlaybackItem?.Source;
            _fsPlaybackItem = new Windows.Media.Playback.MediaPlaybackItem(mediaSource);
            player.MediaOpened -= OnFsVideoMediaOpened;
            player.MediaEnded -= OnFsVideoMediaEnded;
            player.MediaFailed -= OnFsVideoMediaFailed;
            player.Source = _fsPlaybackItem;
            try { oldSource?.Dispose(); } catch { }
            oldOwnership?.Dispose();

            VideoFullScreenPlayer.SetMediaPlayer(player);
            player.MediaOpened += OnFsVideoMediaOpened;
            player.MediaEnded += OnFsVideoMediaEnded;
            player.MediaFailed += OnFsVideoMediaFailed;

            _fsPendingPosition = position;
            player.Volume = _fsVolume;
            player.Play();
            _fsVideoPlaying = true;
            FSPlayPauseIcon.Glyph = "\uE769";
            FSVolumeText.Text = $"Vol {(int)(_fsVolume * 100)}%";
            _fullscreenProgressTimer.Start();
            ShowVideoFullscreenPanelSmoothly(wasAlreadyFullscreen);
            ShowFsControls();
            UpdateMediaPlayerFocusUI();
            UpdateDisplayRequest();
            UpdateBgmDucking();
            ShowFsOsd("PLAY", "ms-appx:///Assets/Views/MillerColumnsPage/osd/osd-play-48.png");
            Log.Info("ShowMediaFullscreenStreamAsync: started fullscreen video stream '{Title}' mime={Mime}", title, mimeType);
            await System.Threading.Tasks.Task.CompletedTask;
        }

        private void OnEmbeddedSubtitleCueEntered(TimedMetadataTrack sender, MediaCueEventArgs args)
        {
            if (args.Cue is TimedTextCue ttCue && ttCue.CueStyle == null)
            {
                ttCue.CueStyle = new TimedTextStyle
                {
                    FontFamily = "Arial",
                    FontSize = new TimedTextDouble { Unit = TimedTextUnit.Percentage, Value = 100 },
                    Foreground = Windows.UI.Colors.White,
                    OutlineColor = Windows.UI.Colors.Black,
                    OutlineThickness = new TimedTextDouble { Unit = TimedTextUnit.Percentage, Value = 4 },
                    OutlineRadius = new TimedTextDouble { Unit = TimedTextUnit.Percentage, Value = 2 }
                };
            }
        }

        private void OnExternalSubtitleResolved(TimedTextSource sender, TimedTextSourceResolveResultEventArgs args)
        {
            Log.Verb("OnExternalSubtitleResolved: external subtitle track resolved");
            if (args.Tracks == null) return;
            foreach (var track in args.Tracks)
            {
                if (track.TimedMetadataKind != TimedMetadataKind.Subtitle) continue;
                foreach (var cue in track.Cues)
                {
                    if (cue is TimedTextCue ttCue)
                    {
                        ttCue.CueStyle = new TimedTextStyle
                        {
                            FontFamily = "Arial",
                            FontSize = new TimedTextDouble { Unit = TimedTextUnit.Percentage, Value = 100 },
                            Foreground = Windows.UI.Colors.White,
                            OutlineColor = Windows.UI.Colors.Black,
                            OutlineThickness = new TimedTextDouble { Unit = TimedTextUnit.Percentage, Value = 4 },
                            OutlineRadius = new TimedTextDouble { Unit = TimedTextUnit.Percentage, Value = 2 }
                        };
                    }
                }
            }
        }

        private void OnFsVideoMediaOpened(MediaPlayer sender, object args)
        {
            var openedItem = sender.Source as MediaPlaybackItem;
            _ = Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Normal, () =>
            {
                if (!ReferenceEquals(sender, _activeFsVideoPlayer) ||
                    !ReferenceEquals(openedItem, _fsPlaybackItem) ||
                    VideoFullScreenPanel.Visibility != Visibility.Visible) return;
                Log.Info("OnFsVideoMediaOpened: duration={Duration} net={IsNet}", FsVideoSession?.NaturalDuration, _fsIsNetwork);
                if (_fsPendingPosition > TimeSpan.Zero)
                {
                    FsVideoSession.Position = _fsPendingPosition;
                    _fsPendingPosition = TimeSpan.Zero;
                    Log.Verb("OnFsVideoMediaOpened: restored position {Pos}", FsVideoSession.Position);
                }
                EnumerateAllTracks();
                _openedFullscreenVideo = openedItem;
                UpdateVideoDisplayMode();
            });
        }

        private MediaPlaybackItem _openedFullscreenVideo;
        private MediaPlaybackItem _displayVideo;

        private async void UpdateVideoDisplayMode()
        {
            bool fullscreen = VideoFullScreenPanel.Visibility == Visibility.Visible;
            var item = fullscreen ? _fsPlaybackItem : MediaPreview.OpenedVideoItem;
            if (fullscreen && !ReferenceEquals(item, _openedFullscreenVideo)) item = null;
            if (!fullscreen && !MediaPreview.IsPlayerActive && !ReferenceEquals(item, _displayVideo)) item = null;
            if (ReferenceEquals(item, _displayVideo)) return;

            var previousItem = _displayVideo;
            _displayVideo = item;
            try
            {
                string path = fullscreen ? _fsVideoPath ?? _fsNetworkPath
                    : MediaPreview.CurrentFilePath ?? MediaPreview.CurrentNetworkVideoPath;
                var (_, hdrActive) = await HdmiDisplayModeService.Instance.ApplyForVideoAsync(item, path);
                if (hdrActive && ReferenceEquals(item, _displayVideo) && item != null &&
                    VideoFullScreenPanel.Visibility == Visibility.Visible)
                    ShowFsOsd("HDR10");
            }
            catch (Exception ex)
            {
                if (ReferenceEquals(item, _displayVideo)) _displayVideo = previousItem;
                Log.Warn("UpdateVideoDisplayMode: failed to update native video output", ex);
            }
        }

        private async void OnFsVideoMediaFailed(MediaPlayer sender, MediaPlayerFailedEventArgs args)
        {
            var error = args.Error;
            var hresult = args.ExtendedErrorCode;
            string message = args.ErrorMessage;
            await Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Normal, () =>
            {
                Log.Warn("FsVideo: media failed error={Error} hresult={HResult} msg={Message}",
                    error.ToString(), hresult, message);
                _fsVideoPlaying = false;
                _openedFullscreenVideo = null;
                UpdateVideoDisplayMode();
                FSPlayPauseIcon.Glyph = "\uE768";
                ShowFsOsd("PLAYBACK FAILED", "ms-appx:///Assets/Views/MillerColumnsPage/osd/osd-pause-48.png");
            });
        }

        private async void OnFsVideoMediaEnded(MediaPlayer sender, object args)
        {
            await Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Normal, () =>
            {
                Log.Info("FsVideo: media ended — auto-advancing");
                NavigateFullscreenVideo(1);
            });
        }

        private void NavigateFullscreenVideo(int direction)
        {
            if (_navigator.Current == null) return;

            // Remote (SMB) fullscreen video: navigate the network list instead of local paths.
            if (_fsIsNetwork)
            {
                NavigateFullscreenVideoNetwork(direction);
                return;
            }

            if (string.IsNullOrEmpty(_fsVideoPath)) return;

            var videoFiles = _navigator.Current.Entries
                .Where(e => !e.IsDirectory && FilePreviewService.IsVideoFile(System.IO.Path.GetExtension(e.Name)))
                .ToList();

            if (videoFiles.Count == 0) { CloseVideoFullScreen(); return; }

            int currentIdx = videoFiles.FindIndex(e =>
                string.Equals(e.FullPath, _fsVideoPath, StringComparison.OrdinalIgnoreCase));

            int nextIdx = currentIdx + direction;
            if (nextIdx < 0) nextIdx = videoFiles.Count - 1;
            if (nextIdx >= videoFiles.Count) nextIdx = 0;

            var nextFile = videoFiles[nextIdx];
            Log.Info("NavigateFullscreenVideo: {Direction} to {Path}", direction > 0 ? "next" : "prev", nextFile.FullPath);

            // Update selection in main list
            int mainIdx = _navigator.Current.Entries.IndexOf(nextFile);
            if (mainIdx >= 0)
            {
                _updating = true;
                CurrentList.SelectedIndex = mainIdx;
                _updating = false;
            }

            // Play next video in fullscreen
            _ = ShowMediaFullscreenAsync(new Uri(nextFile.FullPath), true, TimeSpan.Zero);
        }

        private void EnumerateAllTracks()
        {
            try
            {
                if (_fsPlaybackItem == null) return;

                _fsSuppressTrackEvent = true;

                // Enumerate embedded subtitle tracks
                int embeddedSubCount = 0;
                for (int i = 0; i < _fsPlaybackItem.TimedMetadataTracks.Count; i++)
                {
                    var track = _fsPlaybackItem.TimedMetadataTracks[i];
                    if (track.TimedMetadataKind == Windows.Media.Core.TimedMetadataKind.Subtitle)
                    {
                        string lang = track.Language ?? "Unknown";
                        string title = track.Label ?? lang;
                        _fsSubtitles.Add(new SubtitleTrack
                        {
                            Language = lang,
                            Title = title,
                            IsExternal = false,
                            EmbeddedIndex = embeddedSubCount,
                            FilePath = null
                        });
                        track.CueEntered += OnEmbeddedSubtitleCueEntered;
                        embeddedSubCount++;
                    }
                }

                Log.Info("EnumerateAllTracks: found {EmbeddedSubs} embedded subtitle tracks", embeddedSubCount);

                // Enumerate audio tracks
                _fsAudioTracks.Clear();
                for (int i = 0; i < _fsPlaybackItem.AudioTracks.Count; i++)
                {
                    var track = _fsPlaybackItem.AudioTracks[i];
                    _fsAudioTracks.Add(new AudioTrackInfo
                    {
                        Language = track.Language ?? "Unknown",
                        Title = track.Label ?? track.Language ?? "Unknown",
                        Index = i
                    });
                }
                _fsSelectedAudioIndex = (int)_fsPlaybackItem.AudioTracks.SelectedIndex;

                Log.Info("EnumerateAllTracks: found {AudioCount} audio tracks", _fsAudioTracks.Count);
            }
            catch (Exception ex)
            {
                Log.Warn("EnumerateAllTracks failed", ex);
            }
            finally
            {
                _fsSuppressTrackEvent = false;
            }
        }

        private void OpenVideoTrackMenu()
        {
            if (VideoFullScreenPanel.Visibility != Visibility.Visible) return;
            if (VideoTrackMenuControl.IsOpen) return;

            // If tracks haven't been enumerated yet (source still opening), try now
            if (_fsAudioTracks.Count == 0 && _fsSubtitles.Count == 1 && _fsSubtitles[0].IsExternal)
            {
                EnumerateAllTracks();
            }

            VideoTrackMenuControl.Show(_fsSubtitles, _fsAudioTracks, _fsSelectedSubtitleIndex, _fsSelectedAudioIndex);
            _fsHideTimer.Stop();
        }

        private void OnVideoSubtitleSelected(object sender, SubtitleTrack track)
        {
            var playbackItem = _fsPlaybackItem ?? MediaPreview.CurrentPlaybackItem;
            if (playbackItem == null) return;

            try
            {
                for (uint i = 0; i < playbackItem.TimedMetadataTracks.Count; i++)
                {
                    playbackItem.TimedMetadataTracks.SetPresentationMode(i,
                        TimedMetadataTrackPresentationMode.Disabled);
                }

                if (track.IsExternal && _fsPlaybackItem != null)
                {
                    // If this playback item came from a zero-gap live handoff without external
                    // subtitle sources attached yet, attach them on demand at current position.
                    if (!_fsExternalSubsAttached && !string.IsNullOrEmpty(_fsVideoPath) && _activeFsVideoPlayer != null)
                    {
                        var pos = FsVideoSession?.Position ?? TimeSpan.Zero;
                        bool playing = _fsVideoPlaying;
                        var mediaSource = Windows.Media.Core.MediaSource.CreateFromUri(new Uri(_fsVideoPath));
                        foreach (var sub in _fsSubtitles.Where(s => s.IsExternal))
                        {
                            try
                            {
                                var tts = TimedTextSource.CreateFromUri(new Uri(sub.FilePath));
                                tts.Resolved += OnExternalSubtitleResolved;
                                mediaSource.ExternalTimedTextSources.Add(tts);
                            }
                            catch (Exception ex)
                            {
                                Log.Warn("OnVideoSubtitleSelected: failed to attach subtitle '{Path}'", sub.FilePath, ex);
                            }
                        }
                        var oldSrc = _fsPlaybackItem.Source;
                        _fsPlaybackItem = new Windows.Media.Playback.MediaPlaybackItem(mediaSource);
                        _fsExternalSubsAttached = true;
                        _fsPendingPosition = pos;
                        _activeFsVideoPlayer.Source = _fsPlaybackItem;
                        try { oldSrc?.Dispose(); } catch { }
                        if (playing) _activeFsVideoPlayer.Play();
                        // Enable requested external subtitle once resolved
                        var requestedTrack = track;
                        _activeFsVideoPlayer.MediaOpened += OnDeferredExternalSubOpened;
                        void OnDeferredExternalSubOpened(MediaPlayer s, object a)
                        {
                            s.MediaOpened -= OnDeferredExternalSubOpened;
                            _ = Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () => OnVideoSubtitleSelected(this, requestedTrack));
                        }
                        ShowFsOsd($"Sub: {track.GetDisplayName()}");
                        return;
                    }

                    int embeddedSubCount = _fsSubtitles.Count(s => !s.IsExternal && s.EmbeddedIndex >= 0);
                    int targetExternalRank = 0;
                    foreach (var s in _fsSubtitles)
                    {
                        if (!s.IsExternal) continue;
                        if (string.Equals(s.FilePath, track.FilePath, StringComparison.OrdinalIgnoreCase)) break;
                        targetExternalRank++;
                    }

                    int seenSubs = 0;
                    for (uint i = 0; i < _fsPlaybackItem.TimedMetadataTracks.Count; i++)
                    {
                        var ttTrack = _fsPlaybackItem.TimedMetadataTracks[(int)i];
                        if (ttTrack.TimedMetadataKind == TimedMetadataKind.Subtitle)
                        {
                            if (seenSubs == embeddedSubCount + targetExternalRank)
                            {
                                _fsPlaybackItem.TimedMetadataTracks.SetPresentationMode(i,
                                    TimedMetadataTrackPresentationMode.PlatformPresented);
                                _fsSelectedSubtitleIndex = _fsSubtitles.IndexOf(track);
                                ShowFsOsd($"Sub: {track.GetDisplayName()}");
                                Log.Info("OnVideoSubtitleSelected: enabled external subtitle '{Name}' (track #{Idx})", track.GetDisplayName(), i);
                                return;
                            }
                            seenSubs++;
                        }
                    }
                }
                else if (track.EmbeddedIndex >= 0)
                {
                    int count = 0;
                    for (uint i = 0; i < playbackItem.TimedMetadataTracks.Count; i++)
                    {
                        var ttTrack = playbackItem.TimedMetadataTracks[(int)i];
                        if (ttTrack.TimedMetadataKind == TimedMetadataKind.Subtitle)
                        {
                            if (count == track.EmbeddedIndex)
                            {
                                playbackItem.TimedMetadataTracks.SetPresentationMode(i,
                                    TimedMetadataTrackPresentationMode.PlatformPresented);
                                if (_fsPlaybackItem != null)
                                    _fsSelectedSubtitleIndex = _fsSubtitles.IndexOf(track);
                                else
                                    MediaPreview.SelectSubtitleTrack(track.EmbeddedIndex);
                                Log.Info("OnVideoSubtitleSelected: enabled embedded subtitle '{Name}'", track.GetDisplayName());
                                return;
                            }
                            count++;
                        }
                    }
                }
                else
                {
                    if (_fsPlaybackItem != null)
                        _fsSelectedSubtitleIndex = -1;
                    Log.Info("OnVideoSubtitleSelected: subtitles disabled");
                }
            }
            catch (Exception ex)
            {
                Log.Warn("OnVideoSubtitleSelected failed", ex);
            }
        }

        private void OnVideoAudioTrackSelected(object sender, int trackIndex)
        {
            try
            {
                Log.Info("OnVideoAudioTrackSelected: trackIndex={Index} isFs={IsFs}",
                    trackIndex, _fsPlaybackItem != null);

                if (_fsPlaybackItem != null)
                {
                    if (trackIndex >= 0 && trackIndex < _fsPlaybackItem.AudioTracks.Count)
                    {
                        _fsPlaybackItem.AudioTracks.SelectedIndex = trackIndex;
                        _fsSelectedAudioIndex = trackIndex;

                        string name = trackIndex < _fsAudioTracks.Count
                            ? _fsAudioTracks[trackIndex].DisplayName
                            : $"Track {trackIndex + 1}";
                        ShowFsOsd($"Audio: {name}");
                        Log.Info("OnVideoAudioTrackSelected: selected audio track {Index} '{Name}'", trackIndex, name);

                        var pos = FsVideoSession.Position;
                        FsVideoPlayer.Pause();
                        FsVideoSession.Position = pos;
                        FsVideoPlayer.Play();
                    }
                }
                else
                {
                    MediaPreview.SwitchAudioTrack(trackIndex);
                }
            }
            catch (Exception ex)
            {
                Log.Warn("OnVideoAudioTrackSelected failed", ex);
            }
        }

        private void CloseVideoFullScreen()
        {
            ++_fsVideoGen;
            _fullscreenProgressTimer.Stop();
            _fsHideTimer.Stop();
            ResetVideoFsOsds();

            // Pause the shared player and hand it straight back to embedded preview
            // at the exact paused frame (zero re-load, zero re-seek).
            var player = _activeFsVideoPlayer;
            var item = _fsPlaybackItem;
            var remoteStream = _fsOwnedVideoRemoteStream;
            var restorePath = _fsVideoPath;
            bool wasNetwork = _fsIsNetwork;
            long netLocId = _fsNetworkLocationId;
            string netShare = _fsNetworkShare;
            string netPath = _fsNetworkPath;

            _fsOwnedVideoRemoteStream = null;
            _activeFsVideoPlayer = null;
            _fsPlaybackItem = null;
            _openedFullscreenVideo = null;
            _fsVideoPlaying = false;
            _fsSubtitles?.Clear();
            _fsAudioTracks?.Clear();
            _fsSelectedSubtitleIndex = -1;
            _fsSelectedAudioIndex = -1;
            _fsIsNetwork = false;
            _fsNetworkPath = null;
            _fsVideoPath = null;
            _fsExternalSubsAttached = false;
            VideoTrackMenuControl.Close();
            VideoFullScreenPanel.Visibility = Visibility.Collapsed;

            if (player != null)
            {
                player.Pause();
                player.MediaOpened -= OnFsVideoMediaOpened;
                player.MediaEnded -= OnFsVideoMediaEnded;
                player.MediaFailed -= OnFsVideoMediaFailed;
                VideoFullScreenPlayer.SetMediaPlayer(null);
            }

            if (item != null && (!string.IsNullOrEmpty(restorePath) || (wasNetwork && !string.IsNullOrEmpty(netPath))))
            {
                string displayName = !string.IsNullOrEmpty(restorePath)
                    ? System.IO.Path.GetFileName(restorePath)
                    : System.IO.Path.GetFileName(netPath);
                if (wasNetwork && !string.IsNullOrEmpty(netPath))
                {
                    _previewNetworkLocationId = netLocId;
                    _previewNetworkShare = netShare;
                    _previewNetworkPath = netPath;
                }
                else
                {
                    _previewNetworkLocationId = 0;
                    _previewNetworkShare = null;
                    _previewNetworkPath = null;
                }
                ShowPreviewMediaPanelForHandoff(displayName);
                MediaPreview.AttachVideoFromFullscreenHandoff(
                    item, restorePath,
                    wasNetwork ? netShare : null,
                    wasNetwork ? netPath : null,
                    remoteStream,
                    isPlaying: false);
                Log.Info("CloseVideoFullScreen: paused and handed back to embedded preview cleanly");
            }
            else
            {
                try { remoteStream?.Dispose(); } catch { }
                MediaPreview.ReclaimSharedVideoPlayer();
                Log.Info("CloseVideoFullScreen: stopped and reclaimed shared video player");
            }

            _isMediaPlayerActive = MediaPreview.IsPlayerActive;
            UpdateMediaPlayerFocusUI();
            UpdateDisplayRequest();
            UpdateBgmDucking();
            UiTransitions.ReturnFromFullscreen(ColumnsGrid, PreviewMediaPanel);
        }

        private void ShowPreviewMediaPanelForHandoff(string displayName)
        {
            _coverArtCts?.Cancel();
            _mediaLoadTimer.Stop();
            _pendingMediaPath = null;
            _previewPanelsHidden = false;

            PreviewList.Visibility = Visibility.Collapsed;
            PreviewTextScroll.Visibility = Visibility.Collapsed;
            PreviewCodeView.Visibility = Visibility.Collapsed;
            PreviewImagePanel.Visibility = Visibility.Collapsed;
            PreviewRomPanel.Visibility = Visibility.Collapsed;
            PreviewErrorPanel.Visibility = Visibility.Collapsed;
            PreviewUnsupportedPanel.Visibility = Visibility.Collapsed;
            PreviewUnsupportedComment.Visibility = Visibility.Collapsed;
            PreviewUnsupportedHint.Visibility = Visibility.Collapsed;
            PreviewArchiveMediaPanel.Visibility = Visibility.Collapsed;
            FavoritesGuidePanel.Visibility = Visibility.Collapsed;
            NetworkGuidePanel.Visibility = Visibility.Collapsed;

            PreviewMediaPanel.Visibility = Visibility.Visible;
            if (!string.IsNullOrEmpty(displayName))
                PreviewHeader.Text = displayName;
        }

        /// <summary>
        /// X button in fullscreen video: zero-gap live handoff of the shared MediaPlayer
        /// directly back to the embedded preview WITHOUT pausing, stopping, or seeking.
        /// </summary>
        private void ReturnVideoFullscreenToEmbedded()
        {
            if (VideoFullScreenPanel.Visibility != Visibility.Visible) return;

            ++_fsVideoGen;
            var player = _activeFsVideoPlayer;
            var item = _fsPlaybackItem;
            var remoteStream = _fsOwnedVideoRemoteStream;
            var restorePath = _fsVideoPath;
            bool wasPlaying = _fsVideoPlaying;
            bool wasNetwork = _fsIsNetwork;
            long netLocId = _fsNetworkLocationId;
            string netShare = _fsNetworkShare;
            string netPath = _fsNetworkPath;

            Log.Info("ReturnVideoFullscreenToEmbedded: zero-gap live handoff (playing={Playing} net={Net})",
                wasPlaying, wasNetwork);

            _fullscreenProgressTimer.Stop();
            _fsHideTimer.Stop();
            ResetVideoFsOsds();

            _fsOwnedVideoRemoteStream = null;
            _activeFsVideoPlayer = null;
            _fsPlaybackItem = null;
            _openedFullscreenVideo = null;
            _fsVideoPlaying = false;
            _fsSubtitles?.Clear();
            _fsAudioTracks?.Clear();
            _fsSelectedSubtitleIndex = -1;
            _fsSelectedAudioIndex = -1;
            _fsIsNetwork = false;
            _fsNetworkPath = null;
            _fsVideoPath = null;
            _fsExternalSubsAttached = false;
            VideoTrackMenuControl.Close();
            VideoFullScreenPanel.Visibility = Visibility.Collapsed;

            if (player != null)
            {
                player.MediaOpened -= OnFsVideoMediaOpened;
                player.MediaEnded -= OnFsVideoMediaEnded;
                player.MediaFailed -= OnFsVideoMediaFailed;
                VideoFullScreenPlayer.SetMediaPlayer(null);
            }

            if (item != null && (!string.IsNullOrEmpty(restorePath) || (wasNetwork && !string.IsNullOrEmpty(netPath))))
            {
                string displayName = !string.IsNullOrEmpty(restorePath)
                    ? System.IO.Path.GetFileName(restorePath)
                    : System.IO.Path.GetFileName(netPath);
                if (wasNetwork && !string.IsNullOrEmpty(netPath))
                {
                    _previewNetworkLocationId = netLocId;
                    _previewNetworkShare = netShare;
                    _previewNetworkPath = netPath;
                }
                else
                {
                    _previewNetworkLocationId = 0;
                    _previewNetworkShare = null;
                    _previewNetworkPath = null;
                }
                ShowPreviewMediaPanelForHandoff(displayName);
                MediaPreview.AttachVideoFromFullscreenHandoff(
                    item, restorePath,
                    wasNetwork ? netShare : null,
                    wasNetwork ? netPath : null,
                    remoteStream,
                    isPlaying: wasPlaying);
            }
            else
            {
                try { remoteStream?.Dispose(); } catch { }
                MediaPreview.ReclaimSharedVideoPlayer();
            }

            _isMediaPlayerActive = MediaPreview.IsPlayerActive;
            UpdateMediaPlayerFocusUI();
            UpdateDisplayRequest();
            UpdateBgmDucking();
            UiTransitions.ReturnFromFullscreen(ColumnsGrid, PreviewMediaPanel);
        }

        private async System.Threading.Tasks.Task HandleEditAsync(FileEntry entry)
        {
            if (entry == null)
            {
                Log.Warn("HandleEditAsync: null entry");
                return;
            }
            if (!entry.IsPortal && string.IsNullOrEmpty(entry.FullPath))
            {
                Log.Warn("HandleEditAsync: null/empty entry");
                return;
            }
            if (entry.IsPortal && string.IsNullOrEmpty(entry.PortalPackageFullName))
            {
                Log.Warn("HandleEditAsync: portal entry missing package full name");
                return;
            }
            Log.Info("HandleEditAsync: opening {Path} (ext={Ext})", entry.Name, System.IO.Path.GetExtension(entry.FullPath ?? entry.Name));

            if (entry.IsPortal)
            {
                // Cache the portal file first, then edit the cached copy. Save uploads back.
                OpProgressDialog.Show("Downloading for edit", entry.Name, "");
                string cachePath = await PortalCache.EnsureAsync(
                    XFiles.FileSystem.PortalBrowser.ToPortalEntry(entry), null);
                OpProgressDialog.Close();
                if (cachePath == null)
                {
                    Log.Warn("HandleEditAsync: portal download to cache failed for {Name}", entry.Name);
                    _ = AlertDialogControl.ShowAsync($"Failed to download \"{entry.Name}\".\n\nSee Log for details.", AlertType.Error);
                    return;
                }
                TextEditorOverlayControl.Show(cachePath, XFiles.FileSystem.PortalBrowser.ToPortalEntry(entry));
                return;
            }

            TextEditorOverlayControl.Show(entry.FullPath);
            Log.Dbg("HandleEditAsync: Show() returned, overlay visible={Vis}", TextEditorOverlayControl.IsOpen);
            await System.Threading.Tasks.Task.CompletedTask;
        }

        /// <summary>
        /// Opens a remote network text file in the editor from a temp cache copy;
        /// saving uploads the result back over SMB.
        /// </summary>
        private async System.Threading.Tasks.Task HandleNetworkTextEditAsync(FileEntry entry)
        {
            var current = _navigator.Current;
            if (current == null) return;
            string share = current.NetworkShareName ?? entry.NetworkShareName;
            string path = entry.NetworkPath;
            if (share == null || string.IsNullOrEmpty(path))
            {
                Log.Warn("HandleNetworkTextEdit: no share/path for {Name}", entry.Name);
                return;
            }

            long locationId = current.NetworkLocationId;
            OpProgressDialog.Show("Downloading for edit", entry.Name, "");
            string cachePath = await CacheRemoteFileAsync(locationId, share, path, entry.Name);
            OpProgressDialog.Close();
            if (cachePath == null)
            {
                Log.Warn("HandleNetworkTextEdit: cache download failed for {Name}", entry.Name);
                _ = AlertDialogControl.ShowAsync($"Failed to download \"{entry.Name}\".\n\nSee Log for details.", AlertType.Error);
                return;
            }

            TextEditorOverlayControl.NetworkUploadBack = (id, sh, np, local) =>
                _navigator.WriteNetworkFileAsync(id, sh, np, local);
            TextEditorOverlayControl.ShowNetwork(cachePath, locationId, share, path);
        }

        private async System.Threading.Tasks.Task HandleShareAsync(FileEntry entry)
        {
            if (entry == null || string.IsNullOrEmpty(entry.FullPath))
            {
                Log.Warn("HandleShareAsync: null/empty entry");
                return;
            }
            Log.Info("HandleShareAsync: {File}", entry.FullPath);

            bool confirmed = await AlertDialogControl.ShowConfirmAsync(
                $"This file will be uploaded to gofile.io and remain available for a few days.\n\n" +
                $"Share \"{entry.Name}\"?");
            if (!confirmed)
            {
                Log.Verb("HandleShareAsync: user cancelled confirmation");
                return;
            }

            var cts = new System.Threading.CancellationTokenSource();

            OpProgressDialog.Show("Sharing", entry.Name, "");

            try
            {
                string url = await XFiles.Services.FileShareService.ShareAsync(
                    entry.FullPath,
                    statusText =>
                    {
                        _ = Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Normal, () =>
                        {
                            if (OpProgressDialog.IsOpen)
                            {
                                OpProgressDialog.UpdateProgress(new FileOperations.OperationProgress
                                {
                                    FileName = statusText,
                                    PercentComplete = -1
                                });
                            }
                        });
                    },
                    (bytesUploaded, totalBytes) =>
                    {
                        _ = Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Normal, () =>
                        {
                            if (OpProgressDialog.IsOpen)
                            {
                                OpProgressDialog.UpdateProgress(new FileOperations.OperationProgress
                                {
                                    FileName = $"Uploading {Formatting.FormatBytes(bytesUploaded)} / {Formatting.FormatBytes(totalBytes)}",
                                    PercentComplete = totalBytes > 0 ? (double)bytesUploaded / totalBytes * 100 : -1,
                                    BytesCopied = bytesUploaded,
                                    TotalBytes = totalBytes
                                });
                            }
                        });
                    },
                    cts.Token);

                OpProgressDialog.Complete();
                await System.Threading.Tasks.Task.Delay(400);
                OpProgressDialog.Close();

                if (!string.IsNullOrEmpty(url))
                {
                    ShareDialogControl.Show(url, "File Shared");
                }
                else
                {
                    Log.Warn("HandleShareAsync: upload returned null URL");
                    _ = AlertDialogControl.ShowAsync("Share failed: upload returned no URL.", AlertType.Error);
                }
            }
            catch (Exception ex)
            {
                Log.Warn("HandleShareAsync: exception: {Error}", ex.Message);
                OpProgressDialog.Close();
                _ = AlertDialogControl.ShowAsync($"Share failed: {ex.Message}", AlertType.Error);
            }
        }

        private void OnFullscreenProgressTick(object sender, object e)
        {
            _ = Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Low, _fullscreenProgressHandler);
        }

        private void OnVideoFullScreenTapped(object sender, TappedRoutedEventArgs e)
        {
            if (FSControlsBar.Opacity > 0)
                CloseVideoFullScreen();
            else
                ShowFsControls();
        }

        private Storyboard _fsControlsStoryboard;

        private void ShowFsControls()
        {
            if (FSControlsBar.Opacity < 0.99 || FSLegendText.Opacity < 0.99)
            {
                double barOp = FSControlsBar.Opacity;
                double legOp = FSLegendText.Opacity;
                _fsControlsStoryboard?.Stop();
                FSControlsBar.Opacity = barOp;
                FSLegendText.Opacity = legOp;

                var sb = new Storyboard();
                var dur = new Duration(TimeSpan.FromMilliseconds(220));
                var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

                var animBar = new DoubleAnimation { From = barOp, To = 1.0, Duration = dur, EasingFunction = ease };
                Storyboard.SetTarget(animBar, FSControlsBar);
                Storyboard.SetTargetProperty(animBar, "Opacity");
                sb.Children.Add(animBar);

                var animLeg = new DoubleAnimation { From = legOp, To = 1.0, Duration = dur, EasingFunction = ease };
                Storyboard.SetTarget(animLeg, FSLegendText);
                Storyboard.SetTargetProperty(animLeg, "Opacity");
                sb.Children.Add(animLeg);

                _fsControlsStoryboard = sb;
                sb.Begin();
            }
            _fsHideTimer.Stop();
            _fsHideTimer.Start();
        }

        private void HideFsControls()
        {
            _fsControlsStoryboard?.Stop();
            var sb = new Storyboard();
            var dur = new Duration(TimeSpan.FromMilliseconds(350));
            var ease = new CubicEase { EasingMode = EasingMode.EaseIn };

            var animBar = new DoubleAnimation { To = 0.0, Duration = dur, EasingFunction = ease };
            Storyboard.SetTarget(animBar, FSControlsBar);
            Storyboard.SetTargetProperty(animBar, "Opacity");
            sb.Children.Add(animBar);

            var animLeg = new DoubleAnimation { To = 0.0, Duration = dur, EasingFunction = ease };
            Storyboard.SetTarget(animLeg, FSLegendText);
            Storyboard.SetTargetProperty(animLeg, "Opacity");
            sb.Children.Add(animLeg);

            _fsControlsStoryboard = sb;
            sb.Begin();
        }

        private int _fsOsdGen;
        private Storyboard _fsOsdStoryboard;
        private bool _fsOsdVisible;

        private void ShowFsOsd(string text, string iconSource = null, double hideDelayMs = 1500)
        {
            _fsOsdGen++;
            FsOsdText.Text = text;
            if (iconSource != null)
            {
                FsOsdIcon.Source = GetCachedOsdIcon(iconSource);
                FsOsdIcon.Visibility = Visibility.Visible;
            }
            else
            {
                FsOsdIcon.Visibility = Visibility.Collapsed;
            }

            if (!_fsOsdVisible)
            {
                _fsOsdVisible = true;
                _fsOsdStoryboard?.Stop();
                FsOsdBorder.Visibility = Visibility.Visible;
                FsOsdBorder.Opacity = 0;
                UiTransitions.OsdPop(FsOsdBorder);
                var fadeIn = new Storyboard();
                var dur = new Duration(TimeSpan.FromMilliseconds(140));
                var anim = new DoubleAnimation { From = 0.0, To = 1.0, Duration = dur, EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };
                Storyboard.SetTarget(anim, FsOsdBorder);
                Storyboard.SetTargetProperty(anim, "Opacity");
                fadeIn.Children.Add(anim);
                _fsOsdStoryboard = fadeIn;
                fadeIn.Begin();
            }
            else if (FsOsdBorder.Opacity < 0.99)
            {
                // Was mid fade-out — smoothly return to full opacity without blinking.
                double currentOpacity = FsOsdBorder.Opacity;
                _fsOsdStoryboard?.Stop();
                FsOsdBorder.Opacity = currentOpacity;
                var fadeIn = new Storyboard();
                var anim = new DoubleAnimation { From = currentOpacity, To = 1.0, Duration = new Duration(TimeSpan.FromMilliseconds(100)) };
                Storyboard.SetTarget(anim, FsOsdBorder);
                Storyboard.SetTargetProperty(anim, "Opacity");
                fadeIn.Children.Add(anim);
                _fsOsdStoryboard = fadeIn;
                fadeIn.Begin();
            }

            _fsOsdHideTimer.Stop();
            _fsOsdHideTimer.Interval = TimeSpan.FromMilliseconds(hideDelayMs);
            _fsOsdHideTimer.Tick -= OnFsOsdHideTick;
            _fsOsdHideTimer.Tick += OnFsOsdHideTick;
            _fsOsdHideTimer.Start();
        }

        private void HideFsOsd()
        {
            int gen = _fsOsdGen;
            double currentOpacity = FsOsdBorder.Opacity;
            _fsOsdStoryboard?.Stop();
            FsOsdBorder.Opacity = currentOpacity;
            var fadeOut = new Storyboard();
            var dur = new Duration(TimeSpan.FromMilliseconds(260));
            var anim = new DoubleAnimation { From = currentOpacity, To = 0.0, Duration = dur, EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn } };
            Storyboard.SetTarget(anim, FsOsdBorder);
            Storyboard.SetTargetProperty(anim, "Opacity");
            fadeOut.Children.Add(anim);
            fadeOut.Completed += (s, e) =>
            {
                if (_fsOsdGen == gen)
                {
                    _fsOsdVisible = false;
                    FsOsdBorder.Opacity = 0;
                    FsOsdBorder.Visibility = Visibility.Collapsed;
                }
            };
            _fsOsdStoryboard = fadeOut;
            fadeOut.Begin();
        }

        private void ResetVideoFsOsds()
        {
            _fsOsdGen++;
            _fsOsdVisible = false;
            _fsOsdHideTimer.Stop();
            _fsOsdStoryboard?.Stop();
            _fsControlsStoryboard?.Stop();
            FsOsdBorder.Opacity = 0;
            FsOsdBorder.Visibility = Visibility.Collapsed;
        }

        private void OnFsOsdHideTick(object sender, object e)
        {
            _fsOsdHideTimer.Stop();
            HideFsOsd();
        }

        private int _fsAudioOsdGen;
        private Storyboard _fsAudioOsdStoryboard;
        private bool _fsAudioOsdVisible;
        private DispatcherTimer _fsAudioOsdHideTimer = new DispatcherTimer();

        private void ShowAudioOsd(string text, string iconSource = null, double hideDelayMs = 1500)
        {
            _fsAudioOsdGen++;
            FsAudioOsdText.Text = text;
            if (iconSource != null)
            {
                FsAudioOsdIcon.Source = GetCachedOsdIcon(iconSource);
                FsAudioOsdIcon.Visibility = Visibility.Visible;
            }
            else
            {
                FsAudioOsdIcon.Visibility = Visibility.Collapsed;
            }

            if (!_fsAudioOsdVisible)
            {
                _fsAudioOsdVisible = true;
                _fsAudioOsdStoryboard?.Stop();
                FsAudioOsdBorder.Visibility = Visibility.Visible;
                FsAudioOsdBorder.Opacity = 0;
                UiTransitions.OsdPop(FsAudioOsdBorder);
                var fadeIn = new Storyboard();
                var dur = new Duration(TimeSpan.FromMilliseconds(140));
                var anim = new DoubleAnimation { From = 0.0, To = 1.0, Duration = dur, EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };
                Storyboard.SetTarget(anim, FsAudioOsdBorder);
                Storyboard.SetTargetProperty(anim, "Opacity");
                fadeIn.Children.Add(anim);
                _fsAudioOsdStoryboard = fadeIn;
                fadeIn.Begin();
            }
            else if (FsAudioOsdBorder.Opacity < 0.99)
            {
                double currentOpacity = FsAudioOsdBorder.Opacity;
                _fsAudioOsdStoryboard?.Stop();
                FsAudioOsdBorder.Opacity = currentOpacity;
                var fadeIn = new Storyboard();
                var anim = new DoubleAnimation { From = currentOpacity, To = 1.0, Duration = new Duration(TimeSpan.FromMilliseconds(100)) };
                Storyboard.SetTarget(anim, FsAudioOsdBorder);
                Storyboard.SetTargetProperty(anim, "Opacity");
                fadeIn.Children.Add(anim);
                _fsAudioOsdStoryboard = fadeIn;
                fadeIn.Begin();
            }

            _fsAudioOsdHideTimer.Stop();
            _fsAudioOsdHideTimer.Interval = TimeSpan.FromMilliseconds(hideDelayMs);
            _fsAudioOsdHideTimer.Tick -= OnFsAudioOsdHideTick;
            _fsAudioOsdHideTimer.Tick += OnFsAudioOsdHideTick;
            _fsAudioOsdHideTimer.Start();
        }

        private void HideAudioOsd()
        {
            int gen = _fsAudioOsdGen;
            double currentOpacity = FsAudioOsdBorder.Opacity;
            _fsAudioOsdStoryboard?.Stop();
            FsAudioOsdBorder.Opacity = currentOpacity;
            var fadeOut = new Storyboard();
            var dur = new Duration(TimeSpan.FromMilliseconds(260));
            var anim = new DoubleAnimation { From = currentOpacity, To = 0.0, Duration = dur, EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn } };
            Storyboard.SetTarget(anim, FsAudioOsdBorder);
            Storyboard.SetTargetProperty(anim, "Opacity");
            fadeOut.Children.Add(anim);
            fadeOut.Completed += (s, e) =>
            {
                if (_fsAudioOsdGen == gen)
                {
                    _fsAudioOsdVisible = false;
                    FsAudioOsdBorder.Opacity = 0;
                    FsAudioOsdBorder.Visibility = Visibility.Collapsed;
                }
            };
            _fsAudioOsdStoryboard = fadeOut;
            fadeOut.Begin();
        }

        private void OnFsAudioOsdHideTick(object sender, object e)
        {
            _fsAudioOsdHideTimer.Stop();
            HideAudioOsd();
        }

        private int _fsTrackInfoGen;
        private Storyboard _fsTrackInfoStoryboard;
        private DispatcherTimer _fsTrackInfoHideTimer = new DispatcherTimer();

        private void ShowTrackInfoOsd(string title, string artist, string album, double hideDelayMs = 3000)
        {
            FsTrackInfoTitle.Text = title ?? "";
            FsTrackInfoTitle.Visibility = string.IsNullOrEmpty(title) ? Visibility.Collapsed : Visibility.Visible;
            FsTrackInfoArtist.Text = artist ?? "";
            FsTrackInfoArtist.Visibility = string.IsNullOrEmpty(artist) ? Visibility.Collapsed : Visibility.Visible;
            FsTrackInfoAlbum.Text = album ?? "";
            FsTrackInfoAlbum.Visibility = string.IsNullOrEmpty(album) ? Visibility.Collapsed : Visibility.Visible;

            if (string.IsNullOrEmpty(title) && string.IsNullOrEmpty(artist))
                return;

            _fsTrackInfoGen++;
            _fsTrackInfoStoryboard?.Stop();
            FsTrackInfoBorder.Visibility = Visibility.Visible;
            UiTransitions.OsdPop(FsTrackInfoBorder);
            var fadeIn = new Storyboard();
            var dur = new Duration(TimeSpan.FromMilliseconds(180));
            var anim = new DoubleAnimation { To = 1.0, Duration = dur, EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };
            Storyboard.SetTarget(anim, FsTrackInfoBorder);
            Storyboard.SetTargetProperty(anim, "Opacity");
            fadeIn.Children.Add(anim);
            _fsTrackInfoStoryboard = fadeIn;
            fadeIn.Begin();

            _fsTrackInfoHideTimer.Stop();
            _fsTrackInfoHideTimer.Interval = TimeSpan.FromMilliseconds(hideDelayMs);
            _fsTrackInfoHideTimer.Tick -= OnFsTrackInfoHideTick;
            _fsTrackInfoHideTimer.Tick += OnFsTrackInfoHideTick;
            _fsTrackInfoHideTimer.Start();
        }

        private void HideTrackInfoOsd()
        {
            int gen = _fsTrackInfoGen;
            _fsTrackInfoStoryboard?.Stop();
            var fadeOut = new Storyboard();
            var dur = new Duration(TimeSpan.FromMilliseconds(320));
            var anim = new DoubleAnimation { To = 0.0, Duration = dur, EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn } };
            Storyboard.SetTarget(anim, FsTrackInfoBorder);
            Storyboard.SetTargetProperty(anim, "Opacity");
            fadeOut.Children.Add(anim);
            fadeOut.Completed += (s, e) => { if (_fsTrackInfoGen == gen) FsTrackInfoBorder.Visibility = Visibility.Collapsed; };
            _fsTrackInfoStoryboard = fadeOut;
            fadeOut.Begin();
        }

        private void ResetAudioFsOsds()
        {
            _fsAudioOsdGen++;
            _fsAudioOsdVisible = false;
            _fsAudioOsdHideTimer.Stop();
            _fsAudioOsdStoryboard?.Stop();
            FsAudioOsdBorder.Opacity = 0;
            FsAudioOsdBorder.Visibility = Visibility.Collapsed;

            _fsTrackInfoGen++;
            _fsTrackInfoHideTimer.Stop();
            _fsTrackInfoStoryboard?.Stop();
            FsTrackInfoBorder.Opacity = 0;
            FsTrackInfoBorder.Visibility = Visibility.Collapsed;

            _fsModeOsdGen++;
            _fsModeOsdTimer?.Stop();
            _fsModeOsdStoryboard?.Stop();
            FsModeBorder.Opacity = 0;
            FsModeBorder.Visibility = Visibility.Collapsed;
        }

        private void OnFsTrackInfoHideTick(object sender, object e)
        {
            _fsTrackInfoHideTimer.Stop();
            HideTrackInfoOsd();
        }

        private static readonly string[] _fsPickerCategories = new[]
        {
            "All",
            "Scenes",
            "Spectrum",
            "Retro & VU",
            "3D & Terrain",
            "Particles"
        };

        private static readonly (AudioFullscreenMode Mode, string Label, string Category, string Subtitle)[] _fsModeCatalog = new[]
        {
            (AudioFullscreenMode.Default, "Default (Album Art)", "Retro & VU", "Album cover, track metadata and VU meter"),

            // Scenes (wallpaper-inspired worlds & atmospheric views)
            (AudioFullscreenMode.NeonHarbor, "Neon Harbor", "Scenes", "Cyberpunk harbor parallax with building-light VU bars"),
            (AudioFullscreenMode.NightCity, "Night City", "Scenes", "Starry skyline silhouette, moon and river reflections"),
            (AudioFullscreenMode.CrystalCave, "Crystal Cave", "Scenes", "HD color-cycling crystal grotto and mirrored lake"),
            (AudioFullscreenMode.BokehDusk, "Bokeh Dusk", "Scenes", "Twilight hills and layered optical bokeh discs"),
            (AudioFullscreenMode.FireflyBokeh, "Firefly Bokeh", "Scenes", "Dusk meadow, aurora curtain and glowing firefly trails"),
            (AudioFullscreenMode.LightTrails, "Light Trails", "Scenes", "Twisting 3D silk light ribbons with long-exposure trails"),

            // Spectrum & Waveforms
            (AudioFullscreenMode.RadialSpectrum, "Radial Spectrum", "Spectrum", "26 radial frequency bars with peak hold and glow"),
            (AudioFullscreenMode.CircularRadialSpectrum, "Circular Radial Spectrum", "Spectrum", "Closed ring spectrum pulsing outward to the beat"),
            (AudioFullscreenMode.SpiralSpectrum, "Spiral Spectrum", "Spectrum", "Rotating logarithmic spiral driven by FFT magnitudes"),
            (AudioFullscreenMode.IsometricEqualizer, "Isometric Equalizer", "Spectrum", "3D isometric bar grid reacting across frequencies"),
            (AudioFullscreenMode.InvertedBars, "Inverted Bars", "Spectrum", "Mirrored vertical spectrum bars anchored from center"),
            (AudioFullscreenMode.NeonGlare, "Neon Glare", "Spectrum", "High-contrast neon equalizer bars with bloom"),
            (AudioFullscreenMode.Waveform, "Waveform", "Spectrum", "Mirrored PCM waveform line with subtle ghost trails"),

            // Retro & VU Meters
            (AudioFullscreenMode.ClassicVUMeter, "Classic VU Meter", "Retro & VU", "Green/yellow/red LED stereo meter with peak bars"),
            (AudioFullscreenMode.AnalogVUMeter, "Analog VU Meter", "Retro & VU", "Warm backlit vintage analog needle VU gauges"),
            (AudioFullscreenMode.SynthwaveVuMeter, "Synthwave VU Meter", "Retro & VU", "Outrun sunset sun and neon grid VU spectrum"),
            (AudioFullscreenMode.RetroOscilloscope, "Retro Oscilloscope", "Retro & VU", "CRT green phosphor trace with grid and glow"),
            (AudioFullscreenMode.Xbox360Boot, "Xbox 360 Boot", "Retro & VU", "Morphing green kinetic ribbon inspired by 360 boot"),
            (AudioFullscreenMode.ThreeDO, "3DO Interactive Music Player", "Retro & VU", "Classic 3DO geometric wireframe bars and planes"),
            (AudioFullscreenMode.ThreeDOClassic, "3DO Classic Runway", "Retro & VU", "1993 3DO waving carpet of purple/yellow/red 3D logo shapes"),

            // 3D & Terrain
            (AudioFullscreenMode.VoxelCanyon, "Voxel Canyon", "3D & Terrain", "Raycasted terraced canyon flyover with glowing strata & horizon VU"),
            (AudioFullscreenMode.VoxelArchipelago, "Voxel Archipelago", "3D & Terrain", "Orbiting 3D floating voxel island diorama & crystal citadel VU"),
            (AudioFullscreenMode.LowPolyPeaks, "Low-Poly Peaks", "3D & Terrain", "Faceted flat-shaded 3D mountain range with twilight aurora VU"),
            (AudioFullscreenMode.ComancheTerrain, "Comanche Terrain", "3D & Terrain", "Voxel-space flyover across sunset mountain ridges"),
            (AudioFullscreenMode.TerrainGenerator, "Terrain Generator", "3D & Terrain", "Demoscene heightfield sculpted by FFT magnitudes"),
            (AudioFullscreenMode.ThreeDWave, "3D Wave", "3D & Terrain", "Perspective 3D audio height-field wave mesh"),
            (AudioFullscreenMode.VoxelMatrix, "Voxel Matrix", "3D & Terrain", "Depth-sorted 3D voxel cube field pulsing to bass"),
            (AudioFullscreenMode.MirrorTunnel, "Mirror Tunnel", "3D & Terrain", "Infinite 4-way mirrored audio-reactive tunnel"),
            (AudioFullscreenMode.RealTunnel, "RealPlayer Tunnel", "3D & Terrain", "Classic 90s curving cylindrical wormhole tunnel with travelling beat rings"),

            // Particles & Abstract Glow
            (AudioFullscreenMode.Starfield, "Starfield", "Particles", "Warp-speed starfield pulsing and surging on beats"),
            (AudioFullscreenMode.Plasma, "Plasma", "Particles", "Interfering HSL plasma waves shifting with energy"),
            (AudioFullscreenMode.FireParticles, "Fire Particles", "Particles", "2D heatmap ember physics with beat explosions"),
            (AudioFullscreenMode.InfernoCore, "Inferno Core", "Particles", "Blazing beat-driven solar core and plasma flares"),
            (AudioFullscreenMode.ParticleBurst, "Particle Burst", "Particles", "Explosive radial particle bursts triggered on beats"),
            (AudioFullscreenMode.RipplePulse, "Ripple Pulse", "Particles", "Concentric harmonic ripples radiating from center"),
            (AudioFullscreenMode.FeedbackTrail, "Feedback Trail", "Particles", "Heavy optical feedback light-painting trails"),
            (AudioFullscreenMode.GeissFluid, "Geiss Fluid", "Particles", "Classic Geiss-style swirling liquid feedback"),
            (AudioFullscreenMode.Kaleidoscope, "Kaleidoscope", "Particles", "Symmetrical mirrored geometric light patterns"),
            (AudioFullscreenMode.Lissajous, "Lissajous", "Particles", "Harmonic Lissajous curves driven by frequency bands"),
            (AudioFullscreenMode.OrbitingCircles, "Orbiting Circles", "Particles", "Layered orbital rings scaled by band energy"),
            (AudioFullscreenMode.WaveformTunnel, "Waveform Tunnel", "Particles", "Audio waveform projected down an infinite tunnel")
        };

        private static readonly (AudioFullscreenMode Mode, string Label)[] _fsModeOrder = new[]
        {
            (AudioFullscreenMode.Default, "Default"),
            (AudioFullscreenMode.RadialSpectrum, "Radial Spectrum"),
            (AudioFullscreenMode.Waveform, "Waveform"),
            (AudioFullscreenMode.Plasma, "Plasma"),
            (AudioFullscreenMode.Starfield, "Starfield"),
            (AudioFullscreenMode.SpiralSpectrum, "Spiral Spectrum"),
            (AudioFullscreenMode.MirrorTunnel, "Mirror Tunnel"),
            (AudioFullscreenMode.FireParticles, "Fire Particles"),
            (AudioFullscreenMode.Lissajous, "Lissajous"),
            (AudioFullscreenMode.TerrainGenerator, "Terrain Generator"),
            (AudioFullscreenMode.OrbitingCircles, "Orbiting Circles"),
            (AudioFullscreenMode.IsometricEqualizer, "Isometric Equalizer"),
            (AudioFullscreenMode.NeonGlare, "Neon Glare"),
            (AudioFullscreenMode.Kaleidoscope, "Kaleidoscope"),
            (AudioFullscreenMode.ParticleBurst, "Particle Burst"),
            (AudioFullscreenMode.RipplePulse, "Ripple Pulse"),
            (AudioFullscreenMode.FeedbackTrail, "Feedback Trail"),
            (AudioFullscreenMode.VoxelMatrix, "Voxel Matrix"),
            (AudioFullscreenMode.AnalogVUMeter, "Analog VU Meter"),
            (AudioFullscreenMode.CircularRadialSpectrum, "Circular Radial Spectrum"),
            (AudioFullscreenMode.RetroOscilloscope, "Retro Oscilloscope"),
            (AudioFullscreenMode.InfernoCore, "Inferno Core"),
            (AudioFullscreenMode.WaveformTunnel, "Waveform Tunnel"),
            (AudioFullscreenMode.GeissFluid, "Geiss Fluid"),
            (AudioFullscreenMode.Xbox360Boot, "Xbox 360 Boot"),
            (AudioFullscreenMode.InvertedBars, "Inverted Bars"),
            (AudioFullscreenMode.ThreeDO, "3DO Interactive Music Player"),
            (AudioFullscreenMode.ThreeDWave, "3D Wave"),
            (AudioFullscreenMode.ComancheTerrain, "Comanche Terrain"),
            (AudioFullscreenMode.SynthwaveVuMeter, "Synthwave VU Meter"),
            (AudioFullscreenMode.ClassicVUMeter, "Classic VU Meter"),
            (AudioFullscreenMode.NightCity, "Night City"),
            (AudioFullscreenMode.NeonHarbor, "Neon Harbor"),
            (AudioFullscreenMode.BokehDusk, "Bokeh Dusk"),
            (AudioFullscreenMode.FireflyBokeh, "Firefly Bokeh"),
            (AudioFullscreenMode.LightTrails, "Light Trails"),
            (AudioFullscreenMode.CrystalCave, "Crystal Cave"),
            (AudioFullscreenMode.VoxelCanyon, "Voxel Canyon"),
            (AudioFullscreenMode.VoxelArchipelago, "Voxel Archipelago"),
            (AudioFullscreenMode.LowPolyPeaks, "Low-Poly Peaks"),
            (AudioFullscreenMode.ThreeDOClassic, "3DO Classic Runway"),
            (AudioFullscreenMode.RealTunnel, "RealPlayer Tunnel")
        };

        private DispatcherTimer _fsModeOsdTimer;

        public void CycleAudioVisualizer()
        {
            int count = Enum.GetValues(typeof(AudioFullscreenMode)).Length;
            int next = (int)_fsVisualizerMode;
            for (int i = 0; i < count; i++)
            {
                next = (next + 1) % count;
                var candidate = (AudioFullscreenMode)next;
                if (candidate == AudioFullscreenMode.Default || VisualizerRegistry.Resolve(candidate) != null)
                {
                    _fsVisualizerMode = candidate;
                    _ = Settings.XFilesSettings.SetLastVisualizerAsync(_fsVisualizerMode.ToString());
                    ApplyAudioVisualizerMode();
                    var modeEntry = _fsModeOrder.FirstOrDefault(m => m.Mode == candidate);
                    ShowModeOsd(modeEntry.Label ?? candidate.ToString());
                    FsTrackInfoBorder.Visibility = Visibility.Collapsed;
                    _fsTrackInfoHideTimer.Stop();
                    return;
                }
            }
        }

        private void ApplyAudioVisualizerMode()
        {
            bool showDefault = _fsVisualizerMode == AudioFullscreenMode.Default;
            FsAlbumArtBorder.Visibility = showDefault && _fsHasAlbumArt
                ? Visibility.Visible : Visibility.Collapsed;
            FsDefaultArtPanel.Visibility = showDefault && !_fsHasAlbumArt
                ? Visibility.Visible : Visibility.Collapsed;
            FsTitleText.Visibility = showDefault ? Visibility.Visible : Visibility.Collapsed;
            FsArtistText.Visibility = showDefault && !string.IsNullOrEmpty(FsArtistText.Text) ? Visibility.Visible : Visibility.Collapsed;
            FsAlbumText.Visibility = showDefault && !string.IsNullOrEmpty(FsAlbumText.Text) ? Visibility.Visible : Visibility.Collapsed;
            FsVuMeter.Visibility = showDefault ? Visibility.Visible : Visibility.Collapsed;

            if (showDefault)
            {
                Log.Dbg("ApplyAudioVisualizerMode: DEFAULT (album art + VU)");
                AudioLevelService.Instance.QuantumSkipN = 1;
                FsVisualizerCanvas.Deactivate();
                FsVisualizerCanvas.DetachService();
                FsVisualizerCanvas.Visibility = Visibility.Collapsed;
#if AUDIO_ANALYSIS
                FsVuMeter.AttachService(AudioLevelService.Instance);
                FsVuMeter.EnsureInitialized();
#endif
            }
            else
            {
                var viz = VisualizerRegistry.Resolve(_fsVisualizerMode);
                Log.Info("ApplyAudioVisualizerMode: mode={Mode} viz={Viz}",
                    _fsVisualizerMode, viz?.GetType().Name ?? "null");
                if (viz != null)
                {
                    AudioLevelService.Instance.QuantumSkipN = 1;
                    FsVisualizerCanvas.AttachService(AudioLevelService.Instance);
                    FsVisualizerCanvas.Activate(viz);
                    FsVisualizerCanvas.Visibility = Visibility.Visible;
                }
            }
        }

        public void OnSelectVisualizerMenu()
        {
            if (!_isAudioFullscreen)
            {
                Log.Dbg("OnSelectVisualizerMenu: ignoring — picker only available in audio fullscreen");
                return;
            }
            Log.Info("OnSelectVisualizerMenu: opening categorized picker");
            _ = Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Normal, () =>
            {
                if (_fsPickerVisible)
                {
                    CloseFsPicker();
                    return;
                }

                // Default to the category containing the currently active visualizer (or All)
                var currentEntry = _fsModeCatalog.FirstOrDefault(m => m.Mode == _fsVisualizerMode);
                int catIdx = 0;
                if (_fsVisualizerMode != AudioFullscreenMode.Default && !string.IsNullOrEmpty(currentEntry.Category))
                {
                    int found = Array.IndexOf(_fsPickerCategories, currentEntry.Category);
                    if (found >= 0) catIdx = found;
                }

                _fsPickerCategoryIndex = catIdx;
                FsPickerCurrentLabel.Text = "Current: " + (currentEntry.Label ?? _fsVisualizerMode.ToString());
                FsPickerCurrentLabel.Visibility = Visibility.Visible;
                PopulateFsPickerCategory();
                FsVisualizerPicker.Visibility = Visibility.Visible;
                _fsPickerVisible = true;
            });
        }

        private void SwitchFsPickerCategory(int delta)
        {
            if (!_fsPickerVisible) return;
            int n = _fsPickerCategories.Length;
            _fsPickerCategoryIndex = (_fsPickerCategoryIndex + delta + n) % n;
            Log.Dbg("SwitchFsPickerCategory: category={Cat}", _fsPickerCategories[_fsPickerCategoryIndex]);
            PopulateFsPickerCategory();
        }

        private void PopulateFsPickerCategory()
        {
            string activeCat = _fsPickerCategories[_fsPickerCategoryIndex];
            bool isAll = _fsPickerCategoryIndex == 0;

            var tabs = new List<VisualizerCategoryTab>(_fsPickerCategories.Length);
            for (int i = 0; i < _fsPickerCategories.Length; i++)
            {
                string cat = _fsPickerCategories[i];
                int count = i == 0
                    ? _fsModeCatalog.Length
                    : _fsModeCatalog.Count(m => m.Category == cat);
                tabs.Add(new VisualizerCategoryTab(cat, count, i == _fsPickerCategoryIndex));
            }
            FsPickerCategoryTabs.ItemsSource = tabs;

            _fsPickerItems = new List<VisualizerPickerItem>();
            for (int i = 0; i < _fsModeCatalog.Length; i++)
            {
                var entry = _fsModeCatalog[i];
                if (!isAll && entry.Category != activeCat) continue;
                _fsPickerItems.Add(new VisualizerPickerItem(
                    entry.Mode, entry.Label, entry.Category, entry.Subtitle,
                    entry.Mode == _fsVisualizerMode, showCategoryTag: isAll));
            }

            FsVisualizerList.ItemsSource = _fsPickerItems;
            int currentIdx = _fsPickerItems.FindIndex(e => e.Mode == _fsVisualizerMode);
            FsVisualizerList.SelectedIndex = currentIdx >= 0 ? currentIdx : (_fsPickerItems.Count > 0 ? 0 : -1);
            if (FsVisualizerList.SelectedItem != null)
                FsVisualizerList.ScrollIntoView(FsVisualizerList.SelectedItem);
        }

        private void CloseFsPicker()
        {
            Log.Info("CloseFsPicker");
            FsVisualizerPicker.Visibility = Visibility.Collapsed;
            FsVisualizerList.ItemsSource = null;
            FsPickerCategoryTabs.ItemsSource = null;
            FsPickerCurrentLabel.Visibility = Visibility.Collapsed;
            FsPickerCurrentLabel.Text = "";
            _fsPickerItems = null;
            _fsPickerVisible = false;
        }

        private void ApplyFsPickerSelection()
        {
            if (_fsPickerItems == null || FsVisualizerList.SelectedIndex < 0) { CloseFsPicker(); return; }
            var selected = _fsPickerItems[FsVisualizerList.SelectedIndex];
            Log.Info("ApplyFsPickerSelection: mode={Mode} label={Label}", selected.Mode, selected.Label);
            CloseFsPicker();
            _fsVisualizerMode = selected.Mode;
            _ = Settings.XFilesSettings.SetLastVisualizerAsync(_fsVisualizerMode.ToString());
            ApplyAudioVisualizerMode();
            ShowModeOsd(selected.Label);
        }

        private int _fsModeOsdGen;
        private Storyboard _fsModeOsdStoryboard;

        private void ShowModeOsd(string label)
        {
            _fsModeOsdGen++;
            _fsModeOsdStoryboard?.Stop();
            FsModeText.Text = label;
            FsModeBorder.Visibility = Visibility.Visible;
            UiTransitions.OsdPop(FsModeBorder);

            var fadeIn = new Storyboard();
            var animIn = new DoubleAnimation { To = 1.0, Duration = new Duration(TimeSpan.FromMilliseconds(150)), EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };
            Storyboard.SetTarget(animIn, FsModeBorder);
            Storyboard.SetTargetProperty(animIn, "Opacity");
            fadeIn.Children.Add(animIn);
            _fsModeOsdStoryboard = fadeIn;
            fadeIn.Begin();

            if (_fsModeOsdTimer == null)
            {
                _fsModeOsdTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1200) };
                _fsModeOsdTimer.Tick += (s, e) =>
                {
                    _fsModeOsdTimer.Stop();
                    int gen = _fsModeOsdGen;
                    _fsModeOsdStoryboard?.Stop();
                    var fade = new Storyboard();
                    var dur = new Duration(TimeSpan.FromMilliseconds(280));
                    var anim = new DoubleAnimation { To = 0.0, Duration = dur, EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn } };
                    Storyboard.SetTarget(anim, FsModeBorder);
                    Storyboard.SetTargetProperty(anim, "Opacity");
                    fade.Children.Add(anim);
                    fade.Completed += (s2, e2) => { if (_fsModeOsdGen == gen) FsModeBorder.Visibility = Visibility.Collapsed; };
                    _fsModeOsdStoryboard = fade;
                    fade.Begin();
                };
            }
            _fsModeOsdTimer.Stop();
            _fsModeOsdTimer.Start();
        }

        private void OnFsHideTimerTick(object sender, object e)
        {
            _fsHideTimer.Stop();
            HideFsControls();
        }

        private void OnFsControlsAnyInput()
        {
            if (VideoFullScreenPanel.Visibility == Visibility.Visible)
                ShowFsControls();
        }

        private void OnFsVideoInput()
        {
            if (VideoFullScreenPanel.Visibility != Visibility.Visible) return;
            ShowFsControls();
            if (_fsVideoPlaying)
            {
                FsVideoPlayer.Pause();
                FSPlayPauseIcon.Glyph = "\uE768";
                _fsVideoPlaying = false;
                ShowFsOsd("PAUSE", "ms-appx:///Assets/Views/MillerColumnsPage/osd/osd-pause-48.png");
            }
            else
            {
                FsVideoPlayer.Play();
                FSPlayPauseIcon.Glyph = "\uE769";
                _fsVideoPlaying = true;
                ShowFsOsd("PLAY", "ms-appx:///Assets/Views/MillerColumnsPage/osd/osd-play-48.png");
            }
        }

        private void UpdateFsVolume(float stickY)
        {
            const double Deadzone = 0.12;
            if (Math.Abs(stickY) < Deadzone) return;

            double magnitude = Math.Abs(stickY);
            double curved = magnitude * magnitude;
            double direction = stickY > 0 ? 1.0 : -1.0;
            double delta = direction * curved * 0.02;
            if (AudioFullScreenPanel.Visibility == Visibility.Visible)
            {
                _audioVolume = Math.Max(0.0, Math.Min(1.0, _audioVolume + delta));
                AudioLevelService.Instance?.SetVolume(_audioVolume);
                FsVolumeText.Text = $"Vol {(int)(_audioVolume * 100)}%";
                ShowAudioOsd($"Vol {(int)(_audioVolume * 100)}%", null, 1200);
            }
            else if (VideoFullScreenPanel.Visibility == Visibility.Visible)
            {
                _fsVolume = Math.Max(0.0, Math.Min(1.0, _fsVolume + delta));
                ShowFsControls();
                FsVideoPlayer.Volume = _fsVolume;
                FSVolumeText.Text = $"Vol {(int)(_fsVolume * 100)}%";
                ShowFsOsd($"Vol {(int)(_fsVolume * 100)}%", null, 1200);
                _ = Settings.XFilesSettings.SetMediaVolumeAsync((int)(_fsVolume * 100));
            }
            else if (_isMediaPlayerActive)
            {
                _fsVolume = Math.Max(0.0, Math.Min(1.0, _fsVolume + delta));
                MediaPreview.SetVolume(_fsVolume);
                _ = Settings.XFilesSettings.SetMediaVolumeAsync((int)(_fsVolume * 100));
            }
        }

        private bool _fsVideoPlaying = false;
        private double _fsVolume = 0.75;
        private string _fsVideoPath;
        private TimeSpan _fsPendingPosition;
        private List<SubtitleTrack> _fsSubtitles;
        private List<AudioTrackInfo> _fsAudioTracks;
        private int _fsSelectedSubtitleIndex = -1;
        private int _fsSelectedAudioIndex = 0;
        
        private bool _fsSuppressTrackEvent;
        private bool _fsAudioEnded;
        private Windows.Media.Playback.MediaPlaybackItem _fsPlaybackItem;

        private double _seekCooldown;
        private double _ltHoldMs;
        private double _rtHoldMs;

        /// <summary>
        /// Load persisted media volume and last selected visualizer.
        /// Called from OnLoaded (fire-and-forget).
        /// </summary>
        internal async Task LoadMediaVolumeAsync()
        {
            try
            {
                int vol = await Settings.XFilesSettings.GetMediaVolumeAsync();
                _fsVolume = vol / 100.0;
                _audioVolume = vol / 100.0;
                MediaPreview.SyncVolume(_fsVolume);

                string savedViz = await Settings.XFilesSettings.GetLastVisualizerAsync();
                if (!string.IsNullOrEmpty(savedViz)
                    && Enum.TryParse(savedViz, out AudioFullscreenMode mode)
                    && (mode == AudioFullscreenMode.Default || VisualizerRegistry.Resolve(mode) != null))
                {
                    _fsVisualizerMode = mode;
                    Log.Info("LoadMediaVolumeAsync: restored last visualizer {Mode}", _fsVisualizerMode);
                }
            }
            catch (Exception ex)
            {
                Log.Warn("LoadMediaVolumeAsync: failed", ex);
            }
        }
        private bool _ltWasDown;
        private bool _rtWasDown;

        // Single shared timer for all fullscreen progress updates (video + audio)
        private DispatcherTimer _fullscreenProgressTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(100)
        };

        private DispatcherTimer _fsHideTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(5)
        };

        private readonly DispatchedHandler _fullscreenProgressHandler;

        private DispatcherTimer _fsOsdHideTimer = new DispatcherTimer();

        // Media load debounce — avoids loading video/audio on every scroll tick
        private DispatcherTimer _mediaLoadTimer;
        private string _pendingMediaPath;
        // Network (SMB) inline preview state: set when the inline player is
        // streaming from a remote share, so LB/RB / auto-advance navigate the
        // network list instead of the local FullPath list.
        private long _previewNetworkLocationId;
        private string _previewNetworkShare;
        private string _previewNetworkPath;

        public void StopAllTimers()
        {
            _fullscreenProgressTimer.Stop();
            _fsHideTimer.Stop();
            ResetVideoFsOsds();
            _mediaLoadTimer.Stop();
            ImageFullScreen?.Close();
            MediaPreview?.StopPlayer();
            if (_isAudioFullscreen) CloseAudioFullscreen();
            StopFsAudioAnalysis();
        }

        private void OnMediaLoadTimerTick(object sender, object e)
        {
            _mediaLoadTimer.Stop();
            if (!string.IsNullOrEmpty(_pendingMediaPath))
            {
                if (!MediaPreview.IsFileLoaded(_pendingMediaPath) && !MediaPreview.IsPlayerActive)
                {
                    Log.Info("OnMediaLoadTimerTick: loading {Path}", _pendingMediaPath);
                    MediaPreview.LoadFile(_pendingMediaPath);
                }
                _pendingMediaPath = null;
            }
        }

        // --- Fullscreen Audio ---

        private bool _isAudioFullscreen;
        private string _audioFullscreenPath;
        // Network (SMB) fullscreen state: when set, the fullscreen player is
        // streaming from a remote share and LB/RB must navigate the network list
        // instead of the local FullPath list.
        private bool _fsIsNetwork;
        private long _fsNetworkLocationId;
        private string _fsNetworkShare;
        private string _fsNetworkPath;
        private double _audioVolume = 0.75;
        private AudioFullscreenMode _fsVisualizerMode;
        private DispatcherTimer _fsVisualizerTimer = new DispatcherTimer();
        private bool _fsHasAlbumArt;
        private Windows.UI.Xaml.Media.Imaging.BitmapImage _fsAlbumArtBitmap;
        private MetadataGuesser _fsMetadataGuesser = new MetadataGuesser();
        private int _fsGeneration;
        private int _prefetchGeneration;
        private bool _fsPickerVisible;
        private int _fsPickerCategoryIndex;
        private List<VisualizerPickerItem> _fsPickerItems;
        private IDisposable _fsOwnedRemoteStream;

        // Chiptune subsong state for the fullscreen audio player. Track navigation
        // advances subsongs within the same source when _fsChiptuneTrackCount > 1,
        // otherwise it advances to the next audio file in the list.
        private string _fsChiptuneSource;
        private int _fsChiptuneTrack;
        private int _fsChiptuneTrackCount = 1;

        // MediaPlayer/Session helpers for fullscreen video + audio (migrated from MediaElement)
        private Windows.Media.Playback.MediaPlayer FsVideoPlayer => _activeFsVideoPlayer ?? VideoFullScreenPlayer.MediaPlayer;
        private Windows.Media.Playback.MediaPlaybackSession FsVideoSession => FsVideoPlayer?.PlaybackSession;
        private Windows.Media.Playback.MediaPlayer FsAudioPlayer2 => FsAudioPlayer.MediaPlayer;
        private Windows.Media.Playback.MediaPlaybackSession FsAudioSession => FsAudioPlayer2.PlaybackSession;

        private void ShowAudioFullscreenPanelSmoothly(bool wasAlreadyFullscreen)
        {
            AudioFullScreenPanel.Visibility = Visibility.Visible;
            AudioFullScreenPanel.Opacity = 1.0;
            if (wasAlreadyFullscreen)
                return;
            UiTransitions.FullscreenEnter(AudioFullScreenPanel, 240);
        }

        private void SyncFsProgressFromAudioService()
        {
            var dur = AudioLevelService.Instance.Duration;
            var pos = AudioLevelService.Instance.Position;
            if (dur > TimeSpan.Zero)
            {
                FsAudioProgress.Maximum = dur.TotalSeconds;
                FsAudioProgress.Value = Math.Min(dur.TotalSeconds, Math.Max(0, pos.TotalSeconds));
                FsCurrentTimeText.Text = $"{(int)pos.TotalMinutes}:{pos.Seconds:D2}";
                FsTotalTimeText.Text = $"{(int)dur.TotalMinutes}:{dur.Seconds:D2}";
            }
            else
            {
                FsAudioProgress.Value = 0;
                FsCurrentTimeText.Text = "0:00";
                FsTotalTimeText.Text = "0:00";
            }
        }

        private void ApplyHandoffMetadataToFs(MediaPreviewControl.AudioHandoffState handoff, string fallbackTitle)
        {
            FsTitleText.Text = !string.IsNullOrEmpty(handoff.Title) ? handoff.Title : fallbackTitle;
            FsArtistText.Text = handoff.Artist ?? "";
            FsArtistText.Visibility = string.IsNullOrEmpty(handoff.Artist) ? Visibility.Collapsed : Visibility.Visible;
            FsAlbumText.Text = handoff.Album ?? "";
            FsAlbumText.Visibility = string.IsNullOrEmpty(handoff.Album) ? Visibility.Collapsed : Visibility.Visible;

            _fsHasAlbumArt = handoff.HasAlbumArt;
            if (handoff.HasAlbumArt && handoff.AlbumArt != null)
            {
                FsAlbumArtImage.Source = handoff.AlbumArt;
                FsAlbumArtBorder.Visibility = Visibility.Visible;
                FsDefaultArtPanel.Visibility = Visibility.Collapsed;
            }
            else
            {
                FsAlbumArtBorder.Visibility = Visibility.Collapsed;
                FsDefaultArtPanel.Visibility = Visibility.Visible;
            }
        }

        private void DisposeFsOwnedRemoteStream()
        {
            if (_fsOwnedRemoteStream != null)
            {
                try { _fsOwnedRemoteStream.Dispose(); } catch { }
                _fsOwnedRemoteStream = null;
            }
        }

        public async void OpenAudioFullscreen(string filePath, TimeSpan position, int chiptuneTrack = -1)
        {
            Log.Info("OpenAudioFullscreen: {Path}", filePath);
            int gen = ++_fsGeneration;
            bool wasAlreadyFullscreen = _isAudioFullscreen;
            _audioFullscreenPath = filePath;
            _fsIsNetwork = false;
            _fsNetworkPath = null;
            _isAudioFullscreen = true;
            _fsAudioEnded = false;

            // Fast seamless handoff: if the inline preview is ALREADY playing this exact
            // track on AudioLevelService.Instance, transfer ownership without stopping or
            // tearing down the AudioGraph (zero audio gap, zero seek stutter, instant cover art).
            if (!wasAlreadyFullscreen && MediaPreview.CanHandoffLocalAudio(filePath, chiptuneTrack))
            {
                var handoff = MediaPreview.DetachForFullscreenHandoff();
                DisposeFsOwnedRemoteStream();
                _fsOwnedRemoteStream = handoff.RemoteStreamOwnership;

                AudioLevelService.Instance.MediaOpened -= OnFsAudioOpened;
                AudioLevelService.Instance.MediaEnded -= OnFsAudioEnded;
                AudioLevelService.Instance.MediaFailed -= OnFsAudioFailed;
                AudioLevelService.Instance.MediaOpened += OnFsAudioOpened;
                AudioLevelService.Instance.MediaEnded += OnFsAudioEnded;
                AudioLevelService.Instance.MediaFailed += OnFsAudioFailed;

                _fsChiptuneSource = handoff.ChiptuneSource;
                _fsChiptuneTrack = handoff.ChiptuneTrack;
                _fsChiptuneTrackCount = handoff.ChiptuneTrackCount;

                ApplyHandoffMetadataToFs(handoff, System.IO.Path.GetFileNameWithoutExtension(filePath));
                ShowAudioFullscreenPanelSmoothly(wasAlreadyFullscreen: false);
                SetFsLoading(false);
                _fsHideTimer.Stop();
                SyncFsProgressFromAudioService();
#if AUDIO_ANALYSIS
                FsVuMeter.AttachService(AudioLevelService.Instance);
#endif
                FsVuMeter.EnsureInitialized();
                ApplyAudioVisualizerMode();
                UpdateMediaPlayerFocusUI();
                UpdateDisplayRequest();
                UpdateBgmDucking();

                if (!handoff.WasPlaying)
                    AudioLevelService.Instance.TogglePlayPause();

                FsPlayPauseIcon.Glyph = AudioLevelService.Instance.IsPlaying ? "\uE769" : "\uE768";
                FsVolumeText.Text = $"Vol {(int)(_audioVolume * 100)}%";
                if (!_fullscreenProgressTimer.IsEnabled)
                    _fullscreenProgressTimer.Start();

                if (!handoff.HasAlbumArt)
                    _ = LoadAudioFullscreenMetadataAsync(filePath);

                PrefetchNextChiptuneTrack();
                Log.Info("OpenAudioFullscreen: seamless live audio handoff complete");
                return;
            }

            MediaPreview.Stop();

            bool fsChiptune = false;
            string fsDisplayPath = filePath;

            StopFsAudioAnalysis();
            AudioLevelService.Instance.MediaOpened += OnFsAudioOpened;
            AudioLevelService.Instance.MediaEnded += OnFsAudioEnded;
            AudioLevelService.Instance.MediaFailed += OnFsAudioFailed;

            // Show the fullscreen surface immediately — a chiptune decode can take
            // seconds on first render, and the VU meter must be visible up front.
            FsTitleText.Text = System.IO.Path.GetFileNameWithoutExtension(fsDisplayPath);
            FsArtistText.Text = "";
            FsArtistText.Visibility = Visibility.Collapsed;
            FsAlbumText.Text = "";
            FsAlbumText.Visibility = Visibility.Collapsed;
            FsAlbumArtBorder.Visibility = Visibility.Collapsed;
            FsDefaultArtPanel.Visibility = Visibility.Visible;
            _fsHasAlbumArt = false;
            ShowAudioFullscreenPanelSmoothly(wasAlreadyFullscreen);
            SetFsLoading(true);
            _fsHideTimer.Stop();
            FsAudioProgress.Value = 0;
            FsCurrentTimeText.Text = "0:00";
            FsTotalTimeText.Text = "0:00";
#if AUDIO_ANALYSIS
            FsVuMeter.AttachService(AudioLevelService.Instance);
#endif
            FsVuMeter.EnsureInitialized();
            ApplyAudioVisualizerMode();
            UpdateMediaPlayerFocusUI();
            UpdateDisplayRequest();
            UpdateBgmDucking();

            // Chiptune sources have no playable path — decode to cached WAV first.
            if (RetroAudioPlayer.IsChiptuneFile(filePath))
            {
                fsChiptune = true;
                if (chiptuneTrack >= 0)
                    MediaPreview.SetChiptuneTrack(filePath, chiptuneTrack);
                string wav = await MediaPreview.GetChiptuneStreamingWavPathAsync(filePath);
                if (wav == null)
                {
                    Log.Warn("OpenAudioFullscreen: chiptune decode failed for {Path}", filePath);
                    CloseAudioFullscreen();
                    return;
                }
                if (gen != _fsGeneration)
                {
                    Log.Dbg("OpenAudioFullscreen: stale generation after decode, aborting");
                    SetFsLoading(false);
                    return;
                }
                _fsChiptuneSource = filePath;
                _fsChiptuneTrack = MediaPreview.CurrentChiptuneTrack;
                _fsChiptuneTrackCount = MediaPreview.CurrentChiptuneTrackCount;
                fsDisplayPath = filePath;
                filePath = wav;
            }
            else
            {
                _fsChiptuneSource = null;
                _fsChiptuneTrack = 0;
                _fsChiptuneTrackCount = 1;
            }

            await AudioLevelService.Instance.LoadAndPlay(filePath, forceStream: fsChiptune);

            if (gen != _fsGeneration)
            {
                Log.Dbg("OpenAudioFullscreen: stale generation, aborting");
                SetFsLoading(false);
                return;
            }

            if (position > TimeSpan.Zero)
                AudioLevelService.Instance.Seek(position);

            FsPlayPauseIcon.Glyph = "\uE769";
            FsVolumeText.Text = $"Vol {(int)(_audioVolume * 100)}%";

            if (_fullscreenProgressTimer.IsEnabled == false)
                _fullscreenProgressTimer.Start();

            _ = LoadAudioFullscreenMetadataAsync(fsDisplayPath);

            if (_fsVisualizerMode != AudioFullscreenMode.Default)
                ApplyAudioVisualizerMode();

            PrefetchNextChiptuneTrack();
        }

        /// <summary>
        /// Fullscreen audio from a remote (network) stream. Playback starts as soon
        /// as the first bytes arrive — no full download, no growing-file cache.
        /// Metadata/album-art enrichment is skipped (no local path for the guesser).
        /// </summary>
        /// <summary>
        /// Zero-gap handoff from inline remote network audio to fullscreen audio.
        /// Reuses the live AudioGraph &amp; remote stream without re-opening the network socket.
        /// </summary>
        public void OpenRemoteAudioFullscreenHandoff(
            string title, long locationId, string share, string path)
        {
            Log.Info("OpenRemoteAudioFullscreenHandoff: '{Title}' ({Share}{Path})", title, share, path);
            int gen = ++_fsGeneration;
            _audioFullscreenPath = "(network stream)";
            _fsIsNetwork = path != null;
            _fsNetworkLocationId = locationId;
            _fsNetworkShare = share;
            _fsNetworkPath = path;
            _isAudioFullscreen = true;
            _fsAudioEnded = false;

            var handoff = MediaPreview.DetachForFullscreenHandoff();
            DisposeFsOwnedRemoteStream();
            _fsOwnedRemoteStream = handoff.RemoteStreamOwnership;

            AudioLevelService.Instance.MediaOpened -= OnFsAudioOpened;
            AudioLevelService.Instance.MediaEnded -= OnFsAudioEnded;
            AudioLevelService.Instance.MediaFailed -= OnFsAudioFailed;
            AudioLevelService.Instance.MediaOpened += OnFsAudioOpened;
            AudioLevelService.Instance.MediaEnded += OnFsAudioEnded;
            AudioLevelService.Instance.MediaFailed += OnFsAudioFailed;

            _fsChiptuneSource = null;
            _fsChiptuneTrack = 0;
            _fsChiptuneTrackCount = 1;

            ApplyHandoffMetadataToFs(handoff, title);
            ShowAudioFullscreenPanelSmoothly(wasAlreadyFullscreen: false);
            SetFsLoading(false);
            _fsHideTimer.Stop();
            SyncFsProgressFromAudioService();
#if AUDIO_ANALYSIS
            FsVuMeter.AttachService(AudioLevelService.Instance);
#endif
            FsVuMeter.EnsureInitialized();
            ApplyAudioVisualizerMode();
            UpdateMediaPlayerFocusUI();
            UpdateDisplayRequest();
            UpdateBgmDucking();

            if (!handoff.WasPlaying)
                AudioLevelService.Instance.TogglePlayPause();

            FsPlayPauseIcon.Glyph = AudioLevelService.Instance.IsPlaying ? "\uE769" : "\uE768";
            FsVolumeText.Text = $"Vol {(int)(_audioVolume * 100)}%";
            if (!_fullscreenProgressTimer.IsEnabled)
                _fullscreenProgressTimer.Start();

            if (!handoff.HasAlbumArt && !string.IsNullOrEmpty(path) && gen == _fsGeneration)
            {
                Func<System.IO.Stream> reopenMeta = () =>
                    Task.Run(() => _navigator.OpenNetworkStreamAsync(locationId, share, path))
                        .GetAwaiter().GetResult();
                _ = LoadAudioFullscreenMetadataAsync(path, reopenMeta, path);
            }
        }

        public async Task OpenRemoteAudioFullscreenAsync(
            string title, Windows.Storage.Streams.IRandomAccessStream stream, string mimeType,
            long locationId = 0, string share = null, string path = null,
            TimeSpan position = default, bool reuseGraph = false)
        {
            Log.Info("OpenRemoteAudioFullscreen: '{Title}' mime={Mime}", title, mimeType);
            int gen = ++_fsGeneration;
            bool wasAlreadyFullscreen = _isAudioFullscreen;
            _audioFullscreenPath = "(network stream)";
            _fsIsNetwork = path != null;
            _fsNetworkLocationId = locationId;
            _fsNetworkShare = share;
            _fsNetworkPath = path;
            _isAudioFullscreen = true;
            _fsAudioEnded = false;

            if (!reuseGraph)
            {
                MediaPreview.Stop();
                StopFsAudioAnalysis();
                AudioLevelService.Instance.MediaOpened += OnFsAudioOpened;
                AudioLevelService.Instance.MediaEnded += OnFsAudioEnded;
                AudioLevelService.Instance.MediaFailed += OnFsAudioFailed;
            }

            FsTitleText.Text = title;
            FsArtistText.Text = "";
            FsArtistText.Visibility = Visibility.Collapsed;
            FsAlbumText.Text = "";
            FsAlbumText.Visibility = Visibility.Collapsed;
            FsAlbumArtBorder.Visibility = Visibility.Collapsed;
            FsDefaultArtPanel.Visibility = Visibility.Visible;
            _fsHasAlbumArt = false;
            _fsChiptuneSource = null;
            _fsChiptuneTrack = 0;
            _fsChiptuneTrackCount = 1;
            ShowAudioFullscreenPanelSmoothly(wasAlreadyFullscreen);
            SetFsLoading(true);
            _fsHideTimer.Stop();
            FsAudioProgress.Value = 0;
            FsCurrentTimeText.Text = "0:00";
            FsTotalTimeText.Text = "0:00";
#if AUDIO_ANALYSIS
            FsVuMeter.AttachService(AudioLevelService.Instance);
#endif
            FsVuMeter.EnsureInitialized();
            if (!reuseGraph) ApplyAudioVisualizerMode();
            UpdateMediaPlayerFocusUI();
            UpdateDisplayRequest();
            UpdateBgmDucking();

            ShowTrackInfoOsd(title, null, null);

            await AudioLevelService.Instance.PlayRemoteStreamAsync(stream, mimeType, reuseGraph: reuseGraph);

            if (gen != _fsGeneration)
            {
                Log.Dbg("OpenRemoteAudioFullscreen: stale generation, aborting");
                return;
            }

            if (position > TimeSpan.Zero)
                AudioLevelService.Instance.Seek(position);

            FsPlayPauseIcon.Glyph = "\uE769";
            FsVolumeText.Text = $"Vol {(int)(_audioVolume * 100)}%";

            if (_fullscreenProgressTimer.IsEnabled == false)
                _fullscreenProgressTimer.Start();

            if (!string.IsNullOrEmpty(path) && gen == _fsGeneration)
            {
                Func<System.IO.Stream> reopenMeta = () =>
                    Task.Run(() => _navigator.OpenNetworkStreamAsync(locationId, share, path))
                        .GetAwaiter().GetResult();
                _ = LoadAudioFullscreenMetadataAsync(path, reopenMeta, path);
            }
        }

        private async Task LoadAudioFullscreenMetadataAsync(string filePath)
        {
            await LoadAudioFullscreenMetadataAsync(filePath, null, null);
        }

        /// <summary>
        /// Fullscreen metadata for a remote (network) audio stream. The ID3 tag is
        /// read from the leading bytes of a freshly opened SMB stream supplied by
        /// <paramref name="openStream"/>; filename parsing uses the remote display
        /// path. Stale-check key is the network path (LB/RB bumps _fsGeneration).
        /// </summary>
        private async Task LoadAudioFullscreenMetadataAsync(string filePath, Func<System.IO.Stream> openStream, string networkPath)
        {
            int gen = _fsGeneration;
            try
            {
                Log.Dbg("FsMetadata: starting async load for {Path}", filePath);
                _fsMetadataGuesser.SetInternetAvailable(true);
                bool skipOnline = openStream == null && RetroAudioPlayer.IsChiptuneFile(filePath);
                var match = openStream != null
                    ? await _fsMetadataGuesser.ResolveStreamAsync(filePath, openStream)
                    : await _fsMetadataGuesser.ResolveAsync(filePath, skipOnline: skipOnline);
                var tag = match?.Metadata;

                Log.Info("FsMetadata: source={Source} score={Score:F2} title='{Title}' artist='{Artist}' album='{Album}' art={HasArt}",
                    match?.Source, match?.Confidence, tag?.Title, tag?.Artist, tag?.Album, tag?.HasAlbumArt);

                bool stale = networkPath != null
                    ? gen != _fsGeneration || _fsNetworkPath != networkPath
                    : gen != _fsGeneration || _audioFullscreenPath != filePath;
                if (stale)
                {
                    Log.Dbg("FsMetadata: stale result for {Path}, discarding", filePath);
                    return;
                }

                bool hasArt = tag?.HasAlbumArt == true;
                _fsHasAlbumArt = hasArt;

                if (hasArt)
                {
                    var bitmap = new Windows.UI.Xaml.Media.Imaging.BitmapImage();
                    using (var stream = new Windows.Storage.Streams.InMemoryRandomAccessStream())
                    {
                        await stream.WriteAsync(tag.AlbumArt.AsBuffer());
                        stream.Seek(0);
                        await bitmap.SetSourceAsync(stream);
                    }
                    bool staleAfterArt = networkPath != null
                        ? gen != _fsGeneration || _fsNetworkPath != networkPath
                        : gen != _fsGeneration || _audioFullscreenPath != filePath;
                    if (staleAfterArt) return;

                    _fsAlbumArtBitmap = bitmap;
                    FsAlbumArtBorder.Visibility = Visibility.Visible;
                    FsDefaultArtPanel.Visibility = Visibility.Collapsed;
                    FsAlbumArtImage.Source = bitmap;
                }

                if (tag?.HasTitle == true)
                    FsTitleText.Text = tag.Title;
                if (tag?.HasArtist == true)
                {
                    FsArtistText.Text = tag.Artist;
                    FsArtistText.Visibility = Visibility.Visible;
                }
                if (tag?.HasAlbum == true)
                {
                    FsAlbumText.Text = tag.Album;
                    FsAlbumText.Visibility = Visibility.Visible;
                }

                Log.Info("FsMetadata: applied title={Title} artist={Artist} album={Album} art={HasArt}",
                    tag?.Title, tag?.Artist, tag?.Album, hasArt);

                ApplyAudioVisualizerMode();
                if (_fsGeneration == gen)
                    ShowTrackInfoOsd(tag?.Title, tag?.Artist, tag?.Album);
            }
            catch (Exception ex)
            {
                Log.Warn("FsMetadata: failed for {Path}", filePath, ex);
            }
        }

        public void CloseAudioFullscreen()
        {
            Log.Info("CloseAudioFullscreen");
            ++_fsGeneration; // abort in-flight chiptune decodes
            ++_prefetchGeneration; // abort in-flight next-track prefetches
            _fsIsNetwork = false;
            _fsNetworkPath = null;
            StopFsAudioAnalysis();
            FsVisualizerCanvas.Deactivate();
            FsVisualizerCanvas.DetachService();
            FsVisualizerCanvas.Visibility = Visibility.Collapsed;
            ResetAudioFsOsds();
            _isAudioFullscreen = false;
            _audioFullscreenPath = null;
            _fsChiptuneSource = null;
            _fsChiptuneTrack = 0;
            _fsChiptuneTrackCount = 1;
            AudioFullScreenPanel.Visibility = Visibility.Collapsed;
            SetFsLoading(false);
            // Stop shared progress timer only if no video fullscreen is active
            if (VideoFullScreenPanel.Visibility != Visibility.Visible)
                _fullscreenProgressTimer.Stop();
            UpdateDisplayRequest();
            UpdateBgmDucking();
            UiTransitions.ReturnFromFullscreen(ColumnsGrid, PreviewMediaPanel);
        }

        /// <summary>
        /// X button in fullscreen audio: transfers the live AudioLevelService playback
        /// directly back to the embedded preview WITHOUT stopping the AudioGraph
        /// (zero audio gap, instant return, and preserves the last selected visualizer).
        /// </summary>
        public void ReturnAudioFullscreenToEmbedded()
        {
            if (!_isAudioFullscreen) return;

            if (!AudioLevelService.Instance.IsGraphLive || !AudioLevelService.Instance.IsFileLoaded)
            {
                Log.Info("ReturnAudioFullscreenToEmbedded: audio graph not live — falling back to close");
                CloseAudioFullscreen();
                UpdateMediaPlayerFocusUI();
                return;
            }

            Log.Info("ReturnAudioFullscreenToEmbedded: zero-gap live reverse handoff (mode={Mode})", _fsVisualizerMode);

            string filePath = string.Equals(_audioFullscreenPath, "(network stream)", StringComparison.Ordinal)
                ? null
                : _audioFullscreenPath;
            bool isNetwork = _fsIsNetwork;
            long netLocId = _fsNetworkLocationId;
            string netShare = _fsNetworkShare;
            string netPath = _fsNetworkPath;

            var handoff = new MediaPreviewControl.AudioHandoffState
            {
                WasPlaying = AudioLevelService.Instance.IsPlaying,
                Title = FsTitleText?.Text ?? "",
                Artist = !string.IsNullOrEmpty(FsArtistText?.Text) ? FsArtistText.Text : "",
                Album = !string.IsNullOrEmpty(FsAlbumText?.Text) ? FsAlbumText.Text : "",
                AlbumArt = FsAlbumArtImage?.Source,
                HasAlbumArt = _fsHasAlbumArt && FsAlbumArtImage?.Source != null,
                ChiptuneSource = _fsChiptuneSource,
                ChiptuneTrack = _fsChiptuneTrack,
                ChiptuneTrackCount = Math.Max(1, _fsChiptuneTrackCount),
                RemoteStreamOwnership = _fsOwnedRemoteStream
            };

            // Transfer remote stream ownership so fullscreen teardown does not dispose it.
            _fsOwnedRemoteStream = null;
            ++_fsGeneration;
            ++_prefetchGeneration;

            AudioLevelService.Instance.MediaOpened -= OnFsAudioOpened;
            AudioLevelService.Instance.MediaEnded -= OnFsAudioEnded;
            AudioLevelService.Instance.MediaFailed -= OnFsAudioFailed;
#if AUDIO_ANALYSIS
            FsVuMeter.DetachService();
#endif
            FsVisualizerCanvas.Deactivate();
            FsVisualizerCanvas.DetachService();
            FsVisualizerCanvas.Visibility = Visibility.Collapsed;
            ResetAudioFsOsds();
            _isAudioFullscreen = false;
            _audioFullscreenPath = null;
            _fsIsNetwork = false;
            _fsNetworkPath = null;
            _fsChiptuneSource = null;
            _fsChiptuneTrack = 0;
            _fsChiptuneTrackCount = 1;
            AudioFullScreenPanel.Visibility = Visibility.Collapsed;
            SetFsLoading(false);
            if (VideoFullScreenPanel.Visibility != Visibility.Visible)
                _fullscreenProgressTimer.Stop();

            if (isNetwork && !string.IsNullOrEmpty(netPath))
            {
                _previewNetworkLocationId = netLocId;
                _previewNetworkShare = netShare;
                _previewNetworkPath = netPath;
            }
            else
            {
                _previewNetworkLocationId = 0;
                _previewNetworkShare = null;
                _previewNetworkPath = null;
            }

            string headerName = (CurrentList.SelectedItem as EntryViewModel)?.Name
                ?? (!string.IsNullOrEmpty(filePath) ? System.IO.Path.GetFileName(filePath) : handoff.Title);
            ShowPreviewMediaPanelForHandoff(headerName);

            MediaPreview.AttachFromFullscreenHandoff(
                filePath,
                isNetwork ? netShare : null,
                isNetwork ? netPath : null,
                handoff);

            _isMediaPlayerActive = MediaPreview.IsPlayerActive;
            UpdateMediaPlayerFocusUI();
            UpdateDisplayRequest();
            UpdateBgmDucking();
            UiTransitions.ReturnFromFullscreen(ColumnsGrid, PreviewMediaPanel);
        }

        public void ToggleAudioFullscreenPlayPause()
        {
            if (!AudioLevelService.Instance.IsFileLoaded) return;

            AudioLevelService.Instance.TogglePlayPause();

            if (AudioLevelService.Instance.IsPlaying)
            {
                FsPlayPauseIcon.Glyph = "\uE769";
                ShowAudioOsd("Play", "ms-appx:///Assets/Views/MillerColumnsPage/osd/osd-play-48.png", 1200);
            }
            else
            {
                FsPlayPauseIcon.Glyph = "\uE768";
                ShowAudioOsd("Pause", "ms-appx:///Assets/Views/MillerColumnsPage/osd/osd-pause-48.png", 1200);
            }
        }

        private bool NavigatePreviewTrack(int direction)
        {
            // Remote (SMB) inline track: navigate the network list, not local paths.
            if (_previewNetworkPath != null && _navigator.Current != null)
                return NavigatePreviewTrackNetwork(direction);

            if (string.IsNullOrEmpty(MediaPreview.CurrentFilePath) || _navigator.Current == null)
            {
                Log.Warn("NavigatePreviewTrack: early exit — filePath={FilePath} current={Current}", MediaPreview.CurrentFilePath ?? "(null)", _navigator.Current != null);
                return false;
            }

            var audioFiles = _navigator.Current.Entries
                .Where(e => !e.IsDirectory && (e.IsChiptune
                    || FilePreviewService.IsAudioFile(System.IO.Path.GetExtension(e.Name))
                    || FilePreviewService.IsChiptuneFile(System.IO.Path.GetExtension(e.Name))))
                .ToList();

            if (audioFiles.Count == 0)
            {
                Log.Warn("NavigatePreviewTrack: no audio files in current directory ({Total} entries total)", _navigator.Current.Entries.Count);
                return false;
            }

            int currentIdx = -1;

            // Multi-track chiptune: match the current subsong (all track entries
            // share the same FullPath, so the source alone is ambiguous).
            if (MediaPreview.CurrentChiptuneSource != null && MediaPreview.CurrentChiptuneTrackCount > 1 &&
                string.Equals(MediaPreview.CurrentChiptuneSource, MediaPreview.CurrentFilePath, StringComparison.OrdinalIgnoreCase))
            {
                currentIdx = audioFiles.FindIndex(e =>
                    e.IsChiptune && e.ChiptuneTrackIndex == MediaPreview.CurrentChiptuneTrack &&
                    string.Equals(e.ChiptuneSourcePath ?? e.FullPath, MediaPreview.CurrentChiptuneSource, StringComparison.OrdinalIgnoreCase));
            }

            if (currentIdx < 0)
            {
                currentIdx = audioFiles.FindIndex(e =>
                    string.Equals(e.FullPath, MediaPreview.CurrentFilePath, StringComparison.OrdinalIgnoreCase));
            }

            Log.Info("NavigatePreviewTrack: {Count} audio files, currentIdx={Idx}, direction={Dir}", audioFiles.Count, currentIdx, direction > 0 ? "next" : "prev");

            if (currentIdx < 0)
            {
                Log.Warn("NavigatePreviewTrack: current {Path} not in audio list — aborting", MediaPreview.CurrentFilePath);
                return false;
            }

            int nextIdx = currentIdx + direction;
            if (nextIdx < 0) nextIdx = audioFiles.Count - 1;
            if (nextIdx >= audioFiles.Count) nextIdx = 0;

            var nextFile = audioFiles[nextIdx];
            Log.Info("NavigatePreviewTrack: {Direction} to {Path}", direction > 0 ? "next" : "prev", nextFile.FullPath);
            ClaimInlineAudioPreview(nextFile.Name, Path.GetExtension(nextFile.Name).TrimStart('.').ToUpperInvariant());

            int mainIdx = _navigator.Current.Entries.IndexOf(nextFile);
            if (mainIdx >= 0)
            {
                _updating = true;
                CurrentList.SelectedIndex = mainIdx;
                _updating = false;

                if (_navigator.Preview != null)
                    _navigator.Preview.PreviewFilePath = nextFile.FullPath;

                int totalCount = _navigator.Current?.Entries.Count ?? 0;
                FooterItemCount.Text = totalCount > 0 ? $"{mainIdx + 1}/{totalCount}" : "";
            }

            // Chiptune track entry: load the specific subsong (source + track).
            if (nextFile.IsChiptune)
            {
                MediaPreview.PlayNextAudioTrack(nextFile.ChiptuneSourcePath ?? nextFile.FullPath, nextFile.ChiptuneTrackIndex);
                return true;
            }

            MediaPreview.PlayNextAudioTrack(nextFile.FullPath);
            return true;
        }

        private void NavigatePreviewVideoTrack(int direction)
        {
            // Remote (SMB) inline video: navigate the network list, not local paths.
            if (_previewNetworkPath != null && _navigator.Current != null)
            {
                NavigatePreviewVideoTrackNetwork(direction);
                return;
            }

            if (string.IsNullOrEmpty(MediaPreview.CurrentFilePath) || _navigator.Current == null)
            {
                Log.Warn("NavigatePreviewVideoTrack: early exit — filePath={FilePath} current={Current}", MediaPreview.CurrentFilePath ?? "(null)", _navigator.Current != null);
                return;
            }

            var videoFiles = _navigator.Current.Entries
                .Where(e => !e.IsDirectory && FilePreviewService.IsVideoFile(System.IO.Path.GetExtension(e.Name)))
                .ToList();

            if (videoFiles.Count == 0)
            {
                Log.Warn("NavigatePreviewVideoTrack: no video files in current directory ({Total} entries total)", _navigator.Current.Entries.Count);
                return;
            }

            int currentIdx = videoFiles.FindIndex(e =>
                string.Equals(e.FullPath, MediaPreview.CurrentFilePath, StringComparison.OrdinalIgnoreCase));

            Log.Info("NavigatePreviewVideoTrack: {Count} video files, currentIdx={Idx}, direction={Dir}", videoFiles.Count, currentIdx, direction > 0 ? "next" : "prev");

            int nextIdx = currentIdx + direction;
            if (nextIdx < 0) nextIdx = videoFiles.Count - 1;
            if (nextIdx >= videoFiles.Count) nextIdx = 0;

            var nextFile = videoFiles[nextIdx];
            Log.Info("NavigatePreviewVideoTrack: {Direction} to {Path}", direction > 0 ? "next" : "prev", nextFile.FullPath);

            int mainIdx = _navigator.Current.Entries.IndexOf(nextFile);
            if (mainIdx >= 0)
            {
                _updating = true;
                CurrentList.SelectedIndex = mainIdx;
                _updating = false;

                if (_navigator.Preview != null)
                    _navigator.Preview.PreviewFilePath = nextFile.FullPath;

                int totalCount = _navigator.Current?.Entries.Count ?? 0;
                FooterItemCount.Text = totalCount > 0 ? $"{mainIdx + 1}/{totalCount}" : "";
            }

            MediaPreview.Stop();
            MediaPreview.LoadFile(nextFile.FullPath);
            MediaPreview.TogglePlayPause();
        }

        // --- Network (SMB) remote navigation parity ---

        /// <summary>LB/RB in the inline player while a remote network track plays.</summary>
        private bool NavigatePreviewTrackNetwork(int direction)
        {
            var current = _navigator.Current;
            if (current == null) return false;

            // Drilled-in remote chiptune: the current column IS the track list of one
            // chip (entries = local-cache subsongs). Navigate the tracks, not the files.
            if (current.IsChiptune)
                return NavigatePreviewChiptuneTracks(direction);

            if (string.IsNullOrEmpty(_previewNetworkPath)) return false;

            var audioFiles = current.Entries
                .Where(e => !e.IsDirectory && e.IsNetwork &&
                    (FilePreviewService.IsAudioFile(System.IO.Path.GetExtension(e.Name))
                     || FilePreviewService.IsChiptuneFile(System.IO.Path.GetExtension(e.Name))))
                .ToList();

            if (audioFiles.Count == 0)
            {
                Log.Warn("NavigatePreviewTrackNetwork: no network audio files in current list");
                return false;
            }

            int currentIdx = audioFiles.FindIndex(e =>
                string.Equals(e.NetworkPath, _previewNetworkPath, StringComparison.OrdinalIgnoreCase));
            if (currentIdx < 0)
            {
                Log.Warn("NavigatePreviewTrackNetwork: current {Path} not in network list — aborting", _previewNetworkPath);
                return false;
            }

            int nextIdx = currentIdx + direction;
            if (nextIdx < 0) nextIdx = audioFiles.Count - 1;
            if (nextIdx >= audioFiles.Count) nextIdx = 0;

            var nextFile = audioFiles[nextIdx];
            Log.Info("NavigatePreviewTrackNetwork: {Direction} to {Path}", direction > 0 ? "next" : "prev", nextFile.NetworkPath);

            int mainIdx = current.Entries.IndexOf(nextFile);
            if (mainIdx >= 0)
            {
                _updating = true;
                CurrentList.SelectedIndex = mainIdx;
                _updating = false;
                int totalCount = current.Entries.Count;
                FooterItemCount.Text = totalCount > 0 ? $"{mainIdx + 1}/{totalCount}" : "";
            }

            _previewNetworkPath = nextFile.NetworkPath;
            ClaimInlineAudioPreview(nextFile.Name, Path.GetExtension(nextFile.Name).TrimStart('.').ToUpperInvariant());
            _ = OpenPreviewNetworkTrackAsync(nextFile, _previewUiGen);
            return true;
        }

        /// <summary>LB/RB inside a drilled-in remote chiptune track list: move to the
        /// next/prev subsong of the SAME cached chip (mirrors the local path).</summary>
        private bool NavigatePreviewChiptuneTracks(int direction)
        {
            var current = _navigator.Current;
            var tracks = current.Entries.Where(e => e.IsChiptune && e.ChiptuneTrackIndex >= 0).ToList();
            if (tracks.Count == 0)
            {
                Log.Warn("NavigatePreviewChiptuneTracks: no track entries in chiptune column");
                return false;
            }

            int currentIdx = tracks.FindIndex(e =>
                e.ChiptuneTrackIndex == MediaPreview.CurrentChiptuneTrack &&
                string.Equals(e.ChiptuneSourcePath, MediaPreview.CurrentChiptuneSource,
                    StringComparison.OrdinalIgnoreCase));
            if (currentIdx < 0)
            {
                var selected = current.SelectedIndex >= 0 && current.SelectedIndex < current.Entries.Count
                    ? current.Entries[current.SelectedIndex]
                    : null;
                currentIdx = selected != null && selected.IsChiptune
                    ? tracks.IndexOf(selected)
                    : 0;
                if (currentIdx < 0) currentIdx = 0;
            }

            int nextIdx = currentIdx + direction;
            if (nextIdx < 0) nextIdx = tracks.Count - 1;
            if (nextIdx >= tracks.Count) nextIdx = 0;

            var nextTrack = tracks[nextIdx];
            Log.Info("NavigatePreviewChiptuneTracks: {Direction} to {Source} track {Track}",
                direction > 0 ? "next" : "prev", nextTrack.ChiptuneSourcePath, nextTrack.ChiptuneTrackIndex);

            int mainIdx = current.Entries.IndexOf(nextTrack);
            if (mainIdx >= 0)
            {
                _updating = true;
                CurrentList.SelectedIndex = mainIdx;
                _updating = false;
                int totalCount = current.Entries.Count;
                FooterItemCount.Text = totalCount > 0 ? $"{mainIdx + 1}/{totalCount}" : "";
            }

            MediaPreview.PlayNextAudioTrack(nextTrack.ChiptuneSourcePath, nextTrack.ChiptuneTrackIndex);
            return true;
        }

        private async Task OpenPreviewNetworkTrackAsync(FileEntry file, int gen)
        {
            try
            {
                string ext = System.IO.Path.GetExtension(file.Name);
                long locationId = _previewNetworkLocationId;
                string share = _previewNetworkShare;

                if (RetroAudioPlayer.IsChiptuneFile(ext))
                {
                    string tempPath = await CacheRemoteFileAsync(locationId, share, file.NetworkPath, file.Name);
                    if (gen != _previewUiGen || !MediaPreview.IsPlayerActive) return;
                    if (tempPath == null)
                    {
                        Log.Warn("OpenPreviewNetworkTrack: chiptune cache failed for {Name}", file.Name);
                        return;
                    }
                    _mediaLoadTimer.Stop();
                    _pendingMediaPath = null;
                    MediaPreview.PlayNextAudioTrack(tempPath, 0);
                    MediaPreview.SetNetworkContext(_previewNetworkShare, file.NetworkPath);
                    return;
                }

                System.IO.Stream stream = await _navigator.OpenNetworkStreamAsync(
                    locationId, share, file.NetworkPath);
                if (stream == null) return;
                if (gen != _previewUiGen || !MediaPreview.IsPlayerActive)
                {
                    stream.Dispose();
                    return;
                }

                Func<System.IO.Stream> reopen = () =>
                    Task.Run(() => _navigator.OpenNetworkStreamAsync(
                        locationId, share, file.NetworkPath))
                        .GetAwaiter().GetResult();

                if (FilePreviewService.IsAudioFile(ext))
                {
                    await MediaPreview.LoadRemoteAudio(
                        new RemoteStream(stream, reopen),
                        MimeForRemoteFile(ext),
                        System.IO.Path.GetFileNameWithoutExtension(file.Name),
                        autoPlay: true,
                        id3StreamFactory: reopen, reuseGraph: true, networkShare: share, networkPath: file.NetworkPath);
                }
                else
                {
                    MediaPreview.LoadRemoteStream(
                        new RemoteStream(stream, reopen),
                        MimeForRemoteFile(ext),
                        _previewNetworkShare,
                        file.NetworkPath);
                    MediaPreview.TogglePlayPause();
                }
            }
            catch (Exception ex)
            {
                Log.Err("OpenPreviewNetworkTrack: {Ex}", ex);
            }
        }

        private void NavigatePreviewVideoTrackNetwork(int direction)
        {
            var current = _navigator.Current;
            if (current == null || string.IsNullOrEmpty(_previewNetworkPath)) return;

            var videoFiles = current.Entries
                .Where(e => !e.IsDirectory && e.IsNetwork &&
                    FilePreviewService.IsVideoFile(System.IO.Path.GetExtension(e.Name)))
                .ToList();

            if (videoFiles.Count == 0)
            {
                Log.Warn("NavigatePreviewVideoTrackNetwork: no network video files in current list");
                return;
            }

            int currentIdx = videoFiles.FindIndex(e =>
                string.Equals(e.NetworkPath, _previewNetworkPath, StringComparison.OrdinalIgnoreCase));
            if (currentIdx < 0)
            {
                Log.Warn("NavigatePreviewVideoTrackNetwork: current {Path} not in network list — aborting", _previewNetworkPath);
                return;
            }

            int nextIdx = currentIdx + direction;
            if (nextIdx < 0) nextIdx = videoFiles.Count - 1;
            if (nextIdx >= videoFiles.Count) nextIdx = 0;

            var nextFile = videoFiles[nextIdx];
            Log.Info("NavigatePreviewVideoTrackNetwork: {Direction} to {Path}", direction > 0 ? "next" : "prev", nextFile.NetworkPath);

            int mainIdx = current.Entries.IndexOf(nextFile);
            if (mainIdx >= 0)
            {
                _updating = true;
                CurrentList.SelectedIndex = mainIdx;
                _updating = false;
                int totalCount = current.Entries.Count;
                FooterItemCount.Text = totalCount > 0 ? $"{mainIdx + 1}/{totalCount}" : "";
            }

            _previewNetworkPath = nextFile.NetworkPath;
            _ = OpenPreviewVideoNetworkTrackAsync(nextFile);
        }

        private async Task OpenPreviewVideoNetworkTrackAsync(FileEntry file)
        {
            try
            {
                System.IO.Stream stream = await _navigator.OpenNetworkStreamAsync(
                    _previewNetworkLocationId, _previewNetworkShare, file.NetworkPath);
                if (stream == null) return;

                Func<System.IO.Stream> reopen = () =>
                    Task.Run(() => _navigator.OpenNetworkStreamAsync(
                        _previewNetworkLocationId, _previewNetworkShare, file.NetworkPath))
                        .GetAwaiter().GetResult();

                MediaPreview.LoadRemoteStream(
                    new RemoteStream(stream, reopen),
                    MimeForRemoteFile(System.IO.Path.GetExtension(file.Name)));
                MediaPreview.TogglePlayPause();
            }
            catch (Exception ex)
            {
                Log.Err("OpenPreviewVideoNetworkTrack: {Ex}", ex);
            }
        }

        /// <summary>LB/RB in the fullscreen audio player while a remote track streams.</summary>
        private void NavigateAudioTrackNetwork(int direction)
        {
            var current = _navigator.Current;
            if (current == null || string.IsNullOrEmpty(_fsNetworkPath)) return;

            int gen = ++_fsGeneration;
            ++_prefetchGeneration;

            var audioFiles = current.Entries
                .Where(e => !e.IsDirectory && e.IsNetwork &&
                    (FilePreviewService.IsAudioFile(System.IO.Path.GetExtension(e.Name))
                     || FilePreviewService.IsChiptuneFile(System.IO.Path.GetExtension(e.Name))))
                .ToList();

            if (audioFiles.Count == 0)
            {
                Log.Warn("NavigateAudioTrackNetwork: no network audio files in current list");
                return;
            }

            int currentIdx = audioFiles.FindIndex(e =>
                string.Equals(e.NetworkPath, _fsNetworkPath, StringComparison.OrdinalIgnoreCase));
            if (currentIdx < 0)
            {
                Log.Warn("NavigateAudioTrackNetwork: current {Path} not in network list — aborting", _fsNetworkPath);
                return;
            }

            int nextIdx = currentIdx + direction;
            if (nextIdx < 0) nextIdx = audioFiles.Count - 1;
            if (nextIdx >= audioFiles.Count) nextIdx = 0;

            var nextFile = audioFiles[nextIdx];
            Log.Info("NavigateAudioTrackNetwork: {Direction} to {Path}", direction > 0 ? "next" : "prev", nextFile.NetworkPath);
            // Do NOT reset _fsAudioEnded here — the timer will see it's still true
            // and skip re-triggering auto-advance while the new track loads.
            // Reset happens in OpenRemoteAudioFullscreenAsync (line ~1301) once the
            // new track actually starts, preventing the cascade of auto-advance storms.

            int mainIdx = current.Entries.IndexOf(nextFile);
            if (mainIdx >= 0)
            {
                _updating = true;
                CurrentList.SelectedIndex = mainIdx;
                _updating = false;
            }

            ShowAudioOsd(direction > 0 ? "Next" : "Prev",
                direction > 0 ? "ms-appx:///Assets/Views/MillerColumnsPage/osd/osd-next-48.png" : "ms-appx:///Assets/Views/MillerColumnsPage/osd/osd-prev-48.png", 1200);

            SetFsLoading(true);
            _ = OpenFullscreenNetworkTrackAsync(gen, nextFile);
        }

        private async Task OpenFullscreenNetworkTrackAsync(int gen, FileEntry file)
        {
            try
            {
                string ext = System.IO.Path.GetExtension(file.Name);
                _fsNetworkPath = file.NetworkPath;

                if (RetroAudioPlayer.IsChiptuneFile(ext))
                {
                    // Chiptune needs a local decoded WAV — cache the remote file first.
                    string tempPath = await CacheRemoteFileAsync(_fsNetworkLocationId, _fsNetworkShare, file.NetworkPath, file.Name);
                    if (tempPath == null)
                    {
                        Log.Warn("OpenFullscreenNetworkTrack: chiptune cache failed for {Name}", file.Name);
                        return;
                    }
                    if (gen != _fsGeneration) return;
                    OpenAudioFullscreen(tempPath, TimeSpan.Zero, Math.Max(0, file.ChiptuneTrackIndex));
                    // OpenAudioFullscreen resets the network flag — restore it so
                    // LB/RB keeps navigating the network list for remote chiptunes.
                    _fsIsNetwork = true;
                    _fsNetworkPath = file.NetworkPath;
                    return;
                }

                System.IO.Stream stream = await _navigator.OpenNetworkStreamAsync(
                    _fsNetworkLocationId, _fsNetworkShare, file.NetworkPath);
                if (stream == null) return;
                if (gen != _fsGeneration)
                {
                    stream.Dispose();
                    return;
                }

                Func<System.IO.Stream> reopen = () =>
                    Task.Run(() => _navigator.OpenNetworkStreamAsync(
                        _fsNetworkLocationId, _fsNetworkShare, file.NetworkPath))
                        .GetAwaiter().GetResult();

                await OpenRemoteAudioFullscreenAsync(
                    System.IO.Path.GetFileNameWithoutExtension(file.Name),
                    new RemoteStream(stream, reopen),
                    MimeForRemoteFile(ext),
                    _fsNetworkLocationId, _fsNetworkShare, file.NetworkPath, reuseGraph: true);
            }
            catch (Exception ex)
            {
                Log.Err("OpenFullscreenNetworkTrack: {Ex}", ex);
            }
            finally
            {
                if (gen == _fsGeneration) SetFsLoading(false);
            }
        }

        /// <summary>LB/RB in the fullscreen video player while a remote stream plays.</summary>
        private void NavigateFullscreenVideoNetwork(int direction)
        {
            var current = _navigator.Current;
            if (current == null || string.IsNullOrEmpty(_fsNetworkPath)) return;

            var videoFiles = current.Entries
                .Where(e => !e.IsDirectory && e.IsNetwork &&
                    FilePreviewService.IsVideoFile(System.IO.Path.GetExtension(e.Name)))
                .ToList();

            if (videoFiles.Count == 0) { CloseVideoFullScreen(); return; }

            int currentIdx = videoFiles.FindIndex(e =>
                string.Equals(e.NetworkPath, _fsNetworkPath, StringComparison.OrdinalIgnoreCase));
            if (currentIdx < 0)
            {
                Log.Warn("NavigateFullscreenVideoNetwork: current {Path} not in network list — aborting", _fsNetworkPath);
                return;
            }

            int nextIdx = currentIdx + direction;
            if (nextIdx < 0) nextIdx = videoFiles.Count - 1;
            if (nextIdx >= videoFiles.Count) nextIdx = 0;

            var nextFile = videoFiles[nextIdx];
            Log.Info("NavigateFullscreenVideoNetwork: {Direction} to {Path}", direction > 0 ? "next" : "prev", nextFile.NetworkPath);
            _fsNetworkPath = nextFile.NetworkPath;

            int mainIdx = current.Entries.IndexOf(nextFile);
            if (mainIdx >= 0)
            {
                _updating = true;
                CurrentList.SelectedIndex = mainIdx;
                _updating = false;
            }

            _ = OpenFullscreenVideoNetworkTrackAsync(nextFile);
        }

        private async Task OpenFullscreenVideoNetworkTrackAsync(FileEntry file)
        {
            try
            {
                System.IO.Stream stream = await _navigator.OpenNetworkStreamAsync(
                    _fsNetworkLocationId, _fsNetworkShare, file.NetworkPath);
                if (stream == null) return;

                Func<System.IO.Stream> reopen = () =>
                    Task.Run(() => _navigator.OpenNetworkStreamAsync(
                        _fsNetworkLocationId, _fsNetworkShare, file.NetworkPath))
                        .GetAwaiter().GetResult();

                await ShowMediaFullscreenStreamAsync(
                    new RemoteStream(stream, reopen),
                    MimeForRemoteFile(System.IO.Path.GetExtension(file.Name)),
                    System.IO.Path.GetFileNameWithoutExtension(file.Name),
                    _fsNetworkLocationId, _fsNetworkShare, file.NetworkPath);
            }
            catch (Exception ex)
            {
                Log.Err("OpenFullscreenVideoNetworkTrack: {Ex}", ex);
            }
        }

        public void NavigateAudioTrack(int direction)
        {
            if (string.IsNullOrEmpty(_audioFullscreenPath) || _navigator.Current == null) return;

            // Remote (SMB) fullscreen track: navigate the network list instead of local paths.
            if (_fsIsNetwork)
            {
                NavigateAudioTrackNetwork(direction);
                return;
            }

            int gen = ++_fsGeneration;
            ++_prefetchGeneration; // abort in-flight next-track prefetches

            // Multi-track chiptune: advance subsongs within the same source.
            if (!string.IsNullOrEmpty(_fsChiptuneSource) && _fsChiptuneTrackCount > 1 &&
                string.Equals(_fsChiptuneSource, _audioFullscreenPath, StringComparison.OrdinalIgnoreCase))
            {
                int nextTrack = (_fsChiptuneTrack + direction + _fsChiptuneTrackCount) % _fsChiptuneTrackCount;
                Log.Info("NavigateAudioTrack: chiptune subsong {Dir} -> {Next}/{Count} of {Path}",
                    direction > 0 ? "next" : "prev", nextTrack + 1, _fsChiptuneTrackCount, _fsChiptuneSource);
                _fsChiptuneTrack = nextTrack;
                _fsAudioEnded = false;
                UpdateFsSelectionToChiptuneTrack(nextTrack);
                ShowAudioOsd(direction > 0 ? "Next" : "Prev",
                    direction > 0 ? "ms-appx:///Assets/Views/MillerColumnsPage/osd/osd-next-48.png" : "ms-appx:///Assets/Views/MillerColumnsPage/osd/osd-prev-48.png", 1200);
                SetFsLoading(true);
                _ = LoadFsChiptuneAsync(gen, _fsChiptuneSource, nextTrack);
                PrefetchNextChiptuneTrack();
                return;
            }

            // File-list navigation. Includes chiptune track entries (drilled-in
            // virtual list) and plain audio/chiptune files.
            var audioFiles = _navigator.Current.Entries
                .Where(e => !e.IsDirectory && (e.IsChiptune
                    || FilePreviewService.IsAudioFile(System.IO.Path.GetExtension(e.Name))
                    || FilePreviewService.IsChiptuneFile(System.IO.Path.GetExtension(e.Name))))
                .ToList();

            if (audioFiles.Count == 0)
            {
                Log.Warn("NavigateAudioTrack: no audio files in current list ({Total} entries total)", _navigator.Current.Entries.Count);
                return;
            }

            int currentIdx = audioFiles.FindIndex(e =>
                string.Equals(e.FullPath, _audioFullscreenPath, StringComparison.OrdinalIgnoreCase));
            if (currentIdx < 0)
            {
                Log.Warn("NavigateAudioTrack: current {Path} not in audio list — aborting", _audioFullscreenPath);
                return;
            }

            int nextIdx = currentIdx + direction;
            if (nextIdx < 0) nextIdx = audioFiles.Count - 1;
            if (nextIdx >= audioFiles.Count) nextIdx = 0;

            var nextFile = audioFiles[nextIdx];
            _audioFullscreenPath = nextFile.FullPath;
            _fsAudioEnded = false;

            bool isChip = nextFile.IsChiptune || RetroAudioPlayer.IsChiptuneFile(nextFile.FullPath);
            string chipSource = nextFile.ChiptuneSourcePath ?? nextFile.FullPath;
            int chipTrack = Math.Max(0, nextFile.ChiptuneTrackIndex);

            // Free the native session lock held by the render of the fullscreen track
            // being left, so the new decode does not wait for the orphaned render.
            if (_fsChiptuneSource != null &&
                !string.Equals(_fsChiptuneSource, chipSource, StringComparison.OrdinalIgnoreCase))
            {
                RetroAudioPlayer.CancelChiptuneRender(_fsChiptuneSource, _fsChiptuneTrack);
            }

            if (isChip)
            {
                _fsChiptuneSource = chipSource;
                _fsChiptuneTrack = chipTrack;
                _fsChiptuneTrackCount = 1; // updated by the decode probe
            }
            else
            {
                _fsChiptuneSource = null;
                _fsChiptuneTrack = 0;
                _fsChiptuneTrackCount = 1;
            }

            // Show placeholder immediately
            string displayName = nextFile.IsChiptune ? nextFile.Name : System.IO.Path.GetFileNameWithoutExtension(nextFile.FullPath);
            FsTitleText.Text = displayName;
            FsArtistText.Text = "";
            FsArtistText.Visibility = Visibility.Collapsed;
            FsAlbumText.Text = "";
            FsAlbumText.Visibility = Visibility.Collapsed;
            FsAlbumArtBorder.Visibility = Visibility.Collapsed;
            FsDefaultArtPanel.Visibility = Visibility.Visible;
            _fsHasAlbumArt = false;

            // Load next track. Chiptunes are decoded to a cached WAV first —
            // AudioGraph cannot read .spc/.nsf/.psf etc directly.
            if (isChip)
            {
                SetFsLoading(true);
                _ = LoadFsChiptuneAsync(gen, chipSource, chipTrack);
                PrefetchNextChiptuneTrack();
            }
            else
            {
                Log.Info("NavigateAudioTrack: reusing AudioLevelService, SwapSource to {Path}", nextFile.FullPath);
                SetFsLoading(true);
                _ = AudioLevelService.Instance.SwapSourceAsync(nextFile.FullPath);
            }

            FsPlayPauseIcon.Glyph = "\uE769";
            ShowAudioOsd(direction > 0 ? "Next" : "Prev",
                direction > 0 ? "ms-appx:///Assets/Views/MillerColumnsPage/osd/osd-next-48.png" : "ms-appx:///Assets/Views/MillerColumnsPage/osd/osd-prev-48.png", 1200);

            _ = LoadAudioFullscreenMetadataAsync(nextFile.FullPath);

            // Update selection in main list
            int mainIdx = _navigator.Current.Entries.IndexOf(nextFile);
            if (mainIdx >= 0)
            {
                _updating = true;
                CurrentList.SelectedIndex = mainIdx;
                _updating = false;
            }
        }

        /// <summary>
        /// Prefetch the next chiptune track's WAV into the cache while the current
        /// track plays, so next/prev becomes near-instant (the decode is the slow
        /// part for PSF/USF/SPC etc). Guarded by _prefetchGeneration — a navigation
        /// or player close aborts the pending prefetch.
        /// </summary>
        private void PrefetchNextChiptuneTrack()
        {
            try
            {
                if (_audioFullscreenPath == null || _navigator.Current == null) return;

                string nextSource;
                int nextTrack;

                // Multi-track chiptune: prefetch the next subsong within the same source.
                if (!string.IsNullOrEmpty(_fsChiptuneSource) && _fsChiptuneTrackCount > 1 &&
                    string.Equals(_fsChiptuneSource, _audioFullscreenPath, StringComparison.OrdinalIgnoreCase))
                {
                    nextSource = _fsChiptuneSource;
                    nextTrack = (_fsChiptuneTrack + 1) % _fsChiptuneTrackCount;
                }
                else
                {
                    var audioFiles = _navigator.Current.Entries
                        .Where(e => !e.IsDirectory && (e.IsChiptune
                            || FilePreviewService.IsAudioFile(System.IO.Path.GetExtension(e.Name))
                            || FilePreviewService.IsChiptuneFile(System.IO.Path.GetExtension(e.Name))))
                        .ToList();
                    if (audioFiles.Count == 0) return;

                    int currentIdx = audioFiles.FindIndex(e =>
                        string.Equals(e.FullPath, _audioFullscreenPath, StringComparison.OrdinalIgnoreCase));
                    if (currentIdx < 0) return;

                    var nextFile = audioFiles[(currentIdx + 1) % audioFiles.Count];
                    if (!nextFile.IsChiptune && !RetroAudioPlayer.IsChiptuneFile(nextFile.FullPath))
                        return; // only chiptune decodes benefit from a WAV prefetch
                    nextSource = nextFile.ChiptuneSourcePath ?? nextFile.FullPath;
                    nextTrack = Math.Max(0, nextFile.ChiptuneTrackIndex);
                }

                WarmChiptuneCache(nextSource, nextTrack);
            }
            catch (Exception ex)
            {
                Log.Dbg("PrefetchNextChiptuneTrack: {Error}", ex.Message);
            }
        }

        /// <summary>
        /// Decode a chiptune source/track to its cached WAV in the background. No-op
        /// for already-cached renders. Uses RetroAudioPlayer directly (not the
        /// MediaPreview state), so it is safe to run while the current track plays.
        /// </summary>
        private void WarmChiptuneCache(string source, int track)
        {
            if (RetroAudioPlayer.IsArchiveEntryPath(source)) return; // lib resolution needs a real path
            int gen = ++_prefetchGeneration;

            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(1500);
                    if (gen != _prefetchGeneration) return;

                    var handle = RetroAudioPlayer.StartChiptuneStream(
                        source, null, System.IO.Path.GetExtension(source), track);
                    string wav = await RetroAudioPlayer.WaitForStreamableWavAsync(handle);
                    if (gen != _prefetchGeneration)
                    {
                        Log.Dbg("Chiptune prefetch: stale result for {Path} track {Track} — discarded", source, track);
                        return;
                    }
                    Log.Dbg("Chiptune prefetch: streamable for {Path} track {Track}: {Wav}",
                        source, track, wav ?? "(null)");
                }
                catch (Exception ex)
                {
                    Log.Dbg("Chiptune prefetch: skipped {Path} track {Track}: {Error}", source, track, ex.Message);
                }
            });
        }

        /// <summary>
        /// Decode a chiptune subsong to WAV and play it in the fullscreen audio
        /// player. Guarded by the fullscreen generation so a decode superseded by
        /// another navigation is discarded instead of hijacking playback.
        /// </summary>
        private async Task LoadFsChiptuneAsync(int gen, string source, int track)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            string wav = await MediaPreview.GetChiptuneStreamingWavPathAsync(source, track);
            if (gen != _fsGeneration)
            {
                Log.Dbg("NavigateAudioTrack: stale chiptune decode (gen {Gen} != {Current}) — aborting", gen, _fsGeneration);
                return;
            }
            if (string.IsNullOrEmpty(wav))
            {
                Log.Warn("NavigateAudioTrack: chiptune decode failed for {Path}", source);
                FsPlayPauseIcon.Glyph = "\uE768";
                SetFsLoading(false);
                return;
            }
            Log.Info("CHIPTUNE-NAV: decode of {Path} track={Track} took {Elapsed}ms", source, track, sw.ElapsedMilliseconds);

            _fsChiptuneSource = source;
            _fsChiptuneTrack = track;
            _fsChiptuneTrackCount = MediaPreview.CurrentChiptuneTrackCount;
            if (_fsChiptuneTrackCount < 1) _fsChiptuneTrackCount = 1;

            string title = MediaPreview.CurrentChiptuneTitle;
            if (!string.IsNullOrEmpty(title))
                FsTitleText.Text = title;

            if (AudioLevelService.Instance.IsFileLoaded)
            {
                Log.Info("NavigateAudioTrack: reusing AudioLevelService, SwapSource to chiptune WAV {Path}", wav);
                await AudioLevelService.Instance.SwapSourceAsync(wav, forceStream: true);
            }
            else
            {
                StopFsAudioAnalysis();
                AudioLevelService.Instance.MediaOpened += OnFsAudioOpened;
                AudioLevelService.Instance.MediaEnded += OnFsAudioEnded;
                AudioLevelService.Instance.MediaFailed += OnFsAudioFailed;
#if AUDIO_ANALYSIS
                FsVuMeter.AttachService(AudioLevelService.Instance);
#endif
                await AudioLevelService.Instance.LoadAndPlay(wav, forceStream: true);
            }

            if (gen != _fsGeneration)
            {
                Log.Dbg("NavigateAudioTrack: playback superseded — aborting");
                return;
            }
            FsPlayPauseIcon.Glyph = "\uE769";
        }

        private void UpdateFsSelectionToChiptuneTrack(int track)
        {
            if (_navigator.Current == null) return;
            int mainIdx = _navigator.Current.Entries.FindIndex(e =>
                e.IsChiptune && e.ChiptuneTrackIndex == track &&
                string.Equals(e.ChiptuneSourcePath ?? e.FullPath, _fsChiptuneSource, StringComparison.OrdinalIgnoreCase));
            if (mainIdx >= 0)
            {
                _updating = true;
                CurrentList.SelectedIndex = mainIdx;
                _updating = false;
            }
        }

        private void StopFsAudioAnalysis()
        {
#if AUDIO_ANALYSIS
            FsVuMeter.DetachService();
#endif
            AudioLevelService.Instance.MediaOpened -= OnFsAudioOpened;
            AudioLevelService.Instance.MediaEnded -= OnFsAudioEnded;
            AudioLevelService.Instance.MediaFailed -= OnFsAudioFailed;
            AudioLevelService.Instance.Stop();
            DisposeFsOwnedRemoteStream();
        }

        private void SetFsLoading(bool value)
        {
            FsLoadingSpinner.IsActive = value;
            FsLoadingSpinner.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
            // While a track loads, the seekbar reads indeterminate instead of
            // freezing on the stale position of the previous track.
            FsAudioProgress.IsIndeterminate = value;
        }

        private async void OnFsAudioOpened(object sender, EventArgs e)
        {
            int gen = _fsGeneration;
            await Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Normal, () =>
            {
                if (!_isAudioFullscreen || gen != _fsGeneration || !AudioLevelService.Instance.IsPlaying) return;
                FsPlayPauseIcon.Glyph = "\uE769";
                SetFsLoading(false);
                Log.Info("FsAudio: opened");
            });
        }

        private async void OnFsAudioEnded(object sender, EventArgs e)
        {
            int gen = _fsGeneration;
            await Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Normal, () =>
            {
                if (!_isAudioFullscreen || gen != _fsGeneration) return;
                if (FsLoadingSpinner.Visibility == Visibility.Visible)
                {
                    // The old track hit EOF because its render was cancelled when we
                    // navigated; a new track is about to swap in. Ignoring prevents
                    // the premature double-advance.
                    Log.Dbg("FsAudio: ended while a load is pending — ignoring");
                    return;
                }
                if (_fsAudioEnded)
                {
                    Log.Dbg("FsAudio: ended already handled — skipping");
                    return;
                }
                _fsAudioEnded = true;
                Log.Info("FsAudio: ended — auto-advancing");
                NavigateAudioTrack(1);
            });
        }

        private async void OnFsAudioFailed(object sender, EventArgs e)
        {
            int gen = _fsGeneration;
            await Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Normal, () =>
            {
                if (!_isAudioFullscreen || gen != _fsGeneration) return;
                Log.Warn("FsAudio: failed");
                FsPlayPauseIcon.Glyph = "\uE768";
                SetFsLoading(false);
            });
        }
    }

    public sealed class VisualizerCategoryTab
    {
        private static SolidColorBrush _activeBg;
        private static SolidColorBrush _inactiveBg;
        private static SolidColorBrush _activeBorder;
        private static SolidColorBrush _inactiveBorder;
        private static SolidColorBrush _activeText;
        private static SolidColorBrush _inactiveText;

        private static void EnsureBrushes()
        {
            if (_activeBg != null) return;
            _activeBg = new SolidColorBrush(Windows.UI.Color.FromArgb(0x38, 0x93, 0xC4, 0x3C));
            _inactiveBg = new SolidColorBrush(Windows.UI.Color.FromArgb(0xFF, 0x20, 0x24, 0x2C));
            _activeBorder = new SolidColorBrush(Windows.UI.Color.FromArgb(0xFF, 0x93, 0xC4, 0x3C));
            _inactiveBorder = new SolidColorBrush(Windows.UI.Color.FromArgb(0xFF, 0x2C, 0x31, 0x3C));
            _activeText = new SolidColorBrush(Windows.UI.Color.FromArgb(0xFF, 0xD8, 0xFF, 0x8A));
            _inactiveText = new SolidColorBrush(Windows.UI.Color.FromArgb(0xAA, 0xFF, 0xFF, 0xFF));
        }

        public string Name { get; }
        public string DisplayText { get; }
        public bool IsActive { get; }
        public SolidColorBrush PillBackground => IsActive ? _activeBg : _inactiveBg;
        public SolidColorBrush PillBorder => IsActive ? _activeBorder : _inactiveBorder;
        public SolidColorBrush TextBrush => IsActive ? _activeText : _inactiveText;

        public VisualizerCategoryTab(string name, int count, bool isActive)
        {
            EnsureBrushes();
            Name = name;
            DisplayText = $"{name.ToUpperInvariant()} ({count})";
            IsActive = isActive;
        }
    }

    public sealed class VisualizerPickerItem
    {
        public AudioFullscreenMode Mode { get; }
        public string Label { get; }
        public string Category { get; }
        public string Subtitle { get; }
        public bool IsCurrent { get; }
        public bool ShowCategoryTag { get; }

        public VisualizerPickerItem(AudioFullscreenMode mode, string label, string category, string subtitle, bool isCurrent, bool showCategoryTag)
        {
            Mode = mode;
            Label = label;
            Category = category;
            Subtitle = subtitle;
            IsCurrent = isCurrent;
            ShowCategoryTag = showCategoryTag;
        }
    }
}
