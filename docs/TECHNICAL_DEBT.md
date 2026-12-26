# Technical debt

Known problems and limits. Add to this when you leave something behind, and move an entry to "Settled" when it's fixed.

**High** can lose footage, break the app for many people, or needs a decision. **Medium** is noticeable or risky to leave. **Low** is a limit most people won't meet.

## High

### Restarting and a full drive are untested on a Windows PC
- **Where:** `App.cs` (`SessionEnding`), `Writers.cs`, `Mp4Muxer.cs`
- **What:** recording, Instant Replay, a game recording and recovery after a killed app all worked on a GTX 1050 Ti (2026-12-23). Restarting Windows while recording and filling the drive haven't been tried.
- **Why it matters:** this is the main recording path.
- **Fix:** try both by hand before the next release.

### Long replays, the same-footage line and backups haven't run on a Windows PC
- **Where:** `ReplayBuffer.cs`, `ReplayChunk.cs`, `Writers.cs`, `Controller.cs`, `Backup.cs`
- **What:** the Mac versions pass their self-tests. The Windows code was written on a Mac without being compiled. On neither system has a long replay been tried in a real game, so its effect on FPS isn't known.
- **Why it matters:** `ClipWriter` changed, and every replay is saved through it.
- **Fix:** run `build.ps1 -SelfTest` on a real PC, then play for an hour with it on, save from **Save more**, turn Instant Replay off, check the session clip and its highlights, and compare FPS with it off.

### HDR games (Windows) are switched off
- **Where:** `ObsGameCapture.cs` (marked `shortcut:`)
- **What:** game capture can turn HDR frames into normal colour, but nobody has seen the result on an HDR screen. It does nothing unless `REWIND_HDR=1` is set. How the two other capture methods look with HDR on hasn't been checked either.
- **Fix:** record an HDR game with the switch set, compare it with the screen, then remove the switch. Whites are taken as 203 nits; read Windows' own setting if clips come out dark or bright.

### The licence of OBS game capture
- **Where:** `ObsGameCapture.cs`, `windows/README.md`
- **What:** the file's own note says OBS's hook is GPL-2.0 and that a shared copy of Rewind has to follow the GPL for it. Rewind is MIT. No OBS files are included, so the note may be too strict.
- **Why it matters:** the project contradicts itself about its licence.
- **Fix:** the owner decides: get advice, change the Windows app's licence, or leave the feature out of public builds. It's experimental and off by default.

## Medium

### One sync check sometimes fails (Windows)
- **Where:** `SelfTest.Inspect`, on HEVC clips whose sound was mixed again by Trim
- **What:** on a GTX 1050 Ti the worst marker was 20 ms off in one run, just over the limit, and 10 ms in the next. The cause isn't known, so the limit wasn't raised.
- **Fix:** run it with `REWIND_SELFTEST_DEBUG=1`, which prints each marker, until it happens again.

### A hitch when a recording switches to game capture (Windows)
- **Where:** `CaptureEngine.cs`
- **What:** one measured recording had a 147 ms gap in its first 0.7 seconds, while OBS's hook took over from Desktop Duplication. The game itself didn't stutter.
- **Fix:** start the file after the switch, if people notice it.

### FPS loss reported on an NVIDIA 40-series card (Windows)
- **Where:** probably `EncoderTuning` in `VideoEncoder.cs`
- **What:** one user's report, and another that Rewind uses more of an RTX 5070 than OBS; the cause isn't known. The first suspect is the best-quality preset (`QualityVsSpeed: 100`). Settings → Video → Encoder preset now offers lighter ones, but nobody has measured what they save.
- **Fix:** get that PC's `rewind.log`, then compare presets with `--bench` in a game. **Risk:** a faster preset lowers quality at the same bitrate.

### Restarting after capture fails hasn't been seen working
- **Where:** `Controller.captureDied` / `CaptureDied`, and on the Mac `CaptureEngine.stream(_:didStopWithError:)`
- **What:** replay turning itself back on, and app-sound recorders stopping, were written from reading the code.
- **Fix:** unplug a display, or restart the graphics driver, while Instant Replay is on.

