---
layout: default
title: Modules M7 & M8 — Native C++, Security & Build Specs
---
# Modules M7 & M8 — Native C++, Security & Build Specs

Technical reference for executing **M7** (Native `RetroAudio.dll` C++ & P/Invoke) and
**M8** (Security, Lifecycle Hygiene & Build/Release Config). Track status in
[`IMPLEMENTATION.md`](IMPLEMENTATION.md).

---

## M7 — Native `RetroAudio.dll` C++ Fixes & P/Invoke

### M7.1 — `retroaudio.cpp` Bugs, Leaks & Scratch Buffer Reuse

**Problem**:
1. **PSF/USF `uncompress()` buffer too small (`retroaudio.cpp:338-355`)**:
   - Allocates `progSize + 1` bytes — `progSize` is the *compressed* length from the PSF
     header. Any compressed program smaller than its uncompressed size fails with
     `Z_BUF_ERROR` and leaks `out->reserved` on the early `return 0;`.
2. **`RA_Render` stereo sample count bug (`retroaudio.cpp:752`)**:
   - Calls `gme_play(h->gme, n, pcm + frames * 2); frames += n;` — `gme_play` expects
     `n * 2` (total stereo samples, as `RA_RenderFrames` does at line 885). Half of every
     8192-frame chunk is left unwritten.
3. **Memory leaks & missing handling**:
   - `RA_GetTrackTitle` (`724-733`) leaks `openmpt_module_get_subsong_name()` (missing
     `openmpt_free_string(name)`).
   - `RA_Open` (`612`) leaks `errMsg` from `openmpt_module_create_from_memory2` on error.
   - `RA_GetDurationSec` (`686-691`) ignores `track` for `BACKEND_OPENMPT`.
   - `ra_open_usf` (`454`) passes `baseDir` to `_snprintf` without a `NULL` check.
   - `ra_psf_parse` (`346-369`) does not strip `\r` from CRLF `[TAG]` lines and matches
     tag names case-sensitively.
4. **Per-chunk heap churn & thread-owned lock UB**:
   - `RA_RenderFrames` (`794,924`) calls `calloc(n + 1024, 4 * sizeof(int16_t))` + `free`
     (~73 KB) on every streaming chunk for PSF.
   - `g_raSessLock` (`SRWLOCK`, `44-52,567,650`) is acquired in `RA_Open` and released in
     `RA_Free`. On Windows, `SRWLOCK` is thread-owned — releasing on a different thread is UB.

**Design / Fix**:
- Replace `uncompress()` in `ra_psf_parse` with a streaming `inflateInit` / `inflate` /
  `inflateEnd` loop growing the output buffer (with a sane cap, e.g. 64 MB) and freeing
  `out->reserved` on failure; trim `\r` and compare tag keys with `_strnicmp`.
- Change `RA_Render` line 752 to `gme_play(h->gme, n * 2, pcm + frames * 2)`.
- Free OpenMPT strings (`openmpt_free_string`), select subsong before querying duration in
  `RA_GetDurationSec`, guard `baseDir != NULL` in `ra_open_usf`.
- Store a reusable `int16_t* psfScratch` + `size_t psfScratchCap` on `RA_Handle`, freed in
  `RA_Free`.
- Replace `SRWLOCK` with a lazily initialized Win32 `CreateSemaphoreW(NULL, 1, 1, NULL)`
  (not thread-owned, safe across ThreadPool threads).
- Rebuild `RetroAudio.dll` using `XFiles/Native/build-native.ps1` (MSVC `cl.exe`, x64).

---

### M7.2 — `RetroAudioPlayer.cs` UTF-8 Marshaling & Concurrency

**Problem**:
- `RetroAudioPlayer.cs:139,157,673` marshals `baseDir` as `[MarshalAs(UnmanagedType.LPStr)]`
  (ANSI) and `RA_GetTrackTitle` via default ANSI `StringBuilder`, while `retroaudio.cpp`
  decodes `baseDir` as UTF-8 (`CP_UTF8`). Non-ASCII folder paths break `.psflib`/`.usflib`.
