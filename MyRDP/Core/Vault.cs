using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace MyRDP;

internal enum SavedSignIn { None, Hello, Pin, Unknown }

// Only this projection leaves the vault when browsing. Source identifies an
// existing profile password that can be promoted on an explicit assignment.
internal sealed record VaultChoice(Guid Id, string Name, string User, Server? Source, string[] Connections, bool Assigned = false)
{
    public bool Matches(string query) => query.Split(' ', StringSplitOptions.RemoveEmptyEntries)
        .All(word => Name.Contains(word, StringComparison.OrdinalIgnoreCase) ||
            User.Contains(word, StringComparison.OrdinalIgnoreCase) ||
            Connections.Any(value => value.Contains(word, StringComparison.OrdinalIgnoreCase)));
}

// Windows protects the file for the current user. Hello is an app-level consent
// check. In PIN mode the derived entropy is also required by DPAPI.
internal sealed class Vault(string folder)
{
    private readonly string file = Path.Combine(folder, "credentials.dat");
    private readonly string delayFile = Path.Combine(folder, "retry.json");
    private sealed record Envelope(byte[] Salt, byte[] Payload, string[]? Accounts = null, int Version = 1);
    private sealed record Entry(string Name, string User, string Password, HashSet<string> Targets);
    private sealed record Data(Dictionary<string,string> Personal, Dictionary<Guid,Entry> Shared)
    {
        internal Entry? Linked(string key) => Shared.Values.FirstOrDefault(e => e.Targets.Contains(key));
        internal void Unlink(string key)
        {
            Personal.Remove(key);
            Linked(key)?.Targets.Remove(key);
        }
    }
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

    private void Save(Data entries, byte[] salt, byte[] entropy)
    {
        // Keep the original payload until the first reusable credential. The
        // outer index still contains only hashes of exact profile identities.
        bool shared = entries.Shared.Count != 0;
        byte[] raw = shared ? JsonSerializer.SerializeToUtf8Bytes(entries) : JsonSerializer.SerializeToUtf8Bytes(entries.Personal);
        try
        {
            var protectedData = ProtectedData.Protect(raw, entropy, DataProtectionScope.CurrentUser);
            var hashes = entries.Personal.Keys.Concat(entries.Shared.Values.SelectMany(e => e.Targets)).ToArray();
            Atomic.Write(file, JsonSerializer.SerializeToUtf8Bytes(new Envelope(salt, protectedData, hashes, shared ? 2 : 1)));
        }
        finally { CryptographicOperations.ZeroMemory(raw); }
    }

    public void Create(string? pin, Server? server = null, string? password = null, VaultChoice? initial = null)
    {
        if (Exists) throw new InvalidOperationException("The vault already exists.");
        var entries = new Data([], []);
        if (initial != null)
        {
            if (server != null || initial.Id == Guid.Empty || initial.Source != null || string.IsNullOrEmpty(password) ||
                string.IsNullOrWhiteSpace(initial.Name) || string.IsNullOrWhiteSpace(initial.User))
                throw new ArgumentException("Supply a named credential.");
            entries.Shared.Add(initial.Id, new(initial.Name, initial.User, password, []));
        }
        else
        {
            if ((server == null) != (password == null)) throw new ArgumentException("Supply both the profile and credential.");
            if (server != null) entries.Personal.Add(Key(server), password!);
        }
        byte[] salt = pin == null ? [] : RandomNumberGenerator.GetBytes(32);
        var entropy = Entropy(pin, salt);
        try { Save(entries, salt, entropy); }
        finally { CryptographicOperations.ZeroMemory(entropy); }
    }

