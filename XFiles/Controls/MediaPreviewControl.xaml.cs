using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Storage.Streams;
using Windows.System;
using Windows.UI.Core;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Media.Imaging;
using XFiles.Audio;
using XFiles.FileSystem;
using XFiles.Metadata;
using XFiles.Navigation;

namespace XFiles.Controls
{
    public sealed partial class MediaPreviewControl : UserControl
    {
        private DispatcherTimer _progressTimer;
        private readonly DispatchedHandler _progressUpdateHandler;
        private bool _isAudioMode;
        private bool _ownsAudioService;
        private string _currentFilePath;
        private string _currentMetadataKey;
        private Uri _currentSourceUri;
        private bool _isPlaying;
        private bool _isLoadingPlayback;

        private string _lastLoadedSource;
        private int _lastLoadedTrack = -1;

        // Network (SMB) context of the currently loaded remote media, if any.
        private string _currentNetworkShare;
        private string _currentNetworkPath;
        private IDisposable _currentRemoteStream;

        private void SetLoadingState(bool value)
        {
            _isLoadingPlayback = value;
            if (LoadingSpinner == null) return;
            LoadingSpinner.IsActive = value;
            LoadingSpinner.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
        }
        private bool _hasEnded;
        private MetadataGuesser _metadataGuesser;
        private CancellationTokenSource _metadataCts;
        private ArchiveBrowser _archiveBrowser = new ArchiveBrowser();

        /// <summary>
        /// Shares the page's archive browser so remote archives opened directly
        /// from an SMB stream (network drill-in) resolve in this control too —
        /// its default instance has an empty cache and would fail to open those.
        /// </summary>
        public void SetArchiveBrowser(ArchiveBrowser browser)
        {
            if (browser != null) _archiveBrowser = browser;
        }

        // Chiptune subsong state: which track of which source is loaded.
        private string _chiptuneSource;
        private int _chiptuneTrack;
        private int _chiptuneTrackCount = 1;
        private string _chiptuneTitle;

        // Generation of the audio load currently attached to the AudioLevelService
        // MediaOpened/MediaEnded/MediaFailed events. Used to discard stale events
        // from a superseded load (prevents a dead player state).
        private int _ownedAudioGen = -1;


        private MediaPlayer _sharedVideoPlayer;
        private bool _videoHandedOff;
        private bool _videoOpened;
        private bool _desiredPlaying;

        private MediaPlaybackItem _currentPlaybackItem;
        private List<SubtitleTrack> _currentSubtitleTracks = new List<SubtitleTrack>();
        private List<AudioTrackInfo> _currentAudioTracks = new List<AudioTrackInfo>();
        private int _currentSubtitleIndex = -1;
        private int _currentAudioIndex = -1;
        private TimeSpan _pendingSeekPosition;
        private bool _pendingAutoPlay;

        private MediaPlayer Player => _sharedVideoPlayer;
        private MediaPlaybackSession Session => _sharedVideoPlayer?.PlaybackSession;
        public MediaPlayer SharedVideoPlayer => _sharedVideoPlayer;
        public bool IsVideoHandedOff => _videoHandedOff;

        public bool IsAudioMode => _isAudioMode;
        public string CurrentFilePath => _currentFilePath;
        public bool IsFileLoaded(string filePath) => _currentFilePath == filePath;

