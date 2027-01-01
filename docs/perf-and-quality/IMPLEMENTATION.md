---
layout: default
title: Performance & Quality Remediation — Implementation Checklist
---
# Performance & Quality Remediation — Implementation Checklist

Single source of truth for cross-session progress and handoffs.
Legend: `[ ]` todo · `[~]` in progress · `[x]` done · `[!]` blocked (note reason).

**Baseline**: `v1.8.0.1527` · `dotnet test`: 517 passed / 12 skipped / 0 failed.

## Verification Commands (run at the end of every stage)

```powershell
dotnet test tests/XFiles.Tests.csproj
& "C:\Program Files\Microsoft Visual Studio\18\Community\MSBuild\Current\Bin\MSBuild.exe" "XFiles.sln" /p:Configuration=Debug /p:Platform=x64 /t:Restore,Build /v:minimal
```

---

## M1 — FileSystem & Archive Correctness
*Spec: [`M1-M2-CORE-BUGS.md`](M1-M2-CORE-BUGS.md#m1--filesystem--archive-correctness) · Status: `[x]` complete · 2026-12-25*

### M1.1 — Win32 Read/Write Offset Corruption & SafeFileHandle Ownership
- [x] Fix offset-0 short-read/partial-write loops in `FilePreviewService.cs:1084`, `TextEditorService.cs:369`, `TextEditorService.cs:413`, and `Id3Tag.cs:56` (route through `NativeFs.OpenReadStream` / `SafeFileHandle` + `FileStream` or proper offset pointer/slice).
- [x] Fix `Win32FileStream.cs:93-135` and `Win32FileWriteStream.cs:76-123`: validate `buffer`/`offset`/`count`, eliminate in-place mutation of caller buffer on partial write (`Win32FileWriteStream.cs:113`), wrap native handle in `SafeFileHandle` (or delegate to `FileStream(SafeFileHandle)`).
- [x] Add/extend tests in `tests/Win32FileStreamTests.cs` and `tests/Win32FileWriteStreamTests.cs` (bounds checks, non-zero offset reads/writes, caller buffer immutability).
- [x] Verify: `dotnet test` + MSBuild Debug/x64 green.

### M1.2 — Archive Extraction Safety & Multi-Source Zip Structure
- [x] Add Zip-slip canonical containment check (`Path.GetFullPath`) in `FileOperations.cs:1712,1734` (`ExtractCoreAsync`), rejecting traversal/rooted keys and logging warnings.
- [x] Implement recursive `EnsureDirectoryTreeCompat` for nested archive entries lacking explicit directory entries (`FileOperations.cs:1734-1739`).
- [x] Delete partial destination file on cancellation in `ExtractCoreAsync` (`FileOperations.cs:1774`).
- [x] Make `ExtractFileAsync` entry lookup case-insensitive (`FileOperations.cs:1971`).
- [x] Preserve relative folder paths in multi-source `CreateZipAsync` (`FileOperations.cs:2441`).
- [x] Add unit tests for zip-slip rejection and relative archive path normalization.
- [x] Verify: `dotnet test` + MSBuild Debug/x64 green.

### M1.3 — FileOperations Safety Guards & Handle Hygiene
- [x] Guard against self-copy / same-file truncation in `CopyAsync`/`MoveAsync` (`FileOperations.cs:884-946,1100-1166`) and copying a directory into itself/descendant (`FileOperations.cs:954-1086`).
- [x] Add `FILE_ATTRIBUTE_REPARSE_POINT` (`0x400`) cycle guard and iterative stack traversal in `DirectoryStatsCalculator.cs:183-199` and `FileOperations.cs` recursive walks.
- [x] Wrap `FindClose(hFind)` in `try`/`finally` across all 6 `FindFirstCompat` loops in `FileOperations.cs` (`136,727,1020,1261,1479,2562`).
- [x] Fix `CopyFileStreaming` multi-file progress math (`FileOperations.cs:577-583`).
- [x] Preserve `Marshal.GetLastWin32Error()` before `Log.Warn` in `Win32FileStream.OpenRead` / `Win32FileWriteStream.Create` (`FileOperations.cs:544,552,1756,2001`).
- [x] Replace `int.Parse` with `int.TryParse` in collision helpers (`FileOperations.cs:2104,2140,2171,2206`) and handle opposite-type collisions (`2097,2131`).
- [x] Verify: `dotnet test` + MSBuild Debug/x64 green.

### M1.4 — TextEditorService & EncodingDetector Correctness
- [x] Fix `EncodingDetector.IsValidUtf8` (`EncodingDetector.cs:125-127`) for valid 3-byte (`0xE0`/`0xE1` + reject surrogates `0xED 0xA0..0xBF`) and 4-byte (`0xF0` emojis + reject `>U+10FFFF`).
- [x] Ensure `CodePagesEncodingProvider` is registered (or guard `Encoding.GetEncoding(1252)` fallback cleanly).
- [x] Fix `TextEditorService.SaveAsync` (`TextEditorService.cs:147-169`): normalize `\r\n`→`\n` before re-applying CRLF/CR, avoid false `hasBom` for BOMless UTF-16 (`line 108`), allow loading 0-byte files (`line 89`), and write atomically via temp file + replace.
- [x] Add unit tests in `tests/EncodingDetectorTests.cs` (emojis, U+1000..U+1FFF, surrogates, overlongs) and `tests/TextEditorServiceTests.cs` (CRLF round-trip, empty file, atomic save).
- [x] Verify: `dotnet test` + MSBuild Debug/x64 green.

### M1.5 — ArchiveBrowser, NativeFs & DirectoryScanner Edge Cases
- [x] Fix `ArchiveBrowser` wrong ZIP password caching (`ArchiveBrowser.cs:504,671`): only commit `_passwords[archivePath]` after verifying entry decryption succeeds; make `ClearPassword` (`line 86`) evict matching `_archiveCache` handles.
- [x] Protect `ComputeSubtreeStats`, `ListDirectories`, and `OpenEntryStreamCore` under `_lock` (`ArchiveBrowser.cs:240-395`); check `stream.CanSeek` inside `try` in `TryOpenArchiveFromStream` (`line 475`); include inferred dirs in `ListDirectories`.
- [x] Fix `NativeFs.BackendOrder` duplicate `WinRt` yield (`NativeFs.cs:191`), guard invalid FILETIME in `TryEnumerateFindFirst` (`line 291`), check `ERROR_NO_MORE_FILES` after `FindNextFileW`, and handle `\\?\` paths in `RootKey` (`line 142`).
- [x] Populate `entry.LastModified` in `DirectoryScanner.ScanDirectoryAsync` (`DirectoryScanner.cs:297-307`), add `.rsn` to `ArchiveExtensions` (`line 17`), and fix `ScanDrivesOnly` fallback (`line 127`).
- [x] Verify: `dotnet test` + MSBuild Debug/x64 green.

**Done / Handoff Note (M1)**:
- **Changed files**: `NativeFs.cs`, `Win32FileStream.cs`, `Win32FileWriteStream.cs`, `ArchivePathGuard.cs` (new, pure), `FileOperations.cs`, `DirectoryStatsCalculator.cs`, `EncodingDetector.cs`, `TextEditorService.cs`, `FilePreviewService.cs`, `Id3Tag.cs`, `ArchiveBrowser.cs`, `DirectoryScanner.cs`, `XFiles.csproj`, `tests/XFiles.Tests.csproj`, plus tests (`ArchivePathGuardTests.cs`, `NativeFsTests.cs`, `Win32FileStreamTests.cs`, `Win32FileWriteStreamTests.cs`, `EncodingDetectorTests.cs`, `TextEditorServiceTests.cs`).
- **Verification**: `dotnet test` **533 passed / 12 skipped / 0 failed** (+16 new regression tests vs 517 baseline); VS2026 MSBuild `Debug|x64` green with 0 errors.
- **Notes**: `Win32FileStream`/`Win32FileWriteStream` now pin the caller buffer with `GCHandle` + `Marshal.UnsafeAddrOfPinnedArrayElement` and own a `SafeFileHandle` (zero `ArrayPool` copy on non-zero offsets, zero buffer mutation on partial write). `TextEditorService.LoadAsync` now loads 0-byte files cleanly (`Save_EmptyContent_LoadsAsEmptyText` updated accordingly).
- **Next**: **M2 (`M2.1` — TextEditorOverlay Data-Loss & InputRouter Priority Fixes)** in [`M1-M2-CORE-BUGS.md`](M1-M2-CORE-BUGS.md#m2--ui-navigation-properties--metadata-correctness).

---

## M2 — UI, Navigation, Properties & Metadata Correctness
*Spec: [`M1-M2-CORE-BUGS.md`](M1-M2-CORE-BUGS.md#m2--ui-navigation-properties--metadata-correctness) · Status: `[x]` complete · 2026-12-25*

### M2.1 — TextEditorOverlay Data-Loss & InputRouter Priority Fixes
- [x] Reset `_networkLocationId`, `_networkShare`, `_networkPath` on `TextEditorOverlay.Show()` / `Close()` (`TextEditorOverlay.xaml.cs:101,199,659`) so local saves never overwrite remote files.
- [x] Reset `_webViewReady = false` on `Show()`/`Close()`, prevent duplicate `NavigationCompleted` subscriptions, and replace `NavigateToString("about:blank")` with `Navigate(new Uri("about:blank"))` in `TextEditorOverlay.xaml.cs:268` and `UrlDownloadOverlay.xaml.cs:76`.
- [x] Fix `InputRouter` priority inversion: raise `ShareDialogControl` above `LogsPageControl` (e.g. `46` vs `45` in `MillerColumnsPage.Navigation.cs:216-243`).
- [x] Complete `IsAnyOverlayVisible` / `IsAnyFullscreen` lists (`MillerColumnsPage.Navigation.cs:1400-1415`), guard `OnContextMenuLongPress` (`1102`), `_fsPickerVisible` in `OnDPadLeft`/`Right` (`386-408`), volume stick in `OnLeftStickMove`/`OnRightStickMove` (`1620-1715`), and bound `SkipSeparatorRow` (`301`).
- [x] Fix duplicate `[".ppm"]` icon key in `ColumnListView.xaml.cs:111,284` and typo `"segA cd"` in `ColumnNavigator.cs:2475`.
- [x] Verify: `dotnet test` + MSBuild Debug/x64 green.

### M2.2 — FilePropertiesDialog & MediaMetadataProbe Fixes
- [x] Wire `isVideo` into the metadata probe condition (`FilePropertiesDialog.xaml.cs:300-312`).
- [x] Fix LF line counting (`FilePropertiesDialog.xaml.cs:388`) and replace unbounded `System.IO.File.ReadAllText(path)` (`line 378`) with a bounded `NativeFs.OpenReadStream` reader (e.g. 4 MB cap).
- [x] Fix `MediaMetadataProbe.cs`: filter box types in `ParseStsd` (`568`) and `ParseStsz` (`598`), use unsigned `uint` for `Be32` box sizes (`364,433,614`), bound `ParseTkhd` `boxEnd` (`543`), check `offset + 16` for `Be64` (`372,436`), fix `ParseWav` duplicate branch / negative size / odd padding (`306-326`), prevent head/tail overlap double-count in `ProbePdfPageCount` (`755-772`), fix JPEG bounds (`721`), BMP negative height (`699`), `SkipId3v2` mask (`168`), and clear `CS0675` (`848`: `1L`).
- [x] Add unit tests in `tests/MediaMetadataProbeTests.cs` covering all fixed parser cases.
- [x] Verify: `dotnet test` (zero `CS0675` warnings!) + MSBuild Debug/x64 green.

### M2.3 — FilePreviewService & RomHeaderParser Fixes
- [x] Increase ROM header read buffer in `FilePreviewService.LoadRomPreview` / `LoadRomPreviewFromStream` (`FilePreviewService.cs:1018,1043`) to 64 KB (`0x10000`) so SNES (`0x7FC0`/`0xFFC0`) and SMS/GG (`0x7FF0`) headers are reachable.
- [x] Fix `RomHeaderParser.cs`: 1-byte ASCII in `TryParseGenesis` (`222-246`), stop at `0x00` in `ExtractAscii` (`433-460`), add `.smc` (`16-38`), guard `ext == null` (`55`), and review/fix NES/SMS/GG/PCE header heuristics.
- [x] Fix `FilePreviewService.cs`: remove `.webp` from `TextExtensions` (`214`), use a `ReadExactUpToAsync` loop instead of single `ReadAsync` (`548,623,1044,1247`), guard non-seekable `stream.Position`/`stream.Length` (`557,592`), null-check `OpenRead` in `GetFileTypeLabel` (`1244`), dispose `SoftwareBitmap` when `dispatcher == null` (`695`) and `PdfPage` (`757-805`), fix `IsTruncated` at 500 entries (`843`) and generic catch message (`433`).
- [x] Add unit tests in `tests/RomHeaderParserTests.cs`.
- [x] Verify: `dotnet test` + MSBuild Debug/x64 green.

### M2.4 — Navigation Races, Fullscreen Media, Gamepad & Dispatcher Safety
- [x] Roll back `_history` and restore `_current` on cancelled/failed drill-ins in `ColumnNavigator.cs` (`410,686,1180`) and preserve `AllEntries`/`IsPortal`/`Portal*`/`IsNetwork`/`Network*`/`NetworkProtocol` on history pushes (`569,605,686,1106,1180,1510,2663`).
- [x] Add consistent generation (`gen`) staleness checks after awaits in `ColumnNavigator.cs` (`1898,1995,2248`), `MillerColumnsPage.Preview.cs` (`132,198,512,571`), `MillerColumnsPage.Media.cs` (`1409,1710,1735,1860`), `MediaPreviewControl.xaml.cs` (`523,559,953`), and `PdfFullScreenOverlay.xaml.cs` (`185-246`).
- [x] Fix fullscreen video handler stacking (`MediaOpened`/`MediaEnded` in `MillerColumnsPage.Media.cs:85,132,247,447`), apply pending seek position in `OnFsVideoMediaOpened` (`line 88`), fix subtitle track mapping (`345-355`), guard OSD `fadeOut.Completed` race (`680-725`), and null-check `Session` in `MediaPreviewControl.xaml.cs:1053`.
- [x] Fix `GamepadInputService.cs`: thread-safe `RefreshGamepad` (`140`), join/token-stop prior `PollLoop` on `Start()` (`59`), reset held flags on `Stop()`/`RefreshGamepad()`, and use wall-clock `Stopwatch` delta for shoulder seek / stick accumulation (`451,526,549`) and `OnTriggerHeld` (`MillerColumnsPage.Navigation.cs:1543`).
- [x] Marshal `App.OnTaskSchedulerUnobservedException` (`App.xaml.cs:47`) and `MillerColumnsPage` callbacks (`OnLoadingChanged`, `OnPreviewLoadingChanged`, `OnNetworkCacheProgressed`, `OnError`, `OnNetworkError`) onto the UI `Dispatcher`.
- [x] Verify: `dotnet test` + MSBuild Debug/x64 green.

**Done / Handoff Note (M2)**:
- **Changed files**: `TextEditorOverlay.xaml.cs`, `UrlDownloadOverlay.xaml.cs`, `MillerColumnsPage.Navigation.cs`, `MillerColumnsPage.xaml.cs`, `MillerColumnsPage.Media.cs`, `MillerColumnsPage.Preview.cs`, `ColumnListView.xaml.cs`, `FilePropertiesDialog.xaml.cs`, `MediaMetadataProbe.cs`, `RomHeaderParser.cs`, `FilePreviewService.cs`, `ColumnNavigator.cs`, `GamepadInputService.cs`, `MediaPreviewControl.xaml.cs`, `PdfFullScreenOverlay.xaml.cs`, `App.xaml.cs`, plus tests (`MediaMetadataProbeTests.cs`, `RomHeaderParserTests.cs`).
- **Verification**: `dotnet test` **538 passed / 12 skipped / 0 failed** (zero `CS0675` warnings); VS2026 MSBuild `Debug|x64` green with 0 errors.
- **Notes**: ROM preview read window bumped to `0x10200` (66 KB) to accommodate SNES HiROM with 512-byte `.smc` copier header (`0x101C0`). All `_history` pushes in `ColumnNavigator` now use `CloneForHistory` and happen only after async drill-in loads/password prompts succeed.
- **Next**: **M3 (`M3.1` — AudioLevelService & BackgroundMusicService Stability)** in [`M3-M4-MEDIA-GPU-RAM.md`](M3-M4-MEDIA-GPU-RAM.md#m3--audio-pipeline-gc-stability--visualizer-gpufps).

---

## M3 — Audio Pipeline, GC Stability & Visualizer GPU/FPS
*Spec: [`M3-M4-MEDIA-GPU-RAM.md`](M3-M4-MEDIA-GPU-RAM.md#m3--audio-pipeline-gc-stability--visualizer-gpufps) · Status: `[x]` complete · 2026-12-25*

### M3.1 — AudioLevelService & BackgroundMusicService Stability
- [x] Remove forced `GC.GetTotalMemory(true)` in `AudioLevelService.EndGcRegion()` (`AudioLevelService.cs:1285`) and eliminate the conflicting dual `GC.TryStartNoGCRegion(128MB)` calls between `AudioLevelService` and `AudioVisualizerBase`.
- [x] Properly `Dispose()` `_graph`, `_fileInputNode`, `_mediaSourceNode`, `FileStream`, `IRandomAccessStream`, and `MediaSource` in `Stop()`, `SwapSourceAsync()`, `LoadViaStream()`, and `LoadRemoteStreamCore()` (`AudioLevelService.cs:220,454,770,1044`).
- [x] Add clean cancellation/exit flag to `FftWorkerLoop()` and invoke `StopFftWorker()` from `Stop()`/`Dispose()`; double-buffer or lock `_frameCopyBuffer` (`AudioLevelService.cs:962-1000,1245-1277`).
- [x] Acquire `_loadLock` in `Stop()` and `SwapSourceAsync()`; capture local node references in `Position`/`Duration` getters; guard `_channels == 0` (`935`) and `_sampleRate == 0` (`1018`); fix `LogWavHeader` unsigned chunk size (`1207`) and `Log.Warn` format (`1228`).
- [x] Serialize `BackgroundMusicService.PlayFileAsync` (`BackgroundMusicService.cs:122,250,351`), guard `OnFileCompleted` (`429`), and move `SetTrackAsync` file I/O (`205-225`) onto `Task.Run`.
- [x] Verify: `dotnet test` + MSBuild Debug/x64 green.

### M3.2 — PostProcessPipeline & AudioVisualizerBase Overhaul
- [x] Fix `ApplyNoiseGrain` (`PostProcessPipeline.cs:157,396-429`): remove dead 16,200-rect/frame post-draw loop (either disable or replace with pre-draw cached noise bitmap).
- [x] Fix `ApplyBloom` (`PostProcessPipeline.cs:176-219`): downsample bloom buffers to 1/4 resolution, clear `_bloomBlur`/`_bloomBlend`, apply `OpacityEffect` to bloom foreground only, and wrap `BrightnessEffect`/`GaussianBlurEffect`/`BlendEffect` in `using` (or reuse cached effect instances).
- [x] Dispose per-frame Win2D effects in `ApplyChromaticAberration` (`234-268`) and `ApplyWaterRipple` (`328-357`).
- [x] Cache `DrawVignette` radial gradient brush (`456-470`, rebuild on resize only) and `ApplyScanlines` pattern/brush (`382-390`).
- [x] Replace all hardcoded DPI `96` with actual render target DPI (`PostProcessPipeline.cs:440,480,485,494,499`).
- [x] Fix `AudioVisualizerBase.cs` thread races: synchronize `Deactivate()` (`114-129`) and `OnCanvasSizeChanged`/`Resize()` (`256-274`) with draw loop, dispose `_pipeline` on deactivate/unload, and handle `DeviceLost`/`CreateResources`.
- [x] Verify: `dotnet test` + MSBuild Debug/x64 green.

### M3.3 — Individual Visualizer Hot Paths & Asset Fixes
- [x] Fix `PlasmaVisualizer.cs` (`112-159`): replace 57,600 `FillRectangle`/frame CPU fallback with a reusable 160×90 `CanvasBitmap` hardware-upscaled in 1 `DrawImage` call, and clamp HSL lightness < 0.78 in both `PlasmaVisualizer.cs` and `Plasma.hlsl`.
- [x] Optimize `NightCityVisualizer.cs`: dispose/cache `GaussianBlurEffect` (`1686`), cache gradient brushes (`369,517,1717,1740`), replace hardcoded DPI `96` (`430,455,578,1159,1160`), and cut post-process overhead via M3.2 pipeline overhaul.
- [x] Eliminate per-frame Win2D allocations/leaks in `ComancheVisualizer.cs` (`136,184`), `GeissVisualizer.cs` (`170` → use `RoundCapStroke`), and `WaveformVisualizer.cs` (`147,227,231` → dispose geometries + cache brush).
- [x] Fix non-UTF8 bytes in `ClassicVUMeterVisualizer.cs` and translate remaining Portuguese comments (`AnalogVUMeterVisualizer.cs`, `WaveformVisualizer.cs`, `RetroOscilloscopeVisualizer.cs`).
- [x] Verify: `dotnet test` + MSBuild Debug/x64 green + manual Xbox visual check.

**Done / Handoff Note (M3)**:
- **Changed files**: `AudioLevelService.cs`, `BackgroundMusicService.cs`, `PostProcessPipeline.cs`, `AudioVisualizerBase.cs`, `PlasmaVisualizer.cs`, `Plasma.hlsl`, `NightCityVisualizer.cs`, `ComancheVisualizer.cs`, `GeissVisualizer.cs`, `WaveformVisualizer.cs`, `AnalogVUMeterVisualizer.cs`, `ClassicVUMeterVisualizer.cs`, `RetroOscilloscopeVisualizer.cs`.
- **Verification**: `dotnet test` **538 passed / 12 skipped / 0 failed**; VS2026 MSBuild `Debug|x64` green with 0 errors (`.msix` built cleanly).
- **Notes**: `PlasmaVisualizer` uses a reusable 160×90 `CanvasBitmap` + precomputed vignette LUT + GPU linear upscale (1 `DrawImage`/frame instead of 57,600 `FillRectangle`/frame), avoiding unverified D2D1 `PixelShaderEffect` ABI risks on Xbox. `PostProcessPipeline` runs 1/4-res bloom, 1-draw cached noise grain & scanlines, cached vignette brush, dynamic DPI, and `using`-disposed transient effects.
- **Next**: **M4 (`M4.1` — Downscaled Image Decoding)** in [`M3-M4-MEDIA-GPU-RAM.md`](M3-M4-MEDIA-GPU-RAM.md#m4--xbox-memory-ram--ui-frame-responsiveness).

---

## M4 — Xbox Memory (RAM) & UI Frame Responsiveness
*Spec: [`M3-M4-MEDIA-GPU-RAM.md`](M3-M4-MEDIA-GPU-RAM.md#m4--xbox-memory-ram--ui-frame-responsiveness) · Status: `[ ]` todo*

### M4.1 — Downscaled Image Decoding (Preview, ROM Covers, Album Art)
- [ ] Add `BitmapTransform` downscaling (e.g. max 1280px edge preserving aspect ratio) in `FilePreviewService.LoadImagePreview` (`FilePreviewService.cs:938`) and `LoadImagePreviewFromStream` (`line 626`).
- [ ] Set `DecodePixelWidth` / `DecodePixelHeight` on `BitmapImage` for ROM covers (`MillerColumnsPage.RomCover.cs:49,108`) and album art (`MillerColumnsPage.Media.cs:1409`, `MediaPreviewControl.xaml.cs:957`).
- [ ] Verify: `dotnet test` + MSBuild Debug/x64 green.

### M4.2 — PDF Memory Cap, PdfPreviewService Hardening & Idle Overlay Timers
- [ ] Cap max zoom render resolution in `PdfFullScreenOverlay.xaml.cs:214-240` (e.g. <= 3840px) and evict lower tiers when promoting so a single page cannot hold ~400 MB.
- [ ] Fix `PdfPreviewService.cs`: lock `_documentCache` (`15,29,35,80`), implement true LRU eviction (`73-78`), increase read buffer 8 KB → 64 KB (`50`), call `writer.DetachStream()` (`48`), keep stream lifetime valid for `PdfDocument`, and dispose `PdfPage`/`SoftwareBitmap` (`102,125`).
- [ ] Stop the 16ms `DispatcherTimer` when zoom/pan is idle in `ImageFullScreenOverlay.xaml.cs:37` and `PdfFullScreenOverlay.xaml.cs:64`.
- [ ] Verify: `dotnet test` + MSBuild Debug/x64 green.

### M4.3 — VuMeterBar Layout & Volume Control Debouncing
- [ ] Replace per-frame `.Margin = new Thickness(...)` in `VuMeterBar.xaml.cs:243` with `TranslateTransform.Y` and share a single `SolidColorBrush` (`line 143`).
- [ ] Debounce `XFilesSettings.SetMediaVolumeAsync` (~300ms) and eliminate the duplicate write between `MillerColumnsPage.Media.cs:1023` (`UpdateFsVolume`) and `MediaPreviewControl.xaml.cs:1288` (`SetVolume`) / `AudioLevelService.cs:1094`.
- [ ] Reuse a single volume OSD `Storyboard` instead of allocating a new one every 33ms tick (`MillerColumnsPage.Media.cs:1023-1055`).
- [ ] Verify: `dotnet test` + MSBuild Debug/x64 green.

**Done / Handoff Note (M4)**: *(fill on completion)*

---

## M5 — Filesystem, Archive & UI Navigation Performance
*Spec: [`M5-M6-IO-UI-NETWORK.md`](M5-M6-IO-UI-NETWORK.md#m5--filesystem-archive--ui-navigation-performance) · Status: `[ ]` todo*

### M5.1 — Unified NativeFs Volume Backend Caching & FindExInfoBasic
- [ ] Route `FileOperations.cs` `*Compat` wrappers (`100-178`), `FileOperations.CheckWritable` (`397-427`), `DirectoryStatsCalculator.cs` (`136-152`), `TextEditorService.cs` (`345,396`), `Id3Tag.cs` (`47`), and `SubtitleDetector.cs` (`72`) through `NativeFs` per-volume backend caching (eliminating repeated ~210ms denied-call penalties on Xbox drives).
- [ ] Stop `NativeFs.OpenFile` / `TryEnumerate` from falling back to `Plain`/`WinRt` on `ERROR_FILE_NOT_FOUND` (2) / `ERROR_PATH_NOT_FOUND` (3); avoid blocking `WinRt` `.GetResult()` in `NativeFs.FileExists` (add async variant or Win32-only fast path for UI callers).
- [ ] Switch `FindExInfoStandard` → `FindExInfoBasic` (1) in `NativeFs.cs:263`, `DirectoryStatsCalculator.cs:138`, `SubtitleDetector.cs:74`, and `FileOperations.cs`.
- [ ] Avoid double file-open in `FilePreviewService.GetPreviewAsync` (`367-429`) and `Id3Tag.ReadFromFile` (`145-169`); cap `TextEditorService.LoadAsync` read size before allocating (`line 89`); make `GamelistParser.ParseAsync` truly streaming (`line 50`).
- [ ] Verify: `dotnet test` + MSBuild Debug/x64 green.

### M5.2 — Archive Indexing, LRU Cache & Extraction/Zip Buffer Reuse
- [ ] Pre-index `ChildrenByParent` dictionary inside `ArchiveBrowser.ArchiveIndex` so `ListEntriesCore` (`136-205`) is O(children) with zero per-navigation substring churn; reuse `ArchiveIndex` in `ComputeSubtreeStats` (`240-269`).
- [ ] Add LRU eviction cap (e.g. 6 open archives) to `_archiveCache`/`_indexCache` in `ArchiveBrowser`.
- [ ] Reuse a single `ArrayPool<byte>.Shared` 1 MB buffer across entries in `ExtractCoreAsync` (`FileOperations.cs:1765`) and `ExtractFileAsync` (`2007`); eliminate double archive open when `preScanSizes` is true (`1690-1703`).
- [ ] Fix `CreateZipAsync` (`FileOperations.cs:2331-2475`) to avoid holding thousands of open file handles simultaneously and eliminate the redundant second directory walk + `GetFileSizePInvoke` calls.
- [ ] Verify: `dotnet test` + MSBuild Debug/x64 green.

### M5.3 — UI Startup, List Scrolling & Metadata Cache Performance
- [ ] Cache static `BitmapImage` instances by URI for `EntryViewModel` icons (`ColumnListView.xaml.cs:298-327`) and reuse `BitmapImage` in `MillerColumnsPage.Preview.cs` / `Media.cs` when URI is unchanged.
- [ ] Defer cold-start instantiation of heavy overlays in `MillerColumnsPage.xaml` using `x:Load="False"` (especially `TextEditorOverlay`, `UrlDownloadOverlay`, dialogs); remove unused `FsAudioPlayer` and set `ProgressRing IsActive="False"` while collapsed.
- [ ] Move synchronous `FileInfo` / local `ArchiveBrowser.ListEntries` calls off the UI thread (`ColumnNavigator.cs:542,1647,2673,2777`), stop calling `HideAllPreviewPanels()` eagerly before debounce (`MillerColumnsPage.Preview.cs:875`), and consolidate `BindList`/`BindParentList`/`BindCurrentList`.
- [ ] Fix `MetadataCache.cs` (`Lazy` permanent-fault recovery, `InsertOrReplaceAsync` to eliminate upsert races, batch SQL `DELETE` in `PruneLibRetroCacheAsync`, preserve `Source`/`ReleaseMbid`/`CoverUrl`, log empty catches) and `MetadataGuesser`/`DeezerProvider`/`MusicBrainzProvider` (skip redundant cover BLOB writes, enable offline cached album art, set `HttpClient.Timeout`, `using` responses, fix Deezer `MatchSource`/`ReleaseMbid`, compile static regexes, deduplicate Levenshtein/fuzzy matching).
- [ ] Verify: `dotnet test` + MSBuild Debug/x64 green.

**Done / Handoff Note (M5)**: *(fill on completion)*

---

## M6 — Network Reliability, Pooling & Device Portal
*Spec: [`M5-M6-IO-UI-NETWORK.md`](M5-M6-IO-UI-NETWORK.md#m6--network-reliability-pooling--device-portal) · Status: `[ ]` todo*

### M6.1 — WebDAV Write Fix, Stream Safety & Session Pooling
- [ ] Fix `WebDavWriteStream.cs:27-91`: remove `FileOptions.DeleteOnClose` (clean up temp file in `finally` after upload), support 0-byte uploads, add `_disposed` guard + `base.Dispose(disposing)`, expose explicit async commit (`CommitAsync`) so callers don't block on sync-over-async inside `Dispose()`.
- [ ] Fix `WebDavSession.cs`: transfer `HttpResponseMessage` ownership to `WebDavReadStream` (don't dispose before returning at `line 220`), enforce `isPartialResponse` (`WebDavReadStream.cs:36`) so `200 OK` doesn't corrupt seeked reads, fix custom HTTPS port scheme (`line 41`), URL-encode names in `DeleteDirectoryRecursiveAsync`/`RenameFileAsync` (`434,472`), harden `ParsePropfindListing` (`124-149`), and dispose `HttpRequestMessage`/`HttpResponseMessage` on all error paths.
- [ ] Pool `WebDavSession` / `HttpClient` per canonical server URL in `WebDavBrowser.cs` (eliminating per-operation socket/TLS churn).
- [ ] Add/extend unit tests in `tests/WebDavSessionTests.cs` (including `WebDavWriteStream` round-trip and 0-byte upload).
- [ ] Verify: `dotnet test` + MSBuild Debug/x64 green.

### M6.2 — RemoteStream, SMB, FTP & SFTP Reliability + Pooling
- [ ] Fix `RemoteStream.cs`: eliminate `ReadOperation.Completed` race (invoke immediately if already completed when setter runs), implement `Cancel()`, lock `_gate` in `Dispose`/`Size`/`Position`, and eliminate double buffer allocation per read (`154,173`).
- [ ] Fix `SmbSession.cs` & `SmbReadStream`/`SmbWriteStream`: lock `EnsureConnectedAsync`/`Invalidate`/`Disconnect` under `_gate`, support per-share `ISMBFileStore` map so multi-share copies don't drop open streams (`478-492`), cancel timeout `Task.Delay` (`619`), guard `MaxReadSize` cast + growing files in `SmbReadStream.cs:52-54`, reuse write buffer in `SmbWriteStream.cs:58`.
- [ ] Fix `SftpSession.cs`: lock `EnsureConnectedAsync`, call `Dispose()` on disconnect/error, fix `RenameFileAsync` POSIX parent path (`277`), separate cancellation token from timeout CTS so user cancel doesn't kill the pooled session (`352-375`), add `_disposed` checks in `SftpReadStream`.
- [ ] Fix `FtpSession.cs` & `FtpBrowser.cs`: pool/reuse FTP session per server instead of re-logging per op, fix `JoinRemote` root path (`527`), pass `ct` to `_operationLock.WaitAsync(ct)`, fix `Protocol` property for `Ftps` (`FtpBrowser.cs:28`), fix `TestConnectionAsync` auto-upgrade on `Id == 0`, fix `FtpVerboseLogger` password redaction (`792`, use `SanitizePassword`), remove sync-over-async in `FtpReadStream.EnsureData` (`642,650`).
- [ ] Fix `NetworkProviderFactory.Clear()` (`line 60`) to close all pooled SMB/SFTP/WebDAV/FTP sessions; fix `NetworkServerManager.UpdateAsync` null-password & `.Trim()` mismatch (`141,236`); cache vault password per session and pass optional `knownSize` to `OpenReadAsync`.
- [ ] Verify: `dotnet test` + MSBuild Debug/x64 green.

### M6.3 — DevicePortal, PortalCache, DownloadService & FileShareService
- [ ] Fix `DevicePortalService.cs`: break after HTTPS succeeds (`162-164`), fix `CreatePortalClient(useTls: false)` null filter (`302`), lock `EnsurePortalClient()` (`482`), dispose `req` (`603`) and `MultipartUploadStream._file` (`952`), stop logging 4 KB raw app file payloads (`523`), and reuse pooled buffer in `DownloadPortalFileAsync` (`819`).
- [ ] Refactor `PortalCache.EnsureAsync` (`PortalCache.cs:83-118`) to release global `Gate` during downloads (per-key in-flight deduplication) and track entry sizes in memory (`line 172`).
- [ ] Deduplicate ancestor folder creation in `PortalBrowser.UploadLocalToPortalAsync` (`PortalBrowser.cs:321-354`) and route local I/O via `NativeFs`.
- [ ] Deduplicate `DownloadService.cs` to call `DownloadHelpers.cs` (so tests cover shipped code), dispose `request`/`resp` (`121,303`), fix `GetUniquePath` >99 collision (`426`), reject `"."`/`".."`/reserved names (`417`), and check `DeleteFileFromAppW` return (`444`).
- [ ] Fix `FileShareService.cs`: set upload `Timeout`, check `IsSuccessStatusCode`, dispose `resp` (`134,177`), use GUID temp zip names (`217`), and log catches.
- [ ] Verify: `dotnet test` + MSBuild Debug/x64 green.

**Done / Handoff Note (M6)**: *(fill on completion)*

---

## M7 — Native `RetroAudio.dll` C++ Fixes & P/Invoke
*Spec: [`M7-M8-NATIVE-SECURITY-BUILD.md`](M7-M8-NATIVE-SECURITY-BUILD.md#m7--native-retroaudiodll-c-fixes--pinvoke) · Status: `[ ]` todo*

### M7.1 — `retroaudio.cpp` Bugs, Leaks & Scratch Buffer Reuse
- [ ] Fix `ra_psf_parse` (`retroaudio.cpp:338-355`): use streaming `inflate()` with growing buffer instead of `uncompress()` into `progSize + 1`, free `out->reserved` on error, strip trailing `\r` in CRLF tags, and match tag keys case-insensitively (`346-369`).
- [ ] Fix `RA_Render` (`retroaudio.cpp:752`): pass `n * 2` (stereo samples) to `gme_play()`.
- [ ] Fix leaks & edge cases: call `openmpt_free_string()` in `RA_GetTrackTitle` (`724-733`) and `RA_Open` error path (`612`); select `track` in `RA_GetDurationSec` for OpenMPT (`686-691`); null-check `baseDir` in `ra_open_usf` (`454`); sync `RA_GetVersion` with header.
- [ ] Replace per-chunk `calloc`/`free` (~73 KB) in PSF `RA_RenderFrames` (`794,924`) with a reusable scratch buffer on `RA_Handle`.
- [ ] Replace thread-owned `SRWLOCK` held across `RA_Open`..`RA_Free` (`44-52,567,650`) with a cross-thread-safe Win32 `Semaphore` (count 1) so handle open/free across different ThreadPool threads cannot cause UB or deadlock.
- [ ] Rebuild `RetroAudio.dll` via `XFiles/Native/build-native.ps1`.

### M7.2 — `RetroAudioPlayer.cs` UTF-8 Marshaling & Concurrency
- [ ] Fix P/Invoke marshaling (`RetroAudioPlayer.cs:139,157,673`) to pass UTF-8 `byte[]` for `baseDir` and decode UTF-8 buffer for `RA_GetTrackTitle` (fixes non-ASCII paths for `.psflib`/`.usflib`).
- [ ] Fix `_inflightRenders` / `_inflightCancels` / `_renderProgress` race (`358-382`) using a single locked record per key and properly dispose `CancellationTokenSource` instances.
- [ ] Move `ScanWavSilenceRuns` (`463`) out from under the native session lock (or track silence runs inline while writing chunks) and fix `Log.Warn` format (`825`).
- [ ] Verify: `dotnet test` + MSBuild Debug/x64 green + test PSF/USF/NSF/SPC/MOD playback.

**Done / Handoff Note (M7)**: *(fill on completion)*

---

## M8 — Security, Lifecycle Hygiene & Build Config
*Spec: [`M7-M8-NATIVE-SECURITY-BUILD.md`](M7-M8-NATIVE-SECURITY-BUILD.md#m8--security-lifecycle-hygiene--build-config) · Status: `[ ]` todo*

### M8.1 — Security Hardening (Credentials, TLS & HostKeyTrustStore)
- [ ] Remove dead `DevPortalSecrets.g.cs` from `XFiles/XFiles.csproj:253` and `PreBuildEvent` (`line 827`).
- [ ] Migrate Device Portal `PortalUser`/`PortalPass` (`XFilesSettings.cs:69-79`) from plaintext SQLite to `PasswordVault` (with automatic one-time migration and cleanup of existing SQLite rows).
- [ ] Replace unconditional TLS cert bypass in `FtpSession.cs:131` and `WebDavSession.cs:36` with system validation by default plus an explicit per-server TOFU / "Trust self-signed certificate" opt-in persisted alongside the server config.
- [ ] Harden `HostKeyTrustStore.cs` (`18,42,68,92,94`): add lock, use `StringComparison.Ordinal` for Base64 SHA-256 fingerprints, write atomically via temp+move, and log errors.
- [ ] Verify: `dotnet test` + MSBuild Debug/x64 green.

### M8.2 — Lifecycle, Logging & XAML Hygiene
- [ ] Fix `XFiles/Log.cs`: read tail (last 4 MB) instead of head (`226`), remove 4 MB cap on compressed `.gz` input (`256`), byte-accurate share cap (`342`), synchronize `CloseAndFlush()` (`350`) and call it from `App.OnSuspending` (`App.xaml.cs:386`), log or document empty catches.
- [ ] Clean up `MillerColumnsPage.OnUnloaded` unsubscriptions, release `_displayRequest`, complete `StopAllTimers()`, dispose CTS fields across overlays (`RomCover`, `MediaPreviewControl`, `FilePropertiesDialog`, `UrlDownloadOverlay`, `OperationProgressDialog`), dispose `App.xaml.cs` boot chime `MediaPlayer`/`MediaSource`, and guard `BackRequested` / `Children.Count`.
- [ ] Replace default `<Button>`/`<HyperlinkButton>` in `ErrorOverlay` and `AboutOverlay` (`MillerColumnsPage.xaml:1806,1820,1974-2005`) with `BladeTheme` styles.
- [ ] Remove verified dead code (`ColumnNavigator._previewCts`, unused `FsAudioPlayer*`, duplicate `FormatSize` / `UploadToGofile`, unused `FileOperations` P/Invokes).
- [ ] Verify: `dotnet test` + MSBuild Debug/x64 green.

### M8.3 — Build & Release Configuration
- [ ] Clean `XFiles/XFiles.csproj`: add `<Optimize>true</Optimize>` to Release (`62`), append `$(NoWarn);2008` instead of overwriting (`53,63`), remove duplicate `<MinimumVisualStudioVersion>` (`4,17`) and duplicate `startmenu-logs-48.png` (`743-744`), drive `PackageCertificatePassword` from env var with dev fallback, and fix `PostBuildEvent` numeric sort (`828`).
- [ ] Update `XFiles/Default.rd.xml` to cover `SMBLibrary`, `FluentFTP`, and `Renci.SshNet`; evaluate & test re-enabling `<UseDotNetNativeToolchain>true</UseDotNetNativeToolchain>` in Release (`XFiles.csproj:31`) on x64/Xbox.
- [ ] Verify: `dotnet test` + MSBuild Debug/x64 & Release/x64 green.

**Done / Handoff Note (M8)**: *(fill on completion)*
