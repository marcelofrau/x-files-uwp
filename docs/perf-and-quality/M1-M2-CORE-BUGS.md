---
layout: default
title: Modules M1 & M2 — Core Correctness Specs
---
# Modules M1 & M2 — Core Correctness Specs

Technical reference for executing **M1** (FileSystem & Archives) and **M2** (UI,
Navigation, Properties & Metadata). Track status in [`IMPLEMENTATION.md`](IMPLEMENTATION.md).

---

## M1 — FileSystem & Archive Correctness

### M1.1 — Win32 Read/Write Offset Corruption & SafeFileHandle Ownership

**Problem**:
1. Four custom Win32 read/write loops pass the full `byte[]` buffer from index `0` on
   every iteration:
   - `XFiles/FileSystem/FilePreviewService.cs:1084-1091` (`ReadFileWin32`)
   - `XFiles/FileSystem/TextEditorService.cs:369-376` (`ReadFileWin32`)
   - `XFiles/FileSystem/TextEditorService.cs:413-422` (`WriteFileWin32`)
   - `XFiles/FileSystem/Id3Tag.cs:56-62` (`ReadFileBytes`)
   When Win32 returns a short read or partial write (USB drives, large buffers, SMB),
   the next call overwrites `buffer[0..]` or re-writes from byte `0`.
2. `Win32FileStream.cs:93-135` and `Win32FileWriteStream.cs:76-123` do not validate
   `buffer`/`offset`/`count`. Worse, `Win32FileWriteStream.cs:113-114` shifts remaining
   bytes in place inside `writeBuf`, which aliases the caller's `buffer` when `offset == 0`.
   Neither wraps its handle in `SafeFileHandle` (leaks native handle if abandoned).

**Design / Fix**:
- Replace the 4 ad-hoc `ReadFile`/`WriteFile` loops with `NativeFs.OpenReadStream` (or a
  shared `NativeFs.ReadBytes(path, maxBytes)` / `NativeFs.WriteBytes(path, data)` helper
  backed by `FileStream(new SafeFileHandle(hFile, ownsHandle: true), ...)`).
- In `Win32FileStream` / `Win32FileWriteStream`: validate `buffer`, `offset`, `count`
  (`ArgumentNullException` / `ArgumentOutOfRangeException` / `ArgumentException`); store
  a `SafeFileHandle` (so GC finalization closes the handle on leak); on partial writes
  advance a pinned pointer (`GCHandle` or `ArrayPool<byte>` slice) instead of mutating
  the caller's array.

**Tests**: extend `tests/Win32FileStreamTests.cs` and `tests/Win32FileWriteStreamTests.cs`.

---

### M1.2 — Archive Extraction Safety & Multi-Source Zip Structure

**Problem**:
- `FileOperations.ExtractCoreAsync` (`FileOperations.cs:1712,1734-1739`) builds
  `Path.Combine(destDir, entry.Key)` with no path-traversal guard (Zip-slip).
- `CreateDirectoryCompat` only creates one directory level; archive entries like
  `a/b/c/file.txt` without explicit parent directory entries fail with `ERROR_PATH_NOT_FOUND`.
- Cancelling mid-entry (`line 1774`) leaves a partial file on disk.
- `ExtractFileAsync` (`line 1971`) compares entry keys case-sensitively, diverging from
  `ArchiveBrowser`'s `StringComparer.OrdinalIgnoreCase`.
- Multi-source `CreateZipAsync` (`line 2441`) uses `Path.GetFileName(file)`, flattening
  directory trees and causing duplicate entry collisions.

**Design / Fix**:
- Add a pure linkable helper (e.g., `ArchivePathGuard.ResolveSafeDestPath(destDir, entryKey)`)
  that normalizes separators, rejects rooted paths, resolves `Path.GetFullPath`, and
  verifies the result starts with `fullDestDir + Path.DirectorySeparatorChar` (case-insensitive
  on Windows). Log and skip unsafe entries (or fail cleanly with a clear error).
- Add `EnsureDirectoryTreeCompat(string dirPath)` creating ancestor directories from top
  down.
- On `OperationCanceledException` inside entry extraction, close the write stream and
  call `DeleteFileCompat(entryDestPath)`.
- Use `StringComparison.OrdinalIgnoreCase` in `ExtractFileAsync`.
- Compute relative archive entry paths from each root folder in multi-source `CreateZipAsync`.

---

### M1.3 — FileOperations Safety Guards & Handle Hygiene

**Problem**:
- `CopyAsync` / `MoveAsync` (`884-946`, `1100-1166`) truncate a file to 0 bytes if
  `sourcePath` and `destPath` resolve to the same file and conflict resolution chooses
  `ReplaceAll`.