        public bool IsNetworkFileLoaded(string share, string path) =>
            !string.IsNullOrEmpty(_currentNetworkPath) &&
            string.Equals(_currentNetworkShare, share, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(_currentNetworkPath, path, StringComparison.OrdinalIgnoreCase);

        public void SetNetworkContext(string share, string path)
        {
            _currentNetworkShare = share;
            _currentNetworkPath = path;
        }

        /// <summary>
        /// Chiptune subsong currently selected by the preview (used by the
        /// fullscreen player to continue track navigation).
        /// </summary>
        public string CurrentChiptuneSource => _chiptuneSource;
        public int CurrentChiptuneTrack => _chiptuneTrack;
        public int CurrentChiptuneTrackCount => _chiptuneTrackCount;
        public string CurrentChiptuneTitle => _chiptuneTitle ?? "";

        /// <summary>
        /// Select a specific chiptune subsong for the given source, so the next
        /// decode renders that track. Used when opening the fullscreen player from
        /// a drilled-in track list.
        /// </summary>
        public void SetChiptuneTrack(string source, int track)
        {
            _chiptuneSource = source;
            _chiptuneTrack = Math.Max(0, track);
        }

        public MediaPlaybackItem CurrentPlaybackItem => _currentPlaybackItem;
        public List<SubtitleTrack> CurrentSubtitleTracks => _currentSubtitleTracks;
        public List<AudioTrackInfo> CurrentAudioTracks => _currentAudioTracks;
        public int CurrentSubtitleTrackIndex => _currentSubtitleIndex;
        public int CurrentAudioTrackIndex => _currentAudioIndex;

        public TimeSpan CurrentPosition
        {
            get
            {
                if (_isAudioMode)
                    return AudioLevelService.Instance.Position;
                return Session?.Position ?? TimeSpan.Zero;
            }
        }

        public MediaPreviewControl()
        {
            this.InitializeComponent();
            this.Unloaded += OnUnloaded;
            _progressUpdateHandler = UpdateProgress;
            _metadataGuesser = new MetadataGuesser();
            _progressTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
            _progressTimer.Tick += OnProgressTimerTick;
            _sharedVideoPlayer = new MediaPlayer { AutoPlay = false };
            MediaPlayerElementControl.SetMediaPlayer(_sharedVideoPlayer);
            _sharedVideoPlayer.MediaOpened += OnMediaPlayerOpened;
            _sharedVideoPlayer.MediaEnded += OnMediaPlayerEnded;
            _sharedVideoPlayer.MediaFailed += OnMediaPlayerFailed;
        }

        public void SyncVolume(double volume)
        {
            var clamped = Math.Max(0.0, Math.Min(1.0, volume));
            if (_sharedVideoPlayer != null)
                _sharedVideoPlayer.Volume = clamped;
        }

        public void LoadFile(string filePath)
        {
            if (string.IsNullOrEmpty(filePath)) return;
            Log.Dbg("MediaPreviewControl.LoadFile: enter for {Path} (wasPlaying={WasPlaying})", filePath, _isPlaying);
            Stop();
            _hasEnded = false;
            ResetProgressUi();
            Log.Info("MediaPreviewControl: loading {Path}", filePath);

            _currentFilePath = filePath;
            _currentMetadataKey = filePath;
            string ext = Path.GetExtension(filePath);
            _isAudioMode = FilePreviewService.IsAudioFile(ext) || FilePreviewService.IsChiptuneFile(ext);
            Log.Dbg("MediaPreviewControl: ext={Ext} isAudio={IsAudio}", ext, _isAudioMode);

            if (_isAudioMode)
            {
                AudioInfoPanel.Visibility = Visibility.Visible;
                AlbumArtBorder.Visibility = Visibility.Collapsed;
                DefaultArtPanel.Visibility = Visibility.Visible;
                TitleText.Text = GetDisplayName(filePath);
                ArtistText.Text = "";
                ArtistText.Visibility = Visibility.Collapsed;
                AlbumText.Text = "";
                AlbumText.Visibility = Visibility.Collapsed;

                if (RetroAudioPlayer.IsChiptuneFile(filePath))
                {
                    _chiptuneSource = filePath;
                    _chiptuneTrack = 0;
                    _chiptuneTrackCount = 1;
                    _chiptuneTitle = null;
                }
                else
                {
                    _chiptuneSource = null;
                    _ = LoadMetadataAsync(filePath);
                }
            }
            else
            {
                if (!Uri.TryCreate(filePath, UriKind.Absolute, out _currentSourceUri))
                {
                    Log.Warn("MediaPreviewControl: skipping non-absolute path '{Path}'", filePath);
                    return;
                }
                AudioInfoPanel.Visibility = Visibility.Collapsed;
                _videoOpened = false;
                var source = MediaSource.CreateFromUri(_currentSourceUri);
                _currentPlaybackItem = new MediaPlaybackItem(source);
                Player.Source = _currentPlaybackItem;
            }

            _isPlaying = false;
            _desiredPlaying = false;
            _pendingSeekPosition = TimeSpan.Zero;
            _pendingAutoPlay = false;
            UpdatePlayPauseIcon();
            Visibility = Visibility.Visible;
        }

        /// <summary>
        /// Shows the embedded video surface immediately with a subtle loading indicator
        /// before the debounced MediaSource load completes (avoids blank-box stutter).
        /// </summary>
        public void ShowVideoPlaceholder()
        {
            if (_videoHandedOff) return;
            Stop();
            ResetProgressUi();
            _isAudioMode = false;
            AudioInfoPanel.Visibility = Visibility.Collapsed;
            _isPlaying = false;
            _desiredPlaying = false;
            UpdatePlayPauseIcon();
            Visibility = Visibility.Visible;
        }

        /// <summary>
        /// Loads a local video/audio file and restores a saved playback position
        /// and play/pause state once the media opens (used when toggling from
        /// fullscreen video back to embedded preview).
        /// </summary>
        public void LoadFileAt(string filePath, TimeSpan position, bool autoPlay)
        {
            LoadFile(filePath);
            if (_isAudioMode || Player.Source == null) return;
            _pendingSeekPosition = position;
            _pendingAutoPlay = autoPlay;
            if (autoPlay)
            {
                Player.Play();
                _isPlaying = true;
                _progressTimer.Start();
                UpdatePlayPauseIcon();
                PlayerStateChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        /// <summary>
        /// Load a remote (network) video straight from a stream — no local path.
        /// The stream is read on demand over SMB; playback starts as soon as the
        /// media pipeline has enough data. The caller owns the stream; it is
        /// disposed by the player when the source is replaced.
        /// </summary>
        public void LoadRemoteStream(Windows.Storage.Streams.IRandomAccessStream stream, string mimeType)
        {
            if (stream == null) return;
            Log.Dbg("MediaPreviewControl.LoadRemoteStream: enter mime={Mime} (wasPlaying={WasPlaying})", mimeType, _isPlaying);
            Stop();
            _hasEnded = false;
            ResetProgressUi();
            _currentFilePath = null;
            _currentMetadataKey = null;
            _isAudioMode = false;
            _chiptuneSource = null;
            _currentRemoteStream = stream as IDisposable;
            Log.Info("MediaPreviewControl: loading remote stream mime={Mime}", mimeType);

            _currentSourceUri = null;
            AudioInfoPanel.Visibility = Visibility.Collapsed;
            _videoOpened = false;
            try
            {
                var source = MediaSource.CreateFromStream(stream, mimeType);
                _currentPlaybackItem = new MediaPlaybackItem(source);
                Player.Source = _currentPlaybackItem;
            }
            catch (Exception ex)
            {
                Log.Warn("MediaPreviewControl.LoadRemoteStream: failed to create MediaSource: {Error}", ex.Message);
                SetLoadingState(false);
                return;
            }

            _isPlaying = false;
            _desiredPlaying = false;
            _pendingSeekPosition = TimeSpan.Zero;
            _pendingAutoPlay = false;
            UpdatePlayPauseIcon();
            Visibility = Visibility.Visible;
        }

        /// <summary>
        /// Loads a remote (network) video stream and restores a saved playback
        /// position and play/pause state once the media opens.
        /// </summary>
        public void LoadRemoteStreamAt(
            Windows.Storage.Streams.IRandomAccessStream stream, string mimeType,
            TimeSpan position, bool autoPlay)
        {
            LoadRemoteStream(stream, mimeType);
            if (Player.Source == null) return;
            _pendingSeekPosition = position;
            _pendingAutoPlay = autoPlay;
            if (autoPlay)
            {
                Player.Play();
                _isPlaying = true;
                _progressTimer.Start();
                UpdatePlayPauseIcon();
                PlayerStateChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        /// <summary>
        /// Load a remote (network) audio file from a stream into the inline
        /// AudioGraph player (VU meter, album-art placeholder). The graph plays the
        /// stream on demand; the caller owns the stream until playback begins.
        /// </summary>
        public async Task LoadRemoteAudio(
            Windows.Storage.Streams.IRandomAccessStream stream, string mimeType, string title, bool autoPlay = false,
            Func<System.IO.Stream> id3StreamFactory = null)
        {
            if (stream == null) return;
            Stop();
            ResetProgressUi();
            Log.Dbg("MediaPreviewControl.LoadRemoteAudio: enter mime={Mime}", mimeType);
            _currentRemoteStream = stream as IDisposable;

            _isAudioMode = true;
            _currentFilePath = null;
            _currentMetadataKey = title;
            _currentSourceUri = null;
            _chiptuneSource = null;
            _chiptuneTrack = 0;
            _chiptuneTrackCount = 1;
            _chiptuneTitle = null;

            AudioInfoPanel.Visibility = Visibility.Visible;
            AlbumArtBorder.Visibility = Visibility.Collapsed;
            DefaultArtPanel.Visibility = Visibility.Visible;
            TitleText.Text = string.IsNullOrEmpty(title) ? "Remote track" : title;
            ArtistText.Text = "";
            ArtistText.Visibility = Visibility.Collapsed;
            AlbumText.Text = "";
            AlbumText.Visibility = Visibility.Collapsed;

            _ownedAudioGen = ++_loadGeneration;
            AudioLevelService.Instance.MediaOpened -= OnAudioMediaOpened;
            AudioLevelService.Instance.MediaOpened += OnAudioMediaOpened;
            AudioLevelService.Instance.MediaEnded -= OnAudioMediaEnded;
            AudioLevelService.Instance.MediaEnded += OnAudioMediaEnded;
            AudioLevelService.Instance.MediaFailed -= OnAudioMediaFailed;
            AudioLevelService.Instance.MediaFailed += OnAudioMediaFailed;
#if AUDIO_ANALYSIS
            VuMeter.AttachService(AudioLevelService.Instance);
#endif
            _ownsAudioService = true;
            UpdatePlayPauseIcon();
            Visibility = Visibility.Visible;

            if (id3StreamFactory != null)
                _ = LoadMetadataAsync(title, id3StreamFactory);

            Log.Dbg("MediaPreviewControl.LoadRemoteAudio: calling PlayRemoteStreamAsync autoPlay={AutoPlay} streamType={StreamType}",
                autoPlay, stream?.GetType().Name ?? "null");
            await AudioLevelService.Instance.PlayRemoteStreamAsync(stream, mimeType, autoPlay: autoPlay);
            Log.Dbg("MediaPreviewControl.LoadRemoteAudio: PlayRemoteStreamAsync returned");
        }

        /// <summary>
        /// Load a specific chiptune subsong from a source (file or archive entry).
        /// Playback begins on the next play action, like regular audio files.
        /// </summary>
        public void LoadChiptuneTrack(string source, int track)
        {
            if (string.IsNullOrEmpty(source)) return;
            Log.Dbg("MediaPreviewControl.LoadChiptuneTrack: enter for {Source} track={Track} (wasPlaying={WasPlaying})", source, track, _isPlaying);

            // When the AudioGraph is already live (inline next/prev mid-playback),
            // skip the full teardown: SwapSourceAsync keeps the graph and swaps the
            // source node, avoiding the slow MF graph stop+recreate on Xbox.
            bool swap = _ownsAudioService && AudioLevelService.Instance.IsGraphLive;
            if (!swap)
                Stop();
            _hasEnded = false;

            _currentFilePath = source;
            _isAudioMode = true;
            _chiptuneSource = source;
            _chiptuneTrack = Math.Max(0, track);
            _chiptuneTitle = null;
            ResetProgressUi();

            AudioInfoPanel.Visibility = Visibility.Visible;
            AlbumArtBorder.Visibility = Visibility.Collapsed;
            DefaultArtPanel.Visibility = Visibility.Visible;
            TitleText.Text = GetDisplayName(source);
            ArtistText.Text = "";
            ArtistText.Visibility = Visibility.Collapsed;
            AlbumText.Text = "";
            AlbumText.Visibility = Visibility.Collapsed;

            _isPlaying = false;
            UpdatePlayPauseIcon();
            Visibility = Visibility.Visible;
        }

        private static string GetDisplayName(string filePath)
        {
            if (string.IsNullOrEmpty(filePath)) return filePath ?? "";
            if (RetroAudioPlayer.IsArchiveEntryPath(filePath))
            {
                // "archivePath|internalPath" — show the entry name, not the archive.
                int pipe = filePath.LastIndexOf('|');
                return Path.GetFileNameWithoutExtension(filePath.Substring(pipe + 1));
            }
            string name = Path.GetFileNameWithoutExtension(filePath);
            // Strip {32hex}_ prefix from NetworkCache filenames
            // e.g. "e497d46a29b546db94d07ae7a0dcd785_2000AD - Creatures" → "2000AD - Creatures"
            if (name.Length > 33 && name[32] == '_')
            {
                bool isHexPrefix = true;
                for (int i = 0; i < 32; i++)
                {
                    char c = name[i];
                    if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'))) { isHexPrefix = false; break; }
                }
                if (isHexPrefix) name = name.Substring(33);
            }
            return name;
        }

        public void LoadNextTrack(string filePath)
        {
            if (string.IsNullOrEmpty(filePath)) return;

            // Multi-track chiptune: advance to the next subsong of the same source.
            if (_chiptuneSource != null && _chiptuneTrackCount > 1 &&
                string.Equals(_chiptuneSource, filePath, StringComparison.OrdinalIgnoreCase))
            {
                int next = (_chiptuneTrack + 1) % _chiptuneTrackCount;
                Log.Info("MediaPreviewControl: chiptune next track {Next}/{Count} of {Path}", next + 1, _chiptuneTrackCount, filePath);
                LoadChiptuneTrack(_chiptuneSource, next);
                return;
            }

            string ext = Path.GetExtension(filePath);
            bool newIsAudio = FilePreviewService.IsAudioFile(ext) || FilePreviewService.IsChiptuneFile(ext);

            Log.Dbg("MediaPreviewControl.LoadNextTrack: enter for {Path} isAudio={IsAudio} wasPlaying={WasPlaying}", filePath, newIsAudio, _isPlaying);

            if (_isAudioMode != newIsAudio)
            {
                Log.Info("MediaPreviewControl: mode switch, full load for {Path}", filePath);
                LoadFile(filePath);
                return;
            }

            Log.Info("MediaPreviewControl: swapping source for {Path}", filePath);
            _loadGeneration++;
            _currentFilePath = filePath;
            _currentMetadataKey = filePath;
            _hasEnded = false;
            _isPlaying = false;
            ResetProgressUi();

            if (_isAudioMode)
            {
                AudioInfoPanel.Visibility = Visibility.Visible;
                AlbumArtBorder.Visibility = Visibility.Collapsed;
                DefaultArtPanel.Visibility = Visibility.Visible;
                TitleText.Text = Path.GetFileNameWithoutExtension(filePath);
                ArtistText.Text = "";
                ArtistText.Visibility = Visibility.Collapsed;
                AlbumText.Text = "";
                AlbumText.Visibility = Visibility.Collapsed;
                _ = LoadMetadataAsync(filePath);
                SetLoadingState(true);
                _ = AudioLevelService.Instance.SwapSourceAsync(filePath);
            }
            else
            {
                _currentSourceUri = new Uri(filePath);
                var source = MediaSource.CreateFromUri(_currentSourceUri);
                _currentPlaybackItem = new MediaPlaybackItem(source);
                Player.Pause();
                Player.Source = _currentPlaybackItem;
            }

            UpdatePlayPauseIcon();
            Visibility = Visibility.Visible;
            PlayerStateChanged?.Invoke(this, EventArgs.Empty);
        }

        public void ShowPlaceholder(string filePath)
        {
            if (string.IsNullOrEmpty(filePath)) return;
            Stop();
            ResetProgressUi();
            Log.Dbg("MediaPreviewControl: showing placeholder for {Path}", filePath);

            _isAudioMode = true;

            AudioInfoPanel.Visibility = Visibility.Visible;
            AlbumArtBorder.Visibility = Visibility.Collapsed;
            DefaultArtPanel.Visibility = Visibility.Visible;
            TitleText.Text = Path.GetFileNameWithoutExtension(filePath);
            ArtistText.Text = "";
            ArtistText.Visibility = Visibility.Collapsed;
            AlbumText.Text = "";
            AlbumText.Visibility = Visibility.Collapsed;

            _isPlaying = false;
            UpdatePlayPauseIcon();
            Visibility = Visibility.Visible;
        }

        private async Task StartAudioPlayback(string filePath)
        {
            Log.Info("MediaPreviewControl.StartAudioPlayback: starting for {Path}", filePath ?? "(null)");
            int gen = ++_loadGeneration;
            if (!string.IsNullOrEmpty(_lastLoadedSource) &&
                !string.Equals(_lastLoadedSource, filePath, StringComparison.OrdinalIgnoreCase))
            {
                // Free the native session lock held by the render of the track being
                // left, so the new decode does not wait for the orphaned render to
                // finish (that was the multi-second gap on next/prev).
                RetroAudioPlayer.CancelChiptuneRender(_lastLoadedSource, _lastLoadedTrack);
            }
            _lastLoadedSource = filePath;
            _lastLoadedTrack = _chiptuneTrack;
            ResetProgressUi();
            try
            {
                string playPath = filePath;
                bool chiptune = false;
                if (RetroAudioPlayer.IsChiptuneFile(filePath))
                {
                    chiptune = true;
                    playPath = await StartChiptuneStreamingAsync(filePath);
                    if (gen != _loadGeneration)
                    {
                        Log.Dbg("MediaPreviewControl.StartAudioPlayback: stale chiptune load (gen {Gen} != {Current}) — aborting", gen, _loadGeneration);
                        SetLoadingState(false);
                        return;
                    }
                    if (playPath == null)
                    {
                        Log.Warn("MediaPreviewControl: chiptune decode failed for {Path}", filePath);
                        AudioLevelService.Instance.Stop(); // swap path left the old track playing
                        SetLoadingState(false);
                        _isPlaying = false;
                        _progressTimer.Stop();
                        UpdatePlayPauseIcon();
                        PlayerStateChanged?.Invoke(this, EventArgs.Empty);
                        return;
                    }
                }

                _ownedAudioGen = gen;
                AudioLevelService.Instance.MediaOpened -= OnAudioMediaOpened;
                AudioLevelService.Instance.MediaOpened += OnAudioMediaOpened;
                AudioLevelService.Instance.MediaEnded -= OnAudioMediaEnded;
                AudioLevelService.Instance.MediaEnded += OnAudioMediaEnded;
                AudioLevelService.Instance.MediaFailed -= OnAudioMediaFailed;
                AudioLevelService.Instance.MediaFailed += OnAudioMediaFailed;
#if AUDIO_ANALYSIS
                VuMeter.AttachService(AudioLevelService.Instance);
#endif
                _ownsAudioService = true;
                if (AudioLevelService.Instance.IsGraphLive)
                    await AudioLevelService.Instance.SwapSourceAsync(playPath, forceStream: chiptune);
                else
                    await AudioLevelService.Instance.LoadAndPlay(playPath, forceStream: chiptune);
            }
            catch (Exception ex)
            {
                Log.Warn("Failed to start audio playback", ex);
                AudioLevelService.Instance.Stop();
                _isPlaying = false;
                _progressTimer.Stop();
                UpdatePlayPauseIcon();
                PlayerStateChanged?.Invoke(this, EventArgs.Empty);
            }
            finally
            {
                if (gen == _loadGeneration)
                    SetLoadingState(false);
            }
        }

        /// <summary>
        /// Decode a chiptune source to a cached WAV and return its path.
        /// Handles plain files and archive-entry addresses ("archive|internal").
        /// </summary>
        private async Task<string> PrepareChiptuneAsync(string source)
        {
            try
            {
                string ext = Path.GetExtension(source);
                byte[] data = await ReadChiptuneSourceAsync(source);

                var probe = RetroAudioPlayer.Probe(source, data, ext);
                if (probe != null)
                {
                    _chiptuneTrackCount = probe.TrackCount;
                    _chiptuneTitle = null;

                    if (_chiptuneSource != null && _chiptuneTrack >= 0 && _chiptuneTrack < probe.TrackCount &&
                        !string.IsNullOrEmpty(probe.Titles[_chiptuneTrack]))
                    {
                        _chiptuneTitle = probe.Titles[_chiptuneTrack];
                        TitleText.Text = _chiptuneTitle;
                    }
                }

                string wav = await RetroAudioPlayer.RenderToWavAsync(source, data, ext, _chiptuneTrack);
                return wav;
            }
            catch (Exception ex)
            {
                Log.Warn("MediaPreviewControl.PrepareChiptuneAsync failed for '{Path}': {Error}", source, ex.Message);
                return null;
            }
        }

        /// <summary>
        /// Decode a chiptune source to its cached WAV path. Returns immediately once
        /// enough audio exists to start streaming playback (the renderer keeps filling
        /// the cache file in the background), instead of waiting for the full render.
        /// Handles plain files and archive-entry addresses ("archive|internal").
        /// </summary>
        private async Task<string> StartChiptuneStreamingAsync(string source)
        {
            try
            {
                string ext = Path.GetExtension(source);
                byte[] data = await ReadChiptuneSourceAsync(source);

                var probe = RetroAudioPlayer.Probe(source, data, ext);
                if (probe != null)
                {
                    _chiptuneTrackCount = probe.TrackCount;
                    _chiptuneTitle = null;

                    if (_chiptuneSource != null && _chiptuneTrack >= 0 && _chiptuneTrack < probe.TrackCount &&
                        !string.IsNullOrEmpty(probe.Titles[_chiptuneTrack]))
                    {
                        _chiptuneTitle = probe.Titles[_chiptuneTrack];
                        TitleText.Text = _chiptuneTitle;
                    }
                }

                var handle = RetroAudioPlayer.StartChiptuneStream(source, data, ext, _chiptuneTrack);
                return await RetroAudioPlayer.WaitForStreamableWavAsync(handle);
            }
            catch (Exception ex)
            {
                Log.Warn("MediaPreviewControl.StartChiptuneStreamingAsync failed for '{Path}': {Error}", source, ex.Message);
                return null;
            }
        }

        /// <summary>
        /// Track count for a chiptune source — used to decide play-vs-drill-in on
        /// the confirm button. Returns 1 when the source cannot be probed.
        /// </summary>
        public async Task<int> GetChiptuneTrackCountAsync(string source)
        {
            try
            {
                if (string.IsNullOrEmpty(source) || !RetroAudioPlayer.IsChiptuneFile(source)) return 1;
                string ext = Path.GetExtension(source);
                byte[] data = await ReadChiptuneSourceAsync(source);
                var info = RetroAudioPlayer.Probe(source, data, ext);
                return info?.TrackCount ?? 1;
            }
            catch (Exception ex)
            {
                Log.Warn("MediaPreviewControl.GetChiptuneTrackCountAsync failed for '{Path}': {Error}", source, ex.Message);
                return 1;
            }
        }

        /// <summary>
        /// Decode a chiptune source to its cached WAV (for fullscreen playback).
        /// Uses the currently selected subsong when the source matches, else track 0.
        /// </summary>
        public async Task<string> GetChiptuneWavPathAsync(string source)
        {
            if (_chiptuneSource == null || !string.Equals(_chiptuneSource, source, StringComparison.OrdinalIgnoreCase))
            {
                _chiptuneSource = source;
                _chiptuneTrack = 0;
            }
            return await PrepareChiptuneAsync(source);
        }

        /// <summary>
        /// Streaming variant of <see cref="GetChiptuneWavPathAsync(string)"/>: returns
        /// as soon as enough audio exists to start playback, render continues in
        /// background.
        /// </summary>
        public async Task<string> GetChiptuneStreamingWavPathAsync(string source)
        {
            if (_chiptuneSource == null || !string.Equals(_chiptuneSource, source, StringComparison.OrdinalIgnoreCase))
            {
                _chiptuneSource = source;
                _chiptuneTrack = 0;
            }
            return await StartChiptuneStreamingAsync(source);
        }

        /// <summary>
        /// Decode a specific chiptune subsong to its cached WAV. Selects the track
        /// first so the probe/decoder render the right subsong.
        /// </summary>
        public async Task<string> GetChiptuneWavPathAsync(string source, int track)
        {
            _chiptuneSource = source;
            _chiptuneTrack = Math.Max(0, track);
            return await PrepareChiptuneAsync(source);
        }

        /// <summary>
        /// Streaming variant of <see cref="GetChiptuneWavPathAsync(string, int)"/>:
        /// returns the WAV path as soon as enough audio exists to start playback
        /// (the render continues filling the cache in the background). Used by the
        /// fullscreen player so PSF/USF starts in ~1s instead of after the full
        /// render.
        /// </summary>
        public async Task<string> GetChiptuneStreamingWavPathAsync(string source, int track)
        {
            _chiptuneSource = source;
            _chiptuneTrack = Math.Max(0, track);
            return await StartChiptuneStreamingAsync(source);
        }

        private async Task<byte[]> ReadChiptuneSourceAsync(string source)
        {
            if (RetroAudioPlayer.IsArchiveEntryPath(source))
            {
                int pipe = source.IndexOf('|');
                string archivePath = source.Substring(0, pipe);
                string internalPath = source.Substring(pipe + 1);

                using (var stream = _archiveBrowser.OpenEntryStream(archivePath, internalPath))
                {
                    if (stream == null)
                    {
                        Log.Warn("MediaPreviewControl: cannot open archive entry '{Archive}|{Internal}'", archivePath, internalPath);
                        return null;
                    }
                    using (var ms = new MemoryStream())
                    {
                        await stream.CopyToAsync(ms);
                        return ms.ToArray();
                    }
                }
            }
            return null;
        }

        private int _loadGeneration;

        public void StopPlayer()
        {
            _loadGeneration++;
            SetLoadingState(false);
            _ownedAudioGen = -1;
            ResetProgressUi();
            if (_isPlaying)
            {
                if (_isAudioMode)
                    AudioLevelService.Instance.Pause();
                else
                    Player.Pause();
                _isPlaying = false;
                _progressTimer.Stop();
                UpdatePlayPauseIcon();
                PlayerStateChanged?.Invoke(this, EventArgs.Empty);
            }
            if (_isAudioMode)
            {
                AudioLevelService.Instance.MediaOpened -= OnAudioMediaOpened;
                AudioLevelService.Instance.MediaEnded -= OnAudioMediaEnded;
                AudioLevelService.Instance.MediaFailed -= OnAudioMediaFailed;
                if (_ownsAudioService)
                {
                    AudioLevelService.Instance.Stop();
                    _ownsAudioService = false;
                }
#if AUDIO_ANALYSIS
                VuMeter.DetachService();
#endif
            }
            else if (!_videoHandedOff)
            {
                ReleaseVideoSource();
            }
            _desiredPlaying = false;
            _metadataCts?.Cancel();
            _metadataCts = null;
            _currentFilePath = null;
            _currentMetadataKey = null;
        }

        private void ReleaseVideoSource()
        {
            if (_sharedVideoPlayer == null) return;
            var oldItem = _currentPlaybackItem;
            _currentPlaybackItem = null;
            _videoOpened = false;
            try
            {
                _sharedVideoPlayer.Pause();
                if (_sharedVideoPlayer.Source != null)
                    _sharedVideoPlayer.Source = null;
            }
            catch (Exception ex)
            {
                Log.Dbg("MediaPreviewControl.ReleaseVideoSource: {Error}", ex.Message);
            }
            try { oldItem?.Source?.Dispose(); } catch { }
        }

        public sealed class VideoHandoffState
        {
            public MediaPlayer Player;
            public MediaPlaybackItem PlaybackItem;
            public bool WasPlaying;
            public bool IsOpened;
            public string FilePath;
            public string NetworkShare;
            public string NetworkPath;
            public IDisposable RemoteStreamOwnership;
        }

        public bool CanHandoffLocalVideo(string filePath)
        {
            if (_isAudioMode || _videoHandedOff || string.IsNullOrEmpty(filePath)) return false;
            if (_currentPlaybackItem == null || _sharedVideoPlayer?.Source == null) return false;
            return string.Equals(_currentFilePath, filePath, StringComparison.OrdinalIgnoreCase);
        }

        public bool CanHandoffNetworkVideo(string share, string path)
        {
            if (_isAudioMode || _videoHandedOff) return false;
            if (_currentPlaybackItem == null || _sharedVideoPlayer?.Source == null) return false;
            return IsNetworkFileLoaded(share, path);
        }

        /// <summary>
        /// Transfers the live MediaPlayer + active decoder directly to fullscreen
        /// WITHOUT pausing, stopping, seeking, or closing the file/SMB stream (0 ms handoff).
        /// </summary>
        public VideoHandoffState DetachVideoForFullscreenHandoff()
        {
            Log.Info("MediaPreviewControl.DetachVideoForFullscreenHandoff: live handoff (playing={Playing}, opened={Opened})",
                _isPlaying || _desiredPlaying, _videoOpened);

            var state = new VideoHandoffState
            {
                Player = _sharedVideoPlayer,
                PlaybackItem = _currentPlaybackItem,
                WasPlaying = _isPlaying || _desiredPlaying,
                IsOpened = _videoOpened,
                FilePath = _currentFilePath,
                NetworkShare = _currentNetworkShare,
                NetworkPath = _currentNetworkPath,
                RemoteStreamOwnership = _currentRemoteStream
            };

            _currentRemoteStream = null;
            _currentPlaybackItem = null;
            _videoHandedOff = true;
            _loadGeneration++;
            _progressTimer.Stop();
            SetLoadingState(false);

            _sharedVideoPlayer.MediaOpened -= OnMediaPlayerOpened;
            _sharedVideoPlayer.MediaEnded -= OnMediaPlayerEnded;
            _sharedVideoPlayer.MediaFailed -= OnMediaPlayerFailed;
            MediaPlayerElementControl.SetMediaPlayer(null);

            _isPlaying = false;
            _desiredPlaying = false;
            UpdatePlayPauseIcon();
            PlayerStateChanged?.Invoke(this, EventArgs.Empty);
            return state;
        }

        /// <summary>
        /// Detaches the shared MediaPlayer for a cold fullscreen open (clears any previous
        /// preview source first so both views always share a single MediaPlayer instance).
        /// </summary>
        public MediaPlayer DetachVideoPlayerForColdFullscreen()
        {
            if (!_videoHandedOff)
            {
                Stop();
                _sharedVideoPlayer.MediaOpened -= OnMediaPlayerOpened;
                _sharedVideoPlayer.MediaEnded -= OnMediaPlayerEnded;
                _sharedVideoPlayer.MediaFailed -= OnMediaPlayerFailed;
                MediaPlayerElementControl.SetMediaPlayer(null);
                _videoHandedOff = true;
            }
            return _sharedVideoPlayer;
        }

        /// <summary>
        /// Re-attaches the live shared MediaPlayer back from fullscreen to the embedded
        /// preview surface WITHOUT pausing, stopping, seeking, or re-opening the media.
        /// </summary>
        public void AttachVideoFromFullscreenHandoff(
            MediaPlaybackItem playbackItem,
            string filePath,
            string networkShare,
            string networkPath,
            IDisposable remoteStream,
            bool isPlaying)
        {
            Log.Info("MediaPreviewControl.AttachVideoFromFullscreenHandoff: live reverse handoff (playing={Playing}, net={IsNet})",
                isPlaying, !string.IsNullOrEmpty(networkPath));

            _loadGeneration++;
            _metadataCts?.Cancel();
            _metadataCts = null;
            _pendingSeekPosition = TimeSpan.Zero;
            _pendingAutoPlay = false;

            if (_isAudioMode && _ownsAudioService)
            {
                AudioLevelService.Instance.MediaOpened -= OnAudioMediaOpened;
                AudioLevelService.Instance.MediaEnded -= OnAudioMediaEnded;
                AudioLevelService.Instance.MediaFailed -= OnAudioMediaFailed;
                AudioLevelService.Instance.Stop();
                _ownsAudioService = false;
#if AUDIO_ANALYSIS
                VuMeter.DetachService();
#endif
            }

            DisposeCurrentRemoteStream();
            _currentRemoteStream = remoteStream;
            _currentPlaybackItem = playbackItem;
            _currentFilePath = filePath;
            _currentMetadataKey = filePath;
            _currentSourceUri = !string.IsNullOrEmpty(filePath) && Uri.TryCreate(filePath, UriKind.Absolute, out var uri)
                ? uri : null;
            _currentNetworkShare = networkShare;
            _currentNetworkPath = networkPath;
            _isAudioMode = false;
            _videoHandedOff = false;
            _videoOpened = true;
            _hasEnded = false;
            AudioInfoPanel.Visibility = Visibility.Collapsed;
            SetLoadingState(false);

            _sharedVideoPlayer.MediaOpened -= OnMediaPlayerOpened;
            _sharedVideoPlayer.MediaEnded -= OnMediaPlayerEnded;
            _sharedVideoPlayer.MediaFailed -= OnMediaPlayerFailed;
            _sharedVideoPlayer.MediaOpened += OnMediaPlayerOpened;
            _sharedVideoPlayer.MediaEnded += OnMediaPlayerEnded;
            _sharedVideoPlayer.MediaFailed += OnMediaPlayerFailed;
            MediaPlayerElementControl.SetMediaPlayer(_sharedVideoPlayer);

            _isPlaying = isPlaying;
            _desiredPlaying = isPlaying;
            UpdatePlayPauseIcon();
            Visibility = Visibility.Visible;
            UpdateProgress();
            EnumeratePreviewTracks();
            if (_isPlaying)
                _progressTimer.Start();
            else
                _progressTimer.Stop();

            PlayerStateChanged?.Invoke(this, EventArgs.Empty);
        }

        /// <summary>
        /// Reclaims the shared MediaPlayer after fullscreen closes without restoring a video.
        /// </summary>
        public void ReclaimSharedVideoPlayer()
        {
            if (!_videoHandedOff) return;
            _videoHandedOff = false;
            _videoOpened = false;
            _sharedVideoPlayer.MediaOpened -= OnMediaPlayerOpened;
            _sharedVideoPlayer.MediaEnded -= OnMediaPlayerEnded;
            _sharedVideoPlayer.MediaFailed -= OnMediaPlayerFailed;
            _sharedVideoPlayer.MediaOpened += OnMediaPlayerOpened;
            _sharedVideoPlayer.MediaEnded += OnMediaPlayerEnded;
            _sharedVideoPlayer.MediaFailed += OnMediaPlayerFailed;
            MediaPlayerElementControl.SetMediaPlayer(_sharedVideoPlayer);
        }

        public sealed class AudioHandoffState
        {
            public bool WasPlaying;
            public string Title;
            public string Artist;
            public string Album;
            public ImageSource AlbumArt;
            public bool HasAlbumArt;
            public string ChiptuneSource;
            public int ChiptuneTrack;
            public int ChiptuneTrackCount;
            public IDisposable RemoteStreamOwnership;
        }

        /// <summary>
        /// True when the inline preview already has this exact local/chiptune audio track
        /// loaded on AudioLevelService.Instance so fullscreen can take over with zero gap.
        /// </summary>
        public bool CanHandoffLocalAudio(string filePath, int chiptuneTrack = -1)
        {
            if (!_isAudioMode || !_ownsAudioService || _isLoadingPlayback || string.IsNullOrEmpty(filePath))
                return false;
            if (!AudioLevelService.Instance.IsGraphLive || !AudioLevelService.Instance.IsFileLoaded)
                return false;
            if (!string.Equals(_lastLoadedSource, filePath, StringComparison.OrdinalIgnoreCase))
                return false;
            if (chiptuneTrack >= 0 && _lastLoadedTrack != chiptuneTrack)
                return false;
            return true;
        }

        /// <summary>
        /// True when the inline preview already has this exact remote network audio stream
        /// loaded on AudioLevelService.Instance so fullscreen can take over with zero reconnect.
        /// </summary>
        public bool CanHandoffNetworkAudio(string share, string path)
        {
            if (!_isAudioMode || !_ownsAudioService || _isLoadingPlayback)
                return false;
            if (!AudioLevelService.Instance.IsGraphLive || !AudioLevelService.Instance.IsFileLoaded)
                return false;
            return IsNetworkFileLoaded(share, path);
        }

        /// <summary>
        /// Transfers live AudioLevelService ownership + already-loaded metadata/album art
        /// to the fullscreen player WITHOUT stopping or tearing down the AudioGraph.
        /// </summary>
        public AudioHandoffState DetachForFullscreenHandoff()
        {
            Log.Info("MediaPreviewControl.DetachForFullscreenHandoff: live handoff (playing={Playing})",
                AudioLevelService.Instance.IsPlaying);

            var state = new AudioHandoffState
            {
                WasPlaying = AudioLevelService.Instance.IsPlaying,
                Title = TitleText?.Text ?? "",
                Artist = ArtistText?.Visibility == Visibility.Visible ? (ArtistText.Text ?? "") : "",
                Album = AlbumText?.Visibility == Visibility.Visible ? (AlbumText.Text ?? "") : "",
                AlbumArt = AlbumArtImage?.Source,
                HasAlbumArt = AlbumArtBorder?.Visibility == Visibility.Visible && AlbumArtImage?.Source != null,
                ChiptuneSource = _chiptuneSource,
                ChiptuneTrack = _chiptuneTrack,
                ChiptuneTrackCount = Math.Max(1, _chiptuneTrackCount),
                RemoteStreamOwnership = _currentRemoteStream
            };

            // Transfer remote stream ownership so Stop() won't close the live stream.
            _currentRemoteStream = null;
            _loadGeneration++;
            _ownedAudioGen = -1;
            _progressTimer.Stop();
            _metadataCts?.Cancel();
            _metadataCts = null;

            AudioLevelService.Instance.MediaOpened -= OnAudioMediaOpened;
            AudioLevelService.Instance.MediaEnded -= OnAudioMediaEnded;
            AudioLevelService.Instance.MediaFailed -= OnAudioMediaFailed;
#if AUDIO_ANALYSIS
            VuMeter.DetachService();
#endif
            _ownsAudioService = false;
            _isPlaying = false;
            UpdatePlayPauseIcon();
            PlayerStateChanged?.Invoke(this, EventArgs.Empty);
            return state;
        }

        /// <summary>
        /// Takes ownership of the already-live AudioLevelService playback back from
        /// fullscreen audio WITHOUT stopping or tearing down the AudioGraph (zero gap).
        /// </summary>
        public void AttachFromFullscreenHandoff(
            string filePath, string networkShare, string networkPath, AudioHandoffState handoff)
        {
            if (handoff == null) return;
            Log.Info("MediaPreviewControl.AttachFromFullscreenHandoff: live reverse handoff (playing={Playing}, net={IsNet})",
                AudioLevelService.Instance.IsPlaying, !string.IsNullOrEmpty(networkPath));

            _loadGeneration++;
            _ownedAudioGen = _loadGeneration;
            _metadataCts?.Cancel();
            _metadataCts = null;
            _pendingSeekPosition = TimeSpan.Zero;
            _pendingAutoPlay = false;

            if (!_isAudioMode && Player?.Source != null)
            {
                Player.Pause();
                Player.Source = null;
            }
            DisposeCurrentRemoteStream();
            _currentRemoteStream = handoff.RemoteStreamOwnership;

            _currentNetworkShare = networkShare;
            _currentNetworkPath = networkPath;
            _currentFilePath = filePath;
            _currentMetadataKey = !string.IsNullOrEmpty(filePath) ? filePath : handoff.Title;
            _currentSourceUri = null;
            _isAudioMode = true;
            _ownsAudioService = true;
            _hasEnded = false;
            SetLoadingState(false);

            _chiptuneSource = handoff.ChiptuneSource;
            _chiptuneTrack = handoff.ChiptuneTrack;
            _chiptuneTrackCount = Math.Max(1, handoff.ChiptuneTrackCount);
            _lastLoadedSource = !string.IsNullOrEmpty(handoff.ChiptuneSource) ? handoff.ChiptuneSource : filePath;
            _lastLoadedTrack = !string.IsNullOrEmpty(handoff.ChiptuneSource) ? handoff.ChiptuneTrack : -1;

            AudioInfoPanel.Visibility = Visibility.Visible;
            TitleText.Text = !string.IsNullOrEmpty(handoff.Title)
                ? handoff.Title
                : (!string.IsNullOrEmpty(filePath) ? GetDisplayName(filePath) : "Remote track");
            ArtistText.Text = handoff.Artist ?? "";
            ArtistText.Visibility = string.IsNullOrEmpty(handoff.Artist) ? Visibility.Collapsed : Visibility.Visible;
            AlbumText.Text = handoff.Album ?? "";
            AlbumText.Visibility = string.IsNullOrEmpty(handoff.Album) ? Visibility.Collapsed : Visibility.Visible;

            if (handoff.HasAlbumArt && handoff.AlbumArt != null)
            {
                AlbumArtImage.Source = handoff.AlbumArt;
                AlbumArtBorder.Visibility = Visibility.Visible;
                DefaultArtPanel.Visibility = Visibility.Collapsed;
            }
            else
            {
                AlbumArtImage.Source = null;
                AlbumArtBorder.Visibility = Visibility.Collapsed;
                DefaultArtPanel.Visibility = Visibility.Visible;
            }

            AudioLevelService.Instance.MediaOpened -= OnAudioMediaOpened;
            AudioLevelService.Instance.MediaOpened += OnAudioMediaOpened;
            AudioLevelService.Instance.MediaEnded -= OnAudioMediaEnded;
            AudioLevelService.Instance.MediaEnded += OnAudioMediaEnded;
            AudioLevelService.Instance.MediaFailed -= OnAudioMediaFailed;
            AudioLevelService.Instance.MediaFailed += OnAudioMediaFailed;
#if AUDIO_ANALYSIS
            VuMeter.AttachService(AudioLevelService.Instance);
#endif
            _isPlaying = AudioLevelService.Instance.IsPlaying;
            UpdatePlayPauseIcon();
            Visibility = Visibility.Visible;
            UpdateProgress();
            if (_isPlaying)
                _progressTimer.Start();
            else
                _progressTimer.Stop();

            PlayerStateChanged?.Invoke(this, EventArgs.Empty);
        }

        public void Stop()
		{
			_loadGeneration++;
			// Fast path: HideAllPreviewPanels calls Stop() on selection changes.
			// When no media is loaded or playing, skip WinRT MediaPlayer COM calls,
			// XAML mutations, and PlayerStateChanged dispatch to keep D-pad instant.
			if (!_isPlaying && !_isAudioMode && !_ownsAudioService
				&& _currentSourceUri == null && _currentFilePath == null
				&& _currentRemoteStream == null && _metadataCts == null
				&& Visibility == Visibility.Collapsed && Player?.Source == null)
			{
				return;
			}

			SetLoadingState(false);
			_ownedAudioGen = -1;
			_progressTimer.Stop();
			_metadataCts?.Cancel();
			_metadataCts = null;
			if (_isAudioMode)
			{
				AudioLevelService.Instance.MediaOpened -= OnAudioMediaOpened;
				AudioLevelService.Instance.MediaEnded -= OnAudioMediaEnded;
				AudioLevelService.Instance.MediaFailed -= OnAudioMediaFailed;
				if (_ownsAudioService)
				{
					AudioLevelService.Instance.Stop();
					_ownsAudioService = false;
				}
#if AUDIO_ANALYSIS
				VuMeter.DetachService();
#endif
			}
			else if (!_videoHandedOff)
			{
				ReleaseVideoSource();
			}
			DisposeCurrentRemoteStream();
            _currentSourceUri = null;
            _currentFilePath = null;
            _currentMetadataKey = null;
            _currentNetworkShare = null;
            _currentNetworkPath = null;
            _pendingSeekPosition = TimeSpan.Zero;
            _pendingAutoPlay = false;
            _isPlaying = false;
            _desiredPlaying = false;
            _isAudioMode = false;
            UpdatePlayPauseIcon();
            ClearMetadata();
            Visibility = Visibility.Collapsed;
            PlayerStateChanged?.Invoke(this, EventArgs.Empty);
        }

        private void DisposeCurrentRemoteStream()
        {
            if (_currentRemoteStream != null)
            {
                try { _currentRemoteStream.Dispose(); } catch { }
                _currentRemoteStream = null;
            }
        }

        public event EventHandler PlayerStateChanged;
        public event EventHandler AudioTrackEnded;
        public event EventHandler VideoTrackEnded;

        public bool IsPlayerActive => _isPlaying;

        public void SeekTo(TimeSpan position)
        {
            if (Session != null)
                Session.Position = position;
        }

        public void SelectSubtitleTrack(int index)
        {
            _currentSubtitleIndex = index;
        }

        public void SwitchAudioTrack(int trackIndex)
        {
            if (_isAudioMode) return;
            if (_currentPlaybackItem == null) return;
            if (trackIndex < 0 || trackIndex >= _currentPlaybackItem.AudioTracks.Count)
            {
                Log.Warn("MediaPreviewControl.SwitchAudioTrack: trackIndex {Index} out of range (count={Count})",
                    trackIndex, _currentPlaybackItem.AudioTracks.Count);
                return;
            }

            Log.Info("MediaPreviewControl.SwitchAudioTrack: switching to track {Index}", trackIndex);
            _currentPlaybackItem.AudioTracks.SelectedIndex = trackIndex;
            _currentAudioIndex = trackIndex;

            var pos = Session.Position;
            Player.Pause();
            Session.Position = pos;
            if (_isPlaying)
                Player.Play();
        }

        private void BeginPlaybackLoad()
        {
            if (_isLoadingPlayback) return;
            if (string.IsNullOrEmpty(_currentFilePath)) return;
            SetLoadingState(true);
            _hasEnded = false;
            _isPlaying = true;
            UpdatePlayPauseIcon();
            _progressTimer.Start();
            PlayerStateChanged?.Invoke(this, EventArgs.Empty);
            _ = StartAudioPlayback(_currentFilePath);
        }

        public void TogglePlayPause()
        {
            if (_isAudioMode)
            {
                if (string.IsNullOrEmpty(_currentFilePath))
                {
                    // Remote (network) audio: the graph was prepared load-only —
                    // toggling starts/stops the AudioGraph playback.
                    if (!AudioLevelService.Instance.IsGraphLive || !AudioLevelService.Instance.IsFileLoaded) return;
                    AudioLevelService.Instance.TogglePlayPause();
                    _isPlaying = AudioLevelService.Instance.IsPlaying;
                    if (_isPlaying) _hasEnded = false;
                }
                else
                {
                    bool sourceChanged =
                        !string.Equals(_currentFilePath, _lastLoadedSource, StringComparison.OrdinalIgnoreCase) ||
                        _chiptuneTrack != _lastLoadedTrack;
                    if ((!AudioLevelService.Instance.IsFileLoaded || sourceChanged) && !_isLoadingPlayback)
                    {
                        BeginPlaybackLoad();
                        return;
                    }
                    if (_isLoadingPlayback) return;
                    AudioLevelService.Instance.TogglePlayPause();
                    _isPlaying = AudioLevelService.Instance.IsPlaying;
                    if (_isPlaying) _hasEnded = false;
                }
            }
            else
            {
                if (_videoHandedOff || Player?.Source == null) return;
                if (_isPlaying)
                {
                    Player.Pause();
                    _isPlaying = false;
                    _desiredPlaying = false;
                    SetLoadingState(false);
                }
                else
                {
                    _hasEnded = false;
                    _isPlaying = true;
                    _desiredPlaying = true;
                    if (!_videoOpened) SetLoadingState(true);
                    Player.Play();
                }
            }

            if (_isPlaying)
                _progressTimer.Start();
            else
                _progressTimer.Stop();

            UpdatePlayPauseIcon();
            PlayerStateChanged?.Invoke(this, EventArgs.Empty);
        }

        private void UpdatePlayPauseIcon()
        {
            PlayPauseIcon.Glyph = _isPlaying ? "\uE769" : "\uE768";
        }

        private async Task LoadMetadataAsync(string filePath, Func<System.IO.Stream> id3StreamFactory = null)
        {
            Log.Dbg("Metadata: starting async load for {Path}", filePath);
            _metadataCts?.Cancel();
            var cts = new CancellationTokenSource();
            _metadataCts = cts;
            try
            {
                _metadataGuesser.SetInternetAvailable(true);
                var match = id3StreamFactory != null
                    ? await _metadataGuesser.ResolveStreamAsync(filePath, id3StreamFactory, cts.Token)
                    : await _metadataGuesser.ResolveAsync(filePath, cts.Token);
                var tag = match?.Metadata;
                Log.Dbg("Metadata: source={Source} score={Score:F2} title={Title} artist={Artist} album={Album}",
                    match?.Source, match?.Confidence, tag?.Title, tag?.Artist, tag?.Album);

                if (cts.IsCancellationRequested || _currentMetadataKey != filePath)
                {
                    Log.Info("Metadata: stale/cancelled result for {Path}, discarding", filePath);
                    return;
                }

                bool hasArt = tag?.HasAlbumArt == true;
                if (hasArt)
                {
                    AlbumArtBorder.Visibility = Visibility.Visible;
                    DefaultArtPanel.Visibility = Visibility.Collapsed;
                    await LoadAlbumArtAsync(tag.AlbumArt);
                }

                if (tag?.HasTitle == true)
                    TitleText.Text = tag.Title;
                if (tag?.HasArtist == true)
                {
                    ArtistText.Text = tag.Artist;
                    ArtistText.Visibility = Visibility.Visible;
                }
                if (tag?.HasAlbum == true)
                {
                    AlbumText.Text = tag.Album;
                    AlbumText.Visibility = Visibility.Visible;
                }

                Log.Dbg("Metadata: applied title={Title} artist={Artist} album={Album} art={HasArt}",
                    tag?.Title, tag?.Artist, tag?.Album, hasArt);
            }
            catch (Exception ex)
            {
                Log.Warn("Metadata: failed to load for {Path}", filePath, ex);
            }
        }

        private async Task LoadAlbumArtAsync(byte[] imageData)
        {
            try
            {
                var bitmap = new BitmapImage();
                using (var stream = new InMemoryRandomAccessStream())
                {
                    await stream.WriteAsync(imageData.AsBuffer());
                    stream.Seek(0);
                    await bitmap.SetSourceAsync(stream);
                }
                AlbumArtImage.Source = bitmap;
            }
            catch (Exception ex)
            {
                Log.Warn("Failed to load album art", ex);
                AlbumArtBorder.Visibility = Visibility.Collapsed;
                DefaultArtPanel.Visibility = Visibility.Visible;
            }
        }

        private void ClearMetadata()
        {
            AudioInfoPanel.Visibility = Visibility.Collapsed;
            AlbumArtImage.Source = null;
            AlbumArtBorder.Visibility = Visibility.Collapsed;
            DefaultArtPanel.Visibility = Visibility.Collapsed;
            TitleText.Text = "";
            ArtistText.Text = "";
            AlbumText.Text = "";
        }

        private async void OnAudioMediaOpened(object sender, EventArgs args)
        {
            await Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Normal, () =>
            {
                if (_ownedAudioGen != _loadGeneration)
                {
                    Log.Dbg("MediaPreviewControl: stale media-opened event (gen {Gen} != {Current}) — ignoring", _ownedAudioGen, _loadGeneration);
                    return;
                }
                Log.Info("AudioLevelService: media opened — starting playback state");
                SetLoadingState(false);
                _isPlaying = true;
                UpdatePlayPauseIcon();
                _progressTimer.Start();
                UpdateProgress();
                PlayerStateChanged?.Invoke(this, EventArgs.Empty);
            });
        }

        private async void OnAudioMediaEnded(object sender, EventArgs args)
        {
            await Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Normal, () =>
            {
                if (_isLoadingPlayback)
                {
                    // The old track hit EOF because its render was cancelled when we
                    // navigated; a new track is about to swap in. Ignoring prevents
                    // the premature auto-advance cascade.
                    Log.Dbg("MediaPreview: old track ended while a new load is pending — ignoring");
                    return;
                }
                Log.Info("MediaPreview: {File} — audio ended, cleaning up, firing AudioTrackEnded", _currentFilePath ?? "(null)");
                AudioLevelService.Instance.Stop();
#if AUDIO_ANALYSIS
                VuMeter.DetachService();
#endif
                _isPlaying = false;
                SetLoadingState(false);
                UpdatePlayPauseIcon();
                _progressTimer.Stop();
                ProgressSlider.Value = 100;
                PlayerStateChanged?.Invoke(this, EventArgs.Empty);
                AudioTrackEnded?.Invoke(this, EventArgs.Empty);
            });
        }

        private async void OnAudioMediaFailed(object sender, EventArgs args)
        {
            await Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Normal, () =>
            {
                if (_isLoadingPlayback)
                {
                    Log.Dbg("MediaPreview: old track failed while a new load is pending — ignoring");
                    return;
                }
                Log.Warn("AudioLevelService media failed — cleaning up");
                AudioLevelService.Instance.Stop();
#if AUDIO_ANALYSIS
                VuMeter.DetachService();
#endif
                _isPlaying = false;
                SetLoadingState(false);
                _progressTimer.Stop();
                UpdatePlayPauseIcon();
                PlayerStateChanged?.Invoke(this, EventArgs.Empty);
            });
        }

        private async void OnMediaPlayerOpened(Windows.Media.Playback.MediaPlayer sender, object args)
        {
            await Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Normal, () =>
            {
                if (_videoHandedOff) return;
                var session = Session;
                if (session == null) return;
                _videoOpened = true;
                SetLoadingState(false);
                Log.Verb("Media opened: {Duration} desiredPlay={Desired}", session.NaturalDuration, _desiredPlaying);

                if (_pendingSeekPosition > TimeSpan.Zero)
                {
                    session.Position = _pendingSeekPosition;
                    _pendingSeekPosition = TimeSpan.Zero;
                    Log.Verb("MediaPreviewControl.OnMediaPlayerOpened: restored position {Pos}", session.Position);
                }

                if (_pendingAutoPlay || _desiredPlaying)
                {
                    _pendingAutoPlay = false;
                    if (session.PlaybackState != Windows.Media.Playback.MediaPlaybackState.Playing)
                        Player.Play();
                    _isPlaying = true;
                }
                else
                {
                    _isPlaying = session.PlaybackState == Windows.Media.Playback.MediaPlaybackState.Playing;
                }

                UpdatePlayPauseIcon();
                if (_isPlaying)
                    _progressTimer.Start();
                else
                    _progressTimer.Stop();
                UpdateProgress();
                EnumeratePreviewTracks();

                PlayerStateChanged?.Invoke(this, EventArgs.Empty);
            });
        }

        private void EnumeratePreviewTracks()
        {
            _currentSubtitleTracks.Clear();
            _currentAudioTracks.Clear();
            _currentSubtitleIndex = -1;
            _currentAudioIndex = -1;

            if (_currentPlaybackItem == null) return;

            int subCount = 0;
            for (int i = 0; i < _currentPlaybackItem.TimedMetadataTracks.Count; i++)
            {
                var track = _currentPlaybackItem.TimedMetadataTracks[i];
                if (track.TimedMetadataKind == Windows.Media.Core.TimedMetadataKind.Subtitle)
                {
                    string lang = track.Language ?? "Unknown";
                    _currentSubtitleTracks.Add(new SubtitleTrack
                    {
                        Language = lang,
                        Title = track.Label ?? lang,
                        EmbeddedIndex = subCount,
                        IsExternal = false
                    });
                    subCount++;
                }
            }

            for (int i = 0; i < _currentPlaybackItem.AudioTracks.Count; i++)
            {
                var track = _currentPlaybackItem.AudioTracks[i];
                string lang = track.Language ?? "Unknown";
                _currentAudioTracks.Add(new AudioTrackInfo
                {
                    Language = lang,
                    Title = track.Label ?? lang,
                    Index = i
                });
            }

            _currentAudioIndex = (int)_currentPlaybackItem.AudioTracks.SelectedIndex;

            Log.Dbg("EnumeratePreviewTracks: {SubCount} subtitle, {AudioCount} audio",
                _currentSubtitleTracks.Count, _currentAudioTracks.Count);
        }

        private async void OnMediaPlayerEnded(Windows.Media.Playback.MediaPlayer sender, object args)
        {
            await Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Normal, () =>
            {
                Log.Info("MediaPreview: {File} — video ended, firing VideoTrackEnded", _currentFilePath ?? "(null)");
                _isPlaying = false;
                UpdatePlayPauseIcon();
                _progressTimer.Stop();
                ProgressSlider.Value = 100;
                VideoTrackEnded?.Invoke(this, EventArgs.Empty);
            });
        }

