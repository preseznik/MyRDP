# Requires Visual Studio C++ desktop tools and Windows SDK on the build PC only.
[CmdletBinding()]
param([string]$OutputFolder = (Join-Path $PSScriptRoot '..\artifacts\GraphicsCheck'))

$ErrorActionPreference = 'Stop'
$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
$install = & $vswhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if (!$install) { throw 'Install Visual Studio C++ desktop tools.' }
$devShell = Join-Path $install 'Common7\Tools\Launch-VsDevShell.ps1'
$folder = New-Item -ItemType Directory -Path $OutputFolder -Force
foreach ($arch in 'x86','x64') {
    & $devShell -Arch $arch -HostArch amd64 -SkipAutomaticLocation | Out-Null
    $target = Join-Path $folder.FullName "GraphicsCheck-$arch"
    & cl.exe /nologo /W4 /WX /O2 /MT /EHsc /std:c++17 "$PSScriptRoot\GraphicsCheck.cpp" "/Fo$target.obj" "/Fe$target.exe" d3d9.lib d3d11.lib dxgi.lib user32.lib wtsapi32.lib
    if ($LASTEXITCODE) { throw "Graphics check build failed for $arch." }
}
Copy-Item -LiteralPath "$PSScriptRoot\Measure-Graphics.ps1","$PSScriptRoot\Compare-Graphics.ps1" -Destination $folder.FullName
Get-Item -LiteralPath $folder.FullName