- `CopyDirectoryAsync` (`954-1086`) allows copying a directory into itself or a child,
  recursing until `MAX_PATH` or disk exhaustion.
- Recursive walks in `DirectoryStatsCalculator.cs:183-199` and `FileOperations.cs` do
  not skip `FILE_ATTRIBUTE_REPARSE_POINT` (`0x400`) and use call-stack recursion
  (`StackOverflowException` risk on junctions/symlinks).
- Six `FindFirstCompat` loops (`FileOperations.cs:136,727,1020,1261,1479,2562`) lack
  `try { ... } finally { FindClose(hFind); }`.
- `CopyFileStreaming` (`577-583`) passes `TotalBytes = fileBytesCopied + fileTotalBytes`,
  causing overall total to double across multi-file copies and percent to reset per file.
- `Win32FileStream.OpenRead` / `Win32FileWriteStream.Create` call `Log.Warn(...)` before
  returning `null`, clobbering `Marshal.GetLastWin32Error()` for `FileOperations`.
- Collision helpers (`2104,2140,2171,2206`) use `int.Parse` (can throw `OverflowException`)
  and `GetUniqueFilePath`/`GetUniqueDirectoryPath` ignore opposite-type collisions.

**Design / Fix**:
- Canonicalize (`Path.GetFullPath`) and short-circuit/reject same-path copy/move and
  descendant directory copy.
- Skip `FILE_ATTRIBUTE_REPARSE_POINT` directories during recursive traversal and convert
  recursive walks to explicit `Stack<string>`.
- Wrap every `FindFirstCompat` handle in `try`/`finally`.
- Pass `overallTotalBytes` cleanly into `CopyFileStreaming` progress reporting.
- Return or `out int win32Error` from `Win32FileStream.OpenRead` / `Win32FileWriteStream.Create`
  (captured immediately before logging).
- Use `int.TryParse` and check existence regardless of file vs directory type in collision helpers.

---

### M1.4 — TextEditorService & EncodingDetector Correctness

**Problem**:
- `EncodingDetector.IsValidUtf8` (`EncodingDetector.cs:125-127`):
  - `seqLen == 3 && (b & 0x0F) < 2` rejects valid `0xE0` and `0xE1` lead bytes (U+1000..U+1FFF).
  - `seqLen == 4 && (b & 0x07) < 1` rejects valid `0xF0` lead bytes (emojis U+10000..U+3FFFF).
- `Encoding.GetEncoding(1252)` (`line 94`) requires `CodePagesEncodingProvider` registration.
- `TextEditorService.SaveAsync` (`147-169`):
  - `content.Replace("\n", "\r\n")` turns existing `\r\n` into `\r\r\n`.
  - Always writes UTF-8 even if the file was UTF-16/1252 (document or preserve encoding).
  - `hasBom` (`line 108`) is falsely `true` for BOMless UTF-16 LE detected via null-byte heuristic.
  - Rejects 0-byte text files (`line 89`).
  - Uses `CREATE_ALWAYS` directly on target path (mid-write failure destroys file).

**Design / Fix**:
- Implement RFC 3629 UTF-8 validation in `IsValidUtf8`:
  - 3-byte: reject `b == 0xE0 && b1 < 0xA0` (overlong) and `b == 0xED && b1 >= 0xA0` (surrogates).
  - 4-byte: reject `b == 0xF0 && b1 < 0x90` (overlong) and `b > 0xF4 || (b == 0xF4 && b1 >= 0x90)` (`>U+10FFFF`).
- Register `Encoding.RegisterProvider(CodePagesEncodingProvider.Instance)` safely at startup
  (or guard with `try/catch` falling back to `Encoding.UTF8` / ISO-8859-1).
- Normalize `content = content.Replace("\r\n", "\n").Replace("\r", "\n")` before converting
  to target `lineEnding`; distinguish BOM-detected vs heuristic-detected encoding; allow
  empty files (`rawBytes.Length == 0` → empty UTF-8 string); write to `filePath + ".xfiles.tmp"`
  and atomically replace (`MoveFileEx(..., MOVEFILE_REPLACE_EXISTING)`).

---

### M1.5 — ArchiveBrowser, NativeFs & DirectoryScanner Edge Cases

**Problem**:
- `ArchiveBrowser.cs:504,671`: For ZIP archives, `ArchiveFactory.Open` succeeds with a
  wrong password because headers are unencrypted; caching `_passwords[archivePath] = password`
  on open poisons future attempts. `ClearPassword` (`line 86`) leaves the handle in `_archiveCache`.
- `ComputeSubtreeStats` (`240-269`), `ListDirectories` (`283-351`), and `OpenEntryStreamCore`
  (`395`) access SharpCompress `IArchive` outside `_lock`.
