param([Parameter(Mandatory)][string]$OutputFolder)
$ErrorActionPreference = 'Stop'
$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
$vs = & $vswhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if (!$vs) { throw 'Install Visual Studio C++ desktop tools.' }
& (Join-Path $vs 'Common7\Tools\Launch-VsDevShell.ps1') -Arch x64 -HostArch amd64 -SkipAutomaticLocation | Out-Null
$folder = New-Item -ItemType Directory -Path $OutputFolder -Force
$target = Join-Path $folder.FullName 'DesktopCapture'
& cl.exe /nologo /W4 /WX /O2 /MT /LD /EHsc /std:c++17 "$PSScriptRoot\DesktopCapture.cpp" "$PSScriptRoot\VirtualDisplay.cpp" "/Fo$($folder.FullName)\\" "/Fe$target.dll" d3d11.lib dxgi.lib user32.lib setupapi.lib newdev.lib cfgmgr32.lib uuid.lib /link "/IMPLIB:$target.lib"
if ($LASTEXITCODE) { throw 'Desktop capture build failed.' }
$target = Join-Path $folder.FullName 'LanMedia'
& cl.exe /nologo /W4 /WX /O2 /MT /LD /EHsc /std:c++17 "$PSScriptRoot\LanVideo.cpp" "$PSScriptRoot\LanAudio.cpp" "/Fo$($folder.FullName)\\" "/Fe$target.dll" mfplat.lib mfuuid.lib ole32.lib wmcodecdspuuid.lib strmiids.lib /link "/IMPLIB:$target.lib"
if ($LASTEXITCODE) { throw 'LAN media build failed.' }
