---
name: xbox-deploy
description: >-
  Build, deploy, launch, and inspect logs for X-Files (UWP) on an Xbox in Dev
  Mode via Device Portal (:11443), plus the cold-start verification checklist.
  Use when asked to deploy, install on the console, test on hardware, or pull
  console logs.
---

# Xbox deploy (X-Files)

## Build + Deploy

```powershell
# Build Release|x64 and deploy newest signed MSIX (+ all x64 dependencies) to Xbox
pwsh -NoProfile -File scripts/deploy-xbox.ps1 -Build

# Or Debug build, plus re-apply loopback exemption (for "User Folders" / Device Portal)
pwsh -NoProfile -File scripts/deploy-xbox.ps1 -Build -Configuration Debug -Liberate

# Deploy the most recently built package without rebuilding
pwsh -NoProfile -File scripts/deploy-xbox.ps1
```

`scripts/deploy-xbox.ps1` reads `XBOX_IP`, `XBOX_PORT` (default `11443`),
`XBOX_USER`, and `XBOX_PASS` from a gitignored `.env` at the repo root (falling
back to `DEV_PORTAL_USER` / `DEV_PORTAL_PASS`). Never commit `.env`.

`XFiles.csproj` auto-increments the 4th version component via
`tools/increment-version.ps1` on every build and generates
`XFiles/DevPortalSecrets.g.cs` from `.env`.

## Inspect console state & logs

```powershell
pwsh -NoProfile -File scripts/xbox.ps1 -Action status              # OS info, installed version, RAM
pwsh -NoProfile -File scripts/xbox.ps1 -Action logs -Lines 200     # tail LocalState\logs\xfiles.log
pwsh -NoProfile -File scripts/xbox.ps1 -Action logs -List          # list active & archived logs
pwsh -NoProfile -File scripts/xbox.ps1 -Action logs -Out logs/xbox.log
pwsh -NoProfile -File scripts/xbox.ps1 -Action stop                # terminate running app
pwsh -NoProfile -File scripts/xbox.ps1 -Action launch              # launch installed app
pwsh -NoProfile -File scripts/xbox.ps1 -Action liberate -Check     # check loopback exemption
```

## Cold-start verification checklist (the real test)

1. Close the app (`scripts/xbox.ps1 -Action stop`). In Xbox Dev Home, launch **X-Files** from the tile (no debugger attached).
2. Confirm drives enumerate (internal + external USB drives via `FindFirstFileExFromAppW`).
3. Confirm gamepad navigation: D-pad/stick across Miller columns, live preview (text, image, audio, video, ROM, archive), Y action sheet, B back (never exits unexpectedly).
4. If validating **User Folders** (Device Portal `LocalAppData`), run `-Liberate` after install (re-install clears the loopback exemption) and re-probe via About → Y.
5. Pull `LocalState\logs\xfiles.log` via `scripts/xbox.ps1 -Action logs` and verify no unhandled exceptions or warnings.
