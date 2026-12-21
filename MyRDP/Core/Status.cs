using System.Net.Sockets;

namespace MyRDP;

internal enum Phase { Connecting, Connected, Reconnecting, Disconnected, Failed }

internal record RdpDetails(bool Interactive, int Extended, int? Logon, int? Fatal, string? LocalExplanation)
{
    public string Summary => $"Sign-in   {(Interactive ? "Windows prompt" : "Saved credential")}  ·  Extended {Extended}" +
        (Logon is int logon ? $"  ·  Logon {logon}" : "") + (Fatal is int fatal ? $"  ·  Fatal {fatal}" : "");
}

internal record Status(Phase Phase, string Message, int Code = 0, RdpDetails? Details = null)
{
    public const int RetryLimit = 3;
    // Let the RDP control recover a previously established transport only.
    public static bool CanRecover(int reason, int attempt) =>
        attempt is >= 0 and <= RetryLimit &&
        reason is 260 or 264 or 516 or 520 or 772 or 1028 or 1288 or 1540 or 1796 or 2308;

    // A disconnected tab can wait for a direct RDP service without attempting a login.
    // MS-RDPBCGR extended reasons 25 and 26 are server shutdown and reboot.
    public bool CanWatch(Server server) =>
        server is { Protocol: Protocol.RDP, Gateway.Length: 0 } &&
        Phase is Phase.Disconnected or Phase.Failed &&
        Details is { Logon: null, Fatal: null, Extended: 0 or 25 or 26 } &&
        (Code == 3 || CanRecover(Code, 1) || (Code is 1 or 2 && Details.Extended is 25 or 26));

    public static Status Rdp(int reason, bool gateway, RdpDetails? details = null) => new(reason is 1 or 2 or 3 ? Phase.Disconnected : Phase.Failed,
        reason switch {
            1 or 2 or 3 when details?.Extended == 25 => "The remote PC is shutting down.",
            1 or 2 or 3 when details?.Extended == 26 => "The remote PC is restarting.",
            1 or 2 or 3 => "Disconnected",
            263 => "RDP 263 · Secure sign-in stopped. Check the server address and certificate.",
            14087 => "RDP 14087 · Authentication failed. Check CredSSP compatibility and sign-in policies.",
            260 or 1288 or 1540 or 520 => "Name not found. Check the address and VPN.",
            264 or 1796 => "Timed out. Check network access.",
            1798 or 6919 or 1542 or 1030 => "Identity check failed. Verify the certificate and hostname.",
            2055 or 2567 or 2823 or 3079 or 3335 or 3591 or 3847 or 4615 or 8455 => "Sign-in rejected. Check the account and credentials.",
            516 => "Connection refused or unreachable. Check the address and port.",
            772 or 1028 or 2308 => "Connection lost. Check the network and VPN before reconnecting.",
            _ when gateway => "Connection via gateway failed. Check gateway access and the target.",
            _ => $"RDP {reason} · Connection ended. Open Report for diagnostic codes."
        }, reason, details);

    public static Status Failure(Exception error) => new(Phase.Failed, error switch {
        SocketException { SocketErrorCode: SocketError.HostNotFound } => "Name not found. Check the address and VPN.",
        SocketException => "Network connection failed. Check the address and port.",
        TimeoutException => "Timed out. Check network access.",
        OperationCanceledException => "Connection cancelled.",
        _ => "Could not start this session. Check the connection settings."
    }, error.HResult);

    // Reports are assembled from known-safe fields only, never raw exception text.
    public string Report(Protocol protocol) =>
        $"MyRDP {typeof(Status).Assembly.GetName().Version}  ·  Windows {Environment.OSVersion.Version}\n{protocol}  ·  {Phase}  ·  Code {Code}\n{Message}" +
        (Details == null ? "" : "\n" + Details.Summary);
}