### Shared rules are kept in step by hand
- **Where:** everything in [Shared rules](ARCHITECTURE.md#shared-rules)
- **What:** nothing fails if one app changes and the other doesn't. Some tests use the same examples, copied by hand.
- **Fix:** one file of examples that both self-tests read, once a mismatch actually happens or a rule changes. **Risk:** none.

### No warning about vulnerable packages
- **Where:** repository settings
- **What:** Dependabot alerts are off. Secret scanning is on.
- **Fix:** the owner turns them on under Settings → Advanced Security.

### The Text layout hasn't been tried in a real game
- **Where:** `TextLayout` in `Layouts.swift`; `BuildText` in `Overlay.cs`, `Backdrop.cs`
- **What:** on the Mac it was seen over Minecraft's title screen in a window. A click on the undimmed game should close the overlay; that wasn't tried, nor was a fullscreen game. The Windows one was written on a Mac: it compiles, but nobody has seen it on screen.
- **Fix:** try both before the next release, and look at the pictures from `--render-ui` for Windows.

### What's new hasn't been seen on a Windows PC
- **Where:** `WhatsNew.cs`, `ShowWhatsNew` in `Overlay.cs`
- **What:** it compiles, and picking the lines was tested on a Mac. Nobody has seen it on screen.
- **Fix:** look at `whats-new.png` from `--render-ui`, then open the overlay after an update.

### Many clean-ups at very high bitrates (Windows)
- **Where:** `VideoEncoder.Deliver`, `Av1.ToMp4` and `Nal.ToMp4`
- **What:** every frame is copied a few times on its way to the replay. At 150 Mbps those copies had .NET clean up its memory about 10 times a second in a test, for 0.6% of the time; at 26 Mbps, every 4 seconds.
- **Fix:** use the same arrays again, if someone notices the CPU use.

### Fitting a clip with Windows' own encoder hasn't been tried (Windows)
- **Where:** `ClipSharer.Fit` in `Share.cs`, `software` in `VideoEncoder.cs`
- **What:** an RTX 5070 wouldn't go low enough for a very small limit, so Windows' own H.264 encoder takes over when the card is far off. It compiles; nobody has run it. It's also slower.
- **Fix:** run `--selftest` on an NVIDIA PC; `share fit` covers it.

### The new installer hasn't been built or run (Windows)
- **Where:** `windows/installer/Rewind.iss`, `Assets/Setup.png`
- **What:** it was written on a Mac, where Inno Setup doesn't run, and checked only against Inno Setup's documentation and source.
- **Fix:** before the next release, build it on a Windows PC and try a first install with each option, an update from 2.7.0 inside Rewind (the startup entry and desktop shortcut should stay as they were), and an uninstall.

### Text's blur is a still picture (Windows)
- **Where:** `Backdrop.cs` (marked `shortcut:`)
- **What:** Windows can't blur only part of what's behind a transparent window, so the screen is pictured once, as the overlay opens. A game that keeps moving doesn't move in the blur. Switching to Text from inside the overlay shows a plain dark fade until it's next opened.
- **Fix:** a live blur, if people notice.

### App sound with a headset hasn't been tried since it changed (Mac)
- **Where:** `AppTap` in `AppAudio.swift`
- **What:** with a headset that has a microphone, the app's sound is now read without the headset in the device. The layout and rate were checked, but no sound was recorded that way.
- **Fix:** before the next release, record two apps with a Bluetooth headset, join a call partway through, and play each app's track.

### Compressed sound hasn't been tried with real capture (Mac)
- **Where:** `SoundCompressor` in `AppAudio.swift`, `CaptureEngine.swift`
- **What:** tests feed it made-up sound, including a microphone that changes format. It hasn't recorded a real microphone or Bluetooth headset.
- **Fix:** record with each before the next release, and switch microphones while recording.

### Other recorders' settings are read from places they don't document (Windows)
- **Where:** `Recorders.cs`
- **What:** NVIDIA, AMD and OBS don't say where they keep their settings. The names came from other open-source programs that read them, and none of it has run on a PC with those recorders. A new version of one may move something; what isn't found is skipped.
- **Fix:** try each on a real PC before the next release.

### Add-ons, blur and installing OBS Studio haven't run on a Windows PC
- **Where:** `Addons.cs`, `Blur.cs`, `ObsGameCapture.Install`
- **What:** they were built on a Mac. Only the rules that need no Windows were tested there; the Mac app's f0e blur, which follows the same steps, was tried with real clips. The add-ons' own Windows programs ran on a Mac with real sound and pictures, but the part of Rewind that reads a clip for them didn't.
- **Fix:** before the next release, install them all from Settings → Add-ons and trim a clip with blur.

### The list of add-ons isn't signed
- **Where:** `BlurRelease` in `Blur.swift` and `Blur.cs`, `Addons.swift` and `Addons.cs`
- **What:** Rewind's own updates have to be signed with its certificate, but `addons.json` isn't. Someone who took over the GitHub account could offer a changed blur or add-on, and an add-on can do anything Rewind can. Merging a harmful pull request without noticing does the same.
- **Fix:** sign the list with Rewind's certificate, before the next release. The certificate can't be in the add-ons repository, so the list would be signed by hand after each merge.

## Low

| Where | What | Fix, when it matters |
|---|---|---|
| `LiveRecorder` (Mac) | apps first heard during a recording get no track of their own; they're still in the main sound | write app sound to a second file and join them at the end |
| `LiveRecorder` (Mac) | a recording has no sound for its first 0.05 seconds, while AAC warms up (marked `shortcut:`) | keep the last few packets from before it started |
| `ClipWriter` (Mac) | a replay's sound ends about 0.04 seconds before its picture, because the last packets are still being compressed | flush the encoder when saving |
| `Backup` | a favourite whose copy you delete from the backup folder isn't copied again | compare with the folder, if people ask |
| `ClipTags` (`span`) | only clips saved from now on can be pointed out as the same footage | compare the pictures |
| `PhoneServer` | no limit on connections, and no encryption | a limit is a few lines; encryption needs a different design |
| `Sound.swift`, `AppAudio.cs` | a big volume boost can sound saturated (marked `shortcut:`) | a look-ahead limiter |
| `Mp4Muxer.cs` | after a power cut, the last seconds of a repaired recording may be damaged, because the index can reach the drive before the picture does | a larger index buffer, which costs a few seconds in an ordinary crash |
| `Mp4Muxer.cs` | a repaired recording can have one extra copy of the main sound when it has app tracks | keep the choice of tracks in the index |
| `Mp4Muxer.cs` | deleting an unrepaired recording leaves its small hidden index behind | remove indexes that have had no recording for a month |
| `Clips.cs`, `Overlay.cs`, `SettingsWindow.cs` | long files (about 2,000, 1,700 and 1,050 lines) | split off a part when you're changing it anyway, not for its own sake |
| both, mostly `Clips.swift` | many errors are ignored without a comment; most are harmless | check them as you touch each file |
| `Bench.cs`, `QualityTest.cs` | AV1's settings were never measured | run `--quality-test` on a card with AV1 |
| Overlay, hotkeys, updating | no automatic tests | try them by hand before a release |

## Settled

| When | What |
|---|---|
| 2.7.0 | a full drive or a crash lost the whole recording |
| 2.7.0 | quitting, updating or shutting down could cut off a save |
| 2.7.0 | cleanup could take clips renamed to something like "Replay best clutch" |
| 2.7.0 | trimming the Mac replay's sound got slower the longer the replay was: 3.3% of a core per track at 20 minutes, 17% at an hour, now about nothing |
| 2.7.0 | the Mac kept system sound and mic uncompressed: 23 MB a minute per track, now about 1.4 |
| 2.7.0 | app sound tracks from the Mac were 44 ms late in players not made by Apple |
| 2.7.0 | the Mac app had no log, and no build or test on GitHub |
| 2.7.0 | a slow drive could fill the memory (Windows) or skip frames silently (Mac) |
