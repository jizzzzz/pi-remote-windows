# Pi Remote (Windows)

Use a Windows laptop's keyboard, mouse and touchpad on a Raspberry Pi, with clipboard sync and file
transfer both ways. Everything goes over **PiLink** (encrypted UDP 4260 for input and control, encrypted TCP
4260 streams for long copied text and files; `docs/PiLink-Windows-spec.md`). The Pi side is the PiLink
daemon, published as [jizzzzz/pilink](https://github.com/jizzzzz/pilink). There is no HTTP port, token or SSH setup.

## Install

Run `PiRemote-Setup-<version>.exe`. It installs for the current user only (no administrator rights) to
`%LOCALAPPDATA%\Programs\Pi Remote`, adds Start menu and sign-in shortcuts and an Apps & features entry, then
starts Pi Remote, which opens PiLink pairing by itself on first run: type the 4-digit code the Pi shows, then
confirm the fingerprint on both screens.

- Silent install: `PiRemote-Setup-<version>.exe /S` (does not start the app)
- Uninstall: Settings > Apps > Installed apps > Pi Remote, or `Uninstall.exe /uninstall [/S] [/purge]`
  in the install folder. Settings and pairing in `%APPDATA%\PiRemote` are kept unless you choose to delete them
  (`/purge`).
- Firewall: run setup as administrator once to add an inbound rule for PiLink (UDP 4260, Private networks).
  Without it, Windows asks the first time PiLink runs.
- The installer is not code-signed, so SmartScreen may warn when it was downloaded from the internet.

## Build

Needs Windows 10/11 with .NET Framework 4.8 and Visual Studio 2022 or its Build Tools (for `csc.exe`). From
Windows PowerShell:

```powershell
.\build.ps1             # PiLink + tests + launcher + installer -> dist\PiRemote-Setup-<VERSION>.exe
.\build.ps1 -SkipTests
```

The version comes from `VERSION`. The tests are PiLink's protocol test vectors (`pilink\tests\Vectors.cs`
against `test-vectors.json`) and the key map check (`pilink\tests\Keys.cs`: every key as the low-level hook
reports it, including Right Shift's extended `E0 36`, plus a sweep of the current keyboard layout).

GitHub Actions runs the same build on every pull request and push to `main`, then installs and uninstalls the
result silently. The installer it built is attached to the run.

## Layout

| Path | What |
|---|---|
| `app/` | The tray app: `PiRemote.ps1` (main loop, tray, clipboard, file prompts), `PiSettings.ps1/.xaml` (settings window and PiLink pairing), `PiPrompt.cs` (glass prompts), `PiTouch.cs` (precision-touchpad scrolling/gestures) |
| `launcher/` | `Launcher.cs` = `Pi Remote.exe`, starts `PiRemote.ps1` with no console window. `Build-Launcher.ps1` redraws `PiRemote.ico` |
| `pilink/` | PiLink Windows agent (`PiLink.exe`, C#, BouncyCastle 2.4.0 in `lib/`), its build script and tests |
| `installer/` | `Setup.cs` (installer and uninstaller in one exe, payload embedded) and its manifest |
| `docs/` | PiLink spec (wire protocol, pairing, streams for clipboard and files) |

Installed layout: everything from `app/`, `Pi Remote.exe`, `Uninstall.exe`, `LICENSES.txt` and
`PiLink\bin\PiLink.exe` + `BouncyCastle.Cryptography.dll` (the path `PiRemote.ps1` expects).

## Licences

Third-party: Bouncy Castle (MIT), see `LICENSES.txt`.
