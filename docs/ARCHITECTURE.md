# Architecture

## The path of a clip

```
screen, sound ─> CaptureEngine ─> VideoEncoder ─> MediaRouter ─┬─> ReplayBuffer ── save ──> ClipWriter ─┐
                 AppAudio (one track per app) ────────────────>└─> LiveRecorder ────────────────────────┴─> clips folder
                                                                                                                │
                 Controller starts, stops and restarts all of this                       ClipLibrary <──────────┘
                 Settings say what's wanted                                              overlay, phone page, trim, share
```

1. **CaptureEngine** gets frames and sound from the system. It runs only while Instant Replay or a recording needs it.
2. **VideoEncoder** compresses each frame on the graphics hardware. There are no B-frames, so any stretch that starts at a keyframe can be cut out as it is.
3. **MediaRouter** passes each frame and sound packet to the replay buffer, the recording, or both.
   Sound is compressed to AAC as it arrives, so the buffer never holds it raw.
4. **ReplayBuffer** keeps the newest seconds in memory and always starts at a keyframe.
5. Saving takes a snapshot of the buffer. **ClipWriter** writes it to a temporary file and renames it once it's complete.
6. **LiveRecorder** writes a recording to the drive as it happens.
7. **ClipTags** notes the game and other details on the finished file.

## Who does what

File names are the same in both apps unless shown.

| Part | Files | Job |
|---|---|---|
| Start-up, menu | `AppDelegate.swift` / `App.cs`, `Program.cs` | launch, menu bar or tray, quitting |
| Hub | `Controller` | state, starting and stopping capture, saving, naming files, restarting after a failure |
| Settings | `Settings`, `SettingsView.swift` / `SettingsWindow.cs` | saved choices; `CaptureSignature` holds the ones that need capture to restart |
| Capture | `CaptureEngine` | ScreenCaptureKit / Desktop Duplication or Windows.Graphics.Capture |
| | Windows: `Duplication.cs`, `ObsGameCapture.cs`, `Gpu.cs` | fullscreen capture and the pointer, optional game capture, Direct3D and colour conversion |
| Sound | `AppAudio`; Windows: `AudioCapture.cs`, `AudioMixdown.cs` | a track for each app, up to 8; on Windows also system sound, mic, timing and AAC |
| Encoding | `VideoEncoder` | VideoToolbox / Media Foundation |
| Files | `Writers`; Windows: `Mp4Muxer.cs`, `Mp4Reader.cs`, `Av1.cs` | writing clips and recordings; Windows has its own MP4 code |
| Clips | `Clips`, `ClipTags`, `Cleanup`, `Storage` | the list, notes on files, old clips, Free up space |
| Editing | `ClipConverter`, `Sound.swift`, `GifMaker.swift`, `SaveFrame.swift`, `SaveMP3.swift` / `Pictures.cs`, `SaveMp3.cs` | convert, mix sounds, GIF, frame, MP3 |
| | `MP3Encoder`, `MP3Tables` | the MP3 encoder, the same in both |
| Sharing | `Share`, `DragOut`, `PhoneServer` | copying at a size limit, dragging out, the phone page |
| Keys on clips | `InputLog` | noting keys while a game is in front, drawing them |
| Overlay | `Overlay`, `Toast`, `Theme`, `ColorWheel`, `SessionRecap`; Mac: `Layouts.swift` | the overlay, its four layouts, notices |
| Upkeep | `Updater`, `Uninstaller`, `Log`, `Hotkeys` | |
| Tests | `SelfTest`; Windows: `Bench.cs`, `QualityTest.cs`, `DevTools.cs` | |

Trimming without converting is `ClipTrimmer`, in `Clips`. On Windows the player is `ClipPlayer.cs`, and the trimmer's sound preview is `SoundPreview.cs`.

## Boundaries

- **Only `Controller` starts or stops capture.** Everything else asks it.
- **Capture, encoding and writing know nothing about the overlay.** They report through callbacks (`onVideo`, `onProblem`) and the controller decides what to show.
- **`Controller`, `Settings` and `ClipLibrary` are global.** That's accepted; don't add more globals without a need.
- **`Cleanup` decides which files are Rewind's.** The list, storage meter and phone page all ask it. Moving old files to the Trash uses its stricter rule: the name must still have its date, and the clip must not have been renamed or starred.
- **The phone page is read-only** and only sends files the clip list would show.

