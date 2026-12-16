using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace MyRDP;

internal sealed record Appearance(string Theme = "System", string Accent = "", bool Compact = false, int TextStep = 0)
{
    public static bool ValidAccent(string? color) => color is { Length: 7 } && color[0] == '#' &&
        color.Skip(1).All(char.IsAsciiHexDigit);

    public Appearance Validated() => this with {
        Theme = Theme is "Light" or "Dark" ? Theme : "System",
        Accent = ValidAccent(Accent) ? Accent : "",
        TextStep = TextStep is -1 or 1 ? TextStep : 0
    };
}

internal enum StreamPreset { Desktop, Balanced, Gaming, Custom }

internal sealed record ConnectionDefaults(DesktopMode Display = DesktopMode.Resize, bool Fast = false,
    bool Hardware = false, bool Sound = false, bool Gamepad = false, int TerminalSize = 15, bool PreferLan = false)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public StreamPreset Preset => (Hardware, Fast) switch {
        (false, false) => StreamPreset.Desktop, (true, false) => StreamPreset.Balanced,
        (true, true) => StreamPreset.Gaming, _ => StreamPreset.Custom
    };

    public ConnectionDefaults Select(StreamPreset preset) => preset switch {
        StreamPreset.Desktop => this with { Hardware = false, Fast = false },
        StreamPreset.Balanced => this with { Hardware = true, Fast = false },
        StreamPreset.Gaming => this with { Hardware = true, Fast = true },
        _ => this
    };
}

// Only prefill the editor. Sharing approval remains scoped to a saved connection.
internal readonly record struct RdpResources(bool Clipboard, bool Drives, bool Printers, bool Microphone)
{
    public Server NewServer() => new() { Clipboard = Clipboard, Drives = Drives, Printers = Printers, Microphone = Microphone };
}

internal sealed class WorkspacePreferences
{
    public Dictionary<string, ConnectionDefaults> Connections { get; init; } = [];
    private static string ConnectionKey(Server server) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(server.Identity)));

    public ConnectionDefaults For(Server server) =>
        Connections.GetValueOrDefault(ConnectionKey(server)) is { TerminalSize: 12 or 15 or 18 or 21 } value &&
        Enum.IsDefined(value.Display) ? value : new();

    public void Remember(Server server, ConnectionDefaults value)
    {
        if (value == new ConnectionDefaults()) Forget(server);
        else Connections[ConnectionKey(server)] = value;
    }

    public bool Forget(Server server) => Connections.Remove(ConnectionKey(server));
    public Appearance Appearance { get; set; } = new();
    public bool CheckForUpdates { get; set; } = true;
    public bool ToolbarCollapsed { get; set; }
    public double LibraryWidth { get; set; } = 242;
    public double DetailsWidth { get; set; } = 292;
    public bool LibraryHidden { get; set; }
    public bool DetailsHidden { get; set; }
    public HashSet<string> ClosedGroups { get; init; } = [];
    public RdpResources LastResources { get; set; }
    public Dictionary<Guid,string> ApprovedShares { get; init; } = [];
    public string? StartupProfile { get; set; }

    public static WorkspacePreferences Load(string file)
    {
        try
        {
            if (File.Exists(file) && JsonSerializer.Deserialize<WorkspacePreferences>(File.ReadAllBytes(file))
                is { ClosedGroups: not null, ApprovedShares: not null, Connections: not null } preferences)
            {
                preferences.Appearance = preferences.Appearance?.Validated() ?? new();
                return preferences;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // Unreadable settings must never imply consent.
        }
        return new();
    }

    public void Save(string file) => Atomic.Write(file, JsonSerializer.SerializeToUtf8Bytes(this));

    // Bind approval to the saved endpoint, account and exact resource set.
    private static string Scope(Server server) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(server.Identity + "|" + server.Sharing)));

    public bool Approved(Server server) => ApprovedShares.TryGetValue(server.Id, out var saved) && saved == Scope(server);
    public void Approve(Server server) => ApprovedShares[server.Id] = Scope(server);
    public bool OpensAtStartup(Server server) => StartupProfile != null && StartupProfile == Scope(server);
    public void SetStartup(Server? server) => StartupProfile = server == null ? null : Scope(server);

    public const double Rail = 44, MinLibrary = 180, MinDetails = 220, MinCenter = 310;
    public (double Left, double Right) Fit(double width)
    {
        double leftMin = LibraryHidden ? Rail : MinLibrary;
        double rightMin = DetailsHidden ? Rail : MinDetails;
        double space = Math.Max(leftMin + rightMin, width - MinCenter - 16);
        double left = LibraryHidden ? Rail : Math.Clamp(LibraryWidth, leftMin, space - rightMin);
        double right = DetailsHidden ? Rail : Math.Clamp(DetailsWidth, rightMin, space - left);
        return (left, right);
    }
}
