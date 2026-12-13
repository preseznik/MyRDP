# Replaces the WSMan boundary and task service in the embedded script.
# Use the actual Windows PowerShell argument binder, DPAPI, copy and hash.
function Open-Fixture {
    param($ComputerName, $Authentication, $ConfigurationName, $SessionOption, [switch]$UseSSL, $Credential)
    if ($SessionOption.MaximumConnectionRedirectionCount -ne 0 -or $ConfigurationName -ne 'Microsoft.PowerShell') { throw 'options' }
    if ($UseSSL) {
        if ($Authentication -ne 'Negotiate' -or $ComputerName -ne '192.168.1.25' -or
            $Credential.GetNetworkCredential().Password -cne 'Fixture + $ !') { throw 'https' }
    } elseif ($Authentication -ne 'Kerberos' -or $ComputerName -ne 'office.invalid' -or $Credential) { throw 'kerberos' }
    'fixture'
}
function Invoke-Fixture {
    param($Session, [object[]]$ArgumentList, $ScriptBlock, $ErrorAction)
    if ($Session -ne 'fixture') { throw 'session' }
    $PSSenderInfo = @{ UserInfo = @{ Identity = @{Name = [Security.Principal.WindowsIdentity]::GetCurrent().Name} } }
    & $ScriptBlock @ArgumentList
}
function Copy-Fixture {
    param($ToSession,$LiteralPath,$Destination)
    if ($ToSession -ne 'fixture') { throw 'session' }
    [IO.File]::Copy($LiteralPath,(Join-Path $Destination 'MyRDP.Companion.exe'))
}
function Close-Fixture { param($Session,$ErrorAction) }
function Get-FixtureOwner {
    $name = [Security.Principal.WindowsIdentity]::GetCurrent().Name
    if ($env:CASE -eq 'owner') { $name = '' }
    @{UserName = $name}
}
function New-FixtureTask {
    $scheduler = [pscustomobject]@{}
    $scheduler | Add-Member ScriptMethod Connect {}
    $scheduler | Add-Member ScriptMethod GetFolder { $this }
    $scheduler | Add-Member ScriptMethod NewTask {
        $actions = [pscustomobject]@{}
        $actions | Add-Member ScriptMethod Create { $script:fixtureAction = @{}; $script:fixtureAction }
        @{RegistrationInfo = @{}; Principal = @{}; Settings = @{}; Actions = $actions}
    }
    $scheduler | Add-Member ScriptMethod RegisterTaskDefinition {
        param($name,$task,$flags,$sid,$password,$logon)
        $action = $script:fixtureAction
        if ($name -ne ('MyRDP-Console-' + $id) -or $flags -ne 2 -or $password -or $logon -ne 3 -or
            $sid -ne [Security.Principal.WindowsIdentity]::GetCurrent().User.Value -or
            $task.Principal.RunLevel -ne 0 -or $task.Principal.LogonType -ne 3 -or $task.Principal.UserId -ne $sid -or
            $action.Path -ne $exe -or $action.Arguments -cne ('--setup-console ' + $id + ' 192.168.1.25 ' + ('A' * 64) + ' view - ' + $sid)) { throw 'task' }
        $this
    }
    $scheduler | Add-Member ScriptMethod Run {
        [IO.File]::WriteAllText($result,('paired|192.168.1.25|' + ('B' * 64) + '|view'))
    }
    $scheduler | Add-Member ScriptMethod DeleteTask { [Console]::WriteLine('unregistered') }
    $scheduler
}
