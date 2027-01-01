---
layout: default
title: Modules M3 & M4 — Audio, GPU & Xbox Memory Specs
---
# Modules M3 & M4 — Audio, GPU & Xbox Memory Specs

Technical reference for executing **M3** (Audio Pipeline, GC & Visualizer GPU/FPS) and
**M4** (Xbox RAM & UI Frame Responsiveness). Track status in [`IMPLEMENTATION.md`](IMPLEMENTATION.md).

---

## M3 — Audio Pipeline, GC Stability & Visualizer GPU/FPS

### M3.1 — AudioLevelService & BackgroundMusicService Stability

**Problem**:
1. **Forced Gen2 GC + conflicting `NoGCRegion`**:
   - Both `AudioLevelService` (`23,543,608,845,1285`) and `AudioVisualizerBase`
     (`43,145,175,232`) independently toggle process-wide `GC.TryStartNoGCRegion(128MB)`.
   - `AudioLevelService.EndGcRegion()` (`1285`) executes `GC.GetTotalMemory(true)` (a full
     blocking Gen2 GC) on every stop/pause/swap even when `AUDIO_LEVEL_DEBUG` is off,
     just to compute an unused local variable `totalFreed`.
2. **Resource & thread leaks**:
   - `Stop()` (`1044-1060`) nulls `_graph` and `_fileInputNode` without calling `Dispose()`.
   - `LoadViaStream()` (`454-460`) and `SwapSourceAsync()` (`770-776`) never store or
     dispose `FileStream`, `IRandomAccessStream`, or `MediaSource` (leaking OS file handles).
   - `LoadRemoteStreamCore()` (`220-238`) leaks `mediaSource` on generation abort/failure.
   - `FftWorkerLoop()` (`1245-1277`) is `while (true)` with no exit flag and `StopFftWorker()`
     is never called — the thread wakes every 100ms forever even when idle.
3. **Thread-safety & edge cases**:
   - AudioGraph quantum callback writes `_frameCopyBuffer` while FFT worker reads it with
     no lock or double buffer (`962-1000`).
   - `Stop()` and `SwapSourceAsync()` don't acquire `_loadLock`; `Position`/`Duration`
     getters race with `Stop()`.
   - Missing guards for `_channels == 0` (`935`) and `_sampleRate == 0` (`1018`).
   - `LogWavHeader` (`1207`) uses signed `int size` (can loop backwards on malformed WAV);
     `Log.Warn` at `1228` passes `ex` into `{Path}`.
4. **`BackgroundMusicService`**:
   - Concurrent `PlayFileAsync` calls can overwrite `_graph` and leak the first graph
     (`122,250,351`); `async void OnFileCompleted` (`429`) races with `StopGraph()`;
     `SetTrackAsync` (`205-225`) performs synchronous `File.Copy`/`File.ReadAllBytes` on
     the UI thread.

**Design / Fix**:
- Remove `GC.GetTotalMemory(true)` completely. Remove `TryStartNoGCRegion` from both
  classes (the real fix for GC stutter is eliminating per-frame allocations in M3.2/M3.3;
  a 128 MB `NoGCRegion` on Xbox UWP risks triggering an emergency full GC when exhausted).
- Track active disposable stream/source fields (`_activeFileStream`, `_activeMediaSource`,
  `_activeInputStream`) and dispose them + `_graph` deterministically under `_loadLock`.
- Use a `volatile bool _fftRunning` flag + double-buffered `_frameCopyFront`/`_frameCopyBack`
  swapped with `Interlocked.Exchange` (zero contention on the real-time audio quantum thread).
- Serialize `BackgroundMusicService` graph transitions behind a `SemaphoreSlim(1, 1)` and
  run `SetTrackAsync` I/O inside `Task.Run`.

---

### M3.2 — PostProcessPipeline & AudioVisualizerBase Overhaul

**Problem**:
1. **`ApplyNoiseGrain` (`PostProcessPipeline.cs:157,396-429`)**:
   - Called *after* `mainDs.DrawImage(_sceneBuffer)` (`line 152`), yet draws onto
     `_sceneBuffer` (ignoring its `mainDs` parameter) — completely invisible output!
   - Allocates `new Random()` every frame and issues ~**16,200 `FillRectangle` calls/frame**
     at 1080p.
2. **`ApplyBloom` (`176-219`)**:
   - Allocates 3 undisposed Win2D effects per frame (`BrightnessEffect`, `GaussianBlurEffect`,
     `BlendEffect` = 180 COM objects/sec).
   - Blurs at full 1080p/4K resolution instead of 1/4 resolution (16× unnecessary fillrate).
   - Wraps the whole `BlendEffect` (scene + bloom) in `OpacityEffect(intensity ~0.084)` and
     draws onto an un-cleared `_bloomBlend`, ghosting the scene.
