using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace MyRDP;

internal enum WinRmAction { PowerShell, Console, Updates, Restart }

internal sealed record WinRmSetup(string Host, bool Https, bool Control)
{
    internal static WinRmSetup Create(string target, bool https, bool control, string user, string password, bool prompt = false)
    {
        if (target.Contains(':')) throw new FormatException("Enter a Windows computer name or private IPv4 address without a port.");
        var host = Server.Parse(target, https ? 5986 : 5985).Host;
        if (IPAddress.TryParse(host, out var ip))
        {
            if (!ShareTrust.Private(ip) || host != ip.ToString()) throw new FormatException("Use a private LAN IPv4 address.");
            if (!https) throw new FormatException("Use a computer name for Kerberos or choose HTTPS for an IP address.");
            if (user.Length == 0 && !prompt) throw new FormatException("An IP address requires explicit Windows credentials.");
        }
        if (user.Any(char.IsControl) || (user.Length == 0) != (password.Length == 0))
            throw new FormatException("Enter both Windows username and password or leave both blank for your Windows account.");
        return new(host, https, control);
    }

    // Allow a Kerberos name for an IP-based RDP entry only when it points back to that PC.
    internal void CheckTarget(Server server, string address)
    {
        if (server is not { Protocol: Protocol.RDP, Gateway.Length: 0 } ||
            !IPAddress.TryParse(address, out var ip) || !ShareTrust.Private(ip) ||
            (IPAddress.TryParse(server.Host, out _) ? address != server.Host : Host != server.Host) ||
            (IPAddress.TryParse(Host, out _) && Host != address))
            throw new InvalidOperationException("The WinRM host must match this direct RDP connection.");
    }

    internal async Task<string> Resolve()
    {
        if (IPAddress.TryParse(Host, out var ip)) return ip.ToString();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        try
        {
            var addresses = await Dns.GetHostAddressesAsync(Host, AddressFamily.InterNetwork, limit.Token);
            if (addresses.Length == 1 && ShareTrust.Private(addresses[0])) return addresses[0].ToString();
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException) { }
        throw new InvalidOperationException("The WinRM name must resolve to one private IPv4 address. Check DNS or use the host’s HTTPS address.");
    }

    internal LanPeer Verify(Server profile, string? expected, string reply)
    {
        var fields = reply.Split('|');
        if (profile.Protocol == Protocol.ConsoleOnly && IPAddress.TryParse(profile.Host, out var address) &&
            ShareTrust.Private(address) && fields.Length == 4 && fields[0] == "paired" && fields[1] == profile.Host &&
            ShareTrust.Valid(fields[2]) && (expected == null || expected == fields[2]) && fields[3] == (Control ? "control" : "view"))
            return new(profile.Identity, profile.Host, fields[2], !Control, Host, Https);
        string reason = reply switch
        {
            "connect" => Https ? "Check WinRM HTTPS (5986), the trusted certificate name and your Windows account."
                : "Check WinRM (5985), the domain computer name and Kerberos sign-in.",
            "owner" or "desktop" => "Use the same account as the unlocked physical console. Check that the host owns this LAN address.",
            "copy" => "Windows could not transfer or verify the bundled Companion.",
            "task" or "timeout" => "Windows could not start setup. Check Task Scheduler access and the unlocked console.",
            "busy" => "Close active shares and any other or elevated copy of Companion before updating.",
            "identity" => "The host or paired viewer changed. Verify the PC and use a manual code to replace a pairing.",
            "install" => "Check the per-user installation. A newer or different Companion cannot be overwritten.",
            "listener" => "Companion could not start sharing. Check TCP 49322 and the Ctrl+Alt+F9 shortcut on the host.",
            _ => "Could not verify the WinRM setup result. Check Windows PowerShell and the Companion package."
        };
        throw new InvalidOperationException(reason + " You can also pair manually with a code.");
    }

