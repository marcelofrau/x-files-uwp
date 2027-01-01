---
layout: default
title: Xbox Deploy
---
# Xbox Deploy

## Prerequisites

- **Xbox One / Xbox Series X|S** with Developer Mode enabled
- That's it. No Windows PC, no Visual Studio, no special tools.

## 1. Enable Developer Mode

1. Install the **"Dev Home"** app from Microsoft Store on your Xbox (in Retail mode).
2. Follow the registration flow (free Microsoft developer account).
3. Console restarts in Developer Mode. Dev Home shows your **IP address** and **pairing code**.

## 2. Get the Package

The `.appx` or `.appxbundle` package is provided in releases. Download it to a USB drive
or to a shared folder accessible from the Xbox browser.

## 3. Deploy via Device Portal

1. Open Xbox Dev Home → note the IP address and pairing code.
2. On any device (phone, tablet, PC) connected to the same network:
   Open browser → `https://<XBOX-IP>:11443`
3. Enter the pairing code when prompted.
4. Go to **Apps** → **Add** → select the `.appxbundle` file.
5. Install. The app appears in your Dev Mode app list.

## 4. Automated CLI Deploy (Developers)

With the Debug package running in the foreground, the app probe uses the same
authenticated Device Portal connection as the log tool:

```powershell
pwsh -NoProfile -File scripts/xbox.ps1 -Action probe -ProbeAction state
pwsh -NoProfile -File scripts/xbox.ps1 -Action probe -ProbeAction settings
```

Use `menu`, `settings`, or `back` to test overlays; `app-data`, `select-audio`,
`play`, `fullscreen`, `next`, and `previous` to test audio. `app-data` opens the
app's local folder from the root, and `select-audio` selects the first audio file
in the current folder. `accepted` means the app accepted the action; query
`state` separately to inspect the result of an asynchronous transition. The probe
reports UI and playback state without file names or credentials. It uses two
fixed files in `LocalState` through Device Portal; there is no additional LAN
listener. Use one client at a time. Release builds do not read probe requests.

For local dev loops, copy `.env.example` to `.env` (gitignored) and fill in your
console's IP and Device Portal credentials (`XBOX_IP`, `XBOX_PORT`, `XBOX_USER`,
`XBOX_PASS`).

```powershell
# Build Release|x64 and deploy MSIX + x64 dependencies via Device Portal (:11443)
pwsh -NoProfile -File scripts/deploy-xbox.ps1 -Build

# Debug build + automatically re-apply loopback exemption after install
pwsh -NoProfile -File scripts/deploy-xbox.ps1 -Build -Configuration Debug -Liberate

# Deploy the newest already-built package without rebuilding
pwsh -NoProfile -File scripts/deploy-xbox.ps1

# Inspect console status, installed version, RAM, and pull logs
pwsh -NoProfile -File scripts/xbox.ps1 -Action status
pwsh -NoProfile -File scripts/xbox.ps1 -Action logs -Lines 200
pwsh -NoProfile -File scripts/xbox.ps1 -Action logs -Out logs/xbox-xfiles.log
pwsh -NoProfile -File scripts/xbox.ps1 -Action stop
pwsh -NoProfile -File scripts/xbox.ps1 -Action launch
```

## 5. Deploy via xbHomebrewVault (Alternative)

If you have [xbHomebrewVault](https://github.com/vektorvamp xbHomebrewVault) or similar
homebrew installer:

1. Copy the `.appx` package to a USB drive.
2. On Xbox, open xbHomebrewVault → Install from USB.
3. Select the package → Install.

## 6. Required Capabilities

Already included in the manifest — no action needed:

```xml
<Capabilities>
  <rescap:Capability Name="broadFileSystemAccess" />
  <rescap:Capability Name="runFullTrust" />
</Capabilities>
```

These allow browsing external USB drives. Without them, the app can only see its own
sandbox folder.

## 7. Portal AppData Access

To let X-Files reach the console's Device Portal (and browse other apps'
`LocalAppData`), apply the loopback exemption after install and after reboot.
See [PORTAL-APPDATA.md](PORTAL-APPDATA.md) — manual SSH steps, helper scripts
in `tools/`, and the feature it unlocks.

## Troubleshooting

- **App doesn't appear in Device Portal** → Install the signing certificate first:
  Device Portal → Certificates → upload the `.cer` file.
- **Access Denied on drives** → Confirm Developer Mode is active (not Retail with sideload).
- **Gamepad not responding** → Make sure the app is in the foreground. Connect the
  controller before launching the app, or reconnect after launch.
