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
using FluentFTP;

namespace XFiles.Controls
{

    public sealed partial class MillerColumnsPage : Page, INavigable, INotifyPropertyChanged
    {
        private readonly ColumnNavigator _navigator = new ColumnNavigator();
        private bool _updating;
        // Pending column slide direction for next UpdateUIAsync: +1 = drill-in (from right),
        // -1 = drill-out (from left), 0 = no slide (initial load / refresh).
        private int _pendingColumnSlide;
        private bool _hasRenderedColumnsOnce;
        private bool _isBatchMode;
        public bool IsBatchMode
        {
            get => _isBatchMode;
            set { _isBatchMode = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsBatchMode))); }
        }
        private readonly HashSet<string> _batchSelectedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private static string _highlightJs;
        private static string _highlightCss;

        private InputRouter _router;

        private const int VK_LT = 0x7001;
        private const int VK_RT = 0x7002;

        private static readonly HashSet<string> PlainTextExtensions =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                ".txt", ".log", ".out", ".err",
                ".nfo", ".diz", ".sfv",
                ".md5", ".sha1", ".sha256", ".sha512",
                ".asc", ".hash", ".crc",
            };

        public MillerColumnsPage()
        {
            this.InitializeComponent();
            _fullscreenProgressHandler = () =>
            {
                if (VideoFullScreenPanel.Visibility == Visibility.Visible)
                {
                    var fsSession = FsVideoSession;
                    if (fsSession != null)
                    {
                        var total = fsSession.NaturalDuration;
                        if (total.TotalSeconds > 0)
                        {
                            var current = fsSession.Position;
                            FSProgress.Value = Math.Max(0, Math.Min(100, (current.TotalSeconds / total.TotalSeconds) * 100));
                            FSTimeText.Text = $"{Formatting.FormatFsTime(current)} / {Formatting.FormatFsTime(total)}";
                        }
                    }
                }
                else if (AudioFullScreenPanel.Visibility == Visibility.Visible && AudioLevelService.Instance.IsFileLoaded)
                {
                    var total = AudioLevelService.Instance.Duration;
                    if (total.TotalSeconds > 0)
                    {
                        var current = AudioLevelService.Instance.Position;
                        FsAudioProgress.Value = Math.Max(0, Math.Min(100, (current.TotalSeconds / total.TotalSeconds) * 100));
                        FsCurrentTimeText.Text = Formatting.FormatFsTime(current);
                        FsTotalTimeText.Text = Formatting.FormatFsTime(total);

                        if (!_fsAudioEnded && FsLoadingSpinner.Visibility != Visibility.Visible &&
                            current >= total - TimeSpan.FromSeconds(0.5))
                        {
                            _fsAudioEnded = true;
                            Log.Info("FsAudio: position reached end — auto-advancing");
                            NavigateAudioTrack(1);
                        }
                    }
                }
            };
            this.Unloaded += OnUnloaded;
            this.KeyDown += OnKeyDown;
            this.PointerPressed += OnPointerPressed;
            this.Loaded += OnLoaded;

            _navigator.ColumnsChanged += OnColumnsChanged;
            _navigator.PreviewChanged += OnPreviewChanged;
            _navigator.LoadingChanged += OnLoadingChanged;
            _navigator.PreviewLoadingChanged += OnPreviewLoadingChanged;
            _navigator.NetworkCacheProgressed += OnNetworkCacheProgressed;
            _navigator.Error += OnError;
            _navigator.PortalSetupRequired += OnPortalSetupRequired;
            _navigator.ArchivePasswordRequested += OnArchivePasswordRequested;
            DevicePortalService.CredentialsRequired += OnPortalCredentialsRequired;

            _fullscreenProgressTimer.Tick += OnFullscreenProgressTick;
            _fsHideTimer.Tick += OnFsHideTimerTick;

            _mediaLoadTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(60) };
            _mediaLoadTimer.Tick += OnMediaLoadTimerTick;

            _previewDebounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(PreviewDebounceMs) };
            _previewDebounceTimer.Tick += OnPreviewDebounceTick;

            PreviewCodeView.NavigationStarting += OnPreviewNavigationStarting;
            PreviewCodeView.NavigationCompleted += OnPreviewNavigationCompleted;

            MediaPreview.PlayerStateChanged += OnMediaPlayerStateChanged;
            MediaPreview.AudioTrackEnded += OnMediaPreviewAudioEnded;
            MediaPreview.VideoTrackEnded += OnMediaPreviewVideoEnded;
            MediaPreview.SetArchiveBrowser(_navigator.ArchiveBrowser);

            VideoTrackMenuControl.SubtitleSelected += OnVideoSubtitleSelected;
            VideoTrackMenuControl.AudioTrackSelected += OnVideoAudioTrackSelected;
            var v = Package.Current.Id.Version;
            var version = $"{v.Major}.{v.Minor}.{v.Build}.{v.Revision}";
            VersionText.Text = $"v{version}";
            AboutVersionText.Text = $"v{version}";

            _ = _navigator.LoadRootAsync();
            RegisterInputHandlers();
