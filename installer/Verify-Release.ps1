# Run from a previously trusted checkout with the public keys pinned in it.
[CmdletBinding()]
param([Parameter(Mandatory)][string]$File, [Parameter(Mandatory)][version]$Version)
$ErrorActionPreference = 'Stop'
$asset = Get-Item -LiteralPath $File
if ($Version.Revision -ge 0 -or $Version.Build -lt 0 -or $asset.Name -cnotin @(
    'MyRDP-Setup-x64.exe', "MyRDP-$Version-win-x64.zip", "MyRDP-Companion-$Version-win-x64.zip")) {
    throw 'Expected a three-part version and the original release filename.'
}
$manifest = Join-Path $asset.DirectoryName 'SHA256SUMS.txt'
$bytes = [IO.File]::ReadAllBytes($manifest)
$signature = [IO.File]::ReadAllBytes("$manifest.sig")
$verified = $false
foreach ($key in Get-Content -LiteralPath "$PSScriptRoot\release-keys.txt") {
    $rsa = [Security.Cryptography.RSA]::Create()
    try {
        $size = 0
        $rsa.ImportSubjectPublicKeyInfo([Convert]::FromBase64String($key), [ref]$size)
        if ($rsa.VerifyData($bytes, $signature, [Security.Cryptography.HashAlgorithmName]::SHA256,
            [Security.Cryptography.RSASignaturePadding]::Pss)) { $verified = $true; break }
    } finally { $rsa.Dispose() }
}
if (!$verified) { throw 'Untrusted release signature.' }
$lines = [Text.Encoding]::ASCII.GetString($bytes).TrimEnd() -split '\r?\n'
$hash = (Get-FileHash -LiteralPath $asset.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
if ($lines[0] -cne "# MyRDP $Version" -or $lines -cnotcontains "$hash  $($asset.Name)") {
    throw 'Version, filename or SHA-256 mismatch.'
}
"Verified MyRDP $Version release signature and $($asset.Name)."
