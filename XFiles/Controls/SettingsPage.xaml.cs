using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Windows.System;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media;
using XFiles.Audio;
using XFiles.FileSystem;
using XFiles.Metadata;
using XFiles.Services;
using XFiles.Settings;

namespace XFiles.Controls
{
    public class SettingsMenuItem
    {
        public string Label { get; set; }
        public string Description { get; set; }
        public string CurrentValue { get; set; }
        public Brush LogLevelBackground { get; set; }
        public bool? ToggleState { get; set; }
        public string IconPath { get; set; }
        public string Action { get; set; }
        public List<SettingsMenuItem> Children { get; set; }
        /// <summary>Non-null when this item is a volume slider (0–100).</summary>
        public int? VolumePercent { get; set; }
        public string Value => ToggleState.HasValue ? (ToggleState.Value ? "On" : "Off")
            : VolumePercent.HasValue ? $"{VolumePercent.Value}%" : CurrentValue;
        public Brush ValueBackground
        {
            get
            {
                if (LogLevelBackground != null) return LogLevelBackground;
                string key = ToggleState == true ? "AppMenuEnabledChipBrush"
                    : ToggleState == false ? "AppMenuDisabledChipBrush" : "XFilesBackgroundBrush";
                return (Brush)Application.Current.Resources[key];
            }
        }
        public int VolumeBarValue => VolumePercent.GetValueOrDefault();
        public Visibility VolumeVisibility => VolumePercent.HasValue ? Visibility.Visible : Visibility.Collapsed;
        public Visibility ValueVisibility => string.IsNullOrEmpty(Value) ? Visibility.Collapsed : Visibility.Visible;
        public Visibility DescriptionVisibility => string.IsNullOrEmpty(Description) ? Visibility.Collapsed : Visibility.Visible;
        public Visibility ChevronVisibility => Children == null ? Visibility.Collapsed : Visibility.Visible;

        public override string ToString() => string.Join(", ",
            new[] { Label, Value, Description }.Where(text => !string.IsNullOrEmpty(text)));
    }

    public sealed partial class SettingsPage : UserControl
    {
        private TaskCompletionSource<bool> _tcs;
        private bool _cacheWasCleared;
        private bool _isUpdating;
        public Action OnClosed;

        /// <summary>Action of the submenu currently shown, or null for the top level.</summary>
        private string _activeSubmenuAction;

        private static readonly SettingsMenuItem BackItem = new SettingsMenuItem
        {
            Label = "Back",
            IconPath = "ms-appx:///Assets/Views/SettingsPage/settingspage-back-48.png",
            Action = "back"
        };

        private static readonly string IconBase = "ms-appx:///Assets/Views/StartMenu/";
        private static readonly string[] LogLevels = { "Verbose", "Debug", "Information", "Warning", "Error" };

        private static string FriendlyLevel(string level)
        {
            switch (level)
            {
                case "Information": return "Info";
                default: return level;
            }
        }

        private static Brush LogLevelBackground(string level)
        {
            string key;
            switch (level)
            {
                case "Verbose": key = "LogVerboseChipBrush"; break;
                case "Debug": key = "LogDebugChipBrush"; break;
                case "Warning": key = "LogWarningChipBrush"; break;
                case "Error": key = "LogErrorChipBrush"; break;
                case "Fatal": key = "LogFatalChipBrush"; break;
                default: key = "LogInfoChipBrush"; break;
            }
            return (Brush)Application.Current.Resources[key];
        }

