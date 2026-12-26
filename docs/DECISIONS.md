# Decisions

Choices that aren't obvious from the code, and why they were made. Add new ones at the top. When one changes, say what replaced it rather than deleting it.

Entries marked (inferred) give the likeliest reason from the code and history. Nobody wrote the reason down at the time, so check with the owner before relying on it.

## 2026-12: Rewind is GPL-3.0
It was MIT up to 2.7.0, and in the first copies of 2.8.0. OBS game capture speaks the protocol of OBS's hook, which is GPL-2.0 or later, so the MIT licence contradicted the note in `ObsGameCapture.cs`. GPL-3.0 settles that, and means that changed versions people share stay open. Released versions stay MIT, and the MIT notice for the code from them is in `docs/LICENSE-MIT.txt`. `browneie/rewind-addons` stays MIT, so add-ons can use any licence.

## 2026-12: Add-ons are separate programs, in their own repository
Save as MP3, Save as GIF and the converter's formats moved to `browneie/rewind-addons`, and only show up once installed. Each is a small program that Rewind starts for one clip, so a broken one can't stop a recording, and anyone can write one without knowing Rewind's code. Rewind reads the clip for them, so most need no video code. On Windows a .NET add-on runs inside a second copy of Rewind.exe, which has .NET in it; its own copy would be 70 MB each.

Others can add theirs with a pull request, and it may be any program. They aren't sandboxed: the owner chose that, and reads all of the code before merging. GitHub builds the downloads from the merged code, and Rewind only takes files from that repository's `downloads` folder whose SHA-256 is on the list.

Some add-ons have no program of their own. The converter's switches on formats in Rewind's converter, which Share, Free up space, blur and keys on clips need anyway. Keys and clicks, phone access, session recap and OBS game capture work inside the recorder or the overlay, so their code stays in Rewind; installing the add-on makes them appear and turns them on, and without it they're off.

## 2026-12: f0e's blur is downloaded, not included
It's GPL-3.0 and 150 to 350 MB. As a separate program that Rewind runs, Rewind stays small and keeps its own licence. `browneie/rewind-addons` lists which version to get, so a new one doesn't need a new Rewind. The files themselves come from f0e's own release instead of a copy in that repo: a copy would make us responsible for its source code and for SVP, a part of it that isn't free software. On the Mac, Rewind keeps its own copy and doesn't look for a blur app the user installed. On Windows blur only comes as an installer, so it's shared with one that's already there.

Apple's own motion blur (VideoToolbox, macOS 15.4) was tried and removed: it looked bad on real gameplay and smeared the score and hotbar.

## 2026-12: Turning Instant Replay off saves the session
With long replays on, turning it off used to delete hours of footage without a word. Now it becomes a clip, with each saved replay highlighted; those replays are still clips of their own. Without long replays only the last minutes exist, and off still just means off. Quitting doesn't save, so an update or logging out never writes a huge file.

## 2026-12: Long replays only keep games
Everything on screen goes into a replay, messages and passwords included. In memory that's gone in minutes; on a drive for hours it isn't. So by default only games are written, and "Everything on screen" is a choice that says what it means. Windows doesn't say what's a game, so there anything fullscreen counts unless you turn that off.

## 2026-12: Overlapping replays go by time, not pictures
Each clip notes when its footage was captured, so comparing two is a subtraction. Comparing the pictures would also cover older clips, at the cost of reading every one of them.

## 2026-12: A backup only adds files
Unstarring or deleting a clip leaves its copy alone, and a missing folder is never created, because an unplugged drive would then quietly fill the main one. Uploading is left to the synced folder's own app, so Rewind needs no accounts.

## 2026-12: The Mac compresses system sound and mic as they arrive
It costs about 0.7% of a core per track, measured, and cuts the memory for sound by about 94%. Recording already compressed them, and saving a replay no longer has to. Apple's file writer only notes AAC's warm-up when each packet carries two markers, one of which isn't documented; the self-test fails if that ever stops working.