- `TryOpenArchiveFromStream` (`475`) accesses `stream.Length` without checking `stream.CanSeek`.
- `NativeFs.BackendOrder` (`185-192`) yields `WinRt` twice when `preferred == FsBackend.WinRt`.
- `NativeFs.TryEnumerateFindFirst` (`291`) calls `DateTime.FromFileTimeUtc` without range check
  (throws on corrupt FAT/exFAT timestamps) and ignores non-`ERROR_NO_MORE_FILES` errors.
- `NativeFs.RootKey` (`142-167`) misparses `\\?\C:\...` extended-length paths as UNC.
- `DirectoryScanner.ScanDirectoryAsync` (`297-307`) drops `LastWriteTimeUtc`; `ArchiveExtensions`
  misses `.rsn`; `ScanDrivesOnly` (`127`) shows all drives if all probes fail.

**Design / Fix**:
- For ZIP password validation, defer writing `_passwords[archivePath]` until an encrypted
  entry actually decrypts (or test-read 1 byte of the first encrypted entry); in `ClearPassword`,
  evict and dispose matching `_archiveCache` entries.
- Synchronize `ArchiveBrowser` entry reads/stats under `_lock`; include inferred directories
  in `ListDirectories`.
- Fix `NativeFs.BackendOrder` (`if (preferred != FsBackend.WinRt) yield return FsBackend.WinRt;`),
  guard `fileTime` (`>= 0 && <= DateTime.MaxValue.ToFileTimeUtc()`), handle `\\?\` prefix in `RootKey`.

---

## M2 — UI, Navigation, Properties & Metadata Correctness

### M2.1 — TextEditorOverlay Data-Loss & InputRouter Priority Fixes

**Problem**:
- `TextEditorOverlay.ShowNetwork` (`TextEditorOverlay.xaml.cs:199-205`) sets
  `_networkLocationId`/`_networkShare`/`_networkPath`, which are never cleared on `Show()`
  or `Close()` — saving a subsequent local file uploads over the last edited network file.
- `_webViewReady` (`131,240,847`) is never reset to `false`; `NavigateToString("about:blank")`
  renders literal text `"about:blank"` (also in `UrlDownloadOverlay.xaml.cs:76`).
- `InputRouter` registers `LogsPageControl` at priority `45` and `ShareDialogControl` at `40`
  (`MillerColumnsPage.Navigation.cs:216-243`), making `ShareDialog` impossible to dismiss
  when launched from `LogsPage`.
- `IsAnyOverlayVisible` (`1400-1415`) omits 13 overlays; `OnContextMenuLongPress`,
  `OnDPadLeft`/`Right` (`_fsPickerVisible`), and `OnLeftStickMove`/`OnRightStickMove`
  bypass overlay guards; `SkipSeparatorRow` (`301`) has no termination guard if all rows
  are separators.
- Duplicate `[".ppm"]` key in `ColumnListView.xaml.cs:111,284`; `"segA cd"` casing bug in
  `ColumnNavigator.cs:2475`.

**Design / Fix**:
- Clear all `_network*` fields at the start of `Show()` (and pass network context as an
  optional parameter or clear in `Close()` + reset `_webViewReady = false`).
- Set `ShareDialogControl` priority > `LogsPageControl` (e.g. `46`).
- Centralize overlay visibility checks via `_router.HasActiveOverlay` (or complete the
  overlay list) and add a loop counter cap to `SkipSeparatorRow`.

---

### M2.2 — FilePropertiesDialog & MediaMetadataProbe Fixes

**Problem**:
- `FilePropertiesDialog.xaml.cs:300-312`: `bool isVideo = VideoExts.Contains(ext);` is
  never included in the `if (isImage || isAudio || ...)` check.
- `FilePropertiesDialog.xaml.cs:378,388`: reads text files with unbounded `System.IO.File.ReadAllText`
  (OOM + Xbox external drive failure) and counts Unix LF files as `1` line.
- `MediaMetadataProbe.cs`:
  - `ParseStsd` (`568`) and `ParseStsz` (`598`) don't filter `WalkBoxes` by box type (`"stsd"`, `"stsz"`),
    corrupting `FrameRateFps`.
  - `FindBox`/`ParseBoxLength`/`TryFindMoovInFragment` (`364,433,614`) use signed `Be32`
    (fails on `mdat` ≥ 2 GB in 4K MP4s).
  - `ParseTkhd` (`543`) passes `int.MaxValue` as `boxEnd`.
  - `ParseWav` (`306-326`) has an unreachable duplicate `else if (id == "data")`, accepts
    negative chunk sizes (infinite loop), and misses `(size & 1)` RIFF odd-byte padding.
  - `ProbePdfPageCount` (`755-772`) double-counts overlapping head/tail windows for 512 KB–1 MB PDFs.
  - `ProbeImageDimensions` (`699,721`): JPEG SOF reads `i + 8` without bounds check; BMP
    doesn't take `Math.Abs(height)` for top-down DIBs.
  - `SkipId3v2` (`168`) uses `(data[3] & 0xEF) > 0x04`; `ReadBits` (`848`) emits `CS0675`.

**Design / Fix**:
- Add `isVideo` to the probe check; stream up to 4 MB via `NativeFs.OpenReadStream` for
  text stats and count lines accurately (LF, CRLF, CR).
- Fix each parser bug in `MediaMetadataProbe.cs` and cover every single one with focused
  byte-array tests in `tests/MediaMetadataProbeTests.cs`.

---

### M2.3 — FilePreviewService & RomHeaderParser Fixes

**Problem**:
- `FilePreviewService.LoadRomPreview` / `LoadRomPreviewFromStream` (`1018,1043`) only read
  512 bytes, making SNES (`0x7FC0`/`0xFFC0`) and SMS/GG (`0x7FF0`) headers unreadable.
- `RomHeaderParser.TryParseGenesis` (`222-246`) reads every second byte (`i * 2 + 1`)
  instead of contiguous 1-byte ASCII at `0x120`; `ExtractAscii` (`433-460`) skips `0x00`
  instead of terminating on null; `.smc` is missing from extension table.
- `FilePreviewService.cs`: `.webp` is listed in `TextExtensions` (`214`); single `ReadAsync`
  calls (`548,623,1044,1247`) can truncate network/archive streams; `GetFileTypeLabel` (`1244`)
  doesn't null-check `Win32FileStream.OpenRead`; `SoftwareBitmap` leaks when `dispatcher == null`
  (`695`); `PdfPage` isn't disposed (`757-805`).

**Design / Fix**:
- Increase ROM header probe read to `65536` bytes (`0x10000`, sufficient for LoROM + HiROM +
  512-byte copier header); add a `ReadUpToAsync(Stream, byte[], int, CancellationToken)` loop;
  fix `RomHeaderParser` and add unit tests for Genesis, SNES, SMS/GG, null termination, and `.smc`.

---

### M2.4 — Navigation Races, Fullscreen Media, Gamepad & Dispatcher Safety

**Problem**:
- `ColumnNavigator` pushes `_current` onto `_history` before async load/prompt completes
  (`410,686,1180`) and never rolls back on cancellation; multiple history pushes drop
  `AllEntries`, `IsPortal`/`Portal*`, `IsNetwork`/`Network*`, and `NetworkProtocol`.
- Multiple preview/media/PDF async flows apply results without re-checking their
  generation token (`ColumnNavigator.cs:1898,1995,2248`, `MillerColumnsPage.Preview.cs:132,198,512,571`,
  `MillerColumnsPage.Media.cs:1409,1710,1735,1860`, `MediaPreviewControl.xaml.cs:523,559,953`,
  `PdfFullScreenOverlay.xaml.cs:185-246`).
- Fullscreen video stacks `MediaOpened`/`MediaEnded` across video switches
  (`MillerColumnsPage.Media.cs:85,132,247,447`), seeks before `MediaOpened` (`line 88`),
  and assumes external subtitle indices align 1:1 with `TimedMetadataTracks` (`345-355`).
- `GamepadInputService`: `RefreshGamepad()` mutates state from MTA `GamepadAdded`/`Removed`
  threads; `Start()` can leak duplicate `PollLoop` threads; held flags aren't cleared on
  `Stop()`/`RefreshGamepad()`; shoulder seek, stick scroll, and `OnTriggerHeld` hardcode
  33ms / 16ms instead of real elapsed time.
- `App.OnTaskSchedulerUnobservedException` (`App.xaml.cs:47`) and `MillerColumnsPage`
  event handlers (`416-463,521`) touch XAML controls without marshaling to `Dispatcher`.

**Design / Fix**:
- Commit `_history.Push` only after async load succeeds (or push a complete `ColumnState`
  snapshot and pop/restore on cancel/failure).
- Guard every async UI assignment with `if (gen != _generation) return;`.
- Unsubscribe `MediaOpened` + `MediaEnded` before attaching in fullscreen video, store
  `TimedMetadataTrack` references explicitly for subtitle selection, and use a monotonic
  counter to cancel stale OSD `fadeOut.Completed` callbacks.
- Use `Stopwatch` elapsed ms for cooldown/acceleration math in `GamepadInputService` and
  `OnTriggerHeld`, marshal `RefreshGamepad` / `ControllerConnectedChanged`, and stop
  previous `PollLoop` via `CancellationToken` before starting a new one.
- Marshal all cross-thread UI callbacks through `Dispatcher.RunAsync` (checking
  `Dispatcher.HasThreadAccess`).
