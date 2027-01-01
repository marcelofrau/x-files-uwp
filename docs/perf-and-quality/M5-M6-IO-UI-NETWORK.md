---
layout: default
title: Modules M5 & M6 — I/O, UI & Network Performance Specs
---
# Modules M5 & M6 — I/O, UI & Network Performance Specs

Technical reference for executing **M5** (Filesystem, Archive & UI Navigation Performance)
and **M6** (Network Reliability, Pooling & Device Portal). Track status in
[`IMPLEMENTATION.md`](IMPLEMENTATION.md).

---

## M5 — Filesystem, Archive & UI Navigation Performance

### M5.1 — Unified NativeFs Volume Backend Caching & FindExInfoBasic

**Problem**:
- `FileOperations.cs` compatibility wrappers (`100-178`: `MoveFileCompat`, `DeleteFileCompat`,
  `RemoveDirectoryCompat`, `CreateDirectoryCompat`, `GetFileAttributesExCompat`,
  `FindFirstCompat`, `SetFileAttributesCompat`) and `DirectoryStatsCalculator.cs` (`136-152`)
  always try `*FromAppW` first without checking `NativeFs.PreferredBackend(path)`. On Xbox
  volumes where `*FromAppW` returns `AccessDenied`, each denied call incurs ~210ms latency
  on every file/folder.
- `TextEditorService.cs` (`345,396`), `Id3Tag.cs` (`47`), `SubtitleDetector.cs` (`72`),
  `PortalBrowser.cs`, and `FileOperations.CheckWritable` (`397-427`) bypass `NativeFs`
  completely (failing on volumes requiring plain Win32).
- `NativeFs.OpenFile` / `TryEnumerate` retry fallback backends even on `ERROR_FILE_NOT_FOUND` (2)
  or `ERROR_PATH_NOT_FOUND` (3).
- `NativeFs.FileExists` (`382`) calls blocking `StorageFile.GetFileFromPathAsync(path).GetAwaiter().GetResult()`,
  which is invoked from UI/navigation code (`ColumnNavigator.cs:2408`, `GamelistParser.cs:254`).
- `FindExInfoStandard` (0) is used everywhere instead of `FindExInfoBasic` (1), forcing NTFS/FAT
  to compute unused 8.3 short filenames for every directory entry.
- `FilePreviewService.GetPreviewAsync` (`367-429`) and `Id3Tag.ReadFromFile` (`145-169`)
  open the same file twice; `TextEditorService.LoadAsync` (`89`) reads >4 MB files fully into
  RAM before rejecting them; `GamelistParser.ParseAsync` (`50-52`) buffers the entire XML
  into a `MemoryStream` synchronously on the caller's thread.

**Design / Fix**:
- Expose `NativeFs.IsPlainPreferred(path)` / helper wrappers so `FileOperations`,
  `DirectoryStatsCalculator`, `TextEditorService`, `Id3Tag`, `SubtitleDetector`, and
  `CheckWritable` honor the per-volume cached backend (and update `RememberBackend` on fallback).
- Short-circuit `NativeFs` fallback on `ERROR_FILE_NOT_FOUND` (2) / `ERROR_PATH_NOT_FOUND` (3) /
  `ERROR_INVALID_DRIVE` (15) / `ERROR_BAD_NETPATH` (53) — fallback only on access/privilege
  errors (`ERROR_ACCESS_DENIED` = 5, `ERROR_PRIVILEGE_NOT_HELD`, etc.).
- Remove blocking WinRT call from synchronous `NativeFs.FileExists` (check `FromApp` + `Plain`
  only; add `FileExistsAsync` if WinRT fallback is needed off-UI-thread) and switch
  `FindExInfoStandard` → `FindExInfoBasic` (1).
- Pass file size from a single open handle in `FilePreviewService` and `Id3Tag`; check
  file size before reading in `TextEditorService.LoadAsync`; run `GamelistParser.ParseAsync`
  on `Task.Run` streaming directly from `NativeFs.OpenReadStream`.

---

### M5.2 — Archive Indexing, LRU Cache & Extraction/Zip Buffer Reuse

