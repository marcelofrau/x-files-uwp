using System;
using System.IO;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.UI.Core;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media.Imaging;
using XFiles.Services;
using ZXing;
using ZXing.Common;

namespace XFiles.Controls
{
    public sealed partial class PortalSetupDialog : UserControl
    {
        public const string DocsUrl =
            "https://github.com/marcelofrau/x-files-uwp/blob/main/docs/PORTAL-APPDATA.md";

        private enum DialogMode
        {
            Probing,
            RelayDetected,
            Fallback
        }

        public Action OnClosed;
        public Action CredentialsRequested;
        public Action ResetCredentialsRequested;
        public event Action Connected;
        public bool IsVisible => Visibility == Visibility.Visible;

        private readonly DispatcherTimer _successTimer;
        private DialogMode _mode = DialogMode.Probing;
        private bool _qrRendered;
        private bool _connectedInvoked;

        public PortalSetupDialog()
        {
            this.InitializeComponent();
            _successTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(2200) };
            _successTimer.Tick += (s, e) =>
            {
                _successTimer.Stop();
                ProceedIntoPortal();
            };
        }

        /// <summary>
        /// Opens the portal connection flow. Always starts in the compact probing state
        /// (no QR code flashed) so XB Homebrew Vault Companion Relay can be discovered
        /// seamlessly; only falls back to the QR / loopback instructions if nothing responds.
        /// </summary>
        public void Show(string statusLine, string autoProbeMessage = null)
        {
            Log.Info("PortalSetupDialog.Show: status=\"{Status}\"", statusLine ?? "");
            _successTimer.Stop();
            _connectedInvoked = false;
            Canvas.SetZIndex(this, 300);
            Visibility = Visibility.Visible;
            Overlay.Visibility = Visibility.Visible;
            ReprobeResultText.Text = "";
            ReprobeProgress.Visibility = Visibility.Collapsed;
            SetButtonsEnabled(true);
            UpdateCredentialsButton();

            if (DevicePortalService.IsPortalConnected)
            {
                if (DevicePortalService.IsUsingRelay)
                    ShowRelayDetectedState();
                else
                    ProceedIntoPortal();
                return;
            }

            SetMode(DialogMode.Probing);
            ProbingMessageText.Text = autoProbeMessage ??
                "Checking Xbox Device Portal and scanning your local network for XB Homebrew Vault Relay…";
            StartReprobe(ProbingMessageText.Text);
        }

        /// <summary>
        /// Shows the XB Homebrew Vault Companion Relay notice (without QR code) when
        /// the relay was already discovered in the background before the user opened User Folders.
        /// </summary>
        public void ShowRelayNotice()
        {
            Log.Info("PortalSetupDialog.ShowRelayNotice: host={Host}", DevicePortalService.RelayHostLabel);
            _successTimer.Stop();
            _connectedInvoked = false;
            Canvas.SetZIndex(this, 300);
            Visibility = Visibility.Visible;
            Overlay.Visibility = Visibility.Visible;
            ShowRelayDetectedState();
        }

        private void SetMode(DialogMode mode)
        {
            _mode = mode;
            ProbingPanel.Visibility = mode == DialogMode.Probing ? Visibility.Visible : Visibility.Collapsed;
            RelayDetectedPanel.Visibility = mode == DialogMode.RelayDetected ? Visibility.Visible : Visibility.Collapsed;
            SetupFallbackPanel.Visibility = mode == DialogMode.Fallback ? Visibility.Visible : Visibility.Collapsed;

            if (mode == DialogMode.Fallback && !_qrRendered)
            {
                RenderQr(DocsUrl);
                _qrRendered = true;
            }
        }

        private void ShowRelayDetectedState()
        {
            var relay = DevicePortalService.ActiveRelay;
            RelayHostDetailText.Text = relay != null
                ? CompanionRelayCore.FormatRelayStatus(relay)
                : "Relay: XB Homebrew Vault";
            SetMode(DialogMode.RelayDetected);
            _successTimer.Interval = TimeSpan.FromMilliseconds(2200);
            _successTimer.Start();
        }

        private void ProceedIntoPortal()
        {
            _successTimer.Stop();
            if (!_connectedInvoked)
            {
                _connectedInvoked = true;
                Connected?.Invoke();
            }
            Close();
        }

