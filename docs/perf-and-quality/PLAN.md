---
layout: default
title: Performance & Quality Remediation — Master Plan
---
# Performance & Quality Remediation — Master Plan

## Scope & Principles

- **Evidence-only**: every item in `M1`–`M8` maps directly to a verified bug, leak,
  race condition, or measurable bottleneck found in the `v1.8.0.1527` codebase audit.
- **Preserve architecture & ADRs**: respects `docs/DECISIONS.md` (XAML + `BladeTheme`,
  Win2D only for visualizers, SharpCompress, SQLite metadata cache, `NativeFs` multi-backend).
- **Test-backed**: every pure-logic bug fix (`EncodingDetector`, `TextEditorService`,
  `MediaMetadataProbe`, `RomHeaderParser`, `ArchiveSubtreeStats`, `FileOperations` helpers,
  `NetworkUrl`/`NetworkPathUtil`, etc.) adds regression tests in `tests/XFiles.Tests.csproj`.
- **Small, reversible slices**: each stage (`Mx.y`) touches a tight set of files and leaves
  the solution green on both `dotnet test` and MSBuild `Debug|x64`.

### Out of Scope (tracked separately in `docs/ROADMAP.md`)

- New end-user features (JSON theme loader, hex dump preview, i18n, multiple gamepads).
- Major rewrite of `MillerColumnsPage` into external MVVM view-models (partials remain;
  we fix targeted coupling, leaks, and hot paths without risky structural rewrites).
- Rewriting `RetroAudio.dll` emulation cores (only bug fixes and buffer reuse in the
  `retroaudio.cpp` shim).

---

## Module Dependency Graph

Most modules are independent and can be tackled in priority order or reordered based on
what the user wants to test on Xbox next. Only a few soft dependencies exist:

```mermaid
flowchart LR
    M1["M1: FileSystem & Archive Bugs"] --> M5["M5: I/O, Archive & UI Perf"]
    M2["M2: UI, Props & Metadata Bugs"] --> M4["M4: Xbox RAM & UI Smoothness"]
    M3["M3: Audio, GC & Visualizer GPU"] --> M7["M7: Native RetroAudio C++"]
    M6["M6: Network & Device Portal"] --> M8["M8: Security, Lifecycle & Build"]
    M1 -. "NativeFs foundation" .-> M6
    M2 -. "Overlay/router cleanup" .-> M8
```

- **Start here**: `M1` and `M2` have zero dependencies and fix real data-corruption and
  broken-feature bugs.
- **Xbox smoothness sprint**: `M3` + `M4` can run independently of `M1`/`M2` if GPU/RAM
  smoothness on Xbox is the immediate priority.
- **I/O & Network throughput sprint**: `M5` builds cleanly on `M1`'s `NativeFs`/`ArchiveBrowser`
  fixes; `M6` can run in parallel with `M3`/`M4`/`M5`.
- **Native + Hardening**: `M7` needs MSVC `cl.exe` (`Native/build-native.ps1`); `M8` is
  best run last (or `M8.1` security items pulled forward anytime) before cutting the next
  release tag.

---

## Impact Matrix

| Module | Data Safety / Stability | Xbox RAM | GPU / Frame Pacing | Disk / Net Throughput | Security | Hardware Validation Needed |
|---|---|---|---|---|---|---|
| **M1** FileSystem & Archives | **Critical** | Medium | — | Low | High (Zip-slip) | USB drive ops + encrypted archive |
| **M2** UI, Props & Metadata | **Critical** | Low | Low | — | — | Editor save, Props dialog, Video FS |
| **M3** Audio, GC & Visualizers | High | High | **Critical** | — | — | Visualizers (Plasma/NightCity/Bloom) on Xbox |
| **M4** Xbox RAM & UI Smoothness | Medium | **Critical** | **High** | — | — | Large JPEG/PDF preview + VU meter |
| **M5** I/O, Archive & UI Perf | Medium | Medium | Medium | **Critical** | — | Large USB folder + 100MB+ archive |
| **M6** Network & Device Portal | **Critical** | Medium | — | **Critical** | Medium | Real SMB/FTP/SFTP/WebDAV + Portal |
| **M7** Native RetroAudio C++ | **Critical** | Low | — | Medium | — | PSF/USF/NSF/MOD playback on Xbox |
| **M8** Security, Lifecycle & Build | High | Low | Low | Medium (.NET Native) | **Critical** | Release build + FTPS/WebDAV/Portal |

---

## Recommended Execution Order

1. **Sprint 1 — Safety & Correctness**: `M1` → `M2`
2. **Sprint 2 — Xbox Smoothness & Memory**: `M3` → `M4`
3. **Sprint 3 — Speed & Network Stability**: `M5` → `M6`
4. **Sprint 4 — Native Polish, Security & Release**: `M7` → `M8`

Each module is sized for **1–2 focused sessions** (each numbered stage `Mx.y` fits
comfortably in a single session with tests and build verification).
