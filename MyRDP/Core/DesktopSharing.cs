using System.Diagnostics;

namespace MyRDP;

internal static class DesktopSharing
{
    public static Server FromRdp(Server source, int port, bool viewOnly)
    {
        if (source.Protocol != Protocol.RDP || source.Gateway.Length != 0)
            throw new InvalidOperationException("Choose a direct RDP profile.");
        var target = new Server { Host = source.Host, Name = source.Name, Port = port,
            Protocol = Protocol.VNC, ViewOnly = viewOnly };
        target.Validate();
        return target;
    }

    public static ProcessStartInfo Viewer(Server server, string viewer)
    {
        server.Validate();
        if (server.Protocol != Protocol.VNC || !Path.IsPathFullyQualified(viewer) || viewer.StartsWith(@"\\") ||
            !Path.GetFileName(viewer).Contains("vncviewer", StringComparison.OrdinalIgnoreCase) ||
            !viewer.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            throw new FormatException("Choose a local TigerVNC viewer executable.");
        string host = server.Host.Contains(':') ? "[" + server.Host + "]" : server.Host;
        return new ProcessStartInfo(viewer) { UseShellExecute = false, ArgumentList = {
            "-SecurityTypes=X509Vnc,X509Plain", "-Shared=1", "-SendClipboard=0", "-AcceptClipboard=0",
            server.ViewOnly ? "-ViewOnly=1" : "-ViewOnly=0", $"{host}::{server.Port}" } };
    }
}
