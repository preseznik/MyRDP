#requires -Version 7.6
using namespace System.Windows.Forms

# Run locally from a trusted checkout. Only the public key is added to the viewer.
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot\RecoveryKey.ps1"
Add-Type -AssemblyName System.Windows.Forms
[Application]::EnableVisualStyles()
$window = [Form]::new()
$window.Text = 'MyRDP · Create offline recovery key'
$window.StartPosition = 'CenterScreen'
$window.FormBorderStyle = 'FixedDialog'
$window.MaximizeBox = $false
$window.AutoScaleMode = 'Dpi'
$window.Font = [Drawing.Font]::new('Segoe UI',10)
$window.ClientSize = [Drawing.Size]::new(514,340)
function Add-PromptText([string]$Text, [int]$Top, [int]$Height) {
    $label = [Label]::new()
    $label.Text = $Text
    $label.SetBounds(18,$Top,478,$Height)
    $window.Controls.Add($label)
}
Add-PromptText 'Choose a unique passphrase of at least 16 characters. Save it separately from the encrypted key. Anyone with both can authorize MyRDP updates.' 16 72
Add-PromptText 'Passphrase' 90 24
Add-PromptText 'Confirm passphrase' 151 24
$first = [TextBox]::new()
$again = [TextBox]::new()
$first.SetBounds(18,115,478,30)
$again.SetBounds(18,176,478,30)
$first.UseSystemPasswordChar = $again.UseSystemPasswordChar = $true
$save = [Button]::new()
$save.Text = 'Choose location…'
$save.SetBounds(218,282,172,40)
$cancel = [Button]::new()
$cancel.Text = 'Cancel'
$cancel.SetBounds(396,282,100,40)
$cancel.DialogResult = 'Cancel'
$window.Controls.AddRange(@($first,$again,$save,$cancel))
$window.AcceptButton = $save
$window.CancelButton = $cancel
Add-PromptText 'Use a removable drive or a secure location that survives loss of this PC. Only the public key goes into MyRDP.' 218 58
$save.Add_Click({
    if ($first.Text.Trim().Length -lt 16 -or ![string]::Equals($first.Text,$again.Text,[StringComparison]::Ordinal)) {
        [void][MessageBox]::Show($window,'Enter the same passphrase twice, with at least 16 characters.','Check passphrase')
        return
    }
    $picker = [SaveFileDialog]::new()
    $picker.Title = 'Save encrypted recovery key outside the MyRDP repository'
    $picker.Filter = 'Encrypted PKCS#8 key (*.p8)|*.p8'
    $picker.FileName = 'MyRDP-Recovery-' + (Get-Date -Format yyyyMMdd) + '.p8'
    $picker.RestoreDirectory = $true
    $picker.AddToRecent = $false
    try {
        if ($picker.ShowDialog($window) -ne 'OK') { return }
        $dest = [IO.Path]::GetFullPath($picker.FileName)
        if ($dest.StartsWith((Split-Path $PSScriptRoot -Parent) + '\',[StringComparison]::OrdinalIgnoreCase) -or
            [IO.Path]::GetExtension($dest) -ne '.p8' -or [IO.File]::Exists($dest)) {
            [void][MessageBox]::Show($window,'Choose a new .p8 file outside this checkout. Existing files are never replaced.')
            return
        }
        $save.Enabled = $false
        $window.UseWaitCursor = $true
        $password = $first.Text.ToCharArray()
        try {
            $pin = New-MyRdpRecoveryKey $dest $password
            $pins = Join-Path $PSScriptRoot 'release-keys.txt'
            $existing = [IO.File]::ReadAllText($pins).TrimEnd()
            [IO.File]::WriteAllText($pins,"$existing`n$pin`n",[Text.Encoding]::ASCII)
        } finally { [Array]::Clear($password) }
        $window.DialogResult = 'OK'
    } catch {
        [void][MessageBox]::Show($window,'Could not save, verify or enroll the key. Check write access and try a new file.','Recovery setup incomplete')
    } finally {
        $window.UseWaitCursor = $false
        $save.Enabled = $true
        $picker.Dispose()
    }
})
try {
    if ($window.ShowDialog() -eq 'OK') { 'Encrypted key saved, reopened and verified. Public key enrolled.' }
    else { 'Recovery setup canceled.' }
} finally {
    $first.Clear()
    $again.Clear()
    $window.Dispose()
}