- `GetOrStartRenderTask` (`358-382`) updates `_inflightRenders`, `_inflightCancels`, and
  `_renderProgress` non-atomically; a cancelled task's `ContinueWith` can remove a newer
  replacement task's entry, and `CancellationTokenSource` objects are never disposed.
- `ScanWavSilenceRuns` (`463`) re-reads up to 30s (~5.3 MB) of WAV from disk synchronously
  while still holding the native session lock, stalling the next track.
- `Log.Warn` at `825` passes `ex` into `{Path}`.

**Design / Fix**:
- Encode `baseDir` with `Encoding.UTF8.GetBytes(baseDir + "\0")` (`byte[]` parameter) and
  decode `RA_GetTrackTitle` from a `byte[]` buffer using `Encoding.UTF8.GetString`.
- Consolidate inflight state into a single `InflightRender` object (`Task`, `CTS`, `Progress`)
  stored in a locked dictionary, removing only if `ReferenceEquals(current, entry)` and
  disposing `CTS` on completion.
- Release the native `RA_Handle` (and session semaphore) **before** running `ScanWavSilenceRuns`,
  or track trailing silence directly in memory while writing PCM chunks (zero re-read!).

---

## M8 — Security, Lifecycle Hygiene & Build Config

### M8.1 — Security Hardening (Credentials, TLS & HostKeyTrustStore)

**Problem**:
1. **Dead credential codegen**: `XFiles/XFiles.csproj:253` compiles `DevPortalSecrets.g.cs`
   (generated from `.env` by `PreBuildEvent` at line 827) even though zero references exist
   anywhere in `XFiles/` — baking developer credentials into built binaries.
2. **Plaintext Device Portal credentials in SQLite**: `XFilesSettings.cs:69-79` writes
   `PortalUser`/`PortalPass` to `AppSettingEntry` in `metadata.db` instead of `PasswordVault`.
3. **Unconditional TLS bypass**: `FtpSession.cs:131` (`ValidateAnyCertificate = true`) and
   `WebDavSession.cs:36` (`ServerCertificateCustomValidationCallback = (...) => true`)
   accept any certificate silently (MITM vulnerability).
4. **`HostKeyTrustStore.cs` (`18,42,68,92,94`)**: unlocked `_trusted` dictionary,
   case-insensitive comparison on Base64 SHA-256 fingerprints, non-atomic `File.WriteAllText`,
   and empty `catch` blocks.

**Design / Fix**:
- Remove `<Compile Include="DevPortalSecrets.g.cs" />` and the `generate-devportal-secrets.ps1`
  invocation from `XFiles.csproj` `PreBuildEvent` (keep `.gitignore` entry as safety net).
- Store Device Portal credentials in `PasswordVault` (resource e.g. `"xfiles://device-portal"`),
  with a one-time migration on read that moves any legacy SQLite `PortalUser`/`PortalPass`
  values into `PasswordVault` and deletes the plaintext rows.
- Add `bool TrustUntrustedCert` (or SHA-256 cert fingerprint pinning, mirroring SFTP's
  `HostKeyDialog` TOFU flow) to `NetworkServerConfig` / `NetworkServerEntry`, defaulting to
  strict OS TLS validation for FTPS and WebDAV.
- Lock `HostKeyTrustStore`, switch fingerprint match to `StringComparison.Ordinal`, write
  via temp file + move, and log errors.

---

### M8.2 — Lifecycle, Logging & XAML Hygiene