#if DEBUG
            StartProbe();
#endif
        }

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            Log.Dbg("MillerColumnsPage.OnUnloaded");
#if DEBUG
            StopProbe();
#endif
            _navigator.ColumnsChanged -= OnColumnsChanged;
            _navigator.PreviewChanged -= OnPreviewChanged;
            _navigator.LoadingChanged -= OnLoadingChanged;
            _navigator.PreviewLoadingChanged -= OnPreviewLoadingChanged;
            _navigator.NetworkCacheProgressed -= OnNetworkCacheProgressed;
            _navigator.Error -= OnError;
            _navigator.PortalSetupRequired -= OnPortalSetupRequired;
            _navigator.ArchivePasswordRequested -= OnArchivePasswordRequested;
            DevicePortalService.CredentialsRequired -= OnPortalCredentialsRequired;
            _fullscreenProgressTimer.Tick -= OnFullscreenProgressTick;
            _fsHideTimer.Tick -= OnFsHideTimerTick;
            _mediaLoadTimer.Tick -= OnMediaLoadTimerTick;
            _previewDebounceTimer.Tick -= OnPreviewDebounceTick;
            PreviewCodeView.NavigationStarting -= OnPreviewNavigationStarting;
            PreviewCodeView.NavigationCompleted -= OnPreviewNavigationCompleted;
            MediaPreview.PlayerStateChanged -= OnMediaPlayerStateChanged;
            MediaPreview.AudioTrackEnded -= OnMediaPreviewAudioEnded;
            MediaPreview.VideoTrackEnded -= OnMediaPreviewVideoEnded;
            VideoTrackMenuControl.SubtitleSelected -= OnVideoSubtitleSelected;
            VideoTrackMenuControl.AudioTrackSelected -= OnVideoAudioTrackSelected;
            _fsOsdHideTimer.Tick -= OnFsOsdHideTick;
            _fsAudioOsdHideTimer.Tick -= OnFsAudioOsdHideTick;
            _coverArtCts?.Cancel();
            _coverArtCts?.Dispose();
            _coverArtCts = null;
            StopAllTimers();
        }

        private bool _isMediaPlayerActive;

        // Preview debounce — delays preview update during rapid scrolling.
        // Portal columns use a longer window: every preview fires a REST call against
        // the Dev Portal, so skip navigation spikes instead of paying for them.
        private DispatcherTimer _previewDebounceTimer;
        private const int PreviewDebounceMs = 150;
        private const int NetworkPreviewDebounceMs = 260;
        private const int PortalPreviewDebounceMs = 500;

        private long _overlayClosedTick;
        private readonly DisplayRequest _displayRequest = new DisplayRequest();
        private bool _displayActive;

        private void OnMediaPlayerStateChanged(object sender, EventArgs e)
        {
            RunOnUi(() =>
            {
                _isMediaPlayerActive = MediaPreview.IsPlayerActive;
                UpdateMediaPlayerFocusUI();
                UpdateDisplayRequest();
                UpdateBgmDucking();
            });
        }

        private bool _bgmDucked;

        // Pause the background music while any media player is engaged (inline
        // player, audio fullscreen or video fullscreen) and request a cooldown
        // resume when they all release.
        private void UpdateBgmDucking()
        {
            bool mediaActive = _isMediaPlayerActive
                || AudioFullScreenPanel.Visibility == Visibility.Visible
                || VideoFullScreenPanel.Visibility == Visibility.Visible;

            var bgm = BackgroundMusicService.Instance;
            if (mediaActive)
            {
                if (!_bgmDucked)
                {
                    _bgmDucked = true;
                    bgm.Pause();
                }
            }
            else if (_bgmDucked)
            {
                _bgmDucked = false;
                bgm.RequestResume();
            }
        }

        private void UpdateDisplayRequest()
        {
            UpdateVideoDisplayMode();
            bool shouldKeepAlive = _isMediaPlayerActive
                || AudioFullScreenPanel.Visibility == Visibility.Visible
                || VideoFullScreenPanel.Visibility == Visibility.Visible;

            if (shouldKeepAlive && !_displayActive)
            {
                try { _displayRequest.RequestActive(); _displayActive = true; }
                catch (Exception ex) { Log.Warn("DisplayRequest failed", ex); }
            }
            else if (!shouldKeepAlive && _displayActive)
            {
                try { _displayRequest.RequestRelease(); _displayActive = false; }
                catch (Exception ex) { Log.Warn("DisplayRequest release failed", ex); }
            }
        }

        private void OnMediaPreviewAudioEnded(object sender, EventArgs e)
        {
            Log.Info("MillerColumns: {File} — audio ended event received, calling NavigatePreviewTrack(1)", MediaPreview.CurrentFilePath ?? "(null)");
            if (!NavigatePreviewTrack(1))
            {
                Log.Info("MillerColumns: no next audio track — stopping player cleanly");
                MediaPreview.StopPlayer();
                UpdateMediaPlayerFocusUI();
            }
        }

        private void OnMediaPreviewVideoEnded(object sender, EventArgs e)
        {
            Log.Info("MillerColumns: {File} — video ended event received, calling NavigatePreviewVideoTrack(1)", MediaPreview.CurrentFilePath ?? "(null)");
            NavigatePreviewVideoTrack(1);
        }

        private void UpdateMediaPlayerFocusUI()
        {
            bool isFullscreen = AudioFullScreenPanel.Visibility == Visibility.Visible
                             || VideoFullScreenPanel.Visibility == Visibility.Visible;

            if (_isMediaPlayerActive)
            {
                if (!isFullscreen)
                {
                    ParentColumn.Opacity = 0.3;
                    CurrentColumn.Opacity = 0.6;
                }
                ParentColumn.IsHitTestVisible = false;
                CurrentColumn.IsHitTestVisible = false;

                FooterALabel.Text = "Pause";
                FooterBLabel.Text = "Stop";
                FooterXLabel.Text = "Fullscreen";
                FooterLTLabel.Text = "-5s";
                FooterRTLabel.Text = "+5s";
                FooterLBLabel.Text = "Prev";
                FooterRBLabel.Text = "Next";
                FooterLTRT.Visibility = Visibility.Visible;
                FooterLBRB.Visibility = Visibility.Visible;
                FooterViewLabel.Visibility = MediaPreview.IsAudioMode ? Visibility.Collapsed : Visibility.Visible;
                FooterViewLabelText.Text = "Tracks";
            }
            else
            {
                ParentColumn.Opacity = 1.0;
                CurrentColumn.Opacity = 1.0;
                ParentColumn.IsHitTestVisible = true;
                CurrentColumn.IsHitTestVisible = true;

                FooterLTRT.Visibility = Visibility.Collapsed;
                FooterLBRB.Visibility = Visibility.Collapsed;
                FooterViewLabel.Visibility = Visibility.Visible;
                FooterViewLabelText.Text = "Batch";
                UpdateFooterALabelFromSelection();
                FooterBLabel.Text = "Back";
                FooterXLabel.Text = "Refresh";
            }
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            Log.Verb("MillerColumnsPage loaded — setting focus");
            CurrentList.Focus(FocusState.Programmatic);
            if (App.GamepadInput != null)
            {
                App.GamepadInput.ActiveNavigable = this;
                Log.Dbg("MillerColumnsPage: set as ActiveNavigable");
            }
            Action markOverlayClosed = () => _overlayClosedTick = Environment.TickCount;
            FtpSession.TraceSink = (host, message, isError) =>
            {
                if (isError) Log.Warn("FtpSession [{0}]: {1}", host, message);
                else Log.Dbg("FtpSession [{0}]: {1}", host, message);
            };
            UpdateFtpTraceFilter();
            InputDialogControl.OnClosed = markOverlayClosed;
            PortalSetupDialogControl.OnClosed = markOverlayClosed;
            PortalSetupDialogControl.CredentialsRequested = () =>
            {
                Log.Dbg("PortalSetupDialog: credentials requested → opening credentials dialog");
                _ = ShowPortalCredentialsAsync("Enter portal credentials");
            };
            PortalSetupDialogControl.ResetCredentialsRequested = () =>
            {
                Log.Dbg("PortalSetupDialog: reset credentials requested");
                _ = ResetPortalCredentialsAsync();
            };
            PortalSetupDialogControl.Connected += () =>
            {
                MarkCurrentRelaySessionAnnounced();
                Log.Info("PortalSetupDialog: connected → auto drill-in to portal");
                _ = DrillIntoPortalAfterConnectAsync();
            };
            _navigator.PortalRelayNoticeIntercept = TryInterceptFirstRelayDrillIn;
            PortalCredentialsDialogControl.OnClosed = markOverlayClosed;
            NetworkLocationDialogControl.OnClosed = markOverlayClosed;
            HostKeyDialogControl.OnClosed = markOverlayClosed;
            AlertDialogControl.OnClosed = markOverlayClosed;
            AppImportDialogControl.OnClosed = markOverlayClosed;
            FileActionSheetControl.OnClosed = markOverlayClosed;
            StartMenuControl.OnClosed = markOverlayClosed;
            SettingsPageControl.OnClosed = markOverlayClosed;
            ImageFullScreen.OnClosed = markOverlayClosed;
            PdfFullScreen.OnClosed = markOverlayClosed;
            VideoTrackMenuControl.OnClosed = markOverlayClosed;
            OpProgressDialog.OnClosed = markOverlayClosed;

            _navigator.NetworkAddLocationRequested += OnNetworkAddLocationRequested;
            _navigator.NetworkDownloadUrlRequested += OnNetworkDownloadUrlRequested;
            _navigator.NetworkError += OnNetworkError;
            _navigator.ArchiveDrillInUnavailable += OnArchiveDrillInUnavailable;

            if (NetworkProviderFactory.Create(NetworkProtocol.Sftp) is SftpBrowser sftp)
            {
                sftp.HostKeyConfirmation = ConfirmHostKey;
                Log.Dbg("MillerColumnsPage: wired SFTP host-key confirmation");
            }

            UpdateClipboardIndicator();

            // Load persisted media volume into fullscreen/inline player defaults
            _ = LoadMediaVolumeAsync();
        }

        /// <summary>
        /// Bridges the synchronous SFTP host-key resolver (runs on the connect
        /// background thread) to the gamepad dialog on the UI thread. Blocks
        /// only the connect thread — safe, since HostKeyReceived fires inside
        /// SftpSession.EnsureConnectedAsync's Task.Run.
        /// </summary>
        private bool ConfirmHostKey(string hostPort, string fingerprint)
        {
            Log.Info("MillerColumnsPage: host key {Host} is untrusted — showing dialog", hostPort);
            bool accepted = false;
            var done = new ManualResetEventSlim(false);
            var ignored = Dispatcher.RunAsync(CoreDispatcherPriority.High, async () =>
            {
                try
                {
                    accepted = await HostKeyDialogControl.ShowAsync(hostPort, fingerprint);
                }
                catch (Exception ex)
                {
                    Log.Warn("ConfirmHostKey: dialog failed — rejecting key: {Ex}", ex.Message);
                }
                finally
                {
                    done.Set();
                }
            });
            done.Wait();
            return accepted;
        }

        private async void OnColumnsChanged()
        {
            try { await UpdateUIAsync(); }
            catch (Exception ex) { Log.Err("OnColumnsChanged: {Ex}", ex); }
        }

        private async void OnPreviewChanged()
        {
#if INPUT_LATENCY_DEBUG
            var sw = System.Diagnostics.Stopwatch.StartNew();
#endif
            try
            {
                await UpdatePreviewColumnAsync();
#if INPUT_LATENCY_DEBUG
                Log.Info("PREVIEW: UpdatePreviewColumn done in {Elapsed}ms", sw.ElapsedMilliseconds);
#endif
            }
            catch (Exception ex) { Log.Err("OnPreviewChanged: {Ex}", ex); }
        }

        private void RunOnUi(Action action)
        {
            if (Dispatcher.HasThreadAccess)
                action();
            else
                _ = Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () => action());
        }

        private DispatcherTimer _loadingSpinnerTimer;

        private void OnLoadingChanged(bool isLoading)
        {
            Log.Verb("Loading state: {IsLoading}", isLoading);
            RunOnUi(() =>
            {
                if (MediaPreview.IsAudioMode && MediaPreview.IsPlayerActive) return;
                if (isLoading)
                {
                    // Delay the spinner/dim by 120ms so fast local scans (<120ms)
                    // never flash the loading ring or dim the list unnecessarily.
                    if (_loadingSpinnerTimer == null)
                    {
                        _loadingSpinnerTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
                        _loadingSpinnerTimer.Tick += (s, e) =>
                        {
                            _loadingSpinnerTimer.Stop();
                            CurrentLoading.Visibility = Visibility.Visible;
                            CurrentList.Opacity = 0.4;
                        };
                    }
                    _loadingSpinnerTimer.Stop();
                    _loadingSpinnerTimer.Start();
                }
                else
                {
                    _loadingSpinnerTimer?.Stop();
                    CurrentLoading.Visibility = Visibility.Collapsed;
                    CurrentList.Opacity = 1.0;
                }
            });
        }

        private bool _showingCacheProgress;

        private void OnPreviewLoadingChanged(bool isLoading)
        {
            Log.Verb("Preview loading state: {IsLoading}", isLoading);
            RunOnUi(() =>
            {
                if (isLoading)
                {
                    // Clear any previously-rendered content/card so the spinner never
                    // overlaps it — e.g. the archive "Press A to browse" card lingering
                    // behind the loading ring while a large archive downloads to cache.
                    HideAllPreviewPanels();
                }
                PreviewLoading.Visibility = isLoading ? Visibility.Visible : Visibility.Collapsed;
                PreviewList.Opacity = isLoading ? 0.4 : 1.0;
                if (!isLoading)
                {
                    PreviewLoadingCaption.Text = "Loading preview…";
                    _showingCacheProgress = false;
                }
            });
        }

        private void OnNetworkCacheProgressed(double fraction)
        {
            int pct = (int)(Math.Clamp(fraction, 0, 1) * 100);
            RunOnUi(() =>
            {
                if (MediaPreview.IsAudioMode && MediaPreview.IsPlayerActive) return;
                if (!_showingCacheProgress)
                {
                    // First progress tick: hide the hover "Press A to browse archive
                    // contents." card so the download percentages never overlap it — that
                    // instruction is meaningless while the file is still downloading.
                    _showingCacheProgress = true;
                    HideAllPreviewPanels();
                }
                PreviewLoadingCaption.Text = $"Downloading archive… {pct}%";
            });
        }

        private void OnError(string message)
        {
            Log.Err("MillerColumnsPage error: {Message}", args: message);
            RunOnUi(() => CurrentStatus.Text = $"ERROR: {message}");
        }

        private string _announcedRelaySessionKey;

        private static string GetCurrentRelaySessionKey()
        {
            var r = DevicePortalService.ActiveRelay;
            if (!DevicePortalService.IsUsingRelay || r == null) return null;
            return (r.RelayUrl ?? "") + "|" + (r.Token ?? "");
        }

        private void MarkCurrentRelaySessionAnnounced()
        {
            string key = GetCurrentRelaySessionKey();
            if (!string.IsNullOrEmpty(key))
                _announcedRelaySessionKey = key;
        }

        private bool TryInterceptFirstRelayDrillIn()
        {
            string key = GetCurrentRelaySessionKey();
            if (string.IsNullOrEmpty(key) || string.Equals(_announcedRelaySessionKey, key, StringComparison.Ordinal))
                return false;
            _announcedRelaySessionKey = key;
            PortalSetupDialogControl.ShowRelayNotice();
            return true;
        }

        private void OnPortalSetupRequired()
        {
            Log.Info("Portal setup / discovery required — opening portal connection flow");
            string status = DevicePortalService.ProbeStatus;
            PortalSetupDialogControl.Show(status);
        }

        private void OnPortalCredentialsRequired()
        {
            Log.Info("Portal credentials required (401) — showing credentials dialog");
            _ = Dispatcher.RunAsync(CoreDispatcherPriority.Normal,
                () => ShowPortalCredentialsAsync("Portal credentials rejected (401) — enter again"));
        }

        private async Task ShowPortalCredentialsAsync(string title)
        {
            string prefilled = await Settings.XFilesSettings.GetPortalUserAsync();
            var result = await PortalCredentialsDialogControl.ShowAsync(title, prefilled);
            if (result == null)
            {
                Log.Info("Portal credentials dialog cancelled");
                return;
            }

            Log.Info("Portal credentials entered — saving and re-probing");
            DevicePortalService.SetCredentials(result.User, result.Password);
            try
            {
                await Settings.XFilesSettings.SetPortalCredentialsAsync(result.User, result.Password);
            }
            catch (Exception ex)
            {
                Log.Warn("Failed to persist portal credentials: {Error}", ex.Message);
            }

            // Bridge to the reprobe modal: it shows the connecting state with live
            // feedback and auto-starts the probe. On success it auto-closes and fires
            // Connected (auto drill-in); on failure it stays open for retry.
            PortalSetupDialogControl.Show("Credentials saved — verifying portal connection…",
                autoProbeMessage: "Connecting to portal…");
        }

        private async void OnNetworkAddLocationRequested()
        {
            Log.Dbg("MillerColumnsPage: add network location requested");
            await ShowNetworkLocationAddAsync();
        }

        private async void OnNetworkDownloadUrlRequested()
        {
            Log.Dbg("MillerColumnsPage: download-from-URL requested");
            await HandleDownloadFromUrlAsync(null);
        }

        private void OnNetworkError(NetworkOperationReason reason, string message)
        {
            Log.Warn("MillerColumnsPage: network error {Reason}: {Message}", reason, message);
            RunOnUi(() => _ = AlertDialogControl.ShowAsync(message, AlertType.Error));
        }

        private async void OnArchiveDrillInUnavailable(FileEntry entry)
        {
            Log.Info("MillerColumnsPage: archive drill-in unavailable over this transport — showing action sheet for {Name}", entry.Name);
            await ShowFileActionSheetAsync();
        }

        /// <summary>
        /// Asks the user for the password of an encrypted archive. Returns null
        /// when the user cancels (the navigator then aborts the operation).
        /// </summary>
        private async Task<string> OnArchivePasswordRequested(string archivePath)
        {
            string name = System.IO.Path.GetFileName(archivePath);
            if (string.IsNullOrEmpty(name)) name = archivePath;

            Log.Info("OnArchivePasswordRequested: prompting for password of {Name}", name);
            UpdateFooterALabel("Select");

            string password = await InputDialogControl.ShowAsync(
                $"Password for {name}", "", true);

            if (string.IsNullOrEmpty(password))
            {
                Log.Info("OnArchivePasswordRequested: cancelled for {Name}", name);
                UpdateFooterALabelFromSelection();
                return null;
            }

            UpdateFooterALabelFromSelection();
            return password;
        }

        private async Task ShowNetworkLocationAddAsync()
        {
            Log.Info("ShowNetworkLocationAddAsync: opening dialog");
            UpdateFooterALabel("Select");
            var result = await NetworkLocationDialogControl.ShowAsync("Add Network Location", null, isEdit: false);
            UpdateFooterALabelFromSelection();
            if (result == null)
            {
                Log.Verb("ShowNetworkLocationAddAsync: cancelled");
                return;
            }

            await NetworkServerManager.AddAsync(result.Config, result.Password);
            Log.Info("ShowNetworkLocationAddAsync: added {Url}", NetworkUrl.Compose(result.Config));
            await _navigator.RefreshCurrentAsync();
        }

        private async Task ResetPortalCredentialsAsync()
        {
            bool confirmed = await AlertDialogControl.ShowConfirmAsync(
                "Reset portal credentials? The stored user/password will be cleared, and you can enter new ones.");
            if (!confirmed)
            {
                Log.Info("Portal reset credentials cancelled");
                return;
            }

            Log.Info("Portal reset credentials confirmed — clearing stored credentials");
            DevicePortalService.ClearPortalCredentials();
            try
            {
                await Settings.XFilesSettings.SetPortalCredentialsAsync("", "");
            }
            catch (Exception ex)
            {
                Log.Warn("Reset portal credentials: failed to clear persisted credentials: {Error}", ex.Message);
            }
            PortalSetupDialogControl.Show("Portal credentials cleared — enter new ones");
        }

        private async Task DrillIntoPortalAfterConnectAsync()
        {
            try
            {
                await _navigator.DrillIntoPortalRootAsync();
            }
            catch (Exception ex)
            {
                Log.Err("DrillIntoPortalAfterConnect: {Ex}", ex);
            }
        }

        private async Task UpdateUIAsync()
        {
            _updating = true;
            try
            {
                bool atRoot = _navigator.Parent == null;

                // Welcome panel (left) — shown at root
                WelcomePanel.Visibility = atRoot ? Visibility.Visible : Visibility.Collapsed;
                ParentHeader.Visibility = atRoot ? Visibility.Collapsed : Visibility.Visible;
                ParentList.Visibility = atRoot ? Visibility.Collapsed : Visibility.Visible;
                ParentStatus.Visibility = atRoot ? Visibility.Collapsed : Visibility.Visible;

                // Quick reference panel (right) — shown at root
                QuickRefPanel.Visibility = atRoot ? Visibility.Visible : Visibility.Collapsed;

                // Navigation breadcrumb path in header — truncate middle if too long
                string breadcrumb = _navigator.GetBreadcrumbPath();
                const int MaxPathChars = 150;
                if (breadcrumb.Length > MaxPathChars)
                {
                    string splitChar = breadcrumb.Contains("/") ? "/" : "\\";
                    var parts = breadcrumb.Split(new[] { splitChar[0] });
                    int headEnd = Math.Min(parts.Length, 3);
                    string head = string.Join(splitChar, parts, 0, headEnd);
                    int tailLen = MaxPathChars - head.Length - 3;
                    if (tailLen > 20)
                        breadcrumb = head + "..." + breadcrumb.Substring(breadcrumb.Length - tailLen);
                }
                PathText.Text = breadcrumb;

                // Network protocol icon in header path bar
                var currentNetwork = _navigator.Current;
                if (currentNetwork != null && currentNetwork.IsNetwork && currentNetwork.NetworkLocationId > 0)
                {
                    string iconFile;
                    switch (currentNetwork.NetworkProtocol)
                    {
                        case NetworkProtocol.Smb:   iconFile = "mainpage-network-icon-smb-32.png"; break;
                        case NetworkProtocol.Ftp:   iconFile = "mainpage-network-icon-ftp-32.png"; break;
                        case NetworkProtocol.Ftps:  iconFile = "mainpage-network-icon-ftps-32.png"; break;
                        case NetworkProtocol.Sftp:  iconFile = "mainpage-network-icon-sftp-32.png"; break;
                        case NetworkProtocol.Webdav: iconFile = "mainpage-network-icon-webdav-32.png"; break;
                        default: iconFile = null; break;
                    }
                    if (iconFile != null)
                    {
                        var iconUri = new Uri($"ms-appx:///Assets/Views/MainPage/{iconFile}");
                        if (!(PathProtocolIcon.Source is Windows.UI.Xaml.Media.Imaging.BitmapImage existing) ||
                            existing.UriSource != iconUri)
                        {
                            PathProtocolIcon.Source = new Windows.UI.Xaml.Media.Imaging.BitmapImage(iconUri);
                        }
                        PathProtocolIcon.Visibility = Visibility.Visible;
                    }
                }
                else
                {
                    PathProtocolIcon.Visibility = Visibility.Collapsed;
                }

                // Parent column
                if (!atRoot)
                {
                    ParentHeader.Text = _navigator.Parent.Label ?? "";
                    BindParentList(ParentList, _navigator.Parent, _navigator.Current?.Label);
                    ParentStatus.Text = $"{_navigator.Parent.Entries.Count} items";
                }
                else
                {
                    ParentHeader.Text = "";
                    ParentList.ItemsSource = null;
                    ParentStatus.Text = "";
                }

                // Current column
                CurrentHeader.Text = _navigator.Current?.Label ?? "(Drives)";
                bool inPortal = _navigator.Current != null && _navigator.Current.IsPortal;
                PortalBanner.Visibility = inPortal ? Visibility.Visible : Visibility.Collapsed;
                if (inPortal)
                {
                    PortalBannerText.Text = DevicePortalService.IsUsingRelay
                        ? $"XB Homebrew Vault Relay ({DevicePortalService.RelayHostLabel}) — User Folders routed over LAN (no loopback exemption needed)"
                        : "Web portal access — files load via the Xbox Dev Portal, slower/limited vs local drives";
                }
                if (_navigator.Current != null)
                {
                    BindCurrentList(_navigator.Current);
                    CurrentStatus.Text = Formatting.FormatCount(_navigator.Current.Entries);
                }

                // Footer count
                int totalCount = _navigator.Current?.Entries.Count ?? 0;
                int selectedIndex = CurrentList.SelectedIndex >= 0 ? CurrentList.SelectedIndex + 1 : 0;
                FooterItemCount.Text = totalCount > 0 ? $"{selectedIndex}/{totalCount}" : "";

                // Capture & consume pending slide direction BEFORE awaiting async preview work
                // so the GPU Composition animation commits on the exact same frame as the bound lists.
                int slideDir = _pendingColumnSlide;
                _pendingColumnSlide = 0;

                var previewTask = UpdatePreviewColumnAsync();

                if (_hasRenderedColumnsOnce && slideDir != 0)
                {
                    SlideColumns(slideDir > 0);
                }
                _hasRenderedColumnsOnce = true;

                await previewTask;
            }
            finally
            {
                _updating = false;
            }
        }







        public event PropertyChangedEventHandler PropertyChanged;

        /// <summary>
        /// Synchronizes FluentFTP trace verbosity with the current app log level.
        /// When the app is at Info, FluentFTP Verbose messages are suppressed.
        /// When the app is at Verbose, all FluentFTP messages come through.
        /// </summary>
        internal static void UpdateFtpTraceFilter()
        {
            string level = Log.GetCurrentLevel();
#if FTP_TRACE_DEBUG
            // Full FluentFTP protocol trace on demand — enable with /d:FTP_TRACE_DEBUG
            // in XFiles.csproj (same pattern as GAMEPAD_POLL_DEBUG). Everything flows.
            FtpVerboseLogger.TraceFilter = severity =>
            {
                switch (level)
                {
                    case "Verbose":     return true;
                    case "Information": return severity == FtpTraceLevel.Warn || severity == FtpTraceLevel.Error;
                    case "Warning":     return severity == FtpTraceLevel.Warn || severity == FtpTraceLevel.Error;
                    case "Error":       return severity == FtpTraceLevel.Error;
                    default:            return severity == FtpTraceLevel.Warn || severity == FtpTraceLevel.Error;
                }
            };
#else
            // Normal operation: even when the app is at Verbose, the raw FluentFTP
            // frame/reopen churn (FTP VRB — one line per command, response, data frame,
            // stream reopen, "Stale data", handshake) floods the log and drowns the
            // app's own diagnostics. Keep INF (commands/status), WRN and ERR; drop the
            // high-volume VRB unless the FTP_TRACE_DEBUG flag is enabled.
            FtpVerboseLogger.TraceFilter = severity =>
            {
                switch (level)
                {
                    case "Verbose":     return severity != FtpTraceLevel.Verbose;
                    case "Information": return severity == FtpTraceLevel.Warn || severity == FtpTraceLevel.Error;
                    case "Warning":     return severity == FtpTraceLevel.Warn || severity == FtpTraceLevel.Error;
                    case "Error":       return severity == FtpTraceLevel.Error;
                    default:            return severity == FtpTraceLevel.Warn || severity == FtpTraceLevel.Error;
                }
            };
#endif
        }
    }

}