## 2026-12: Draft first, then build Windows, then publish
The Windows files used to be built after a release was public, so a failed build would have left it without them. Now the release stays a draft until all its files are there. Publishing one without its Windows files still builds them, as a fallback.

## 2026-12: Windows keeps a recording's index in a second file
An MP4 can't be opened without its index, which is written last. The Mac can write it in pieces with one setting. On Windows Rewind has its own MP4 writer, and keeping a separate list of samples was a smaller change than writing MP4s in pieces. The finished file is also the same ordinary kind as before.

## 2026-12: Stop recording with 500 MB left
Finishing a file needs some room, and a completely full drive causes trouble for everything else. Network drives that don't report their free space aren't checked.

## 2026-12: Cleanup needs the full dated name
Any file starting with "Replay " used to count, so a clip renamed to "Replay best clutch" could go to the Trash. The clip list still uses the looser rule, because showing too much does no harm.

## 2026-12: A replay's frames share blocks of memory (Windows)
.NET let old frames pile up until a replay took twice its size: 297 MB for 149 MB of footage at 26 Mbps, 1,793 MB for 859 MB at 150. In blocks that are used again it's 171 and 922 MB, measured with made-up frames on a Mac. .NET's own memory-saving setting got close too, but stopped everything for up to 0.56 seconds, which would cost frames.

## 2026-12: No infinite replay in memory
At 50 Mbps an hour is over 20 GB. Longer replays need older footage moved to the drive, which long replays now do. A special compressed format was rejected: the video is already compressed.

## 2026-12: Our own MP3 encoder (inferred)
It's in the Save as MP3 add-on now.

macOS has none, and neither do some editions of Windows. A library would have been the Mac app's only dependency. At 192 kbps a simple encoder is good enough for game sound.

## 2026-12: Keys are read, not listened to
"Record keys and clicks" asks the system about a fixed set of keys about 125 times a second, only while a game is in front. It doesn't hook the keyboard, so other keys are never seen. It's off by default.

## 2026-12: The phone page isn't encrypted (inferred)
A phone won't trust a certificate made by an app on your computer. The page is off by default, read-only, and its address has a random key. Settings says to use it on Wi-Fi you trust.

## 2026-11: Notes are stored on the clip itself (inferred)
A database would lose track of clips that are moved or renamed outside Rewind. Notes on the file go with it. They're lost on drives that can't hold them, such as exFAT on Windows, and that's accepted.

## 2026-11: Every app's sound on its own track, but only the first plays (inferred)
Players and Discord play the first track, so it has to be the full mix. The others are for picking sounds when you trim.

## 2026-11: Originals are kept
Trim, convert, share and Free up space write a new file. Whatever is replaced or removed goes to the Trash or Recycle Bin.

## 2026-11: Rewind's own certificates (inferred)
This avoids paying for a developer account for a free app. The updater trusts only a copy signed with the same certificate, which is what matters for updates. The cost is a warning at first launch.

## 2026-11: Desktop Duplication before Windows.Graphics.Capture
The newer method makes Windows hide the mouse pointer in some fullscreen games. Rewind falls back to it when duplication isn't available.

## 2026-11: Rewind isn't hidden from screen sharing on Windows
Hiding its windows also hid them from people watching through Discord, OBS or Teams. The clip holds its last frame while the overlay is open instead.

## 2026-11: Encoder settings on Windows were measured
Best quality preset, 2-second keyframes and a slightly lower bitrate gave smaller files at the same quality in `--quality-test`. AV1 uses the same settings without having been measured. The preset may cost FPS on some cards; see TECHNICAL_DEBT.

## 2026-11: No B-frames, frequent keyframes
Clips can then be cut and saved without re-encoding, which makes saving nearly instant. The cost is slightly larger files.

## 2026-11: No hidden windows over a game on the Mac
Any window on a fullscreen game's Space stops macOS sending the game's frames straight to the display. That costs FPS and adds lag.

## 2026-11: Two native apps instead of one shared one (inferred)
Capture, encoding and overlays are almost entirely system-specific, so little could be shared. The cost is that features are built twice and shared rules are kept in step by hand.