        private void RenderQr(string url)
        {
            try
            {
                var writer = new BarcodeWriterGeneric
                {
                    Format = BarcodeFormat.QR_CODE,
                    Options = new EncodingOptions
                    {
                        Width = 240,
                        Height = 240,
                        Margin = 1
                    }
                };
                var matrix = writer.Encode(url);
                if (matrix == null)
                {
                    Log.Warn("PortalSetupDialog: QR encode returned null");
                    return;
                }
                int w = matrix.Width;
                int h = matrix.Height;
                var wb = new WriteableBitmap(w, h);
                var stream = wb.PixelBuffer.AsStream();
                var buffer = new byte[w * h * 4];
                for (int y = 0; y < h; y++)
                {
                    for (int x = 0; x < w; x++)
                    {
                        bool isBlack = matrix[x, y];
                        int offset = (y * w + x) * 4;
                        byte color = isBlack ? (byte)0 : (byte)255;
                        buffer[offset] = color;
                        buffer[offset + 1] = color;
                        buffer[offset + 2] = color;
                        buffer[offset + 3] = 255;
                    }
                }
                stream.Write(buffer, 0, buffer.Length);
                wb.Invalidate();
                QrImage.Source = wb;
                Log.Info("PortalSetupDialog: QR set ({W}x{H})", w, h);
            }
            catch (Exception ex)
            {
                Log.Warn("PortalSetupDialog: QR generation failed: {Error}", ex.Message);
            }
        }

        private void OnCredentialsClicked(object sender, RoutedEventArgs e)
        {
            Log.Dbg("PortalSetupDialog: credentials button clicked");
            if (DevicePortalService.HasCredentials)
            {
                Log.Dbg("PortalSetupDialog: creds present → reset flow");
                ResetCredentialsRequested?.Invoke();
                return;
            }
            StartCredentials();
        }

        private void OnRelayContinueClicked(object sender, RoutedEventArgs e)
        {
            Log.Dbg("PortalSetupDialog: relay continue clicked → drilling into portal");
            ProceedIntoPortal();
        }

        private void OnReprobeClicked(object sender, RoutedEventArgs e)
        {
            Log.Dbg("PortalSetupDialog: re-probe button clicked");
            StartReprobe("Scanning for Xbox Device Portal & XB Homebrew Vault Relay…");
        }

        private void OnCloseClicked(object sender, RoutedEventArgs e)
        {
            Log.Dbg("PortalSetupDialog: close button clicked");
            Close();
        }

        private void OnOverlayTapped(object sender, TappedRoutedEventArgs e)
        {
            Log.Dbg("PortalSetupDialog: overlay tapped → close");
            Close();
        }

        private void OnOverlayKeyDown(object sender, KeyRoutedEventArgs e)
        {
            switch (e.Key)
            {
                case Windows.System.VirtualKey.GamepadB:
                case Windows.System.VirtualKey.Escape:
                    e.Handled = true;
                    Log.Dbg("PortalSetupDialog: key {Key} → close", e.Key);
                    Close();
                    break;
                case Windows.System.VirtualKey.GamepadA:
                case Windows.System.VirtualKey.Enter:
                    e.Handled = true;
                    HandleButton(e.Key);
                    break;
                case Windows.System.VirtualKey.GamepadY:
                    e.Handled = true;
                    if (_mode == DialogMode.Fallback)
                        StartReprobe("Scanning for Xbox Device Portal & XB Homebrew Vault Relay…");
                    break;
                default:
                    e.Handled = true;
                    break;
            }
        }

        public void HandleDPad(Windows.System.VirtualKey key)
        {
            // Buttons are natively focusable; gamepad A/B/Y handled at overlay level.
        }

