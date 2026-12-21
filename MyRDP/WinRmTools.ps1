# Interactive Windows PowerShell. No credentials or commands come from the RDP profile.
$ErrorActionPreference = 'Stop'
$target = $env:MYRDP_HOST
$action = $env:MYRDP_ACTION
$session = $null
try {
    if (!$target -or !$env:MYRDP_ADDRESS -or $action -notin 'PowerShell','Updates','Restart') {
        throw 'Missing WinRM target or action.'
    }
    $options = @{
        ComputerName = $target
        Authentication = 'Kerberos'
        ConfigurationName = 'Microsoft.PowerShell'
        SessionOption = New-PSSessionOption -OpenTimeout 12000 -MaximumRedirection 0 -ProxyAccessType NoProxyServer
    }
    if ($env:MYRDP_HTTPS -eq '1') {
        $options.UseSSL = $true
        $options.Authentication = 'Negotiate'
    }
    if ($env:MYRDP_PROMPT -eq '1') {
        $options.Credential = Get-Credential -Message ('Windows account for ' + $target)
        if (!$options.Credential) { throw 'Sign-in cancelled.' }
    }
    $session = New-PSSession @options
    $options.Clear()
    $computer = Invoke-Command -Session $session -ArgumentList $env:MYRDP_ADDRESS -ScriptBlock {
        param($address)
        if ($address -notin (Get-NetIPAddress -AddressFamily IPv4 -ErrorAction Stop).IPAddress) {
            throw 'The remote computer does not own the expected RDP address.'
        }
        $env:COMPUTERNAME
    }
    Write-Host ('Connected to {0} ({1}, {2})' -f $computer, $target, $env:MYRDP_ADDRESS)
    if ($action -eq 'PowerShell') {
        Write-Host 'Exit-PSSession returns to local PowerShell. Close the window to end the session.'
        Enter-PSSession -Session $session
        return
    }
    if ($action -eq 'Restart') {
        Write-Warning 'Restarting disconnects all users. Unsaved work may be lost.'
        if ((Read-Host ('Type ' + $target + ' to restart this computer')) -eq $target) {
            Invoke-Command -Session $session -ScriptBlock { Restart-Computer -ErrorAction Stop }
            Write-Host 'Restart requested.'
        } else { Write-Host 'Restart cancelled.' }
    } else {
        Write-Host 'Checking for recommended software updates. This can take several minutes.'
        # Keep the original CIM objects in this remote session through confirmation.
        $titles = @(Invoke-Command -Session $session -ScriptBlock {
            $ErrorActionPreference = 'Stop'
            $ns = 'root/Microsoft/Windows/WindowsUpdate'
            $classes = (Get-CimClass -Namespace $ns -ClassName 'MSFT_WUOperations*' -ErrorAction SilentlyContinue).CimClassName
            $criteria = @{ SearchCriteria = 'IsInstalled=0 AND IsHidden=0 AND AutoSelectOnWebSites=1 AND Type=''Software''' }
            if ('MSFT_WUOperations' -in $classes) {
                $global:wu = @{ Namespace = $ns; ClassName = 'MSFT_WUOperations' }
            } elseif ('MSFT_WUOperationsSession' -in $classes) {
                # Windows Server 2016 requires an instance and a separate download.
                $global:wu = @{ InputObject = New-CimInstance -Namespace $ns -ClassName MSFT_WUOperationsSession }
                $criteria.OnlineScan = $true
            } else { throw 'The Windows Update provider is unavailable on this computer.' }
            $scan = Invoke-CimMethod @wu -MethodName ScanForUpdates -Arguments $criteria
            if ($scan.ReturnValue -ne 0 -or $scan.HResult) { throw ('Windows Update scan failed. Code {0} {1}' -f $scan.ReturnValue, $scan.HResult) }
            $global:updates = $scan.Updates
            foreach ($update in $updates) {
                if (!$update.Title) { throw 'Cannot review an update without a title.' }
                $update.Title -replace '\p{C}', ' '
            }
        })
        if (!$titles.Count) {
            Write-Host 'No recommended software updates found.'
        } else {
            foreach ($title in $titles) { Write-Host ('  - ' + $title) }
            if ((Read-Host ('Type INSTALL to install the {0} listed updates on {1}' -f $titles.Count, $target)) -eq 'INSTALL') {
                Write-Host 'Installing updates. Keep this window open.'
                Invoke-Command -Session $session -ScriptBlock {
                    $ErrorActionPreference = 'Stop'
                    if (!$updates) { throw 'The scan expired. Check for updates again.' }
                    if ($wu.InputObject) {
                        $download = Invoke-CimMethod @wu -MethodName DownloadUpdates -Arguments @{ Updates = $updates }
                        if ($download.ReturnValue -ne 0 -or $download.HResult) { throw ('Download failed. Code {0} {1}' -f $download.ReturnValue, $download.HResult) }
                    }
                    $install = Invoke-CimMethod @wu -MethodName InstallUpdates -Arguments @{ Updates = $updates }
                    if ($install.ReturnValue -ne 0 -or $install.HResult) { throw ('Installation failed. Code {0} {1}' -f $install.ReturnValue, $install.HResult) }
                    if ($install.RebootRequired) { Write-Warning 'Windows requires a restart.' }
                }
                Write-Host 'Installation request completed. Check Windows Update again and restart separately if needed.'
            } else { Write-Host 'Installation cancelled.' }
        }
    }
} catch {
    Write-Host $_.Exception.Message -ForegroundColor Red
    [void](Read-Host 'Press Enter to close')
    exit 1
} finally {
    if ($session -and $action -ne 'PowerShell') { Remove-PSSession -Session $session -ErrorAction SilentlyContinue }
}
[void](Read-Host 'Press Enter to close')
