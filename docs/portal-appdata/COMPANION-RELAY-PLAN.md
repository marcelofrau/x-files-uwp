# Companion Relay Integration Plan — User Folders (AppData)

## Overview

Enable **X-Files** on Xbox Series X|S Developer Mode to access **User Folders** (`LocalAppData`, `DevelopmentFiles`) automatically via **XB Homebrew Vault's Companion Relay** (Desktop / Android `>= 3.0.0`) whenever direct loopback (`127.0.0.1:11443`) is unavailable.

### Why

- On Xbox OS, UWP loopback connections to `127.0.0.1:11443` are blocked by the console's WFP firewall unless `checknetisolation loopbackexempt` is applied over SSH — and that exemption is lost on every console reboot or app reinstall.
- **XB Homebrew Vault (PC / Android)** already connects to the console's Xbox Device Portal (`https://<xbox-ip>:11443`) over LAN and exposes a token-authenticated HTTP Relay (`TCP :8766`) with zero-config LAN discovery (`UDP :8767`).
- Routing X-Files' Device Portal calls through that Relay trades some network overhead (Xbox → Companion → Xbox Device Portal) for a **zero-SSH, zero-loopback-exempt, zero-credential-entry** UX that survives reboots and updates.

---

## Protocol Contract (to re-verify after Companion implementation)

Reference spec from sibling repo: `H:\Workspace\xb-homebrew-vault-uwp\docs\relay-protocol.md`.

### Ports & Discovery

| Port | Proto | Direction | Purpose |
| --- | --- | --- | --- |
| `8767` | UDP | X-Files broadcasts → Companion replies | Zero-config LAN discovery |
| `8766` | TCP | X-Files → Companion | Authenticated HTTP Device Portal Relay |

> Note: X-Files does **not** bind TCP `:8765` (owned by XB Homebrew Vault UWP) to avoid port collisions. In `xbv-discover`, X-Files sends `"xboxPort": 0` (and optionally `"app": "x-files"`) so the Companion replies via UDP unicast without needing to push to `:8765`.

- **Broadcast packet (`255.255.255.255:8767`):**
  ```json
  {"type":"xbv-discover","xboxPort":0,"version":"2.0.0","app":"x-files"}
  ```
- **Unicast reply from Companion:**
  ```json
  {
    "type": "xbv-relay-offer",
    "relayUrl": "http://192.168.1.50:8766",
    "token": "<32-hex-session-token>",
    "hostName": "Marcelo-PC",
    "platform": "desktop",
    "version": "3.0.0",
    "xboxIp": "10.0.0.98"
  }
  ```

### Relay HTTP Endpoints Used by X-Files

All requests include header `X-Relay-Token: <token>`. Companion injects Device Portal `Authorization: Basic` and `X-CSRF-Token`, and accepts the Xbox's self-signed TLS certificate.

1. `GET /relay/ping` — verifies token and `xboxConnected == true`.
2. `GET /relay/wdp/api/filesystem/apps/knownfolders` — lists `DevelopmentFiles`, `LocalAppData`.
3. `GET /relay/wdp/api/app/packagemanager/packages` — lists installed packages under `LocalAppData`.
4. `GET /relay/wdp/api/filesystem/apps/files?knownfolderid=...&packagefullname=...&path=...` — directory listing.
5. `GET /relay/wdp/api/filesystem/apps/file?knownfolderid=...&filename=...&packagefullname=...&path=...` — streaming file download.
6. `POST /relay/wdp/api/filesystem/apps/file?knownfolderid=...&packagefullname=...&path=...&extract=false` — streaming `multipart/form-data` upload.
7. `DELETE /relay/wdp/api/filesystem/apps/file?knownfolderid=...&filename=...&packagefullname=...&path=...` — delete file or directory.
8. `POST /relay/wdp/api/filesystem/apps/rename?knownfolderid=...&filename=...&newfilename=...&packagefullname=...&path=...` — rename entry.
9. `POST /relay/wdp/api/filesystem/apps/folder?knownfolderid=...&newfoldername=...&packagefullname=...&path=...` — create directory.

### Pre-Integration Verification Checklist (when Companion server lands)

Before coding the integration in X-Files, re-check the actual Companion implementation in `xb-homebrew-vault` for:

