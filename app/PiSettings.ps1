# Pi Remote settings window: WPF with Windows 11 acrylic glass (PiSettings.xaml).
# Dot-sourced by PiRemote.ps1; uses its script-scope state ($cfg, $client, $script:sharing, ...).
# While the window is open its timer keeps running the tray loop (Step-Main), so polling,
# file offers, clipboard sync and keyboard/mouse sharing carry on as normal.

$AppVersion = '3.0 with PiLink (4 Dec 2026)'
$script:settingsWin = $null

function Open-Folder([string]$d) {
    [void][IO.Directory]::CreateDirectory($d)
    Start-Process explorer.exe -ArgumentList (ConvertTo-ProcArg $d)
}
function Open-ReceivedFolder { Open-Folder (Get-XferSettings).dest }

function Test-PiAddressText([string]$a) {
    $a -match '^[A-Za-z0-9][A-Za-z0-9.\-]{0,252}$' -or $a -match '^\[?[0-9A-Fa-f:.%]+\]?$'
}
function Test-XferValues($v) {
    if ($v.user -notmatch '^[A-Za-z_][A-Za-z0-9_.-]{0,31}$') { return 'Enter the SSH username you log in to the Pi with (letters, digits, _ . -).' }
    if ($v.port -lt 1 -or $v.port -gt 65535) { return 'The SSH port must be a number from 1 to 65535 (usually 22).' }
    if ($v.identity -and -not [IO.File]::Exists($v.identity)) { return "Key file not found: $($v.identity)" }
    if (-not $v.dest -or -not [IO.Path]::IsPathRooted($v.dest)) { return 'Choose a full folder path for received files.' }
    $null
}

function Set-PiAddress([string]$addr) {
    # Address for HTTP (copied text, files) and the touchpad; PiLink finds the Pi by itself.
    $old = [string]$cfg.pi
    if ($addr -eq $old) { return }
    $cfg.pi = $addr
    Save-Config
    $script:base = "http://${addr}:$Port"
    $script:task = $null; $script:retryAt = [DateTime]::MinValue; $script:lostSince = $null   # poll the new address now
    if ($script:touch) { Enable-Touch $false; Enable-Touch $true }   # gestures go to the new address
}
function Get-PairFailText([string]$reason) {
    switch -regex ($reason) {
        '^bad_code$'   { 'That code was not right. Click Pair again: the Pi shows a new code each time.' }
        '^locked$'     { 'Too many wrong codes, so the Pi locked pairing for a minute. Wait, then try again.' }
        '^busy$'       { 'The Pi is pairing with another PC right now. Try again in a moment.' }
        '^timeout$'    { 'Pairing took too long (2 minutes). Click Pair to start again.' }
        '^cancel$|^pc_' { 'Pairing was cancelled. Nothing was saved.' }
        '^not_found$'  { 'The Pi is no longer answering. Click Pair to look again.' }
        '^no_answer$'  { 'The Pi stopped answering. Check it is on and on the same network, then try again.' }
        default        { "Pairing failed ($reason). Nothing was saved. Click Pair to try again." }
    }
}

function New-Brush([string]$hex) {
    $b = New-Object System.Windows.Media.SolidColorBrush ([System.Windows.Media.ColorConverter]::ConvertFromString($hex))
    $b.Freeze(); $b
}
function New-VBrush([string]$top, [string]$bottom) {
    $b = New-Object System.Windows.Media.LinearGradientBrush (
        [System.Windows.Media.ColorConverter]::ConvertFromString($top),
        [System.Windows.Media.ColorConverter]::ConvertFromString($bottom), 90.0)
    $b.Freeze(); $b
}
function Set-SettingsTheme($w, [bool]$dark) {
    $r = $w.Resources
    if ($dark) {
        $c = @{ Fg = '#FFF4F5F7'; Sub = '#FFA7AEBB'; SideBg = '#0FFFFFFF'; CardBg = '#1AFFFFFF'; BtnBg = '#24FFFFFF'
                HoverWash = '#1AFFFFFF'; InputBg = '#33000000'; InputRim = '#2EFFFFFF'; Divider = '#17FFFFFF'
                TrackOff = '#29FFFFFF'; TrackRim = '#4DFFFFFF'; NavHover = '#14FFFFFF'; NavSel = '#24FFFFFF'
                Accent = '#FF2BB5A6'; AccentRim = '#59FFFFFF'; Good = '#FF4FD1C1'; Bad = '#FFFF8A80'; Warn = '#FFFFC15A'
                Idle = '#FF8A919E'; WinSolid = '#FF1F2228'; ScrollThumb = '#4DFFFFFF' }
        $g = @{ Rim = @('#4DFFFFFF', '#0DFFFFFF'); Gloss = @('#26FFFFFF', '#00FFFFFF'); AccentGrad = @('#FF3CC4B4', '#FF13897C') }
    } else {
        $c = @{ Fg = '#FF15171C'; Sub = '#FF5A606C'; SideBg = '#26FFFFFF'; CardBg = '#A6FFFFFF'; BtnBg = '#CCFFFFFF'
                HoverWash = '#0F000000'; InputBg = '#D9FFFFFF'; InputRim = '#24000000'; Divider = '#14000000'
                TrackOff = '#26000000'; TrackRim = '#40000000'; NavHover = '#40FFFFFF'; NavSel = '#8CFFFFFF'
                Accent = '#FF12968A'; AccentRim = '#66FFFFFF'; Good = '#FF0E8074'; Bad = '#FFC42B1C'; Warn = '#FFB86E00'
                Idle = '#FF8A919E'; WinSolid = '#FFEEF1F5'; ScrollThumb = '#40000000' }
        $g = @{ Rim = @('#F2FFFFFF', '#59FFFFFF'); Gloss = @('#80FFFFFF', '#00FFFFFF'); AccentGrad = @('#FF35B8A9', '#FF0F8174') }
    }
    foreach ($k in $c.Keys) { $r[$k] = [System.Windows.Media.Brush](New-Brush $c[$k]) }   # cast: unwrap from PSObject
    foreach ($k in $g.Keys) { $r[$k] = [System.Windows.Media.Brush](New-VBrush $g[$k][0] $g[$k][1]) }
}

