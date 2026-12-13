using System.Net.Security;
using System.Net;
using System.Security.Cryptography.X509Certificates;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Threading.Channels;

namespace MyRDP;

internal sealed class LegacyDesktop : IOException;

internal sealed class DesktopNotReady(ShareAccess state) : IOException(state switch
{
    ShareAccess.Switching => "Companion is waiting for the console move to finish. Check the confirmation in RDP.",
    ShareAccess.Locked => "Windows is locked. Companion can resume after this account unlocks.",
    ShareAccess.Inactive => "Windows has disconnected this session. The physical console is not attached to it.",
    ShareAccess.PreparingDisplay => "Companion is reachable but cannot capture the primary display. Check the monitor and display driver.",
    ShareAccess.VirtualUnavailable => "The virtual display could not start. Check Companion → Virtual display on the host.",
    ShareAccess.RdpView or ShareAccess.RdpControl => "Companion is attached to an RDP session. Console only requires the unlocked physical console.",
    _ => "Windows has not confirmed an unlocked desktop for this session."
})
{
    internal ShareAccess State => state;
}

internal sealed class ShareViewer : IDisposable
{
    private readonly TcpClient socket = new() { NoDelay = true };
    private readonly Channel<ShareMessage> events = Channel.CreateBounded<ShareMessage>(128);
    private readonly CancellationTokenSource closed = new();
    public bool CanControl { get; private set; }
    public bool ConsoleOnly { get; init; }
    public int ProtocolVersion { get; init; } = ShareMessage.Version;
    public Version? HostVersion { get; private set; }
    public CaptureSource Source { get; private set; }
    public CaptureSample? Sample { get; private set; }
    internal Action<ShareViewer, int>? NonPicture { get; init; }
    public StreamOptions Options { get; set; }
    public StreamHeader Media { get; private set; }
    public Action<int, byte[]>? Sound { get; init; }

    public void Input(ShareMessage packet)
    {
        if (!CanControl || !packet.Valid || packet.Kind == ShareEvent.Frame) return;
        // Never silently lose a button-up or a release. Drop the connection if
        // the network cannot keep up. Companion releases held input on exit.
        if (!events.Writer.TryWrite(packet)) Dispose();
    }

    private async Task Write(SslStream tls, CancellationToken token)
    {
        try
        {
            await foreach (var packet in events.Reader.ReadAllAsync(token).ConfigureAwait(false))
                await tls.WriteAsync(packet.Encode(), token).ConfigureAwait(false);
        }
        finally { socket.Close(); }
    }

