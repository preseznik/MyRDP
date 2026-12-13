# Embedded in MyRDP. Only the matching bundled Companion is transferred.
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$WarningPreference = 'SilentlyContinue'
$stage = 'local'
$session = $null
$directory = $null
try {
    $request = [Console]::ReadLine() | ConvertFrom-Json
    $options = @{
        ComputerName = $request.Server
        Authentication = 'Kerberos'
        ConfigurationName = 'Microsoft.PowerShell'
        SessionOption = New-PSSessionOption -OpenTimeout 12000 -OperationTimeout 60000 -MaximumRedirection 0 -ProxyAccessType NoProxyServer
    }
    if ($request.Https) {
        $options.UseSSL = $true
        $options.Authentication = 'Negotiate'
    }
    if ($request.User) {
        $options.Credential = [pscredential]::new($request.User, (ConvertTo-SecureString $request.Secret))
    }
    $stage = 'connect'
    $session = New-PSSession @options
    $stage = 'owner'
    $id = [guid]::NewGuid().ToString('N')
    $directory = Invoke-Command -Session $session -ArgumentList $id,$request.Address -ScriptBlock {
        param($id,$address)
        $ErrorActionPreference = 'Stop'
        $account = [Security.Principal.WindowsIdentity]::GetCurrent()
        $caller = $PSSenderInfo.UserInfo.Identity.Name
        $console = (Get-CimInstance Win32_ComputerSystem -Property UserName).UserName
        foreach ($name in $caller,$console) {
            if (!$name -or [Security.Principal.NTAccount]::new($name).Translate([Security.Principal.SecurityIdentifier]) -ne $account.User) {
                throw 'owner'
            }
        }
        $interfaces = [Net.NetworkInformation.NetworkInterface]::GetAllNetworkInterfaces()
        $local = $interfaces | Where-Object OperationalStatus -EQ Up | ForEach-Object { $_.GetIPProperties().UnicastAddresses.Address.IPAddressToString }
        if ($address -notin $local) { throw 'address' }
        $root = [Environment]::GetFolderPath('LocalApplicationData')
        if (!$root -or [IO.DriveInfo]::new([IO.Path]::GetPathRoot($root)).DriveType -ne 'Fixed') { throw 'folder' }
        $folder = [IO.Directory]::CreateDirectory((Join-Path $root 'MyRDP'))
        if ($folder.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'folder' }
        (New-Item -ItemType Directory -Path (Join-Path $folder.FullName ('Setup-' + $id))).FullName
    }
    $stage = 'copy'
    Copy-Item -ToSession $session -LiteralPath $request.Package -Destination $directory
    $stage = 'task'
    $reply = Invoke-Command -Session $session -ArgumentList $id,$request.Hash,$request.Address,$request.Viewer,$request.Mode,$request.Expected -ScriptBlock {
        param($id,$hash,$address,$viewer,$mode,$expected)
        $ErrorActionPreference = 'Stop'
        $directory = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) ('MyRDP\Setup-' + $id)
        $exe = Join-Path $directory 'MyRDP.Companion.exe'
        $result = Join-Path $directory 'result'
        if ((Get-FileHash -LiteralPath $exe -Algorithm SHA256).Hash -cne $hash) { return 'copy' }
        # TASK_LOGON_INTERACTIVE_TOKEN, limited, no triggers, no stored password.
        $sid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
        $scheduler = New-Object -ComObject Schedule.Service
        $scheduler.Connect()
        $root = $scheduler.GetFolder('\')
        $task = $scheduler.NewTask(0)
        $task.RegistrationInfo.Description = 'Install or update MyRDP Companion for the signed-in console owner.'
        $task.Principal.UserId = $sid
        $task.Principal.LogonType = 3
        $task.Principal.RunLevel = 0
        $task.Settings.DisallowStartIfOnBatteries = $false
        $task.Settings.StopIfGoingOnBatteries = $false
        # The setup timeout below must not terminate the installed GUI later.
        $task.Settings.ExecutionTimeLimit = 'PT0S'
        $action = $task.Actions.Create(0)
        $action.Path = $exe
        $action.WorkingDirectory = $directory
        $action.Arguments = '--setup-console',$id,$address,$viewer,$mode,$expected,$sid -join ' '
        $name = 'MyRDP-Console-' + $id
        $registered = $root.RegisterTaskDefinition($name,$task,2,$sid,$null,3)
        try {
            $null = $registered.Run($null)
            for ($i = 0; $i -lt 140; $i++) {
                Start-Sleep -Milliseconds 250
                if ([IO.File]::Exists($result)) { return [IO.File]::ReadAllText($result) }
            }
            return 'timeout'
        } finally { $root.DeleteTask($name,0) }
    }
    [Console]::WriteLine([string]$reply)
} catch {
    [Console]::WriteLine($stage)
} finally {
    if ($session) {
        if ($directory) {
            Invoke-Command -Session $session -ArgumentList $id -ErrorAction SilentlyContinue -ScriptBlock {
                param($id)
                $dir = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) ('MyRDP\Setup-' + $id)
                # On a rejected request the staging process may still be exiting.
                for ($i = 0; $i -lt 10; $i++) {
                    try {
                        foreach ($file in 'result','result.tmp','MyRDP.Companion.exe') {
                            [IO.File]::Delete((Join-Path $dir $file))
                        }
                        [IO.Directory]::Delete($dir)
                        break
                    } catch [IO.IOException] { Start-Sleep -Milliseconds 150 }
                }
            }
        }
        Remove-PSSession -Session $session -ErrorAction SilentlyContinue
    }
}
