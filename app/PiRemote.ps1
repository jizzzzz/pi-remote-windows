# Pi Remote - laptop companion (Windows PowerShell 5.1+)
# Shares this laptop's keyboard and mouse with the Raspberry Pi through PiLink (PiLink\bin\PiLink.exe,
# an encrypted UDP link that finds the Pi by its key, not its IP). The Pi's share button asks, you
# click Allow (or start it from the tray), and the pointer moves onto the Pi past the screen edge.
# Runs in the system tray. While sharing, copied text is shared both ways (HTTP /wait + /clip), and
# the Pi can send files to this laptop (HTTP + scp); both still use the Pi address and pairing code.
#   PiRemote.ps1             run and show the settings window (Start menu shortcut)
#   PiRemote.ps1 -Autostart  run quietly in the tray (sign-in shortcut)
#   PiRemote.ps1 -Setup      pair with the Pi (also started by PiRemote-Setup.exe on first install)
# Opening it while it already runs just brings up the settings window of the running copy.
param([switch]$Setup, [switch]$Autostart, [switch]$Restart)

$ErrorActionPreference = 'Stop'
# Sharp text with Windows display scaling (e.g. 150%): declare DPI awareness before any window
# exists, otherwise Windows draws everything at 100% and stretches it (blurry, misaligned text).
try {
    Add-Type -Namespace PiRemote -Name Dpi -MemberDefinition @"
[DllImport("user32.dll")] public static extern bool SetProcessDpiAwarenessContext(IntPtr value);
[DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
"@
    if (-not [PiRemote.Dpi]::SetProcessDpiAwarenessContext([IntPtr](-2))) { [void][PiRemote.Dpi]::SetProcessDPIAware() }   # -2 = system aware
} catch {}
Add-Type -AssemblyName System.Windows.Forms, System.Drawing, Microsoft.VisualBasic, System.Net.Http

$Dir  = Join-Path $env:APPDATA 'PiRemote'
$Conf = Join-Path $Dir 'config.json'
$Port = 4250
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

function Ask($prompt, $default = '') {
    [Microsoft.VisualBasic.Interaction]::InputBox($prompt, 'Pi Remote setup', $default)
}

function New-Client($token) {
    $h = [System.Net.Http.HttpClient]::new()
    $h.Timeout = [TimeSpan]::FromSeconds(40)
    $h.DefaultRequestHeaders.Add('X-Token', $token)
    return $h
}

function Post-Json($client, $url, $obj) {
    $content = [System.Net.Http.StringContent]::new(($obj | ConvertTo-Json -Compress), [Text.Encoding]::UTF8, 'application/json')
    return $client.PostAsync($url, $content).GetAwaiter().GetResult()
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

function Run-Setup {
    # The glass pairing window (PiPair.xaml); the plain prompts below only if it cannot load.
    $r = Show-PairWizard
    if ($null -ne $r) { return [bool]$r }
    $old = if (Test-Path $Conf) { Get-Content $Conf -Raw | ConvertFrom-Json } else { $null }
    $pi = Ask "Raspberry Pi address (shown on the Pi: right-click the mouse icon next to the clock > Show pairing code)" ($(if ($old) { $old.pi } else { '' }))
    if (-not $pi) { return $false }
    $code = (Ask 'Pairing code from the Pi (like ABCD-EFGH-JKLM-NPQR)').Trim().ToUpper()
    if (-not $code) { return $false }
    $client = New-Client $code
    try {
        $r = $client.GetAsync("http://${pi}:$Port/ping").GetAwaiter().GetResult()
    } catch {
        Show-Msg "Can't reach the Pi at $pi.`nCheck the address and that both are on the same network." 'Error' | Out-Null
        return $false
    }
    if ([int]$r.StatusCode -eq 403) { Show-Msg 'That pairing code is not right. Check it on the Pi and try again.' 'Error' | Out-Null; return $false }
    $new = @{ pi = $pi; token = $code }
    foreach ($k in 'transfer', 'options') { if ($old -and $old.$k) { $new[$k] = $old.$k } }   # keep earlier settings
    $new | ConvertTo-Json -Depth 4 | Set-Content -Path $Conf -Encoding UTF8
    Install-Startup
    Show-Msg ("Connected to the Pi at $pi.`n`nPi Remote now runs in the tray and starts when you sign in. " +
              "Next, pair keyboard and mouse in Settings > Connection.") | Out-Null
    return $true
}

. (Join-Path $PSScriptRoot 'PiSettings.ps1')       # settings + pairing windows (functions only)

# ---- setup / single instance ------------------------------------------------------------
if ($Setup -or -not (Test-Path $Conf)) {
    if (-not (Run-Setup)) { exit 1 }
    if ($Setup) { Start-Hidden; exit 0 }      # run the tray without the setup console window
}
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

$cfg    = Get-Content $Conf -Raw | ConvertFrom-Json
$base   = "http://$($cfg.pi):$Port"
$client = New-Client $cfg.token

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
$script:openSettings = (-not $Autostart) -and (Get-Opt 'showOnOpen')

# ---- touchpad gestures (PiTouch.cs): 2-finger scroll, swipes, tap, pinch -> Pi (UDP 4251) -----
# Sent only while the pointer is on the Pi; Windows' own touchpad gestures pause meanwhile.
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
            $script:touch = [PiTouchBridge]::new($cfg.pi, 4251, $cfg.token, (Join-Path $Dir 'touchpad-restore.txt'))
            $script:touch.Start()
        } catch { Write-TouchLog "touchpad gestures off: $($_.Exception.Message)"; $script:touch = $null }
    } elseif (-not $on -and $script:touch) {
        try { $script:touch.Stop() } catch {}          # also gives Windows its gestures back
        $script:touch = $null
    }
}
Enable-Touch (Get-Opt 'touch')
function Set-OnPi([bool]$on) {
    if ($script:touch -and $script:touch.OnPi -ne $on) { $script:touch.OnPi = $on; Write-TouchLog "pointer on Pi: $on" }
}
# ---- LG monitor input: Win+Alt+M toggles laptop <-> Pi; tray menu picks one ------------------
# The Pi does the switching over DDC (gestures.py -> lg-input.py; inputs in gestures.json).
# While the pointer is on the Pi, PiLink forwards Win+Alt+M and the Pi's own keybind
# (rc.xml) handles it; on the laptop this hotkey does.
$script:monUdp = New-Object System.Net.Sockets.UdpClient
function Send-Monitor([string]$what) {   # pi | other | toggle
    $b = [Text.Encoding]::UTF8.GetBytes("PRT1 $($cfg.token) g monitor_$what")
    try { [void]$script:monUdp.Send($b, $b.Length, $cfg.pi, 4251) } catch {}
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

# ---- receive files from the Pi ("Send to PC") ---------------------------------------------
# Protocol: ~/pi-remote/README.md on the Pi ("file-transfer-v1"). The /wait reply carries
#   "transfers": [ {"id", "path" (alias "source_path"), "name" (alias "filename"), "size", "status": "queued"} ]
# next to cmd/state/clip, independent of sharing. Offers repeat every 30 s and after Pi restarts:
# ids are saved (transfers-seen.json) before prompting, so nothing is asked or downloaded twice.
# The laptop answers with POST /transfer (same X-Token pairing auth as /answer and /clip):
#   {"id", "status": "accepted"}   -> download only if the reply says "accepted": true
#   {"id", "status": "done", "saved_as": "C:\\full\\path"} | {"id", "status": "failed", "detail"} | {"id", "status": "declined"}
# The file is then pulled with Windows OpenSSH scp (SFTP mode, key login, normal host-key
# checking against %USERPROFILE%\.ssh\known_hosts), into a temporary file renamed on success.
$XferLog      = Join-Path $Dir 'transfer.log'
$XferSeenFile = Join-Path $Dir 'transfers-seen.json'
$SshDir = Join-Path $env:WINDIR 'System32\OpenSSH'
if (-not (Test-Path (Join-Path $SshDir 'scp.exe'))) {
    $c = Get-Command scp.exe -ErrorAction SilentlyContinue
    if ($c) { $SshDir = Split-Path $c.Source }
}
$ScpExe = Join-Path $SshDir 'scp.exe'
$SshExe = Join-Path $SshDir 'ssh.exe'
$script:xfers = @{}                                  # id -> transfer in progress (prompt, confirm, download)
$script:xferDone = @{}                               # id -> time finished (persisted: no repeats)
$script:xferReports = New-Object System.Collections.ArrayList   # results still to tell the Pi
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
    [pscustomobject]@{
        user     = $(if ($t -and $t.user) { [string]$t.user } else { '' })
        port     = $(if ($t -and $t.port) { [int]$t.port } else { 22 })
        identity = $(if ($t -and $t.identity) { [string]$t.identity } else { '' })
        dest     = $(if ($t -and $t.dest) { [string]$t.dest } else { $XferDefaultDest })
    }
}
function Save-XferSettings($s) {
    $all = Get-Content $Conf -Raw | ConvertFrom-Json        # keep pi / token as they are
    $all | Add-Member -NotePropertyName transfer -NotePropertyValue $s -Force
    $all | ConvertTo-Json -Depth 4 | Set-Content -Path $Conf -Encoding UTF8
    $cfg | Add-Member -NotePropertyName transfer -NotePropertyValue $s -Force
}
function Get-PiHost { $h = [string]$cfg.pi; if ($h -match ':') { "[$h]" } else { $h } }   # IPv6 needs brackets