## Threads

| | macOS | Windows |
|---|---|---|
| Interface and `Controller` | main actor | WPF's UI thread |
| Frames, sound | `rewind.capture.video`, `rewind.capture.audio`, a queue per app | capture, audio and encoder threads |
| Buffer, router, recorder | called from capture threads, guarded by a lock | the same |
| Writing a recording | `AVAssetWriter`, called from capture threads | its own thread, "Rewind recorder", fed by a queue |

- **Capture changes one step at a time.** `Controller.reconcile` compares what's wanted with what's running. Each call waits for the one before it (`opChain`).
- Settings changes don't interrupt a recording. They apply when it ends.
- Never hold the buffer's lock during file work. Take a snapshot, then write.
- On the Mac, don't quit the app from inside a task that a save is waiting on. `Updater` waits for saves first for this reason.

## How a recording survives

| If | macOS | Windows |
|---|---|---|
| the app or PC dies | `AVAssetWriter` writes the file's index every 2 seconds, so the file still opens | the index is also kept in a hidden `<name>.mp4.rewind-index` and saved every 5 seconds; `Mp4Muxer.Recover` finishes the file at the next launch |
| the drive fills up | recording stops with 500 MB left | the same |
| writing fails | keeps the file if any of it plays | finishes it from the index, now or at the next launch |
| the drive is slow | leaves out frames until the next keyframe, counts them and says so | the same, once 256 MB is waiting |
| you quit or update | waits up to 2 minutes for saves | the same; 4 seconds when Windows shuts down |

If capture stops by itself, Instant Replay tries again after 3, 10, 30, 60 and 120 seconds, except when you stopped it from macOS's own menu. What was in the buffer is lost.

## Shared rules

These must stay the same in both apps. The phone page, your existing clips and your settings depend on them.

| What | Rule |
|---|---|
| File names | `<Replay, Recording, Screenshot or the app> yyyy-MM-dd at HH.mm.ss`, then ` (2)` if taken |
| Copies | ` (trimmed)`, ` (GIF)` and so on after the name, in the same folder |
| Notes on a clip | `game`, `kind`, `shrunk`, `favorite`, `inputs`. Mac: file attributes named `local.rewind.<note>`. Windows: NTFS streams named `rewind.<note>` |
| `kind` | `replay`, `recording`, `screenshot` or `app`. Set when a clip is renamed, so having one means "renamed" |
| `inputs` | `<milliseconds since the last change>.<keys held>` in base 36; the keys' order is in `InputLog` |
| Sound tracks | first `All sound` or the captured app's name, with ` + Mic` when mixed in; then `Mic`; then one per app. Only the first plays by default |
| Sound | 48 kHz AAC; up to 8 app tracks |
| Release files | `Rewind-<version>-macOS.dmg`, `Rewind-<version>-Windows-<x64 or arm64>-Setup.exe`. The updaters look for exactly these |
| Phone page | `Resources/phone.html`, served by both |

Known differences:

- Keyframes come every second on the Mac and every 2 seconds on Windows.
- AV1 and game capture are only on Windows.
- The frame rate limit is 240 on the Mac and 360 on Windows.
- Windows adds tracks for apps first heard during a recording; the Mac doesn't.
- A "game" on the Mac goes by the app's category; on Windows it's anything that fills the screen.

## Be careful with

| Where | Why |
|---|---|
| `LiveRecorder`, `ClipWriter`, `Mp4Muxer` | a mistake loses footage. Test a full drive and a killed app, not only a normal recording |
| AAC's warm-up (Mac): `markingWarmUp`, `SoundCompressor` | wrong marks make sound 44 ms late, but only outside Apple's players. Check a saved clip with ffmpeg too |
| `ReplayBuffer` trimming | it runs for every frame while a game is running |
| `CaptureAnchor` (Mac) | its window must exist but never be on screen, or fullscreen games lose FPS |
| `CaptureEngine` choosing a method (Windows) | each method has games it fails in; see the comments in `Duplication.cs` |
| `Updater` | a mistake here can't be fixed by an update. Never loosen the signature check |
| `Uninstaller`, `Cleanup`, `Storage` | they remove files |
| `ClipTags` names, file names | changing them orphans the notes and clips people already have |
| `ObsGameCapture.cs` | works with GPL software; see TECHNICAL_DEBT |
