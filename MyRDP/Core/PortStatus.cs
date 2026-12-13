using System.Net.Sockets;

namespace MyRDP;

internal static class PortStatus
{
    public static async Task<bool> Reachable(Server server, CancellationToken token)
    {
        // Only the configured service on a saved, direct endpoint. No authentication.
        if (server.Gateway.Length != 0) return false;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(2));
        using var socket = new TcpClient();
        try
        {
            await socket.ConnectAsync(server.Host, server.Port, timeout.Token);
            return true;
        }
        catch (Exception e) when (e is SocketException or OperationCanceledException or ArgumentException)
        {
            return false;
        }
    }
}
