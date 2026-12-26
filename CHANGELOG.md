# Changelog

What changed for users, newest first. Full notes are on the [releases page](https://github.com/browneie/Rewind/releases).

## Unreleased

- **Stop** a blur or a conversion while it's running, with the button beside its progress. Nothing is saved, and the original clip stays as it is.
- Mac: quitting Rewind during a blur also stops the blur. Before, it kept running in the background.
- Windows: when you reopen the overlay during a blur or a conversion, its progress is still there.
- Rewind's licence is now GPL-3.0 instead of MIT. It's still free, and nothing changes in how you use it.
- Mac: Trim works right away when you trim the same clip again, and after closing and opening the overlay during a blur.

## 2.8.0 (2026-12-26)

- A new overlay layout, **Text**: plain words down the left over a soft blur, without dimming the game. Settings, your clips and the player open in the middle. Pick it in Settings → Overlay.
- With long replays on, turning Instant Replay off saves everything it recorded as one clip per unbroken stretch. The replays you saved along the way are highlighted under the player; click one to jump to it. Before, that footage was deleted. When there's nothing to save, Rewind now says why.
- Long replays also count a game in a window when it has its own settings in Rewind or, on Windows, when Windows knows it as a game. Before, on Windows it had to fill the screen.
- **Save as MP3, Save as GIF, the clip converter (H.264, HEVC, AV1), phone access, keys and clicks, session recap and, on Windows, OBS game capture are now add-ons that you install.** After updating, get back the ones you use with one click in Settings → Add-ons. Until then they're off. Rewind tells you when an add-on has an update, and anyone can make one: see [rewind-addons](https://github.com/browneie/rewind-addons).
- Settings has an **Add-ons** page for everything extra. An add-on's own settings show up there once it's installed. On Windows, Rewind can install OBS Studio for you if you want its game capture.
- **Motion blur** in Trim. It uses f0e's blur, which Rewind downloads when you ask and keeps up to date with its own update check. All of f0e blur's settings for the picture and speed are there, kept in presets: make your own or import a blur config, then pick one for each clip in Trim. On a Mac it needs Apple silicon. Off by default.
- Windows: **Import from another recorder** (Settings → General) copies the replay length, shortcuts, video settings and clip folder from OBS Studio, NVIDIA ShadowPlay, AMD Software or Xbox Game Bar, as far as each one has them. You see what changes first.
- Keys and clicks: pick which keys and mouse buttons are recorded and drawn, now also 1 to 5, Tab, Alt or Option, T, G, Z to B and the middle and side buttons, and where on the clip they go.
- Windows: **Encoder preset** (Settings → Video): Balanced and Fastest ask less of the graphics card, for a little less quality. Best quality is what Rewind always used, and stays the default. Importing from OBS Studio picks the closest one to an NVIDIA preset.
- Windows: Instant Replay takes about half the memory it did for the same footage.
- Windows: Copy fits long clips under a small size limit on NVIDIA cards too. Before, it gave up when the card's encoder couldn't make the file small enough.
- Windows: OBS Studio is also found when it's from Steam or was installed in another folder. Before, only in Program Files.
- Windows: when you start recording with the overlay open, Rewind says that the picture is held until you close it.
- After an update, the overlay shows what's new the first time you open it.
- Windows: a new look for the installer, with everything on one page: tick **Start with Windows** or **Desktop shortcut** and click Install. It no longer asks for a folder.
- Mac: with a headset that has a microphone, app sound tracks could hold the headset's microphone instead of the app, even with "Record microphone" off. Now they only ever hold the app.
- Mac: app sound tracks no longer play too fast, or too early after the app was quiet for a moment. You'd hear it after picking sounds or volumes in Trim. Clips saved before this keep the problem, but their main sound is fine.

## 2.7.0 (2026-12-23)

- Long replays: go back hours instead of 20 minutes. Older footage of your games is kept on the drive, up to a limit you set. Off by default. **Save more** in the overlay saves a longer stretch, or an earlier game.
- Rewind points out clips that are mostly the same footage, so you can compare them and delete one.
- Back up favourites: starred clips are copied to a second folder too, like another drive or a synced one. Off by default.
- Recordings survive a full drive, a crash or a power cut. Before, the whole recording was lost.
- Quitting and updating wait for clips to finish saving. On Windows, so does shutting down, for a few seconds.
- Recording stops with about 500 MB left on the drive, and says why.
- Instant Replay turns itself back on if capture stops unexpectedly.
- Auto-cleanup leaves clips you renamed alone, whatever you called them.
- Rewind says so when a slow drive made it skip part of a recording.
- Long recordings show hours.
- Windows: Copy can shrink longer clips to fit a small size limit. It used to give up.
- Windows: notices held back at launch show one after another. Before, only the last one did.
- Windows: a recording of a game that runs in Java is named after the game, not after what was open when you picked it.
- Two clips saved in the same second no longer clash.
- Mac: Instant Replay uses less memory for sound, and long replays use less processor time.
- Mac: app sound tracks are in time in every player. They were 44 ms late outside Apple's.
- Mac: a log at `~/Library/Logs/Rewind/rewind.log`.

## 2.6.0 (2026-12-22)

- Phone access, keys and clicks on clips, session recap, save as GIF, save frame, favourites, settings per game, undo delete, dragging clips out of the overlay.
- The player plays the sounds and volumes you've picked while you trim.
- Mac: fixed Trim being greyed out until you moved a handle.

## 2.5.0 (2026-12-22)

- A volume slider for each sound in Trim.

## 2.4.0 (2026-12-02)

- Save as MP3.

## 2.3.1 (2026-11-30)

- More clips in the Sidebar, and View all.
- Windows: Minecraft clips are grouped as Minecraft.
- Mac: fixed a shadow behind thumbnails in the light Sidebar.
- Mac: signed with a new certificate, so 2.3.0 and earlier have to be updated by hand once.

## 2.3.0 (2026-11-22)

- Clips grouped by game, renaming, storage meter and Free up space, a wider Sidebar.
- Fixed an invisible hotkey in the Sidebar with a white accent colour.

## 2.2.0 (2026-11-22)

- A sound track for every app, and picking sounds in Trim.
- Classic's gallery, settings and notices match its look.
- Switching apps closes the overlay.
- Windows: experimental game capture through OBS Studio.

## 2.1.0 (2026-11-21)

- Copy to share, with a size limit.
- Windows installers are built and signed on GitHub.

## 2.0.0 (2026-11-15)

- First full release for Windows. No changes on the Mac.

## 1.7.1 (2026-11-15, Windows pre-release)

- Rewind's windows show up in screen shares again.

## 1.7.0 (2026-11-15)

- Console and Sidebar layouts, settings inside the overlay, converting while trimming, custom frame rate. The Tiles layout was removed.

## 1.6.0 (2026-11-15)

- Automatic updates, and a .dmg to install from.

## 1.5.0 (2026-11-14)

- Choose which display to record.

## 1.4.1 (2026-11-13)

- Replay icon that shows the length, custom colour picker, notices in your colours.

## 1.4.0 (2026-11-13)

- Three overlay layouts, accent colour, player size, custom bitrate.
- Less effect on fullscreen games.

## 1.3.0 (2026-11-13)

- Preview and trim clips in the overlay. Clips named after the app.
- Rewind's own windows stay out of clips.

## 1.2.0 (2026-11-13)

- Auto-cleanup, and removing a hotkey.
- Fixed the Settings window opening 2 pixels wide.

## 1.1.0 (2026-11-13)

- Capture one app, mix the mic into the main track, app icon.

## 1.0.0 (2026-11-13)

- First release: Instant Replay, recording, screenshots and the overlay, for macOS.
