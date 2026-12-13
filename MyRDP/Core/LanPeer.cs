using System.Net;
using System.Text.Json;

namespace MyRDP;

internal sealed record LanPeer(string Profile, string Address, string HostPin, bool ViewOnly,
    string? WinRmHost = null, bool Https = false)
{
    internal static string FileName(string folder, Server server) =>
        Path.Combine(folder, $"lan-{server.Id:N}.dat");

    public static LanPeer FromReply(Server profile, string reply)
    {
        string[] fields = reply.Split('|');
        if (profile is not { Protocol: Protocol.RDP, Gateway.Length: 0 } ||
            fields.Length != 4 || fields[0] != "paired" || !IPAddress.TryParse(fields[1], out var ip) ||
            !ShareTrust.Private(ip) || !ShareTrust.Valid(fields[2]) || fields[3] is not ("control" or "view"))
            throw new InvalidDataException("Pairing failed. Check the companion version and LAN address.");
        return new(profile.Identity, ip.ToString(), fields[2], fields[3] == "view");
    }

    public void Save(string folder, Server server) =>
        ShareTrust.Save(FileName(folder, server), JsonSerializer.SerializeToUtf8Bytes(this));

    public static LanPeer Read(string folder, Server profile)
    {
        var peer = JsonSerializer.Deserialize<LanPeer>(ShareTrust.Load(FileName(folder, profile)));
        if (peer == null || peer.Profile != profile.Identity || !IPAddress.TryParse(peer.Address, out var ip) ||
            !ShareTrust.Private(ip) || !ShareTrust.Valid(peer.HostPin) ||
            profile.Protocol == Protocol.ConsoleOnly && ip.ToString() != profile.Host)
            throw new InvalidDataException("The saved connection changed. Pair the console again.");
        return peer;
    }

    public static Server Target(string folder, Server profile)
    {
        var peer = Read(folder, profile);
        return new Server { Id = profile.Id, Protocol = Protocol.Companion, Host = peer.Address, Port = ShareTrust.Port,
            Name = profile.Name + " · Console", DesktopPin = peer.HostPin, ViewOnly = peer.ViewOnly };
    }
}
