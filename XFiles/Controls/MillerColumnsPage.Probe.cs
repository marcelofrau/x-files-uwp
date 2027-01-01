using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading.Tasks;
using Windows.ApplicationModel;
using Windows.Data.Json;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.Streams;
using Windows.System;
using Windows.System.Profile;
using Windows.UI.Core;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Media.Imaging;
using XFiles.Audio;
using XFiles.FileSystem;
using XFiles.Services;

namespace XFiles.Controls
{
    public sealed partial class MillerColumnsPage
    {
        private ProbeServer _probeServer;
        private readonly Stopwatch _probeUptime = Stopwatch.StartNew();

#if DEBUG
        private DispatcherTimer _probeTimer;
        private bool _probeBusy;
        private string _lastProbeRequest;
#endif

        private void StartProbe()
        {
            if (_probeServer == null)
            {
                string logPath = Path.Combine(ApplicationData.Current.LocalFolder.Path, "logs", "xfiles.log");
                _probeServer = new ProbeServer(new ProbeServerConfig
                {
                    Port = ProbeHelpers.DefaultPort,
                    LogFilePath = logPath,
                    GetStatusJsonAsync = BuildProbeStatusJsonAsync,
                    GetEntriesJsonAsync = BuildProbeEntriesJsonAsync,
                    CaptureScreenshotPngAsync = CaptureProbeScreenshotPngAsync,
                    OnControlAsync = HandleProbeControlAsync,
                });
                _probeServer.Start();
            }

#if DEBUG
            if (_probeTimer == null)
            {
                _probeTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
                _probeTimer.Tick += OnProbeTick;
                _probeTimer.Start();
                Log.Dbg("Xbox probe: Device Portal command reader started");
            }
#endif
        }

        private void StopProbe()
        {
            if (_probeServer != null)
            {
                _probeServer.Stop();
                _probeServer = null;
            }

#if DEBUG
            if (_probeTimer != null)
            {
                _probeTimer.Stop();
                _probeTimer.Tick -= OnProbeTick;
                _probeTimer = null;
            }
#endif
        }

        private async Task<(bool Ok, T Value)> RunOnUiWithTimeoutAsync<T>(Func<T> func, int timeoutMs = 2000)
        {
            var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            _ = Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
            {
                try { tcs.TrySetResult(func()); }
                catch (Exception ex) { tcs.TrySetException(ex); }
            });

            var completed = await Task.WhenAny(tcs.Task, Task.Delay(timeoutMs));
            if (completed != tcs.Task)
                return (false, default);
            return (true, await tcs.Task);
        }