**Problem**:
- `ArchiveBrowser.ListEntriesCore` (`136-205`) scans all entries/dirs and allocates
  `GetParentPath`/`GetFileName` substrings on every subfolder click; `ComputeSubtreeStats`
  (`240-269`) bypasses `ArchiveIndex` and re-enumerates `archive.Entries`.
- `_archiveCache` / `_indexCache` grow unbounded, pinning open `Win32FileStream` handles
  and full entry indexes for every archive visited during the session.
- `ExtractCoreAsync` (`FileOperations.cs:1765`) and `ExtractFileAsync` (`2007`) allocate
  `new byte[1MB]` (LOH) per entry, and `ExtractCoreAsync` (`1690-1703`) opens and parses
  the archive twice when `preScanSizes` is true.
- `CreateZipAsync` (`2331-2475`) opens and holds *all* source file handles simultaneously
  in `openStreams` until `SaveTo` finishes, and walks the directory + stats every file twice.

**Design / Fix**:
- Inside `ArchiveIndex`, pre-build `Dictionary<string, List<ArchiveEntryInfo>> ChildrenByParent`
  once on open so subfolder navigation is O(children) with zero substring allocations, and
  compute subtree stats directly from `ArchiveIndex`.
- Cap `_archiveCache` at ~6 open archives with LRU eviction (disposing evicted `IArchive`
  + backing stream cleanly under `_lock`).
- Rent a single 1 MB buffer from `ArrayPool<byte>.Shared` across the entire extraction loop,
  and reuse the already-open `IArchive` instance instead of reopening after `preScanSizes`.
- In `CreateZipAsync`, use `System.IO.Compression.ZipArchive` (or stream-per-entry writer)
  so only **one** source file handle is open at a time, computing total bytes in a single
  initial directory pass.

---

### M5.3 — UI Startup, List Scrolling & Metadata Cache Performance

**Problem**:
- `EntryViewModel.Icon` (`ColumnListView.xaml.cs:298-327`) returns a `string` URI; UWP
  `ImageSourceConverter` allocates a new `BitmapImage` per scrolled row instead of sharing
  cached instances (~40 static icons total). `MillerColumnsPage.Preview.cs` / `Media.cs`
  also allocate new `BitmapImage`s on every preview/OSD update.
- `MillerColumnsPage.xaml` eagerly instantiates 26 dialogs/overlays at cold start
  (including 2 `WebView` controls), keeps an unused `FsAudioPlayer` (`MediaPlayerElement`),
  and leaves `ProgressRing IsActive="True"` inside collapsed panels.
- `ColumnNavigator.cs:542,1647,2673,2777` run synchronous `FileInfo` and local
  `ArchiveBrowser.ListEntries` on the UI thread; `CurrentList_SelectionChanged` (`Preview.cs:875`)
  calls `HideAllPreviewPanels()` eagerly before debounce.
- `MetadataCache.cs`: `Lazy<Task<SQLiteAsyncConnection>>` caches startup failure forever
  (`18-43`); check-then-insert races on unique keys (`96,224,329,419`); `PruneLibRetroCacheAsync`
  (`447`) deletes rows one-by-one; `SetAsync` (`200-218`) drops `CoverUrl` when `CoverArtBytes`
  exists; `GetAsync` (`181`) discards stored `Source`/`ReleaseMbid`; `MetadataGuesser` (`64,117`)
  rewrites already-cached album cover BLOBs and skips cached album art when offline.
- `DeezerProvider.cs` / `MusicBrainzProvider.cs`: default 100s `HttpClient.Timeout`,
  undisposed `HttpResponseMessage`, `DeezerProvider` copy-paste `MatchSource.MusicBrainz` +
  `ReleaseMbid = dzAlbum` (`213`), inline uncompiled regexes and 2D Levenshtein arrays.

**Design / Fix**:
- Add a UI-thread `Dictionary<string, BitmapImage>` icon cache (~40 entries) for
  `EntryViewModel.IconImage` (or return cached `ImageSource`) and reuse `BitmapImage` on
  preview/OSD panels when URI is unchanged.
- Add `x:Load="False"` to rarely-opened overlays (`TextEditorOverlay`, `UrlDownloadOverlay`,
  dialogs) and materialize them on first `Show()` via `FindName(...)`; remove dead
  `FsAudioPlayer`; toggle `ProgressRing.IsActive` alongside `Visibility`.