3. **Other per-frame COM/GPU allocations**:
   - `ApplyChromaticAberration` (`234-268`): 2 undisposed effects/frame.
   - `ApplyWaterRipple` (`328-357`): 4 undisposed effects/frame (incl. expensive `TurbulenceEffect`).
   - `DrawVignette` (`456-470`): new `CanvasGradientStop[3]` + `CanvasRadialGradientBrush`/frame.
   - `ApplyScanlines` (`382-390`): new `CanvasSolidColorBrush` + 300–500 `FillRectangle`/frame.
4. **DPI & lifecycle bugs**:
   - Hardcoded `96` DPI at `PostProcessPipeline.cs:440,480,485,494,499` (violates Xbox DPI rule).
   - `AudioVisualizerBase.Deactivate()` (`114-129`) disposes visualizer on UI thread while
     render thread may still be inside `Draw()`; `OnCanvasSizeChanged` (`256-274`) calls
     `vis.Resize()` on UI thread directly; `_pipeline` is never disposed on deactivate/unload;
     no `CreateResources` / `DeviceLost` recovery.

**Design / Fix**:
- Fix `ApplyNoiseGrain`: either disable by default or render a small tiled pre-generated
  `CanvasBitmap` (e.g. 256×256) with random UV offset directly onto `mainDs` (1 draw call).
- Fix `ApplyBloom`:
  - Allocate `_bloomDown` / `_bloomBlur` at `width / 4 × height / 4` (with actual `dpi`).
  - Clear `_bloomBlur` before blur; apply `OpacityEffect` (or `DrawImage` opacity) only to
    the bloom pass when compositing additively/screen onto `_sceneBuffer` (or `mainDs`).
  - Wrap all transient Win2D effects in `using` blocks (or cache and reuse them as fields
    disposed in `PostProcessPipeline.Dispose()`).
- Cache `_vignetteBrush` (rebuild on resize) and a cached scanline tile brush (`CanvasImageBrush`
  with `CanvasEdgeBehavior.Wrap`) so `ApplyScanlines` is **1 `FillRectangle` call** instead of 500.
- Pass `sender.Dpi` into `PostProcessPipeline` on init/resize.
- In `AudioVisualizerBase`: track pending dispose/resize under `_lock` and execute them on
  the draw thread (or wait until `Draw()` exits using a lock/gate), dispose `_pipeline` on
  unload, and hook `CanvasControl.CreateResources` to recreate GPU targets after device lost.

---

### M3.3 — Individual Visualizer Hot Paths & Asset Fixes

**Problem**:
- `PlasmaVisualizer.cs:112-159`: `XFiles/Assets/Shaders/Plasma.cso` does not exist in the
  repo, so every run hits the CPU fallback (**57,600 `FillRectangle`/frame** at 1080p).
  Also `Plasma.hlsl` uses `float uBandLevels[26]` (4× wasted cbuffer padding) and allows
  HSL lightness to saturate to `1.0` (whiteout).
- `NightCityVisualizer.cs`: allocates an undisposed `GaussianBlurEffect` per frame inside
  `DrawWater` (`1686`), 4 gradient brushes/frame (`369,517,1717,1740`), hardcodes DPI `96`
  (`430,455,578,1159,1160`), and enables `NoiseGrain + WaterRipple + NightTint + Bloom + Vignette`
  simultaneously (`1835-1845`).
- `ComancheVisualizer.cs:136,184`: 15 brushes allocated per frame (900/sec).
- `GeissVisualizer.cs:170`: undisposed `new CanvasStrokeStyle` every frame.
- `WaveformVisualizer.cs:147,227,231`: 3 undisposed `CanvasGeometry` + 1 gradient brush +
  ~950 `DrawLine` calls/frame.
- `ClassicVUMeterVisualizer.cs` contains non-UTF-8 bytes; Portuguese comments remain in
  `AnalogVUMeterVisualizer.cs`, `WaveformVisualizer.cs`, `RetroOscilloscopeVisualizer.cs`.

**Design / Fix**:
- Compile `Plasma.hlsl` with `fxc.exe` (packed `float4` cbuffer) into `XFiles/Assets/Shaders/Plasma.cso`
  and include as `<Content>` in `XFiles.csproj`; also replace the CPU fallback's 57,600
  rectangles with a small pixel array (e.g. `160×90` RGBA `byte[]`) uploaded via
  `CanvasBitmap.SetPixelBytes` and drawn stretched with linear interpolation (1 draw call).