- [ ] Does `xbv-discover` accept `"xboxPort": 0` and still send the UDP `xbv-relay-offer` reply (without failing on a push to `:8765`)?
- [ ] Are all `/api/filesystem/apps/*` routes allowed (or unrestricted `/relay/wdp/*` forwarding) without returning `403`?
- [ ] Are raw query parameters with backslashes (`path=%5CSettings%5CSub`) and `&extract=false` forwarded verbatim to WDP?
- [ ] Does `GET /relay/wdp/api/filesystem/apps/file` preserve `Content-Length` and stream without buffering large files in Companion RAM?
- [ ] Does `POST /relay/wdp/api/filesystem/apps/file` stream `multipart/form-data` bodies (preserving original `Content-Type` boundary and `Content-Length`)?
- [ ] Does the Companion inject/refresh `X-CSRF-Token` for `POST` and `DELETE` on `/api/filesystem/apps/*`?
- [ ] Does `/relay/ping` return any extra fields (e.g., `capabilities`, `relayVersion`) we should inspect?

---

## Architecture Changes in X-Files

### 1. Pure Protocol Helpers — `XFiles/Services/CompanionRelayCore.cs` (New, unit-tested)

No UWP/WinRT dependencies so MSTest (`tests/XFiles.Tests.csproj`, `net8.0`) can cover all parsing and URL logic:

- `CompanionRelayInfo` model (`RelayUrl`, `Token`, `HostName`, `Platform`, `Version`, `XboxIp`, `DisplayLabel`).
- `DefaultDiscoveryUdpPort = 8767`, `DefaultRelayTcpPort = 8766`.
- `BuildDiscoverPacket(string appVersion)` → JSON string for UDP broadcast.
- `TryParseRelayOffer(string json, out CompanionRelayInfo info)` → validates `type`, normalizes `relayUrl`, extracts token & metadata.
- `TryParsePingResponse(string json, CompanionRelayInfo info)` → validates `ok == true` and `xboxConnected != false`, updates metadata.
- `BuildWdpRelayBaseUrl(string relayUrl)` → `<normalized-relay-url>/relay/wdp` (no trailing slash).

### 2. LAN UDP Discovery — `XFiles/Services/CompanionRelayDiscovery.cs` (New)

- Sends UDP broadcast (`255.255.255.255:8767`) using `System.Net.Sockets.UdpClient` (`EnableBroadcast = true`, bound to ephemeral port `0`), with `privateNetworkClientServer` already declared in `XFiles/Package.appxmanifest`.
- Waits up to ~1,200 ms (re-broadcasting once at ~450 ms for Wi-Fi reliability) for a valid `xbv-relay-offer` response.
- If multiple offers arrive, prefers the one whose `xboxIp` matches (or the first valid offer that passes `/relay/ping`).
- Fully cancellable (`CancellationToken`), zero UI-thread blocking, all events/errors logged via `Log`.

### 3. Transport Abstraction in `XFiles/Services/DevicePortalService.cs`

Keep the existing public surface intact so `PortalBrowser`, `PortalCache`, `MillerColumnsPage.FileOps.cs`, and `TextEditorOverlay.xaml.cs` require zero call-site rewrites:

- Add transport state:
  ```csharp
  public enum PortalTransportMode { None, DirectLoopback, CompanionRelay }
  ```
  Plus read-only properties: `TransportMode`, `RelayHostName`, `RelayPlatform`, `RelayVersion`, `IsUsingRelay`.
- **Probe order in `ProbeCoreAsync()`:**
  1. **Direct loopback first** (`127.0.0.1:11443`, `127.0.0.1:80`) **only if** `HasCredentials` is true, using a tighter timeout (~1.8s instead of 5s) so blocked loopback fails fast and moves immediately to relay discovery.
  2. **Companion Relay fallback** (runs even if `!HasCredentials`!):
     - Run `CompanionRelayDiscovery.DiscoverAsync(...)`.
     - Verify `GET <relayUrl>/relay/ping` with `X-Relay-Token`.
     - Verify `GET <relayUrl>/relay/wdp/api/filesystem/apps/knownfolders` with `X-Relay-Token`:
       - `200 OK` → set `_baseUrl = relayUrl + "/relay/wdp"`, `_relayToken = token`, `TransportMode = CompanionRelay`, `_probeStatus = "Relay: " + hostName`.
       - `403 Forbidden` → record `_probeStatus = "relay_no_filesystem"` so UI can explain that XBVault was found but needs an update / filesystem access enabled.
- **HTTP client adaptation (`EnsurePortalClient` & `SendWriteWithCsrfAsync`):**
  - When `TransportMode == CompanionRelay`:
    - Set header `X-Relay-Token: <token>`, do **not** send `Authorization: Basic`.
    - Skip `EnsureCsrfAsync()` and `X-CSRF-Token` (Companion handles WDP CSRF).
    - Do **not** trigger `CredentialsRequired` on `401` — instead treat relay `401` or connection failure as stale/restarted Companion session: clear relay state, log warning, and attempt one transparent re-discovery before failing.