    internal static ProcessStartInfo PowerShell(WinRmAction action = WinRmAction.Console)
    {
        bool setup = action == WinRmAction.Console;
        using var script = new StreamReader(typeof(WinRmSetup).Assembly.GetManifestResourceStream(
            setup ? "ConsoleSetup.ps1" : "WinRmTools.ps1")!);
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"))
        {
            UseShellExecute = false, CreateNoWindow = setup, RedirectStandardInput = setup,
            RedirectStandardOutput = setup, RedirectStandardError = setup,
            WorkingDirectory = Environment.SystemDirectory,
            ArgumentList = { "-NoProfile" }
        };
        if (setup)
        {
            start.StandardInputEncoding = new UTF8Encoding(false);
            start.ArgumentList.Add("-NonInteractive");
        }
        if (action == WinRmAction.PowerShell) start.ArgumentList.Add("-NoExit");
        start.ArgumentList.Add("-Command");
        start.ArgumentList.Add(script.ReadToEnd());
        // A caller hosted in PowerShell 7 can otherwise redirect Windows
        // PowerShell 5.1 to incompatible modules (including SecureString).
        start.Environment["PSModulePath"] = Path.Combine(Path.GetDirectoryName(start.FileName)!, "Modules");
        start.Environment.Remove("MYRDP_AGENT_KEY");
        return start;
    }

    internal ProcessStartInfo Tool(WinRmAction action, Server server, string address, bool prompt)
    {
        if (action == WinRmAction.Console || !Enum.IsDefined(action)) throw new ArgumentOutOfRangeException(nameof(action));
        CheckTarget(server, address);
        if (IPAddress.TryParse(Host, out _) && (!Https || !prompt))
            throw new InvalidOperationException("An IP address requires trusted HTTPS and explicit Windows credentials.");
        var start = PowerShell(action);
        start.Environment["MYRDP_ACTION"] = action.ToString();
        start.Environment["MYRDP_HOST"] = Host;
        start.Environment["MYRDP_ADDRESS"] = address;
        start.Environment["MYRDP_HTTPS"] = Https ? "1" : "0";
        start.Environment["MYRDP_PROMPT"] = prompt ? "1" : "0";
        return start;
    }

    // Only the fixed script is on the command line. Windows PowerShell reads
    // the one-use credential from stdin in its native DPAPI secure string format.
    internal static string Protect(string password)
    {
        if (password.Length == 0) return "";
        byte[] bytes = Encoding.Unicode.GetBytes(password);
        try { return Convert.ToHexString(ProtectedData.Protect(bytes, null, DataProtectionScope.CurrentUser)); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    internal async Task<LanPeer> Run(Server profile, string viewer, string? expected, string user, string password)
    {
        profile.Validate();
        if (profile.Protocol != Protocol.ConsoleOnly || !ShareTrust.Valid(viewer) || expected != null && !ShareTrust.Valid(expected))
            throw new InvalidDataException("Invalid console setup request.");
        string package = CompanionPackage.VerifiedPath();
        using var file = File.OpenRead(package);
        CompanionPackage.Verify(file);
        string request = JsonSerializer.Serialize(new {
            Server = Host, Https, Address = profile.Host, User = user, Secret = Protect(password),
            Viewer = viewer, Mode = Control ? "control" : "view", Expected = expected ?? "-",
            Package = package, Hash = Convert.ToHexString(SHA256.HashData(file))
        });
        using var process = Process.Start(PowerShell()) ?? throw new InvalidOperationException("Windows PowerShell is unavailable.");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(100));
        try
        {
            var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var errors = process.StandardError.BaseStream.CopyToAsync(Stream.Null, timeout.Token);
            await process.StandardInput.WriteLineAsync(request.AsMemory(), timeout.Token);
            process.StandardInput.Close();
            await process.WaitForExitAsync(timeout.Token);
            await errors;
            return Verify(profile, expected, process.ExitCode == 0 ? (await output).Trim() : "local");
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill();
            throw new InvalidOperationException("WinRM setup timed out. Check Companion before retrying or use manual pairing.");
        }
    }
}