        private async Task<string> BuildProbeStatusJsonAsync()
        {
            var v = Package.Current.Id.Version;
            string version = $"{v.Major}.{v.Minor}.{v.Build}.{v.Revision}";
            double memMb = Math.Round(GC.GetTotalMemory(false) / (1024.0 * 1024.0), 1);

            var (uiOk, uiJson) = await RunOnUiWithTimeoutAsync(() =>
            {
                var cur = _navigator?.Current;
                var prev = _navigator?.Preview;
                var sel = CurrentList?.SelectedItem as EntryViewModel;

                var root = new JsonObject
                {
                    ["uiThreadResponsive"] = JsonValue.CreateBooleanValue(true),
                    ["version"] = JsonValue.CreateStringValue(version),
                    ["deviceFamily"] = JsonValue.CreateStringValue(AnalyticsInfo.VersionInfo.DeviceFamily ?? ""),
                    ["uptimeSec"] = JsonValue.CreateNumberValue(Math.Round(_probeUptime.Elapsed.TotalSeconds, 1)),
                    ["managedMemoryMB"] = JsonValue.CreateNumberValue(memMb),
                    ["probePort"] = JsonValue.CreateNumberValue(_probeServer?.BoundPort ?? 0),
                };

                var nav = new JsonObject
                {
                    ["currentPath"] = JsonValue.CreateStringValue(cur?.Path ?? ""),
                    ["currentLabel"] = JsonValue.CreateStringValue(cur?.Label ?? ""),
                    ["isNetwork"] = JsonValue.CreateBooleanValue(cur?.IsNetwork ?? false),
                    ["isArchive"] = JsonValue.CreateBooleanValue(cur?.IsArchive ?? false),
                    ["isPortal"] = JsonValue.CreateBooleanValue(cur?.IsPortal ?? false),
                    ["networkPath"] = JsonValue.CreateStringValue(cur?.NetworkPath ?? ""),
                    ["selectedIndex"] = JsonValue.CreateNumberValue(CurrentList?.SelectedIndex ?? -1),
                    ["entryCount"] = JsonValue.CreateNumberValue(CurrentList?.Items?.Count ?? 0),
                    ["selectedName"] = JsonValue.CreateStringValue(sel?.Name ?? ""),
                    ["selectedIsDir"] = JsonValue.CreateBooleanValue(sel?.IsDirectory ?? false),
                    ["selectedIsArchive"] = JsonValue.CreateBooleanValue(sel?.IsArchive ?? false),
                    ["previewLabel"] = JsonValue.CreateStringValue(prev?.Label ?? ""),
                    ["previewType"] = JsonValue.CreateStringValue(prev?.PreviewType.ToString() ?? "None"),
                    ["previewHeader"] = JsonValue.CreateStringValue(PreviewHeader?.Text ?? ""),
                    ["previewStatus"] = JsonValue.CreateStringValue(PreviewStatus?.Text ?? ""),
                    ["previewLoadingVisible"] = JsonValue.CreateBooleanValue(PreviewLoading?.Visibility == Visibility.Visible),
                    ["previewMediaPanelVisible"] = JsonValue.CreateBooleanValue(PreviewMediaPanel?.Visibility == Visibility.Visible),
                };
                root["navigation"] = nav;

                var fsSession = FsVideoSession;
                var media = new JsonObject
                {
                    ["isMediaPlayerActive"] = JsonValue.CreateBooleanValue(_isMediaPlayerActive),
                    ["isAudioMode"] = JsonValue.CreateBooleanValue(MediaPreview?.IsAudioMode ?? false),
                    ["isVideoFullscreen"] = JsonValue.CreateBooleanValue(VideoFullScreenPanel?.Visibility == Visibility.Visible),
                    ["isAudioFullscreen"] = JsonValue.CreateBooleanValue(_isAudioFullscreen),
                    ["audioPlaying"] = JsonValue.CreateBooleanValue(AudioLevelService.Instance.IsPlaying),
                    ["audioPosSec"] = JsonValue.CreateNumberValue(Math.Round(AudioLevelService.Instance.Position.TotalSeconds, 2)),
                    ["audioDurSec"] = JsonValue.CreateNumberValue(Math.Round(AudioLevelService.Instance.Duration.TotalSeconds, 2)),
                    ["videoOpened"] = JsonValue.CreateBooleanValue(MediaPreview?.IsVideoOpened ?? false),
                    ["videoLoading"] = JsonValue.CreateBooleanValue(MediaPreview?.IsLoadingPlayback ?? false),
                    ["mediaTimeText"] = JsonValue.CreateStringValue(MediaPreview?.DiagnosticTimeText ?? ""),
                    ["fsVideoPlaying"] = JsonValue.CreateBooleanValue(_fsVideoPlaying),
                    ["fsVideoPosSec"] = JsonValue.CreateNumberValue(Math.Round(fsSession?.Position.TotalSeconds ?? 0, 2)),
                    ["fsVideoDurSec"] = JsonValue.CreateNumberValue(Math.Round(fsSession?.NaturalDuration.TotalSeconds ?? 0, 2)),
                    ["fsVideoWidth"] = JsonValue.CreateNumberValue(fsSession?.NaturalVideoWidth ?? 0),
                    ["fsVideoHeight"] = JsonValue.CreateNumberValue(fsSession?.NaturalVideoHeight ?? 0),
                    ["hdrModeActive"] = JsonValue.CreateBooleanValue(HdmiDisplayModeService.Instance.IsHdrModeActive),
                };
                root["media"] = media;

                var overlays = new JsonObject
                {
                    ["startMenuOpen"] = JsonValue.CreateBooleanValue(StartMenuControl?.IsOpen ?? false),
                    ["settingsOpen"] = JsonValue.CreateBooleanValue(SettingsPageControl?.IsVisible ?? false),
                    ["fileActionSheetOpen"] = JsonValue.CreateBooleanValue(FileActionSheetControl?.IsOpen ?? false),
                    ["alertOpen"] = JsonValue.CreateBooleanValue(AlertDialogControl?.Visibility == Visibility.Visible),
                    ["errorOpen"] = JsonValue.CreateBooleanValue(ErrorOverlay?.Visibility == Visibility.Visible),
                    ["aboutOpen"] = JsonValue.CreateBooleanValue(AboutOverlay?.Visibility == Visibility.Visible),
                    ["logsOpen"] = JsonValue.CreateBooleanValue(LogsPageControl?.IsVisible ?? false),
                    ["videoTrackMenuOpen"] = JsonValue.CreateBooleanValue(VideoTrackMenuControl?.IsOpen ?? false),
                    ["imageFullscreen"] = JsonValue.CreateBooleanValue(ImageFullScreen?.Visibility == Visibility.Visible),
                    ["pdfFullscreen"] = JsonValue.CreateBooleanValue(PdfFullScreen?.Visibility == Visibility.Visible),
                    ["textEditorOpen"] = JsonValue.CreateBooleanValue(TextEditorOverlayControl?.Visibility == Visibility.Visible),
                    ["batchMode"] = JsonValue.CreateBooleanValue(_isBatchMode),
                };
                root["overlays"] = overlays;

                return root.Stringify();
            }, timeoutMs: 2000);

            if (uiOk) return uiJson;

            var fallback = new JsonObject
            {
                ["uiThreadResponsive"] = JsonValue.CreateBooleanValue(false),
                ["version"] = JsonValue.CreateStringValue(version),
                ["uptimeSec"] = JsonValue.CreateNumberValue(Math.Round(_probeUptime.Elapsed.TotalSeconds, 1)),
                ["managedMemoryMB"] = JsonValue.CreateNumberValue(memMb),
                ["error"] = JsonValue.CreateStringValue("UI dispatcher timed out (>2000ms)")
            };
            return fallback.Stringify();
        }

