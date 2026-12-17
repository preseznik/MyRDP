using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using System.Runtime.InteropServices;

namespace MyRDP;

// The paired listener survives a display switch. A Windows session change
// invalidates the current stream. Pause and revocation also stop the listener.
internal sealed class DesktopHost
{
    private volatile TcpClient? current;
    internal void Interrupt() => current?.Close();
    internal Func<CancellationToken, ShareAccess>? PrepareRdp { get; set; }
    internal Func<TransferOp, byte[], byte[]>? Transfer { get; set; }
    internal StreamOptions Requested { get; private set; }
    internal StreamHeader Media { get; set; }
    internal CaptureSource Source { get; set; }
    internal CaptureSample Sample;
    internal bool Tracing { get; private set; }
    internal readonly byte[] Audio = new byte[StreamHeader.MaxAudio];
    [DllImport("winmm.dll")] private static extern uint timeBeginPeriod(uint period);
    [DllImport("winmm.dll")] private static extern uint timeEndPeriod(uint period);

    internal void Serve(IPAddress address, X509Certificate2 identity, string viewerPin, Action<IPEndPoint> ready,
        Func<IPAddress, ShareAccess> open, Func<byte[]?> frame, Action<ShareMessage> input, Action<bool> end, CancellationToken stop)
    {
        bool test = address.Equals(IPAddress.Loopback);
        if (!ShareTrust.Valid(viewerPin) || !test && !ShareTrust.Private(address)) throw new ArgumentException();
        var listener = new TcpListener(address, test ? 0 : ShareTrust.Port) { ExclusiveAddressUse = true };
        listener.Start(1);
        try
        {
            using var cancelAccept = stop.Register(listener.Stop);
            ready((IPEndPoint)listener.LocalEndpoint);
            Stopwatch? lastConsole = null;
            while (!stop.IsCancellationRequested)
            {
                using var client = listener.AcceptTcpClient();
                using var cancel = stop.Register(client.Close);
                bool opened = false, moving = false, controlled = false;
                try
                {
                    client.NoDelay = true;
                    var peer = ((IPEndPoint)client.Client.RemoteEndPoint!).Address;
                    if (!(test ? IPAddress.IsLoopback(peer) : ShareTrust.Private(peer))) continue;
                    using var stream = new SslStream(client.GetStream(), false,
                        (_, cert, _, _) => ShareTrust.Matches(cert, viewerPin));
                    stream.ReadTimeout = stream.WriteTimeout = 8000;
                    stream.AuthenticateAsServer(identity, true, SslProtocols.Tls12, false);
                    if (!stream.IsMutuallyAuthenticated || !ShareTrust.Matches(stream.RemoteCertificate, viewerPin)) continue;
                    using var reader = new BinaryReader(stream);
                    int version = reader.ReadInt32();
                    if (version == ShareMessage.PrepareRdp)
                    {
                        // Accept only after End has returned for the last stream.
                        // This socket does not carry pictures and must remain open
                        // through the lock notification to return the result.
                        var result = ShareAccess.Decline;
                        if (lastConsole != null && lastConsole.Elapsed < TimeSpan.FromMinutes(10) && PrepareRdp != null)
                        {
                            lastConsole = null;
                            result = PrepareRdp(stop);
                        }
                        stream.WriteByte((byte)result);
                        continue;
                    }
                    bool trace = Tracing = version == ShareMessage.TraceVersion;
                    bool diagnostics = trace || version == ShareMessage.CaptureVersion;
                    bool modern = diagnostics || version == ShareMessage.StreamVersion;
                    if (!modern && version != ShareMessage.Version) continue;
                    lastConsole = null;
                    stop.ThrowIfCancellationRequested();
                    current = client;
                    opened = true;
                    var access = open(peer);
                    stream.WriteByte((byte)access);
                    if (access is not (ShareAccess.Control or ShareAccess.View or ShareAccess.RdpView or ShareAccess.RdpControl)) continue;
                    stream.ReadTimeout = 15000;
                    bool sentPicture = false;
                    byte[]? reply = null;
                    void Receive(ShareMessage packet)
                    {
                        stop.ThrowIfCancellationRequested();
                        if (access is not (ShareAccess.Control or ShareAccess.RdpControl))
                            throw new InvalidDataException("This session is view-only.");
                        if (packet.Kind == ShareEvent.Transfer)
                        {
                            if (!trace || access != ShareAccess.Control || !sentPicture || Transfer == null ||
                                Volatile.Read(ref reply) != null) throw new InvalidDataException();
                            var payload = reader.ReadBytes(packet.B);
                            if (payload.Length != packet.B) throw new EndOfStreamException();
                            stop.ThrowIfCancellationRequested();
                            Volatile.Write(ref reply, Transfer((TransferOp)packet.A, payload));
                            return;
                        }
                        if (packet.Kind == ShareEvent.WakeDisplay && (!diagnostics || access != ShareAccess.Control))
                            throw new InvalidDataException("Display wake requires physical console control.");
                        if (packet.Kind == ShareEvent.RequestConsole && (access != ShareAccess.RdpControl || !trace || !sentPicture))
                            throw new InvalidDataException("Request requires a paired RDP controller with a picture.");
                        try { input(packet); }
                        catch (InvalidOperationException ex) { throw new IOException("Windows blocked input.", ex); }
                    }

                    // Keep input responsive while a console picture is captured,
                    // encoded or blocked in a TLS write. Never queue old frames.
                    using var credits = new BlockingCollection<ShareMessage>(2);
                    Task? receiver = null;
                    if (modern && access == ShareAccess.Control)
                        receiver = Task.Run(() =>
                        {
                            using var dpi = new DesktopInput.DpiScope();
                            try
                            {
                                while (true)
                                {
                                    var message = ShareMessage.Read(reader);
                                    if (message.Kind != ShareEvent.Frame) Receive(message);
                                    else if (!credits.TryAdd(message)) throw new InvalidDataException();
                                }
                            }
                            catch (Exception ex) when (ex is IOException or InvalidDataException or SocketException or
                                ObjectDisposedException or OperationCanceledException or AuthenticationException) { }
                            finally { credits.CompleteAdding(); client.Close(); }
                        });
                    bool precision = modern && timeBeginPeriod(1) == 0;
                    try
                    {
                        var clock = Stopwatch.StartNew();
                        double due = 0;
                        while (true)
                        {
                            ShareMessage packet;
                            if (receiver == null) packet = ShareMessage.Read(reader);
                            else if (!credits.TryTake(out packet, 15000, stop)) break;
                            stop.ThrowIfCancellationRequested();
                            if (packet.Kind != ShareEvent.Frame) { Receive(packet); continue; }
                            if (!modern && packet.A != 0) throw new InvalidDataException();
                            Requested = (StreamOptions)packet.A;
                            Media = default;
                            Source = CaptureSource.Unknown;
                            Sample = default;
                            int delay = (int)Math.Round(due - clock.Elapsed.TotalMilliseconds);
                            if (delay > 0 && stop.WaitHandle.WaitOne(delay)) return;
                            due = Math.Max(due, clock.Elapsed.TotalMilliseconds - 1) +
                                1000d / ((Requested & StreamOptions.Fast) != 0 ? 60 : 30);
                            byte[]? image;
                            try { image = frame(); }
                            catch (InvalidOperationException)
                            {
                                byte[] failure = trace ? default(StreamHeader).Encode(ShareMessage.CaptureUnavailable, Source, Sample)
                                    : BitConverter.GetBytes(ShareMessage.CaptureUnavailable);
                                stream.Write(failure, 0, failure.Length);
                                break;
                            }
                            if (image == null)
                            {
                                if (access != ShareAccess.RdpControl) throw new InvalidDataException();
                                stream.Write(BitConverter.GetBytes(ShareMessage.MovingToConsole), 0, 4);
                                moving = true;
                                break;
                            }
                            if (image.Length > ShareMessage.MaxFrame) throw new InvalidDataException();
                            stop.ThrowIfCancellationRequested();
                            // Only the frame loop writes TLS. A transfer never consumes a frame credit.
                            if (Interlocked.Exchange(ref reply, null) is byte[] result)
                            {
                                stream.Write(BitConverter.GetBytes(ShareMessage.TransferReply), 0, 4);
                                stream.Write(BitConverter.GetBytes(result.Length), 0, 4);
                                stream.Write(result, 0, result.Length);
                            }
                            byte[] header = modern ? Media.Encode(image.Length, diagnostics ? Source : null, trace ? Sample : null)
                                : BitConverter.GetBytes(image.Length);
                            stream.Write(header, 0, header.Length);
                            if (modern && Media.Audio > 0) stream.Write(Audio, 0, Media.Audio);
                            if (image.Length > 0)
                            {
                                stream.Write(image, 0, image.Length);
                                sentPicture = true;
                            }
                            if (access == ShareAccess.Control && image.Length > 0) controlled = true;
                        }
                    }
                    finally
                    {
                        if (precision) timeEndPeriod(1);
                        if (receiver != null) { client.Close(); receiver.GetAwaiter().GetResult(); }
                        Array.Clear(Audio, 0, Audio.Length);
                    }
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or AuthenticationException or SocketException or ObjectDisposedException)
                {
                    // A stale certificate, malformed request or dropped link cannot disable a paired host.
                }
                finally
                {
                    current = null;
                    if (opened) end(moving);
                    if (controlled) lastConsole = Stopwatch.StartNew();
                }
            }
        }
        finally { listener.Stop(); }
    }
}