- Offload `FileInfo` and local `ArchiveBrowser.ListEntries` to `Task.Run` in `ColumnNavigator`.
- Fix `MetadataCache` (resettable init task on fault, `InsertOrReplaceAsync`, single SQL
  `DELETE` prune, preserve `Source`/`ReleaseMbid`/`CoverUrl`, log catches) and harden
  `DeezerProvider`/`MusicBrainzProvider` (`Timeout = 15s`, `using response`, shared fuzzy
  matcher helper with static compiled regexes + 2-row Levenshtein).

---

## M6 — Network Reliability, Pooling & Device Portal

### M6.1 — WebDAV Write Fix, Stream Safety & Session Pooling

**Problem**:
- `WebDavWriteStream.cs:27-91` opens its temp file with `FileOptions.DeleteOnClose`,
  disposes it on L68 (immediately deleting it), then attempts to reopen it in `UploadSync()`
  (always throwing `FileNotFoundException`, swallowed by `Dispose`). Skips 0-byte uploads,
  blocks with `.GetAwaiter().GetResult()`, lacks `_disposed` guard and `base.Dispose`.
- `WebDavSession.OpenReadAsync` (`215-222`) disposes `HttpResponseMessage` before returning
  `WebDavReadStream`. `WebDavReadStream` ignores `isPartialResponse` (`36`, corrupting seeks
  when server returns `200 OK`) and blocks sync-over-async in `EnsureResponseOpen` (`125,140`).
- `WebDavSession` leaks `HttpRequestMessage`/`HttpResponseMessage` on error paths across
  all methods, miscomputes custom HTTPS port scheme (`41-42`), fails to URL-encode child
  names (`434,472`), and doesn't handle full-URI `<d:href>` / malformed XML (`124-149`).
- `WebDavBrowser.cs` creates & disposes a new `WebDavSession` + `HttpClient` on every
  single operation (socket exhaustion + repeated TLS handshakes).

**Design / Fix**:
- Remove `FileOptions.DeleteOnClose`; close temp file, upload (including 0-byte files),
  then delete temp file in `finally`. Provide `CommitAsync(CancellationToken)` called by
  `NetworkCopyService` before `Dispose` so there is no sync-over-async on the happy path.
- Transfer `HttpResponseMessage` ownership to `WebDavReadStream` (dispose in `WebDavReadStream.Dispose`);
  set `CanSeek` based on `206 Partial Content` / `Accept-Ranges: bytes`.
- Pool `WebDavSession` (owning one `HttpClient`) per canonical server URL in `WebDavBrowser`
  with clean eviction in `Disconnect` / `DisconnectAll`.

---

### M6.2 — RemoteStream, SMB, FTP & SFTP Reliability + Pooling

**Problem**:
- `RemoteStream.ReadOperation` (`127-185`): `Task.Run(RunAsync)` races with caller setting
  `Completed` (can hang WinRT `MediaPlayer` forever); `Cancel()` is a no-op; `Dispose`/
  `Size`/`Position` don't lock `_gate`; allocates two buffers (`new byte[_count]` +
  `new byte[total]`) on every read.
- `SmbSession.cs`: `EnsureConnectedAsync` checks outside `_gate` (leaks `SMB2Client`);
  single `_fileStore` disconnects open streams on share A when touching share B (`478-492`);
  `Task.Delay(timeoutMs)` (`619`) is never cancelled; `SmbReadStream` (`52-54`) casts
  `MaxReadSize` to `int` without clamp; `SmbWriteStream` (`58`) allocates per chunk.
- `SftpSession.cs`: `EnsureConnectedAsync` has no lock; `Disconnect` doesn't call `Dispose()`;
  `RenameFileAsync` (`277`) uses Windows `Path.GetDirectoryName` on POSIX paths; user
  cancellation (`352-375`) triggers `Invalidate()` (destroying pooled SSH session) and throws
  `TimedOut`.
