using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Windows.Foundation;
using Windows.System;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Shapes;
using XFiles.FileSystem;
using XFiles.Metadata;

namespace XFiles.Controls
{
    public sealed partial class FilePropertiesDialog : UserControl
    {
        private static readonly SolidColorBrush UsedBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0x6A, 0xC2, 0x5A));
        private static readonly SolidColorBrush FreeBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0x3A, 0x7B, 0xD5));
        private static readonly SolidColorBrush DarkUsedBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0x22, 0x3E, 0x1D));
        private static readonly SolidColorBrush DarkFreeBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0x1F, 0x3A, 0x5F));
        private static readonly SolidColorBrush MutedBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(0x66, 0xFF, 0xFF, 0xFF));
        private static readonly SolidColorBrush TextBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF));
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, ulong> _driveTotals =
            new System.Collections.Concurrent.ConcurrentDictionary<string, ulong>();

        private static readonly FontFamily TitleFont = new FontFamily("ms-appx:///Assets/Fonts/Oxanium-Bold.ttf#Oxanium");

        private static readonly HashSet<string> ImageExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        { ".png", ".jpg", ".jpeg", ".gif", ".bmp" };
        private static readonly HashSet<string> AudioExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        { ".mp3", ".flac", ".wav", ".m4a", ".aac" };
        private static readonly HashSet<string> VideoExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        { ".mp4", ".mkv", ".avi", ".mov", ".webm", ".wmv", ".ts" };
        private static readonly HashSet<string> TextExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        { ".txt", ".log", ".md", ".csv", ".json", ".xml", ".yaml", ".yml", ".ini", ".cfg", ".conf",
          ".cs", ".js", ".ts", ".py", ".lua", ".sh", ".bat", ".ps1", ".css", ".html", ".htm",
          ".sql", ".rb", ".go", ".rs", ".java", ".c", ".cpp", ".h", ".hpp", ".xml", ".xaml" };

        public bool IsOpen => Visibility == Visibility.Visible;

        public string CurrentPath => _entry?.FullPath;

        public bool CurrentIsDirectory => _entry?.IsDirectory ?? false;

        /// <summary>Re-shows the dialog for the same entry (attributes may have changed).</summary>
        public void Reload(ArchiveBrowser browser)
        {
            if (_entry == null) return;
            Log.Info("FilePropertiesDialog.Reload: {Name}", _entry.Name);
            Show(_entry, browser);
        }

        private CancellationTokenSource _scanCts;
        private FileEntry _entry;
        private ArchiveBrowser _browser;

        public FilePropertiesDialog()
        {
            this.InitializeComponent();
        }

        public void Show(FileEntry entry, ArchiveBrowser browser = null)
        {
            Log.Info("FilePropertiesDialog.Show: {Name} (thread {Thread})", entry?.Name, Environment.CurrentManagedThreadId);
            if (entry == null)
            {
                Log.Warn("FilePropertiesDialog.Show: null entry");
                return;
            }

            _scanCts?.Cancel();
            _scanCts = new CancellationTokenSource();
            _entry = entry;
            _browser = browser;

            RowsPanel.Children.Clear();
            _rows.Clear();
            PieHost.Children.Clear();
            CompressionCanvas?.Children.Clear();
            VisualPanel.Visibility = Visibility.Collapsed;
            CompressionVisual.Visibility = Visibility.Collapsed;
            if (PieCaptionRow1 != null)
            {
                PieCaptionRow1.Visibility = Visibility.Collapsed;
                PieCaptionRow2.Visibility = Visibility.Collapsed;
            }
            if (CompressionCaption != null) CompressionCaption.Visibility = Visibility.Collapsed;
            StatusText.Text = "";
            PermissionsHint.Visibility = Visibility.Collapsed;
            if (_scanBar != null) _scanBar.Visibility = Visibility.Collapsed;
            HeaderIcon.Visibility = Visibility.Visible;
            TitleText.Text = entry.Name;
            NameText.Text = entry.IsDirectory ? "Folder Properties" : "File Properties";

            bool isInArchive = !string.IsNullOrEmpty(entry.ArchiveRootPath);

            if (isInArchive)
            {
                ShowArchiveEntry(entry);
            }
            else if (entry.IsNetwork)
            {
                ShowNetworkEntry(entry);
            }
            else if (entry.IsDirectory)
            {
                ShowFolderEntry(entry);
            }
            else
            {
                ShowFileEntry(entry);
            }

            Overlay.Visibility = Visibility.Visible;
            Visibility = Visibility.Visible;
        }

        public void Close()
        {
            _scanCts?.Cancel();
            if (_scanBar != null) _scanBar.Visibility = Visibility.Collapsed;
            Overlay.Visibility = Visibility.Collapsed;
            Visibility = Visibility.Collapsed;
            Log.Info("FilePropertiesDialog.Close: {Name}", _entry?.Name);
        }

        /// <summary>Router entry: dpad pages the row list; B closes; Y opens permissions (local only).</summary>
        public void HandleDPad(VirtualKey key)
        {
            if (key == VirtualKey.Up)
            {
                double v = RowsScrollViewer.VerticalOffset;
                RowsScrollViewer.ChangeView(null, Math.Max(0, v - 32), null, true);
            }
            else if (key == VirtualKey.Down)
            {
                double v = RowsScrollViewer.VerticalOffset;
                RowsScrollViewer.ChangeView(null, v + 32, null, true);
            }
        }

        public event Action PermissionsRequested;

        /// <summary>Router entry: button handling for the dialog.</summary>
        public void HandleButton(VirtualKey key)
        {
            switch (key)
            {
                case VirtualKey.GamepadB:
                case VirtualKey.Escape:
                    Close();
                    break;
                case VirtualKey.GamepadY:
                case VirtualKey.Y:
                    if (PermissionsHint.Visibility == Visibility.Visible)
                    {
                        Log.Info("FilePropertiesDialog: permissions requested for {Name}", _entry?.Name);
                        PermissionsRequested?.Invoke();
                    }
                    break;
            }
        }

        // ---------- local folder: incremental background scan + pie ----------

        private void ShowFolderEntry(FileEntry entry)
        {
            string path = entry.FullPath ?? "";
            AddRow("Type", "Folder");
            AddRow("Location", path);

            var (attrs, created, modified, accessed) = FileOperations.TryGetItemInfo(path);
            if (modified.HasValue) AddRow("Modified", modified.Value.ToLocalTime().ToString("g"));
            if (created.HasValue) AddRow("Created", created.Value.ToLocalTime().ToString("g"));
            if (accessed.HasValue) AddRow("Accessed", accessed.Value.ToLocalTime().ToString("g"));
            if (attrs != 0) AddRow("Attributes", FormatAttributes(attrs));
            PermissionsHint.Visibility = Visibility.Visible;

            VisualPanel.Visibility = Visibility.Visible;
            if (PieCaptionRow1 != null)
            {
                PieCaptionRow1.Visibility = Visibility.Visible;
                PieCaptionRow2.Visibility = Visibility.Visible;
            }
            AddRow("Total size", "Calculating…");
            AddRow("Files", "Calculating…");
            AddRow("Subfolders", "Calculating…");
            AddProgressBarRow();

            StatusText.Text = "Reading folder…";
            var ct = _scanCts.Token;

            // Progress<T> must be created on the UI thread so its callback posts
            // through the dispatcher; creating it inside Task.Run captures the
            // thread-pool context and crashes with RPC_E_WRONG_THREAD on XAML.
            var uiProgress = new Progress<DirectoryStatsSnapshot>(snapshot =>
            {
                if (ct.IsCancellationRequested) return;
                ulong total = 0;
                if (_driveTotals.TryGetValue(path, out ulong knownTotal)) total = knownTotal;
                RenderFolderSnapshot(snapshot, total, path);
            });

            _ = Task.Run(async () =>
            {
                // Drive free space (slow P/Invoke on spun-down drives) for the pie.
                ulong total = 0;
                try
                {
                    var space = FileOperations.GetDriveFreeSpace(System.IO.Path.GetPathRoot(path));
                    if (space.HasValue) total = space.Value.TotalBytes;
                }
                catch { }
                _driveTotals[path] = total;

                var final = await DirectoryStatsCalculator.ComputeAsync(path, uiProgress, ct);
                if (ct.IsCancellationRequested) return;

                await Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Normal, async () =>
                {
                    if (ct.IsCancellationRequested) return;
                    RenderFolderSnapshot(final, total, path);
                    if (final.Complete)
                    {
                        const string doneText = "Fully scanned";
                        StatusText.Text = doneText;
                        await System.Threading.Tasks.Task.Delay(2000);
                        if (!ct.IsCancellationRequested && StatusText.Text == doneText) StatusText.Text = "";
                    }
                    else
                    {
                        StatusText.Text = "Stopped early — folder too large or cancelled";
                    }
                    Log.Info("FilePropertiesDialog.ShowFolderEntry: {Path} -> files={Files} folders={Folders} bytes={Bytes} complete={Complete}",
                        path, final.FileCount, final.FolderCount, final.TotalBytes, final.Complete);
                });
            });
        }

        private void RenderFolderSnapshot(DirectoryStatsSnapshot s, ulong driveTotal, string path)
        {
            // Values already rendered by previous ticks remain; update the three stat rows.
            var rows = GetRows();
            for (int i = 0; i < rows.Count; i++)
            {
                if (rows[i].Label == "Total size") rows[i].Value.Text = Formatting.FormatSize(s.TotalBytes);
                else if (rows[i].Label == "Files") rows[i].Value.Text = s.FileCount.ToString("N0");
                else if (rows[i].Label == "Subfolders") rows[i].Value.Text = s.FolderCount.ToString("N0");
            }

            // Pie: folder bytes vs its drive total. Tiny folders get a minimum
// slice (0.02) so the used wedge stays visible even if not proportional.
            double total = driveTotal > 0 ? (double)driveTotal : 0;
            double fraction = total > 0 ? Math.Max(0, Math.Min(1, s.TotalBytes / total)) : 0;
            const double MinPieSlice = 0.02;
            double realFraction = fraction;
            if (fraction > 0 && fraction < MinPieSlice) fraction = MinPieSlice;
            BuildPie(PieHost, fraction);

            if (PieCaptionRow1 != null)
            {
                if (driveTotal > 0)
                {
                    // Two lines so long drive sizes don't truncate: sizes on the
                    // first line, the real used percentage (not the 2% min slice)
                    // on the second.
                    PieCaptionRow1.Text = $"{Formatting.FormatSize(s.TotalBytes)} of {Formatting.FormatSize((long)driveTotal)}";
                    PieCaptionRow2.Text = $"{realFraction:P2} of drive";
                }
                else
                {
                    PieCaptionRow1.Text = Formatting.FormatSize(s.TotalBytes);
                    PieCaptionRow2.Text = "";
                }
            }

            if (!s.Complete)
            {
                StatusText.Text = s.Cancelled
                    ? "Stopped"
                    : $"Reading… {s.FileCount:N0} files · {Formatting.FormatSize(s.TotalBytes)}";
            }

            if (_scanBar != null && (s.Complete || s.Cancelled))
            {
                _scanBar.Visibility = Visibility.Collapsed;
            }
        }

        // ---------- local file: probe media/image/pdf on background ----------

        private void ShowFileEntry(FileEntry entry)
        {
            string path = entry.FullPath ?? "";
            string ext = System.IO.Path.GetExtension(entry.Name);
            bool isImage = ImageExts.Contains(ext);
            bool isAudio = AudioExts.Contains(ext);
            bool isVideo = VideoExts.Contains(ext);

            AddRow("Type", ext.Length > 0 ? $"{ext.TrimStart('.')} file" : "File");
            AddRow("Location", path);
            if (entry.SizeBytes > 0) AddRow("Size", Formatting.FormatSize(entry.SizeBytes));
            var (attrs, created, modified, accessed) = FileOperations.TryGetItemInfo(path);
            if (modified.HasValue) AddRow("Modified", modified.Value.ToLocalTime().ToString("g"));
            if (created.HasValue) AddRow("Created", created.Value.ToLocalTime().ToString("g"));
            if (accessed.HasValue) AddRow("Accessed", accessed.Value.ToLocalTime().ToString("g"));
            if (attrs != 0) AddRow("Attributes", FormatAttributes(attrs));
            PermissionsHint.Visibility = Visibility.Visible;

            if (isImage || isAudio || isVideo || ext.Equals(".pdf", StringComparison.OrdinalIgnoreCase))
            {
                StatusText.Text = "Reading file info…";
                var ct = _scanCts.Token;
                _ = Task.Run(async () =>
                {
                    if (isImage)
                    {
                        byte[] head = MediaMetadataProbe.ReadFileHead(path);
                        var (w, h) = MediaMetadataProbe.ProbeImageDimensions(head);
                        if (ct.IsCancellationRequested) return;
                        await Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Normal, () =>
                        {
                            if (ct.IsCancellationRequested) return;
                            AddRow("Dimensions", $"{w} × {h}", force: true);
                            StatusText.Text = "";
                        });
                    }
                    else if (ext.Equals(".pdf", StringComparison.OrdinalIgnoreCase))
                    {
                        int pages = MediaMetadataProbe.ProbePdfPageCount(path);
                        if (ct.IsCancellationRequested) return;
                        await Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Normal, () =>
                        {
                            if (ct.IsCancellationRequested) return;
                            if (pages > 0) AddRow("Pages", pages.ToString("N0"), force: true);
                            StatusText.Text = "";
                        });
                    }
                    else
                    {
                        var meta = MediaMetadataProbe.ProbeFile(path);
                        if (ct.IsCancellationRequested) return;
                        await Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Normal, () =>
                        {
                            if (ct.IsCancellationRequested) return;
                            if (meta.DurationMs.HasValue)
                            {
                                AddRow("Duration", Formatting.FormatFsTime(TimeSpan.FromMilliseconds(meta.DurationMs.Value)), force: true);
                            }
                            if (meta.Codec != null) AddRow("Codec", meta.Codec, force: true);
                            if (meta.BitrateKbps.HasValue && meta.BitrateKbps.Value > 0)
                                AddRow("Bitrate", $"{meta.BitrateKbps.Value} kbps", force: true);
                            if (meta.SampleRateHz.HasValue)
                                AddRow("Sample rate", $"{meta.SampleRateHz.Value} Hz", force: true);
                            if (meta.Channels.HasValue)
                                AddRow("Channels", meta.Channels.Value == 1 ? "Mono" : meta.Channels.Value == 2 ? "Stereo" : meta.Channels.Value.ToString(), force: true);
                            if (meta.BitsPerSample.HasValue)
                                AddRow("Bits", meta.BitsPerSample.Value.ToString(), force: true);
                            if (meta.Width.HasValue && meta.Height.HasValue)
                                AddRow("Dimensions", $"{meta.Width} × {meta.Height}", force: true);
                            if (meta.FrameRateFps.HasValue)
                                AddRow("Frame rate", $"{meta.FrameRateFps.Value:F2} fps", force: true);
                            StatusText.Text = "";
                        });
                    }
                });
            }

            bool isText = TextExts.Contains(ext);
            if (isText)
            {
                StatusText.Text = "Reading file info…";
                var ct = _scanCts.Token;
                _ = Task.Run(() =>
                {
                    const long MaxTextStatsBytes = 4 * 1024 * 1024;
                    byte[] raw = null;
                    bool truncated = false;
                    try
                    {
                        using (var stream = NativeFs.OpenReadStream(path))
                        {
                            if (stream != null)
                            {
                                truncated = stream.Length > MaxTextStatsBytes;
                                int toRead = (int)Math.Min(stream.Length, MaxTextStatsBytes);
                                raw = new byte[toRead];
                                int total = 0;
                                while (total < toRead)
                                {
                                    if (ct.IsCancellationRequested) return;
                                    int n = stream.Read(raw, total, toRead - total);
                                    if (n <= 0) break;
                                    total += n;
                                }
                                if (total < toRead) Array.Resize(ref raw, total);
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        Log.Warn("FilePropertiesDialog: text stats read failed for {Path}", ex, path);
                    }

                    if (ct.IsCancellationRequested || raw == null) return;
                    EncodingDetector.Detect(raw, out var enc, out _);
                    string content = enc.GetString(raw);
                    int lineCount = 0;
                    int wordCount = 0;
                    int charCount = content.Length;
                    bool inWord = false;
                    for (int i = 0; i < content.Length; i++)
                    {
                        char c = content[i];
                        if (c == '\r')
                        {
                            lineCount++;
                            if (inWord) { wordCount++; inWord = false; }
                            if (i + 1 < content.Length && content[i + 1] == '\n') i++;
                        }
                        else if (c == '\n')
                        {
                            lineCount++;
                            if (inWord) { wordCount++; inWord = false; }
                        }
                        else if (char.IsWhiteSpace(c))
                        {
                            if (inWord) { wordCount++; inWord = false; }
                        }
                        else
                        {
                            inWord = true;
                        }
                    }
                    if (inWord) wordCount++;
                    if (charCount > 0 && content[charCount - 1] != '\n' && content[charCount - 1] != '\r')
                        lineCount++;

                    string suffix = truncated ? "+" : "";
                    _ = Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Normal, () =>
                    {
                        if (ct.IsCancellationRequested) return;
                        AddRow("Lines", lineCount.ToString("N0") + suffix, force: true);
                        AddRow("Words", wordCount.ToString("N0") + suffix, force: true);
                        AddRow("Characters", charCount.ToString("N0") + suffix, force: true);
                        StatusText.Text = "";
                    });
                });
            }

            bool isArchive = !entry.IsDirectory && ArchiveBrowser.IsArchiveFile(entry.Name);
            if (isArchive)
            {
                ShowCompressionVisual();
                AddRow("Uncompressed size", "Calculating…");
                AddRow("Files", "Calculating…");
                AddRow("Ratio", "Calculating…");
                AddRow("Saved", "Calculating…");
                AddProgressBarRow();

                StatusText.Text = "Reading archive…";
                var ct = _scanCts.Token;
                _ = Task.Run(async () =>
                {
                    long uncompressed = 0;
                    long files = 0;
                    long folders = 0;
                    try
                    {
                        var probe = new ArchiveBrowser();
                        try
                        {
                            var stats = probe.ComputeSubtreeStats(path, "");
                            uncompressed = stats.TotalBytes;
                            files = stats.FileCount;
                            folders = stats.FolderCount;
                        }
                        finally
                        {
                            probe.Dispose();
                        }
                    }
                    catch (Exception ex)
                    {
                        Log.Warn("FilePropertiesDialog.ShowFileEntry: compression scan failed for {Path}: {Error}", path, ex.Message);
                    }

                    if (ct.IsCancellationRequested) return;
                    await Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Normal, () =>
                    {
                        if (ct.IsCancellationRequested) return;
                        RenderCompressionState(uncompressed, entry.SizeBytes, files, folders);
                        StatusText.Text = "";
                    });
                });
            }
        }

        // ---------- archive file (local): isometric compression visual ----------
        //
        // Tall isometric 3D box on the right: green = compressed data on disk,
        // blue = space saved versus uncompressed content. The 3D effect uses
        // a front face + top face + right-side face with shadow offset.

        private Canvas _cmpHost;
        private Windows.UI.Xaml.Controls.ProgressBar _scanBar;

        private void ShowCompressionVisual()
        {
            _cmpHost = CompressionCanvas;
            _cmpHost.Children.Clear();
            CompressionVisual.Visibility = Visibility.Visible;
        }

        private static readonly SolidColorBrush ShadowBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0x12, 0x22, 0x10));
        private static readonly SolidColorBrush TopUsedBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0x7C, 0xD4, 0x6A));
        private static readonly SolidColorBrush TopFreeBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0x4A, 0x8B, 0xE0));
        private static readonly SolidColorBrush SideUsedBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0x55, 0x9E, 0x44));
        private static readonly SolidColorBrush SideFreeBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0x33, 0x6D, 0xBF));

        private void RenderCompressionState(long uncompressed, long compressed, long files, long folders)
        {
            string ratioText = "—";
            string savedText = "—";

            if (_cmpHost != null)
            {
                _cmpHost.Children.Clear();
                if (compressed > 0 && uncompressed > 0 && compressed < uncompressed)
                {
                    double packed = (double)compressed / uncompressed;
                    ratioText = $"{uncompressed / (double)compressed:0.0}×";
                    savedText = $"{(1.0 - packed) * 100:0}%";
                    DrawIsometricBox(packed);
                }
                else if (compressed >= uncompressed && uncompressed > 0)
                {
                    ratioText = "1.0×";
                    savedText = "0%";
                    DrawIsometricBox(1.0);
                }
            }

            foreach (var r in GetRows())
            {
                if (r.Label == "Uncompressed size")
                {
                    if (uncompressed > 0) r.Value.Text = Formatting.FormatSize(uncompressed);
                    else r.Value.Text = "—";
                }
                else if (r.Label == "Files") r.Value.Text = files.ToString("N0");
                else if (r.Label == "Ratio") r.Value.Text = ratioText;
                else if (r.Label == "Saved") r.Value.Text = savedText;
            }
            if (_scanBar != null && (uncompressed > 0 || compressed > 0))
            {
                _scanBar.Visibility = Visibility.Collapsed;
            }

            if (CompressionCaption != null)
            {
                if (uncompressed > 0)
                    CompressionCaption.Text = $"{Formatting.FormatSize(compressed)} / {Formatting.FormatSize(uncompressed)}";
                else
                    CompressionCaption.Text = "";
                CompressionCaption.Visibility = Visibility.Visible;
            }

            Log.Info("FilePropertiesDialog.RenderCompressionState: uncompressed={U} compressed={C} files={F} folders={D}",
                uncompressed, compressed, files, folders);
        }

        /// <summary>
        /// Draws an isometric 3D box with compression fill.
        /// Front face: green (compressed) bottom, blue (saved) top.
        /// Top face: lighter tint. Right side: darker tint, split like the front.
        /// Shadow behind.
        /// </summary>
        private void DrawIsometricBox(double packedFraction)
        {
            // Box dimensions — slim front face
            double w = 96, h = 210;       // front face size
            double dx = 18, dy = -14;       // isometric depth offset (right, up)

            // Front face origin (top-left), centred in the 200-wide canvas
            double fx = (CompressionCanvas.Width - (w + dx)) / 2.0, fy = 24;

            // Front face corners: TL, TR, BR, BL
            double tlx = fx, tly = fy;
            double trx = fx + w, try_ = fy;
            double brx = fx + w, bry = fy + h;
            double blx = fx, bly = fy + h;

            // Back face corners (offset by dx, dy)
            double btlx = tlx + dx, btly = tly + dy;
            double btrx = trx + dx, btry = try_ + dy;
            double bbrx = brx + dx, bbry = bry + dy;

            // 1. Shadow (offset from back face)
            double shx = 3, shy = 3;
            _cmpHost.Children.Add(BuildQuad(
                btlx + shx, btly + shy,
                btrx + shx, btry + shy,
                bbrx + shx, bbry + shy,
                blx + shx, bly + shy,
                ShadowBrush));

            // 2. Top face (back-left, back-right, front-right, front-left)
            _cmpHost.Children.Add(BuildQuad(
                btlx, btly, btrx, btry, trx, try_, tlx, tly,
                packedFraction < 1.0 ? TopFreeBrush : TopUsedBrush));

            // 3. Right side face (front-top-right, back-top-right, back-bottom-right, front-bottom-right)
            //    Split at the same height as the front face so the depth edge mirrors the
            //    green (compressed) / blue (saved) boundary instead of staying all blue.
            double sideSplitY = bly - h * packedFraction;    // front split point
            double sideSplitBiY = sideSplitY + dy;           // back split point (back face is dy up)
            if (packedFraction >= 0.999)
            {
                _cmpHost.Children.Add(BuildQuad(
                    trx, try_, btrx, btry, bbrx, bbry, brx, bry, SideUsedBrush));
            }
            else if (packedFraction <= 0.001)
            {
                _cmpHost.Children.Add(BuildQuad(
                    trx, try_, btrx, btry, bbrx, bbry, brx, bry, SideFreeBrush));
            }
            else
            {
                // Blue (saved) top portion of the side
                _cmpHost.Children.Add(BuildQuad(
                    trx, try_, btrx, btry, bbrx, sideSplitBiY, brx, sideSplitY, SideFreeBrush));
                // Green (compressed) bottom portion of the side
                _cmpHost.Children.Add(BuildQuad(
                    brx, sideSplitY, bbrx, sideSplitBiY, bbrx, bbry, brx, bry, SideUsedBrush));
            }

            // 4. Front face — split into green (compressed) and blue (saved)
            double splitY = bly - h * packedFraction; // Y where green meets blue

            if (packedFraction >= 0.999)
            {
                // Fully compressed — all green
                _cmpHost.Children.Add(BuildQuad(
                    tlx, tly, trx, try_, brx, bry, blx, bly, UsedBrush));
            }
            else if (packedFraction <= 0.001)
            {
                // No compression — all blue
                _cmpHost.Children.Add(BuildQuad(
                    tlx, tly, trx, try_, brx, bry, blx, bly, FreeBrush));
            }
            else
            {
                // Green bottom (compressed)
                _cmpHost.Children.Add(BuildQuad(
                    blx, splitY, brx, splitY, brx, bry, blx, bly, UsedBrush));
                // Blue top (saved)
                _cmpHost.Children.Add(BuildQuad(
                    tlx, tly, trx, try_, trx, splitY, tlx, splitY, FreeBrush));
            }

            // 5. Front face border
            var borderFig = new PathFigure { IsClosed = true, IsFilled = false };
            borderFig.StartPoint = new Point(tlx, tly);
            borderFig.Segments.Add(new LineSegment { Point = new Point(trx, try_) });
            borderFig.Segments.Add(new LineSegment { Point = new Point(brx, bry) });
            borderFig.Segments.Add(new LineSegment { Point = new Point(blx, bly) });
            var borderPath = new PathGeometry();
            borderPath.Figures.Add(borderFig);
            _cmpHost.Children.Add(new Path
            {
                Data = borderPath,
                Stroke = new SolidColorBrush(Windows.UI.Color.FromArgb(80, 0xFF, 0xFF, 0xFF)),
                StrokeThickness = 0.8
            });
        }

        private static Windows.UI.Xaml.Shapes.Polygon BuildQuad(
            double x1, double y1, double x2, double y2,
            double x3, double y3, double x4, double y4,
            Brush fill)
        {
            return new Windows.UI.Xaml.Shapes.Polygon
            {
                Points = new PointCollection
                {
                    new Point(x1, y1), new Point(x2, y2),
                    new Point(x3, y3), new Point(x4, y4)
                },
                Fill = fill
            };
        }

        private void AddProgressBarRow()
        {
            _scanBar = ScanProgressBar;
            if (_scanBar != null)
            {
                _scanBar.Visibility = Visibility.Visible;
                _scanBar.IsIndeterminate = true;
            }
        }

        private static string FormatAttributes(uint attrs)
        {
            const uint FILE_ATTRIBUTE_READONLY = 0x1;
            const uint FILE_ATTRIBUTE_HIDDEN = 0x2;
            const uint FILE_ATTRIBUTE_SYSTEM = 0x4;
            const uint FILE_ATTRIBUTE_DIRECTORY = 0x10;
            const uint FILE_ATTRIBUTE_ARCHIVE = 0x20;
            const uint FILE_ATTRIBUTE_NOT_CONTENT_INDEXED = 0x2000;
            var list = new System.Collections.Generic.List<string>();
            if ((attrs & FILE_ATTRIBUTE_READONLY) != 0) list.Add("Read-only");
            if ((attrs & FILE_ATTRIBUTE_HIDDEN) != 0) list.Add("Hidden");
            if ((attrs & FILE_ATTRIBUTE_SYSTEM) != 0) list.Add("System");
            if ((attrs & FILE_ATTRIBUTE_ARCHIVE) != 0) list.Add("Archive");
            if ((attrs & FILE_ATTRIBUTE_NOT_CONTENT_INDEXED) != 0) list.Add("Not indexed");
            if ((attrs & FILE_ATTRIBUTE_DIRECTORY) != 0) list.Add("Folder");
            return list.Count > 0 ? string.Join(", ", list) : attrs.ToString();
        }

        // ---------- in-archive: subtree stats from memory (0 I/O) ----------

        private void ShowArchiveEntry(FileEntry entry)
        {
            AddRow("Type", entry.IsDirectory ? "Folder (in archive)" : "File (in archive)");
            if (!string.IsNullOrEmpty(entry.FullPath)) AddRow("In", entry.FullPath);
            if (!string.IsNullOrEmpty(entry.ArchiveRootPath)) AddRow("Archive", entry.ArchiveRootPath);
            if (entry.SizeBytes > 0) AddRow("Size", Formatting.FormatSize(entry.SizeBytes));

            var stats = _browser != null
                ? _browser.ComputeSubtreeStats(entry.ArchiveRootPath, entry.ArchiveInternalPath)
                : new ArchiveSubtreeStats.Stats();
            Log.Info("FilePropertiesDialog.ShowArchiveEntry: {Name} -> files={Files} folders={Folders} bytes={Bytes}",
                entry.Name, stats.FileCount, stats.FolderCount, stats.TotalBytes);

            AddRow("Files", stats.FileCount.ToString("N0"));
            AddRow("Subfolders", stats.FolderCount.ToString("N0"));
            AddRow("Total size", Formatting.FormatSize(stats.TotalBytes));
            NameText.Text = string.IsNullOrEmpty(entry.ArchiveInternalPath) ? entry.Name : entry.ArchiveInternalPath;
        }

        // ---------- network: basic only ----------

        private void ShowNetworkEntry(FileEntry entry)
        {
            AddRow("Type", entry.IsDirectory ? "Remote folder" : "Remote file");
            AddRow("Source", entry.NetworkShareName ?? "Network");
            string remotePath = entry.NetworkPath;
            if (!string.IsNullOrEmpty(remotePath)) AddRow("Path", remotePath);
            if (entry.SizeBytes > 0) AddRow("Size", Formatting.FormatSize(entry.SizeBytes));
            if (entry.LastModified.HasValue)
                AddRow("Modified", entry.LastModified.Value.ToLocalTime().ToString("g"));
            StatusText.Text = "Network properties";
        }

        // ---------- row plumbing ----------

        private class RowEntry
        {
            public string Label;
            public TextBlock Value;
        }

        private readonly List<RowEntry> _rows = new List<RowEntry>();

        private List<RowEntry> GetRows()
        {
            _rows.Clear();
            foreach (var child in RowsPanel.Children)
            {
                if (child is StackPanel sp && sp.Children.Count == 2)
                {
                    if (sp.Children[0] is TextBlock label && sp.Children[1] is TextBlock value)
                    {
                        _rows.Add(new RowEntry { Label = label.Text, Value = value });
                    }
                }
            }
            return _rows;
        }

        private void AddRow(string label, string value, bool force = false)
        {
            // "force" rows (appended after initial layout) bypass the label index lookup;
            // updates use SetRowValue-like logic so duplicates are avoided.
            if (!force)
            {
                foreach (var existing in _rows)
                {
                    if (existing.Label == label)
                    {
                        existing.Value.Text = value;
                        return;
                    }
                }
            }
            var row = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Margin = new Thickness(0, 0, 0, 6)
            };
            row.Children.Add(new TextBlock
            {
                Text = label,
                Foreground = MutedBrush,
                FontFamily = TitleFont,
                FontSize = 12,
                Width = 130,
                VerticalAlignment = VerticalAlignment.Center
            });
            row.Children.Add(new TextBlock
            {
                Text = value,
                Foreground = TextBrush,
                FontFamily = TitleFont,
                FontSize = 13,
                MaxWidth = 340,
                TextTrimming = TextTrimming.CharacterEllipsis,
                TextWrapping = TextWrapping.NoWrap,
                VerticalAlignment = VerticalAlignment.Center
            });
            RowsPanel.Children.Add(row);
            _rows.Add(new RowEntry { Label = label, Value = (TextBlock)row.Children[1] });
        }

        // ---------- pie ----------

        private void BuildPie(Canvas canvas, double usedFraction)
        {
            canvas.Children.Clear();
            double s = canvas.Width / 160.0;
            double cx = 80.0 * s;
            double cy = 80.0 * s;
            double r = 62.0 * s;
            double extrude = 9.0 * s;

            var slices = PieGeometry.Slices(usedFraction);
            bool empty = usedFraction <= 0;
            for (int i = 0; i < slices.Length; i++)
            {
                var slice = slices[i];
                if (slice.Fraction <= 0) continue;

                var brush = slices.Length == 1
                    ? (empty ? FreeBrush : UsedBrush)
                    : (i == 0 ? UsedBrush : FreeBrush);
                var darkBrush = slices.Length == 1
                    ? (empty ? DarkFreeBrush : DarkUsedBrush)
                    : (i == 0 ? DarkUsedBrush : DarkFreeBrush);

                if (slice.Fraction >= 0.999)
                {
                    canvas.Children.Add(new Path
                    {
                        Data = BuildFullCircle(cx, cy + extrude, r),
                        Fill = darkBrush
                    });
                    canvas.Children.Add(new Path
                    {
                        Data = BuildFullCircle(cx, cy, r),
                        Fill = brush
                    });
                    continue;
                }
                canvas.Children.Add(new Path
                {
                    Data = BuildWedge(cx, cy + extrude, r, slice.StartDeg, slice.EndDeg),
                    Fill = darkBrush
                });
                canvas.Children.Add(new Path
                {
                    Data = BuildWedge(cx, cy, r, slice.StartDeg, slice.EndDeg),
                    Fill = brush
                });
            }
            canvas.Children.Add(new Path
            {
                Data = BuildFullCircle(cx, cy, r),
                Stroke = new SolidColorBrush(Windows.UI.Color.FromArgb(120, 0xFF, 0xFF, 0xFF)),
                StrokeThickness = 1.5
            });
        }

        private static PathGeometry BuildFullCircle(double cx, double cy, double r)
        {
            var fig = new PathFigure { IsClosed = true, IsFilled = true };
            var left = PieGeometry.ArcPoint(cx, cy, r, 180);
            var right = PieGeometry.ArcPoint(cx, cy, r, 0);
            fig.StartPoint = new Point(left.X, left.Y);
            fig.Segments.Add(new ArcSegment
            {
                Point = new Point(right.X, right.Y),
                Size = new Size(r, r),
                IsLargeArc = true,
                SweepDirection = SweepDirection.Clockwise
            });
            fig.Segments.Add(new ArcSegment
            {
                Point = new Point(left.X, left.Y),
                Size = new Size(r, r),
                IsLargeArc = true,
                SweepDirection = SweepDirection.Clockwise
            });
            var g = new PathGeometry();
            g.Figures.Add(fig);
            return g;
        }

        private static PathGeometry BuildWedge(double cx, double cy, double r, double startDeg, double endDeg)
        {
            var fig = new PathFigure { IsClosed = true, IsFilled = true };
            var p1 = PieGeometry.ArcPoint(cx, cy, r, startDeg);
            var p2 = PieGeometry.ArcPoint(cx, cy, r, endDeg);
            fig.StartPoint = new Point(cx, cy);
            fig.Segments.Add(new LineSegment { Point = new Point(p1.X, p1.Y) });
            fig.Segments.Add(new ArcSegment
            {
                Point = new Point(p2.X, p2.Y),
                Size = new Size(r, r),
                IsLargeArc = PieGeometry.IsLargeArc(startDeg, endDeg),
                SweepDirection = SweepDirection.Clockwise
            });
            var g = new PathGeometry();
            g.Figures.Add(fig);
            return g;
        }
    }
}