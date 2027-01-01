using System;
using System.Threading.Tasks;
using Windows.System;
using Windows.Storage;
using Windows.UI.Core;
using Windows.UI.ViewManagement;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Input;
using XFiles.FileSystem;
using static XFiles.FileSystem.TextEditorService;

namespace XFiles.Controls
{
    public sealed partial class TextEditorOverlay : UserControl
    {
        private string _language;

        private string _filePath;
        private string _fileName;
        private FileTier _fileTier;
        private LineEndingStyle _lineEnding;
        private string _detectedEncodingName;
        private bool _hasBom;
        private bool _isReadOnly;
        private bool _highlightEnabled;

        // When editing a portal file, the local path is the cache copy and this holds
        // the portal origin so Save uploads the result back to the console.
        private XFiles.Services.PortalFileEntry _portalEntry;

        // When editing a remote network file, the local path is a temp cache copy and
        // this holds the network origin so Save uploads the result back over SMB.
        private long _networkLocationId;
        private string _networkShare;
        private string _networkPath;
        public Func<long, string, string, string, Task<bool>> NetworkUploadBack;

        // HTML template parts (loaded once)
        private static string _highlightJs;
        private static string _highlightCss;
        private static string _editorJs;

        // Toast timer
        private DispatcherTimer _toastTimer;

        // Dirty state
        private DispatcherTimer _dirtyPollTimer;
        private bool _lastDirtyState;
        private bool _webViewReady;
        private DateTime _dirtySuppressUntil = DateTime.MinValue;

        // Unsaved dialog state
        private bool _isUnsavedDialogOpen;
        private TaskCompletionSource<UnsavedDialogResult> _unsavedTcs;

        // Event-driven keyboard input
        private bool _keyHandlerRegistered;

        // Pending JS config (applied after NavigationCompleted)
        private int _pendingMaxUndo;
        private bool _pendingHighlightEnabled;
        private string _pendingLanguage;

        // Virtual keyboard state
        private bool _isKeyboardVisible;
        private string _lastKeyboardText;

        private enum UnsavedDialogResult { Save, Discard, Cancel }

        public bool IsOpen => Visibility == Visibility.Visible;

        public Action OnClosed;

        public TextEditorOverlay()
        {
            this.InitializeComponent();
            _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1500) };
            _toastTimer.Tick += OnToastTimerTick;
            _dirtyPollTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _dirtyPollTimer.Tick += OnDirtyPollTick;

