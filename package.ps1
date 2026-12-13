# Run from a normal Windows PowerShell 7 session after npm ci and dotnet restore.
[CmdletBinding()]
param([string]$Label = (Get-Date -Format 'yyyyMMdd-HHmmss'), [switch]$Installer, [string]$IsccPath,
    [string]$SigningKey = 'MyRDP.Release.1', [string]$RecoveryKeyFile)

$ErrorActionPreference = 'Stop'
if ($RecoveryKeyFile -and (!$Installer -or $PSBoundParameters.ContainsKey('SigningKey'))) {
    throw 'Use -RecoveryKeyFile with -Installer instead of -SigningKey.'
}
if ($Label -notmatch '^[A-Za-z0-9._-]+$') { throw 'Invalid build label.' }
$artifacts = Join-Path $PSScriptRoot 'artifacts'
$folder = Join-Path $artifacts "MyRDP-$Label-win-x64"
$companionZip = Join-Path $artifacts "MyRDP-Companion-$Label-win-x64.zip"
if ($Installer) {
    if ($Label -notmatch '^\d+\.\d+\.\d+$' -or (Test-Path -LiteralPath (Join-Path $artifacts "release\$Label"))) {
        throw 'Use a fresh three-part release version.'
    }
    if ($RecoveryKeyFile) {
        . "$PSScriptRoot\installer\RecoveryKey.ps1"
        $RecoveryKeyFile = (Resolve-Path -LiteralPath $RecoveryKeyFile).Path
    } elseif (![Security.Cryptography.CngKey]::Exists($SigningKey)) { throw 'Release signing key unavailable.' }
    if (!$IsccPath) {
        $IsccPath = @("$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe",
            "$env:ProgramFiles\Inno Setup 6\ISCC.exe", ([Environment]::GetFolderPath('ProgramFilesX86') + '\Inno Setup 6\ISCC.exe')) |
            Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } | Select-Object -First 1
    }
    if (!$IsccPath -or !(Test-Path -LiteralPath $IsccPath -PathType Leaf)) { throw 'Install Inno Setup 6 or supply -IsccPath.' }
}
if ((Test-Path -LiteralPath $folder) -or (Test-Path -LiteralPath "$folder.zip") -or (Test-Path -LiteralPath $companionZip)) {
    throw 'Choose a new build label to avoid overwriting existing output.'
}

dotnet publish (Join-Path $PSScriptRoot 'MyRDP') -c Release -r win-x64 --self-contained true --no-restore -p:DebugType=None -p:SmokeTests=false -o $folder
if ($LASTEXITCODE) { throw 'Publish failed.' }
foreach ($name in 'MyRDP.exe','App.xbf','MainWindow.xbf','MyRDP.pri','AxMSTSCLib.dll','MSTSCLib.dll','coreclr.dll','Renci.SshNet.dll','Terminal\xterm.js','Terminal\index.html','Terminal\console.js','Terminal\xterm.css','Terminal\addon-fit.js') {
    if (!(Test-Path -LiteralPath (Join-Path $folder $name) -PathType Leaf)) { throw "Missing $name" }
}
$assets = Get-Content -Raw -LiteralPath (Join-Path $PSScriptRoot 'MyRDP\obj\project.assets.json') | ConvertFrom-Json -AsHashtable
if (!(Test-Path -LiteralPath (Join-Path $folder 'LanMedia.dll') -PathType Leaf)) { throw 'Missing LAN media DLL' }
$cache = $assets.packageFolders.Keys | Select-Object -First 1
$licenses = New-Item -ItemType Directory -Path (Join-Path $folder 'Notices')
foreach ($library in $assets.libraries.Values) {
    $package = Join-Path $cache $library.path
    foreach ($notice in 'LICENSE.txt','LICENSE.md','NOTICE.txt','THIRD-PARTY-NOTICES.TXT') {
        $source = Join-Path $package $notice
        if (Test-Path -LiteralPath $source) {
            Copy-Item -LiteralPath $source -Destination (Join-Path $licenses.FullName ("{0}-{1}" -f ($library.path -replace '/','-'),$notice))
        }
    }
}
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'THIRD-PARTY.txt') -Destination $licenses.FullName
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Companion\Drivers\LICENSE.txt') -Destination (Join-Path $folder 'Companion\VirtualDisplay-LICENSE.txt')
& "$PSScriptRoot\installer\Test-Payload.ps1" -Folder $folder
[System.IO.Compression.ZipFile]::CreateFromDirectory((Join-Path $folder 'Companion'), $companionZip)
[System.IO.Compression.ZipFile]::CreateFromDirectory($folder, "$folder.zip", [System.IO.Compression.CompressionLevel]::Fastest, $false)
Get-FileHash -LiteralPath "$folder.zip" -Algorithm SHA256 | Format-List Path,Hash
if ($Installer) {
    $release = New-Item -ItemType Directory -Path (Join-Path $artifacts "release\$Label")
    $version = [Reflection.AssemblyName]::GetAssemblyName((Join-Path $folder 'MyRDP.dll')).Version
    if ($version.ToString(3) -cne $Label) { throw 'Release label does not match the client.' }
    if ($version -ne [Reflection.AssemblyName]::GetAssemblyName((Join-Path $folder 'Companion\MyRDP.Companion.exe')).Version) {
        throw 'Companion does not match the client version.'
    }
    & $IsccPath /Q "/DStageDir=$folder" "/DReleaseDir=$($release.FullName)" "/DAppVersion=$($version.ToString(3))" (Join-Path $PSScriptRoot 'installer\MyRDP.iss')
    if ($LASTEXITCODE) { throw 'Installer build failed.' }
    $setup = Join-Path $release.FullName 'MyRDP-Setup-x64.exe'
    if ((Get-Item -LiteralPath $setup).VersionInfo.FileVersion.TrimEnd() -ne $version.ToString(3)) { throw 'Unexpected installer version.' }
    $hashes = Get-FileHash -LiteralPath $setup,"$folder.zip",$companionZip -Algorithm SHA256
    $manifest = Join-Path $release.FullName 'SHA256SUMS.txt'
    $lines = @("# MyRDP $Label") + @($hashes | ForEach-Object { $_.Hash.ToLowerInvariant() + '  ' + [IO.Path]::GetFileName($_.Path) })
    Set-Content -LiteralPath $manifest -Value $lines -Encoding ascii
    $key = $null
    $rsa = $null
    try {
        if ($RecoveryKeyFile) {
            $rsa = Read-MyRdpRecoveryKey $RecoveryKeyFile
        } else {
            $key = [Security.Cryptography.CngKey]::Open($SigningKey)
            $rsa = [Security.Cryptography.RSACng]::new($key)
        }
        $pins = Get-Content -LiteralPath "$PSScriptRoot\installer\release-keys.txt"
        if ($pins -cnotcontains [Convert]::ToBase64String($rsa.ExportSubjectPublicKeyInfo())) {
            throw 'The signing key does not match the embedded public keys.'
        }
        $sig = $rsa.SignData([IO.File]::ReadAllBytes($manifest), [Security.Cryptography.HashAlgorithmName]::SHA256,
            [Security.Cryptography.RSASignaturePadding]::Pss)
        [IO.File]::WriteAllBytes("$manifest.sig", $sig)
    } finally {
        if ($rsa) { $rsa.Dispose() }
        if ($key) { $key.Dispose() }
    }
    $hashes | Format-Table Path,Hash
}