        private static async Task<List<SettingsMenuItem>> BuildMenuItemsAsync()
        {
            int cacheCount = 0;
            try
            {
                var cache = new MetadataCache();
                cacheCount = await cache.GetEntryCountAsync();
            }
            catch (Exception ex)
            {
                Log.Warn("SettingsPage: failed to read cache count", ex);
            }

            string logLevel = Log.GetCurrentLevel();
            string portalDesc = await GetPortalDescAsync();
            bool bgmOn = await XFilesSettings.GetBgmEnabledAsync();
            string bgmFile = await XFilesSettings.GetBgmFileNameAsync();
            string bgmSource = await XFilesSettings.GetBgmSourceNameAsync();
            string bgmName = string.IsNullOrEmpty(bgmSource) ? bgmFile : bgmSource;
            int bgmVol = await XFilesSettings.GetBgmVolumeAsync();
            int mediaVol = await XFilesSettings.GetMediaVolumeAsync();
            string trustedImportPackage = AppImportService.TrustedPackageFamily;
            bool hideDrives = await XFilesSettings.GetHideEmptyDrivesAsync();

            int logFileCount = 0;
            long logTotalBytes = 0;
            try
            {
                string logsDir = Log.GetLogsDirectory();
                if (System.IO.Directory.Exists(logsDir))
                {
                    foreach (var f in System.IO.Directory.GetFiles(logsDir, "xfiles-*.log"))
                    {
                        logFileCount++;
                        try { logTotalBytes += new System.IO.FileInfo(f).Length; } catch { }
                    }
                    foreach (var f in System.IO.Directory.GetFiles(logsDir, "xfiles-*.log.gz"))
                    {
                        logFileCount++;
                        try { logTotalBytes += new System.IO.FileInfo(f).Length; } catch { }
                    }
                }
            }
            catch { }
            string logSizeDesc = logTotalBytes > 1024 * 1024
                ? $"{logTotalBytes / (1024.0 * 1024.0):F1} MB"
                : logTotalBytes > 1024
                    ? $"{logTotalBytes / 1024.0:F0} KB"
                    : $"{logTotalBytes} B";

            return new List<SettingsMenuItem>
            {
                new SettingsMenuItem
                {
                    Label = "Audio & music",
                    Description = "Background music and playback volume",
                    IconPath = "ms-appx:///Assets/Views/SettingsPage/settingspage-bgm-48.png",
                    Action = "menu-bgm",
                    Children = new List<SettingsMenuItem>
                    {
                        new SettingsMenuItem
                        {
                            Label = "Background music",
                            ToggleState = bgmOn,
                            IconPath = "ms-appx:///Assets/Views/SettingsPage/settingspage-bgm-48.png",
                            Action = "bgm-toggle"
                        },
                        new SettingsMenuItem
                        {
                            Label = "Choose music file",
                            Description = string.IsNullOrEmpty(bgmName) ? "No track selected" : bgmName,
                            IconPath = "ms-appx:///Assets/Views/SettingsPage/settingspage-bgm-pick-48.png",
                            Action = "bgm-pick"
                        },
                        new SettingsMenuItem
                        {
                            Label = "Music volume",
                            IconPath = "ms-appx:///Assets/Views/SettingsPage/settingspage-volume-48.png",
                            Action = "bgm-volume",
                            VolumePercent = bgmVol
                        },
                        new SettingsMenuItem
                        {
                            Label = "Media volume",
                            IconPath = "ms-appx:///Assets/Views/SettingsPage/settingspage-volume-48.png",
                            Action = "media-volume",
                            VolumePercent = mediaVol
                        }
                    }
                },
                new SettingsMenuItem
                {
                    Label = "Hide empty drives",
                    Description = "Hide empty or inaccessible drives",
                    ToggleState = hideDrives,
                    IconPath = "ms-appx:///Assets/Views/SettingsPage/settingspage-hide-drives-48.png",
                    Action = "hide-drives"
                },
                new SettingsMenuItem
                {
                    Label = "App import access",
                    Description = trustedImportPackage ?? "Set the trusted app's package family name",
                    ToggleState = trustedImportPackage != null,
                    IconPath = IconBase + "startmenu-settings-48.png",
                    Action = "app-import"
                },
                new SettingsMenuItem
                {
                    Label = "Log level",
                    Description = "Detail recorded in diagnostic logs",
                    CurrentValue = FriendlyLevel(logLevel),
                    LogLevelBackground = LogLevelBackground(logLevel),
                    IconPath = IconBase + "startmenu-logs-48.png",
                    Action = "log-level"
                },
                new SettingsMenuItem
                {
                    Label = "Clear data",
                    Description = "Cache, portal credentials, and logs",
                    IconPath = IconBase + "startmenu-close-48.png",
                    Action = "menu-clear-data",
                    Children = new List<SettingsMenuItem>
                    {
                        new SettingsMenuItem
                        {
                            Label = "Clear cache",
                            Description = $"{cacheCount} metadata and cover art entries",
                            IconPath = IconBase + "startmenu-close-48.png",
                            Action = "clear-cache"
                        },
                        new SettingsMenuItem
                        {
                            Label = "Clear portal credentials",
                            Description = portalDesc,
                            IconPath = "ms-appx:///Assets/Views/SettingsPage/settingspage-clear-credentials-48.png",
                            Action = "clear-portal-creds"
                        },
                        new SettingsMenuItem
                        {
                            Label = "Clear logs",
                            Description = logFileCount > 0 ? $"{logFileCount} log files · {logSizeDesc}" : "No log files",
                            IconPath = IconBase + "startmenu-close-48.png",
                            Action = "clear-logs"
                        }
                    }
                }
            };
        }

