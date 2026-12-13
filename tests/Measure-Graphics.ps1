# Run in each session on the same test PC after trying the same application.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('Console','Mstsc','MyRDP')][string]$Client,
    [Parameter(Mandatory)][string]$Application,
    [string]$AppVersion = 'Unknown',
    [string]$RenderingApi = 'Unknown',
    [ValidateSet('Windowed','Borderless','Fullscreen','Unknown')][string]$DisplayMode = 'Unknown',
    [Parameter(Mandatory)][ValidateSet('RemoteRefused','LaunchFailed','NoVideo','InputFailed','Working','Untested')][string]$Result,
    [string]$Observation = '',
    [string]$OutputFolder = (Get-Location).Path
)

$ErrorActionPreference = 'Stop'
$checks = @()
foreach ($arch in 'x86','x64') {
    $probe = Join-Path $PSScriptRoot "GraphicsCheck-$arch.exe"
    if (!(Test-Path -LiteralPath $probe -PathType Leaf)) { continue }
    $json = & $probe
    if ($LASTEXITCODE -ne 0) { throw "Graphics check for $arch failed with $LASTEXITCODE." }
    $check = $json | ConvertFrom-Json
    if (($check.Protocol -eq 'Console' -and $Client -ne 'Console') -or
        ($check.Protocol -eq 'RDP' -and $Client -eq 'Console')) {
        throw "The current session is $($check.Protocol). Check the Client label."
    }
    $checks += $check
}
if (!$checks.Count) { Write-Warning 'No graphics probes alongside the script. Recording inventory and observations only.' }
$remote = if ($checks.Count -and $checks[0].Protocol -in 'Console','RDP') {
    $checks[0].Protocol -eq 'RDP'
} else { [bool]($env:SESSIONNAME -like 'RDP-*') }
try {
    $controllers = Get-CimInstance -ClassName Win32_VideoController -Property Name,DriverVersion,CurrentHorizontalResolution,CurrentVerticalResolution |
        Select-Object Name,DriverVersion,CurrentHorizontalResolution,CurrentVerticalResolution
} catch [Microsoft.Management.Infrastructure.CimException] {
    Write-Warning 'Windows display inventory is unavailable. Preserving the session and graphics checks.'
    $controllers = @()
}
$sha = [Security.Cryptography.SHA256]::Create()
try {
    $computer = [BitConverter]::ToString($sha.ComputeHash([Text.Encoding]::UTF8.GetBytes([Environment]::MachineName))).Substring(0, 23)
} finally { $sha.Dispose() }
$sample = [ordered]@{
    Client = $Client
    ComputerTag = $computer
    RemoteSession = $remote
    SessionChecks = $checks
    WindowsBuild = [Environment]::OSVersion.Version.ToString()
    DisplayControllers = @($controllers)
    Application = $Application
    AppVersion = $AppVersion
    RenderingApi = $RenderingApi
    DisplayMode = $DisplayMode
    Result = $Result
    Observation = $Observation
    TimeUtc = [DateTime]::UtcNow.ToString('o')
}
$file = Join-Path $OutputFolder ("graphics-{0}-{1}.json" -f $Client, [DateTime]::UtcNow.ToString('yyyyMMdd-HHmmssfff'))
$sample | ConvertTo-Json -Depth 4 | Out-File -LiteralPath $file -Encoding utf8 -NoClobber
Get-Item -LiteralPath $file
