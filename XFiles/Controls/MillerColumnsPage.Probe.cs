#if DEBUG
using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Windows.Data.Json;
using Windows.Storage;
using Windows.System;
using Windows.UI.Xaml;
using XFiles.Audio;
using XFiles.FileSystem;

namespace XFiles.Controls
{
    public sealed partial class MillerColumnsPage
    {
        private DispatcherTimer _probeTimer;
        private bool _probeBusy;
        private string _lastProbeRequest;

        private void StartProbe()
        {
            if (_probeTimer != null) return;
            _probeTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
            _probeTimer.Tick += OnProbeTick;
            _probeTimer.Start();
            Log.Dbg("Xbox probe: Device Portal command reader started");
        }

        private void StopProbe()
        {
            if (_probeTimer == null) return;
            _probeTimer.Stop();
            _probeTimer.Tick -= OnProbeTick;
            _probeTimer = null;
        }

        private async void OnProbeTick(object sender, object args)
        {
            if (_probeBusy) return;
            _probeBusy = true;
            try
            {
                string root = ApplicationData.Current.LocalFolder.Path;
                string commandPath = Path.Combine(root, "probe-request.json");
                string raw = await Task.Run(() =>
                    File.Exists(commandPath) && new FileInfo(commandPath).Length <= 1024
                        ? File.ReadAllText(commandPath) : null);
                if (_probeTimer == null || string.IsNullOrEmpty(raw) || !JsonObject.TryParse(raw, out var command))
                    return;
                string id = command.GetNamedString("id", "");
                if (!Guid.TryParseExact(id, "N", out _) || id == _lastProbeRequest) return;
                string action = command.GetNamedString("action", "");
                _lastProbeRequest = id;
                // Consume before executing so a restart never replays controller actions.
                await Task.Run(() => File.Delete(commandPath));
                if (_probeTimer == null) return;
                bool accepted = ApplyProbeAction(action);
                var state = new JsonObject
                {
                    ["id"] = JsonValue.CreateStringValue(id),
                    ["accepted"] = JsonValue.CreateBooleanValue(accepted),
                    ["menuOpen"] = JsonValue.CreateBooleanValue(StartMenuControl.IsOpen),
                    ["settingsOpen"] = JsonValue.CreateBooleanValue(SettingsPageControl.IsVisible),
                    ["errorOpen"] = JsonValue.CreateBooleanValue(ErrorOverlay.Visibility == Visibility.Visible),
                    ["inlineAudioFocused"] = JsonValue.CreateBooleanValue(_isMediaPlayerActive && MediaPreview.IsAudioMode),
                    ["fullscreenAudio"] = JsonValue.CreateBooleanValue(_isAudioFullscreen),
                    ["audioPlaying"] = JsonValue.CreateBooleanValue(AudioLevelService.Instance.IsPlaying),
                    ["audioPositionSeconds"] = JsonValue.CreateNumberValue(AudioLevelService.Instance.Position.TotalSeconds),
                    ["audioDurationSeconds"] = JsonValue.CreateNumberValue(AudioLevelService.Instance.Duration.TotalSeconds)
                };
                string response = state.Stringify();
                await Task.Run(() => File.WriteAllText(Path.Combine(root, "probe-response.json"), response));
                Log.Dbg("Xbox probe: processed request (accepted={Accepted})", accepted);
            }
            catch (Exception ex) { Log.Warn("Xbox probe: request handling failed ({Type})", ex.GetType().Name); }
            finally { _probeBusy = false; }
        }

        private bool ApplyProbeAction(string action)
        {
            bool browserReady = !StartMenuControl.IsOpen && !IsAnyOverlayVisible && !IsAnyFullscreen &&
                !FileActionSheetControl.IsOpen && !_isBatchMode;
            switch (action)
            {
                case "state":
                    return true;
                case "menu" when browserReady:
                    _ = ShowStartMenuAsync();
                    return true;
                case "settings" when browserReady:
                    _ = ShowStartMenuAsync();
                    StartMenuControl.ForwardDPad(VirtualKey.Down);
                    StartMenuControl.ForwardDPad(VirtualKey.Enter);
                    return true;
                case "app-data" when browserReady && !_isMediaPlayerActive && _navigator.Parent == null:
                    if (!SelectProbeEntry(item => item.IsDirectory && string.Equals(item.FullPath,
                        ApplicationData.Current.LocalFolder.Path, StringComparison.OrdinalIgnoreCase))) return false;
                    OnConfirm();
                    return true;
                case "select-audio" when browserReady && !_isMediaPlayerActive:
                    return SelectProbeEntry(item => !item.IsDirectory && FilePreviewService.IsAudioFile(Path.GetExtension(item.Name)));
                case "play" when browserReady && CurrentList.SelectedItem is EntryViewModel item &&
                    FilePreviewService.IsAudioFile(Path.GetExtension(item.Name)):
                    OnConfirm();
                    return true;
                case "fullscreen" when browserReady && _isMediaPlayerActive && MediaPreview.IsAudioMode:
                    OnRefresh();
                    return true;
                case "next" when !IsAnyOverlayVisible && !StartMenuControl.IsOpen &&
                    (_isAudioFullscreen || (_isMediaPlayerActive && MediaPreview.IsAudioMode)):
                    if (_isAudioFullscreen) NavigateAudioTrack(1);
                    else return NavigatePreviewTrack(1);
                    return true;
                case "previous" when !IsAnyOverlayVisible && !StartMenuControl.IsOpen &&
                    (_isAudioFullscreen || (_isMediaPlayerActive && MediaPreview.IsAudioMode)):
                    if (_isAudioFullscreen) NavigateAudioTrack(-1);
                    else return NavigatePreviewTrack(-1);
                    return true;
                case "back" when StartMenuControl.IsOpen || SettingsPageControl.IsVisible ||
                    _isAudioFullscreen || (_isMediaPlayerActive && MediaPreview.IsAudioMode):
                    OnBack();
                    return true;
                default:
                    return false;
            }
        }

        private bool SelectProbeEntry(Func<EntryViewModel, bool> predicate)
        {
            var items = CurrentList.Items;
            var entry = items.OfType<EntryViewModel>().FirstOrDefault(predicate);
            if (entry == null) return false;
            CurrentList.SelectedIndex = items.IndexOf(entry);
            return true;
        }
    }
}
#endif