        public SettingsPage()
        {
            this.InitializeComponent();
        }

        public async Task<bool> ShowAsync()
        {
            _tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _cacheWasCleared = false;
            _activeSubmenuAction = null;
            SettingsList.ItemsSource = null;
            SetHeading(null);
            SetStatus("Loading settings…");
            Visibility = Visibility.Visible;
            Overlay.Visibility = Visibility.Visible;
            UiTransitions.OverlayPopIn(Overlay, 200);

            await UpdateAsync(async () =>
            {
                await RenderAsync();
                SetStatus(null);
            });
            return await _tcs.Task;
        }

        /// <summary>
        /// Rebuilds the menu tree and binds the visible list (top level, or the
        /// active submenu with a Back row). Keeps the item whose Action
        /// matches <paramref name="reselectAction"/> selected when provided.
        /// </summary>
        private async Task RenderAsync(string reselectAction = null)
        {
            var top = await BuildMenuItemsAsync();
            var parent = top.FirstOrDefault(i => i.Action == _activeSubmenuAction);
            var view = parent == null ? top : new List<SettingsMenuItem>(parent.Children) { BackItem };

            SetHeading(parent);
            SettingsList.ItemsSource = view;

            SettingsList.SelectedIndex = Math.Max(0, view.FindIndex(i => i.Action == reselectAction));
            SettingsList.ScrollIntoView(SettingsList.SelectedItem);
            SettingsList.Focus(FocusState.Programmatic);
        }

        private void SetHeading(SettingsMenuItem parent)
        {
            SettingsSectionText.Text = parent == null ? "X-FILES" : "SETTINGS";
            SettingsTitleText.Text = parent?.Label ?? "Settings";
        }

        private void SetStatus(string message)
        {
            SettingsStatusText.Text = message ?? "";
            SettingsStatusText.Visibility = message == null ? Visibility.Collapsed : Visibility.Visible;
        }

        private async Task UpdateAsync(Func<Task> update)
        {
            _isUpdating = true;
            try
            {
                await update();
            }
            catch (Exception ex)
            {
                Log.Warn("SettingsPage: settings update failed", ex);
                BgmLoadingRing.IsActive = false;
                BgmLoadingOverlay.Visibility = Visibility.Collapsed;
                Overlay.Visibility = Visibility.Visible;
                SetStatus("Could not update settings.");
                SettingsList.Focus(FocusState.Programmatic);
            }
            finally
            {
                _isUpdating = false;
            }
        }

        private void GoBack()
        {
            if (_activeSubmenuAction == null)
            {
                Close();
                return;
            }
            string parentAction = _activeSubmenuAction;
            _activeSubmenuAction = null;
            SetStatus(null);
            _ = UpdateAsync(() => RenderAsync(parentAction));
        }