        public void HandleButton(Windows.System.VirtualKey key)
        {
            Log.Verb("PortalSetupDialog.HandleButton: key={Key} mode={Mode}", key, _mode);
            switch (key)
            {
                case Windows.System.VirtualKey.GamepadA:
                case Windows.System.VirtualKey.Enter:
                    if (_mode == DialogMode.RelayDetected)
                    {
                        ProceedIntoPortal();
                    }
                    else if (_mode == DialogMode.Fallback)
                    {
                        if (DevicePortalService.HasCredentials)
                            ResetCredentialsRequested?.Invoke();
                        else
                            StartCredentials();
                    }
                    break;
                case Windows.System.VirtualKey.GamepadY:
                    if (_mode == DialogMode.Fallback)
                        StartReprobe("Scanning for Xbox Device Portal & XB Homebrew Vault Relay…");
                    break;
                case Windows.System.VirtualKey.GamepadB:
                case Windows.System.VirtualKey.Escape:
                    Close();
                    break;
            }
        }

        private void StartCredentials()
        {
            Close();
            CredentialsRequested?.Invoke();
        }

        /// <summary>
        /// Starts a forced portal probe + LAN Companion Relay scan with on-screen feedback.
        /// </summary>
        public void StartReprobe(string message = "Probing portal…")
        {
            if (ReprobeProgress.Visibility == Visibility.Visible && _mode == DialogMode.Fallback)
            {
                Log.Dbg("PortalSetupDialog: probe already running, ignoring re-probe");
                return;
            }
            Log.Info("PortalSetupDialog: re-probing Device Portal & Companion Relay");
            if (_mode == DialogMode.Fallback)
            {
                ReprobeProgress.Visibility = Visibility.Visible;
                ReprobeResultText.Text = message;
                ReprobeResultText.Foreground = new Windows.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(255, 208, 176, 96));
                SetButtonsEnabled(false);
            }
            else
            {
                ProbingMessageText.Text = message;
            }
            DevicePortalService.ProbeCompleted -= OnReprobeCompleted;
            DevicePortalService.ProbeCompleted += OnReprobeCompleted;
            DevicePortalService.ProbeAsync(force: true);
        }

        private void OnReprobeCompleted()
        {
            DevicePortalService.ProbeCompleted -= OnReprobeCompleted;
            _ = Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
            {
                if (Visibility != Visibility.Visible) return;

                ReprobeProgress.Visibility = Visibility.Collapsed;
                SetButtonsEnabled(true);
                UpdateCredentialsButton();

                if (DevicePortalService.IsPortalConnected)
                {
                    if (DevicePortalService.IsUsingRelay)
                    {
                        Log.Info("PortalSetupDialog: connected via XB Homebrew Vault Companion Relay ({Host})",
                            DevicePortalService.RelayHostLabel);
                        ShowRelayDetectedState();
                    }
                    else
                    {
                        Log.Info("PortalSetupDialog: connected via direct loopback ({Url}) — opening User Folders",
                            DevicePortalService.BaseUrl);
                        ProceedIntoPortal();
                    }
                }
                else
                {
                    SetMode(DialogMode.Fallback);
                    if (DevicePortalService.RelayDetectedWithoutFilesystem)
                    {
                        ReprobeResultText.Text =
                            $"XB Homebrew Vault ({DevicePortalService.RelayHostLabel}) was found, but its Relay blocked filesystem access (HTTP 403). Update XB Homebrew Vault to v3.0+.";
                    }
                    else
                    {
                        ReprobeResultText.Text = "Status: " + DevicePortalService.ProbeStatus;
                    }
                    ReprobeResultText.Foreground = new Windows.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(255, 224, 102, 102));
                    Log.Warn("PortalSetupDialog: probe failed ({Status}) — showing fallback setup", DevicePortalService.ProbeStatus);
                }
            });
        }

        private void UpdateCredentialsButton()
        {
            CredentialsBtnText.Text = DevicePortalService.HasCredentials
                ? "Reset credentials"
                : "Enter credentials";
        }

        private void SetButtonsEnabled(bool enabled)
        {
            CredentialsBtn.IsEnabled = enabled;
            ReprobeBtn.IsEnabled = enabled;
            CloseBtn.IsEnabled = enabled;
        }

        private void Close()
        {
            if (Visibility == Visibility.Collapsed)
                return;
            _successTimer.Stop();
            ReprobeProgress.Visibility = Visibility.Collapsed;
            DevicePortalService.ProbeCompleted -= OnReprobeCompleted;
            Overlay.Visibility = Visibility.Collapsed;
            Visibility = Visibility.Collapsed;
            OnClosed?.Invoke();
        }
    }
}
