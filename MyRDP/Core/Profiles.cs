using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MyRDP;

[JsonConverter(typeof(JsonStringEnumConverter<Protocol>))]
internal enum Protocol { RDP, SSH, VNC, Companion, ConsoleOnly }

internal sealed record Server
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public string Name { get; init; } = "";
    public string Host { get; init; } = "";
    public int Port { get; init; } = 3389;
    public string Group { get; init; } = "";
    public string User { get; init; } = "";
    public Protocol Protocol { get; init; }
    public bool Favorite { get; init; }
    public string Gateway { get; init; } = "";
    public string KeyPath { get; init; } = "";
    // A sign-in preference only. Toggling it must preserve the bound vault entry.
    public bool PromptInWindows { get; init; }
    public bool Clipboard { get; init; }
    public bool Drives { get; init; }
    public bool Printers { get; init; }
    public bool Microphone { get; init; }
    public bool ViewOnly { get; init; } = true;
    [JsonIgnore] public string DesktopPin { get; init; } = "";

    [JsonIgnore] public string Address => Host.Contains(':') ? $"[{Host}]:{Port}" : $"{Host}:{Port}";
    [JsonIgnore] public string Sharing => string.Join(", ", new[] {
        Clipboard ? "Clipboard" : null, Drives ? "Drives" : null,
        Printers ? "Printers" : null, Microphone ? "Microphone" : null
    }.OfType<string>().DefaultIfEmpty("None"));
    [JsonIgnore] public string Identity => JsonSerializer.Serialize(new { Id, Protocol, Host, Port, User, Gateway, KeyPath });

    public static int DefaultPort(Protocol p) => p switch {
        Protocol.SSH => 22, Protocol.VNC => 5900, Protocol.ConsoleOnly => ShareTrust.Port, _ => 3389 };

    public static (string Host, int Port) Parse(string input, int port)
    {
        string host = input.Trim();
        const string invalid = "Enter a hostname or IP address and a port from 1 to 65535.";
        if (host.StartsWith('['))
        {
            int end = host.IndexOf(']');
            if (end < 2 || !IPAddress.TryParse(host[1..end], out var ip) || !host[1..end].Contains(':'))
                throw new FormatException(invalid);
            if (host.Length > end + 1 && (host[end+1] != ':' || !int.TryParse(host[(end+2)..], out port)))
                throw new FormatException(invalid);
            host = ip.ToString();
        }
        else if (host.Count(c => c == ':') == 1)
        {
            int i = host.IndexOf(':');
            if (!int.TryParse(host[(i+1)..], out port)) throw new FormatException(invalid);
            host = host[..i];
        }
        if (port is < 1 or > 65535 || host.Length is < 1 or > 253 ||
            host.StartsWith('-') || host.Any(c => !char.IsAsciiLetterOrDigit(c) && !"._-:".Contains(c)) ||
            Uri.CheckHostName(host) == UriHostNameType.Unknown) throw new FormatException(invalid);
        return (host.ToLowerInvariant(), port);
    }

    public void Validate()
    {
        if (Protocol == Protocol.Companion) throw new InvalidDataException("Save a Console only profile to connect to Companion.");
        if (Id == Guid.Empty || !Enum.IsDefined(Protocol) || Name is null || Group is null || User is null ||
            Gateway is null || Host is null || KeyPath is null || string.IsNullOrWhiteSpace(Name) ||
            (Name + Group + User + KeyPath).Any(char.IsControl) || Parse(Host, Port) != (Host, Port))
            throw new InvalidDataException("Invalid server details.");
        if (Protocol == Protocol.ConsoleOnly && (Port != ShareTrust.Port || !IPAddress.TryParse(Host, out var address) ||
            !ShareTrust.Private(address) || User.Length != 0 || Gateway.Length != 0 || KeyPath.Length != 0 || Sharing != "None"))
            throw new InvalidDataException("Console only requires Companion’s private IPv4 address and no sign-in settings.");
        if (Gateway.Length > 0 && (Gateway.Contains(':') || Parse(Gateway, 443).Host != Gateway))
            throw new FormatException("Enter a gateway hostname without a port.");
        if (Protocol == Protocol.SSH && string.IsNullOrWhiteSpace(User))
            throw new FormatException("Enter an SSH username.");
        if (KeyPath.Length > 0 && (!Path.IsPathFullyQualified(KeyPath) || KeyPath.StartsWith(@"\\") || KeyPath.Contains("..")))
            throw new FormatException("Choose a local private key file.");
    }

    public bool Matches(string query) => new[] { Name, Address, Group, Protocol.ToString() }
        .Any(value => value.Contains(query.Trim(), StringComparison.OrdinalIgnoreCase));
}

