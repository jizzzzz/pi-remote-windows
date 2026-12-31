# AGENTS.md

Guidance for AI coding agents (Codex, Claude Code, Copilot, Cursor and others) and for people working on
Pi Remote for Windows. Read this before changing code.

## What this is

The Windows side of Pi Remote: a tray app that shares a Windows PC's keyboard, mouse, touchpad,
clipboard and files with a Raspberry Pi over PiLink (encrypted UDP 4260 for input and control, encrypted
TCP 4260 streams for long text and files). The Pi side is [jizzzzz/pilink](https://github.com/jizzzzz/pilink).
Downloads and user docs live in [jizzzzz/PiRemote](https://github.com/jizzzzz/PiRemote).

## Build and tests (Windows only)

Needs Windows 10/11, .NET Framework 4.8 and Visual Studio 2022 or its Build Tools (`csc.exe`); run from
Windows PowerShell 5.1:

```powershell
.\build.ps1             # PiLink + its tests + launcher + installer -> dist\PiRemote-Setup-<VERSION>.exe
.\build.ps1 -SkipTests
```

- The tests are PiLink's protocol test vectors (`pilink\tests\Vectors.cs` against
  `pilink\tests\test-vectors.json`) and the key-map check (`pilink\tests\Keys.cs`).
- GitHub Actions (`.github/workflows/build.yml`) runs `build.ps1` and a silent install and uninstall on every
  pull request. Nothing here builds on Linux or macOS. If you cannot run `build.ps1`, say so in
  the pull request; don't claim a build or test result you did not see.
- `pilink\tests\test-vectors.json` must be the same file as `docs/test-vectors.json` in the pilink repo.

## Layout

| Path | What |
| --- | --- |
| `app/PiRemote.ps1` | main loop, tray icon, clipboard, file prompts |
| `app/PiSettings.ps1`, `app/PiSettings.xaml` | settings window and PiLink pairing |
| `app/PiPrompt.cs`, `app/PiTouch.cs` | prompts; precision-touchpad scrolling and gestures |
| `pilink/src/*.cs` | the PiLink agent (`PiLink.exe`): crypto, wire format, network, input capture, streams |
| `pilink/lib/` | BouncyCastle 2.4.0 (see `LICENSES.txt`) |
| `launcher/` | `Pi Remote.exe`, starts the app without a console window |
| `installer/` | per-user installer and uninstaller in one exe |
| `docs/PiLink-Windows-spec.md` | the protocol as implemented on Windows |

## Rules

- **The wire protocol is defined in the pilink repo** (`docs/PROTOCOL.md`). Changes start there, with new
  test vectors, and land in both repos.
- **Never log keystrokes, keys, MACs or clipboard contents.**
- The installer must keep working without administrator rights; keep settings in `%APPDATA%\PiRemote`.
- Don't add new third-party dependencies without updating `LICENSES.txt`.

## Picking an issue

Issues labelled [`good first issue`](https://github.com/jizzzzz/pi-remote-windows/issues?q=is%3Aissue+is%3Aopen+label%3A%22good+first+issue%22)
or [`help wanted`](https://github.com/jizzzzz/pi-remote-windows/issues?q=is%3Aissue+is%3Aopen+label%3A%22help+wanted%22)
are open for contributors. Comment before starting.

## Pull requests

- One focused change per PR. Say which Windows version you built and tested on, and with which Pi.
- AI-assisted pull requests are welcome when a person has reviewed and run the change; say so in the PR.
- By contributing you agree to release your work under the MIT licence.