**Problem**:
- `XFiles/Log.cs`:
  - `ReadFileWin32` (`226`) reads from offset `0` up to 4 MB — once `xfiles.log` exceeds
    4 MB, LogsPage and Share show the oldest entries and drop recent logs.
  - `ReadFileGzWin32` (`256`) truncates compressed `.gz` input at 4 MB (corrupting decompression).
  - `GetAllSessionsContent` (`342`) compares `string.Length` (UTF-16 chars) against byte budget.
  - `CloseAndFlush()` (`350`) is unsynchronized and never called in `App.OnSuspending` (`App.xaml.cs:386`).
  - Empty `catch { }` blocks at `Log.cs:95,111,125,138,141,294,298,302`.
- `MillerColumnsPage.OnUnloaded` (`144-175`) omits several event unsubscriptions, doesn't
  release `_displayRequest`, doesn't stop 5 timers in `StopAllTimers()`, and leaves
  `App.GamepadInput.ActiveNavigable` / `FtpSession.TraceSink` attached.
- Multiple overlays replace `_cts` without disposing previous instances (`RomCover.cs` also
  uses a `static` `_coverArtCts` disposed from an instance method); `App.xaml.cs` leaks
  `_bootChimePlayer`/`MediaSource`/`stream` and lacks `Children.Count > 0` & duplicate
  `BackRequested` guards.
- Default Fluent chrome remains in `MillerColumnsPage.xaml` (`AboutOverlay` `<HyperlinkButton>`
  at `1806,1820` and `ErrorOverlay` `<Button>` at `1974-2005`).
- Verified dead/duplicate code: `ColumnNavigator._previewCts`, `FsAudioPlayer*`, duplicate
  `FormatSize` / `UploadToGofile`, unused `FileOperations` P/Invokes.

**Design / Fix**:
- In `Log.cs`: seek to `Math.Max(0, fileSize - MaxLogBytes)` to read the **tail** of active
  logs; decompress `.gz` streaming with an *uncompressed* tail/cap rather than capping raw
  compressed bytes; guard `CloseAndFlush()` with a lock and call it from `App.OnSuspending`.
- Complete `OnUnloaded` + `StopAllTimers()` cleanup, replace `static _coverArtCts` with
  instance field, introduce a helper `ReplaceCts(ref CancellationTokenSource field)` across
  overlays, dispose boot chime resources on `MediaEnded`, and style `AboutOverlay`/`ErrorOverlay`
  buttons via `BladeTheme.xaml`.

---

### M8.3 — Build & Release Configuration

**Problem**:
- `XFiles/XFiles.csproj`:
  - Line 31: `<UseDotNetNativeToolchain Condition=" '$(Configuration)' == 'Release' ">false</UseDotNetNativeToolchain>`
    ships Release builds without .NET Native compilation (slower runtime & startup).
  - Line 62: `<Optimize>true</Optimize>` is missing in Release.
  - Lines 53 & 63: `<NoWarn>;2008</NoWarn>` overwrites `$(NoWarn)` instead of appending.
  - Duplicate `<MinimumVisualStudioVersion>` (`4,17`) and duplicate `startmenu-logs-48.png` (`743-744`).
  - Hardcoded `<PackageCertificatePassword>dev</PackageCertificatePassword>` (`22`).
  - `PostBuildEvent` (`828`) sorts `AppPackages` directories lexicographically by name
    (mis-orders build `999` vs `1000`).
- `XFiles/Default.rd.xml` omits `SMBLibrary`, `FluentFTP`, and `Renci.SshNet` (must be
  added before re-enabling `.NET Native` in Release so reflection/serialization isn't trimmed).

**Design / Fix**:
- Clean all csproj anomalies, use `$(NoWarn);2008`, numeric version sort in `PostBuildEvent`,
  and `$(PackageCertificatePassword)` env var with `dev` local fallback.
- Add `SMBLibrary`, `FluentFTP`, and `Renci.SshNet` directives to `Default.rd.xml`, test a
  full `Release|x64` build with `<UseDotNetNativeToolchain>true</UseDotNetNativeToolchain>`,
  and validate SMB/FTP/SFTP/WebDAV/SQLite/SharpCompress on real Xbox hardware before
  locking it into Release CI.
