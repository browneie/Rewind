# Project context

Rewind keeps the last few minutes of your screen in memory, so you can save a clip after something happens. It also records normally, takes screenshots, and has an in-game overlay to watch, trim and share clips. It's free, GPL-3.0 licensed, and works without an account.

There are **two separate apps with the same design**: Swift for macOS (`Sources/Rewind`), C# for Windows (`windows/src`). They share one file, `Resources/phone.html`. Everything else that has to match is kept in step by hand; see [Shared rules](ARCHITECTURE.md#shared-rules).

## What matters, in order

1. **Never lose footage.** Not to a full drive, a crash, a quit or a bug.
2. **Don't slow the game down.** Encoding runs on the graphics hardware, and saving a clip doesn't re-encode.
3. **Stay out of the way.** Hotkeys work inside games, and the overlay stays out of clips.
4. **Keep things private.** No analytics. The network is used to check for updates and, if you turn it on, to show clips to a phone on the same Wi-Fi.
5. Everything else, including tidy code.

## Requirements

| | macOS | Windows |
|---|---|---|
| Runs on | macOS 15 or later, Apple Silicon and Intel | Windows 10 version 2004 or later, x64 and ARM64 |
| Build with | Xcode; GitHub uses its macOS 26 machines | .NET 10 SDK; Inno Setup for the installers |
| Settings | `UserDefaults`, `local.rewind.recorder` | `%APPDATA%\Rewind\settings.json` |
| Log | `~/Library/Logs/Rewind/rewind.log` | `%LOCALAPPDATA%\Rewind\rewind.log` |

## Build and test

macOS:

```bash
./build.sh                                              # build/Rewind.app
.build/release/Rewind --selftest /tmp/rewind-test       # exit code 0 when everything passed
```

Windows, from `windows`:

```powershell
.\build.ps1 -SelfTest                                   # needs a graphics card with a video encoder
.\build\Rewind.exe --selftest-basic $env:TEMP\rewind    # needs no graphics card or sound
```

Both self-tests make their own video and sound, so they need no screen permission. They cover the encoder, the replay buffer, saving, recording, a recording that was cut off, trimming, converting, sharing, running add-ons, cleanup, renaming, grouping by game, keys on clips and phone access. **They don't cover** real screen capture, real games, the overlay, hotkeys, updating or uninstalling. Those need a person.

| On GitHub | When | What |
|---|---|---|
| `mac.yml` | changes to the Mac app | builds it, runs the self-test |
| `windows.yml`, `check` | changes to the Windows app | builds it, runs `--selftest-basic`, checks that the version numbers agree |
| `windows.yml`, `release` | started by hand for a draft release | builds, signs and attaches the installers |

A change to one app doesn't start the other's check.

Releasing is described in the [README](../README.md#releasing). A release commit is named `release X.Y.Z [skip ci]`.

## Signing

Neither app is signed by a paid developer account, so macOS and SmartScreen warn the first time. Both are signed with Rewind's own certificates, and **the updater only installs a copy signed with the same certificate as the one running**. Losing a certificate means users have to update by hand once, which happened on the Mac with 2.3.1. The Mac certificate is in the keychain of the Mac that builds releases; the Windows one is in this repository's GitHub secrets.