function Format-Size([long]$n) {
    if ($n -lt 1KB) { "$n bytes" } elseif ($n -lt 1MB) { '{0:N1} KB' -f ($n / 1KB) }
    elseif ($n -lt 1GB) { '{0:N1} MB' -f ($n / 1MB) } else { '{0:N2} GB' -f ($n / 1GB) }
}
function ConvertTo-ProcArg([string]$a) {
    # One argument quoted by the Windows rules (CommandLineToArgvW). scp gets it as data: no shell
    # runs on either side, so spaces, quotes and Unicode in names stay literal.
    if ($a.Length -gt 0 -and $a -notmatch '[\s"]') { return $a }
    '"' + (($a -replace '(\\*)"', '$1$1\"') -replace '(\\+)$', '$1$1') + '"'
}
function Start-Native([string]$exe, [string[]]$argList) {
    $psi = New-Object System.Diagnostics.ProcessStartInfo $exe
    $psi.Arguments = @($argList | ForEach-Object { ConvertTo-ProcArg $_ }) -join ' '
    $psi.UseShellExecute = $false; $psi.CreateNoWindow = $true
    $psi.RedirectStandardInput = $true; $psi.RedirectStandardOutput = $true; $psi.RedirectStandardError = $true
    $psi.StandardErrorEncoding = [Text.Encoding]::UTF8; $psi.StandardOutputEncoding = [Text.Encoding]::UTF8
    $p = [System.Diagnostics.Process]::Start($psi)
    $p.StandardInput.Close()                           # never wait for a password prompt
    [pscustomobject]@{ Proc = $p; Err = $p.StandardError.ReadToEndAsync(); Out = $p.StandardOutput.ReadToEndAsync() }
}
function Get-SshArgs($s, [string]$portFlag) {
    # BatchMode: never prompt (no password, no blind host-key accept). StrictHostKeyChecking is
    # left at its default, so an unknown or changed Pi host key makes the copy fail, not proceed.
    $a = @($portFlag, [string]$s.port, '-o', 'BatchMode=yes', '-o', 'ConnectTimeout=15',
           '-o', 'ServerAliveInterval=15', '-o', 'ServerAliveCountMax=4')
    if ($s.identity) { $a += @('-i', [string]$s.identity, '-o', 'IdentitiesOnly=yes') }
    $a
}
function Get-SshProblem([string]$err, $s) {
    $e = "$err"
    if ($e -match 'REMOTE HOST IDENTIFICATION HAS CHANGED') {
        return "The Pi's SSH host key has CHANGED since this laptop first trusted it. If the Pi was not reinstalled, " +
               "someone may be intercepting the connection. If it was, remove its old line from $env:USERPROFILE\.ssh\known_hosts, then use Set up SSH key in the file-transfer settings to check and accept the new key."
    }
    if ($e -match 'Host key verification failed|host key is known') {
        return "This laptop doesn't trust the Pi's SSH host key yet. Tray > File transfer settings > Set up SSH key connects once so you can check and accept it."
    }
    if ($e -match 'Load key|bad permissions|UNPROTECTED PRIVATE KEY|no such identity') { return "SSH can't use the identity file $($s.identity). Check it in the file-transfer settings." }
    if ($e -match 'Permission denied \(|Too many authentication failures') {
        return "The Pi refused the SSH login for $($s.user). Set up an SSH key: tray > File transfer settings > Set up SSH key."
    }
    if ($e -match 'Could not resolve|timed out|Connection refused|No route to host|unreachable|Connection reset|closed by') {
        return "Can't reach the Pi's SSH server at $($cfg.pi) port $($s.port)."
    }
    if ($e -match 'No such file') { return 'That file is no longer on the Pi.' }
    if ($e -match 'Permission denied') { return "The SSH user $($s.user) can't read that file on the Pi." }
    if ($e -match 'No space left|not enough space|disk full') { return 'Not enough free space on this laptop.' }
    $last = @($e -split "`r?`n" | Where-Object { $_.Trim() }) | Select-Object -Last 1
    if ($last) { return "scp: $($last.Trim())" }
    return 'scp failed without saying why.'
}
function Test-PiSsh($s) {
    try {
        $r = Start-Native $SshExe ((Get-SshArgs $s '-p') + @('--', "$($s.user)@$(Get-PiHost)", 'true'))
    } catch { return "Can't run $SshExe : $($_.Exception.Message)" }
    if (-not $r.Proc.WaitForExit(25000)) { try { $r.Proc.Kill() } catch {}; return "No answer from the Pi's SSH server at $($cfg.pi) port $($s.port)." }
    $r.Proc.WaitForExit()
    if ($r.Proc.ExitCode -eq 0) { return "OK: SSH login to $($s.user)@$($cfg.pi) works. Received files go to $($s.dest)." }
    return Get-SshProblem $r.Err.Result $s
}
function Start-XferKeySetup($s) {
    # Visible console so the user can check the host-key fingerprint and type the Pi password
    # once (to install the key). Only fixed commands run there; the values are quoted literals.
    $q = { param($v) "'" + ([string]$v -replace "'", "''") + "'" }
    $key = if ($s.identity) { $s.identity } else { Join-Path $env:USERPROFILE '.ssh\id_ed25519' }
    $head = "`$ssh = $(& $q $SshExe); `$keygen = $(& $q (Join-Path $SshDir 'ssh-keygen.exe')); `$key = $(& $q $key); " +
            "`$target = $(& $q "$($s.user)@$(Get-PiHost)"); `$port = $(& $q $s.port); `$pi = $(& $q $cfg.pi)`n"
    $body = @'
$host.UI.RawUI.WindowTitle = 'Pi Remote: SSH key setup'
Write-Host "Pi Remote: SSH key setup for $target (port $port)" -ForegroundColor Cyan
[void][IO.Directory]::CreateDirectory((Split-Path $key))
if (-not (Test-Path -LiteralPath $key)) {
    Write-Host "`nCreating an SSH key: $key"
    Write-Host 'When asked for a passphrase, press Enter twice (no passphrase). Pi Remote copies files in the'
    Write-Host 'background and cannot type one (unless you load the key into the Windows ssh-agent service).'
    & $keygen -t ed25519 -f $key -C "pi-remote@$env:COMPUTERNAME"
    if ($LASTEXITCODE -ne 0) { Read-Host "`nKey creation failed. Press Enter to close"; exit 1 }
}
& $ssh -p $port -i $key -o IdentitiesOnly=yes -o BatchMode=yes -o ConnectTimeout=10 -- $target true 2>$null
if ($LASTEXITCODE -eq 0) {
    Write-Host "`nThis key already logs in to the Pi. Nothing else to do." -ForegroundColor Green
} else {
    Write-Host "`nIf SSH now shows the Pi's host key fingerprint, compare it with the Pi's own"
    Write-Host '(on the Pi run:  ssh-keygen -lf /etc/ssh/ssh_host_ed25519_key.pub ) and type yes only if they match.'
    Write-Host "Then enter the Pi password for $target. It is used once to install the key and is not saved."
    Get-Content -LiteralPath "$key.pub" | & $ssh -p $port -o ConnectTimeout=10 -- $target 'umask 077; mkdir -p .ssh; cat >> .ssh/authorized_keys'
    & $ssh -p $port -i $key -o IdentitiesOnly=yes -o BatchMode=yes -o ConnectTimeout=10 -- $target true
    if ($LASTEXITCODE -eq 0) { Write-Host "`nDone: the key works. Click Test connection in Pi Remote." -ForegroundColor Green }
    else { Write-Host "`nThe key login still fails (see the messages above)." -ForegroundColor Red }
}
Read-Host "`nPress Enter to close"
'@
    $enc = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($head + $body))
    Start-Process -FilePath (Join-Path $env:WINDIR 'System32\WindowsPowerShell\v1.0\powershell.exe') `
        -ArgumentList "-NoProfile -ExecutionPolicy Bypass -EncodedCommand $enc"
}

function Show-XferSettings {
    $s = Get-XferSettings
    $res = @{ saved = $false }
    $pad = { param($l, $t, $r, $b) New-Object System.Windows.Forms.Padding $l, $t, $r, $b }
    $f = New-Object System.Windows.Forms.Form -Property @{
        Text = 'Pi Remote: file transfer'; FormBorderStyle = 'FixedDialog'; MaximizeBox = $false; MinimizeBox = $false
        StartPosition = 'CenterScreen'; TopMost = $true; AutoSize = $true; AutoSizeMode = 'GrowAndShrink'; Padding = (& $pad 12 12 12 12)
    }
    $g = New-Object System.Windows.Forms.TableLayoutPanel -Property @{ ColumnCount = 3; AutoSize = $true; AutoSizeMode = 'GrowAndShrink' }
    $f.Controls.Add($g)
    $label = { param($text, $row)
        $g.Controls.Add((New-Object System.Windows.Forms.Label -Property @{ Text = $text; AutoSize = $true; Anchor = 'Left'; Margin = (& $pad 0 7 10 7) }), 0, $row) }
    $box = { param($text, $width, $row)
        $b = New-Object System.Windows.Forms.TextBox -Property @{ Text = $text; Width = $width; Anchor = 'Left'; Margin = (& $pad 0 4 6 4) }
        $g.Controls.Add($b, 1, $row); $b }

    & $label 'Pi address' 0
    $g.Controls.Add((New-Object System.Windows.Forms.Label -Property @{ Text = "$($cfg.pi)   (from pairing)"; AutoSize = $true; Anchor = 'Left'; Margin = (& $pad 0 7 6 7) }), 1, 0)
    & $label 'SSH username' 1;  $uBox = & $box $s.user 200 1
    & $label 'SSH port' 2
    $pBox = New-Object System.Windows.Forms.NumericUpDown -Property @{ Minimum = 1; Maximum = 65535; Value = $s.port; Width = 80; Anchor = 'Left'; Margin = (& $pad 0 4 6 4) }
    $g.Controls.Add($pBox, 1, 2)
    & $label 'Identity file (optional)' 3; $iBox = & $box $s.identity 360 3
    $iBrowse = New-Object System.Windows.Forms.Button -Property @{ Text = 'Browse...'; AutoSize = $true }
    $g.Controls.Add($iBrowse, 2, 3)
    & $label 'Save files to' 4; $dBox = & $box $s.dest 360 4
    $dBrowse = New-Object System.Windows.Forms.Button -Property @{ Text = 'Browse...'; AutoSize = $true }
    $g.Controls.Add($dBrowse, 2, 4)
    $help = New-Object System.Windows.Forms.Label -Property @{
        AutoSize = $true; MaximumSize = (New-Object System.Drawing.Size 560, 0); Margin = (& $pad 0 10 0 10)
        Text = ("Files are copied with Windows OpenSSH (scp) using an SSH key, so no password is stored. The Pi's host key " +
                "is checked against $env:USERPROFILE\.ssh\known_hosts. First time: click Set up SSH key, follow the window " +
                "that opens, then Test connection. Leave Identity file empty to use your default key (~\.ssh\id_ed25519).")
    }
    $g.Controls.Add($help, 0, 5); $g.SetColumnSpan($help, 3)
    $row = New-Object System.Windows.Forms.FlowLayoutPanel -Property @{ AutoSize = $true; Anchor = 'Right'; WrapContents = $false }
    $g.Controls.Add($row, 0, 6); $g.SetColumnSpan($row, 3)
    $bKey  = New-Object System.Windows.Forms.Button -Property @{ Text = 'Set up SSH key...'; AutoSize = $true }
    $bTest = New-Object System.Windows.Forms.Button -Property @{ Text = 'Test connection'; AutoSize = $true }
    $bSave = New-Object System.Windows.Forms.Button -Property @{ Text = 'Save'; AutoSize = $true }
    $bCancel = New-Object System.Windows.Forms.Button -Property @{ Text = 'Cancel'; AutoSize = $true; DialogResult = 'Cancel' }
    $row.Controls.AddRange(@($bKey, $bTest, $bSave, $bCancel))
    $f.AcceptButton = $bSave; $f.CancelButton = $bCancel

    $read = { [pscustomobject]@{ user = $uBox.Text.Trim(); port = [int]$pBox.Value; identity = $iBox.Text.Trim().Trim('"'); dest = $dBox.Text.Trim().Trim('"') } }
    $check = { param($v)
        if ($v.user -notmatch '^[A-Za-z_][A-Za-z0-9_.-]{0,31}$') { return 'Enter the SSH username you log in to the Pi with (letters, digits, _ . -).' }
        if ($v.identity -and -not [IO.File]::Exists($v.identity)) { return "Identity file not found: $($v.identity)" }
        if (-not $v.dest -or -not [IO.Path]::IsPathRooted($v.dest)) { return 'Choose a full folder path to save received files in.' }
        $null }
    $iBrowse.add_Click({
        $o = New-Object System.Windows.Forms.OpenFileDialog -Property @{ Title = 'SSH private key'; Filter = 'All files|*.*'; InitialDirectory = (Join-Path $env:USERPROFILE '.ssh') }
        if ($o.ShowDialog($f) -eq 'OK') { $iBox.Text = $o.FileName } })
    $dBrowse.add_Click({
        $o = New-Object System.Windows.Forms.FolderBrowserDialog -Property @{ Description = 'Save files received from the Pi in:'; SelectedPath = $dBox.Text }
        if ($o.ShowDialog($f) -eq 'OK') { $dBox.Text = $o.SelectedPath } })
    $bKey.add_Click({
        $v = & $read; $e = & $check $v
        if ($e) { Show-Msg $e 'Warning' | Out-Null } else { Start-XferKeySetup $v } })
    $bTest.add_Click({
        $v = & $read; $e = & $check $v
        if ($e) { Show-Msg $e 'Warning' | Out-Null; return }
        $f.UseWaitCursor = $true; [System.Windows.Forms.Application]::DoEvents()
        try { $m = Test-PiSsh $v } finally { $f.UseWaitCursor = $false }
        Show-Msg $m $(if ($m -like 'OK:*') { 'Information' } else { 'Warning' }) | Out-Null })
    $bSave.add_Click({
        $v = & $read; $e = & $check $v
        if ($e) { Show-Msg $e 'Warning' | Out-Null; return }
        try { Save-XferSettings $v; $res.saved = $true; $f.Close() }
        catch { Show-Msg "Couldn't save the settings: $($_.Exception.Message)" 'Error' | Out-Null } })
    [void]$f.ShowDialog()
    $f.Dispose()
    return $res.saved
}

function Get-SafeName([string]$name, [string]$path) {
    # Windows-safe file name. Only the last part of the name is used, so it can never point
    # outside the destination folder.
    if (-not $name) { $name = $path.Substring($path.LastIndexOf('/') + 1) }
    $name = $name.Substring($name.LastIndexOfAny([char[]]'/\') + 1)
    $name = ($name -replace '[<>:"/\\|?*\x00-\x1f\x7f]', '_').Trim().TrimEnd('.', ' ')
    if ($name -match '^(CON|PRN|AUX|NUL|COM[0-9]|LPT[0-9])(\..*)?$') { $name = '_' + $name }
    if (-not $name) { $name = 'file-from-pi' }
    if ($name.Length -gt 150) {
        $ext = [IO.Path]::GetExtension($name); if ($ext.Length -gt 20) { $ext = '' }
        $name = $name.Substring(0, 150 - $ext.Length) + $ext
    }
    $name
}
function Move-ToAvailable([string]$part, [string]$dir, [string]$name) {
    # Never overwrite: "name.ext", then "name (2).ext", "name (3).ext", ...
    $stem = [IO.Path]::GetFileNameWithoutExtension($name); $ext = [IO.Path]::GetExtension($name)
    if (-not $stem) { $stem = $name; $ext = '' }                 # ".bashrc"
    for ($i = 1; $i -le 999; $i++) {
        $target = [IO.Path]::Combine($dir, $(if ($i -eq 1) { $name } else { "$stem ($i)$ext" }))
        if ([IO.File]::Exists($target) -or [IO.Directory]::Exists($target)) { continue }
        try { [IO.File]::Move($part, $target); return $target }
        catch [System.IO.IOException] { if (-not [IO.File]::Exists($target)) { throw } }   # taken just now: next
    }
    throw 'no free file name (999 copies already there)'
}
function Remove-XferPart($x) {
    if ($x.Part -and [IO.File]::Exists($x.Part)) { try { [IO.File]::Delete($x.Part) } catch {} }
}
$XferFinal = @('done', 'failed', 'declined', 'cancelled', 'completed')
function Load-XferSeen {
    try {
        if (-not (Test-Path $XferSeenFile)) { return }
        $o = Get-Content $XferSeenFile -Raw | ConvertFrom-Json
        foreach ($p in $o.PSObject.Properties) {
            try {
                $v = $p.Value
                if ($v -is [string]) { $v = [pscustomobject]@{ s = 'done'; t = $v } }   # older format: finished ids
                if (([DateTime]::Now - [DateTime]$v.t).TotalDays -lt 14) { $script:xferDone[$p.Name] = @{ s = [string]$v.s; t = [string]$v.t } }
            } catch {}
        }
    } catch {}
}
function Set-XferSeen([string]$id, [string]$state) {
    # Saved before prompting, so a restart never asks or downloads the same offer twice.
    $script:xferDone[$id] = @{ s = $state; t = (Get-Date).ToString('o') }
    Save-XferSeen
}
function Save-XferSeen {
    try { $script:xferDone | ConvertTo-Json -Compress | Set-Content -Path $XferSeenFile -Encoding UTF8 } catch {}
}
function Send-XferPost($body) {
    $content = [System.Net.Http.StringContent]::new(($body | ConvertTo-Json -Compress), [Text.Encoding]::UTF8, 'application/json')
    $client.PostAsync("$base/transfer", $content)       # async: the tray loop never waits on it
}
function Add-XferReport($body) {
    [void]$script:xferReports.Add(@{ body = $body; tries = 0; at = [DateTime]::Now; task = $null })
}
function Update-XferReports {
    # Results are retried until the Pi takes them (it may be rebooting); 4xx = it doesn't want it.
    for ($i = $script:xferReports.Count - 1; $i -ge 0; $i--) {
        $r = $script:xferReports[$i]
        if ($r.task) {
            if (-not $r.task.IsCompleted) { continue }
            $t = $r.task; $r.task = $null
            $ok = -not $t.IsFaulted -and -not $t.IsCanceled -and [int]$t.Result.StatusCode -lt 500
            $r.tries++
            if ($ok -or $r.tries -ge 30) { $script:xferReports.RemoveAt($i) }
            else { $r.at = [DateTime]::Now.AddSeconds([Math]::Min(60, 5 * $r.tries)) }
        } elseif ([DateTime]::Now -ge $r.at) {
            $r.task = Send-XferPost $r.body
        }
    }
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

function Get-XferRequests($msg) {
    @(@($msg.transfers) + @($msg.transfer) | Where-Object { $_ -and $_.id })
}
function Receive-XferRequest($r) {
    $id = [string]$r.id
    if ($id -notmatch '^[A-Za-z0-9_-]{1,64}$') { Write-XferLog "ignored offer with bad id"; return }
    if ($script:xfers.ContainsKey($id)) { return }                     # repeat of one in progress
    if ($XferFinal -contains [string]$r.status) { return }              # the Pi already finished it
    $seen = $script:xferDone[$id]
    if ($seen) {
        if ($XferFinal -notcontains $seen.s) {
            # Prompted or downloading when this app last stopped (crash, sign-out): close it
            # instead of asking again; the user can simply send the file again.
            Set-XferSeen $id 'failed'
            Add-XferReport @{ id = $id; status = 'failed'; detail = 'Interrupted: Pi Remote on the laptop restarted before this finished. Send the file again.' }
            Write-XferLog "$id interrupted earlier ($($seen.s)), reported failed"
        }
        return
    }
    $path = $(if ($r.path) { [string]$r.path } else { [string]$r.source_path })
    $offeredName = $(if ($r.name) { [string]$r.name } else { [string]$r.filename })
    $size = [long]-1; [void][long]::TryParse([string]$r.size, [ref]$size)
    $bad = $null
    if (-not $path.StartsWith('/') -or $path.EndsWith('/') -or $path.Length -gt 4096 -or $path -match '[\x00-\x1f\x7f]') { $bad = 'invalid source path' }
    elseif ($path.Contains('\')) { $bad = 'Windows scp cannot fetch a path containing a backslash (\); rename it on the Pi' }
    elseif ($size -lt 0) { $bad = 'invalid file size' }
    if ($bad) {
        Set-XferSeen $id 'failed'
        Add-XferReport @{ id = $id; status = 'failed'; detail = "Rejected by the laptop: $bad." }
        Write-XferLog "$id rejected: $bad ($path)"
        return
    }
    $s = Get-XferSettings
    $x = [pscustomobject]@{ Id = $id; Path = $path; Name = (Get-SafeName $offeredName $path); Size = $size
                            State = 'asking'; Settings = $s; Form = $null; Task = $null; Run = $null; Part = $null }
    $script:xfers[$id] = $x
    Set-XferSeen $id 'prompted'
    Write-XferLog "$id offered: $path ($size bytes)"
    try { $x.Form = Show-XferPrompt $x }
    catch { Complete-Xfer $x 'failed' "Couldn't show the prompt: $($_.Exception.Message)" }
}
function Show-XferPrompt($x) {
    # Not modal: the tray loop (polling, clipboard, other transfers) keeps running meanwhile.
    if ($script:glass) {
        try {
            $dot = [string][char]0xB7
            $type = [PiGlassPrompt]::FileTypeName($x.Name)
            $where = $x.Settings.dest
            if ($where.StartsWith("$env:USERPROFILE\", [StringComparison]::OrdinalIgnoreCase)) { $where = $where.Substring($env:USERPROFILE.Length + 1) }
            $details = "$(if ($type) { "$type  $dot  " })$(Format-Size $x.Size)`nSaves to $where"
            if (-not $x.Settings.user) { $details += "`nYou'll be asked for the Pi's SSH login first." }
            $p = [PiGlassPrompt]::new("Pi Remote  $dot  from the Raspberry Pi", 'Receive a file from the Pi?', $x.Name, $details,
                                      [PiGlassPrompt]::FileIcon($x.Name), 'Accept', 'Decline')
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
    $setupNote = if ($x.Settings.user) { '' } else { "`n`nFile transfer isn't set up yet: you'll be asked for the Pi's SSH login first." }
    $g = New-Object System.Windows.Forms.TableLayoutPanel -Property @{ ColumnCount = 1; AutoSize = $true; AutoSizeMode = 'GrowAndShrink' }
    $l = New-Object System.Windows.Forms.Label -Property @{
        AutoSize = $true; MaximumSize = (New-Object System.Drawing.Size 520, 0); UseMnemonic = $false
        Text = ("The Raspberry Pi wants to send this file to the laptop:`n`n" +
                "File:   $($x.Name)`nSize:   $(Format-Size $x.Size)`nSave to:   $($x.Settings.dest)`n`n" +
                "If a file with that name is already there, the new one gets a number added.$setupNote")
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
function Initialize-XferAccept($x) {
    # Returns a problem text, or $null when ready to ask the Pi and download.
    $s = Get-XferSettings
    if (-not $s.user) {
        if (-not (Show-PiSettings 'files')) { [void](Show-XferSettings) }
        $s = Get-XferSettings
        if (-not $s.user) { return 'File transfer is not set up (no SSH username).' }
    }
    $x.Settings = $s
    try { [void][IO.Directory]::CreateDirectory($s.dest) } catch { return "Can't create the folder $($s.dest): $($_.Exception.Message)" }
    try {
        $free = ([IO.DriveInfo]::new([IO.Path]::GetPathRoot($s.dest))).AvailableFreeSpace
        if ($x.Size -gt $free) { return "Not enough free space: the file needs $(Format-Size $x.Size), $(Format-Size $free) is free." }
    } catch {}                                          # network share etc.: let scp find out
    if (-not [IO.File]::Exists($ScpExe)) { return 'Windows OpenSSH (scp.exe) is not installed. Settings > System > Optional features > OpenSSH Client.' }
    $null
}
function Start-XferDownload($x) {
    $s = $x.Settings
    $x.Part = [IO.Path]::Combine($s.dest, ".$($x.Id).pi-remote-part")   # renamed only after success
    Remove-XferPart $x
    # SFTP mode (-s): the remote path is not given to a shell on the Pi. scp still expands
    # wildcards in it, so * ? [ become [*] [?] [[] to match only this one file (backslash
    # escapes don't work: Windows scp turns \ into /).
    $remote = ($x.Path -replace '([*?\[])', '[$1]')
    $argList = @('-s') + (Get-SshArgs $s '-P') + @('--', "$($s.user)@$(Get-PiHost):$remote", $x.Part)
    try { $x.Run = Start-Native $ScpExe $argList }
    catch { Complete-Xfer $x 'failed' "Can't start scp: $($_.Exception.Message)"; return }
    $x.State = 'downloading'
    Write-XferLog "$($x.Id) downloading to $($x.Part)"
}
function Finish-XferDownload($x) {
    $code = $x.Run.Proc.ExitCode
    if ($code -ne 0) { Complete-Xfer $x 'failed' (Get-SshProblem $x.Run.Err.Result $x.Settings); return }
    if (-not [IO.File]::Exists($x.Part)) { Complete-Xfer $x 'failed' 'scp finished but no file arrived.'; return }
    $got = ([IO.FileInfo]::new($x.Part)).Length
    if ($got -ne $x.Size) {
        Complete-Xfer $x 'failed' "Size mismatch: received $got bytes, the Pi announced $($x.Size) (the file may have changed while sending). Send it again."
        return
    }
    try { $final = Move-ToAvailable $x.Part $x.Settings.dest $x.Name }
    catch { Complete-Xfer $x 'failed' "Received, but couldn't save it as $($x.Name): $($_.Exception.Message)"; return }
    Complete-Xfer $x 'done' '' $final
}
function Complete-Xfer($x, [string]$status, [string]$detail, [string]$saved, [switch]$NoReport) {
    if ($x.Form) { try { $x.Form.Dispose() } catch {}; $x.Form = $null }
    if ($status -ne 'done') { Remove-XferPart $x }
    $script:xfers.Remove($x.Id)
    Set-XferSeen $x.Id $status
    if (-not $NoReport) {
        $body = @{ id = $x.Id; status = $status }
        if ($status -eq 'done') { $body.saved_as = $saved }             # full Windows path
        elseif ($status -eq 'failed') { $body.detail = $detail }
        Add-XferReport $body
    }
    Write-XferLog "$($x.Id) $status $(if ($saved) { "-> $saved " })$detail"
    switch ($status) {
        'done'      { Show-Toast 'File received from the Pi' "$(Format-Size $x.Size)  $([char]0xB7)  saved in $(Get-ShortPath (Split-Path $saved))" 'ok' $saved }
        'failed'    { Show-Toast 'File transfer failed' "$($x.Name): $detail" 'warn' }
        'cancelled' { Show-Toast 'File transfer cancelled' "$($x.Name): $detail" 'info' }
    }
}
function Update-Xfers {
    foreach ($x in @($script:xfers.Values)) {
        if ($x.State -eq 'asking') {
            $ans = Get-PromptAnswer $x.Form
            if (-not $ans) { continue }
            $x.Form.Dispose(); $x.Form = $null
            if ($ans -ne 'yes') { Complete-Xfer $x 'declined' 'Declined on the laptop.'; continue }
            $problem = Initialize-XferAccept $x
            if ($problem) { Complete-Xfer $x 'failed' $problem; continue }
            $x.Task = Send-XferPost @{ id = $x.Id; status = 'accepted' }
            $x.State = 'confirming'
        } elseif ($x.State -eq 'confirming') {
            if (-not $x.Task.IsCompleted) { continue }
            $t = $x.Task; $x.Task = $null
            if ($t.IsFaulted -or $t.IsCanceled) { Complete-Xfer $x 'failed' "Couldn't reach the Pi to start the transfer."; continue }
            # Download only on an explicit "accepted": true. The Pi refuses finished offers and
            # files that disappeared or changed size; show its reason and stop.
            $reply = $null
            try { $reply = [Text.Encoding]::UTF8.GetString($t.Result.Content.ReadAsByteArrayAsync().Result) | ConvertFrom-Json } catch {}
            if (-not ($t.Result.IsSuccessStatusCode -and $reply.accepted -eq $true)) {
                $why = @($reply.detail, $reply.error, $reply.message, $reply.transfer.detail) | Where-Object { $_ } | Select-Object -First 1
                if (-not $why) {
                    $why = if ($t.Result.IsSuccessStatusCode) { 'it has already finished, or the file was removed or changed on the Pi.' }
                           else { "HTTP $([int]$t.Result.StatusCode) $($t.Result.ReasonPhrase)." }
                }
                Complete-Xfer $x 'cancelled' "The Pi refused this transfer: $why" -NoReport
                continue
            }
            Set-XferSeen $x.Id 'accepted'
            Start-XferDownload $x
        } elseif ($x.State -eq 'downloading') {
            if ($x.Run.Proc.HasExited -and $x.Run.Err.IsCompleted) { Finish-XferDownload $x }
        }
    }
}
function Stop-AllXfers {
    foreach ($x in @($script:xfers.Values)) {
        if ($x.Form) { try { $x.Form.Dispose() } catch {} }
        if ($x.Run -and -not $x.Run.Proc.HasExited) { try { $x.Run.Proc.Kill(); [void]$x.Run.Proc.WaitForExit(3000) } catch {} }
        Remove-XferPart $x
        Set-XferSeen $x.Id 'failed'
        try { [void](Send-XferPost @{ id = $x.Id; status = 'failed'; detail = 'Pi Remote on the laptop was closed before this finished.' }).Wait(3000) } catch {}
    }
}
Load-XferSeen
try {   # leftovers from a crash: only our own temporary files
    $d0 = (Get-XferSettings).dest
    if ([IO.Directory]::Exists($d0)) { Get-ChildItem -LiteralPath $d0 -Filter '.*.pi-remote-part' -Force | Remove-Item -Force }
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
    public void Send(string line) {
        try { if (Running) { p.StandardInput.WriteLine(line); p.StandardInput.Flush(); } } catch { }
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
# The Pi sends its copies on the /wait reply ("clip"); ours go to POST /clip. clipSync is the
# text both sides already have, so neither side sends it back. Line endings: CRLF here, LF there.
Add-Type -Namespace PiRemote -Name Native -MemberDefinition '[DllImport("user32.dll")] public static extern uint GetClipboardSequenceNumber();'
$ClipMax = 1MB
$script:clipId = ''; $script:clipSync = $null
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
    $script:clipSync = $text
    $content = [System.Net.Http.StringContent]::new((@{ text = $text } | ConvertTo-Json -Compress), [Text.Encoding]::UTF8, 'application/json')
    $null = $client.PostAsync("$base/clip", $content)   # fire and forget: never blocks the tray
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

# ---- main loop: long-poll the Pi; DoEvents keeps the tray responsive ----------------------
$script:task = $null; $script:retryAt = [DateTime]::MinValue; $script:backoff = 0
$script:lostSince = $null
function Step-MainBody {
    $now = [DateTime]::Now
    if (-not $script:task -and $now -ge $script:retryAt) {
        $script:task = $client.GetAsync("$base/wait?clip=" + [uri]::EscapeDataString($script:clipId))
    } elseif ($script:task -and $script:task.IsCompleted) {
        $resp = $null
        if (-not $script:task.IsFaulted -and -not $script:task.IsCanceled) { $resp = $script:task.Result }
        $script:task = $null
        # HTTP is only for clipboard and file transfer now; keyboard/mouse status comes from PiLink.
        if ($resp -and [int]$resp.StatusCode -eq 403) {
            Show-Toast 'Pairing code rejected' 'Clipboard and file transfer need the Pi pairing code again: Settings > Connection > Pair again.' 'warn'
            $script:retryAt = $now.AddMinutes(5)
        } elseif (-not $resp -or -not $resp.IsSuccessStatusCode) {
            if (-not $script:lostSince) { $script:lostSince = $now }
            $script:backoff = if ($script:sharing) { 3 } else { [Math]::Min(60, [Math]::Max(5, $script:backoff * 2)) }
            $script:retryAt = $now.AddSeconds($script:backoff)
        } else {
            $script:backoff = 0; $script:lostSince = $null
            $msg = $null
            # Explicit UTF-8: the Pi's Content-Type has no charset (file names, clipboard text).
            try { $msg = [Text.Encoding]::UTF8.GetString($resp.Content.ReadAsByteArrayAsync().Result) | ConvertFrom-Json } catch {}
            if ($msg.clipid) { $script:clipId = [string]$msg.clipid }
            if ($script:sharing -and $msg.clip -and -not $script:clipNoSync) { Set-ClipFromPi ([string]$msg.clip) }
            if ($msg) {   # file offers work with or without keyboard/mouse sharing
                try { foreach ($r in (Get-XferRequests $msg)) { Receive-XferRequest $r } }
                catch { Write-XferLog "offer error: $($_.Exception.Message)" }
            }
            # Share requests come over PiLink now; an old-style HTTP request is ignored.
            if ($msg.cmd -eq 'request') { Write-PiLinkLog 'ignored an HTTP share request (the Pi button should use PiLink)' }
        }
    }
    Update-PiLink
    if ($script:sharing -and -not $script:clipNoSync) { Send-LocalClip }
    if ($script:hotkey -and $script:hotkey.Presses -ne $script:hotkeySeen) {
        $script:hotkeySeen = $script:hotkey.Presses
        Send-Monitor 'toggle'
    }
    try { Update-Xfers; Update-XferReports } catch { Write-XferLog "transfer error: $($_.Exception.Message)" }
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
if ($script:restartAfter) { Start-Hidden '-Restart' }   # paired again: start fresh with the new code
