using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace MyRDP;

internal enum SavedSignIn { None, Hello, Pin, Unknown }

// Windows protects the file for the current user. Hello is an app-level consent
// check. In PIN mode the derived entropy is also required by DPAPI.
internal sealed class Vault(string folder)
{
    private readonly string file = Path.Combine(folder, "credentials.dat");
    private readonly string delayFile = Path.Combine(folder, "retry.json");
    private sealed record Envelope(byte[] Salt, byte[] Payload, string[]? Accounts = null);
    private sealed record Retry(int Failures, DateTimeOffset Until);
    public bool Exists => File.Exists(file);
    private Envelope Read() => JsonSerializer.Deserialize<Envelope>(File.ReadAllBytes(file)) ?? throw new InvalidDataException();
    public bool UsesPin => Exists && Read().Salt.Length != 0;

    // A profile hash only controls which sign-in to offer. Access still verifies the
    // user and exact destination. Older vaults have no index until the next write.
    public bool MayContain(Server server) => SignInFor(server) != SavedSignIn.None;

    public SavedSignIn SignInFor(Server server)
    {
        if (!Exists) return SavedSignIn.None;
        try
        {
            var envelope = Read();
            if (envelope.Accounts == null || envelope.Salt == null || envelope.Payload == null) return SavedSignIn.Unknown;
            if (!envelope.Accounts.Contains(Key(server))) return SavedSignIn.None;
            return envelope.Salt.Length == 0 ? SavedSignIn.Hello : SavedSignIn.Pin;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            return SavedSignIn.Unknown;
        }
    }

    private static byte[] Entropy(string? pin, byte[] salt)
    {
        if (salt.Length == 0 && pin == null) return "MyRDP.Hello.v1"u8.ToArray();
        if (salt.Length != 32 || pin == null || pin.Length is < 8 or > 32 || !pin.All(char.IsAsciiDigit))
            throw new FormatException("Use an app PIN of 8 to 32 digits.");
        return Rfc2898DeriveBytes.Pbkdf2(pin, salt, 600_000, HashAlgorithmName.SHA256, 32);
    }

    private void Save(Dictionary<string,string> entries, byte[] salt, byte[] entropy)
    {
        byte[] raw = JsonSerializer.SerializeToUtf8Bytes(entries);
        try
        {
            var protectedData = ProtectedData.Protect(raw, entropy, DataProtectionScope.CurrentUser);
            Atomic.Write(file, JsonSerializer.SerializeToUtf8Bytes(new Envelope(salt, protectedData, entries.Keys.ToArray())));
        }
        finally { CryptographicOperations.ZeroMemory(raw); }
    }

    public void Create(string? pin, Server? server = null, string? password = null)
    {
        if (Exists) throw new InvalidOperationException("The vault already exists.");
        if ((server == null) != (password == null)) throw new ArgumentException("Supply both the profile and credential.");
        var entries = new Dictionary<string, string>();
        if (server != null) entries.Add(Key(server), password!);
        byte[] salt = pin == null ? [] : RandomNumberGenerator.GetBytes(32);
        var entropy = Entropy(pin, salt);
        try { Save(entries, salt, entropy); }
        finally { CryptographicOperations.ZeroMemory(entropy); }
    }

    private static string Key(Server s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s.Identity)));

    public string? Access(Server server, bool helloVerified, string? pin, bool write = false, string? value = null, Server? previous = null) =>
        Open(helloVerified, pin, (entries, salt, entropy) =>
        {
            string key = Key(server);
            if (!write) return entries.GetValueOrDefault(key);
            if (previous != null && previous.Id == server.Id) entries.Remove(Key(previous));
            if (value == null) entries.Remove(key);
            else entries[key] = value;
            Save(entries, salt, entropy);
            return null;
        });

    public void SwitchToHello(string pin, bool helloVerified)
    {
        if (!helloVerified || !UsesPin) throw new UnauthorizedAccessException("Verification required.");
        Open(false, pin, (entries, _, _) =>
        {
            Save(entries, [], Entropy(null, []));
            return null;
        });
    }

    private string? Open(bool helloVerified, string? pin, Func<Dictionary<string,string>,byte[],byte[],string?> action)
    {
        var envelope = Read();
        if (envelope.Salt.Length == 0 && !helloVerified) throw new UnauthorizedAccessException("Unlock cancelled.");
        var retry = File.Exists(delayFile) ? JsonSerializer.Deserialize<Retry>(File.ReadAllBytes(delayFile))! : new Retry(0, DateTimeOffset.MinValue);
        if (retry.Until > DateTimeOffset.UtcNow) throw new InvalidOperationException("Too many attempts. Wait before trying again.");
        byte[] entropy = Entropy(pin, envelope.Salt);
        try
        {
            byte[] raw;
            try { raw = ProtectedData.Unprotect(envelope.Payload, entropy, DataProtectionScope.CurrentUser); }
            catch (CryptographicException)
            {
                int count = Math.Min(12, retry.Failures + 1);
                var next = DateTimeOffset.UtcNow.AddSeconds(count < 3 ? 0 : Math.Pow(2, count - 2));
                Atomic.Write(delayFile, JsonSerializer.SerializeToUtf8Bytes(new Retry(count, next)));
                throw new UnauthorizedAccessException("Could not unlock the vault. Check the PIN or Windows account.");
            }
            try
            {
                File.Delete(delayFile);
                var entries = JsonSerializer.Deserialize<Dictionary<string,string>>(raw) ?? throw new InvalidDataException();
                return action(entries, envelope.Salt, entropy);
            }
            finally { CryptographicOperations.ZeroMemory(raw); }
        }
        finally { CryptographicOperations.ZeroMemory(entropy); }
    }

    public void Reset()
    {
        File.Delete(file);
        File.Delete(delayFile);
    }
}