- Cache/dispose effects and brushes in `NightCityVisualizer`, `ComancheVisualizer`,
  `WaveformVisualizer`, and switch `GeissVisualizer` to `AudioVisualizerBase.RoundCapStroke`.
- Clean encoding/comments to UTF-8 English.

---

## M4 — Xbox Memory (RAM) & UI Frame Responsiveness

### M4.1 — Downscaled Image Decoding

**Problem**:
- `FilePreviewService.LoadImagePreview` (`938`) and `LoadImagePreviewFromStream` (`626`)
  decode images at full native resolution with no `BitmapTransform`. A 24 MP JPEG allocates
  ~96 MB `SoftwareBitmap` + ~96 MB `WriteableBitmap` = **~192 MB** for the preview pane.
- ROM cover art (`MillerColumnsPage.RomCover.cs:49,108`) and album art
  (`MillerColumnsPage.Media.cs:1409`, `MediaPreviewControl.xaml.cs:957`) decode full-res
  source images into 180–280px containers with no `DecodePixelWidth`.

**Design / Fix**:
- Compute scaled dimensions in `FilePreviewService` (max edge `1280px` for preview pane;
  preserve aspect ratio; don't upscale small images) and pass `BitmapTransform { ScaledWidth, ScaledHeight, InterpolationMode = Fant }`
  to `decoder.GetSoftwareBitmapAsync(...)`. Keep full-res decode only for `ImageFullScreenOverlay`
  (or cap at 4K `3840px`).
- Set `bitmap.DecodePixelWidth = 360` (or `DecodePixelType = DecodePixelType.Logical`) on
  ROM cover and album art `BitmapImage` instances.

---

### M4.2 — PDF Memory Cap, PdfPreviewService Hardening & Idle Timers

**Problem**:
- `PdfFullScreenOverlay.xaml.cs:214-240`: `Tiers.High` multiplies `_baseRenderWidth` (1920)
  by 4 → `7680px` (~307 MB) and retains Base + Mid + High in `_tierCache` (~400 MB/page).
- `PdfPreviewService.cs`: `_documentCache` (`15,29,35,80`) is an unlocked `Dictionary`
  with non-LRU eviction (`73-78`); reads PDF in 8 KB chunks (`50`); omits `writer.DetachStream()`
  (`48`); disposes `ims` after `LoadFromStreamAsync` (`67`); never disposes `PdfPage` or
  `SoftwareBitmap` (`102,125`).
- `ImageFullScreenOverlay.xaml.cs:37` and `PdfFullScreenOverlay.xaml.cs:64` run a 16ms
  `DispatcherTimer` continuously while open even when zoom/pan are settled.

**Design / Fix**:
- Cap `PdfFullScreenOverlay` max render width (e.g. `3840px` max) and evict/release lower
  tier bitmaps when replacing with a higher tier (keep at most 1–2 bitmaps per page).
- Guard `_documentCache` with a lock + LRU linked list, retain the backing stream with each
  cached `PdfDocument` entry and dispose it on eviction, use a 64 KB read buffer, call
  `writer.DetachStream()`, and wrap `PdfPage`/`SoftwareBitmap` in `using`.
- Start the 16ms smooth-pan/zoom timer on stick input and stop it automatically once
  target == current within epsilon.

---

### M4.3 — VuMeterBar Layout & Volume Control Debouncing

**Problem**:
- `VuMeterBar.xaml.cs:243` updates `_peakIndicators[b].Margin = new Thickness(...)` at
  60fps across 26 bars, triggering XAML measure/arrange layout passes every frame, and
  allocates 26 identical `SolidColorBrush(Colors.White)` instances (`143`).
- `MillerColumnsPage.Media.cs:1023-1055` (`UpdateFsVolume`) fires every 33ms while
  tilting the stick, creating a new `Storyboard`+`DoubleAnimation` per tick and firing
  unthrottled `SetMediaVolumeAsync` writes — AND `MediaPreviewControl.SetVolume` (`1288`)
  plus `AudioLevelService.SetVolume` (`1094`) each fire another `SetMediaVolumeAsync`
  (up to ~60 SQLite writes/sec!).

**Design / Fix**:
- Attach a `TranslateTransform` to each peak indicator once during initialization and mutate
  `transform.Y` per frame (composition-only, zero layout pass). Share one static white brush.
- Persist volume via a single debounced timer (~300ms after last change) owned in one place
  (e.g. `XFilesSettings.ScheduleSaveMediaVolume(vol)`), and reuse a single volume OSD
  `Storyboard` instance.
