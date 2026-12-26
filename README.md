<img src="docs/icon.png" width="112" alt="Rewind icon">

# Rewind

A ShadowPlay-style screen recorder for macOS. Rewind keeps the last few minutes of your screen in memory, so you can save a clip *after* something happens. It also does regular recordings and screenshots, all from an in-game overlay.

**On Windows?** There's a native Windows port in [`windows/`](windows/README.md).

![Rewind overlay over a game](docs/overlay.png)

## Features

- **Instant Replay**: keep the last 15 seconds to 20 minutes and save it with one key. Saving doesn't re-encode, so it's near-instant. Turn on **Long replays** to go back hours: older footage of your games is kept on the drive, up to a limit you set. Turning Instant Replay off then saves the whole session, with the replays you already saved highlighted under the player.
- **Recording and screenshots**: these run alongside Instant Replay. Screenshots are full-resolution PNGs.
- **Record a display or one app**: pick an app (a game, say) and only its windows and sound are recorded.
- **Hardware encoding**: H.264 or HEVC on the Apple media engine, at up to 240 fps. Light on the CPU and GPU while you play.
- **Audio**: system sound and/or your mic, mixed into one track or kept as separate tracks.
- **Overlay** (⌥Z): works over fullscreen games. You can play, trim, convert and delete clips right in the overlay, and change every setting there too. It has five layouts.
- **Trim and convert**: cut a clip without re-encoding it. You hear the sounds you've picked at their volumes while you trim.
- **Add-ons** (Settings → Add-ons): install only what you want. Save as MP3, Save as GIF, and a converter to H.264 or HEVC at any quality from "much smaller file" to "original". You can also [make your own](https://github.com/browneie/rewind-addons).
- **Session recap** (Settings → Add-ons): when a game closes, Rewind offers the clips you saved in it to keep or delete.
- **Motion blur** (Settings → Add-ons): blur what moves in a clip when you trim it, with [f0e's blur](https://github.com/f0e/blur), a separate program that Rewind downloads if you ask for it. A **Stop** button ends a blur early. On a Mac it needs Apple silicon. Off by default.
- **Keys and clicks** (Settings → Add-ons): draw the keys you pressed on a clip when you trim it. You pick which keys and mouse buttons, and where they go. Others are never looked at, and only while a game is in front.
- **Favourites**, with an optional copy in a second folder, **Undo** for deletes, **Save frame**, and dragging clips straight out of the overlay.
- **Settings per game**: another resolution, frame rate or quality while a game is open.
- **Phone access** (Settings → Add-ons): scan a QR code to watch and download your clips on a phone on the same Wi-Fi. Off by default; the page is read-only and its address holds a random key.
- **Copy to share**: one click puts a clip on the clipboard, ready to paste into Discord. Clips over your upload limit (Settings → Saving) are shrunk to fit first.
- **Automatic updates and cleanup**: updates install with one click, and Rewind can move old clips to the Trash for you (off by default).

## Overlay layouts

Pick one in Settings → Overlay.

| Layout | What it looks like |
|---|---|
| **Classic** | ShadowPlay-style tiles across the top, with the Gallery or Settings underneath |
| **Split** | Actions on the left, a player with your newest clip on the right |
| **Console** | One solid panel: actions and capture info on the left, the clip and a filmstrip on the right |
| **Sidebar** | A full-height panel that slides in from the right, in light, dark or matching your system |
| **Text** | Plain words down the left over a soft blur, without dimming the game. Settings and clips open in the middle |

In the player, **Space** plays or pauses and **← →** step a frame. **Esc** closes the overlay, or goes back if you're in Settings (or have a clip open in Text).

## Hotkeys

| Default | Action |
|---|---|
| ⌥Z | Show / hide the overlay |
| ⌥F10 | Save instant replay |
| ⌥⇧F10 | Turn instant replay on / off |
| ⌥F9 | Start / stop recording |
| ⌥F1 | Take a screenshot |

These work while a game has focus. Change them in Settings → Hotkeys: click one and press the new keys, or press Esc to remove it. On a Mac keyboard you may need to hold **fn** for F-keys.

## Install

1. Download `Rewind-<version>-macOS.dmg` from [Releases](../../releases) and drag **Rewind** into **Applications**.
2. The app isn't notarized, so the first time, **right-click Rewind → Open → Open**. If macOS still blocks it, click **Open Anyway** in System Settings → Privacy & Security.
3. Allow **Screen & System Audio Recording** when asked, then quit and reopen Rewind.

Requires macOS 15 Sequoia or later, on Apple Silicon or Intel. Clips are saved to `~/Movies/Rewind`.

<details>
<summary><b>Permissions</b></summary>

| Permission | When it's needed |
|---|---|
| Screen & System Audio Recording | Always. macOS applies it only after you reopen Rewind. |
| Microphone | If you turn on "Record microphone" |
| Login Items | If you turn on "Open Rewind at login" |
| Files and Folders | If you save clips to Desktop, Documents or Downloads |

Rewind doesn't need Accessibility or Input Monitoring. If clips come out black or silent after an update, remove Rewind from the Screen Recording list, add it again, and reopen it.

</details>

<details>
<summary><b>Updates</b></summary>

Rewind checks GitHub for a new version when it starts. Click the notice to update. Rewind downloads the release, makes sure it's signed with the same certificate as your copy (anything else is refused), then swaps itself out and reopens. You can turn the check off, or check now, in Settings → General.

</details>

<details>
<summary><b>Uninstall</b></summary>

Settings → General → **Uninstall Rewind…** permanently deletes the app, other copies of it, downloaded Rewind installers, its settings and caches. It also resets its permissions and removes its login item. **Your clips are kept.** You'll see the list before anything is deleted.

</details>

## Build from source

Requires Xcode 16 or later.

```bash
./build.sh            # build/Rewind.app for this Mac
./version.sh X.Y.Z    # set the version number in every file that has it
./release.sh 2.8.0    # universal, signed .dmg in dist/
.build/release/Rewind --selftest /tmp/rewind-test   # test capture → encode → MP4 without screen permission
```

Builds are signed with a "Rewind Release" certificate from your keychain (not in this repo), falling back to an Apple Development certificate. Set `SIGN_IDENTITY=-` to sign ad-hoc. Keeping the same certificate means macOS keeps Rewind's Screen Recording permission across updates, and the updater only accepts apps signed with it. Sizes, roundness and text for the overlay are in [`Theme.swift`](Sources/Rewind/Theme.swift).

If something goes wrong, `~/Library/Logs/Rewind/rewind.log` says what happened. It stays on your Mac, and names apps you captured and clips, so look through it before you share it.

Changing the code? Start with [AGENTS.md](AGENTS.md): the rules, and where everything about how Rewind works is written down.

### Releasing

The Windows files are built before anyone can see the release, so a failed build never leaves a release without them:

1. `./version.sh X.Y.Z`, commit, tag it `vX.Y.Z` and push both.
2. `./release.sh X.Y.Z`, then `gh release create vX.Y.Z --draft --notes-file notes.md dist/Rewind-X.Y.Z-macOS.dmg`.
3. `gh workflow run windows.yml -f tag=vX.Y.Z` builds, signs and attaches the Windows files to the draft.
4. When the draft has all 5 files: `gh release edit vX.Y.Z --draft=false`.

## Known limitations

- Saved replays can be up to a second longer than the set length, because clips have to start on a keyframe.
- With the mic on a separate track, VLC, browsers, Discord and most phones play only the first track (system audio).
- When nothing on screen changes, macOS sends no new frames, so the video holds the last frame.
- Opening the overlay takes focus from the game, so games that pause when they lose focus (like Minecraft) will pause.

## License

[GPL-3.0](LICENSE). You can use, change and share Rewind, but a changed version that you share has to come with its source code, under the same licence.

Copyright (c) 2026 browneie and contributors. Versions up to 2.7.0, and the first copies of 2.8.0, came out under the [MIT licence](docs/LICENSE-MIT.txt), which still covers the code from them.
