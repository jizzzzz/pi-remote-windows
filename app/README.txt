Pi Remote - laptop side

1. Run PiRemote-Setup-<version>.exe (no administrator rights needed; installs to
   %LOCALAPPDATA%\Programs\Pi Remote). When it finishes, Pi Remote asks for the Pi address and
   pairing code (for the clipboard and file transfer) and which side of the laptop the Pi's
   screen is on. Pi Remote then sits in the tray and starts at sign-in.
   Uninstall: Settings > Apps > Installed apps > Pi Remote. Settings and pairing are kept in
   %APPDATA%\PiRemote unless you choose to delete them.
2. Settings > Connection > Keyboard and mouse > Pair: type the 4-digit code the Pi shows,
   check the fingerprint on both screens and press Matches on both.
3. Share from the Pi (mouse icon next to the clock) or from the tray menu. Click Yes on the
   laptop unless "Always allow" is on. Move the pointer off the chosen edge to reach the Pi;
   Ctrl+Shift+Alt+Win brings it back.

Keyboard and mouse use PiLink (PiLink\bin\PiLink.exe, encrypted UDP 4260, see PiLink\).
If Windows Firewall asks about PiLink, allow it on Private networks.
Tray icon: right-click for Share / Stop sharing, Settings, Quit.
Lan Mouse is no longer used (removed 4 Dec 2026; copy in _backup-before-pilink-20261204).

Receiving files from the Pi ("Send to PC")
- Tray > File transfer settings: SSH username / port / optional key file / folder
  (default Downloads\Pi Remote). Set up SSH key installs a key once; Test connection checks it.
- Protocol (file-transfer-v1): see ~/pi-remote/README.md on the Pi. The /wait reply has a
  "transfers" array ({id, path|source_path, name|filename, size, status}). The laptop POSTs
  /transfer (X-Token): "accepted" first (downloads only on "accepted": true), then
  "done" + saved_as (full path), "failed" + detail, or "declined". Offers repeat; ids are
  remembered in %APPDATA%\PiRemote\transfers-seen.json so nothing is asked twice.
- The copy uses Windows OpenSSH scp (SFTP mode, host key checked, no password prompts) into
  a hidden .<id>.pi-remote-part file, renamed after success; existing files are never
  overwritten ("name (2).ext"). Log: %APPDATA%\PiRemote\transfer.log

Settings window (Pi Remote 2.0)
- Opening Pi Remote from the Start menu shows the settings window; starting at sign-in
  stays quiet in the tray (-Autostart). Opening it again while it runs brings the window
  forward. Tray: double-click or right-click > Settings.
- Connection: Pi address, Test, Pair again; Keyboard and mouse (PiLink): Pair, Remove,
  Always allow, screen side, pointer speed. General: start at sign-in, show window on open,
  share copied text, touchpad gestures, Win+Alt+M, monitor switch buttons.
  File transfer: SSH user/port/key, Set up SSH key, Test, folder. About: folders, Quit.
- Files: PiSettings.xaml (layout), PiSettings.ps1 (logic), PiPrompt.cs (glass prompts
  and the acrylic window backdrop). Options are saved in config.json "options".

Launcher
- "Pi Remote.exe" (Launcher.cs) starts PiRemote.ps1 with no console window; both shortcuts
  (Startup: -Autostart, Start menu: none) point to it. PiRemote.ico is the app icon.
  Rebuild both with Build-Launcher.ps1 after changing Launcher.cs.
