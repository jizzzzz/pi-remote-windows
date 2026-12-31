# Returns the path of the Roslyn csc.exe. Used by build.ps1 and pilink\build.ps1.
$ErrorActionPreference = 'Stop'
$csc = 'C:\Program Files (x86)\Microsoft Visual Studio\2022\BuildTools\MSBuild\Current\Bin\Roslyn\csc.exe'
if (Test-Path $csc) { return $csc }
$vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
if (Test-Path $vswhere) {
    $csc = & $vswhere -latest -products * -requires Microsoft.Component.MSBuild -find 'MSBuild\**\Bin\Roslyn\csc.exe' | Select-Object -First 1
    if ($csc) { return $csc }
}
throw 'csc.exe not found (install Visual Studio 2022 or its Build Tools)'