            // Virtual keyboard bridge
            KeyboardBridge.TextChanged += OnKeyboardBridgeTextChanged;
            KeyboardBridge.KeyDown += OnKeyboardBridgeKeyDown;
            _lastKeyboardText = "";
        }

        /// <summary>
        /// Open a text file in the editor.
        /// </summary>
        public async void Show(string filePath)
        {
            Show(filePath, null);
        }

        /// <summary>
        /// Open a text file in the editor. When <paramref name="portalEntry"/> is set,
        /// the local path is a portal cache copy and saving uploads it back to the console.
        /// </summary>
        public async void Show(string filePath, XFiles.Services.PortalFileEntry portalEntry)
        {
            ShowInternal(filePath, portalEntry, 0, null, null);
        }

        private async void ShowInternal(string filePath, XFiles.Services.PortalFileEntry portalEntry,
            long networkLocationId, string networkShare, string networkPath)
        {
            Log.Info("TextEditorOverlay.Show: {Path} portal={Portal} network={Network}",
                filePath, portalEntry != null, networkPath != null);

            _filePath = filePath;
            _fileName = System.IO.Path.GetFileName(filePath);
            _portalEntry = portalEntry;
            _networkLocationId = networkLocationId;
            _networkShare = networkShare;
            _networkPath = networkPath;
            _webViewReady = false;
            // Load file
            var result = await TextEditorService.LoadAsync(filePath);
            if (result == null)
            {
                Log.Warn("TextEditorOverlay.Show: failed to load {Path}", filePath);
                return;
            }

            _fileTier = result.Tier;
            _lineEnding = result.LineEnding;
            _detectedEncodingName = result.EncodingName;
            _hasBom = result.HasBom;
            _isReadOnly = result.IsBinary || _fileTier == FileTier.ReadOnly;
            _highlightEnabled = _fileTier == FileTier.FullEdit;

            // Load HTML assets
            await EnsureAssetsLoadedAsync();

            // Build and load HTML
            string lang = TextEditorService.GetHighlightLang(System.IO.Path.GetExtension(filePath));
            _language = lang;
            string html = BuildEditorHtml(result.Text, lang, _highlightEnabled);
            EditorWebView.NavigationCompleted -= OnEditorWebViewNavigated;
            EditorWebView.NavigationCompleted += OnEditorWebViewNavigated;
            EditorWebView.NavigateToString(html);

            // Show notification bar for readonly
            if (_fileTier == FileTier.ReadOnly)
            {
                string reason = result.IsBinary
                    ? "This file appears to be binary and cannot be edited."
                    : $"File too large to edit ({FormatFileSize(result.FileSize)}) — read-only mode.";
                NotificationText.Text = reason;
                NotificationBar.Visibility = Visibility.Visible;
            }
            else
            {
                NotificationBar.Visibility = Visibility.Collapsed;
            }

            // Store JS config (applied after NavigationCompleted)
            _pendingMaxUndo = 0;
            _pendingHighlightEnabled = _highlightEnabled;
            _pendingLanguage = lang;

            // Show overlay
            Visibility = Visibility.Visible;
            Log.Dbg("TextEditorOverlay: visibility=Visible, registering handlers");

            // Show HTML mouse cursor (LStick controls it on Xbox)
            Log.Dbg("TextEditorOverlay: HTML mouse cursor enabled for LStick");

            // Register keyboard handler
            if (!_keyHandlerRegistered)
            {
                Window.Current.CoreWindow.KeyDown += OnEditorKeyDown;
                _keyHandlerRegistered = true;
                Log.Dbg("TextEditorOverlay: CoreWindow.KeyDown registered");
            }
            else
            {
                Log.Warn("TextEditorOverlay: KeyDown already registered!");
            }

            // Populate sidebar
            FileNameText.Text = _fileName;
            UpdateSidebarStatus(false);
            EncodingText.Text = (_detectedEncodingName ?? "") + (_hasBom ? " (BOM)" : "");
            string le = _lineEnding == LineEndingStyle.CRLF ? "CRLF" :
                        _lineEnding == LineEndingStyle.LF ? "LF" :
                        _lineEnding == LineEndingStyle.CR ? "CR" : "";
            LineEndingText.Text = le;

            // Set file icon
            SetFileIcon(filePath);

            // Start dirty poll
            _lastDirtyState = false;
            _dirtyPollTimer.Start();

            // Update footer
            UpdateFooter();

            Log.Info("TextEditorOverlay: opened {File} — tier={Tier}, encoding={Encoding}, lang={Lang}",
                _fileName, _fileTier, _detectedEncodingName, lang);
        }

        /// <summary>
        /// Open a remote network text file in the editor. <paramref name="filePath"/> is a
        /// temp cache copy; on Save the local result is uploaded back over SMB via
        /// <see cref="NetworkUploadBack"/>.
        /// </summary>
        public void ShowNetwork(string filePath, long locationId, string share, string networkPath)
        {
            ShowInternal(filePath, null, locationId, share, networkPath);
        }

        /// <summary>
        /// Close the editor. Returns true if safe to close, false if user cancelled.
        /// </summary>
        public async Task<bool> ConfirmClose()
        {
            bool dirty = await InvokeJsBool("editor.isDirty()");
            // Sync cached state with JS truth so badge is correct
            if (dirty != _lastDirtyState)
            {
                _lastDirtyState = dirty;
                UpdateSidebarStatus(dirty);
            }
            Log.Dbg("TextEditorOverlay: ConfirmClose — isDirty={Dirty}", dirty);
            if (!dirty) return true;

            Log.Dbg("TextEditorOverlay: ConfirmClose — showing unsaved dialog");
            var result = await ShowUnsavedDialog();
            Log.Dbg("TextEditorOverlay: ConfirmClose — dialog result={Result}", result);
            switch (result)
            {
                case UnsavedDialogResult.Save:
                    Log.Info("TextEditorOverlay: ConfirmClose — saving then closing");
                    await HandleSaveAsync();
                    return true;
                case UnsavedDialogResult.Discard:
                    Log.Info("TextEditorOverlay: ConfirmClose — discarding changes");
                    await InvokeJs("editor.setDirty(false)");
                    return true;
                default:
                    Log.Dbg("TextEditorOverlay: ConfirmClose — cancelled, staying open");
                    return false;
            }
        }

        public void Close()
        {
            Log.Info("TextEditorOverlay.Close: begin");
            HideVirtualKeyboard();
            HideUnsavedDialog();
            _dirtyPollTimer.Stop();

            // Unregister keyboard handler
            if (_keyHandlerRegistered)
            {
                Window.Current.CoreWindow.KeyDown -= OnEditorKeyDown;
                _keyHandlerRegistered = false;
                Log.Dbg("TextEditorOverlay.Close: CoreWindow.KeyDown unregistered");
            }

            // Hide HTML mouse cursor
            try
            {
                _ = InvokeJs("editor.hideMouse()");
                Log.Dbg("TextEditorOverlay.Close: HTML mouse hidden");
            }
            catch (Exception ex)
            {
                Log.Warn("TextEditorOverlay.Close: mouse hide failed", ex);
            }

            Visibility = Visibility.Collapsed;
            _webViewReady = false;
            _networkLocationId = 0;
            _networkShare = null;
            _networkPath = null;
            _portalEntry = null;
            EditorWebView.NavigationCompleted -= OnEditorWebViewNavigated;
            try { EditorWebView.Navigate(new Uri("about:blank")); }
            catch (Exception ex) { Log.Warn("TextEditorOverlay.Close: blank nav failed", ex); }
            OnClosed?.Invoke();
        }

        private async System.Threading.Tasks.Task AttemptCloseAsync()
        {
            Log.Dbg("TextEditorOverlay: AttemptCloseAsync called — dirty={Dirty}, unsavedOpen={Unsaved}", _lastDirtyState, _isUnsavedDialogOpen);
            bool safe = await ConfirmClose();
            Log.Dbg("TextEditorOverlay: AttemptCloseAsync — ConfirmClose returned safe={Safe}", safe);
            if (safe) Close();
        }

        // ── Input routing (called by MillerColumnsPage) ────────

        public async void HandleDPadUp()    { if (!_isReadOnly) { await InvokeJs("editor.moveCursorUp(1)"); PullJsLogs("DPadUp"); } }
        public async void HandleDPadDown()  { if (!_isReadOnly) { await InvokeJs("editor.moveCursorDown(1)"); PullJsLogs("DPadDown"); } }
        public async void HandleDPadLeft()  { if (!_isReadOnly) { await InvokeJs("editor.moveCursorLeft(1)"); PullJsLogs("DPadLeft"); } }
        public async void HandleDPadRight() { if (!_isReadOnly) { await InvokeJs("editor.moveCursorRight(1)"); PullJsLogs("DPadRight"); } }

        // ── Keyboard input (event-driven) ────────────────────

        private void OnEditorKeyDown(CoreWindow sender, KeyEventArgs e)
        {
            if (!IsOpen || _isUnsavedDialogOpen) return;

            var key = e.VirtualKey;
#if EDITOR_INPUT_DEBUG
            Log.Verb("EditorKeyDown: key={Key} readOnly={RO}", key, _isReadOnly);
#endif

            switch (key)
            {
                case VirtualKey.Up:
                    if (!_isReadOnly) { InvokeJs("editor.moveCursorUp(1)"); PullJsLogs("Up"); }
                    e.Handled = true;
                    break;
                case VirtualKey.Down:
                    if (!_isReadOnly) { InvokeJs("editor.moveCursorDown(1)"); PullJsLogs("Down"); }
                    e.Handled = true;
                    break;
                case VirtualKey.Left:
                    if (!_isReadOnly) { InvokeJs("editor.moveCursorLeft(1)"); PullJsLogs("Left"); }
                    e.Handled = true;
                    break;
                case VirtualKey.Right:
                    if (!_isReadOnly) { InvokeJs("editor.moveCursorRight(1)"); PullJsLogs("Right"); }
                    e.Handled = true;
                    break;
                case VirtualKey.Home:
                    if (!_isReadOnly) { InvokeJs("editor.moveToLineStart()"); PullJsLogs("Home"); }
                    e.Handled = true;
                    break;
                case VirtualKey.End:
                    if (!_isReadOnly) { InvokeJs("editor.moveToLineEnd()"); PullJsLogs("End"); }
                    e.Handled = true;
                    break;
                case VirtualKey.PageUp:
                    if (!_isReadOnly) { InvokeJs("editor.jumpPageUp()"); PullJsLogs("PgUp"); }
                    e.Handled = true;
                    break;
                case VirtualKey.PageDown:
                    if (!_isReadOnly) { InvokeJs("editor.jumpPageDown()"); PullJsLogs("PgDn"); }
                    e.Handled = true;
                    break;
                case VirtualKey.GamepadMenu:
#if EDITOR_INPUT_DEBUG
                    Log.Verb("EditorKeyDown: Start → save");
#endif
                    HandleSave();
                    e.Handled = true;
                    break;
                default:
#if EDITOR_INPUT_DEBUG
                    Log.Verb("EditorKeyDown: unhandled key={Key}", key);
#endif
                    break;
            }
        }

        private async void PullJsLogs(string direction)
        {
            try
            {
                string logs = await InvokeJsStr("editor.getLogs()");
                if (!string.IsNullOrEmpty(logs))
                {
                    foreach (var line in logs.Split('\n'))
                    {
                        if (!string.IsNullOrWhiteSpace(line))
                        {
#if EDITOR_JS_DEBUG
                            Log.Verb("JS[{Dir}]: {Line}", direction, line);
#endif
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Warn("PullJsLogs failed", ex);
            }
        }

        public void HandleButton(VirtualKey key)
        {
#if DEBUG_EDITOR_INPUT
            Log.Info("EDITOR-DBG: HandleButton key={Key} unsavedOpen={Unsaved} keyboard={Keyboard} readOnly={RO} webViewReady={Wv}",
                key, _isUnsavedDialogOpen, _isKeyboardVisible, _isReadOnly, _webViewReady);
#endif

            if (_isUnsavedDialogOpen) { HandleUnsavedDialogButton(key); return; }

            switch (key)
            {
                case VirtualKey.GamepadB:
                    if (_isKeyboardVisible)
                    {
#if EDITOR_INPUT_DEBUG
                        Log.Verb("HandleButton: B → hide keyboard");
#endif
                        HideVirtualKeyboard();
                    }
                    else
                    {
#if EDITOR_INPUT_DEBUG
                        Log.Verb("HandleButton: B → AttemptCloseAsync");
#endif
                        _ = AttemptCloseAsync();
                    }
                    break;
                case VirtualKey.GamepadX:
#if DEBUG_EDITOR_INPUT
                    Log.Info("EDITOR-DBG: X → backspace (keyboard={Keyboard} readOnly={RO} webViewReady={Wv})",
                        _isKeyboardVisible, _isReadOnly, _webViewReady);
#endif
                    if (_isReadOnly)
                    {
#if DEBUG_EDITOR_INPUT
                        Log.Info("EDITOR-DBG: X suppressed — read-only");
#endif
                    }
                    else
                    {
                        InvokeJs("editor.backspace()");
                        PullJsLogs("backspace");
#if DEBUG_EDITOR_INPUT
                        Log.Info("EDITOR-DBG: X backspace dispatched");
#endif
                    }
                    break;
                case VirtualKey.GamepadY:
#if EDITOR_INPUT_DEBUG
                    Log.Verb("HandleButton: Y → newline");
#endif
                    if (!_isReadOnly) { InvokeJs("editor.insertNewline()"); PullJsLogs("newline"); }
                    break;
                case VirtualKey.GamepadA:
#if EDITOR_INPUT_DEBUG
                    Log.Verb("HandleButton: A → show virtual keyboard");
#endif
                    if (!_isReadOnly) { ShowVirtualKeyboard(); }
                    break;
                case VirtualKey.GamepadMenu:
#if EDITOR_INPUT_DEBUG
                    Log.Verb("HandleButton: Start → save");
#endif
                    HandleSave();
                    break;
                default:
#if EDITOR_INPUT_DEBUG
                    Log.Verb("HandleButton: unhandled key {Key}", key);
#endif
                    break;
            }
        }

        public void HandleStick(float x, float y)
        {
            if (Math.Abs(y) < 0.15f && Math.Abs(x) < 0.15f) return;
            InvokeJs($"editor.scrollViewport({x * 35:F1}, {-y * 35:F1})");
        }

        public void HandleLeftStick(float x, float y)
        {
            if (Math.Abs(y) < 0.15f && Math.Abs(x) < 0.15f) return;
            // Move HTML mouse cursor inside WebView
            // Y is inverted: gamepad positive Y = up, screen positive Y = down
            try
            {
                float speed = 18f;
                float dx = x * speed;
                float dy = -y * speed;
                _ = InvokeJs($"editor.moveMouse({dx:F1},{dy:F1})");
            }
            catch (Exception ex)
            {
                Log.Warn("HandleLeftStick: moveMouse failed", ex);
            }
        }

        // ── Pointer → caret sync ────────────────────────────────

        private void OnCoreWindowPointerMoved(Windows.UI.Core.CoreWindow sender, Windows.UI.Core.PointerEventArgs args)
        {
            if (!IsOpen || _isReadOnly) return;
            try
            {
                var pt = args.CurrentPoint.Position;
                var webViewToContent = EditorWebView.TransformToVisual(Window.Current.Content);
                var webViewOrigin = webViewToContent.TransformPoint(new Windows.Foundation.Point(0, 0));
                float localX = (float)(pt.X - webViewOrigin.X);
                float localY = (float)(pt.Y - webViewOrigin.Y);
#if POINTER_DEBUG
                Log.Verb("PointerMoved: raw=({RawX:F1},{RawY:F1}) webOrigin=({Wx:F1},{Wy:F1}) local=({Lx:F1},{Ly:F1})",
                    pt.X, pt.Y, webViewOrigin.X, webViewOrigin.Y, localX, localY);
#endif
                InvokeJs($"editor.setTextCursorAtPoint({localX:F1},{localY:F1})");
            }
            catch (Exception ex)
            {
                Log.Warn("OnCoreWindowPointerMoved failed", ex);
            }
        }

        // ── Virtual keyboard ──────────────────────────────────

        public void ShowVirtualKeyboard()
        {
            if (_isReadOnly || _isKeyboardVisible) return;

            Log.Dbg("TextEditorOverlay: showing virtual keyboard");
            _isKeyboardVisible = true;
            _lastKeyboardText = "";
            KeyboardBridge.Text = "";

            bool shown = false;
            try
            {
                // Focus the bridge BEFORE TryShow: the Xbox OSK slides in and closes
                // immediately if the focused control is not an editable field at that
                // moment. Focusing afterwards (as a fallback) leaves the previous
                // focus (WebView) active long enough for the OSK to hide itself.
                KeyboardBridge.Focus(FocusState.Programmatic);
                shown = InputPane.GetForCurrentView().TryShow();
                Log.Dbg("TextEditorOverlay: InputPane.TryShow result={Result}", shown);
            }
            catch (Exception ex)
            {
                Log.Warn("TextEditorOverlay: InputPane failed", ex);
            }

            if (shown)
            {
                KeyboardBridge.Focus(FocusState.Programmatic);
            }
            else
            {
                Log.Warn("TextEditorOverlay: virtual keyboard not available on this device");
                _isKeyboardVisible = false;
            }
        }

        public void HideVirtualKeyboard()
        {
            if (!_isKeyboardVisible) return;
            _isKeyboardVisible = false;

            try
            {
                InputPane.GetForCurrentView().TryHide();
            }
            catch (Exception ex)
            {
                Log.Warn("TextEditorOverlay: HideVirtualKeyboard failed", ex);
            }

            KeyboardBridge.Text = "";

            Log.Dbg("TextEditorOverlay: virtual keyboard hidden");
        }

        private void OnKeyboardBridgeTextChanged(object sender, TextChangedEventArgs e)
        {
            if (!_isKeyboardVisible || _isReadOnly) return;

            string currentText = KeyboardBridge.Text ?? "";

            if (currentText.Length > _lastKeyboardText.Length)
            {
                // The OSK inserts at the bridge caret, which can drift away from the
                // end (e.g. page navigation on the Xbox keyboard). Never assume a pure
                // append — locate the actual insertion point. Naively slicing from
                // _lastKeyboardText.Length forwards the stale last char forever.
                string newChars;
                if (currentText.StartsWith(_lastKeyboardText, StringComparison.Ordinal))
                {
                    newChars = currentText.Substring(_lastKeyboardText.Length);
                }
                else
                {
                    int firstDiff = 0;
                    while (firstDiff < _lastKeyboardText.Length &&
                           firstDiff < currentText.Length &&
                           _lastKeyboardText[firstDiff] == currentText[firstDiff])
                        firstDiff++;
                    int added = currentText.Length - _lastKeyboardText.Length;
                    newChars = currentText.Substring(firstDiff, Math.Min(added, currentText.Length - firstDiff));
                }

                string escaped = newChars.Replace("\\", "\\\\").Replace("'", "\\'").Replace("\n", "\\n").Replace("\r", "\\r");
#if DEBUG_EDITOR_INPUT
                Log.Info("EDITOR-DBG: Bridge INSERT {N} chars [{Chars}] (prev={Prev} now={Now})",
                    newChars.Length, newChars, _lastKeyboardText.Length, currentText.Length);
#endif
                _ = InvokeJs($"editor.insertText('{escaped}')");
                Log.Dbg("TextEditorOverlay: keyboard input forwarded: {Chars}", newChars);
            }
            else if (currentText.Length < _lastKeyboardText.Length)
            {
                int deleted = _lastKeyboardText.Length - currentText.Length;
#if DEBUG_EDITOR_INPUT
                Log.Info("EDITOR-DBG: Bridge DELETE {N} chars (prev={Prev} now={Now})",
                    deleted, _lastKeyboardText.Length, currentText.Length);
#endif
                for (int i = 0; i < deleted; i++)
                    _ = InvokeJs("editor.backspace()");
            }

            _lastKeyboardText = currentText;

            // Pin the bridge caret to the end so subsequent OSK keystrokes append
            // instead of inserting mid-text (prevents the stale-char bug recurring).
            KeyboardBridge.SelectionStart = currentText.Length;
            KeyboardBridge.SelectionLength = 0;
        }

        private void OnKeyboardBridgeKeyDown(object sender, KeyRoutedEventArgs e)
        {
            // Suppress gamepad button sounds by marking events as handled
            if (e.Key == VirtualKey.GamepadA || e.Key == VirtualKey.GamepadB ||
                e.Key == VirtualKey.GamepadX || e.Key == VirtualKey.GamepadY ||
                e.Key == VirtualKey.GamepadLeftShoulder || e.Key == VirtualKey.GamepadRightShoulder ||
                e.Key == VirtualKey.GamepadLeftTrigger || e.Key == VirtualKey.GamepadRightTrigger)
            {
#if DEBUG_EDITOR_INPUT
                Log.Info("EDITOR-DBG: Bridge KeyDown {Key} → marked handled", e.Key);
#endif
                e.Handled = true;
            }
        }

        // ── Save ───────────────────────────────────────────────

        private async void HandleSave()
        {
            await HandleSaveAsync();
        }

        private async Task HandleSaveAsync()
        {
            if (_isReadOnly) return;

            bool dirty = await InvokeJsBool("editor.isDirty()");
            if (!dirty)
            {
#if EDITOR_INPUT_DEBUG
                Log.Verb("TextEditorOverlay: no changes to save");
#endif
                return;
            }

            // Pre-flight: check if file is writable (e.g. read-only on disk)
            var writeError = XFiles.FileSystem.FileOperations.CheckWritable(_filePath, false);
            if (writeError != null)
            {
                Log.Warn("TextEditorOverlay: save blocked — {Reason}", writeError);
                ShowToast(writeError);
                StatusText.Text = "Cannot save";
                StatusText.Foreground = new Windows.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(255, 0xE0, 0x4B, 0x4B));
                StatusBadge.Background = new Windows.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(255, 0xE0, 0x4B, 0x4B));
                StatusBadge.Visibility = Visibility.Visible;
                return;
            }

            string content = await InvokeJsStr("editor.getText()");
            bool ok = await TextEditorService.SaveAsync(_filePath, content, _lineEnding, _hasBom);

            if (ok)
            {
                if (_portalEntry != null)
                {
                    await UploadToPortalAsync();
                }
                else if (_networkPath != null && NetworkUploadBack != null)
                {
                    bool uploaded = await NetworkUploadBack(_networkLocationId, _networkShare, _networkPath, _filePath);
                    if (uploaded)
                    {
                        ShowToast("Saved to server");
                    }
                    else
                    {
                        ShowToast("Saved locally — upload failed");
                        StatusText.Text = "Saved (local only)";
                    }
                }
                await InvokeJs("editor.setDirty(false)");
                _lastDirtyState = false;
                _dirtySuppressUntil = DateTime.Now.AddSeconds(2);
                Log.Info("TextEditorOverlay: saved {File}", _fileName);
                // Green badge + "Saved" status
                StatusText.Text = "Saved";
                StatusText.Foreground = new Windows.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(255, 0x00, 0x00, 0x00));
                StatusBadge.Background = new Windows.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(255, 0x93, 0xC4, 0x3C));
                StatusBadge.Visibility = Visibility.Visible;
                ShowToast("Saved");
            }
            else
            {
                Log.Warn("TextEditorOverlay: save failed for {File}", _fileName);
                ShowToast("Save failed — file may be read-only or in use");
                StatusText.Text = "Save failed";
                StatusText.Foreground = new Windows.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(255, 0xE0, 0x4B, 0x4B));
                StatusBadge.Background = new Windows.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(255, 0xE0, 0x4B, 0x4B));
                StatusBadge.Visibility = Visibility.Visible;
            }
        }

        private async Task UploadToPortalAsync()
        {
            try
            {
                await XFiles.Services.DevicePortalService.UploadPortalFileAsync(
                    _portalEntry.KnownFolder, _portalEntry.PackageFullName,
                    _portalEntry.PortalPath, _portalEntry.Name, _filePath, null);
                Log.Info("TextEditorOverlay: uploaded {File} back to portal", _portalEntry.Name);
                ShowToast("Saved to portal");
            }
            catch (Exception ex)
            {
                Log.Err("TextEditorOverlay: portal upload failed for {File}", ex, _portalEntry?.Name);
                ShowToast("Portal upload failed");
            }
        }

        // ── Toast ───────────────────────────────────────────────

        private async void OnDirtyPollTick(object sender, object e)
        {
            if (Visibility != Visibility.Visible || !_webViewReady) { return; }
            if (DateTime.Now < _dirtySuppressUntil) { return; }
            try
            {
                bool dirty = await InvokeJsBool("editor.isDirty()");
                if (dirty != _lastDirtyState)
                {
                    Log.Dbg("TextEditorOverlay: dirty state changed → {Dirty}", dirty);
                    _lastDirtyState = dirty;
                    UpdateSidebarStatus(dirty);
                }
            }
            catch (Exception ex)
            {
                Log.Warn("TextEditorOverlay: dirtyPoll failed", ex);
            }
        }

        private void UpdateSidebarStatus(bool dirty)
        {
            if (dirty)
            {
                StatusText.Text = "Modified";
                StatusText.Foreground = new Windows.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(255, 0x00, 0x00, 0x00));
                StatusBadge.Background = new Windows.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(255, 0xF1, 0xC4, 0x0F));
                StatusBadge.Visibility = Visibility.Visible;
            }
            else
            {
                StatusText.Text = "";
                StatusBadge.Visibility = Visibility.Collapsed;
            }
        }

        private void SetFileIcon(string filePath)
        {
            string ext = System.IO.Path.GetExtension(filePath).ToLowerInvariant();
            string iconFile = "ctx-generic-120.png";
            if (FileActionSheet.TextExts.Contains(ext)) iconFile = "ctx-text-120.png";
            else if (System.IO.Path.GetFileName(filePath).EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
                     || ext == ".7z" || ext == ".rar" || ext == ".tar" || ext == ".gz")
                iconFile = "ctx-archive-120.png";
            FileIconImage.Source = new Windows.UI.Xaml.Media.Imaging.BitmapImage(
                new System.Uri($"ms-appx:///Assets/Views/FileActionSheet/{iconFile}"));
        }

        private void ShowToast(string message)
        {
            SaveToastText.Text = message;
            SaveToast.Visibility = Visibility.Visible;
            _toastTimer.Stop();
            _toastTimer.Start();
        }

        private void OnToastTimerTick(object sender, object e)
        {
            _toastTimer.Stop();
            SaveToast.Visibility = Visibility.Collapsed;
        }

        // ── Footer ─────────────────────────────────────────────

        private void UpdateFooter()
        {
            // Single footer — always same state (no input mode toggle)
        }

        // ── Unsaved changes dialog ─────────────────────────────

        private Task<UnsavedDialogResult> ShowUnsavedDialog()
        {
            Log.Dbg("TextEditorOverlay: ShowUnsavedDialog — showing dialog");
            _unsavedTcs = new TaskCompletionSource<UnsavedDialogResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            _isUnsavedDialogOpen = true;
            UnsavedOverlay.Visibility = Visibility.Visible;
            return _unsavedTcs.Task;
        }

        private void HideUnsavedDialog()
        {
            _isUnsavedDialogOpen = false;
            UnsavedOverlay.Visibility = Visibility.Collapsed;
        }

        private void OnUnsavedSaveClicked(object sender, RoutedEventArgs e) => HandleUnsavedDialogButton(VirtualKey.GamepadA);
        private void OnUnsavedDiscardClicked(object sender, RoutedEventArgs e) => HandleUnsavedDialogButton(VirtualKey.GamepadX);
        private void OnUnsavedCancelClicked(object sender, RoutedEventArgs e) => HandleUnsavedDialogButton(VirtualKey.GamepadB);
        private void OnUnsavedOverlayTapped(object sender, TappedRoutedEventArgs e) => HandleUnsavedDialogButton(VirtualKey.GamepadB);

        private void HandleUnsavedDialogButton(VirtualKey key)
        {
            Log.Dbg("TextEditorOverlay: HandleUnsavedDialogButton key={Key} tcsComplete={Complete}",
                key, _unsavedTcs?.Task?.IsCompleted ?? true);

            if (_unsavedTcs == null || _unsavedTcs.Task.IsCompleted) return;

            UnsavedDialogResult result;
            switch (key)
            {
                case VirtualKey.GamepadA: result = UnsavedDialogResult.Save; break;
                case VirtualKey.GamepadX: result = UnsavedDialogResult.Discard; break;
                case VirtualKey.GamepadB: result = UnsavedDialogResult.Cancel; break;
                default: return;
            }
            HideUnsavedDialog();
            _unsavedTcs.TrySetResult(result);
        }

        // ── JS helpers ─────────────────────────────────────────

        private async void OnEditorWebViewNavigated(WebView sender, WebViewNavigationCompletedEventArgs args)
        {
            EditorWebView.NavigationCompleted -= OnEditorWebViewNavigated;
            // AllowFocusOnInteraction=False should prevent WebView from stealing focus,
            // but on Xbox the WebView can still trap focus. The visibility toggle trick
            // releases any residual focus (known workaround from UWP community).
            EditorWebView.Visibility = Visibility.Collapsed;
            EditorWebView.Visibility = Visibility.Visible;

            // Show HTML mouse cursor
            await InvokeJs("editor.showMouse()");
            Log.Dbg("TextEditorOverlay: HTML mouse cursor shown after WebView init");

            // Give JS a moment to init, then configure and ensure cursor is positioned
            await Task.Delay(100);
            await InvokeJs($"editor.setMaxUndo({_pendingMaxUndo})");
            await InvokeJs($"editor.setHighlightEnabled({BoolToLower(_pendingHighlightEnabled)})");
            if (!string.IsNullOrEmpty(_pendingLanguage))
                await InvokeJs($"editor.setLanguage('{_pendingLanguage}')");
            await InvokeJs("editor.updateBlockCursor()");
            _webViewReady = true;
            Log.Dbg("TextEditorOverlay: WebView initialized, focus released via visibility toggle");
        }

        private async Task InvokeJs(string script)
        {
            try
            {
                await EditorWebView.InvokeScriptAsync("eval", new[] { script });
            }
            catch (Exception ex)
            {
                Log.Warn("TextEditorOverlay.InvokeJs failed — script: {Script}", ex, script);
            }
        }

        private async Task<string> InvokeJsStr(string script)
        {
            try
            {
                return await EditorWebView.InvokeScriptAsync("eval", new[] { script });
            }
            catch (Exception ex)
            {
                Log.Warn("TextEditorOverlay.InvokeJsStr failed", ex);
                return "";
            }
        }

        private async Task<bool> InvokeJsBool(string script)
        {
            // EdgeHTML InvokeScriptAsync returns empty string for JS booleans.
            // Wrap to force explicit string return.
            string result = await InvokeJsStr($"(function() {{ return ({script}) ? 'true' : 'false'; }})()");
            return result == "true";
        }

        // ── HTML building ──────────────────────────────────────

        private static string BuildEditorHtml(string text, string lang, bool highlightEnabled)
        {
            string escapedText = System.Net.WebUtility.HtmlEncode(text);
            string langClass = !string.IsNullOrEmpty(lang) ? ("language-" + lang) : "";
            string highlightScript = highlightEnabled
                ? $"hljs.highlightBlock(document.querySelector('code'));"
                : "";

            return $@"<!DOCTYPE html>
<html>
<head>
<meta charset=""utf-8"">
<style>
  * {{ margin:0; padding:0; box-sizing:border-box; }}
  body {{ background:#0F1318; overflow:hidden; height:100vh; }}
  #editor {{
    display:flex; height:100vh; overflow:auto;
    font-family:'Consolas','Courier New',monospace;
    font-size:13px; color:#D4D4D4; line-height:1.5;
    white-space:pre;
  }}
  #line-numbers {{
    width:50px; min-width:50px;
    text-align:right; padding:8px 8px 8px 0;
    color:#5A5C60; user-select:none; pointer-events:none;
    font-family:'Consolas','Courier New',monospace;
    font-size:13px; line-height:1.5;
  }}
  #line-numbers div {{ height:1.5em; }}
  #code {{
    flex:1; padding:8px 12px; outline:none;
    font-family:'Consolas','Courier New',monospace;
    font-size:13px; line-height:1.5;
    tab-size:4; -moz-tab-size:4;
    overflow:visible;
    white-space:pre;
  }}
  ::selection {{ background:#264F78; }}
  ::-webkit-scrollbar {{ width:8px; height:8px; }}
  ::-webkit-scrollbar-track {{ background:#1A1D23; }}
  ::-webkit-scrollbar-thumb {{ background:#3A3D43; border-radius:4px; }}
  ::-webkit-scrollbar-thumb:hover {{ background:#5A5D63; }}
</style>
<style>{_highlightCss}</style>
</head>
<body>
<div id=""editor"" contenteditable=""true"" spellcheck=""false"">
  <div id=""line-numbers""></div>
  <pre><code id=""code"" class=""{langClass}"">{escapedText}</code></pre>
</div>
<script>{_highlightJs}</script>
<script>{_editorJs}</script>
<script>{highlightScript}</script>
</body>
</html>";
        }

        private static async Task EnsureAssetsLoadedAsync()
        {
            if (_highlightJs != null && _highlightCss != null && _editorJs != null)
                return;

            try
            {
                var jsFile = await StorageFile.GetFileFromApplicationUriAsync(
                    new Uri("ms-appx:///Assets/highlight.min.js"));
                _highlightJs = await FileIO.ReadTextAsync(jsFile);

                var cssFile = await StorageFile.GetFileFromApplicationUriAsync(
                    new Uri("ms-appx:///Assets/highlight-aco.css"));
                _highlightCss = await FileIO.ReadTextAsync(cssFile);

                var editorFile = await StorageFile.GetFileFromApplicationUriAsync(
                    new Uri("ms-appx:///Assets/editor.js"));
                _editorJs = await FileIO.ReadTextAsync(editorFile);

                Log.Dbg("TextEditorOverlay: assets loaded — JS={JsLen}, CSS={CssLen}, Editor={EditorLen}",
                    _highlightJs.Length, _highlightCss.Length, _editorJs.Length);
            }
            catch (Exception ex)
            {
                Log.Err("TextEditorOverlay: failed to load assets", ex);
                _highlightJs = "";
                _highlightCss = "";
                _editorJs = "";
            }
        }

        private static string BoolToLower(bool value) => value ? "true" : "false";
    }
}