internal sealed record Library(int Version, List<Server> Servers)
{
    public static Library Read(string file)
    {
        var data = JsonSerializer.Deserialize<Library>(File.ReadAllBytes(file)) ?? throw new InvalidDataException();
        if (data.Version != 1) throw new NotSupportedException("This server list requires a different version of MyRDP.");
        if (data.Servers == null || data.Servers.Any(s => s == null) ||
            data.Servers.DistinctBy(s => s.Id).Count() != data.Servers.Count) throw new InvalidDataException();
        foreach (var server in data.Servers) server.Validate();
        return data;
    }

    public static Library Load(string file, out bool recovered)
    {
        recovered = false;
        if (!File.Exists(file) && !File.Exists(file + ".bak")) return new(1, []);
        try { return Read(file); }
        catch (Exception e) when (e is JsonException or InvalidDataException or FormatException or FileNotFoundException)
        {
            var backup = Read(file + ".bak");
            recovered = true;
            return backup;
        }
    }

    public void Save(string file, bool recovered)
    {
        foreach (var server in Servers) server.Validate();
        Atomic.Write(file, JsonSerializer.SerializeToUtf8Bytes(this, new JsonSerializerOptions { WriteIndented = true }),
            recovered ? file + ".damaged" : file + ".bak");
    }
}

internal static class Atomic
{
    public static void Write(string file, byte[] data, string? backup = null)
    {
        string temp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(data);
                stream.Flush(true);
            }
            if (File.Exists(file)) File.Replace(temp, file, backup);
            else File.Move(temp, file);
        }
        finally { File.Delete(temp); }
    }
}

internal record RdpImport(Server Server, string Preview)
{
    public static RdpImport Read(string path)
    {
        if (new FileInfo(path).Length > 256 * 1024) throw new InvalidDataException("This RDP file is too large.");
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var ignored = new HashSet<string>();
        var requested = new HashSet<string>();
        foreach (var line in File.ReadLines(path, Encoding.UTF8))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            var parts = line.Split(':', 3);
            if (parts.Length != 3) throw new FormatException("Invalid RDP file entry.");
            string name = parts[0].Trim().ToLowerInvariant();
            if (name is "full address" or "server port" or "username" or "gatewayhostname")
            {
                if (!values.TryAdd(name, parts[2].Trim())) throw new FormatException("Duplicate RDP destination setting.");
            }
            else if (name.All(c => char.IsAsciiLetterOrDigit(c) || c == ' ') && name.Length <= 48)
            {
                ignored.Add(name);
                if ((name.StartsWith("redirect", StringComparison.Ordinal) || name.EndsWith("storedirect", StringComparison.Ordinal)
                    || name == "audiocapturemode") && parts[2].Trim() is not ("" or "0")) requested.Add(name);
            }
            else ignored.Add("unknown setting");
        }
        var (host, port) = Server.Parse(values.GetValueOrDefault("full address", ""),
            int.Parse(values.GetValueOrDefault("server port", "3389")));
        var server = new Server { Name = host, Host = host, Port = port,
            User = values.GetValueOrDefault("username", ""), Gateway = values.GetValueOrDefault("gatewayhostname", "").ToLowerInvariant() };
        server.Validate();
        return new(server, $"Target   {server.Address}\nGateway   {(server.Gateway == "" ? "None" : server.Gateway)}\nUser   {server.User}" +
            $"\n\nRequested sharing\n{string.Join(", ", requested.DefaultIfEmpty("None"))}" +
            $"\n\nSharing stays off. Ignored settings\n{string.Join(", ", ignored.DefaultIfEmpty("None"))}");
    }
}
