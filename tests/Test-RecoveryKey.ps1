#requires -Version 7.6
using namespace System.Security.Cryptography

# Uses a disposable key and a random test password. No interactive or real signing keys.
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot\..\installer\RecoveryKey.ps1"
$file = Join-Path ([IO.Path]::GetTempPath()) ("MyRDP-test-{0}.p8" -f [Guid]::NewGuid())
$chars = ([Guid]::NewGuid().ToString('N') + 'čŽ').ToCharArray()
function Read-Host([string]$Prompt, [switch]$AsSecureString) {
    if (!$AsSecureString) { throw 'Expected a masked password prompt.' }
    $result = [Security.SecureString]::new()
    foreach ($c in $chars) { $result.AppendChar($c) }
    return $result
}
function Assert-Rejected([scriptblock]$Action) {
    try { & $Action } catch { return }
    throw 'Unsafe recovery input was accepted.'
}
try {
    Assert-Rejected { New-MyRdpRecoveryKey $file $chars[0..8] }
    $pin = New-MyRdpRecoveryKey $file $chars
    $before = (Get-FileHash -LiteralPath $file).Hash
    Assert-Rejected { New-MyRdpRecoveryKey $file $chars }
    if ($before -cne (Get-FileHash -LiteralPath $file).Hash) { throw 'Replaced existing backup.' }
    Assert-Rejected { Open-MyRdpRecoveryKey $file $chars[1..20] }

    $restored = Read-MyRdpRecoveryKey $file
    $verifier = [RSA]::Create()
    try {
        $length = 0
        $verifier.ImportSubjectPublicKeyInfo([Convert]::FromBase64String($pin),[ref]$length)
        $message = [RandomNumberGenerator]::GetBytes(32)
        $sig = $restored.SignData($message,[HashAlgorithmName]::SHA256,[RSASignaturePadding]::Pss)
        if (!$verifier.VerifyData($message,$sig,[HashAlgorithmName]::SHA256,[RSASignaturePadding]::Pss)) {
            throw 'The restored key cannot authorize an update.'
        }
    } finally { $verifier.Dispose(); $restored.Dispose() }
    [IO.File]::AppendAllText($file,'x')
    Assert-Rejected { Open-MyRdpRecoveryKey $file $chars }
    [IO.File]::WriteAllBytes($file,([IO.File]::ReadAllBytes($file))[0..100])
    Assert-Rejected { Open-MyRdpRecoveryKey $file $chars }
    'PASS encrypted recovery, signature, overwrite protection, password and malformed file checks'
} finally {
    [Array]::Clear($chars)
    [IO.File]::Delete($file)
}