        private static async Task<string> GetPortalDescAsync()
        {
            string portalUser = "";
            try
            {
                portalUser = await XFilesSettings.GetPortalUserAsync();
            }
            catch (Exception ex)
            {
                Log.Warn("SettingsPage: failed to read portal user", ex);
            }
            return string.IsNullOrEmpty(portalUser)
                ? "No portal credentials stored"
                : $"Portal user: {portalUser}";
        }

        public void HandleDPad(VirtualKey key)
        {
            if (!IsVisible) return;

            // Block all input while a chiptune render/copy is in flight.
            if (BgmLoadingOverlay.Visibility == Visibility.Visible)
                return;

            // File picker owns all input while open.
            if (BgmPickerControl.IsOpen)
            {
                BgmPickerControl.HandleDPad(key);
                if (key == VirtualKey.GamepadA || key == VirtualKey.Enter
                    || key == VirtualKey.GamepadB || key == VirtualKey.Escape)
                    BgmPickerControl.HandleButton(key);
                return;
            }

            if (AlertDialogControl.IsDialogVisible)
            {
                AlertDialogControl.HandleButton(key);
                return;
            }

            if (ImportPackageInput.Visibility == Visibility.Visible)
            {
                ImportPackageInput.HandleButton(key);
                return;
            }

            if (_isUpdating) return;

            switch (key)
            {
                case VirtualKey.Up:
                    if (SettingsList.SelectedIndex > 0)
                        SettingsList.SelectedIndex--;
                    else if (SettingsList.Items.Count > 0)
                        SettingsList.SelectedIndex = SettingsList.Items.Count - 1;
                    if (SettingsList.SelectedItem != null)
                        SettingsList.ScrollIntoView(SettingsList.SelectedItem);
                    break;
                case VirtualKey.Down:
                    if (SettingsList.SelectedIndex < SettingsList.Items.Count - 1)
                        SettingsList.SelectedIndex++;
                    else if (SettingsList.Items.Count > 0)
                        SettingsList.SelectedIndex = 0;
                    if (SettingsList.SelectedItem != null)
                        SettingsList.ScrollIntoView(SettingsList.SelectedItem);
                    break;
                case VirtualKey.Left:
                case VirtualKey.Right:
                case VirtualKey.GamepadDPadLeft:
                case VirtualKey.GamepadDPadRight:
                    if (SettingsList.SelectedItem is SettingsMenuItem volItem && volItem.VolumePercent.HasValue)
                    {
                        int step = (key == VirtualKey.Right || key == VirtualKey.GamepadDPadRight) ? 5 : -5;
                        int newVol = Math.Max(0, Math.Min(100, volItem.VolumePercent.Value + step));
                        if (newVol != volItem.VolumePercent.Value)
                            _ = UpdateAsync(() => AdjustVolumeAsync(volItem, newVol));
                    }
                    break;
                case VirtualKey.GamepadA:
                case VirtualKey.Enter:
                    if (SettingsList.SelectedItem is SettingsMenuItem item)
                        Activate(item);
                    break;
                case VirtualKey.GamepadB:
                case VirtualKey.Escape:
                    GoBack();
                    break;
            }
        }

        private void Activate(SettingsMenuItem item)
        {
            SetStatus(null);
            if (item == BackItem)
                GoBack();
            else if (item.Children != null)
            {
                _activeSubmenuAction = item.Action;
                Log.Dbg("SettingsPage: opened submenu {Submenu}", item.Label);
                _ = UpdateAsync(() => RenderAsync());
            }
            else
                _ = UpdateAsync(() => ExecuteActionAsync(item));
        }

