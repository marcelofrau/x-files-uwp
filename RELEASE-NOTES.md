> 🚀 **X-Files 2.0** — A massive milestone update for Xbox: zero-gap embedded ↔ fullscreen media handoff, 10 brand-new Win2D audio visualizers with upgraded bloom/trails, blazing-fast streaming ZIP & 4 MB file operations, portable external-drive profiles, X-Amp app import, XB Homebrew Vault Companion Relay v3 auto-discovery, GPU transitions, and a redesigned About experience.

---

## 🆕 What's new since v1.8.0

### 🎬 Zero-Gap Media Playback & Fullscreen Experience *(NEW)*
- **Instant Embedded ↔ Fullscreen Handoff (`X`)** — toggle between the Miller-column preview and fullscreen for both audio and video without stopping, reconnecting, or losing your playback position (local and SMB)
- **Fast Next / Previous Track Switching** — reuses the live `AudioGraph` across local and network tracks, discards superseded rapid skips, and defers remote ID3 reads so playback starts noticeably faster
- **Visualizer Persistence** — X-Files remembers your last selected audio visualizer across sessions
- **Native Xbox 4K / HDR10 Display Mode Support** — adds `hevcPlayback` capability and automatic `HdmiDisplayInformation` HDR10 mode switching on HDR10-capable displays, restoring SDR cleanly when exiting playback
- **Redesigned Video Options Menu** — compact, translucent BladeTheme card for switching embedded/external subtitles and audio tracks without obscuring the video
- **Polished Fullscreen OSDs** — consistent BladeTheme pills, optical Oxanium alignment, visualizer mode backdrop, and steady non-blinking updates while holding Seek or Volume

### 🎨 10 New Audio Visualizers & Upgraded Post-Processing *(NEW)*
- **10 new Win2D visualizers** (41 total!), including **3DO Classic Runway** and **RealPlayer Tunnel**
- **Upgraded Bloom & Trails Pipeline** — richer glow, smoother motion trails, and higher visual contrast across audio visualizers

### ✨ GPU UI Transitions, Audio Feedback & Redesigned About *(NEW)*
- **60 FPS GPU Composition Animations** — silky Miller-column slide transitions, fullscreen zoom/settle handoffs, preview reveals, and menu/dialog pop-ins running on the DWM compositor thread
- **Subtle UI Sound Feedback (`UiSoundService`)** — tactile navigation audio cues via `AudioGraph`
- **Redesigned About Screen** — dossier-style layout with author showcase, community credits, gamepad-navigable links, and animated header sweep

### 💾 Portable Profiles, App Import & Companion Relay v3 *(NEW)*
- **Portable External-Drive Profile** — keep settings, SQLite metadata cache, and background music (`BGM`) on an external drive so your setup travels with your storage
- **App Import Protocol (`xfiles-import://export/v1`)** — UWP launch-for-results protocol allowing companion apps such as **X-Amp** to import network locations, optional saved passwords (with explicit confirmation), and media preferences
- **XB Homebrew Vault Companion Relay v3** — automatic UDP local-network discovery for seamless Device Portal browsing without manual setup

### ⚡ Filesystem, Archive & Streaming Performance
- **Streaming Native-Zlib ZIP Creation** — rewritten `CreateZipAsync` streams one file handle at a time (no handle exhaustion on 1,000+ file folders), uses native zlib `Deflate` (`Fastest`) with smart `NoCompression` (Store) for already-compressed media/archives, real byte-level progress, and instant mid-file cancellation
- **4 MB Sequential Copy Pipeline** — upgraded `CopyFileStreaming` buffer from 1 MB to 4 MB, removed per-chunk hot-loop boxing, and automatically cleans up partial destination files on cancellation
- **Zero-LOH Archive Extraction** — `ExtractCoreAsync` and `ExtractFileAsync` reuse a single `ArrayPool<byte>` buffer across all entries and cache created parent directories
- **Zero-Latency Miller Drill-In** — instant column promotion when the preview pane already scanned the target folder

### 🐛 Bug Fixes & Hardening
- **SMB Video Playback Hang Fixed** — resolved WinRT `IAsyncOperationWithProgress` completion race in `RemoteStream`, added 256 KB read-ahead buffering in `SmbReadStream`, bounded `SmbSession` gate timeouts, and deduplicated concurrent preview/play/fullscreen opens
- **Fast Video Open & Decode-Failure Softlock Fixed** — pressing `A` rapidly on a video before preview debounce completes now reveals the player immediately instead of sticking on `"Loading..."`; decode failures (e.g. unsupported H.264 Hi10P) cleanly exit player mode and return control to the browser
- **First-Track VU Meter Fixed** — VU meter initializes and animates immediately on track 1 after cold start, across track advances, and when toggling visualizer modes
- **FTP / Network Archive Drill-In & Password Hardening** — fixed debounced preview cancelling an active FTP/FTPS ZIP drill-in, fixed drilling out of remote archive subdirectories, separated corrupt/unreadable archives from empty ZIPs, and fixed wrong-password retry handling for encrypted ZIP/7z/RAR archives
- **Filesystem Edge Cases Fixed** — enabled creating folders over FTP/FTPS/SFTP/WebDAV (`CombineNetworkPath`), unified filename validation across Rename and New Folder, handled case-only renames on FAT32/exFAT, avoided bogus conflict prompts on same-folder Move, and cleared `READONLY` attributes when deleting read-only files

---

## ⚠️ Known Limitations
- **HDR10 on SDR Displays** — HDR10 playback uses the native Xbox `MediaPlayer`. When the connected display does not expose an HDMI SMPTE 2084 mode and Xbox outputs SDR, some HDR10 videos may still appear washed out.
- **Xbox 4K Media App Policy** — with `hevcPlayback` enabled, Xbox treats X-Files as a 4K media app: launching a game closes the app, so background playback alongside games is unavailable.

---

## 📦 Installation
1. 📥 Download the zip file below (`xfiles_2.0.0.1590_x64.zip`)
2. 📖 Follow the installation instructions in the [README](https://github.com/marcelofrau/x-files-uwp#readme) (Xbox Developer Mode / Device Portal sideload)

---

> 🕹️ Made with ❤️ for the Xbox homebrew community
