using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Reflection;
using System.Security.Principal;
using System.Text;
using System.Windows.Forms;

namespace MyRDP;

// The one-shot Windows task runs in the console owner's interactive logon.
// The installed copy commits the viewer grant only after its listener binds.
internal sealed class ConsoleSetup
{
    internal const string Install = "--setup-console", Listen = "--pair-console";
    private readonly string directory;
    private readonly string owner;
    private readonly string expectedHost;
    private readonly string[] arguments;
    internal readonly (IPAddress Address, string Pin, ShareAccess Access) Grant;

    internal ConsoleSetup(string[] args)
    {
        if (args.Length != 7 || !Guid.TryParseExact(args[1], "N", out _) ||
            !IPAddress.TryParse(args[2], out var ip) || !ShareTrust.Private(ip) || args[2] != ip.ToString() ||
            !ShareTrust.Valid(args[3]) || args[4] is not ("view" or "control") ||
            args[5] != "-" && !ShareTrust.Valid(args[5]) || new SecurityIdentifier(args[6]).Value != args[6])
            throw new InvalidDataException();
        arguments = args;
        directory = Path.Combine(LanPairing.Folder, "Setup-" + args[1]);
        Grant = (ip, args[3], args[4] == "control" ? ShareAccess.Control : ShareAccess.View);
        expectedHost = args[5];
        owner = args[6];
    }

    private bool OwnDesktop()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return Directory.Exists(directory) && identity.User?.Value == owner &&
            DesktopInput.AtConsole && ConsoleHandoff.Availability() == null &&
            NetworkInterface.GetAllNetworkInterfaces().Any(n => n.OperationalStatus == OperationalStatus.Up &&
                n.GetIPProperties().UnicastAddresses.Any(a => a.Address.Equals(Grant.Address)));
    }

    internal bool Accepts(string pin, string? viewer) =>
        (expectedHost == "-" || pin == expectedHost) && (viewer == null || viewer == Grant.Pin);

    internal bool Check(string installed)
    {
        string path = arguments[0] == Install ? Path.Combine(directory, "MyRDP.Companion.exe") : installed;
        if (!Application.ExecutablePath.Equals(path, StringComparison.OrdinalIgnoreCase) ||
            !Directory.Exists(directory) || (File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
            return false;
        if (!OwnDesktop()) { Reply("desktop"); return false; }
        using var cert = ShareTrust.Identity(LanPairing.Folder, expectedHost == "-" && !LanPairing.Paired);
        if (!ShareTrust.Current(cert) || !Accepts(ShareTrust.Pin(cert), LanPairing.Paired ? LanPairing.Read().Pin : null))
        { Reply("identity"); return false; }
        return true;
    }

    internal void Update(string installed)
    {
        // Never stop an unrelated process or force-close an active share.
        using var current = Process.GetCurrentProcess();
        foreach (var other in Process.GetProcessesByName("MyRDP.Companion"))
        using (other)
        {
            if (other.Id == current.Id || other.SessionId != current.SessionId) continue;
            if (!installed.Equals(other.MainModule?.FileName, StringComparison.OrdinalIgnoreCase))
            { Reply("busy"); return; }
            var version = AssemblyName.GetAssemblyName(installed);
            if (version.Name != "MyRDP.Companion" || version.Version == null || version.Version > StreamHeader.Build ||
                other.MainWindowTitle != "MyRDP Companion " + version.Version.ToString(3) ||
                !other.CloseMainWindow() || !other.WaitForExit(6000))
            { Reply("busy"); return; }
        }
        if (!OwnDesktop()) { Reply("desktop"); return; }
        new StandbyShortcut("", installed).InstallCopy(Application.ExecutablePath, allowUpgrade: true);
        arguments[0] = Listen;
        Process.Start(new ProcessStartInfo(installed, string.Join(" ", arguments)) {
            UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(installed)
        })?.Dispose();
    }

    internal void Ready(string hostPin)
    {
        if (!OwnDesktop() || !Accepts(hostPin, LanPairing.Paired ? LanPairing.Read().Pin : null))
            throw new InvalidOperationException("The console or pairing changed during setup.");
        LanPairing.Save(Grant.Address, Grant.Pin, Grant.Access);
        Reply("paired|" + Grant.Address + "|" + hostPin + "|" + arguments[4]);
    }

    internal void Reply(string status)
    {
        try
        {
            var path = Path.Combine(directory, "result");
            File.WriteAllText(path + ".tmp", status, Encoding.ASCII);
            File.Move(path + ".tmp", path);
        }
        catch (IOException) { } // The WinRM request expired or already completed.
        catch (UnauthorizedAccessException) { }
    }
}
