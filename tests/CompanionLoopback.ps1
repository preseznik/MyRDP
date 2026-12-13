# Windows PowerShell (Framework 4.8), run by ShareTests against the actual x64 companion.
# Only fixed local test data, loopback TLS and generated frames. No capture or desktop input.
param([string]$AssemblyPath, [string]$TemporaryFolder, [string]$ViewerPin, [string]$Video = 'no')
$ErrorActionPreference = 'Stop'
if ($PSVersionTable.PSEdition -ne 'Desktop' -or ![Environment]::Is64BitProcess) { throw 'Requires Windows PowerShell x64' }
$binary = [Reflection.Assembly]::LoadFile($AssemblyPath)
if ($binary.GetName().Version -ge [Version]'0.8.0') {
    $runner = $binary.GetType('MyRDP.PowerShellCommand', $true)
    $run = $runner.GetMethod('Run', [Reflection.BindingFlags]'NonPublic,Static')
    $sample = 'Write-Output (6 * 7); [Console]::Error.WriteLine("fixture"); exit 9'
    $result = $run.Invoke($null, @($sample, [Threading.CancellationToken]::None))
    $fields = [Reflection.BindingFlags]'NonPublic,Instance'
    if ($runner.GetField('ExitCode', $fields).GetValue($result) -ne 9 -or
        $runner.GetField('Output', $fields).GetValue($result).Trim() -ne '42' -or
        $runner.GetField('Error', $fields).GetValue($result).Trim() -ne 'fixture') {
        throw 'Packaged PowerShell output or exit code did not match.'
    }
}
$moduleType = $binary.GetType('MyRDP.CaptureModule', $true)
$module = [Activator]::CreateInstance($moduleType, $true)
if ($binary.GetType('MyRDP.CaptureFailure')) {
    # Exercise the native read ABI with a null capture handle. No desktop is opened.
    Add-Type -AssemblyName System.Drawing
    $synthetic = [Drawing.Bitmap]::new(4,4,[Drawing.Imaging.PixelFormat]::Format32bppRgb)
    try { $module.Copy($synthetic); throw 'Expected invalid native capture handle.' }
    catch {
        $cause = $_.Exception.GetBaseException()
        if ($cause.GetType().Name -ne 'CaptureFailure' -or $cause.HResult -ne -2147024809) { throw }
    }
    finally { $synthetic.Dispose() }
}
$module.Dispose()
if ($binary.GetType('MyRDP.VirtualDisplay')) {
    # Validate exactly what the remote single-file build would extract. No setup, device or mode changes.
    Add-Type -AssemblyName System.IO.Compression
    $zip = $binary.GetManifestResourceStream('VirtualDisplay.zip')
    $stage = New-Item -ItemType Directory -Path (Join-Path $TemporaryFolder ("driver-check-" + $binary.GetName().Version)) -Force
    try {
        $type = $binary.GetType('MyRDP.VirtualDisplay')
        $flags = [Reflection.BindingFlags]'NonPublic,Static'
        $type.GetMethod('Extract', $flags).Invoke($null, @($zip, $stage.FullName))
        if ((Get-ChildItem -LiteralPath $stage.FullName -File).Count -ne 3) { throw 'Unexpected installation package' }
        if ($type.GetMethod('Installed', $flags).Invoke($null, @()).ToString() -eq 'QueryFailed') { throw 'Cannot enumerate display adapters' }
    } finally { $zip.Dispose() }
}
$identity = $binary.GetType('MyRDP.ShareTrust',$true)
$cert = $identity::Identity($TemporaryFolder, $true)
$pin = $identity::Pin($cert)
if ($binary.GetName().Version -ge [Version]'0.9.0') {
    # Exercise the actual Framework pairing listener. The grant remains in memory.
    $pair = $binary.GetType('MyRDP.ConsolePairing', $true)
    $request = $pair.GetMethod('Create', [Reflection.BindingFlags]'NonPublic,Static').Invoke($null,
        @([Net.IPAddress]::Parse('192.168.1.25'), $cert))
    $invite = $pair.GetProperty('Code', [Reflection.BindingFlags]'NonPublic,Instance').GetValue($request)
    $pairListener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
    $pairListener.ExclusiveAddressUse = $true
    $pairListener.Start(2)
    $expiry = [Threading.CancellationTokenSource]::new(12000)
    try {
        $port = $pairListener.LocalEndpoint.Port
        [Console]::WriteLine("$port $invite")
        [Console]::Out.Flush()
        $grant = [Action[string]]{ param($proof) $script:paired = $proof }
        $level = [Enum]::Parse($binary.GetType('MyRDP.ShareAccess',$true), 'Control')
        $pair.GetMethod('Serve', [Reflection.BindingFlags]'NonPublic,Instance').Invoke($request,
            @($pairListener, $cert, $level, $grant, $expiry.Token))
        if ($script:paired -ne $ViewerPin) { throw 'Incorrect paired viewer' }
    } finally { $pairListener.Stop(); $expiry.Dispose() }
    $again = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, $port)
    $again.ExclusiveAddressUse = $true
    try { $again.Start(1) } finally { $again.Stop() }
}
$query = $binary.GetType('MyRDP.ConsoleHandoff',$true).GetMethod('Availability', [Reflection.BindingFlags]'NonPublic,Static', $null, [Type]::EmptyTypes, $null)
if ($query.Invoke($null, @()) -eq 'Unverified') { throw 'Windows session state could not be decoded.' }
$listener = [Activator]::CreateInstance($binary.GetType('MyRDP.DesktopHost',$true), $true)
$serve = $listener.GetType().GetMethod('Serve', [Reflection.BindingFlags]'NonPublic,Instance')
$parameters = $serve.GetParameters()
$access = $binary.GetType('MyRDP.ShareAccess',$true)
$script:visit = 0
$script:frames = 0
$script:moved = $false
$script:guided = $binary.GetName().Version -ge [Version]'0.6.0'
$script:requested = $false
if ($Video -eq 'yes') {
    Add-Type -AssemblyName System.Drawing
    $script:media = [Activator]::CreateInstance($binary.GetType('MyRDP.HostMedia', $true), $true)
    $script:picture = [Drawing.Bitmap]::new(1280,720,[Drawing.Imaging.PixelFormat]::Format32bppRgb)
    $script:header = $listener.GetType().GetProperty('Media', [Reflection.BindingFlags]'NonPublic,Instance')
}
$stop = [Threading.CancellationTokenSource]::new(15000)
try {
    $ready = [Action[Net.IPEndPoint]]{
        param($address)
        [Console]::WriteLine("$($address.Port) $pin")
        [Console]::Out.Flush()
    }
    $open = [Management.Automation.LanguagePrimitives]::ConvertTo([scriptblock]{
        param($peer)
        $script:visit++
        return [Enum]::Parse($access, @('RdpControl','Switching','Inactive','Locked','View','Control')[$script:visit-1])
    }, $parameters[4].ParameterType)
    $frame = [Func[byte[]]]{
        $script:frames++
        if ($script:visit -eq 1 -and $script:frames -eq 2) {
            if ($script:guided -and !$script:requested) { throw 'Expected confirmation request before move.' }
            return $null
        }
        if ($script:visit -eq 6) {
            $surface = [Drawing.Graphics]::FromImage($script:picture)
            try { $surface.Clear([Drawing.Color]::Teal) } finally { $surface.Dispose() }
            $pictureBytes = $script:media.Encode($script:picture, $true)
            if (!$pictureBytes) { throw 'Packaged hardware encoder unavailable' }
            $script:header.SetValue($listener, $script:media.Header([byte[]]::new(15360), $false, $false))
            return ,$pictureBytes
        }
        return ,([byte[]](42,17,93))
    }
    $inputSink = [Management.Automation.LanguagePrimitives]::ConvertTo([scriptblock]{
        param($packet)
        if (!$script:guided -or $script:requested -or $script:visit -ne 1 -or $packet.Kind.ToString() -ne 'RequestConsole') {
            throw 'Unexpected input'
        }
        $script:requested = $true
    }, $parameters[6].ParameterType)
    $end = [Action[bool]]{
        param($moving)
        if ($moving) { $script:moved = $true }
        if ($script:visit -eq 6 -or ($script:visit -eq 5 -and $Video -ne 'yes')) { $stop.Cancel() }
    }
    $serve.Invoke($listener, [object[]]@([Net.IPAddress]::Loopback,$cert,$ViewerPin,$ready,$open,$frame,$inputSink,$end,$stop.Token))
    if (!$script:moved -or $script:visit -lt 5) { throw 'The packaged listener stopped during the move.' }
}
finally {
    if ($Video -eq 'yes') { $script:media.Dispose(); $script:picture.Dispose() }
    $stop.Dispose()
    $cert.Dispose()
}
