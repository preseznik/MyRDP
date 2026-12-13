# Compare the same application, settings and host across the three session types.
[CmdletBinding()]
param([Parameter(Mandatory)][string[]]$Path)

$ErrorActionPreference = 'Stop'
$samples = @{}
foreach ($file in $Path) {
    $sample = Get-Content -Raw -LiteralPath $file | ConvertFrom-Json
    if ($sample.Client -notin 'Console','Mstsc','MyRDP' -or $samples.ContainsKey($sample.Client)) {
        throw 'Supply one Console, one Mstsc and one MyRDP sample.'
    }
    if ($sample.RemoteSession -ne ($sample.Client -ne 'Console')) { throw "Session label mismatch in $file." }
    if ($sample.Result -eq 'Untested') { throw 'A probe by itself is not a launch result.' }
    $samples[$sample.Client] = $sample
}
if ($samples.Count -ne 3) { throw 'Three session samples are required.' }
$local = $samples.Console
$windows = $samples.Mstsc
$embedded = $samples.MyRDP
foreach ($field in 'ComputerTag','WindowsBuild','Application','AppVersion','RenderingApi','DisplayMode') {
    if (!$local.$field -or $local.$field -ne $windows.$field -or $local.$field -ne $embedded.$field) {
        throw "Missing or inconsistent $field. Repeat with matching settings."
    }
    if ($local.$field -eq 'Unknown') { Write-Warning "$field was not recorded." }
}
if ($local.Result -ne 'Working') {
    'Reproduce a working local launch before attributing the result to RDP.'
} elseif ($windows.Result -ne $embedded.Result) {
    'The clients differ. Compare session settings, resolution and resource redirection before attributing a cause.'
} elseif ($windows.Result -eq 'RemoteRefused') {
    'Both RDP clients report a remote-session refusal. Check the exact message and graphics results. A session restriction is possible.'
} elseif ($windows.Result -eq 'Working') {
    'All three launches worked in this configuration.'
} else {
    "Both RDP clients reported $($windows.Result). Investigate the shared host session and application settings."
}
foreach ($sample in $local,$windows,$embedded) {
    "$($sample.Client) · $($sample.Result) · $($sample.Observation)"
    foreach ($check in $sample.SessionChecks) {
        "  $($check.ProcessBits)-bit · $($check.Protocol) · Remote metric $($check.RemoteMetric) · D3D9 caps $($check.D3D9Caps.Result) · D3D11 hardware $($check.D3D11Hardware.Result) · WARP $($check.D3D11Software.Result) · Output $($check.DefaultOutput) · DXGI $($check.LegacyModes.Result) ($($check.LegacyModes.Count) modes) · DXGI 1.2 $($check.Modes1.Result) ($($check.Modes1.Count) modes)"
    }
}