        private async Task ExecuteActionAsync(SettingsMenuItem item)
        {
            if (item.Action == "app-import")
            {
                string package = await ImportPackageInput.ShowAsync(
                    "Trusted app package family name (blank disables import)", AppImportService.TrustedPackageFamily);
                if (package != null)
                {
                    package = package.Trim();
                    if (package.Length == 0 || AppImportRequest.IsPackageFamilyName(package))
                    {
                        AppImportService.TrustedPackageFamily = package;
                        Log.Info("SettingsPage: app import access changed (enabled={Enabled})", package.Length != 0);
                    }
                    else
                    {
                        Log.Dbg("SettingsPage: rejected invalid package family name");
                        SetStatus("Enter the full package family name (Name_PublisherId).");
                    }
                }
                await RenderAsync(item.Action);
            }
            else if (item.Action == "clear-cache")
            {
                Overlay.Visibility = Visibility.Collapsed;
                bool confirmed = await AlertDialogControl.ShowConfirmAsync(
                    "Clear all cached metadata and cover art?");

                if (confirmed)
                {
                    try
                    {
                        var cache = new MetadataCache();
                        int cleared = await cache.ClearAsync();
                        SetStatus($"Cleared {cleared} entries");
                        Log.Info("SettingsPage: cleared {Count} cache entries", cleared);
                        _cacheWasCleared = true;
                    }
                    catch (Exception ex)
                    {
                        SetStatus("Failed to clear cache");
                        Log.Warn("SettingsPage: clear cache failed", ex);
                    }
                }

                Overlay.Visibility = Visibility.Visible;
                await RenderAsync(item.Action);
            }
            else if (item.Action == "log-level")
            {
                string current = await XFilesSettings.GetLogLevelAsync();
                int idx = Array.IndexOf(LogLevels, current);
                if (idx < 0) idx = 2; // default to Info
                int next = (idx + 1) % LogLevels.Length;
                string newLevel = LogLevels[next];

                await XFilesSettings.SetLogLevelAsync(newLevel);
                Log.SetLogLevel(newLevel);
                Controls.MillerColumnsPage.UpdateFtpTraceFilter();
                Log.Info("SettingsPage: log level changed to {Level}", newLevel);

                await RenderAsync(item.Action);
            }
            else if (item.Action == "clear-portal-creds")
            {
                Overlay.Visibility = Visibility.Collapsed;
                bool confirmed = await AlertDialogControl.ShowConfirmAsync(
                    "Clear stored portal credentials and reset portal connection state?");

                if (confirmed)
                {
                    try
                    {
                        DevicePortalService.ClearPortalCredentials();
                        await XFilesSettings.SetPortalCredentialsAsync("", "");
                        Log.Info("SettingsPage: portal credentials cleared");
                        SetStatus("Portal credentials cleared");
                    }
                    catch (Exception ex)
                    {
                        Log.Warn("SettingsPage: clear portal credentials failed", ex);
                        SetStatus("Failed to clear portal credentials");
                    }
                }

                Overlay.Visibility = Visibility.Visible;
                await RenderAsync(item.Action);
            }
            else if (item.Action == "clear-logs")
            {
                Overlay.Visibility = Visibility.Collapsed;
                bool confirmed = await AlertDialogControl.ShowConfirmAsync(
                    "Delete all archived session log files?");

                if (confirmed)
                {
                    try
                    {
                        Log.ClearAllLogs();
                        SetStatus("Archived logs cleared");
                    }
                    catch (Exception ex)
                    {
                        Log.Warn("SettingsPage: clear logs failed", ex);
                        SetStatus("Failed to clear logs");
                    }
                }

                Overlay.Visibility = Visibility.Visible;
                await RenderAsync(item.Action);
            }
            else if (item.Action == "bgm-toggle")
            {
                bool enabled = await XFilesSettings.GetBgmEnabledAsync();
                var bgm = BackgroundMusicService.Instance;
                await bgm.SetEnabledAsync(!enabled);
                await RenderAsync(item.Action);
            }
            else if (item.Action == "bgm-pick")
            {
                string picked = await BgmPickerControl.ShowAsync(null, PickerMode.File, MusicFormatClassifier.MusicExtensions);
                if (!string.IsNullOrEmpty(picked))
                {
                    BgmLoadingOverlay.Visibility = Visibility.Visible;
                    BgmLoadingRing.IsActive = true;
                    bool ok = await BackgroundMusicService.Instance.SetTrackAsync(picked);
                    BgmLoadingRing.IsActive = false;
                    BgmLoadingOverlay.Visibility = Visibility.Collapsed;
                    if (!ok)
                    {
                        Log.Warn("SettingsPage: BGM pick failed for '{Path}'", picked);
                        await AlertDialogControl.ShowConfirmAsync("Could not load the selected music file.");
                    }
                    else
                    {
                        Log.Info("SettingsPage: BGM track set to '{Path}'", picked);
                    }
                }
                await RenderAsync(item.Action);
            }
            else if (item.Action == "bgm-volume")
            {
                int current = await XFilesSettings.GetBgmVolumeAsync();
                int next = MusicFormatClassifier.NextVolumeLevel(current);
                await BackgroundMusicService.Instance.SetVolumeAsync(
                    MusicFormatClassifier.PercentToGain(next));
                await RenderAsync(item.Action);
            }
            else if (item.Action == "media-volume")
            {
                int current = await XFilesSettings.GetMediaVolumeAsync();
                int next = MusicFormatClassifier.NextVolumeLevel(current);
                // SetVolume persists to settings + applies to active AudioGraph
                Audio.AudioLevelService.Instance?.SetVolume(next / 100.0);
                await RenderAsync(item.Action);
            }
            else if (item.Action == "hide-drives")
            {
                bool current = await XFilesSettings.GetHideEmptyDrivesAsync();
                await XFilesSettings.SetHideEmptyDrivesAsync(!current);
                Log.Info("SettingsPage: hide empty drives set to {Value}", !current);
                await RenderAsync(item.Action);
            }
        }

