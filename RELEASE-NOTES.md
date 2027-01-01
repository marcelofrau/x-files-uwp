> 🎮 **X-Files 2.0** brings faster browsing, smoother playback, and 10 new audio visualizers to Xbox.

## What's new since v1.8.0

### Playback and visuals

- Press **X** to move between the inline preview and fullscreen while audio or video keeps playing from the same position.
- Next and Previous reuse the audio pipeline for quicker track changes on local drives and network shares. The player remembers your last visualizer, and the VU meter initializes on the first track.
- Ten new visualizers, including **3DO Classic Runway** and **RealPlayer Tunnel**, plus improved bloom and trails.
- Improved SMB video startup and streaming, especially when starting playback while the preview is still opening.

### Browsing and setup

- Quicker folder navigation with smoother column transitions and subtle UI sounds.
- A compact video Options menu for audio tracks and subtitles, new fullscreen transitions, and a redesigned About screen with project credits.
- Keep settings and background music on an external drive with a portable profile.
- Share network locations and selected media preferences with compatible apps such as X-Amp. Sharing requires confirmation; saved passwords are shared only when explicitly requested and approved.
- Device Portal support can discover the XB Homebrew Vault Companion Relay on the local network.

## Known limitations

- HDR10 video uses the native Xbox media player. When the Xbox outputs SDR, some HDR10 videos can still look washed out. HDR-to-SDR color handling is deferred to a future update.
- The Xbox treats X-Files as a 4K media app. Launching a game closes the app, so background playback alongside games is unavailable.

## Installation

Download the x64 ZIP attached to this release and follow the Xbox Developer Mode installation instructions in the [README](https://github.com/marcelofrau/x-files-uwp#readme).
