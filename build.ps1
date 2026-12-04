# Builds the Pi Remote installer: dist\PiRemote-Setup-<version>.exe
#   .\build.ps1              build PiLink, run its tests, build the launcher and the installer
#   .\build.ps1 -SkipTests   same without the PiLink tests
# Needs only Windows (.NET Framework 4.8) and the VS Build Tools Roslyn compiler (csc.exe). Windows PowerShell 5.1.
param([switch]$SkipTests)
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$version = (Get-Content "$root\VERSION" -Raw).Trim()
$csc = 'C:\Program Files (x86)\Microsoft Visual Studio\2022\BuildTools\MSBuild\Current\Bin\Roslyn\csc.exe'
if (-not (Test-Path $csc)) { throw "csc.exe not found at $csc (install Visual Studio 2022 Build Tools)" }
$fw = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319'
$build = Join-Path $root 'build'
$stage = Join-Path $build 'stage'
$dist = Join-Path $root 'dist'

function Step($m) { Write-Host "== $m" -ForegroundColor Cyan }
function Csc { & $csc @args; if ($LASTEXITCODE) { throw "csc failed ($LASTEXITCODE)" } }

Remove-Item $build -Recurse -Force -ErrorAction SilentlyContinue
New-Item -ItemType Directory -Force $stage, $dist | Out-Null

Step "PiLink $version"
& "$root\pilink\build.ps1"
if (-not $SkipTests) {
    Step 'PiLink tests'
    & "$root\pilink\build.ps1" -Tests
    & "$root\pilink\bin\Vectors.exe" "$root\pilink\tests\test-vectors.json" | Select-Object -Last 1
    if ($LASTEXITCODE) { throw 'PiLink test vectors failed' }
    & "$root\pilink\build.ps1" -Keys
    & "$root\pilink\bin\Keys.exe" | Select-String '^(FAIL|table|layout sweep)'
    if ($LASTEXITCODE) { throw 'PiLink key map test failed' }
}

Step 'Staging the app'
Copy-Item "$root\app\*" $stage -Recurse
New-Item -ItemType Directory -Force "$stage\PiLink\bin" | Out-Null
Copy-Item "$root\pilink\bin\PiLink.exe", "$root\pilink\bin\BouncyCastle.Cryptography.dll" "$stage\PiLink\bin"
Copy-Item "$root\LICENSES.txt" $stage
Csc /nologo /optimize+ /target:winexe "/win32icon:$root\app\PiRemote.ico" "/out:$stage\Pi Remote.exe" `
    "/r:$fw\System.Windows.Forms.dll" "$root\launcher\Launcher.cs"

Step 'Payload'
Add-Type -AssemblyName System.IO.Compression.FileSystem
$payload = Join-Path $build 'payload.zip'
[IO.Compression.ZipFile]::CreateFromDirectory($stage, $payload, [IO.Compression.CompressionLevel]::Optimal, $false)

Step "Installer $version"
$parts = ($version.Split('.') + @('0', '0', '0'))[0..3] -join '.'
@"
using System.Reflection;
[assembly: AssemblyTitle("Pi Remote setup")]
[assembly: AssemblyProduct("Pi Remote")]
[assembly: AssemblyVersion("$parts")]
[assembly: AssemblyFileVersion("$parts")]
[assembly: AssemblyInformationalVersion("$version")]
static class Version { public const string Text = "$version"; }
"@ | Set-Content "$build\Version.cs" -Encoding UTF8
$out = Join-Path $dist "PiRemote-Setup-$version.exe"
Csc /nologo /optimize+ /langversion:latest /target:winexe "/win32icon:$root\app\PiRemote.ico" "/win32manifest:$root\installer\Setup.manifest" `
    "/resource:$payload,payload.zip" "/out:$out" `
    "/r:$fw\System.Windows.Forms.dll" "/r:$fw\System.Drawing.dll" "/r:$fw\System.Management.dll" `
    "/r:$fw\System.IO.Compression.dll" "/r:$fw\System.IO.Compression.FileSystem.dll" "/r:$fw\System.Core.dll" `
    "$root\installer\Setup.cs" "$build\Version.cs"
$h = (Get-FileHash $out -Algorithm SHA256).Hash
Write-Host ("Built {0} ({1:N1} MB)`nSHA256 {2}" -f $out, ((Get-Item $out).Length / 1MB), $h) -ForegroundColor Green