        private void OnSelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            var item = SettingsList.SelectedItem as SettingsMenuItem;
            bool isVolume = item?.VolumePercent.HasValue == true;
            VolumeHint.Visibility = isVolume ? Visibility.Visible : Visibility.Collapsed;
            switch (item?.Action)
            {
                case "bgm-volume":
                case "media-volume":
                case "log-level":
                    SettingsActionHint.Text = "Cycle";
                    break;
                case "bgm-toggle":
                case "hide-drives":
                    SettingsActionHint.Text = "Toggle";
                    break;
                default:
                    SettingsActionHint.Text = "Select";
                    break;
            }
        }

        private async Task AdjustVolumeAsync(SettingsMenuItem item, int newVol)
        {
            if (item.Action == "bgm-volume")
            {
                await BackgroundMusicService.Instance.SetVolumeAsync(
                    MusicFormatClassifier.PercentToGain(newVol));
                Log.Info("SettingsPage: BGM volume → {Vol}%", newVol);
            }
            else if (item.Action == "media-volume")
            {
                Audio.AudioLevelService.Instance?.SetVolume(newVol / 100.0);
                Log.Info("SettingsPage: media volume → {Vol}%", newVol);
            }
            await RenderAsync(item.Action);
        }

        private void OnSettingsItemClick(object sender, ItemClickEventArgs e)
        {
            if (!_isUpdating && e.ClickedItem is SettingsMenuItem item)
                Activate(item);
        }

        private void OnSettingsKeyDown(object sender, KeyRoutedEventArgs e)
        {
            switch (e.Key)
            {
                case VirtualKey.Up:
                case VirtualKey.Down:
                case VirtualKey.Left:
                case VirtualKey.Right:
                case VirtualKey.Enter:
                case VirtualKey.Escape:
                    e.Handled = true;
                    HandleDPad(e.Key);
                    break;
                case VirtualKey.GamepadA:
                    e.Handled = true;
                    break;
            }
        }

        private void OnBackdropTapped(object sender, TappedRoutedEventArgs e)
        {
            if (!_isUpdating)
                Close();
        }

        public bool IsVisible => Visibility == Visibility.Visible;

        private void Close()
        {
            Log.Dbg("SettingsPage: closing settings");
            Overlay.Visibility = Visibility.Collapsed;
            Visibility = Visibility.Collapsed;
            _tcs?.TrySetResult(_cacheWasCleared);
            OnClosed?.Invoke();
        }
    }
}