    private static string Key(Server s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s.Identity)));

    public string? Access(Server server, bool helloVerified, string? pin, bool write = false, string? value = null, Server? previous = null) =>
        Open<string?>(helloVerified, pin, (entries, salt, entropy) =>
        {
            string key = Key(server);
            if (!write)
            {
                if (entries.Personal.TryGetValue(key, out string? password)) return password;
                var match = entries.Linked(key);
                return CanAssign(server) && match?.User == server.User ? match.Password : null;
            }
            if (previous != null && previous.Id == server.Id) entries.Unlink(Key(previous));
            entries.Unlink(key);
            if (value != null) entries.Personal[key] = value;
            Save(entries, salt, entropy);
            return null;
        });

    private static bool CanAssign(Server s) => s.Protocol is Protocol.RDP or Protocol.SSH &&
        s.KeyPath.Length == 0 && !string.IsNullOrWhiteSpace(s.User);

    public VaultChoice[] Browse(bool helloVerified, string? pin, IReadOnlyList<Server> profiles, Server? target = null) =>
        Open(helloVerified, pin, (data, _, _) =>
        {
            var byKey = profiles.Where(CanAssign).ToDictionary(Key);
            static string Describe(Server s) => s.Name == s.Host ? s.Address : $"{s.Name} · {s.Address}";
            var named = data.Shared.Select(pair => new VaultChoice(pair.Key, pair.Value.Name, pair.Value.User, null,
                pair.Value.Targets.Where(byKey.ContainsKey).Select(k => Describe(byKey[k])).Order().ToArray(),
                target != null && pair.Value.Targets.Contains(Key(target))));
            var personal = byKey.Where(p => data.Personal.ContainsKey(p.Key)).Select(p =>
                new VaultChoice(Guid.Empty, p.Value.Name, p.Value.User, p.Value, [Describe(p.Value)], target?.Identity == p.Value.Identity));
            return named.Concat(personal).OrderBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
        });

    // Promote an old single-profile password without sending it to the editor.
    private static Guid Resolve(Data data, VaultChoice choice)
    {
        if (choice.Source is { } source && CanAssign(source) && source.User == choice.User &&
            data.Personal.Remove(Key(source), out var secret))
        {
            var id = Guid.NewGuid();
            string name = source.Name;
            for (int i = 2; data.Shared.Values.Any(c => c.Name.Equals(name, StringComparison.OrdinalIgnoreCase)); i++)
                name = $"{source.Name} ({i})";
            data.Shared.Add(id, new(name, source.User, secret, [Key(source)]));
            return id;
        }
        if (choice.Source == null && data.Shared.TryGetValue(choice.Id, out var item) && item.User == choice.User)
            return choice.Id;
        throw new InvalidOperationException("This credential changed. Browse the vault again.");
    }

    public void Assign(Server target, Server previous, VaultChoice choice, bool helloVerified, string? pin) =>
        Open(helloVerified, pin, (data, salt, entropy) =>
        {
            target.Validate();
            if (!CanAssign(target) || target.User != choice.User || target.Id != previous.Id)
                throw new InvalidOperationException("Select a matching password credential.");
            var id = Resolve(data, choice);
            data.Unlink(Key(previous));
            data.Unlink(Key(target));
            data.Shared[id].Targets.Add(Key(target));
            Save(data, salt, entropy);
            return true;
        });

    public VaultChoice Store(VaultChoice? choice, string name, string user, string password, bool helloVerified, string? pin) =>
        Open(helloVerified, pin, (data, salt, entropy) =>
        {
            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(user) || (name + user).Any(char.IsControl) ||
                (choice == null ? password.Length == 0 : choice.User != user))
                throw new FormatException("Check the credential name, username and password.");
            var id = choice == null ? Guid.NewGuid() : Resolve(data, choice);
            if (data.Shared.Any(p => p.Key != id && p.Value.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
                throw new FormatException("Choose a different credential name.");
            var current = data.Shared.GetValueOrDefault(id);
            data.Shared[id] = new(name, user, password.Length == 0 ? current!.Password : password, current?.Targets ?? []);
            Save(data, salt, entropy);
            return new VaultChoice(id, name, user, null, choice?.Connections ?? []);
        });

    public void Delete(VaultChoice choice, bool helloVerified, string? pin) =>
        Open(helloVerified, pin, (data, salt, entropy) =>
        {
            data.Shared.Remove(Resolve(data, choice));
            Save(data, salt, entropy);
            return true;
        });

    public void SwitchToHello(string pin, bool helloVerified)
    {
        if (!helloVerified || !UsesPin) throw new UnauthorizedAccessException("Verification required.");
        Open<string?>(false, pin, (entries, _, _) =>
        {
            Save(entries, [], Entropy(null, []));
            return null;
        });
    }

    private T Open<T>(bool helloVerified, string? pin, Func<Data,byte[],byte[],T> action)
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
                var entries = envelope.Version switch
                {
                    1 => new Data(JsonSerializer.Deserialize<Dictionary<string,string>>(raw) ?? throw new InvalidDataException(), []),
                    2 => JsonSerializer.Deserialize<Data>(raw) ?? throw new InvalidDataException(),
                    _ => throw new InvalidDataException("This vault needs a newer version of MyRDP.")
                };
                if (entries.Personal == null || entries.Shared == null) throw new InvalidDataException();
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