function Show-PiSettings([string]$page = 'conn', $ForceDark = $null) {
    # Returns $false only if the window could not be created (caller falls back).
    if ($script:settingsWin) { try { [void]$script:settingsWin.Activate() } catch {}; return $true }
    try {
        Add-Type -AssemblyName PresentationFramework, PresentationCore, WindowsBase
        $w = [Windows.Markup.XamlReader]::Parse([IO.File]::ReadAllText((Join-Path $PSScriptRoot 'PiSettings.xaml')))
    } catch { Write-TouchLog "settings window: $($_.Exception.Message)"; return $false }
    $script:settingsWin = $w
    $dark = if ($null -ne $ForceDark) { [bool]$ForceDark } elseif ('PiDwm' -as [type]) { [PiDwm]::IsDark() } else { $false }
    Set-SettingsTheme $w $dark
    $R = $w.Resources
    try {
        $ico = if (Test-Path $AppIcon) { New-Object System.Drawing.Icon $AppIcon, 32, 32 } else { [System.Drawing.Icon]::ExtractAssociatedIcon((Join-Path $env:WINDIR 'System32\main.cpl')) }
        $w.Icon = [System.Windows.Interop.Imaging]::CreateBitmapSourceFromHIcon($ico.Handle, [System.Windows.Int32Rect]::Empty,
                    [System.Windows.Media.Imaging.BitmapSizeOptions]::FromEmptyOptions())
    } catch {}

    $n = @{}
    foreach ($name in 'StatusDot', 'StatusText', 'StatusSub', 'NavConn', 'NavGeneral', 'NavFiles', 'NavAbout', 'PageTitle',
                      'PageConn', 'PageGeneral', 'PageFiles', 'PageAbout', 'PiAddress', 'TestPi', 'TestPiResult', 'PairInfo',
                      'PairAgain', 'OptStartup', 'OptShowOnOpen', 'OptClipboard', 'OptTouch',
                      'OptHotkey', 'MonLaptop', 'MonPi', 'SshUser', 'SshPort', 'SshKey', 'BrowseKey', 'SetupKey', 'TestSsh',
                      'SshResult', 'DestFolder', 'BrowseDest', 'OpenDest', 'AboutVersion', 'DataDir', 'AppDir', 'OpenData',
                      'OpenApp', 'Scroller', 'SaveNote', 'CloseBtn', 'SaveBtn', 'StopShare', 'QuitSide',
                      'PlDevTitle', 'PlDevInfo', 'PlPair', 'PlRemove', 'PlPairBox', 'PlPairText', 'PlCodeRow', 'PlCode', 'PlCodeOk',
                      'PlFp', 'PlMatch', 'PlCancel', 'PlAlways', 'SideLeft', 'SideRight', 'SideTop', 'SideBottom',
                      'Speed075', 'Speed100', 'Speed150', 'Speed200') {
        $n[$name] = $w.FindName($name)
    }
    # pl* = PiLink pairing in this window: flow '' | scan | pair | done | failed
    $st = @{ ping = $null; ssh = $null; statusKey = ''; plFlow = ''; plScanSeq = -1; plPairSeq = -1; plDevSig = $null; plQuiet = $false }
    $sides = [ordered]@{ left = 'SideLeft'; right = 'SideRight'; top = 'SideTop'; bottom = 'SideBottom' }
    $speeds = [ordered]@{ '0.75' = 'Speed075'; '1' = 'Speed100'; '1.5' = 'Speed150'; '2' = 'Speed200' }

    # ---- glass backdrop -------------------------------------------------------------------
    $w.add_SourceInitialized({
        $h = (New-Object System.Windows.Interop.WindowInteropHelper $w).Handle
        $glassOn = $false
        if ('PiDwm' -as [type]) { $glassOn = [PiDwm]::Apply($h, $dark) }
        if ($glassOn) { [System.Windows.Interop.HwndSource]::FromHwnd($h).CompositionTarget.BackgroundColor = [System.Windows.Media.Colors]::Transparent }
        else { $w.Background = $R['WinSolid'] }
    })
    $w.add_ContentRendered({ $w.Topmost = $true; $w.Topmost = $false; [void]$w.Activate() })   # come to the front

    # ---- values ---------------------------------------------------------------------------
    $x = Get-XferSettings
    $n.PiAddress.Text = [string]$cfg.pi
    $n.PairInfo.Text = 'This laptop is paired. Pair again if you made a new pairing code on the Pi.'
    $n.PairInfo.Text = 'Pairing code for copied text and files. Keyboard and mouse pair separately below.'
    $plS = $script:pl.settings
    $edge = if ($plS -and $sides.Contains([string]$plS.edge)) { [string]$plS.edge } else { 'right' }
    $n[$sides[$edge]].IsChecked = $true
    $sp = if ($plS) { [double]$plS.speed } else { 1.0 }
    $nearest = $speeds.Keys | Sort-Object { [Math]::Abs([double]$_ - $sp) } | Select-Object -First 1
    $n[$speeds[$nearest]].IsChecked = $true
    $n.OptStartup.IsChecked = [bool](Get-StartAtSignIn)
    $n.OptShowOnOpen.IsChecked = Get-Opt 'showOnOpen'
    $n.OptClipboard.IsChecked = Get-Opt 'clipboard'
    $n.OptTouch.IsChecked = Get-Opt 'touch'
    $n.OptHotkey.IsChecked = Get-Opt 'hotkey'
    $n.SshUser.Text = $x.user; $n.SshPort.Text = [string]$x.port; $n.SshKey.Text = $x.identity; $n.DestFolder.Text = $x.dest
    $n.AboutVersion.Text = "Version $AppVersion"
    $n.DataDir.Text = $Dir; $n.AppDir.Text = $PSScriptRoot

    $say = { param($tb, [string]$text, [string]$tone)     # tone: Good / Bad / Warn / Sub
        $tb.Text = $text; $tb.Visibility = 'Visible'
        $tb.Foreground = $R[$(if ($tone) { $tone } else { 'Sub' })] }
    $readXfer = {
        $p = 0; [void][int]::TryParse($n.SshPort.Text.Trim(), [ref]$p)
        [pscustomobject]@{ user = $n.SshUser.Text.Trim(); port = $p
                           identity = $n.SshKey.Text.Trim().Trim('"'); dest = $n.DestFolder.Text.Trim().Trim('"') } }

    # ---- navigation -----------------------------------------------------------------------
    $pages = @{ conn = @('PageConn', 'Connection', 'NavConn'); general = @('PageGeneral', 'General', 'NavGeneral')
                files = @('PageFiles', 'File transfer', 'NavFiles'); about = @('PageAbout', 'About', 'NavAbout') }
    $showPage = { param($key)
        foreach ($k in $pages.Keys) { $n[$pages[$k][0]].Visibility = $(if ($k -eq $key) { 'Visible' } else { 'Collapsed' }) }
        $n.PageTitle.Text = $pages[$key][1]
        $n.Scroller.ScrollToTop() }
    $n.NavConn.add_Checked({ & $showPage 'conn' })
    $n.NavGeneral.add_Checked({ & $showPage 'general' })
    $n.NavFiles.add_Checked({ & $showPage 'files' })
    $n.NavAbout.add_Checked({ & $showPage 'about' })
    if (-not $pages.ContainsKey($page)) { $page = 'conn' }
    $n[$pages[$page][2]].IsChecked = $true
    & $showPage $page

    # ---- connection page ------------------------------------------------------------------
    $n.TestPi.add_Click({
        $addr = $n.PiAddress.Text.Trim()
        if (-not (Test-PiAddressText $addr)) { & $say $n.TestPiResult 'Enter an IP address (like 192.168.3.72) or a host name.' 'Bad'; return }
        if ($st.ping) { return }
        & $say $n.TestPiResult "Checking $addr ..." 'Sub'
        $h = [System.Net.Http.HttpClient]::new(); $h.Timeout = [TimeSpan]::FromSeconds(6)
        $h.DefaultRequestHeaders.Add('X-Token', [string]$cfg.token)
        $st.ping = @{ task = $h.GetAsync("http://${addr}:$Port/ping"); client = $h; addr = $addr }
    })
    $n.PairAgain.add_Click({
        # Pairing window over this one. Cancel changes nothing; after pairing, Pi Remote restarts
        # with the new pairing code.
        $r = Show-PairWizard
        if ($r -eq $true) { $script:restartAfter = $true; $script:running = $false; $w.Close() }
        elseif ($null -eq $r) { Start-Hidden '-Setup'; $script:running = $false; $w.Close() }   # old prompts
    })
    # ---- keyboard and mouse (PiLink) -------------------------------------------------------
    $plShow = { param([string]$text, [string]$tone, [bool]$code, [string]$fp, [bool]$match, [string]$cancelText)
        $n.PlPairBox.Visibility = 'Visible'
        $n.PlPairText.Text = $text; $n.PlPairText.Foreground = $R[$(if ($tone) { $tone } else { 'Sub' })]
        $n.PlCodeRow.Visibility = $(if ($code) { 'Visible' } else { 'Collapsed' })
        $n.PlFp.Text = $fp; $n.PlFp.Visibility = $(if ($fp) { 'Visible' } else { 'Collapsed' })
        $n.PlMatch.Visibility = $(if ($match) { 'Visible' } else { 'Collapsed' })
        $n.PlCancel.Content = $(if ($cancelText) { $cancelText } else { 'Cancel' }) }
    $n.PlPair.add_Click({
        if (-not $script:pl.agent) { & $plShow 'PiLink is not running yet. Try again in a few seconds.' 'Warn' $false '' $false 'Close'; return }
        $st.plFlow = 'scan'; $st.plScanSeq = $script:pl.scanSeq; $st.plPairSeq = $script:pl.pairSeq
        & $plShow 'Looking for the Pi on this network ...' 'Sub' $false '' $false ''
        Send-PiLink @{ cmd = 'discover' }
    })
    $plSendCode = {
        $c = $n.PlCode.Text.Trim()
        if ($c -notmatch '^\d{4}$') { & $plShow 'Type the 4 digits shown on the Pi.' 'Bad' $true '' $false ''; return }
        Send-PiLink @{ cmd = 'pair_code'; code = $c }
        $n.PlCode.Text = ''
    }
    $n.PlCodeOk.add_Click({ & $plSendCode })
    $n.PlCode.add_KeyDown({ param($s, $e) if ($e.Key -eq 'Return') { & $plSendCode } })
    $n.PlMatch.add_Click({ Send-PiLink @{ cmd = 'pair_match' }; $n.PlMatch.IsEnabled = $false })
    $n.PlCancel.add_Click({
        if ($st.plFlow -eq 'pair') { Send-PiLink @{ cmd = 'pair_cancel' } }
        $st.plFlow = ''; $n.PlPairBox.Visibility = 'Collapsed'
    })
    $n.PlRemove.add_Click({
        $pi = Get-PiLinkPi; if (-not $pi) { return }
        if ((Show-Msg "Remove $($pi.name)?`nThis laptop forgets the Pi. To use its keyboard and mouse there again, pair again (the Pi has to open pairing with: pilink pair)." 'Question' 'YesNo') -eq 'Yes') {
            if ($script:sharing) { End-Sharing '' $true }
            Send-PiLink @{ cmd = 'remove'; id = [string]$pi.id }
        }
    })
    $plAlways = { if ($st.plQuiet) { return }
        $pi = Get-PiLinkPi; if ($pi) { Send-PiLink @{ cmd = 'always_allow'; id = [string]$pi.id; on = [bool]$n.PlAlways.IsChecked } } }
    $n.PlAlways.add_Checked($plAlways); $n.PlAlways.add_Unchecked($plAlways)

    # ---- general page ---------------------------------------------------------------------
    $n.MonLaptop.add_Click({ Send-Monitor 'other' })
    $n.MonPi.add_Click({ Send-Monitor 'pi' })

    # ---- file transfer page ---------------------------------------------------------------
    $n.BrowseKey.add_Click({
        $d = New-Object Microsoft.Win32.OpenFileDialog -Property @{ Title = 'SSH private key'; Filter = 'All files|*.*'; InitialDirectory = (Join-Path $env:USERPROFILE '.ssh') }
        if ($d.ShowDialog($w)) { $n.SshKey.Text = $d.FileName }
    })
    $n.BrowseDest.add_Click({
        $d = New-Object System.Windows.Forms.FolderBrowserDialog -Property @{ Description = 'Save files received from the Pi in:'; SelectedPath = $n.DestFolder.Text }
        if ($d.ShowDialog() -eq 'OK') { $n.DestFolder.Text = $d.SelectedPath }
    })
    $n.OpenDest.add_Click({ $d = $n.DestFolder.Text.Trim(); if ([IO.Path]::IsPathRooted($d)) { Open-Folder $d } })
    $n.SetupKey.add_Click({
        $v = & $readXfer; $e = Test-XferValues $v
        if ($e) { & $say $n.SshResult $e 'Bad'; return }
        Start-XferKeySetup $v
        & $say $n.SshResult 'Follow the steps in the window that opened, then click Test.' 'Sub'
    })
    $n.TestSsh.add_Click({
        if ($st.ssh) { return }
        $v = & $readXfer; $e = Test-XferValues $v
        if ($e) { & $say $n.SshResult $e 'Bad'; return }
        $addr = $n.PiAddress.Text.Trim(); if ($addr -match ':') { $addr = "[$addr]" }
        try {
            $st.ssh = @{ run = (Start-Native $SshExe ((Get-SshArgs $v '-p') + @('--', "$($v.user)@$addr", 'true'))); v = $v; at = [DateTime]::Now }
            & $say $n.SshResult "Logging in as $($v.user) ..." 'Sub'
        } catch { & $say $n.SshResult "Can't run ssh: $($_.Exception.Message)" 'Bad' }
    })

    # ---- about page -----------------------------------------------------------------------
    $n.OpenData.add_Click({ Open-Folder $Dir })
    $n.OpenApp.add_Click({ Open-Folder $PSScriptRoot })
    $n.QuitSide.add_Click({ $script:running = $false; $w.Close() })          # main loop then stops sharing and exits
    $n.StopShare.add_Click({ if ($script:sharing) { End-Sharing 'Sharing stopped.' $true } })

    # ---- save / close ---------------------------------------------------------------------
    $n.CloseBtn.add_Click({ $w.Close() })
    $n.SaveBtn.add_Click({
        $addr = $n.PiAddress.Text.Trim()
        if (-not (Test-PiAddressText $addr)) { $n.NavConn.IsChecked = $true; & $say $n.SaveNote 'Check the Pi address.' 'Bad'; return }
        $v = & $readXfer; $e = Test-XferValues $v
        if ($e) { $n.NavFiles.IsChecked = $true; & $say $n.SaveNote $e 'Bad'; return }
        try {
            Set-PiAddress $addr
            $edgeNow = ($sides.Keys | Where-Object { $n[$sides[$_]].IsChecked }) | Select-Object -First 1
            $speedNow = ($speeds.Keys | Where-Object { $n[$speeds[$_]].IsChecked }) | Select-Object -First 1
            if ($edgeNow -and $speedNow) {
                Send-PiLink @{ cmd = 'settings'; edge = $edgeNow; speed = [double]$speedNow }
                if (-not $script:pl.agent) { & $say $n.SaveNote 'PiLink is not running: the screen side and speed were not saved.' 'Warn'; return }
            }
            Save-XferSettings $v
            $o = @{ showOnOpen = [bool]$n.OptShowOnOpen.IsChecked; clipboard = [bool]$n.OptClipboard.IsChecked
                    touch = [bool]$n.OptTouch.IsChecked; hotkey = [bool]$n.OptHotkey.IsChecked }
            Set-Opts $o
            Enable-Touch $o.touch
            Enable-Hotkey $o.hotkey
            Set-StartAtSignIn ([bool]$n.OptStartup.IsChecked)
            & $say $n.SaveNote ("Saved " + [char]0x2713) 'Good'
        } catch { & $say $n.SaveNote "Couldn't save: $($_.Exception.Message)" 'Bad' }
    })

    # ---- timer: keep the tray loop running, live status, async tests ------------------------
    $timer = New-Object System.Windows.Threading.DispatcherTimer
    $timer.Interval = [TimeSpan]::FromMilliseconds(150)
    $timer.add_Tick({
        if (-not $script:running) { $w.Close(); return }
        if ($script:showEvt.WaitOne(0) -or $script:openSettings) { $script:openSettings = $false; [void]$w.Activate() }
        try { Step-Main } catch { Write-TouchLog "loop: $($_.Exception.Message)" }

        # Status card
        $s = [string]$script:statusText
        $piNow = Get-PiLinkPi
        $piName = if ($piNow) { [string]$piNow.name } else { 'the Pi' }
        if ($script:sharing) { $key = 'share'; $dot = 'Good'; $t1 = 'Sharing'; $t2 = "Keyboard and mouse on $piName" }
        elseif ($s -match 'not paired') { $key = 'unp'; $dot = 'Warn'; $t1 = 'Not paired'; $t2 = 'Pair keyboard and mouse on the Connection page.' }
        elseif ($s -match 'not reachable') { $key = 'lost'; $dot = 'Warn'; $t1 = 'Pi not reachable'; $t2 = "Looking for $piName ..." }
        elseif ($s -match 'reconnecting') { $key = 'reco'; $dot = 'Idle'; $t1 = 'Reconnecting ...'; $t2 = $piName }
        elseif ($s -match 'connecting|starting') { $key = 'conn'; $dot = 'Idle'; $t1 = 'Connecting ...'; $t2 = $piName }
        else { $key = 'ok'; $dot = 'Good'; $t1 = 'Connected'; $t2 = "$piName, ready to share" }

        # Keyboard and mouse: paired Pi row
        $devSig = if ($piNow) { "$($piNow.id)|$($piNow.state)|$($piNow.always_allow)|$($piNow.name)" } else { '' }
        if ($devSig -ne $st.plDevSig) {
            $st.plDevSig = $devSig
            if ($piNow) {
                $stateText = @{ connected = 'connected'; connecting = 'connecting ...'; reconnecting = 'reconnecting ...'; searching = 'looking for it ...'
                                offline = 'not answering: if the Pi was reset or forgot this laptop, Pair again' }[[string]$piNow.state]
                if (-not $stateText) { $stateText = [string]$piNow.state }
                $n.PlDevTitle.Text = [string]$piNow.name
                $n.PlDevInfo.Text = "Paired, fingerprint $($piNow.fp)  -  $stateText"
                $n.PlPair.Content = 'Pair again...'; $n.PlRemove.Visibility = 'Visible'
                $st.plQuiet = $true; $n.PlAlways.IsChecked = [bool]$piNow.always_allow; $st.plQuiet = $false
                $n.PlAlways.IsEnabled = $true
            } else {
                $n.PlDevTitle.Text = 'Raspberry Pi'
                $n.PlDevInfo.Text = 'Not paired yet. Click Pair, then type the code the Pi shows.'
                $n.PlPair.Content = 'Pair...'; $n.PlRemove.Visibility = 'Collapsed'
                $n.PlAlways.IsEnabled = $false
            }
        }
        # Keyboard and mouse: pairing steps (events from PiLink)
        $pl = $script:pl
        if ($st.plFlow -eq 'scan' -and ($pl.scanSeq -ne $st.plScanSeq)) {
            $st.plScanSeq = $pl.scanSeq
            $open = @($pl.scan) | Where-Object { $_.pairing } | Select-Object -First 1
            if ($open) {
                $st.plFlow = 'pair'; $st.plPairSeq = $pl.pairSeq
                & $plShow "Found $($open.name). Connecting ..." 'Sub' $false '' $false ''
                Send-PiLink @{ cmd = 'pair'; id = [string]$open.id }
            } elseif ($pl.scanDone) {
                $st.plFlow = 'failed'
                $msgNone = "No PiLink device found. Make sure the Pi is on the same network. To pair a new PC, run 'pilink pair' on the Pi " +
                           '(pairing is open by itself until the first PC is paired). If Windows asked about a firewall for PiLink, allow it on Private networks.'
                & $plShow $msgNone 'Warn' $false '' $false 'Close'
            }
        }
        if ($st.plFlow -eq 'pair' -and $pl.pair -and $pl.pairSeq -ne $st.plPairSeq) {
            $st.plPairSeq = $pl.pairSeq
            $pe = $pl.pair; $nm = if ($pe.name) { [string]$pe.name } else { 'the Pi' }
            switch ([string]$pe.stage) {
                'connecting'  { & $plShow "Connecting to $nm ..." 'Sub' $false '' $false '' }
                'code'        { & $plShow "$nm shows a 4-digit code on its screen. Type it here:" 'Sub' $true '' $false ''; [void]$n.PlCode.Focus() }
                'verifying'   { & $plShow 'Checking the code ...' 'Sub' $false '' $false '' }
                'fingerprint' { $n.PlMatch.IsEnabled = $true
                                & $plShow "Check that $nm shows exactly this fingerprint. If it does, press Matches here and on the Pi." 'Sub' $false ([string]$pe.fp) $true '' }
                'waiting'     { & $plShow "Waiting for you to press Matches on $nm too ..." 'Sub' $false $n.PlFp.Text $false '' }
                'done'        { $st.plFlow = 'done'
                                & $plShow ("Paired with $nm " + [char]0x2713 + '. Turn sharing on from the Pi, or from the tray icon.') 'Good' $false '' $false 'Close' }
                'failed'      { $st.plFlow = 'failed'; & $plShow (Get-PairFailText ([string]$pe.reason)) 'Bad' $false '' $false 'Close' }
            }
        }
        $nx = $script:xfers.Count
        if ($nx) { $t2 += $(if ($nx -eq 1) { '  -  1 file transfer' } else { "  -  $nx file transfers" }) }
        $sig = "$key|$t2"
        if ($sig -ne $st.statusKey) {
            $st.statusKey = $sig
            $n.StatusDot.Fill = $R[$dot]; $n.StatusText.Text = $t1; $n.StatusSub.Text = $t2
            $n.StopShare.IsEnabled = [bool]$script:sharing
        }

        # Pi address test result
        if ($st.ping -and $st.ping.task.IsCompleted) {
            $p = $st.ping; $st.ping = $null; $t = $p.task
            if ($t.IsFaulted -or $t.IsCanceled) {
                & $say $n.TestPiResult "Can't reach $($p.addr) on port $Port. Check the address and that both are on the same network." 'Bad'
            } elseif ([int]$t.Result.StatusCode -eq 403) {
                & $say $n.TestPiResult "Reached the Pi at $($p.addr), but it rejected this laptop's pairing code. Use Pair again." 'Warn'
            } elseif ($t.Result.IsSuccessStatusCode) {
                $caps = ''
                try { $j = [Text.Encoding]::UTF8.GetString($t.Result.Content.ReadAsByteArrayAsync().Result) | ConvertFrom-Json
                      if (@($j.capabilities) -contains 'file-transfer-v1') { $caps = ', file transfer supported' } } catch {}
                & $say $n.TestPiResult ("$([char]0x2713) Pi Remote answered at $($p.addr)$caps.") 'Good'
            } else {
                & $say $n.TestPiResult "The Pi answered HTTP $([int]$t.Result.StatusCode)." 'Warn'
            }
            $p.client.Dispose()
        }
        # SSH test result
        if ($st.ssh) {
            $r = $st.ssh.run
            if ($r.Proc.HasExited -and $r.Err.IsCompleted) {
                if ($r.Proc.ExitCode -eq 0) { & $say $n.SshResult ("$([char]0x2713) SSH login as $($st.ssh.v.user) works. Files can be received.") 'Good' }
                else { & $say $n.SshResult (Get-SshProblem $r.Err.Result $st.ssh.v) 'Bad' }
                $st.ssh = $null
            } elseif (([DateTime]::Now - $st.ssh.at).TotalSeconds -gt 25) {
                try { $r.Proc.Kill() } catch {}
                & $say $n.SshResult "No answer from the Pi's SSH server." 'Bad'
                $st.ssh = $null
            }
        }
    })
    $timer.Start()
    try { [void]$w.ShowDialog() }
    finally {
        $timer.Stop()
        if ($st.ping) { try { $st.ping.client.Dispose() } catch {} }
        $script:settingsWin = $null
    }
    return $true
}

