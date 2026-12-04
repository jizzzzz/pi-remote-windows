# Builds PiLink.exe (and the test-vector checker with -Tests) with the VS Build Tools Roslyn compiler.
param([switch]$Tests, [switch]$Keys)
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$csc = 'C:\Program Files (x86)\Microsoft Visual Studio\2022\BuildTools\MSBuild\Current\Bin\Roslyn\csc.exe'
$fw = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319'
$bc = Join-Path $root 'lib\BouncyCastle.Cryptography.dll'
$out = Join-Path $root 'bin'
New-Item -ItemType Directory -Force $out | Out-Null
if (-not (Test-Path "$out\BouncyCastle.Cryptography.dll")) { Copy-Item $bc $out -Force }   # a running PiLink.exe locks it
$refs = @("/r:$bc", "/r:$fw\System.Web.Extensions.dll", "/r:$fw\System.Security.dll", "/r:$fw\System.Core.dll")
$common = @('/nologo', '/langversion:latest', '/optimize+', '/platform:anycpu', '/nowarn:1701,1702') + $refs
$core = @("$root\src\Crypto.cs", "$root\src\Wire.cs")

if ($Tests) {
    & $csc @common /target:exe "/out:$out\Vectors.exe" @core "$root\tests\Vectors.cs"
    if ($LASTEXITCODE) { throw "test build failed" }
    return
}
$src = Get-ChildItem "$root\src\*.cs" | ForEach-Object FullName
$win = @("/r:$fw\System.Windows.Forms.dll", "/r:$fw\System.Drawing.dll")
if ($Keys) {
    & $csc @common @win /target:exe /main:KeysTest "/out:$out\Keys.exe" @src "$root\tests\Keys.cs"
    if ($LASTEXITCODE) { throw "keys test build failed" }
    return
}
& $csc @common @win /target:winexe "/out:$out\PiLink.exe" @src
if ($LASTEXITCODE) { throw "build failed" }
