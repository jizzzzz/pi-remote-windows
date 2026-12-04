Pi Remote - laptop side (3.1)

1. Run PiRemote-Setup-<version>.exe (no administrator rights needed; installs to
   %LOCALAPPDATA%\Programs\Pi Remote). When it finishes, Pi Remote opens its settings window
   and starts pairing by itself: the Pi shows a 4-digit code, type it in, check that the
   fingerprint is the same on both screens and press Matches on both.
   (Pairing on the Pi is open by itself while no PC is paired; otherwise run: pilink pair)
   Uninstall: Settings > Apps > Installed apps > Pi Remote. Settings and pairing are kept in
   %APPDATA%\PiRemote unless you choose to delete them.
2. Share from the Pi (mouse icon next to the clock) or from the tray menu. Click Allow on the
   laptop unless "Always allow" is on. Move the pointer off the chosen edge to reach the Pi;
   Ctrl+Shift+Alt+Win brings it back.

Everything goes over PiLink (PiLink\bin\PiLink.exe; encrypted UDP 4260 for keyboard, mouse,
gestures and control, encrypted TCP 4260 for long copied text and files; see docs\ in the repo).
There is no Pi address, HTTP port or SSH setup any more: PiLink finds the Pi on the network.
If Windows Firewall asks about PiLink, allow it on Private networks.

- Copied text: while sharing, text copied on either side is pasted on the other (General >
  Share copied text). Up to 1 MB.
- Files from the Pi (Send to PC on the Pi): the laptop asks Accept / Decline, then saves into
  the folder in Settings > File transfer (default Downloads\Pi Remote). Existing files are never
  overwritten ("name (2).ext"). Log: %APPDATA%\PiRemote\transfer.log
- Files to the Pi: tray > Send files to <Pi>..., or Settings > File transfer > Choose files.
  The Pi saves them in ~/Downloads/PiLink.
- Touchpad: two-finger scrolling and gestures go to the Pi while sharing; Win+Alt+M switches
  the monitor input.

Settings window
- Opening Pi Remote from the Start menu shows the settings window; starting at sign-in stays
  quiet in the tray (-Autostart). Tray: double-click or right-click > Settings.
- Connection: PiLink pairing (Pair, Remove, Always allow), screen side, pointer speed.
  General: start at sign-in, show window on open, share copied text, touchpad gestures,
  Win+Alt+M, monitor switch buttons. File transfer: send files, folder for received files.
  About: version, folders, Quit.
- Files: PiSettings.xaml (layout), PiSettings.ps1 (logic), PiPrompt.cs (glass prompts and the
  acrylic window backdrop). Options are saved in %APPDATA%\PiRemote\config.json.

Launcher
- "Pi Remote.exe" (launcher\Launcher.cs) starts PiRemote.ps1 with no console window; both
  shortcuts (Startup: -Autostart, Start menu: none) point to it.