- `FtpBrowser.cs` / `FtpSession.cs`: creates a new TCP+TLS+login session per operation;
  `JoinRemote` (`527`) drops leading `/` for root files; `_operationLock.WaitAsync()` omits
  `ct`; `Protocol` always returns `Ftp` even for `Ftps`; `TestConnectionAsync` persists
  auto-upgrade for unsaved `Id == 0`; `FtpVerboseLogger` (`792`) leaks passwords with spaces;
  `FtpReadStream.EnsureData` (`642,650`) blocks sync-over-async.
- `NetworkProviderFactory.Clear()` (`60`) passes an empty `NetworkServerConfig` so SMB and
  SFTP pools disconnect nothing. `NetworkServerManager` fetches `PasswordVault` on every op
  and has `.Trim()` / null-password edge cases (`141,236`).

**Design / Fix**:
- In `RemoteStream.ReadOperation`: synchronize `Completed` setter with completion flag
  under a lock so setting `Completed` after completion invokes the callback asynchronously
  immediately; wire a `CancellationTokenSource` to `Cancel()`; write directly into caller's
  `IBuffer` (or reuse single buffer without second copy when `total == _count`).
- In `SmbSession`: lock connect/disconnect/invalidate; maintain `Dictionary<string, ISMBFileStore>`
  keyed by share name; link a timeout CTS cancelled on completion.
- In `SftpSession`: lock connect; compute parent via `NetworkPathUtil`; link timeout CTS
  separately from caller `ct` so caller cancellation throws `Cancelled` without invalidating
  the pooled session.
- In `FtpBrowser`: pool idle `FtpSession` per canonical URL (reconnecting transparently if
  dropped), fix `JoinRemote` / `Protocol` / `SanitizePassword` / `WaitAsync(ct)`.
- Add `DisconnectAll()` to `INetworkFileSystemProvider` (called by `NetworkProviderFactory.Clear()`)
  and optional `long? knownSize = null` to `OpenReadAsync` to save extra `SIZE`/`HEAD` round trips.

---

### M6.3 — DevicePortal, PortalCache, DownloadService & FileShareService

**Problem**:
- `DevicePortalService.cs`: `ProbeCoreAsync` (`162-164`) probes HTTP even after HTTPS
  succeeds (downgrading `_baseUrl`); `CreatePortalClient(useTls: false)` (`302`) passes
  `filter = null` to `new HttpClient(filter)` (`ArgumentNullException`); `EnsurePortalClient`
  (`482`) is unlocked; `SendWriteWithCsrfAsync` (`603`) leaks `req`; `MultipartUploadStream`
  (`952`) never disposes `_file`; `Log.Verb` (`523`) logs up to 4 KB of raw app file payloads;
  `DownloadPortalFileAsync` (`819`) allocates `new byte[1MB]` per chunk.
- `PortalCache.EnsureAsync` (`83-118`) holds global `Gate` across the entire HTTP download,
  blocking all cache reads/clears; `EvictLocked` (`172`) re-stats files via `FileInfo`.
- `PortalBrowser.UploadLocalToPortalAsync` (`321-354`) POSTs `CreatePortalFolderAsync` for
  every ancestor of every uploaded file (N×depth redundant HTTP calls) and uses `System.IO`.
- `DownloadService.cs` duplicates `DownloadHelpers.cs`, leaks `request`/`resp`, overwrites
  after 99 collisions, doesn't block reserved Windows names, and ignores `DeleteFileFromAppW`
  return value.
- `FileShareService.cs`: default 100s timeout on `HttpClient`, unchecked `IsSuccessStatusCode`,
  undisposed `resp`, 1-second timestamp temp zip collision, empty catches.

**Design / Fix**:
- Fix `DevicePortalService` probe break, non-null `HttpBaseProtocolFilter` / default `new HttpClient()`,
  lock client creation, dispose `req` & `_file`, remove raw payload logging (log byte length
  + status only), and reuse a single download buffer.
- Refactor `PortalCache` to hold `Gate` only for dictionary lookup/commit and store
  in-flight `Task<string>` per cache key + cached file sizes.
- Track a `HashSet<string> createdDirs` during `PortalBrowser.UploadLocalToPortalAsync`.
- Delegate `DownloadService` URL/filename helpers directly to `DownloadHelpers` and fix
  disposal, collisions, and timeouts in both `DownloadService` and `FileShareService`.
