# No real sessions, credentials, update providers or restarts.
function Open-Fixture {
    param($ComputerName, $Authentication, $ConfigurationName, $SessionOption, [switch]$UseSSL, $Credential)
    if ($ConfigurationName -ne 'Microsoft.PowerShell' -or $SessionOption.MaximumConnectionRedirectionCount -ne 0) { throw 'options' }
    if ($UseSSL) {
        if ($Authentication -ne 'Negotiate' -or $ComputerName -ne '192.168.1.25' -or $Credential -ne 'test') { throw 'https' }
    } elseif ($Authentication -ne 'Kerberos' -or $ComputerName -ne 'office.invalid' -or $Credential) { throw 'kerberos' }
    'fixture'
}
function Prompt-Fixture { param($Message) if ($env:CASE -ne 'cancel') { 'test' } }
function Invoke-Fixture {
    param($Session, [object[]]$ArgumentList, $ScriptBlock)
    if ($Session -ne 'fixture') { throw 'session' }
    & $ScriptBlock @ArgumentList
}
function Get-FixtureAddress {
    param($AddressFamily, $ErrorAction)
    if ($env:CASE -eq 'mismatch') { return @{IPAddress = '192.168.1.26'} }
    @{IPAddress = '192.168.1.25'}
}
function Enter-Fixture { param($Session) if ($Session -eq 'fixture') { [Console]::WriteLine('#enter') } }
function Close-Fixture { param($Session, $ErrorAction) [Console]::WriteLine('#close') }
function Restart-Fixture { param($ErrorAction) [Console]::WriteLine('#restart') }
function Read-Fixture {
    param($Prompt)
    if ($Prompt -like 'Type INSTALL*') {
        [Console]::WriteLine('#review')
        if ($env:CASE -ne 'decline') { 'INSTALL' }
    } elseif ($Prompt -eq 'Type office.invalid to restart this computer') {
        [Console]::WriteLine('#confirm')
        if ($env:CASE -eq 'restart') { 'office.invalid' } else { 'another.invalid' }
    }
}
function Get-FixtureClass {
    param($Namespace, $ClassName, $ErrorAction)
    if ($Namespace -ne 'root/Microsoft/Windows/WindowsUpdate') { throw 'namespace' }
    if ($env:CASE -in '2016','download') { return @{CimClassName = 'MSFT_WUOperationsSession'} }
    @{CimClassName = 'MSFT_WUOperations'}
}
function New-FixtureInstance { param($Namespace, $ClassName) $ClassName }
function Invoke-FixtureMethod {
    param($InputObject, $Namespace, $ClassName, $MethodName, $Arguments)
    $legacy = $env:CASE -in '2016','download'
    if ($legacy -and $InputObject -ne 'MSFT_WUOperationsSession' -or !$legacy -and $ClassName -ne 'MSFT_WUOperations') { throw 'provider' }
    [Console]::WriteLine('#' + $MethodName)
    if ($MethodName -eq 'ScanForUpdates') {
        if ($legacy -ne [bool]$Arguments.OnlineScan -or $Arguments.SearchCriteria -notlike '*IsInstalled=0*AutoSelectOnWebSites=1*') { throw 'criteria' }
        if ($env:CASE -eq 'none') { return @{ReturnValue = 0; Updates = @()} }
        $global:listed = @(@{Title = 'Fixture KB1'}, @{Title = 'Fixture KB2'})
        return @{ReturnValue = 0; Updates = $listed}
    }
    if (![object]::ReferenceEquals($Arguments.Updates, $listed)) { throw 'changed updates' }
    if ($env:CASE -eq 'download') { return @{ReturnValue = 0; HResult = -1} }
    @{ReturnValue = 0; RebootRequired = $true}
}
