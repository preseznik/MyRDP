# Fail before creating any archives. Review changes in the sorted file list
# (including runtime pack filenames) before updating the approved fingerprint.
param([Parameter(Mandatory)][string]$Folder)
$ErrorActionPreference = 'Stop'
$config = Get-Content -Raw -LiteralPath (Join-Path $Folder 'MyRDP.runtimeconfig.json') | ConvertFrom-Json
foreach ($name in 'Microsoft.NETCore.App','Microsoft.WindowsDesktop.App') {
    $frameworks = @($config.runtimeOptions.includedFrameworks | Where-Object name -eq $name)
    if ($frameworks.Count -ne 1 -or [version]$frameworks[0].version -lt [version]'10.0.16') {
        throw "$name requires a fresh restore and publish with .NET 10.0.16 or later."
    }
}
[string[]]$paths = foreach ($item in Get-ChildItem -LiteralPath $Folder -Force -Recurse) {
    if ($item.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) { throw "Link in package: $item" }
    if (!$item.PSIsContainer) { [IO.Path]::GetRelativePath($Folder, $item.FullName) }
}
[Array]::Sort($paths, [StringComparer]::Ordinal)
$fingerprint = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes(($paths -join [char]10))))
if ($fingerprint -ne '7996DCA978A5C93021F571E1B07D6415408D8292C7A51F45B349EA310BB49630') {
    throw "Unexpected package contents. Review $Folder ($($paths.Count) files, $fingerprint)."
}
# Read embedded build inputs without executing the staged assembly.
$stream = [IO.File]::OpenRead((Join-Path $Folder 'MyRDP.dll'))
$pe = [Reflection.PortableExecutable.PEReader]::new($stream)
try {
    $meta = [Reflection.Metadata.PEReaderExtensions]::GetMetadataReader($pe)
    foreach ($handle in $meta.MethodDefinitions) {
        if ($meta.GetString($meta.GetMethodDefinition($handle).Name) -eq 'SmokeTest') { throw 'Test code in release' }
    }
    $expected = @{
        CompanionDigest = (Get-FileHash -LiteralPath (Join-Path $Folder 'Companion\MyRDP.Companion.exe')).Hash
        ReleaseKeys = (Get-Content -Raw -LiteralPath "$PSScriptRoot\release-keys.txt").Trim()
    }
    foreach ($handle in $meta.ManifestResources) {
        $resource = $meta.GetManifestResource($handle)
        $name = $meta.GetString($resource.Name)
        if (!$expected.ContainsKey($name)) { continue }
        $bytes = [byte[]]$pe.GetSectionData($pe.PEHeaders.CorHeader.ResourcesDirectory.RelativeVirtualAddress + [int]$resource.Offset).GetContent()
        $value = [Text.Encoding]::UTF8.GetString($bytes, 4, [BitConverter]::ToInt32($bytes,0)).Trim()
        if ($expected[$name] -cne $value) { throw "Incorrect embedded $name" }
        $expected.Remove($name)
    }
    if ($expected.Count) { throw 'Missing release verification resources' }
} finally { $pe.Dispose(); $stream.Dispose() }
"Verified runtime, Companion, public keys and $($paths.Count) payload paths."
