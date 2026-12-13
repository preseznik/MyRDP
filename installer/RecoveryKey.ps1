#requires -Version 7.6
using namespace System.Security.Cryptography

# Work with an independent, encrypted PKCS#8 key. Never open the daily signing key here.
function Open-MyRdpRecoveryKey([string]$Path, [char[]]$Password) {
    $bytes = [IO.File]::ReadAllBytes($Path)
    $rsa = [RSA]::Create()
    try {
        $read = 0
        $rsa.ImportEncryptedPkcs8PrivateKey($Password, $bytes, [ref]$read)
        if ($read -ne $bytes.Length -or $rsa.KeySize -ne 3072) { throw 'Unexpected recovery key format.' }
        return $rsa
    } catch {
        $rsa.Dispose()
        throw
    }
}

function New-MyRdpRecoveryKey([string]$Path, [char[]]$Password) {
    if ($Password.Length -lt 16) { throw 'Use at least 16 characters.' }
    $key = [RSA]::Create(3072)
    try {
        $options = [PbeParameters]::new([PbeEncryptionAlgorithm]::Aes256Cbc, [HashAlgorithmName]::SHA256, 600000)
        $encrypted = $key.ExportEncryptedPkcs8PrivateKey($Password, $options)
        $file = [IO.File]::Open($Path, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
        try {
            $file.Write($encrypted, 0, $encrypted.Length)
            $file.Flush($true)
        } finally { $file.Dispose() }

        # Verify the actual saved file using a fresh key instance before accepting its public half.
        $restored = Open-MyRdpRecoveryKey $Path $Password
        try {
            $challenge = [RandomNumberGenerator]::GetBytes(32)
            $sig = $restored.SignData($challenge, [HashAlgorithmName]::SHA256, [RSASignaturePadding]::Pss)
            if (!$key.VerifyData($challenge, $sig, [HashAlgorithmName]::SHA256, [RSASignaturePadding]::Pss)) {
                throw 'The recovery signature did not verify.'
            }
            return [Convert]::ToBase64String($key.ExportSubjectPublicKeyInfo())
        } finally { $restored.Dispose() }
    } finally { $key.Dispose() }
}

function Read-MyRdpRecoveryKey([string]$Path) {
    $secret = Read-Host 'Recovery key passphrase' -AsSecureString
    $chars = [char[]]::new($secret.Length)
    $plain = [Runtime.InteropServices.Marshal]::SecureStringToGlobalAllocUnicode($secret)
    try {
        [Runtime.InteropServices.Marshal]::Copy($plain, $chars, 0, $chars.Length)
        return Open-MyRdpRecoveryKey $Path $chars
    } finally {
        [Runtime.InteropServices.Marshal]::ZeroFreeGlobalAllocUnicode($plain)
        [Array]::Clear($chars)
        $secret.Dispose()
    }
}
