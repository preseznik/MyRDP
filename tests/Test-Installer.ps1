# Test a locally built release on a machine without an existing MyRDP install.
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Label, [string]$PreviousSetup)
$ErrorActionPreference = 'Stop'
if ($Label -notmatch '^[A-Za-z0-9._-]+$') { throw 'Invalid build label.' }
$registry = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\{B56DF801-B790-4AB3-A1E1-98E7989D91CC}_is1'
if ((Test-Path -LiteralPath $registry) -or (Test-Path -LiteralPath "$env:LOCALAPPDATA\Programs\MyRDP\Client\MyRDP.exe")) {
    throw 'Test requires a Windows account without an installed MyRDP client.'
}
$artifacts = Join-Path (Split-Path $PSScriptRoot -Parent) 'artifacts'
$setup = Get-Item -LiteralPath (Join-Path $artifacts "release\$Label\MyRDP-Setup-x64.exe")
$payload = Get-Item -LiteralPath (Join-Path $artifacts "MyRDP-$Label-win-x64")
$root = New-Item -ItemType Directory -Path (Join-Path $artifacts ('setup-test-' + [guid]::NewGuid().ToString('N')))
$target = Join-Path $root.FullName 'Test Client'
$uninstall = Join-Path $target 'unins000.exe'

function Invoke-InstallerTestStep([string]$File, [string]$Step) {
    $log = Join-Path $root.FullName "$Step.log"
    $arguments = @('/VERYSILENT','/SUPPRESSMSGBOXES','/NORESTART',"/LOG=""$log""")
    if ($Step -ne 'uninstall') { $arguments += @('/NOCLOSEAPPLICATIONS','/NOICONS','/MERGETASKS="!desktopicon"',"/DIR=""$target""") }
    $process = Start-Process -FilePath $File -ArgumentList $arguments -WindowStyle Hidden -Wait -PassThru
    if ($process.ExitCode) { throw "$Step failed. See $log" }
    if ($Step -ne 'uninstall') {
        $entry = Get-ItemProperty -LiteralPath $registry
        if ($entry.InstallLocation.TrimEnd('\') -ne $target -or $entry.DisplayVersion -ne (Get-Item -LiteralPath $File).VersionInfo.FileVersion.TrimEnd()) {
            throw 'Unexpected installation directory or version.'
        }
        "Installed $($entry.DisplayVersion) in the disposable directory"
    }
}

try {
    if ($PreviousSetup) { Invoke-InstallerTestStep (Resolve-Path -LiteralPath $PreviousSetup).Path 'baseline' }
    Invoke-InstallerTestStep $setup.FullName 'install'
    $files = Get-ChildItem -LiteralPath $payload.FullName -Recurse -File
    foreach ($file in $files) {
        $relative = [IO.Path]::GetRelativePath($payload.FullName, $file.FullName)
        if ((Get-FileHash -LiteralPath $file.FullName).Hash -ne (Get-FileHash -LiteralPath (Join-Path $target $relative)).Hash) {
            throw "Installer mismatch for $relative"
        }
    }
    "Verified $($files.Count) installed files against the release"
} finally {
    if ((Test-Path -LiteralPath $uninstall) -and (Test-Path -LiteralPath $registry) -and
        (Get-ItemProperty -LiteralPath $registry).InstallLocation.TrimEnd('\') -eq $target) {
        Invoke-InstallerTestStep $uninstall 'uninstall'
    }
}
if ((Test-Path -LiteralPath $registry) -or (Test-Path -LiteralPath (Join-Path $target 'MyRDP.exe'))) {
    throw 'The test installation did not uninstall cleanly.'
}
"Verified uninstall. Logs in $($root.FullName)"
