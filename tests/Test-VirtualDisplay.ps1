$ErrorActionPreference = 'Stop'
$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
$vs = & $vswhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
& (Join-Path $vs 'Common7\Tools\Launch-VsDevShell.ps1') -Arch x64 -HostArch amd64 -SkipAutomaticLocation | Out-Null
$folder = New-Item -ItemType Directory -Path "$PSScriptRoot\..\artifacts\display-tests" -Force
$target = Join-Path $folder.FullName 'VirtualDisplayTests'
& cl.exe /nologo /W4 /WX /O2 /MT /EHsc /std:c++17 "$PSScriptRoot\VirtualDisplayTests.cpp" "/Fo$target.obj" "/Fe$target.exe" user32.lib setupapi.lib newdev.lib cfgmgr32.lib uuid.lib /link "/IMPLIB:$target.lib"
if ($LASTEXITCODE) { throw 'Virtual display test build failed.' }
& "$target.exe"
if ($LASTEXITCODE) { throw 'Virtual display test failed.' }