        private async Task<string> BuildProbeEntriesJsonAsync()
        {
            var (uiOk, json) = await RunOnUiWithTimeoutAsync(() =>
            {
                var arr = new JsonArray();
                int selIdx = CurrentList?.SelectedIndex ?? -1;
                var items = CurrentList?.Items;
                if (items != null)
                {
                    int limit = Math.Min(items.Count, 250);
                    for (int i = 0; i < limit; i++)
                    {
                        if (items[i] is EntryViewModel vm)
                        {
                            arr.Add(new JsonObject
                            {
                                ["index"] = JsonValue.CreateNumberValue(i),
                                ["name"] = JsonValue.CreateStringValue(vm.Name ?? ""),
                                ["isDir"] = JsonValue.CreateBooleanValue(vm.IsDirectory),
                                ["isArchive"] = JsonValue.CreateBooleanValue(vm.IsArchive),
                                ["isNetwork"] = JsonValue.CreateBooleanValue(vm.IsNetwork),
                                ["sizeBytes"] = JsonValue.CreateNumberValue(vm.SizeBytes),
                                ["selected"] = JsonValue.CreateBooleanValue(i == selIdx),
                            });
                        }
                    }
                }
                return arr.Stringify();
            });
            return uiOk ? json : "[]";
        }

        private async Task<byte[]> CaptureProbeScreenshotPngAsync()
        {
            var tcs = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
            _ = Dispatcher.RunAsync(CoreDispatcherPriority.Normal, async () =>
            {
                try
                {
                    var target = Window.Current?.Content;
                    if (target == null)
                    {
                        tcs.TrySetResult(null);
                        return;
                    }

                    var rtb = new RenderTargetBitmap();
                    await rtb.RenderAsync(target, 960, 540);
                    IBuffer pixelBuffer = await rtb.GetPixelsAsync();
                    byte[] pixels = pixelBuffer.ToArray();

                    using (var ms = new InMemoryRandomAccessStream())
                    {
                        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, ms);
                        encoder.SetPixelData(
                            BitmapPixelFormat.Bgra8,
                            BitmapAlphaMode.Premultiplied,
                            (uint)rtb.PixelWidth,
                            (uint)rtb.PixelHeight,
                            96.0,
                            96.0,
                            pixels);
                        await encoder.FlushAsync();

                        var bytes = new byte[ms.Size];
                        using (var reader = new DataReader(ms.GetInputStreamAt(0)))
                        {
                            await reader.LoadAsync((uint)ms.Size);
                            reader.ReadBytes(bytes);
                        }
                        tcs.TrySetResult(bytes);
                    }
                }
                catch (Exception ex)
                {
                    Log.Warn("ProbeServer: screenshot capture failed: {Error}", ex.Message);
                    tcs.TrySetResult(null);
                }
            });

