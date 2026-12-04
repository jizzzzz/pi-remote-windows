# Builds PiRemote.ico (teal glass tile with a mouse glyph) and "Pi Remote.exe" (Launcher.cs).
# Run again after changing Launcher.cs. Windows PowerShell 5.1.
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing
$dir = $PSScriptRoot
$ico = Join-Path $dir 'PiRemote.ico'

function New-IconBitmap([int]$s) {
    $bmp = New-Object System.Drawing.Bitmap $s, $s, ([System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = 'AntiAlias'; $g.TextRenderingHint = 'AntiAliasGridFit'; $g.PixelOffsetMode = 'HighQuality'
    $m = [Math]::Max(0.5, $s / 32.0)                      # small margin
    $r = New-Object System.Drawing.RectangleF $m, $m, ($s - 2 * $m), ($s - 2 * $m)
    $rad = $r.Width * 0.26
    $p = New-Object System.Drawing.Drawing2D.GraphicsPath
    $d = $rad * 2
    $p.AddArc($r.X, $r.Y, $d, $d, 180, 90); $p.AddArc($r.Right - $d, $r.Y, $d, $d, 270, 90)
    $p.AddArc($r.Right - $d, $r.Bottom - $d, $d, $d, 0, 90); $p.AddArc($r.X, $r.Bottom - $d, $d, $d, 90, 90); $p.CloseFigure()
    $fill = New-Object System.Drawing.Drawing2D.LinearGradientBrush ([System.Drawing.RectangleF]::Inflate($r, 1, 1)),
            ([System.Drawing.Color]::FromArgb(255, 60, 196, 180)), ([System.Drawing.Color]::FromArgb(255, 14, 124, 112)), 90.0
    $g.FillPath($fill, $p)
    if ($s -ge 24) {   # glossy top half and a light rim, like the settings window logo
        $g.SetClip($p)
        $top = New-Object System.Drawing.RectangleF $r.X, $r.Y, $r.Width, ($r.Height * 0.5)
        $gl = New-Object System.Drawing.Drawing2D.LinearGradientBrush ([System.Drawing.RectangleF]::Inflate($top, 0, 1)),
              ([System.Drawing.Color]::FromArgb(80, 255, 255, 255)), ([System.Drawing.Color]::FromArgb(0, 255, 255, 255)), 90.0
        $g.FillRectangle($gl, $top); $g.ResetClip()
        $pen = New-Object System.Drawing.Pen ([System.Drawing.Color]::FromArgb(110, 255, 255, 255)), ([Math]::Max(1.0, $s / 64.0))
        $g.DrawPath($pen, $p)
    }
    $fam = $null
    foreach ($f in [System.Drawing.FontFamily]::Families) { if ($f.Name -eq 'Segoe Fluent Icons') { $fam = $f } }
    if (-not $fam) { $fam = New-Object System.Drawing.FontFamily 'Segoe MDL2 Assets' }
    $font = New-Object System.Drawing.Font $fam, ([float]($s * 0.50)), ([System.Drawing.FontStyle]::Regular), ([System.Drawing.GraphicsUnit]::Pixel)
    $sf = New-Object System.Drawing.StringFormat; $sf.Alignment = 'Center'; $sf.LineAlignment = 'Center'
    $g.DrawString([string][char]0xE962, $font, [System.Drawing.Brushes]::White, (New-Object System.Drawing.RectangleF 0, ($s * 0.02), $s, $s), $sf)
    $g.Dispose()
    $bmp
}

# ICO with classic 32-bit DIB frames (readable by every Windows API and by csc).
$sizes = 16, 20, 24, 32, 40, 48, 64, 256
$frames = foreach ($s in $sizes) {
    $bmp = New-IconBitmap $s
    $ms = New-Object IO.MemoryStream; $w = New-Object IO.BinaryWriter $ms
    $w.Write([int]40); $w.Write([int]$s); $w.Write([int]($s * 2)); $w.Write([int16]1); $w.Write([int16]32)
    $w.Write([int]0); $w.Write([int]0); $w.Write([int]0); $w.Write([int]0); $w.Write([int]0); $w.Write([int]0)
    for ($y = $s - 1; $y -ge 0; $y--) {
        for ($x = 0; $x -lt $s; $x++) { $c = $bmp.GetPixel($x, $y); $w.Write([byte]$c.B); $w.Write([byte]$c.G); $w.Write([byte]$c.R); $w.Write([byte]$c.A) }
    }
    $maskRow = [int]([Math]::Ceiling($s / 32.0) * 4)
    $w.Write((New-Object byte[] ($maskRow * $s)))          # AND mask: all zero (alpha does the work)
    $w.Flush(); $bmp.Dispose()
    , $ms.ToArray()
}
$out = New-Object IO.MemoryStream; $w = New-Object IO.BinaryWriter $out
$w.Write([int16]0); $w.Write([int16]1); $w.Write([int16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $s = $sizes[$i]; $len = $frames[$i].Length
    $w.Write([byte]($(if ($s -ge 256) { 0 } else { $s }))); $w.Write([byte]($(if ($s -ge 256) { 0 } else { $s })))
    $w.Write([byte]0); $w.Write([byte]0); $w.Write([int16]1); $w.Write([int16]32); $w.Write([int]$len); $w.Write([int]$offset)
    $offset += $len
}
foreach ($f in $frames) { $w.Write($f) }
$w.Flush(); [IO.File]::WriteAllBytes($ico, $out.ToArray())
"icon: $ico"

$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path $csc)) { $csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework\v4.0.30319\csc.exe' }
$exe = Join-Path $dir 'Pi Remote.exe'
& $csc /nologo /target:winexe /optimize "/win32icon:$ico" "/out:$exe" /r:System.Windows.Forms.dll (Join-Path $dir 'Launcher.cs')
if ($LASTEXITCODE -ne 0) { throw "csc failed ($LASTEXITCODE)" }
"launcher: $exe"