# ---- pairing window (PiPair.xaml) ---------------------------------------------------------------
function Show-PairWizard {
    # $true = paired and saved, $false = cancelled, $null = window unavailable (use old prompts).
    try {
        Add-Type -AssemblyName PresentationFramework, PresentationCore, WindowsBase
        if (-not ('PiDwm' -as [type])) {
            try { Add-Type -TypeDefinition ([IO.File]::ReadAllText((Join-Path $PSScriptRoot 'PiPrompt.cs'))) -ReferencedAssemblies System.Windows.Forms, System.Drawing } catch {}
        }
        $styles = [regex]::Match([IO.File]::ReadAllText((Join-Path $PSScriptRoot 'PiSettings.xaml')), '(?s)<Window\.Resources>(.*)</Window\.Resources>').Groups[1].Value
        $pw = [Windows.Markup.XamlReader]::Parse([IO.File]::ReadAllText((Join-Path $PSScriptRoot 'PiPair.xaml')).Replace('<!--STYLES-->', $styles))
    } catch { try { Write-TouchLog "pairing window: $($_.Exception.Message)" } catch {}; return $null }
    $dark = if ('PiDwm' -as [type]) { [PiDwm]::IsDark() } else { $false }
    Set-SettingsTheme $pw $dark
    $pR = $pw.Resources
    try {
        $iconFile = Join-Path $PSScriptRoot 'PiRemote.ico'
        if (Test-Path $iconFile) {
            $ico = New-Object System.Drawing.Icon $iconFile, 32, 32
            $pw.Icon = [System.Windows.Interop.Imaging]::CreateBitmapSourceFromHIcon($ico.Handle, [System.Windows.Int32Rect]::Empty, [System.Windows.Media.Imaging.BitmapSizeOptions]::FromEmptyOptions())
        }
    } catch {}
    $pw.add_SourceInitialized({
        $h = (New-Object System.Windows.Interop.WindowInteropHelper $pw).Handle
        $glassOn = $false
        if ('PiDwm' -as [type]) { $glassOn = [PiDwm]::Apply($h, $dark) }
        if ($glassOn) { [System.Windows.Interop.HwndSource]::FromHwnd($h).CompositionTarget.BackgroundColor = [System.Windows.Media.Colors]::Transparent }
        else { $pw.Background = $pR['WinSolid'] }
    })
    $pw.add_ContentRendered({ $pw.Topmost = $true; $pw.Topmost = $false; [void]$pw.Activate(); [void]$pn.Addr.Focus() })

    $pn = @{}
    foreach ($name in 'Chip1', 'Chip2', 'Chip3', 'Step1', 'Step2', 'Step3', 'Addr', 'Code', 'SideLeft', 'SideRight',
                      'SideTop', 'SideBottom', 'DoneTitle', 'Msg', 'BackBtn', 'CancelBtn', 'NextBtn') { $pn[$name] = $pw.FindName($name) }
    $old = if (Test-Path $Conf) { try { Get-Content $Conf -Raw | ConvertFrom-Json } catch { $null } } else { $null }
    $pst = @{ step = 1; ping = $null; result = $false }
    $pn.Addr.Text = $(if ($old) { [string]$old.pi } else { '' })
    $sides = @{ left = 'SideLeft'; right = 'SideRight'; top = 'SideTop'; bottom = 'SideBottom' }
    $side = 'right'
    try { if ($script:pl -and $script:pl.settings -and $script:pl.settings.edge) { $side = [string]$script:pl.settings.edge } } catch {}
    if (-not $sides.ContainsKey($side)) { $side = 'right' }
    $pn[$sides[$side]].IsChecked = $true

    $psay = { param([string]$text, [string]$tone)
        $pn.Msg.Text = $text; $pn.Msg.Foreground = $pR[$(if ($tone) { $tone } else { 'Sub' })]
        $pn.Msg.Visibility = $(if ($text) { 'Visible' } else { 'Collapsed' }) }
    $pshow = { param([int]$s)
        $pst.step = $s
        foreach ($i in 1..3) {
            $pn["Step$i"].Visibility = $(if ($i -eq $s) { 'Visible' } else { 'Collapsed' })
            $chip = $pn["Chip$i"]
            if ($i -eq $s) { $chip.Background = $pR['AccentGrad']; $chip.BorderBrush = $pR['AccentRim']; $chip.Child.Foreground = [System.Windows.Media.Brushes]::White }
            else { $chip.Background = $pR[$(if ($i -lt $s) { 'NavSel' } else { 'BtnBg' })]; $chip.BorderBrush = $pR['Rim']; $chip.Child.Foreground = $pR[$(if ($i -lt $s) { 'Fg' } else { 'Sub' })] }
        }
        $pn.BackBtn.Visibility = $(if ($s -eq 2) { 'Visible' } else { 'Hidden' })
        $pn.CancelBtn.Visibility = $(if ($s -eq 3) { 'Collapsed' } else { 'Visible' })
        $pn.NextBtn.Content = @('', 'Connect', 'Save', 'Finish')[$s]
        $pn.NextBtn.IsEnabled = $true
    }
    & $pshow 1

    $pn.CancelBtn.add_Click({ $pw.Close() })
    $pn.BackBtn.add_Click({ & $psay ''; & $pshow 1 })
    $pn.NextBtn.add_Click({
        if ($pst.step -eq 1) {
            $addr = $pn.Addr.Text.Trim(); $code = $pn.Code.Text.Trim().ToUpper()
            if (-not (Test-PiAddressText $addr)) { & $psay 'Enter the Pi address shown on the Pi (like 192.168.3.72).' 'Bad'; return }
            if ($code -notmatch '^[A-Z0-9]{4}(-?[A-Z0-9]{4}){1,5}$') { & $psay 'Enter the pairing code exactly as the Pi shows it.' 'Bad'; return }
            $h = [System.Net.Http.HttpClient]::new(); $h.Timeout = [TimeSpan]::FromSeconds(8)
            $h.DefaultRequestHeaders.Add('X-Token', $code)
            $pst.ping = @{ task = $h.GetAsync("http://${addr}:$Port/ping"); client = $h; addr = $addr; code = $code }
            $pn.NextBtn.IsEnabled = $false
            & $psay "Connecting to $addr ..." 'Sub'
        } elseif ($pst.step -eq 2) {
            $sideNow = ($sides.Keys | Where-Object { $pn[$sides[$_]].IsChecked }) | Select-Object -First 1
            try {
                # The side goes to PiLink now if it runs, otherwise when it starts (config 'edge').
                $new = [ordered]@{ pi = $pst.addr; token = $pst.code }
                if ($script:pl -and $script:pl.agent) { Send-PiLink @{ cmd = 'settings'; edge = $sideNow } }
                else { $new['edge'] = $sideNow }
                foreach ($k in 'transfer', 'options') { if ($old -and $old.$k) { $new[$k] = $old.$k } }
                $new | ConvertTo-Json -Depth 6 | Set-Content -Path $Conf -Encoding UTF8
                Install-Startup
            } catch { & $psay "Pairing failed: $($_.Exception.Message)" 'Bad'; return }
            $pn.DoneTitle.Text = "Paired with the Pi at $($pst.addr)"
            $pst.result = $true
            & $psay ''
            & $pshow 3
        } else {
            $pw.Close()
        }
    })
    $ptimer = New-Object System.Windows.Threading.DispatcherTimer
    $ptimer.Interval = [TimeSpan]::FromMilliseconds(120)
    $ptimer.add_Tick({
        if (-not $pst.ping -or -not $pst.ping.task.IsCompleted) { return }
        $p = $pst.ping; $pst.ping = $null; $t = $p.task
        $pn.NextBtn.IsEnabled = $true
        if ($t.IsFaulted -or $t.IsCanceled) { & $psay "Can't reach $($p.addr). Check the address and that the laptop and the Pi are on the same network." 'Bad' }
        elseif ([int]$t.Result.StatusCode -eq 403) { & $psay "That pairing code isn't right. Check it on the Pi (right-click the mouse icon > Show pairing code)." 'Bad' }
        elseif (-not $t.Result.IsSuccessStatusCode) { & $psay "The Pi answered HTTP $([int]$t.Result.StatusCode)." 'Bad' }
        else { $pst.addr = $p.addr; $pst.code = $p.code; & $pshow 2 }
        $p.client.Dispose()
    })
    $ptimer.Start()
    try { [void]$pw.ShowDialog() } finally { $ptimer.Stop() }
    return $pst.result
}
