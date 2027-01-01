---
layout: default
title: Performance & Quality Remediation Plan
---
# Performance & Quality Remediation Plan

Comprehensive, evidence-based audit and modular remediation plan for **X-Files**
(baseline: `v1.8.0.1527`, 517 passing / 12 skipped desktop unit tests).

Status: **Planned** — ready to execute module by module (`M1` through `M8`).
Single source of truth for progress and session handoffs: [`IMPLEMENTATION.md`](IMPLEMENTATION.md).

---

## Goals

1. **Eliminate data-loss, corruption, and hang bugs** across local I/O, archives,
   text editor, network providers, and native chiptune decoding.
2. **Cut Xbox RAM spikes and 60fps stutter** (image/PDF decoding, Win2D post-process
   leaks, conflicting `NoGCRegion` + forced Gen2 GC, XAML layout thrashing).
3. **Speed up real-world Xbox navigation and transfers** (unified `NativeFs` volume
   caching, `FindExInfoBasic`, O(children) archive index, WebDAV/FTP session reuse,
   deferred overlay loading).
4. **Harden security, lifecycle, and Release builds** (TLS validation, `PasswordVault`
   for Device Portal, dead secret codegen removal, `Default.rd.xml`, build config).

---

## Doc Map

| Doc | Purpose |
|---|---|
| `README.md` | This file — overview, module map, handoff protocol |
| `PLAN.md` | Architecture of the 8 modules, dependency graph, impact matrix, scope boundaries |
| `IMPLEMENTATION.md` | Master checklist (`M1`–`M8` + stages), verification gates, session Done notes |
| `M1-M2-CORE-BUGS.md` | Technical specs for **M1** (FileSystem & Archives) and **M2** (UI, Properties & Metadata) |
| `M3-M4-MEDIA-GPU-RAM.md` | Technical specs for **M3** (Audio, GC & Visualizers) and **M4** (Xbox RAM & UI Responsiveness) |
| `M5-M6-IO-UI-NETWORK.md` | Technical specs for **M5** (I/O, Archive & UI Perf) and **M6** (Network & Device Portal) |
| `M7-M8-NATIVE-SECURITY-BUILD.md` | Technical specs for **M7** (Native RetroAudio C++) and **M8** (Security, Lifecycle & Build) |

---

## Module Overview

| Module | Theme | Stages | Primary Risk / Impact |
|---|---|---|---|
| **M1** | FileSystem & Archive Correctness | `M1.1`–`M1.5` | Low risk · Critical data-safety fixes |
| **M2** | UI, Navigation, Properties & Metadata Bugs | `M2.1`–`M2.4` | Low–Med risk · Fixes visible user bugs & UI races |
| **M3** | Audio Pipeline, GC & Visualizer GPU/FPS | `M3.1`–`M3.3` | Medium risk · Massive FPS & stutter gains |
| **M4** | Xbox RAM & UI Frame Responsiveness | `M4.1`–`M4.3` | Low–Med risk · Eliminates OOM spikes & layout thrash |
| **M5** | Filesystem, Archive & UI Navigation Perf | `M5.1`–`M5.3` | Medium risk · Faster USB/archive/scroll/startup |
| **M6** | Network Reliability, Pooling & Device Portal | `M6.1`–`M6.3` | Medium risk · Fixes WebDAV/FTP/SMB/SFTP/Portal |
| **M7** | Native `RetroAudio.dll` C++ Fixes & P/Invoke | `M7.1`–`M7.2` | Medium risk · Requires `cl.exe` native rebuild |
| **M8** | Security, Lifecycle Hygiene & Build Config | `M8.1`–`M8.3` | Low–Med risk · Security hardening & Release perf |

---

## Session Handoff Protocol

This plan is explicitly structured so any developer or agent session can execute
**one module (or one stage)** cleanly and hand off to the next session with zero
context loss.

### Starting a session

1. Read `IMPLEMENTATION.md` to find the next `[ ]` or `[~]` module/stage.
2. Read **only** the matching module spec file (e.g., `M1-M2-CORE-BUGS.md` for `M1`).
3. Confirm `git status` is clean (or inspect staged changes from a prior stage).
4. Mark the active stage `[~]` in `IMPLEMENTATION.md`.

### During implementation

Follow all project rules in `AGENTS.md`:
- **English only** for all code, comments, docs, and commit messages.
- **Explicit `.csproj` includes**: any new `.cs` file in `XFiles/` must be added to
  `XFiles/XFiles.csproj`; any pure logic helper should be linked into `tests/XFiles.Tests.csproj`.
- **Log everything** via `Log.Info/Dbg/Verb/Warn/Err` with `ClassName.Method:` prefixes.
  Never swallow exceptions silently.
- **No default Fluent chrome**: keep `BladeTheme.xaml` templates for any UI changes.
- **Never commit or push** without explicit user request.

### Verification gate (required before marking a stage `[x]`)

```powershell
# 1. Desktop unit tests (net8.0 MSTest)
dotnet test tests/XFiles.Tests.csproj

# 2. Full UWP x64 build (VS2026 MSBuild — restore first if NuGet packages are missing)
& "C:\Program Files\Microsoft Visual Studio\18\Community\MSBuild\Current\Bin\MSBuild.exe" "XFiles.sln" /p:Configuration=Debug /p:Platform=x64 /t:Restore,Build /v:minimal
```

> [!NOTE]
> Remember that MSBuild's `PreBuildEvent` increments `build_counter.txt`, `version.txt`,
> and `XFiles/Package.appxmanifest`. Keep or revert those counter bumps according to the
> user's commit workflow.

### Closing a session (Handoff checklist)

1. Check off completed tasks (`[x]`) in `IMPLEMENTATION.md`.
2. Fill in the module's **Done / Handoff Note** with:
   - What changed (files + test count delta).
   - Any behavioral trade-offs, deferred edge cases, or hardware checks needed on Xbox.
   - Exact next stage to pick up (`Next: M?.?`).
3. Report test + build verification results to the user and wait before committing.
