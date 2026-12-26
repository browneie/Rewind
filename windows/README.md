<img src="../docs/icon.png" width="128" alt="Rewind icon">

# Rewind for Windows

The Windows port of [Rewind](../README.md), the ShadowPlay-style screen recorder. Rewind keeps the last few minutes of your screen in memory so you can save a clip **after** something cool happens, and it can also do regular recordings and screenshots. It has the same features, overlay, hotkeys and settings as the macOS app, rebuilt on Windows' own capture and encoding APIs.

![Rewind overlay (Split layout) over a game](docs/overlay.png)

## Features

- **Instant Replay.** Keeps the last 15 seconds to 20 minutes ready to save with one hotkey. Clips are written without re-encoding, so saving is near-instant. Turn on **Long replays** (Settings → Replay) to go back hours: older footage of your games is kept on the drive, up to a limit you set, and turning Instant Replay off saves the whole session.
- **Recording.** Start/stop a normal recording at any time; it runs alongside Instant Replay.
- **Screenshots.** Full-resolution PNG of the display.
- **Pick a screen or an app.** In Settings → Capture, choose Display 1, Display 2 (and so on), or one app.
- **Capture one app.** Choose an app (a game, say), and only its window and sound are recorded, so notifications and other apps stay out of your clips. If the app isn't running, Rewind records the fallback display and switches over automatically when the app opens. Clips of that app are named after it, like `Roblox 2026-11-13 at 16.53.58.mp4`. Games that run inside Java, Python or Electron are named from their window title, so Minecraft clips say Minecraft rather than Java.
- **Game capture** (Settings → Add-ons; experimental, off by default). For an app you pick, Rewind takes frames straight from the game with **OBS Studio's game capture hook** (from your OBS install; if OBS Studio isn't there, Rewind asks to install it with winget), the way OBS's Game Capture does: exclusive fullscreen works and nothing on top of the game is recorded. Rewind keeps recording the window until the hook's first frame arrives, and stays on it if the game can't be hooked. Games with kernel anti-cheat are never hooked (`src/ObsGameCapture.cs`, `ProtectedGames` and `AntiCheatMarkers`). Server screenshare checks will see OBS's hook in the game.
- **Hardware encoding.** Captures with Desktop Duplication or Windows.Graphics.Capture and encodes H.264, HEVC or AV1 on the GPU (NVIDIA NVENC, Intel Quick Sync or AMD AMF), so it's light on the CPU while you play. AV1 is always listed, but recording or converting to it needs a graphics card that can encode it (NVIDIA RTX 40 series, AMD Radeon RX 7000, Intel Arc and newer); Settings says so when yours can't. **Encoder preset** (Settings → Video) can ask less of the graphics card, for a little less quality.
- **Import from another recorder** (Settings → General). Copies the replay length, shortcuts, video settings and clip folder from OBS Studio, NVIDIA ShadowPlay, AMD Software or Xbox Game Bar, as far as each one has them. You see what changes first.
- **Automatic updates.** Rewind checks GitHub for a newer version when it starts and offers it in a notification (Settings → Updates has a Check for Updates button too). The installer is downloaded, checked against Rewind's signing certificate and run, and Rewind reopens by itself. Only copies installed with the installer can update themselves.
- **Audio.** System audio and/or microphone. Every app that makes sound (the game, Discord, Spotify, a browser…) is also recorded on a track of its own named after it, up to 8 apps, and the mic always gets its own track too, so you can pick what's in a clip when you trim it. The first track is the clip's mix, with your mic mixed in by default (turn that off in Settings to leave it out), and it's the one players and Discord play, so clips sound right everywhere.
- **Auto-cleanup** (optional, off by default). Moves clips and screenshots older than a set number of days (14 by default) to the Recycle Bin. Only Rewind's own files are touched, and clips you've renamed are kept.
- **Preview, trim and convert clips in the overlay.** Your newest clip is loaded in the overlay's player as soon as it opens, with your latest clips and screenshots beside it. Click one to play it right in the overlay (Space plays or pauses, ← → step a frame), trim it, rename it, show it in Explorer, or move it to the Recycle Bin. Trim's **Save as** row keeps the original video (cut without re-encoding, so it's instant) or, with the Clip converter add-on, converts the part you keep to H.264, HEVC or AV1 (on graphics cards that can encode it), with a quality slider from "much smaller file" to "original". Leave the handles at the ends to convert the whole clip. Converting runs on the graphics card, and the original is always kept. Trim's **Sound** row has a switch for each app heard in the clip and one for the mic: leave them as they are to keep every track, switch some off to leave those sounds out (two or more are mixed into one track when it's saved), or switch them all off to save it without sound. You hear your choice while you trim. **GIF** saves a short, silent loop, and **Keys** draws the keys and clicks you pressed (once Settings → Add-ons → Record keys and clicks is on), and **Blur** adds motion blur with [f0e's blur](https://github.com/f0e/blur), a separate program that Settings → Add-ons → Motion blur installs if you ask for it.
- **In-game overlay** (Alt+Z) with five layouts: **Classic** (ShadowPlay-style tiles with the Gallery or Settings underneath), **Split** (actions beside a player showing your newest clip), **Console** (one solid panel: actions and capture info on the left, the clip and a filmstrip on the right), **Sidebar** (a full-height panel that slides in from the right) and **Text** (plain words down the left over a soft blur, without dimming the game). Every layout but Text comes in light or dark, or follows Windows' own light/dark setting (Settings → Overlay → Appearance), and cross-fades when you switch. Settings open inside the overlay too, in six categories (Recording, Replay, Overlay, Hotkeys, Add-ons, General). Pick the accent color from presets or the color wheel in Settings → Overlay. Works over borderless/windowed fullscreen games, and frees the mouse pointer that games hide and lock. Friends watching your Discord or OBS screen share can see it, but it never appears in your own clips.
- **Add-ons** (Settings → Add-ons): install Save as MP3, Save as GIF or the Clip converter with one click, or [make your own](https://github.com/browneie/rewind-addons).
- **Session recap and phone access** (both add-ons), **favourites and settings per game**, the same as on the Mac: see the [main README](../README.md).
- **Clips grouped by game.** Every clip notes the game it's from: the app you capture, or with a whole display captured, the app that was in front. Once your clips come from more than one game, the gallery in every layout gets filter chips (All, each game, and Other for clips not from a game). Trimmed and converted copies keep their game. The note is kept in a small NTFS stream on the file, so it stays with the clip when it's renamed or moved on the same drive.
- **Free up space.** Settings → Saving shows how much room your clips take. Free up space shrinks video clips older than a week into smaller HEVC files with the same name, sound tracks and game. Clips that wouldn't get at least a fifth smaller are left as they are, and renamed clips are never touched. It asks first, shows progress and can be stopped. The originals go to the Recycle Bin, so nothing is lost until you empty it.
- **Copy to share.** Click **Copy** on a clip (or on the "saved" notice) and paste it straight into Discord with Ctrl+V. Clips bigger than the size limit in Settings → Saving (No limit, 10 MB, 50 MB, 500 MB, 1 GB or your own) are re-encoded to H.264 to fit first, with just the clip's main sound track; the original is kept.
- **Global hotkeys** that work while a game has focus, and can be changed in Settings.

<p>
  <img src="docs/overlay-console.png" width="49%" alt="Console layout">
  <img src="docs/overlay-classic.png" width="49%" alt="Classic layout">
</p>

## Hotkeys

| Default | Action |
|---|---|
| Alt+Z | Show / hide the overlay |
| Alt+F10 | Save instant replay |
| Alt+Shift+F10 | Turn instant replay on / off |
| Alt+F9 | Start / stop recording |
| Alt+F1 | Take a screenshot |

These are the same keys as NVIDIA ShadowPlay. If the NVIDIA or AMD overlay is running, it already owns some of them; Rewind tells you which ones are taken, and you can pick others in Settings.

To change a hotkey, click it in Settings and press the new keys. Press **Esc** instead to remove it (it shows "No bind set").

In the overlay, **left-click** Instant Replay to save a clip and **right-click** it to turn replay off. Record and Screenshot work with either mouse button.

Rewind lives in the notification area (system tray). Click its icon for the menu.

## Install

Download from [Releases](../../../releases), either:

- **Installer:** `Rewind-<version>-Windows-x64-Setup.exe` (or `-arm64-Setup.exe` for ARM PCs). It installs for your user only, so no admin prompt, and adds Rewind to the Start menu. Remove it from Settings → Apps (your settings and clips are kept), or with **Uninstall Rewind…** in Rewind's own Settings (see below). Running a newer installer upgrades in place, quitting Rewind first (a recording in progress is saved).
- **Portable:** `Rewind-<version>-Windows-x64.zip` (or `-arm64`). Unzip it anywhere and run **Rewind.exe**.

Both are signed with Rewind's own certificate, which Windows doesn't recognize, so the first time Windows SmartScreen may say it protected your PC: click **More info → Run anyway**. Updates installed from inside Rewind don't ask again.

No permissions are needed for screen capture. To record your microphone, desktop apps must be allowed to use it (Settings → Privacy & security → Microphone); Rewind tells you if they aren't.

Requires Windows 10 version 2004 (build 19041) or later, or Windows 11, on x64 or ARM64. Hardware encoding needs a GPU with a video encoder (practically every NVIDIA, AMD and Intel GPU from the last ten years); without one Rewind falls back to Windows' software H.264 encoder.

Clips are saved to `Videos\Rewind` by default.

### Uninstall

Settings → **Uninstall Rewind…** (at the very bottom) removes everything Rewind put on your PC except your clips. It shows you the list first, and once you confirm it does this by itself:

| Trace | What happens to it |
|---|---|
| Rewind (installed copy) | Removed by Setup's uninstaller, with its Start menu shortcut |
| Rewind.exe (the portable copy you're running) | Deleted |
| Downloaded installers and zips in Downloads or on the Desktop (`Rewind-<version>-Windows-…`) | Moved to the Recycle Bin |
| Settings (`%APPDATA%\Rewind`) and log (`%LOCALAPPDATA%\Rewind`) | Deleted |
| Leftover update downloads in the temporary folder | Deleted |
| "Open Rewind when Windows starts" | Removed |
| **Your clips** (`Videos\Rewind` or the folder you chose) | **Kept** |

A recording in progress is saved first. Other portable copies of Rewind elsewhere on the PC aren't searched for.

## Settings

<img src="docs/settings.png" width="420" alt="Settings window">

Choose what to capture (any connected display, or one app), resolution, frame rate (pick one or type any from 1 to 360 fps; Settings warns when it's above the screen's refresh rate), quality (or a custom bitrate from 1 to 150 Mbps), codec, replay length, audio sources and whether to mix the mic in, save folder, auto-cleanup of old clips, the overlay's layout, accent color, dimming, player size and hotkey hints, hotkeys, whether Rewind opens when Windows starts, and whether it checks for updates. The Settings window shows how much RAM the replay buffer will use.

While the overlay is open over a whole-display capture, Rewind's own video holds its last frame (sound keeps recording), so the overlay stays out of your clips.

Settings are stored in `%APPDATA%\Rewind\settings.json`. A diagnostics log is kept in `%LOCALAPPDATA%\Rewind\rewind.log`.

## Build from source

Requires the [.NET 10 SDK](https://dotnet.microsoft.com/download). Nothing else: no Visual Studio, Windows SDK or C++ toolchain.

```powershell
.\build.ps1              # builds build\Rewind.exe for this PC (needs the .NET 10 Desktop Runtime)
.\build.ps1 -SelfTest    # ...and runs the pipeline self-test
.\release.ps1 2.8.0      # signed, self-contained single-file x64 + ARM64 zips and installers in dist\
```

Or simply `dotnet run` from this folder. The installers need [Inno Setup](https://jrsoftware.org/isinfo.php) (`winget install JRSoftware.InnoSetup`); their script is [`installer/Rewind.iss`](installer/Rewind.iss). Without it, `release.ps1` builds only the zips.

`release.ps1` signs Rewind.exe and the installers with a "Rewind Release" code-signing certificate from your certificate store, and the in-app updater only installs an installer signed with the same certificate as the copy that's running. Make the certificate once with `.\scripts\new-signing-cert.ps1` on the PC you build releases on, and back it up (the script shows how): a release signed with a different certificate can't update existing copies. Attach the `-Setup.exe` files to the GitHub release next to the macOS .dmg; the updater looks for `Rewind-<version>-Windows-<x64|arm64>-Setup.exe` in the latest release. `-Unsigned` builds without signing.

To check the capture → encode → replay → MP4 pipeline without recording the screen (it drives the GPU colour converter and hardware encoder with synthetic frames and audio, writes clips and recordings, then decodes them and measures A/V sync):

```powershell
.\build\Rewind.exe --selftest $env:TEMP\rewind-test
```

To redraw the Windows icon from [`docs/icon.png`](../docs/icon.png):

```powershell
.\scripts\make-icon.ps1
```

### Developer tools

| Flag | What it does |
|---|---|
| `--selftest <dir>` | Pipeline self-test (see above). |
| `--bench [seconds]` | Measures what Instant Replay costs (CPU, GPU engines, wake-ups, RAM, MB/min) while recording an animated test window with fixed settings, then times saving a clip. Add `--fps 30`, `--desktop` or `--use-settings` to vary it. |
| `--action <name>` | Tells the running Rewind to `save-replay`, `toggle-replay`, `toggle-recording`, `screenshot`, `toggle-overlay`, `settings` or `quit`. Handy for scripts and stream decks. |
| `--render-ui <dir>` | Draws the overlay in all five layouts, notifications, the trimmer's Sound row, the color wheel and the Settings window to PNGs. Add `--background <image>` to draw the overlay over a game screenshot, and `--clips <folder>` to fill its player and recent clips from that folder. |
| `--probe-capture` | Counts frames from the primary display for two seconds, to diagnose capture problems. Saves nothing. |
| `--probe-player <clip>` | Plays a clip muted, without a window, through the overlay's player, then seeks and steps a frame, to check playback works. |
| `--probe-audio` | Listens to system audio for two seconds and reports whether Rewind's own sound is left out and how loud it was. Plays nothing. |
| `--probe-overlay-cursor` | Opens the overlay over a stand-in game that hides and locks the mouse pointer, and checks a pointer is usable. |
| `--quality-test [dir]` | Encodes the same synthetic game and desktop footage with different encoder settings and reports size against quality (PSNR, SSIM, worst frame). |
| `--inspect <file>` | Shows what Windows' media stack sees in a clip: tracks, decoded frames, durations. |
| `--settings`, `--overlay`, `--demo-toast` | Open those at launch, like the macOS app's flags. |

### Changing the look

The layout, accent color, dimming and hotkey hints are in Settings → Overlay. Size, roundness, opacity and text live in [`src/Theme.cs`](src/Theme.cs), with the same names and values as the macOS [`Theme.swift`](../Sources/Rewind/Theme.swift) (the panel is a little more opaque, because Windows can't blur behind it).

## How it maps to the macOS app

The files mirror `Sources/Rewind/` one to one, so a change on one side is easy to carry over.

| macOS | Windows | File |
|---|---|---|
| ScreenCaptureKit | Desktop Duplication for displays and fullscreen apps (with the mouse pointer drawn in by Rewind), Windows.Graphics.Capture for app windows | `CaptureEngine.cs`, `Duplication.cs`, `Gpu.cs` |
| VideoToolbox (Apple media engine) | Media Foundation hardware encoder MFT, fed NV12 surfaces converted on the GPU by the D3D11 video processor | `VideoEncoder.cs`, `Gpu.cs` |
| ScreenCaptureKit audio | WASAPI loopback, microphone, and per-process loopback for "capture one app" and for each app's own track | `AudioCapture.cs`, `AppAudio.cs` |
| AVAssetWriter | A small built-in MP4 muxer (H.264/HEVC/AV1 passed through, AAC from Media Foundation's encoder) | `Mp4Muxer.cs`, `Writers.cs` |
| AVAssetReaderAudioMixOutput mixdown | The mic is mixed in while writing, so there's no second pass | `AudioMixdown.cs` |
| Carbon `RegisterEventHotKey` | `RegisterHotKey` | `Hotkeys.cs` |
| Menu bar item | Notification-area icon | `App.cs` |
| SwiftUI overlay, toasts, settings, color wheel | WPF (settings use the Windows 11 Fluent theme) | `Overlay.cs`, `Toast.cs`, `SettingsWindow.cs`, `ColorWheel.cs` |
| `UserDefaults`, `SMAppService` | JSON file, `HKCU\…\Run` | `Settings.cs`, `SettingsWindow.cs` |
| Replay buffer, controller, auto-cleanup, Free up space | Same logic, ported line for line | `ReplayBuffer.cs`, `Controller.cs`, `Cleanup.cs`, `Storage.cs` |
| Extended attributes for a clip's game and kind | Small NTFS alternate data streams on the file (`Replay ….mp4:rewind.game`) | `ClipTags.cs` |
| `Updater` (.dmg, code signature check) | `Updater` (Inno Setup installer, Authenticode signer check) | `Updater.cs` |
| `Uninstaller` | `Uninstaller` (Setup's uninstaller plus a cleanup helper) | `Uninstaller.cs` |
| AVPlayer preview, AVAssetExportSession passthrough trim, QuickLook thumbnails | Media Foundation's Media Engine drawing into a WPF bitmap, a passthrough trimmer on the built-in MP4 reader and muxer, Explorer's thumbnails | `Clips.cs`, `ClipPlayer.cs`, `Mp4Reader.cs` |

## Known limitations

- Saved replays can be up to 2 seconds longer than the set length, because clips have to start on a keyframe. Keyframes come every 2 seconds (1 on macOS) because that makes files smaller at the same quality.
- A trimmed clip has to begin on a keyframe, so the file also holds up to 2 seconds from before the cut, and an MP4 edit list says where the clip really starts. Rewind's preview and players that read edit lists (VLC, ffmpeg-based apps, video editors) start exactly at the cut. Windows' Photos and Media Player apps ignore it and play those extra seconds first.
- The overlay's player uses Windows' own codecs, so HEVC clips only play there if the HEVC Video Extensions are installed (the same as for the Photos and Media Player apps). While a game is busy with the GPU, HEVC previews can stutter; the clips themselves are fine.
- When nothing on screen changes, Windows sends no new frames, so the video holds the last frame instead of keeping a constant frame rate.
- Opening the overlay takes focus from the game, so games that pause on focus loss will pause.
- The overlay and notifications can't draw over games in *exclusive* fullscreen; use borderless or windowed fullscreen (most games default to it now). Capture itself works either way.
- "Capture one app" records the app's largest window. On Windows 11 24H2 its menus and pop-ups are included; on older versions they aren't. A minimized window records nothing new until it's restored.
- While the chosen app is fullscreen, Rewind records its screen rather than its window, because Windows' window capture makes the mouse pointer disappear in some fullscreen games (Minecraft, for one). It records only while the app is in front, but anything drawn over the game by another app, like Discord's or the Xbox Game Bar's overlay, is in the clip too.
- On Windows 10, Windows draws a yellow border around whatever is being captured. Windows 11 lets Rewind hide it.
- Clips hold several sound tracks: the mix first, then the mic and each app. Only the first is marked to play, so players and Discord play the mix, while video editors show every track.
- Each app's track adds about 1.4 MB per minute of replay to the RAM Rewind uses, which the estimate in Settings doesn't count yet. An app that only starts making sound partway through a clip gets silence before that.
- Protected video (DRM, e.g. some streaming sites) records as black, as with every Windows capture tool.

## License

[GPL-3.0](../LICENSE). You can use, change and share Rewind, but a changed version that you share has to come with its source code, under the same licence.

Copyright (c) 2026 browneie and contributors. Versions up to 2.7.0, and the first copies of 2.8.0, came out under the [MIT licence](../docs/LICENSE-MIT.txt), which still covers the code from them.