- **Performance guardrails when `IsUsingRelay == true`:**
  - Keep `PortalPreviewDebounceMs` at `500ms` (already set) to avoid spamming LAN round-trips during D-pad scrolling.
  - Log transport mode in `TransferMeter` summaries so loopback vs. LAN relay throughput is visible in logs.

### 4. On-Demand Discovery & UX Flow (Replacing the QR Wall When Relay Is Available)

Touchpoints: `XFiles/Navigation/ColumnNavigator.cs`, `XFiles/Controls/MillerColumnsPage.xaml.cs`, `XFiles/Controls/PortalSetupDialog.xaml(.cs)`, `XFiles/Controls/MillerColumnsPage.Navigation.cs`.

When the user drills into **User Folders** while `!DevicePortalService.IsPortalConnected`:

1. **Silent / lightweight discovery first (no QR code shown yet):**
   - Show a compact connecting state (either a clean overlay/status or `PortalSetupDialog` in a dedicated *"Searching…"* mode without the QR block visible yet) while running `DevicePortalService.ProbeAsync(force: true)` (~1–2s).
2. **Branch on probe result:**
   - **Direct Loopback connected:** drill straight into `User Folders` immediately.
   - **XB Homebrew Vault Relay detected & ready:**
     - **Do not show the loopback-exempt QR code.**
     - Show a concise, friendly notice (e.g. clean card / banner / toast):
       > **XB Homebrew Vault detected (`Marcelo-PC`)**
       > Using Companion Relay for User Folders — no loopback exemption needed.
       > *(Transfers route over your local network.)*
     - Auto-drill directly into **User Folders** right away (or after a short ~1.2s acknowledgment / `A` press).
   - **XB Homebrew Vault detected, but filesystem endpoints returned `403`:**
     - Show clear message explaining XBVault (`Marcelo-PC`) was detected on the LAN, but its Relay blocked filesystem routes — update XB Homebrew Vault or use loopback exemption.
   - **Nothing found (no loopback, no XBVault on LAN):**
     - Reveal the full `PortalSetupDialog` updated with two clear paths:
       1. **Recommended (No SSH / No Loopback Exempt):** Open **XB Homebrew Vault** on your PC or Android connected to this Xbox, then press **Y (Scan / Retry)** — X-Files will detect it automatically.
       2. **Direct Loopback (Fastest, offline):** Existing loopback exemption instructions + QR code (`docs/PORTAL-APPDATA.md`) + **A (Enter credentials)**.
3. **Ongoing visibility:**
   - `About` dialog (`AboutPortalStatusText`): display `Relay: Marcelo-PC (desktop)` or `Direct: 127.0.0.1:11443` or `Not connected`.
   - When browsing inside `User Folders` over Relay, show a subtle badge/indicator in the breadcrumb or status bar (e.g. `[Relay: Marcelo-PC]`) so the user knows why large transfers go over LAN.

---

## Implementation Steps (once Companion server is ready)

1. **Inspect final Companion Relay implementation** in `xb-homebrew-vault` (verify every item in the Pre-Integration Verification Checklist above).
2. **Implement `CompanionRelayCore.cs` + MSTest unit tests** (`tests/CompanionRelayCoreTests.cs`) covering packet building, offer parsing, ping parsing, URL normalization, malformed JSON, and edge cases.
3. **Implement `CompanionRelayDiscovery.cs`** (UDP `:8767` broadcast/unicast with timeout & logging).
4. **Update `DevicePortalService.cs`** with `PortalTransportMode`, direct-first + relay-fallback probe, `X-Relay-Token` auth, CSRF bypass in relay mode, and stale-token re-discovery.
5. **Update `PortalSetupDialog.xaml(.cs)` and `MillerColumnsPage.xaml.cs`** for discovery-first UX (relay-detected announcement without QR wall → auto drill-in; fallback QR dialog with XBVault option first).
6. **Update `About` status display & `docs/PORTAL-APPDATA.md`**.
7. **Hardware validation on Xbox Series X** (without loopback exemption!):
   - Launch X-Files with XB Homebrew Vault Desktop connected to Xbox.
   - Open `User Folders` → confirm automatic XBVault discovery, friendly relay message (no QR code), and immediate drill-in to `LocalAppData` & `DevelopmentFiles`.
   - Test browse, preview (text/image), download/copy to USB, upload/create folder, rename, delete, and text editor save over Relay.
   - Close XB Homebrew Vault Desktop mid-session → confirm graceful error + clean recovery when reopened.
   - Test with XB Homebrew Vault closed → confirm fallback setup dialog with both options and QR code, then open XBVault and press `Y (Retry)` → confirm instant detection and drill-in.