            var completed = await Task.WhenAny(tcs.Task, Task.Delay(4000));
            return completed == tcs.Task ? await tcs.Task : null;
        }

        private async Task<ProbeControlResult> HandleProbeControlAsync(string path, string query)
        {
            if (path == "/key")
            {
                string name = ProbeHelpers.QueryParam(query, "name");
                if (string.IsNullOrEmpty(name))
                    return new ProbeControlResult { Ok = false, HttpStatus = 400, Message = "missing 'name' query param" };

                var (uiOk, accepted) = await RunOnUiWithTimeoutAsync(() => DispatchProbeKey(name));
                if (!uiOk)
                    return new ProbeControlResult { Ok = false, HttpStatus = 503, Message = "UI dispatcher timed out" };
                return accepted
                    ? new ProbeControlResult { Ok = true, Message = $"dispatched key '{name}'" }
                    : new ProbeControlResult { Ok = false, HttpStatus = 400, Message = $"unknown key '{name}'" };
            }

            if (path == "/input")
            {
                string seq = ProbeHelpers.QueryParam(query, "seq");
                var steps = ProbeHelpers.ParseInputSequence(seq);
                if (steps.Count == 0)
                    return new ProbeControlResult { Ok = false, HttpStatus = 400, Message = "missing or empty 'seq' query param" };

                int executed = 0;
                foreach (var (key, delayMs) in steps)
                {
                    if (key != "none" && key != "wait")
                    {
                        var (uiOk, accepted) = await RunOnUiWithTimeoutAsync(() => DispatchProbeKey(key));
                        if (!uiOk)
                            return new ProbeControlResult { Ok = false, HttpStatus = 503, Message = $"UI timed out at step {executed + 1} ('{key}')" };
                        if (!accepted)
                            return new ProbeControlResult { Ok = false, HttpStatus = 400, Message = $"unknown key '{key}' at step {executed + 1}" };
                        executed++;
                    }
                    if (delayMs > 0)
                        await Task.Delay(delayMs);
                }
                return new ProbeControlResult { Ok = true, Message = $"executed {executed} key step(s)" };
            }

            if (path == "/select")
            {
                string idxStr = ProbeHelpers.QueryParam(query, "index");
                string name = ProbeHelpers.QueryParam(query, "name");

                var (uiOk, res) = await RunOnUiWithTimeoutAsync(() =>
                {
                    var items = CurrentList?.Items;
                    if (items == null || items.Count == 0)
                        return (false, "current list is empty");

                    if (!string.IsNullOrEmpty(idxStr) && int.TryParse(idxStr, out int idx))
                    {
                        if (idx < 0 || idx >= items.Count)
                            return (false, $"index {idx} out of range [0..{items.Count - 1}]");
                        CurrentList.SelectedIndex = idx;
                        CurrentList.ScrollIntoView(items[idx]);
                        return (true, $"selected index {idx}");
                    }

                    if (!string.IsNullOrEmpty(name))
                    {
                        for (int i = 0; i < items.Count; i++)
                        {
                            if (items[i] is EntryViewModel vm &&
                                vm.Name != null &&
                                vm.Name.IndexOf(name, StringComparison.OrdinalIgnoreCase) >= 0)
                            {
                                CurrentList.SelectedIndex = i;
                                CurrentList.ScrollIntoView(items[i]);
                                return (true, $"selected [{i}] '{vm.Name}'");
                            }
                        }
                        return (false, $"no entry matching '{name}'");
                    }

                    return (false, "provide 'index' or 'name'");
                });

                if (!uiOk)
                    return new ProbeControlResult { Ok = false, HttpStatus = 503, Message = "UI dispatcher timed out" };
                return new ProbeControlResult { Ok = res.Item1, HttpStatus = res.Item1 ? 200 : 400, Message = res.Item2 };
            }

            if (path == "/action")
            {
                string name = ProbeHelpers.QueryParam(query, "name");
                if (string.IsNullOrEmpty(name))
                    return new ProbeControlResult { Ok = false, HttpStatus = 400, Message = "missing 'name' query param" };

                var (uiOk, accepted) = await RunOnUiWithTimeoutAsync(() => DispatchProbeAction(name));
                if (!uiOk)
                    return new ProbeControlResult { Ok = false, HttpStatus = 503, Message = "UI dispatcher timed out" };
                return accepted
                    ? new ProbeControlResult { Ok = true, Message = $"executed action '{name}'" }
                    : new ProbeControlResult { Ok = false, HttpStatus = 409, Message = $"action '{name}' not available or unknown" };
            }

            return new ProbeControlResult { Ok = false, HttpStatus = 404, Message = "unknown control route" };
        }

        private bool DispatchProbeKey(string key)
        {
            switch (key.Trim().ToLowerInvariant())
            {
                case "up": OnDPadUp(); return true;
                case "down": OnDPadDown(); return true;
                case "left": OnDPadLeft(); return true;
                case "right": OnDPadRight(); return true;
                case "a":
                case "confirm": OnConfirm(); return true;
                case "b":
                case "back": OnBack(); return true;
                case "x":
                case "fullscreen":
                case "refresh": OnRefresh(); return true;
                case "y":
                case "context": OnContextMenu(); return true;
                case "start":
                case "menu": OnSettings(); return true;
                case "view":
                case "batch": OnToggleBatch(); return true;
                case "lb":
                case "prev": OnPageUp(); return true;
                case "rb":
                case "next": OnPageDown(); return true;
                case "lt": OnSeekBack(); return true;
                case "rt": OnSeekForward(); return true;
                default: return false;
            }
        }

        private bool DispatchProbeAction(string action)
        {
            switch (action.Trim().ToLowerInvariant())
            {
                case "menu":
                    _ = ShowStartMenuAsync();
                    return true;
                case "about":
                    ShowAbout();
                    return true;
                case "logs":
                    LogsPageControl.Show();
                    return true;
                case "stop-player":
                    MediaPreview.StopPlayer();
                    UpdateMediaPlayerFocusUI();
                    return true;
                case "close-fullscreen":
                    if (VideoFullScreenPanel.Visibility == Visibility.Visible) CloseVideoFullScreen();
                    if (_isAudioFullscreen) CloseAudioFullscreen();
                    if (ImageFullScreen.Visibility == Visibility.Visible) ImageFullScreen.Close();
                    return true;
                case "refresh":
                    _ = _navigator.RefreshCurrentAsync();
                    return true;
                default:
#if DEBUG
                    return ApplyProbeAction(action);
#else
                    return false;
#endif
            }
        }

#if DEBUG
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
#endif
    }
}
