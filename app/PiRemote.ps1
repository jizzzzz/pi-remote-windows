# Pi Remote - laptop companion (Windows PowerShell 5.1+)
# Shares this laptop's keyboard and mouse with the Raspberry Pi through PiLink (PiLink\bin\PiLink.exe,
# an encrypted UDP link that finds the Pi by its key, not its IP). The Pi's share button asks, you
# click Allow (or start it from the tray), and the pointer moves onto the Pi past the screen edge.
# Runs in the system tray. Everything goes over PiLink (no IP address, no pairing token): while sharing,
# copied text is shared both ways; files go both ways (the Pi's "Send to PC", the tray's "Send files to
# the Pi"); touchpad scrolling and gestures, and Win+Alt+M (LG monitor input), are sent to the Pi.
#   PiRemote.ps1             run and show the settings window (Start menu shortcut)
#   PiRemote.ps1 -Autostart  run quietly in the tray (sign-in shortcut)
#   PiRemote.ps1 -Setup      first run: open Settings and pair with the Pi (started by PiRemote-Setup.exe)
# Opening it while it already runs just brings up the settings window of the running copy.
param([switch]$Setup, [switch]$Autostart, [switch]$Restart)

$ErrorActionPreference = 'Stop'
# Sharp text with Windows display scaling (e.g. 150%): declare DPI awareness before any window
# exists, otherwise Windows draws everything at 100% and stretches it (blurry, misaligned text).
try {
    Add-Type -Namespace PiRemote -Name Dpi -MemberDefinition @"
[DllImport("user32.dll")] public static extern bool SetProcessDpiAwarenessContext(IntPtr value);
[DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
[DllImport("shell32.dll", CharSet = CharSet.Unicode)] public static extern int SetCurrentProcessExplicitAppUserModelID(string id);
"@
    if (-not [PiRemote.Dpi]::SetProcessDpiAwarenessContext([IntPtr](-2))) { [void][PiRemote.Dpi]::SetProcessDPIAware() }   # -2 = system aware
    # Own taskbar identity: without it Windows groups our windows under powershell.exe and shows
    # the PowerShell icon on the taskbar. Same id as the notifications ($AppId below).
    [void][PiRemote.Dpi]::SetCurrentProcessExplicitAppUserModelID('PiRemote.Companion')
} catch {}
Add-Type -AssemblyName System.Windows.Forms, System.Drawing, Microsoft.VisualBasic, System.Net.Http

$Dir  = Join-Path $env:APPDATA 'PiRemote'
$Conf = Join-Path $Dir 'config.json'
New-Item -ItemType Directory -Force -Path $Dir | Out-Null

function Show-Msg($text, $icon = 'Information', $buttons = 'OK') {
    # Glass card when PiPrompt.cs is loaded (same look as everything else), else a Windows box.
    if ('PiGlassPrompt' -as [type]) {
        try {
            $parts = ([string]$text) -split "`n", 2
            $yn = ($buttons -eq 'YesNo')
            $c = [PiGlassPrompt]::new('Pi Remote', $parts[0].Trim(), '', $(if ($parts.Count -gt 1) { $parts[1].Trim() } else { '' }), $null,
                                      $(if ($yn) { 'Yes' } else { 'OK' }), $(if ($yn) { 'No' } else { $null }))
            $c.Glyph = [string][char]$(switch ($icon) { 'Error' { 0xEA39 } 'Warning' { 0xE7BA } 'Question' { 0xE9CE } default { 0xE946 } })
            $c.Warn = ($icon -eq 'Error' -or $icon -eq 'Warning')
            [void]$c.ShowDialog(); $a = $c.Answer; $c.Dispose()
            if ($yn) { return $(if ($a -eq 'yes') { 'Yes' } else { 'No' }) }
            return 'OK'
        } catch {}
    }
    # A hidden top-most owner keeps the dialog in front of other windows.
    $owner = New-Object System.Windows.Forms.Form -Property @{ TopMost = $true; ShowInTaskbar = $false }
    try { return [System.Windows.Forms.MessageBox]::Show($owner, $text, 'Pi Remote', $buttons, $icon) }
    finally { $owner.Dispose() }
}

function Get-StartupLnk { Join-Path ([Environment]::GetFolderPath('Startup')) 'Pi Remote.lnk' }
function Get-StartMenuLnk { Join-Path ([Environment]::GetFolderPath('Programs')) 'Pi Remote.lnk' }
$LauncherExe = Join-Path $PSScriptRoot 'Pi Remote.exe'     # Launcher.cs: starts this script, no console
$AppIcon     = Join-Path $PSScriptRoot 'PiRemote.ico'
function Set-Shortcut([string]$lnk, [string]$extra) {
    $s = (New-Object -ComObject WScript.Shell).CreateShortcut($lnk)
    if (Test-Path $LauncherExe) {
        $s.TargetPath = $LauncherExe                            # a GUI program: never a console window
        $s.Arguments = $extra
    } else {
        # Fallback: conhost --headless hides the console (it may still flash on Windows 11).
        $s.TargetPath = (Join-Path $env:WINDIR 'System32\conhost.exe')
        $s.Arguments = "--headless $(Get-HiddenArgs $extra)"
    }
    $s.WorkingDirectory = $PSScriptRoot
    $s.IconLocation = $(if (Test-Path $AppIcon) { "$AppIcon,0" } else { (Join-Path $env:WINDIR 'System32\main.cpl') + ',0' })
    $s.Description = 'Pi Remote: share keyboard and mouse with the Raspberry Pi'
    $s.Save()
}
function Get-StartAtSignIn { Test-Path (Get-StartupLnk) }
function Set-StartAtSignIn([bool]$on) {
    if ($on) { Set-Shortcut (Get-StartupLnk) '-Autostart' }        # quiet at sign-in
    elseif (Test-Path (Get-StartupLnk)) { Remove-Item (Get-StartupLnk) -Force }
}
function Install-Startup {
    Set-StartAtSignIn $true
    Set-Shortcut (Get-StartMenuLnk) ''                              # Start menu: opens settings
}
function Update-Shortcuts {
    # Older versions used the same arguments for both shortcuts.
    # Later versions start through Pi Remote.exe instead of conhost.
    try {
        $sh = New-Object -ComObject WScript.Shell
        $useExe = Test-Path $LauncherExe
        if (Get-StartAtSignIn) {
            $l = $sh.CreateShortcut((Get-StartupLnk))
            if ($l.Arguments -notmatch '-Autostart' -or ($useExe -and $l.TargetPath -ne $LauncherExe)) { Set-StartAtSignIn $true }
        }
        $sm = Get-StartMenuLnk
        $l = if (Test-Path $sm) { $sh.CreateShortcut($sm) } else { $null }
        if (-not $l -or $l.Arguments -match '-Autostart|-Setup' -or ($useExe -and $l.TargetPath -ne $LauncherExe)) { Set-Shortcut $sm '' }
    } catch {}
}

function Get-HiddenArgs([string]$extra = '') {
    $ps = Join-Path $env:WINDIR 'System32\WindowsPowerShell\v1.0\powershell.exe'
    ("`"$ps`" -NoProfile -WindowStyle Hidden -ExecutionPolicy Bypass -File `"$PSCommandPath`" $extra").TrimEnd()
}

function Start-Hidden([string]$extra = '') {
    if (Test-Path $LauncherExe) {
        if ($extra) { Start-Process -FilePath $LauncherExe -ArgumentList $extra } else { Start-Process -FilePath $LauncherExe }
    } else {
        Start-Process -FilePath (Join-Path $env:WINDIR 'System32\conhost.exe') -ArgumentList "--headless $(Get-HiddenArgs $extra)"
    }
}

function Initialize-Config {
    # First run (or a config from an older version): PiLink finds the Pi by its key, so there is no
    # address or token to ask for. Keep the user's options and download folder.
    $old = $null
    if (Test-Path $Conf) { try { $old = Get-Content $Conf -Raw | ConvertFrom-Json } catch {} }
    $new = [ordered]@{ version = 3 }
    if ($old -and $old.options) { $new['options'] = $old.options }
    if ($old -and $old.transfer -and $old.transfer.dest) { $new['transfer'] = [pscustomobject]@{ dest = [string]$old.transfer.dest } }
    $new | ConvertTo-Json -Depth 4 | Set-Content -Path $Conf -Encoding UTF8
}

. (Join-Path $PSScriptRoot 'PiSettings.ps1')       # settings window (functions only)

# ---- setup / single instance ------------------------------------------------------------
# First run: Settings opens on Connection and starts pairing; the Pi shows a 4-digit code.
$script:firstRun = $false
$cfg0 = $null
if (Test-Path $Conf) { try { $cfg0 = Get-Content $Conf -Raw | ConvertFrom-Json } catch {} }
if (-not $cfg0 -or -not $cfg0.version -or [int]$cfg0.version -lt 3) { Initialize-Config; $script:firstRun = $true }
$mutex = New-Object System.Threading.Mutex($false, 'Local\PiRemoteCompanion')
$owned = $false
try { $owned = $mutex.WaitOne($(if ($Restart) { 20000 } else { 0 })) }
catch [System.Threading.AbandonedMutexException] { $owned = $true }   # previous copy was killed
if (-not $owned) {
    # Already running: opened by hand -> ask that copy to show its settings window.
    if (-not $Autostart) {
        try { [void][System.Threading.EventWaitHandle]::OpenExisting('Local\PiRemoteShowSettings').Set() } catch {}
    }
    exit 0
}
$script:showEvt = New-Object System.Threading.EventWaitHandle($false, [System.Threading.EventResetMode]::AutoReset, 'Local\PiRemoteShowSettings')

$cfg = Get-Content $Conf -Raw | ConvertFrom-Json

# ---- options (config.json "options"; changed in the settings window) ---------------------------
$OptDefaults = @{ showOnOpen = $true; clipboard = $true; touch = $true; hotkey = $true }
function Get-Opt([string]$name) {
    $o = $cfg.options
    if ($o -and $null -ne $o.$name) { return [bool]$o.$name }
    $OptDefaults[$name]
}
function Save-Config { $cfg | ConvertTo-Json -Depth 6 | Set-Content -Path $Conf -Encoding UTF8 }
function Set-Opts([hashtable]$values) {
    $o = @{}; foreach ($k in $OptDefaults.Keys) { $o[$k] = Get-Opt $k }
    foreach ($k in $values.Keys) { $o[$k] = [bool]$values[$k] }
    $cfg | Add-Member -NotePropertyName options -NotePropertyValue ([pscustomobject]$o) -Force
    Save-Config
}
Update-Shortcuts
if ($script:firstRun -and -not (Get-StartAtSignIn)) { Install-Startup }
# -Setup / first run: Settings opens and pairing starts by itself if nothing is paired yet.
$script:autoPair = $Setup -or $script:firstRun
$script:openSettings = $script:autoPair -or ((-not $Autostart) -and (Get-Opt 'showOnOpen'))

# ---- touchpad gestures (PiTouch.cs): 2-finger scroll, swipes, tap, pinch -> PiLink ----------------
# Sent only while the pointer is on the Pi; Windows' own touchpad gestures pause meanwhile.
# The bridge calls PiLinkAgent.Send directly from its own thread (Set-TouchSink, after each start).
$TouchLog = Join-Path $Dir 'touch.log'
$script:touch = $null
function Write-TouchLog($line) {
    try {
        if ((Test-Path $TouchLog) -and (Get-Item $TouchLog).Length -gt 256KB) { Move-Item $TouchLog "$TouchLog.1" -Force }
        "$(Get-Date -Format 'yyyy-MM-dd HH:mm:ss') $line" | Add-Content -Path $TouchLog
    } catch {}
}
function Enable-Touch([bool]$on) {
    if ($on -and -not $script:touch) {
        try {
            if (-not ('PiTouchBridge' -as [type])) {
                Add-Type -TypeDefinition ([IO.File]::ReadAllText((Join-Path $PSScriptRoot 'PiTouch.cs'))) -ReferencedAssemblies System.Windows.Forms
            }
            $script:touch = [PiTouchBridge]::new((Join-Path $Dir 'touchpad-restore.txt'))
            Set-TouchSink
            $script:touch.Start()
        } catch { Write-TouchLog "touchpad gestures off: $($_.Exception.Message)"; $script:touch = $null }
    } elseif (-not $on -and $script:touch) {
        try { $script:touch.Stop() } catch {}          # also gives Windows its gestures back
        $script:touch = $null
    }
}
function Set-TouchSink {
    # A plain .NET delegate to the current PiLinkAgent.Send (never a script block: it runs on the touch thread).
    if (-not $script:touch) { return }
    $a = $null; try { $a = $script:pl.agent } catch {}
    $script:touch.Sink = $(if ($a) { [Delegate]::CreateDelegate([Action[string]], $a, 'Send') } else { $null })
}
function Set-OnPi([bool]$on) {
    if ($script:touch -and $script:touch.OnPi -ne $on) { $script:touch.OnPi = $on; Write-TouchLog "pointer on Pi: $on" }
}
# ---- LG monitor input: Win+Alt+M toggles laptop <-> Pi; tray menu picks one ------------------
# The Pi does the switching over DDC (PiLink gestures monitor_pi | monitor_other | monitor_toggle; they
# work with sharing off too). While the pointer is on the Pi, PiLink forwards Win+Alt+M and the Pi's own
# keybind (rc.xml) handles it; on the laptop this hotkey does.
function Send-Monitor([string]$what) {   # pi | other | toggle
    Send-PiLink @{ cmd = 'gesture'; g = "monitor_$what" }
    Write-TouchLog "monitor -> $what"
}
$script:hotkey = $null; $script:hotkeySeen = 0
try {
    Add-Type -ReferencedAssemblies System.Windows.Forms -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
using System.Windows.Forms;
public class PiHotkey : NativeWindow {
    [DllImport("user32.dll")] static extern bool RegisterHotKey(IntPtr h, int id, uint mods, uint vk);
    [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr h, int id);
    public int Presses;
    public bool Registered;
    public PiHotkey(uint mods, uint vk) {
        CreateHandle(new CreateParams());
        Registered = RegisterHotKey(Handle, 1, mods | 0x4000, vk);   // 0x4000 = MOD_NOREPEAT
    }
    protected override void WndProc(ref Message m) {
        if (m.Msg == 0x0312) Presses++;                               // WM_HOTKEY (dispatched by DoEvents)
        base.WndProc(ref m);
    }
    public void Release() { UnregisterHotKey(Handle, 1); DestroyHandle(); }
}
'@
} catch { Write-TouchLog "monitor hotkey off: $($_.Exception.Message)" }
function Enable-Hotkey([bool]$on) {
    if ($on -and -not $script:hotkey -and ('PiHotkey' -as [type])) {
        $script:hotkey = [PiHotkey]::new(0x1 -bor 0x8, 0x4D)   # Alt + Win + M
        $script:hotkeySeen = 0
        if (-not $script:hotkey.Registered) { Write-TouchLog 'Win+Alt+M is taken by another app: use the tray menu' }
    } elseif (-not $on -and $script:hotkey) {
        $script:hotkey.Release(); $script:hotkey = $null
    }
}
Enable-Hotkey (Get-Opt 'hotkey')

# ---- files and prompts ----------------------------------------------------------------------------
# Files go over PiLink (spec 7.3): the Pi offers a file (PiLink event "file_offer"), the user accepts or
# declines, PiLink.exe downloads it into the destination folder (new name if taken, never overwrites) and
# tells the Pi the result. "Send files to the Pi" (tray) uploads with PiLink too; the Pi saves them in
# ~/Downloads/PiLink. Offers repeat until answered; PiLink.exe de-duplicates them.
$XferLog = Join-Path $Dir 'transfer.log'
$script:offers = @{}                                 # fid -> offer waiting for the user's answer
$script:balloonFile = $null; $script:balloonAt = [DateTime]::MinValue

function Write-XferLog($line) {
    try {
        if ((Test-Path $XferLog) -and (Get-Item $XferLog).Length -gt 256KB) { Move-Item $XferLog "$XferLog.1" -Force }
        "$(Get-Date -Format 'yyyy-MM-dd HH:mm:ss') $line" | Add-Content -Path $XferLog -Encoding UTF8
    } catch {}
}
# Liquid-glass prompts (PiPrompt.cs); plain Windows dialogs if it can't load.
$script:glass = $false
try {
    if (-not ('PiGlassPrompt' -as [type])) {        # the pairing window may have loaded it already
        Add-Type -TypeDefinition ([IO.File]::ReadAllText((Join-Path $PSScriptRoot 'PiPrompt.cs'))) -ReferencedAssemblies System.Windows.Forms, System.Drawing
    }
    $script:glass = $true
} catch { Write-XferLog "glass prompts off: $($_.Exception.Message)" }
function Get-PromptAnswer($f) {
    if ($f -is [System.Windows.Forms.Form] -and $f.Tag -is [hashtable]) { return $f.Tag['answer'] }
    $f.Answer
}
function Show-ShareRequest([string]$piName = 'the Pi') {
    # The Pi asks for this laptop's keyboard and mouse. Returns $true for Allow.
    if ($script:glass) {
        try {
            $p = [PiGlassPrompt]::new('Pi Remote', 'Share your keyboard and mouse?', $piName,
                ("$piName asked to use this laptop's keyboard and mouse. Move the pointer off the $(Get-SideText) screen edge to reach it; " +
                 "Ctrl+Shift+Alt+Win or the tray icon brings it back. To skip this question, turn on Always allow in Settings."),
                $null, 'Allow', 'Not now')
            $p.Glyph = [string][char]0xE962            # mouse
            [void]$p.ShowDialog()
            $a = $p.Answer; $p.Dispose()
            return ($a -eq 'yes')
        } catch { Write-XferLog "share prompt: $($_.Exception.Message)" }
    }
    (Show-Msg "The Raspberry Pi is asking to use this laptop's keyboard and mouse.`n`nAllow it?" 'Question' 'YesNo') -eq 'Yes'
}
function Get-DownloadsDir {
    try {
        $p = (New-Object -ComObject Shell.Application).NameSpace('shell:Downloads').Self.Path
        if ($p -and [IO.Directory]::Exists($p)) { return $p }
    } catch {}
    Join-Path $env:USERPROFILE 'Downloads'
}
$XferDefaultDest = Join-Path (Get-DownloadsDir) 'Pi Remote'

function Get-XferSettings {
    $t = $cfg.transfer
    [pscustomobject]@{ dest = $(if ($t -and $t.dest) { [string]$t.dest } else { $XferDefaultDest }) }
}
function Save-XferSettings($s) {
    $cfg | Add-Member -NotePropertyName transfer -NotePropertyValue ([pscustomobject]@{ dest = [string]$s.dest }) -Force
    Save-Config
}

function Format-Size([long]$n) {
    if ($n -lt 1KB) { "$n bytes" } elseif ($n -lt 1MB) { '{0:N1} KB' -f ($n / 1KB) }
    elseif ($n -lt 1GB) { '{0:N1} MB' -f ($n / 1MB) } else { '{0:N2} GB' -f ($n / 1GB) }
}
function ConvertTo-ProcArg([string]$a) {
    # One argument quoted by the Windows rules (CommandLineToArgvW).
    if ($a.Length -gt 0 -and $a -notmatch '[\s"]') { return $a }
    '"' + (($a -replace '(\\*)"', '$1$1\"') -replace '(\\+)$', '$1$1') + '"'
}

# ---- notices: glass cards like the prompts (bottom-right, close by themselves) -------------------
$script:toasts = New-Object System.Collections.ArrayList

# Every notice is also posted, without a second pop-up, to the Windows notification centre, so a
# missed one can be read there later. Needs an app id on the Start menu shortcut and in the registry.
$AppId  = 'PiRemote.Companion'
$AppPng = Join-Path $PSScriptRoot 'PiRemote.png'
$script:winNotify = $false
function Register-Notices {
    try {
        if (-not (Test-Path $AppPng) -and (Test-Path $AppIcon)) {
            $ic = New-Object System.Drawing.Icon $AppIcon, 256, 256
            $ic.ToBitmap().Save($AppPng, [System.Drawing.Imaging.ImageFormat]::Png); $ic.Dispose()
        }
        [PiNotify]::RegisterAppId($AppId, 'Pi Remote', $(if (Test-Path $AppPng) { $AppPng } else { '' }))
        if (Test-Path (Get-StartMenuLnk)) { [PiNotify]::SetShortcutAppId((Get-StartMenuLnk), $AppId) }
        [void][Windows.UI.Notifications.ToastNotificationManager, Windows.UI.Notifications, ContentType = WindowsRuntime]
        [void][Windows.Data.Xml.Dom.XmlDocument, Windows.Data.Xml.Dom.XmlDocument, ContentType = WindowsRuntime]
        $script:winNotify = $true
    } catch { Write-XferLog "notification centre off: $($_.Exception.Message)" }
}
function Send-WinNotice([string]$heading, [string]$text, [string]$file = '') {
    if (-not $script:winNotify) { return }
    try {
        $esc = { param($s) [Security.SecurityElement]::Escape([string]$s) }
        $launch = ''      # clicking it opens Pi Remote; for a received file, its folder
        if ($file) { $launch = " activationType=`"protocol`" launch=`"$(& $esc ([Uri](Split-Path $file)).AbsoluteUri)`"" }
        $logo = if (Test-Path $AppPng) { "<image placement=`"appLogoOverride`" hint-crop=`"none`" src=`"$(& $esc ([Uri]$AppPng).AbsoluteUri)`"/>" } else { '' }
        $xml = "<toast$launch><visual><binding template=`"ToastGeneric`"><text>$(& $esc $heading)</text><text>$(& $esc $text)</text>$logo</binding></visual><audio silent=`"true`"/></toast>"
        $doc = New-Object Windows.Data.Xml.Dom.XmlDocument
        $doc.LoadXml($xml)
        $n = [Windows.UI.Notifications.ToastNotification]::new($doc)
        $n.SuppressPopup = $true                      # the glass card is the pop-up
        $n.Group = 'pi-remote'
        [Windows.UI.Notifications.ToastNotificationManager]::CreateToastNotifier($AppId).Show($n)
    } catch { Write-XferLog "notification centre: $($_.Exception.Message)" }
}
function Show-Toast([string]$heading, [string]$text, [string]$kind = 'info', [string]$file = '') {
    # kind: info | ok | warn. With $file the card shows its icon and name and a "Show file" button.
    if ($script:glass) {
        try {
            $img = $null; $name = ''
            if ($file) { $img = [PiGlassPrompt]::FileIcon($file); $name = [IO.Path]::GetFileName($file) }
            $action = $null; if ($file) { $action = 'Show file' }
            $p = [PiGlassPrompt]::new('Pi Remote', $heading, $name, $text, $img, $action, $null)
            if (-not $img) { $p.Glyph = [string][char]$(switch ($kind) { 'ok' { 0xE73E } 'warn' { 0xE7BA } default { 0xE946 } }) }
            $p.Warn = ($kind -eq 'warn')
            $p.AutoCloseMs = $(if ($kind -eq 'warn') { 12000 } else { 7000 })
            $p.Show()
            [void]$script:toasts.Add(@{ p = $p; file = $file })
            Send-WinNotice $heading $(if ($file) { "$([IO.Path]::GetFileName($file))  $([char]0xB7)  $text" } else { $text }) $file
            return
        } catch { Write-XferLog "notice: $($_.Exception.Message)" }
    }
    if ($text.Length -gt 240) { $text = $text.Substring(0, 237) + '...' }
    $script:balloonFile = $file; $script:balloonAt = [DateTime]::Now
    $tray.ShowBalloonTip(6000, $heading, $text, $(if ($kind -eq 'warn') { 'Warning' } else { 'Info' }))
}
function Update-Toasts {
    for ($i = $script:toasts.Count - 1; $i -ge 0; $i--) {
        $n = $script:toasts[$i]
        if (-not $n.p.Answer) { continue }
        if ($n.p.Answer -eq 'yes' -and $n.file -and [IO.File]::Exists($n.file)) {
            Start-Process explorer.exe -ArgumentList ('/select,' + (ConvertTo-ProcArg $n.file))
        }
        $n.p.Dispose(); $script:toasts.RemoveAt($i)
    }
}
if ($script:glass) { Register-Notices }

function Get-ShortPath([string]$d) {
    if ($d.StartsWith("$env:USERPROFILE\", [StringComparison]::OrdinalIgnoreCase)) { return $d.Substring($env:USERPROFILE.Length + 1) }
    $d
}

function Show-XferPrompt($o) {
    # Not modal: the tray loop (PiLink events, clipboard, other offers) keeps running meanwhile.
    $dest = (Get-XferSettings).dest
    if ($script:glass) {
        try {
            $dot = [string][char]0xB7
            $type = [PiGlassPrompt]::FileTypeName($o.Name)
            $details = "$(if ($type) { "$type  $dot  " })$(if ($o.Size -ge 0) { Format-Size $o.Size })`nSaves to $(Get-ShortPath $dest)"
            $p = [PiGlassPrompt]::new("Pi Remote  $dot  from $($o.Pi)", 'Receive a file from the Pi?', $o.Name, $details,
                                      [PiGlassPrompt]::FileIcon($o.Name), 'Accept', 'Decline')
            $p.Show()
            return $p
        } catch { Write-XferLog "glass prompt: $($_.Exception.Message)" }
    }
    $pad = New-Object System.Windows.Forms.Padding 14
    $f = New-Object System.Windows.Forms.Form -Property @{
        Text = 'Pi Remote: file from the Pi'; FormBorderStyle = 'FixedDialog'; MaximizeBox = $false; MinimizeBox = $false
        StartPosition = 'CenterScreen'; TopMost = $true; AutoSize = $true; AutoSizeMode = 'GrowAndShrink'; Padding = $pad
    }
    $f.Tag = @{ answer = $null }
    $g = New-Object System.Windows.Forms.TableLayoutPanel -Property @{ ColumnCount = 1; AutoSize = $true; AutoSizeMode = 'GrowAndShrink' }
    $l = New-Object System.Windows.Forms.Label -Property @{
        AutoSize = $true; MaximumSize = (New-Object System.Drawing.Size 520, 0); UseMnemonic = $false
        Text = ("$($o.Pi) wants to send this file to the laptop:`n`n" +
                "File:   $($o.Name)`nSize:   $(Format-Size $o.Size)`nSave to:   $dest`n`n" +
                "If a file with that name is already there, the new one gets a number added.")
    }
    $btns = New-Object System.Windows.Forms.FlowLayoutPanel -Property @{ AutoSize = $true; Anchor = 'Right'; WrapContents = $false; Margin = (New-Object System.Windows.Forms.Padding 0, 14, 0, 0) }
    $yes = New-Object System.Windows.Forms.Button -Property @{ Text = 'Accept'; AutoSize = $true }
    $no  = New-Object System.Windows.Forms.Button -Property @{ Text = 'Decline'; AutoSize = $true }
    $yes.add_Click({ $w = $this.FindForm(); $w.Tag['answer'] = 'yes'; $w.Close() })
    $no.add_Click({ $w = $this.FindForm(); $w.Tag['answer'] = 'no'; $w.Close() })
    $f.add_FormClosed({ if (-not $this.Tag['answer']) { $this.Tag['answer'] = 'no' } })   # closed with X = decline
    $btns.Controls.AddRange(@($yes, $no))
    $g.Controls.Add($l, 0, 0); $g.Controls.Add($btns, 0, 1)
    $f.Controls.Add($g)
    $f.CancelButton = $no                              # Esc declines; Enter does nothing by accident
    $f.Show(); $f.Activate()
    $f
}
function Receive-FileOffer($e) {
    $fid = [string]$e.fid
    if (-not $fid -or $script:offers.ContainsKey($fid)) { return }
    $size = [long]-1; [void][long]::TryParse([string]$e.size, [ref]$size)
    $o = [pscustomobject]@{ Fid = $fid; Name = [string]$e.name; Size = $size; Pi = $(if ($e.pi) { [string]$e.pi } else { 'the Pi' }); Form = $null }
    $script:offers[$fid] = $o
    Write-XferLog "offer $fid from $($o.Pi): $($o.Name) ($size bytes)"
    try { $o.Form = Show-XferPrompt $o }
    catch {
        Write-XferLog "prompt failed: $($_.Exception.Message)"
        $script:offers.Remove($fid)
        Send-PiLink @{ cmd = 'file_answer'; fid = $fid; accept = $false }
    }
}
function Close-FileOffer([string]$fid) {
    # The Pi withdrew the offer (another PC took it, or it was cancelled there).
    $o = $script:offers[$fid]
    if (-not $o) { return }
    if ($o.Form) { try { $o.Form.Close(); $o.Form.Dispose() } catch {} }
    $script:offers.Remove($fid)
    Write-XferLog "offer $fid withdrawn by the Pi"
}
function Update-Offers {
    foreach ($o in @($script:offers.Values)) {
        if (-not $o.Form) { continue }
        $a = Get-PromptAnswer $o.Form
        if (-not $a) { continue }
        try { $o.Form.Dispose() } catch {}
        $o.Form = $null; $script:offers.Remove($o.Fid)
        if ($a -ne 'yes') {
            Send-PiLink @{ cmd = 'file_answer'; fid = $o.Fid; accept = $false }
            Write-XferLog "declined $($o.Fid)"; continue
        }
        $dest = (Get-XferSettings).dest
        try { [void][IO.Directory]::CreateDirectory($dest) }
        catch {
            Show-Toast "Can't save the file" "The folder $dest can't be created: $($_.Exception.Message). Choose another one in Settings > File transfer." 'warn'
            Send-PiLink @{ cmd = 'file_answer'; fid = $o.Fid; accept = $false }
            continue
        }
        Send-PiLink @{ cmd = 'file_answer'; fid = $o.Fid; accept = $true; dir = $dest }
        Write-XferLog "accepted $($o.Fid) -> $dest"
    }
}
function Send-FilesToPi {
    $pi = Get-PiLinkPi
    if (-not $pi -or $pi.state -ne 'connected') { Show-Toast 'Pi not connected' 'Files can be sent once Pi Remote is connected to the Pi.' 'warn'; return }
    $d = New-Object System.Windows.Forms.OpenFileDialog -Property @{ Multiselect = $true; Title = "Send files to $($pi.name)" }
    $owner = New-Object System.Windows.Forms.Form -Property @{ TopMost = $true; ShowInTaskbar = $false }
    try {
        if ($d.ShowDialog($owner) -ne 'OK' -or -not $d.FileNames.Count) { return }
        Send-PiLink @{ cmd = 'send_files'; paths = @($d.FileNames) }
        Write-XferLog "sending $($d.FileNames.Count) file(s) to $($pi.name)"
        Show-Toast 'Sending to the Pi' ("$($d.FileNames.Count) file(s) to $($pi.name). They arrive in Downloads/PiLink there.") 'info'
    } finally { $owner.Dispose(); $d.Dispose() }
}
function Stop-AllXfers {
    # Unanswered offers: close the prompts; the Pi offers them again next time.
    foreach ($o in @($script:offers.Values)) { if ($o.Form) { try { $o.Form.Dispose() } catch {} } }
    $script:offers.Clear()
}
try {   # leftovers from a crash: only PiLink's own temporary files
    $d0 = (Get-XferSettings).dest
    if ([IO.Directory]::Exists($d0)) { Get-ChildItem -LiteralPath $d0 -Filter '.*.pilink-part' -Force | Remove-Item -Force }
} catch {}

# ---- tray icon ----------------------------------------------------------------------------
$tray = New-Object System.Windows.Forms.NotifyIcon
try {
    $tray.Icon = if (Test-Path $AppIcon) { New-Object System.Drawing.Icon $AppIcon, ([System.Windows.Forms.SystemInformation]::SmallIconSize) }
                 else { [System.Drawing.Icon]::ExtractAssociatedIcon((Join-Path $env:WINDIR 'System32\main.cpl')) }
}
catch { $tray.Icon = [System.Drawing.SystemIcons]::Application }
$tray.Visible = $true
$script:running = $true
$script:sharing = $false

$script:statusText = 'connecting...'
function Set-Status($text) { $script:statusText = $text; $tray.Text = ('Pi Remote: ' + $text).Substring(0, [Math]::Min(63, ('Pi Remote: ' + $text).Length)) }

# ---- PiLink: keyboard and mouse to the Pi ---------------------------------------------------
# PiLink.exe (PiLink\src, protocol in PiLink\ref\docs\PROTOCOL.md) runs for as long as Pi Remote
# does: it finds the Pi, keeps an encrypted session up, captures input while the pointer is on the
# Pi, and talks to this script in JSON lines (commands on stdin, events on stdout). Its own log is
# %APPDATA%\PiRemote\pilink.log; pairing and settings are in pilink.json there.
$PiLinkExe = Join-Path $PSScriptRoot 'PiLink\bin\PiLink.exe'
Add-Type -TypeDefinition @'
using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Text;
public class PiLinkAgent {
    Process p;
    public readonly ConcurrentQueue<string> Events = new ConcurrentQueue<string>();
    readonly string exe;
    public PiLinkAgent(string exe) { this.exe = exe; }
    public void Start() {
        var si = new ProcessStartInfo(exe) { UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true,
                                             CreateNoWindow = true, StandardOutputEncoding = new UTF8Encoding(false),
                                             WorkingDirectory = Path.GetDirectoryName(exe) };
        p = new Process { StartInfo = si };
        p.OutputDataReceived += (s, e) => { if (e.Data != null) Events.Enqueue(e.Data); };
        p.Start();
        p.BeginOutputReadLine();
    }
    public bool Running { get { try { return p != null && !p.HasExited; } catch { return false; } } }
    readonly object sendLock = new object();
    public void Send(string line) {   // also called from the touchpad thread (PiTouchBridge.Sink)
        lock (sendLock) { try { if (Running) { p.StandardInput.WriteLine(line); p.StandardInput.Flush(); } } catch { } }
    }
    public void Stop() {
        Send("{\"cmd\":\"quit\"}");
        try { if (p != null && !p.WaitForExit(4000)) p.Kill(); } catch { }
    }
}
'@
$PiLinkTrayLog = Join-Path $Dir 'pilink-tray.log'
function Write-PiLinkLog($line) {
    try {
        if ((Test-Path $PiLinkTrayLog) -and (Get-Item $PiLinkTrayLog).Length -gt 256KB) { Move-Item $PiLinkTrayLog "$PiLinkTrayLog.1" -Force }
        "$(Get-Date -Format 'yyyy-MM-dd HH:mm:ss') $line" | Add-Content -Path $PiLinkTrayLog
    } catch {}
}
# State seen by the tray and the settings window.
$script:pl = @{ agent = $null; restartAt = [DateTime]::MinValue; restarts = 0; ready = $false; settings = $null
                conns = @{}; devices = @(); scan = @(); scanDone = $true; scanSeq = 0; pair = $null; pairSeq = 0
                requests = New-Object System.Collections.ArrayList; shareId = $null; lostAt = [DateTime]::MinValue }
function Send-PiLink([hashtable]$o) {
    if ($script:pl.agent) { $script:pl.agent.Send(($o | ConvertTo-Json -Compress -Depth 4)) }
}
function Start-PiLinkAgent {
    $script:pl.ready = $false; $script:pl.conns = @{}
    if (-not (Test-Path $PiLinkExe)) { Write-PiLinkLog "missing $PiLinkExe"; $script:pl.restartAt = [DateTime]::Now.AddMinutes(1); return }
    try {
        $a = [PiLinkAgent]::new($PiLinkExe); $a.Start(); $script:pl.agent = $a
        Set-TouchSink
        Write-PiLinkLog 'PiLink started'
    } catch {
        Write-PiLinkLog "PiLink failed to start: $($_.Exception.Message)"
        $script:pl.restartAt = [DateTime]::Now.AddSeconds(15)
    }
}
function Stop-PiLinkAgent {
    if ($script:pl.agent) { $script:pl.agent.Stop(); $script:pl.agent = $null }
}
function Get-PiLinkPi {
    # The paired Pi to share with: the connected one first, else the first paired.
    $d = @($script:pl.devices)
    $c = $d | Where-Object { $_.state -eq 'connected' } | Select-Object -First 1
    if ($c) { return $c }
    $d | Select-Object -First 1
}
function Get-SideText {
    $e = if ($script:pl.settings) { [string]$script:pl.settings.edge } else { 'right' }
    @{ left = 'left'; right = 'right'; top = 'top'; bottom = 'bottom' }[$e]
}
function Update-PiLinkStatus {
    if ($script:sharing) { Set-Status 'sharing with the Pi'; return }
    $d = @($script:pl.devices)
    if (-not $script:pl.agent) { Set-Status 'starting PiLink...'; return }
    if (-not $d.Count) { Set-Status 'keyboard and mouse not paired'; return }
    $states = @($script:pl.conns.Values | ForEach-Object { $_.state })
    if ($states -contains 'connected') { Set-Status 'connected' }
    elseif ($states -contains 'offline') { Set-Status 'Pi not reachable' }
    elseif ($states -contains 'reconnecting') { Set-Status 'reconnecting...' }
    else { Set-Status 'connecting...' }
}
function Update-PiLink {
    $pl = $script:pl
    if (-not $pl.agent -or -not $pl.agent.Running) {
        if ($pl.agent) {
            $pl.agent = $null; $pl.conns = @{}; $pl.ready = $false
            Write-PiLinkLog 'PiLink exited'
            if ($script:sharing) { End-Sharing 'PiLink stopped, so sharing stopped. Restarting it ...' $false }
            $pl.restartAt = [DateTime]::Now.AddSeconds([Math]::Min(30, [Math]::Pow(2, $pl.restarts)))
            Update-PiLinkStatus
        }
        if ([DateTime]::Now -ge $pl.restartAt) { $pl.restarts++; Start-PiLinkAgent; Update-PiLinkStatus }
        return
    }
    $line = $null; $changed = $false
    while ($pl.agent.Events.TryDequeue([ref]$line)) {
        $e = $null
        try { $e = $line | ConvertFrom-Json } catch { continue }
        switch ([string]$e.ev) {
            'ready'    { $pl.ready = $true; $pl.settings = $e.settings; $pl.restarts = 0
                         # screen side chosen in the pairing window before PiLink was running
                         if ($cfg -and $cfg.PSObject.Properties['edge'] -and $cfg.edge) {
                             Send-PiLink @{ cmd = 'settings'; edge = [string]$cfg.edge }
                             $cfg.PSObject.Properties.Remove('edge'); try { Save-Config } catch {} } }
            'settings' { $pl.settings = $e.settings }
            'devices'  { $pl.devices = @($e.devices); $changed = $true }
            'conn'     { $pl.conns[[string]$e.id] = $e; $changed = $true
                         if ($e.state -eq 'offline') { Write-PiLinkLog "$($e.name) offline" } }
            'scan'     { $pl.scan = @($e.devices); $pl.scanDone = [bool]$e.done; $pl.scanSeq++ }
            'pair'     { $pl.pair = $e; $pl.pairSeq++
                         if ($e.stage -eq 'done') { Send-PiLink @{ cmd = 'devices' } } }
            'share_request' { [void]$pl.requests.Add($e) }
            'share'    {
                if ($e.on) {
                    $fresh = -not $script:sharing
                    $script:sharing = $true; $pl.shareId = [string]$e.id
                    $script:clipWinSeq = [PiRemote.Native]::GetClipboardSequenceNumber()   # only new copies
                    # Back after a short drop: no second "started" card.
                    if ($fresh -and ([DateTime]::Now - $pl.lostAt).TotalSeconds -gt 60) {
                        Show-Toast 'Sharing started' ("Move the pointer off the $(Get-SideText) edge of the screen to reach $($e.name). " +
                                                     'Ctrl+Shift+Alt+Win brings it back.') 'ok'
                    }
                } elseif ($script:sharing) {
                    $script:sharing = $false; $pl.shareId = $null; Set-OnPi $false
                    if ($e.lost) { $pl.lostAt = [DateTime]::Now; Write-PiLinkLog 'session lost while sharing' }
                    else { Show-Toast 'Sharing stopped' "Keyboard and mouse are back on this laptop." 'info' }
                }
                $changed = $true
            }
            'pointer'  { Set-OnPi ([bool]$e.on_pi) }
            'notice'   { Show-Toast 'Pi Remote' ([string]$e.text) 'info' }
            'error'    { Write-PiLinkLog "PiLink: $($e.text)" }
            # clipboard and files (PiLink spec section 7)
            'clip'     { if ($script:sharing -and -not $script:clipNoSync) { Set-ClipFromPi ([string]$e.text) } }
            'file_offer'  { try { Receive-FileOffer $e } catch { Write-XferLog "offer error: $($_.Exception.Message)" } }
            'file_cancel' { Close-FileOffer ([string]$e.fid) }
            'file_done'   { Write-XferLog "received $($e.fid) -> $($e.path)"
                            Show-Toast 'File received' "From $($e.pi), saved in $(Get-ShortPath (Split-Path ([string]$e.path)))" 'ok' ([string]$e.path) }
            'file_failed' { Write-XferLog "receive $($e.fid) failed: $($e.error)"
                            Show-Toast "Couldn't receive a file" "$($e.name): $($e.error)" 'warn' }
            'file_sent'   { Write-XferLog "sent $($e.path) -> $($e.saved_as)"
                            Show-Toast 'Sent to the Pi' "$($e.name) is in Downloads/PiLink on $($e.pi)$(if ($e.saved_as -and $e.saved_as -ne $e.name) { " as $($e.saved_as)" })." 'ok' }
            'send_failed' { Write-XferLog "send $($e.path) failed: $($e.error)"
                            Show-Toast "Couldn't send a file" "$($e.name): $($e.error)" 'warn' }
        }
    }
    if ($changed) { Update-PiLinkStatus }
    # The Pi asked for the keyboard and mouse ("Always allow" answers inside PiLink without asking).
    while ($pl.requests.Count) {
        $r = $pl.requests[0]; $pl.requests.RemoveAt(0)
        $allow = Show-ShareRequest ([string]$r.name)
        Send-PiLink @{ cmd = 'share_answer'; id = [string]$r.id; accept = [bool]$allow; always = $false }
    }
}
# ---- shared clipboard (text, only while sharing) ------------------------------------------
# Over PiLink: the Pi's copies arrive as "clip" events, ours go out with the "clip" command (PiLink
# sends short text inline and longer text, up to 1 MiB, over its stream channel). clipSync is the
# text both sides already have, so neither side sends it back. Line endings: CRLF here, LF there.
Add-Type -Namespace PiRemote -Name Native -MemberDefinition '[DllImport("user32.dll")] public static extern uint GetClipboardSequenceNumber();'
$ClipMax = 1MB
$script:clipSync = $null
$script:clipWinSeq = [PiRemote.Native]::GetClipboardSequenceNumber()

function Set-ClipFromPi([string]$text) {
    if (-not $text) { return }
    $script:clipSync = $text
    $win = $text -replace "`r?`n", "`r`n"
    for ($i = 0; $i -lt 5; $i++) {               # another app may hold the clipboard briefly
        try { [System.Windows.Forms.Clipboard]::SetText($win); break } catch { Start-Sleep -Milliseconds 40 }
    }
    $script:clipWinSeq = [PiRemote.Native]::GetClipboardSequenceNumber()
}
function Send-LocalClip {
    $seq = [PiRemote.Native]::GetClipboardSequenceNumber()
    if ($seq -eq $script:clipWinSeq) { return }
    $text = $null
    try {
        if ([System.Windows.Forms.Clipboard]::ContainsText()) { $text = [System.Windows.Forms.Clipboard]::GetText() }
    } catch { return }                            # locked right now: try again next round
    $script:clipWinSeq = $seq
    if (-not $text -or $text.Length -gt $ClipMax) { return }
    $text = $text -replace "`r`n", "`n"
    if ($text -ceq $script:clipSync) { return }
    if ([Text.Encoding]::UTF8.GetByteCount($text) -gt $ClipMax) { return }   # bigger copies stay local
    $script:clipSync = $text
    Send-PiLink @{ cmd = 'clip'; text = $text }        # PiLink sends it on its own threads: never blocks the tray
}

function End-Sharing($note, $tellPi) {
    Set-OnPi $false
    if ($tellPi) { Send-PiLink @{ cmd = 'stop_share' } }     # also releases a captured pointer at once
    $was = $script:sharing
    $script:sharing = $false; $script:pl.shareId = $null
    Update-PiLinkStatus
    if ($was -and $note) { Show-Toast 'Sharing stopped' $note 'info' }
}


$menu = New-Object System.Windows.Forms.ContextMenuStrip
$miSettings = $menu.Items.Add('Settings...')
$miSettings.Font = New-Object System.Drawing.Font($miSettings.Font, [System.Drawing.FontStyle]::Bold)
$miSettings.add_Click({ $script:openSettings = $true })
[void]$menu.Items.Add('-')
$miShare = $menu.Items.Add('Share keyboard and mouse with the Pi')
$miShare.add_Click({
    $pi = Get-PiLinkPi
    if ($pi) { Send-PiLink @{ cmd = 'share'; id = [string]$pi.id } }   # a paired PC is trusted: the Pi starts at once
})
$miStop = $menu.Items.Add('Stop sharing')
$miStop.add_Click({ End-Sharing '' $true })
$menu.add_Opening({
    $pi = Get-PiLinkPi
    $miShare.Text = $(if ($pi) { "Share keyboard and mouse with $($pi.name)" } else { 'Share keyboard and mouse (pair in Settings first)' })
    $miShare.Enabled = [bool]($pi -and $pi.state -eq 'connected' -and -not $script:sharing)
    $miStop.Enabled = [bool]$script:sharing
})
$menu.Items.Add('Monitor: show laptop').add_Click({ Send-Monitor 'other' })
$menu.Items.Add('Monitor: show Pi   (Win+Alt+M toggles)').add_Click({ Send-Monitor 'pi' })
[void]$menu.Items.Add('-')
$miSend = $menu.Items.Add('Send files to the Pi...')
$miSend.add_Click({ Send-FilesToPi })
$menu.add_Opening({
    $pi = Get-PiLinkPi
    $miSend.Text = $(if ($pi) { "Send files to $($pi.name)..." } else { 'Send files to the Pi...' })
    $miSend.Enabled = [bool]($pi -and $pi.state -eq 'connected')
})
$menu.Items.Add('Open received files').add_Click({ Open-ReceivedFolder })
[void]$menu.Items.Add('-')
$menu.Items.Add('Quit').add_Click({ $script:running = $false })
$tray.ContextMenuStrip = $menu
$tray.add_MouseDoubleClick({ $script:openSettings = $true })
$tray.add_BalloonTipClicked({
    # Only the "file received" balloon opens anything, and only while it is the latest one.
    $p = $script:balloonFile
    if ($p -and ([DateTime]::Now - $script:balloonAt).TotalMinutes -lt 2 -and [IO.File]::Exists($p)) {
        Start-Process explorer.exe -ArgumentList ('/select,' + (ConvertTo-ProcArg $p))
    }
})
Set-Status 'starting PiLink...'
Start-PiLinkAgent

# ---- main loop: PiLink events, clipboard, prompts; DoEvents keeps the tray responsive ---------------
function Step-MainBody {
    Update-PiLink
    if ($script:sharing -and -not $script:clipNoSync) { Send-LocalClip }
    if ($script:hotkey -and $script:hotkey.Presses -ne $script:hotkeySeen) {
        $script:hotkeySeen = $script:hotkey.Presses
        Send-Monitor 'toggle'
    }
    try { Update-Offers } catch { Write-XferLog "offer error: $($_.Exception.Message)" }
    if ($script:touch) { $l = $null; while ($script:touch.Logs.TryDequeue([ref]$l)) { Write-TouchLog $l } }
}

$script:inStep = $false
function Step-Main {
    # One round of the tray loop. Also driven by the settings window's timer while it is open;
    # a prompt opened inside a round pumps messages, so never re-enter.
    if ($script:inStep) { return }
    $script:inStep = $true
    try {
        if (-not (Get-Opt 'clipboard')) { $script:clipNoSync = $true } else { $script:clipNoSync = $false }
        Step-MainBody
        try { Update-Toasts } catch {}
    } finally { $script:inStep = $false }
}
while ($script:running) {
    [System.Windows.Forms.Application]::DoEvents()
    if ($script:showEvt.WaitOne(0)) { $script:openSettings = $true }
    if ($script:openSettings) { $script:openSettings = $false; [void](Show-PiSettings) }
    Step-Main
    Start-Sleep -Milliseconds 150
}
if ($script:sharing) { End-Sharing '' $true }   # quitting: stop sharing on the Pi too
Stop-PiLinkAgent
try { Stop-AllXfers } catch {}                  # no half-written files left behind
if ($script:touch) { $script:touch.Stop() }     # also gives Windows its touchpad gestures back
if ($script:hotkey) { $script:hotkey.Release() }
$tray.Visible = $false
$tray.Dispose()
$mutex.ReleaseMutex()