        private async void OnMediaPlayerFailed(Windows.Media.Playback.MediaPlayer sender, Windows.Media.Playback.MediaPlayerFailedEventArgs args)
        {
            var error = args.Error;
            var hresult = args.ExtendedErrorCode;
            await Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Normal, () =>
            {
                Log.Warn("Media preview failed: {Error} {HResult}", error.ToString(), hresult);
                _isPlaying = false;
                _progressTimer.Stop();
                UpdatePlayPauseIcon();
                SetLoadingState(false);
            });
        }

        private void OnProgressTimerTick(object sender, object e)
        {
            _ = Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Low, _progressUpdateHandler);
        }

        /// <summary>
        /// Zero the progress display when a new track starts loading. Without this,
        /// the bar keeps the previous track's position during the chiptune decode
        /// window (AudioLevelService still reports the old node), so the player
        /// looks like it resumed mid-song.
        /// </summary>
        private void ResetProgressUi()
        {
            ProgressSlider.Value = 0;
            TimeText.Text = "0:00 / 0:00";
        }

        private void UpdateProgress()
        {
            TimeSpan total;
            TimeSpan current;

            if (_isAudioMode && AudioLevelService.Instance.IsFileLoaded)
            {
                total = AudioLevelService.Instance.Duration;
                current = AudioLevelService.Instance.Position;
            }
            else if (Session != null)
            {
                total = Session.NaturalDuration;
                current = Session.Position;
            }
            else
            {
                return;
            }

            if (total.TotalSeconds > 0)
            {
                double pct = Math.Max(0, Math.Min(100, (current.TotalSeconds / total.TotalSeconds) * 100));
                ProgressSlider.Value = pct;
                TimeText.Text = $"{FormatTime(current)} / {FormatTime(total)}";

                // End-of-playback detection: fires once when position reaches end
                if (_isPlaying && !_hasEnded && current >= total - TimeSpan.FromSeconds(0.5))
                {
                    _hasEnded = true;
                    Log.Info("MediaPreview: {File} — position reached end ({Current}/{Total}), firing ended event", _currentFilePath ?? "(null)", current, total);
                    _isPlaying = false;
                    UpdatePlayPauseIcon();
                    _progressTimer.Stop();
                    ProgressSlider.Value = 100;
                    PlayerStateChanged?.Invoke(this, EventArgs.Empty);
                if (_isAudioMode)
                {
                    AudioLevelService.Instance.Stop();
#if AUDIO_ANALYSIS
                    VuMeter.DetachService();
#endif
                    AudioTrackEnded?.Invoke(this, EventArgs.Empty);
                }
                else
                {
                    VideoTrackEnded?.Invoke(this, EventArgs.Empty);
                }
                }
            }
        }

        private void OnVideoPointerPressed(object sender, PointerRoutedEventArgs e)
        {
            if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
                TogglePlayPause();
        }

        private static string FormatTime(TimeSpan ts)
        {
            if (ts.TotalHours >= 1)
                return $"{(int)ts.TotalHours}:{ts.Minutes:D2}:{ts.Seconds:D2}";
            return $"{ts.Minutes}:{ts.Seconds:D2}";
        }

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            _progressTimer.Stop();
            _progressTimer.Tick -= OnProgressTimerTick;
            if (_sharedVideoPlayer != null)
            {
                _sharedVideoPlayer.MediaOpened -= OnMediaPlayerOpened;
                _sharedVideoPlayer.MediaEnded -= OnMediaPlayerEnded;
                _sharedVideoPlayer.MediaFailed -= OnMediaPlayerFailed;
                MediaPlayerElementControl.SetMediaPlayer(null);
                try { _sharedVideoPlayer.Dispose(); } catch { }
                _sharedVideoPlayer = null;
            }
            _currentPlaybackItem?.Source?.Dispose();
            _currentPlaybackItem = null;
            DisposeCurrentRemoteStream();
            _metadataCts?.Cancel();
            _metadataCts?.Dispose();
            _metadataCts = null;
            AudioLevelService.Instance.MediaOpened -= OnAudioMediaOpened;
            AudioLevelService.Instance.MediaEnded -= OnAudioMediaEnded;
            AudioLevelService.Instance.MediaFailed -= OnAudioMediaFailed;
        }

        public void HandleButton(VirtualKey key)
        {
            switch (key)
            {
                case VirtualKey.GamepadA:
                case VirtualKey.Space:
                    TogglePlayPause();
                    break;
            }
        }

        public void Seek(TimeSpan offset)
        {
            if (_isAudioMode && AudioLevelService.Instance.IsFileLoaded)
            {
                var total = AudioLevelService.Instance.Duration;
                var newPos = AudioLevelService.Instance.Position + offset;
                if (newPos < TimeSpan.Zero) newPos = TimeSpan.Zero;
                if (total.TotalSeconds > 0 && newPos > total) newPos = total;
                AudioLevelService.Instance.Seek(newPos);
            }
            else if (Session != null && Player.Source != null)
            {
                var total = Session.NaturalDuration;
                var newPos = Session.Position + offset;
                if (newPos < TimeSpan.Zero) newPos = TimeSpan.Zero;
                if (total.TotalSeconds > 0 && newPos > total) newPos = total;
                Session.Position = newPos;
            }
            UpdateProgress();
        }

        public void SetVolume(double volume)
        {
            var clamped = Math.Max(0.0, Math.Min(1.0, volume));
            if (_isAudioMode)
            {
                AudioLevelService.Instance?.SetVolume(clamped);
            }
            else
            {
                Player.Volume = clamped;
            }
            // Persist for next session
            _ = Settings.XFilesSettings.SetMediaVolumeAsync((int)(clamped * 100));
        }

        public async Task OpenFullscreen()
        {
            if (_isAudioMode && AudioLevelService.Instance.IsFileLoaded)
            {
                var page = VisualTreeHelper.GetParent(this) as FrameworkElement;
                while (page != null && !(page is MillerColumnsPage))
                    page = VisualTreeHelper.GetParent(page) as FrameworkElement;
                if (page is MillerColumnsPage millerPage)
                {
                    var filePath = _currentFilePath;
                    var position = AudioLevelService.Instance.Position;
                    int chipTrack = RetroAudioPlayer.IsChiptuneFile(filePath)
                        ? _chiptuneTrack
                        : -1;
                    StopPlayer();
                    PlayerStateChanged?.Invoke(this, EventArgs.Empty);
                    await millerPage.OpenFullscreenForFile(filePath, position, chipTrack);
                }
            }
            else if (_currentSourceUri != null)
            {
                var page = VisualTreeHelper.GetParent(this) as FrameworkElement;
                while (page != null && !(page is MillerColumnsPage))
                    page = VisualTreeHelper.GetParent(page) as FrameworkElement;
                if (page is MillerColumnsPage millerPage)
                {
                    bool isVideo = Session.NaturalVideoHeight > 0;
                    var source = _currentSourceUri;
                    var position = Session.Position;
                    StopPlayer();
                    PlayerStateChanged?.Invoke(this, EventArgs.Empty);
                    await millerPage.ShowMediaFullscreenAsync(source, isVideo, position);
                }
            }
        }

        public static async Task OpenFullscreenForFile(string filePath)
        {
            var page = Window.Current?.Content as FrameworkElement;
            while (page != null && !(page is MillerColumnsPage))
                page = VisualTreeHelper.GetParent(page) as FrameworkElement;
            if (page is MillerColumnsPage millerPage)
            {
                bool isVideo = FilePreviewService.IsVideoFile(Path.GetExtension(filePath));
                if (isVideo)
                    await millerPage.ShowMediaFullscreenAsync(new Uri(filePath), isVideo, TimeSpan.Zero);
                else
                    await millerPage.OpenFullscreenForFile(filePath, TimeSpan.Zero);
            }
        }
    }
}