    private async Task<SslStream> Connect(IPEndPoint endpoint, X509Certificate2 identity, string hostPin,
        CancellationToken token)
    {
        if (!ShareTrust.Valid(hostPin) || !(ShareTrust.Private(endpoint.Address) || endpoint.Address.Equals(IPAddress.Loopback)))
            throw new AuthenticationException();
        await socket.ConnectAsync(endpoint.Address, endpoint.Port, token);
        var tls = new SslStream(socket.GetStream(), false, (_, cert, _, _) => ShareTrust.Matches(cert, hostPin),
            (_, _, _, _, _) => identity);
        try
        {
            await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions {
                TargetHost = endpoint.Address.ToString(), EnabledSslProtocols = SslProtocols.Tls12,
                ClientCertificates = new X509CertificateCollection { identity },
                AllowRenegotiation = false
            }, token);
            if (!tls.IsMutuallyAuthenticated || !ShareTrust.Matches(tls.RemoteCertificate, hostPin))
                throw new AuthenticationException();
            return tls;
        }
        catch { tls.Dispose(); throw; }
    }

    internal async Task<ShareAccess> Pair(IPEndPoint endpoint, X509Certificate2 identity, ConsolePairing pairing,
        CancellationToken token)
    {
        using var tls = await Connect(endpoint, identity, pairing.HostPin, token);
        await tls.WriteAsync(pairing.Proof, token);
        var result = new byte[1];
        await tls.ReadExactlyAsync(result, token);
        var access = (ShareAccess)result[0];
        if (access is not (ShareAccess.View or ShareAccess.Control)) throw new AuthenticationException();
        return access;
    }

    internal async Task<ShareAccess> PrepareRdp(IPEndPoint endpoint, X509Certificate2 identity,
        string hostPin, CancellationToken token)
    {
        using var tls = await Connect(endpoint, identity, hostPin, token);
        await tls.WriteAsync(BitConverter.GetBytes(ShareMessage.PrepareRdp), token);
        var result = new byte[1];
        await tls.ReadExactlyAsync(result, token);
        return (ShareAccess)result[0];
    }

    public async Task Watch(IPEndPoint endpoint, X509Certificate2 identity, string hostPin, Action<ShareAccess> connected,
        Func<byte[], Task> display, CancellationToken stop)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stop, closed.Token);
        lifetime.CancelAfter(TimeSpan.FromSeconds(10));
        var token = lifetime.Token;
        try
        {
            using var tls = await Connect(endpoint, identity, hostPin, token);
            bool streaming = ProtocolVersion != ShareMessage.Version;
            bool trace = ProtocolVersion == ShareMessage.TraceVersion;
            bool details = trace || ProtocolVersion == ShareMessage.CaptureVersion;
            await tls.WriteAsync(BitConverter.GetBytes(ProtocolVersion), token);
            byte[] header = new byte[trace ? 16 + CaptureSample.Length : details ? 16 : 12];
            // Older Companions close on an unknown version. Only retry
            // framing after mutual TLS and before the first access byte.
            try { await tls.ReadExactlyAsync(header.AsMemory(0, 1), token); }
            catch (IOException) when (streaming && !token.IsCancellationRequested) { throw new LegacyDesktop(); }
            var access = (ShareAccess)header[0];
            if (ConsoleOnly && access is ShareAccess.RdpView or ShareAccess.RdpControl)
                throw new DesktopNotReady(access);
            if (access is ShareAccess.Switching or ShareAccess.Locked or ShareAccess.Inactive or ShareAccess.PreparingDisplay or ShareAccess.Unverified or ShareAccess.VirtualUnavailable)
                throw new DesktopNotReady(access);
            if (access is not (ShareAccess.View or ShareAccess.Control or ShareAccess.RdpView or ShareAccess.RdpControl))
                throw new UnauthorizedAccessException("Desktop unavailable.");
            CanControl = access is ShareAccess.Control or ShareAccess.RdpControl;
            connected(access);
            Task sender = Write(tls, token);
            try
            {
                bool first = true;
                bool ahead = false;
                StreamOptions requested = default;
                async ValueTask Request()
                {
                    requested = streaming ? Options : StreamOptions.None;
                    await events.Writer.WriteAsync(new(ShareEvent.Frame, (int)requested), token);
                }
                while (true)
                {
                    lifetime.CancelAfter(TimeSpan.FromSeconds(12));
                    if (!ahead) await Request();
                    ahead = false;
                    await tls.ReadExactlyAsync(header.AsMemory(0, 4), token);
                    int length = BitConverter.ToInt32(header);
                    // This is the only graceful end of Watch. A dropped socket,
                    // ordinary disconnect, or malformed frame must not arm a retry.
                    if (length == ShareMessage.MovingToConsole && !first && access == ShareAccess.RdpControl) return;
                    bool failed = length == ShareMessage.CaptureUnavailable;
                    if (failed && !trace) throw new DesktopNotReady(ShareAccess.PreparingDisplay);
                    if ((!failed && length < 0) || length > ShareMessage.MaxFrame || first && length == 0) throw new InvalidDataException();
                    if (streaming)
                    {
                        await tls.ReadExactlyAsync(header, token);
                        if (details)
                        {
                            HostVersion ??= new Version(header[12], header[13], header[14]);
                            Source = (CaptureSource)header[15];
                            if (Source > CaptureSource.Masked || HostVersion.Major != header[12] ||
                                HostVersion.Minor != header[13] || HostVersion.Build != header[14])
                                throw new InvalidDataException("Invalid capture details.");
                            if (trace) Sample = CaptureSample.Read(header, 16);
                            if (failed)
                            {
                                NonPicture?.Invoke(this, length);
                                throw new DesktopNotReady(ShareAccess.PreparingDisplay);
                            }
                        }
                        Media = new(BitConverter.ToInt32(header), BitConverter.ToInt32(header, 4), BitConverter.ToInt32(header, 8));
                        if (Media.Width != 0 && !requested.HasFlag(StreamOptions.Hardware) ||
                            Media.Audio != 0 && !requested.HasFlag(StreamOptions.Sound)) throw new InvalidDataException();
                        if (requested.HasFlag(StreamOptions.Sound))
                        {
                            var pcm = Media.Audio > 0 ? new byte[Media.Audio] : [];
                            if (pcm.Length > 0) await tls.ReadExactlyAsync(pcm, token);
                            if (Options.HasFlag(StreamOptions.Sound)) Sound?.Invoke(Media.Audio, pcm);
                        }
                    }
                    if (length == 0) { NonPicture?.Invoke(this, 0); continue; }
                    var bytes = new byte[length];
                    await tls.ReadExactlyAsync(bytes, token);
                    if (streaming && Options.HasFlag(StreamOptions.Fast) && access is ShareAccess.Control or ShareAccess.View)
                    {
                        await Request();
                        ahead = true;
                    }
                    await display(bytes);
                    first = false;
                }
            }
            finally
            {
                CanControl = false;
                lifetime.Cancel();
                try { await sender; } catch (Exception) when (token.IsCancellationRequested) { }
            }
        }
        finally { socket.Dispose(); }
    }

    public static bool Position(double x, double y, double width, double height, int pixelsX, int pixelsY, out ShareMessage packet)
    {
        packet = default;
        if (width <= 0 || height <= 0 || pixelsX < 1 || pixelsY < 1) return false;
        double scale = Math.Min(width / pixelsX, height / pixelsY);
        double u = (x - (width - pixelsX * scale) / 2) / (pixelsX * scale);
        double v = (y - (height - pixelsY * scale) / 2) / (pixelsY * scale);
        if (u is < 0 or > 1 || v is < 0 or > 1) return false;
        packet = new(ShareEvent.Move, (int)Math.Round(u * 65535), (int)Math.Round(v * 65535));
        return true;
    }

    public void Dispose()
    {
        if (closed.IsCancellationRequested) return;
        CanControl = false;
        closed.Cancel();
        events.Writer.TryComplete();
        socket.Dispose();
        closed.Dispose();
    }
}
