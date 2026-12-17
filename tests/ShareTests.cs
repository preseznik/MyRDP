using MyRDP;
using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;

internal static class ShareTests
{
    public static async Task Packaged(string temp, string binary, Action<bool, string> check, bool media)
    {
        using var viewer = ShareTrust.Identity(Path.Combine(temp, "viewer"), false);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var start = new System.Diagnostics.ProcessStartInfo(Path.Combine(Environment.SystemDirectory,
            @"WindowsPowerShell\v1.0\powershell.exe")) {
            ArgumentList = { "-NoProfile", "-NonInteractive", "-File", Path.GetFullPath(@"tests\CompanionLoopback.ps1"),
                Path.GetFullPath(binary), Path.Combine(temp, "packaged-host"), ShareTrust.Pin(viewer), media ? "yes" : "no" },
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        using var host = System.Diagnostics.Process.Start(start)!;
        var error = host.StandardError.ReadToEndAsync();
        var line = await host.StandardOutput.ReadLineAsync(timeout.Token);
        if (line == null) throw new Exception("Packaged host could not start. " + await error);
        var fields = line.Split(' ');
        var endpoint = new IPEndPoint(IPAddress.Loopback, int.Parse(fields[0]));
        var build = System.Reflection.AssemblyName.GetAssemblyName(binary).Version!;
        if (build >= new Version(0, 9, 0))
        {
            using var clientPair = new ShareViewer();
            var invite = ConsolePairing.Parse(fields[1]);
            var permission = await clientPair.Pair(endpoint, viewer, invite, timeout.Token);
            line = await host.StandardOutput.ReadLineAsync(timeout.Token);
            if (line == null) throw new Exception("Packaged host could not leave pairing. " + await error);
            fields = line.Split(' ');
            endpoint = new IPEndPoint(IPAddress.Loopback, int.Parse(fields[0]));
            check(permission == ShareAccess.Control && invite.HostPin == fields[1],
                "Packaged Companion pairs the pinned viewer and can reuse the same port for sharing");
        }
        if (build >= new Version(0, 8, 0))
            check(true, "Packaged Framework Companion ran Windows PowerShell with separate text streams and exit code");
        bool old = build < new Version(0, 4, 2);
        bool trace = build >= new Version(0, 4, 3);
        if (!trace)
        {
            using var probe = new ShareViewer { ProtocolVersion = ShareMessage.TraceVersion };
            try
            {
                await probe.Watch(endpoint, viewer, fields[1], _ => throw new Exception("Unexpected version"),
                    _ => throw new Exception("Unexpected frame"), timeout.Token);
                throw new Exception("Expected protocol fallback");
            }
            catch (LegacyDesktop)
            {
                check(probe.HostVersion == null, $"Older Companion {build.ToString(3)} does not claim to be up to date");
            }
        }
        bool guided = build >= new Version(0, 6, 0);
        using (var first = new ShareViewer { ProtocolVersion = guided ? ShareMessage.TraceVersion : ShareMessage.Version })
        {
            await first.Watch(endpoint, viewer, fields[1], mode => check(mode == ShareAccess.RdpControl, "Framework host starts on simulated RDP"),
                _ =>
                {
                    if (guided) first.Input(new(ShareEvent.RequestConsole));
                    return Task.CompletedTask;
                }, timeout.Token);
            if (guided) check(!first.CanControl, "Packaged Companion accepts the guided request and releases control before confirmation");
        }
        foreach (var expected in new[] { ShareAccess.Switching, ShareAccess.Inactive, ShareAccess.Locked })
        {
            using var returning = new ShareViewer();
            try
            {
                await returning.Watch(endpoint, viewer, fields[1], _ => throw new Exception("Unavailable session accepted"),
                    _ => throw new Exception("Unexpected picture"), timeout.Token);
                throw new Exception("Expected a status response");
            }
            catch (DesktopNotReady state)
            {
                check(state.State == expected && !returning.CanControl, "Framework listener survives transition · " + expected);
            }
        }
        using var client = new ShareViewer { ProtocolVersion = trace ? ShareMessage.TraceVersion :
            old ? ShareMessage.StreamVersion : ShareMessage.CaptureVersion };
        using var visit = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        int frames = 0;
        try
        {
            await client.Watch(endpoint, viewer, fields[1], mode => check(mode == ShareAccess.View, "Packaged host authorizes pinned viewer"),
                bytes =>
                {
                    if (!bytes.SequenceEqual(new byte[] { 42, 17, 93 })) throw new Exception("Bad fixture frame");
                    if (++frames == 2) visit.Cancel();
                    return Task.CompletedTask;
                }, visit.Token);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or AuthenticationException or SocketException)
        {
            if (frames != 2) throw new Exception(await error, ex);
        }
        if (media)
        {
            using var video = new ShareViewer { ProtocolVersion = ShareMessage.CaptureVersion, Options = StreamOptions.Fast | StreamOptions.Hardware };
            using var duration = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
            using var playback = new LanPlayback();
            int decoded = 0;
            try
            {
                await video.Watch(endpoint, viewer, fields[1], _ => { }, data =>
                {
                    var pixels = playback.Decode(video.Media, data);
                    if (pixels == null || pixels.Length != 1280 * 720 * 4 || pixels[1] < 100 || pixels[2] > 30)
                        throw new Exception("Packaged encoder sent unexpected pixels");
                    if (++decoded == 5) duration.Cancel();
                    return Task.CompletedTask;
                }, duration.Token);
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or SocketException)
            {
                if (decoded != 5) throw new Exception(await error, ex);
            }
            check(decoded == 5, "Packaged Framework Companion streams decodable GPU H.264 over pinned TLS");
        }
        check(old ? client.HostVersion == null : client.HostVersion?.ToString(3) == build.ToString(3),
            old ? "Earlier video protocol still streams after fallback" : "Viewer receives the actual packaged Companion version over pinned TLS");
        check(client.Sample.HasValue == trace, "Only the new protocol includes capture samples");
        await host.WaitForExitAsync(timeout.Token);
        if (host.ExitCode != 0) throw new Exception(await error);
        if (build >= new Version(0, 5, 0))
            check(File.Exists(Path.Combine(temp, "packaged-host", "driver-check-" + build, "MttVDD.cat")),
                "Packaged Companion verifies and extracts its embedded driver and can query adapter state");
        check(frames == 2, "Packaged Framework companion loads native capture DLL and streams synthetic frames to .NET viewer");
    }

    // Real TLS and protocol on loopback. Fake frames and an in-memory input sink.
    public static async Task Run(string temp, Action<bool, string> check)
    {
        check(ConsoleHandoff.Availability(0, 1) == null && ConsoleHandoff.Availability(0, 0) == ShareAccess.Locked &&
              ConsoleHandoff.Availability(4, 1) == ShareAccess.Inactive && ConsoleHandoff.Availability(0, -1) == ShareAccess.Unverified,
              "Windows must report an active unlocked login before capture");
        using (var picture = new DesktopCapture(new System.Drawing.Size(256, 128), bitmap =>
               { using var surface = System.Drawing.Graphics.FromImage(bitmap); surface.Clear(System.Drawing.Color.Teal); }))
        {
            using var jpeg = new MemoryStream(picture.Frame(CancellationToken.None));
            using var decoded = new System.Drawing.Bitmap(jpeg);
            check(decoded.Width == 256 && decoded.Height == 128 && decoded.GetPixel(128, 64).G > 100,
                "Alternate display path encodes a generated frame without screen capture");
        }
        var ticket = Guid.NewGuid();
        using (var pending = new EventWaitHandle(false, EventResetMode.ManualReset, ConsoleHandoff.EventName(ticket)))
        {
            check(ConsoleHandoff.Pending(ticket) && !ConsoleHandoff.Pending(Guid.NewGuid()), "Only the pending console request is valid");
            pending.Set();
            check(!ConsoleHandoff.Pending(ticket), "Pausing LAN invalidates the elevated request");
        }
        check(!ConsoleHandoff.Pending(ticket), "Closing Companion invalidates the elevated request");
        check(ConsoleHandoff.Eligible(3, 0, 2, true, 1, 1, 0, ""), "Only move an active, owned RDP desktop to an empty console");
        check(!ConsoleHandoff.Eligible(3, 0, 2, false, 1, 1, 0, "") &&
              !ConsoleHandoff.Eligible(3, 4, 2, true, 1, 1, 0, "") &&
              !ConsoleHandoff.Eligible(3, 0, 0, true, 1, 1, 0, ""), "Refuse another user, a disconnected login or a non-RDP source");
        check(!ConsoleHandoff.Eligible(3, 0, 2, true, 1, 1, 0, "someone") &&
              !ConsoleHandoff.Eligible(3, 0, 2, true, 1, 0, 0, "") &&
              !ConsoleHandoff.Eligible(3, 0, 2, true, 1, 1, 2, "") &&
              !ConsoleHandoff.Eligible(3, 0, 2, true, 3, 1, 0, "") &&
              !ConsoleHandoff.Eligible(3, 0, 2, true, uint.MaxValue, 1, 0, ""), "Refuse occupied, active, remote, same or changing console destinations");
        var clientFolder = Path.Combine(temp, "viewer");
        using var host = ShareTrust.Identity(Path.Combine(temp, "host"), true);
        using var viewer = ShareTrust.Identity(clientFolder, true);
        using var reopened = ShareTrust.Identity(clientFolder, false);
        using var stranger = ShareTrust.Identity(Path.Combine(temp, "other"), true);
        var pin = ShareTrust.Pin(host);
        var displayFolder = Path.Combine(temp, "headless");
        check(VirtualDisplay.Selected(displayFolder, pin, ShareAccess.Control) == VirtualDisplay.Driver.Missing,
            "Virtual displays are opt-in");
        foreach (var adapter in new[] { VirtualDisplay.Driver.Owned, VirtualDisplay.Driver.Existing })
        {
            VirtualDisplay.Select(displayFolder, pin, adapter);
            check(VirtualDisplay.Selected(displayFolder, pin, ShareAccess.Control) == adapter &&
                VirtualDisplay.Selected(displayFolder, ShareTrust.Pin(stranger), ShareAccess.Control) == VirtualDisplay.Driver.Missing &&
                VirtualDisplay.Selected(displayFolder, pin, ShareAccess.View) == VirtualDisplay.Driver.Missing &&
                VirtualDisplay.Selected(displayFolder, pin, ShareAccess.RdpControl) == VirtualDisplay.Driver.Missing,
                $"Only the enabled console controller selects the {adapter} virtual adapter");
        }
        VirtualDisplay.Select(displayFolder, pin, VirtualDisplay.Driver.Missing);
        check(VirtualDisplay.Selected(displayFolder, pin, ShareAccess.Control) == VirtualDisplay.Driver.Missing,
            "Turning off virtual display clears the saved preference");
        try { VirtualDisplay.Extract(new MemoryStream(new byte[64]), displayFolder); throw new Exception("Untrusted driver accepted"); }
        catch (InvalidDataException) { check(!Directory.EnumerateFiles(displayFolder).Any(), "Reject altered driver data before writing anything"); }
        check(ShareTrust.Pin(viewer) == ShareTrust.Pin(reopened) && !ShareTrust.Matches(stranger, pin),
            "Paired device survives reopening and distinguishes an unknown device");
        var console = new Server { Host = "192.168.1.40", Name = "Console", Protocol = Protocol.ConsoleOnly, Port = ShareTrust.Port };
        console.Validate();
        foreach (var invalid in new[] { console with { Port = 3389 }, console with { User = "demo" },
            console with { Host = "203.0.113.1" }, console with { Drives = true }, console with { Gateway = "gw.example" } })
        {
            try { invalid.Validate(); throw new Exception("Invalid console profile accepted"); }
            catch (InvalidDataException) { check(true, "Console only rejects non-console settings"); }
        }
        var ipConsole = IPAddress.Parse(console.Host);
        var pairing = ConsolePairing.Create(ipConsole, host);
        var restored = ConsolePairing.Parse(pairing.Code);
        check(restored.Address.Equals(ipConsole) && restored.HostPin == pin && restored.Proof.SequenceEqual(pairing.Proof),
            "Pairing code carries the selected private address, server pin and one-time proof");
        foreach (var bad in new[] { "", pairing.Code[..^1], "MyRDP1-" + Convert.ToBase64String(new byte[52]) })
        {
            try { ConsolePairing.Parse(bad); throw new Exception("Invalid pairing code accepted"); }
            catch (FormatException) { check(true, "Invalid console pairing code rejected"); }
        }
        using (var pairingLimit = new CancellationTokenSource(TimeSpan.FromSeconds(15)))
        using (var listener = new TcpListener(IPAddress.Loopback, 0))
        {
            listener.Start();
            var address = (IPEndPoint)listener.LocalEndpoint;
            var grants = new List<string>();
            var pairingServer = Task.Run(() => pairing.Serve(listener, host, ShareAccess.View, grants.Add, pairingLimit.Token));
            foreach (var wrong in new[] { ConsolePairing.Create(ipConsole, stranger), ConsolePairing.Create(ipConsole, host) })
            {
                using var badClient = new ShareViewer();
                try
                {
                    await badClient.Pair(address, stranger, wrong, pairingLimit.Token);
                    throw new Exception("Wrong pairing proof accepted");
                }
                catch (Exception ex) when (ex is AuthenticationException or IOException or SocketException)
                { check(grants.Count == 0, "Wrong host or one-time code cannot authorize a viewer"); }
            }
            using var good = new ShareViewer();
            var result = await good.Pair(address, viewer, restored, pairingLimit.Token);
            await pairingServer;
            check(result == ShareAccess.View && grants.SequenceEqual(new[] { ShareTrust.Pin(viewer) }),
                "A valid code binds exactly one viewer certificate to the host-selected permission");
        }
        var profile = new Server { Host = "server.lan", User = "demo" };
        var peer = LanPeer.FromReply(profile, "paired|10.0.0.120|" + pin + "|control");
        peer.Save(temp, profile);
        var target = LanPeer.Target(temp, profile);
        check(target.Protocol == Protocol.Companion && target.DesktopPin == pin && target.Host == peer.Address &&
              target.Sharing == "None" && target.User == "" && !target.ViewOnly, "LAN profile carries no RDP credentials or redirections");
        try { LanPeer.Target(temp, profile with { User = "different" }); throw new Exception("Stale pairing"); }
        catch (InvalidDataException) { check(true, "Pairing is bound to the saved connection and account"); }
        foreach (var ip in new[] { "127.0.0.1", "0.0.0.0", "203.0.113.1", "::1", "172.32.0.1" })
        {
            try { LanPeer.FromReply(profile, $"paired|{ip}|{pin}|control"); throw new Exception("Non-LAN target"); }
            catch (InvalidDataException) { check(true, "Reject non-private endpoint " + ip); }
        }
        check(ShareViewer.Position(400, 400, 800, 800, 1600, 900, out var center) &&
            !ShareViewer.Position(10, 10, 800, 800, 1600, 900, out _) && center.A == 32768 && center.B == 32768,
            "Letterboxing ignores margins and maps pointer positions to desktop pixels");
        check(DesktopInput.Coordinate(0, 1920, -1920, 3840) >= 32767 &&
              DesktopInput.Coordinate(65535, 1920, -1920, 3840) == 65535, "Primary desktop coordinates account for another monitor");
        check(!new ShareMessage(ShareEvent.KeyDown, 128).Valid && !new ShareMessage(ShareEvent.Down, 10).Valid &&
              !new ShareMessage((ShareEvent)200).Valid && !new ShareMessage(ShareEvent.Move, -2, 0).Valid,
              "Invalid desktop packets rejected");

        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ready = new TaskCompletionSource<IPEndPoint>(TaskCreationOptions.RunContinuationsAsynchronously);
        int opens = 0, delivered = 0, ended = 0, moves = 0;
        var server = new DesktopHost();
        int locks = 0;
        server.PrepareRdp = _ =>
        {
            if (ended != opens) throw new Exception("Lock before stream cleanup");
            ++locks;
            return ShareAccess.Locked;
        };
        var received = new System.Collections.Concurrent.ConcurrentQueue<ShareMessage>();
        var worker = Task.Run(() =>
        {
            try
            {
                server.Serve(IPAddress.Loopback, host, ShareTrust.Pin(viewer), address => ready.SetResult(address),
                    _ => Interlocked.Increment(ref opens) switch {
                        1 => ShareAccess.View, 2 => ShareAccess.Control, 3 => ShareAccess.RdpView, 4 => ShareAccess.RdpControl,
                        5 => ShareAccess.Switching, 6 => ShareAccess.Inactive, 7 => ShareAccess.Locked,
                        8 => ShareAccess.VirtualUnavailable, 13 => ShareAccess.RdpView, 14 => ShareAccess.RdpControl,
                        15 => ShareAccess.View, _ => ShareAccess.Control
                    },
                    () => {
                        if (Interlocked.Increment(ref delivered) == 15)
                        {
                            server.Source = CaptureSource.DXGI;
                            server.Sample = new CaptureSample { Stage = CaptureStage.Acquire, Failures = 5, Error = -1 };
                            throw new InvalidOperationException("Simulated display reset");
                        }
                        return delivered switch { 14 => null, 2 or 6 or 10 => Array.Empty<byte>(), _ => new byte[] { 1, 2, 3 } };
                    },
                    received.Enqueue, moving =>
                    {
                        if (moving) Interlocked.Increment(ref moves);
                        Interlocked.Increment(ref ended);
                    }, stop.Token);
            }
            catch (Exception) when (stop.IsCancellationRequested) { }
            catch (Exception ex) { ready.TrySetException(ex); throw; }
        });
        try
        {
            var endpoint = await ready.Task.WaitAsync(stop.Token);
            async Task<ShareAccess> Prepare()
            {
                using var client = new ShareViewer();
                return await client.PrepareRdp(endpoint, viewer, pin, stop.Token);
            }
            async Task Visit(X509Certificate2 device, string expected, ShareAccess? access)
            {
                using var client = new ShareViewer();
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                timeout.CancelAfter(TimeSpan.FromSeconds(5));
                int frames = 0;
                bool authenticated = false;
                try
                {
                    await client.Watch(endpoint, device, expected, mode =>
                    {
                        authenticated = true;
                        check(mode == access && client.CanControl == (access == ShareAccess.Control), "Host sets the viewer permissions");
                    }, bytes =>
                    {
                        if (bytes.Length != 3 || bytes[0] != 1) throw new Exception("Bad test picture");
                        if (++frames == 1)
                        {
                            client.Input(center);
                            client.Input(new(ShareEvent.KeyDown, 20));
                            client.Input(new(ShareEvent.Release));
                        }
                        if (frames == 3) timeout.Cancel();
                        return Task.CompletedTask;
                    }, timeout.Token);
                }
                catch (Exception ex) when (ex is IOException or SocketException or AuthenticationException or OperationCanceledException or ObjectDisposedException) { }
                if (access == null) check(!authenticated && frames == 0 && opens == 0, "Unpaired TLS endpoint cannot capture or send input");
                else check(authenticated && frames == 3, "Paired viewer receives consecutive frames without a prompt");
            }
            await Visit(stranger, pin, null);
            await Visit(viewer, ShareTrust.Pin(stranger), null);
            await Visit(viewer, pin, ShareAccess.View);
            check(received.IsEmpty, "View-only viewer does not send input");
            check(await Prepare() == ShareAccess.Decline && locks == 0, "A view-only stream cannot prepare RDP");
            await Visit(reopened, pin, ShareAccess.Control);
            check(await Prepare() == ShareAccess.Locked && await Prepare() == ShareAccess.Decline && locks == 1,
                "Only a recent pinned console controller gets one lock request after media cleanup");
            check(received.Select(p => p.Kind).SequenceEqual(new[] { ShareEvent.Move, ShareEvent.KeyDown, ShareEvent.Release }),
                "Reconnected viewer sends ordered input to the simulated host only");
            await Visit(reopened, pin, ShareAccess.RdpView);
            check(await Prepare() == ShareAccess.Decline && locks == 1, "RDP sessions never arm a console lock");
            check(opens == 3 && delivered == 12 && received.Count == 3,
                "Paired reconnect distinguishes RDP from console, skips unchanged frames and drops control when downgraded");
            using var handoff = new ShareViewer { ProtocolVersion = ShareMessage.TraceVersion };
            int pictures = 0;
            await handoff.Watch(endpoint, viewer, pin,
                access => check(access == ShareAccess.RdpControl, "Only a paired RDP controller receives a move signal"),
                _ => { ++pictures; handoff.Input(new(ShareEvent.RequestConsole)); return Task.CompletedTask; }, stop.Token);
            check(received.Last().Kind == ShareEvent.RequestConsole && !new ShareMessage(ShareEvent.RequestConsole, 1).Valid,
                "Paired RDP controller can request the host confirmation after receiving a picture");
            foreach (var expected in new[] { ShareAccess.Switching, ShareAccess.Inactive, ShareAccess.Locked, ShareAccess.VirtualUnavailable, ShareAccess.PreparingDisplay })
            {
                using var pending = new ShareViewer { ProtocolVersion = ShareMessage.TraceVersion };
                try
                {
                    await pending.Watch(endpoint, viewer, pin, _ => { }, _ => throw new Exception("Unexpected picture"), stop.Token);
                    throw new Exception("Expected unavailable desktop");
                }
                catch (DesktopNotReady unavailable)
                {
                    check(unavailable.State == expected && !pending.CanControl && received.Count == 4,
                        "Authenticated status without input or pictures · " + expected);
                    if (expected == ShareAccess.PreparingDisplay)
                        check(pending.Sample is { Stage: CaptureStage.Acquire, Failures: 5, Error: -1 },
                            "A host capture failure delivers diagnostics even without a first picture");
                }
            }
            check(pictures == 1 && !handoff.CanControl && delivered == 15 && moves == 1,
                "Move releases capture and the listener remains available while Windows changes desktops");
            await Visit(reopened, pin, ShareAccess.Control);
            check(moves == 1 && received.Count == 7, "Fresh input and frames resume after display failure on the same socket address");
            using var interrupted = new ShareViewer();
            int beforeLock = 0;
            try
            {
                await interrupted.Watch(endpoint, viewer, pin, _ => { }, _ =>
                {
                    if (++beforeLock > 1) throw new Exception("Picture after interruption");
                    server.Interrupt();
                    return Task.CompletedTask;
                }, stop.Token);
            }
            catch (Exception ex) when (ex is IOException or SocketException) { }
            check(beforeLock == 1 && !interrupted.CanControl, "Session interruption ends the live stream immediately");
            await Visit(reopened, pin, ShareAccess.Control);
            int beforeReject = delivered;
            foreach (var access in new[] { ShareAccess.RdpView, ShareAccess.RdpControl })
            {
                using var strict = new ShareViewer { ConsoleOnly = true };
                try
                {
                    await strict.Watch(endpoint, viewer, pin, _ => throw new Exception("RDP accepted"),
                        _ => throw new Exception("Unexpected RDP frame"), stop.Token);
                    throw new Exception("Expected a console-only rejection");
                }
                catch (DesktopNotReady state)
                {
                    check(state.State == access && !strict.CanControl && delivered == beforeReject,
                        "Console only rejects " + access + " before asking for frames");
                }
            }
            await TransferTests.Run(temp, server, endpoint, viewer, pin, received, check, stop.Token);
        }
        finally
        {
            stop.Cancel();
            await worker.WaitAsync(TimeSpan.FromSeconds(4));
        }
        check(ended == opens, "Disconnect releases each simulated desktop");
    }
}
