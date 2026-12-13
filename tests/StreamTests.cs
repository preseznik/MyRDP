using System.Diagnostics;
using System.Net;
using MyRDP;

internal static class StreamTests
{
    internal static async Task Run(string temp, Action<bool, string> check, bool requireGpu)
    {
        var opaque = new byte[128 * 72 * 4];
        for (int i = 3; i < opaque.Length; i += 4) opaque[i] = 255;
        opaque[516] = 255;
        check(LanPlayback.Blank(opaque, 128, 72), "Opaque black and a few bright pixels do not qualify as a desktop");
        Array.Fill(opaque, (byte)32);
        check(!LanPlayback.Blank(opaque, 128, 72), "A dark gray image remains valid video");
        var recovery = new CaptureRecovery();
        bool black = false;
        using (var picture = new DesktopCapture(new(1600, 900), bitmap =>
        {
            using var g = Graphics.FromImage(bitmap);
            g.Clear(black ? Color.Black : Color.Teal);
            if (black) g.FillPolygon(Brushes.White, new Point[] { new(621, 4), new(621, 29), new(637, 22) });
        }))
        {
            picture.Frame(default, trace: true);
            check(picture.Raw == PictureState.Visible && picture.Scaled == PictureState.Visible &&
                !recovery.Retry(CaptureSource.DXGI, picture.Blank, 0), "Raw and resized picture diagnostics identify a visible first frame");
            black = true;
            for (int i = 0; i < 15; i++)
            {
                picture.Frame(default, trace: true);
                if (picture.Raw != PictureState.Blank || picture.Scaled != PictureState.Blank) throw new Exception("Wrong black capture sample");
                if (!picture.Blank || recovery.Retry(CaptureSource.DXGI, picture.Blank, 500 + i * 83))
                    throw new Exception("Cursor-only frames must remain blank during the grace period");
            }
            check(recovery.Retry(CaptureSource.DXGI, picture.Blank, 1700), "Cursor-only JPEG at 12 fps restarts capture after 1.2 seconds");
            check(!recovery.Retry(CaptureSource.GDI, picture.Blank, 4699) && recovery.Retry(CaptureSource.GDI, picture.Blank, 4700),
                "A blank alternate source can return to fresh duplication even with idle heartbeats");
            black = false;
            using var bytes = new MemoryStream(picture.Frame(default));
            using var jpeg = new Bitmap(bytes);
            check(!picture.Blank && !recovery.Retry(picture.Source, picture.Blank, 5000) && jpeg.GetPixel(800, 450).G > 100,
                "Recovered GDI fixture sends a visible JPEG and resets the retry delay");
        }
        check(!recovery.Retry(CaptureSource.DXGI, true, 6000) && !recovery.Retry(CaptureSource.DXGI, false, 6800) &&
            !recovery.Retry(CaptureSource.DXGI, true, 7300), "Short black transitions do not accumulate");
        check(!recovery.Retry(CaptureSource.Masked, true, 16000) && !recovery.Retry(CaptureSource.Masked, true, 26000),
            "Windows-masked frames never trigger an alternate capture path");
        check(!recovery.Retry(CaptureSource.GDI, true, 0) && recovery.Retry(CaptureSource.GDI, true, 1200) &&
            !recovery.Retry(CaptureSource.GDI, true, 1250, OutputProblem.NoActiveTarget) &&
            recovery.Retry(CaptureSource.GDI, true, 4200) &&
            !recovery.Retry(CaptureSource.GDI, true, 4250, OutputProblem.NoActiveTarget) &&
            !recovery.Retry(CaptureSource.GDI, true, 7199) && recovery.Retry(CaptureSource.GDI, true, 7200),
            "A missing output is rechecked every three seconds even when later blank frames carry no error");
        check(!recovery.Retry(CaptureSource.DXGI, true, 10200) && recovery.Retry(CaptureSource.DXGI, true, 22200),
            "Returning to DXGI restores the normal backoff for a black scene");
        check(!new ShareMessage(ShareEvent.WakeDisplay, 1).Valid && !new ShareMessage(ShareEvent.WakeDisplay, 0, 1).Valid,
            "Display wake accepts no parameters");
        var sample = new CaptureSample { Width = 3840, Height = 2160, Monitors = 2,
            Flags = CaptureFlags.Console | CaptureFlags.Opened, Raw = PictureState.Visible, Scaled = PictureState.Blank,
            Milliseconds = 85, Failures = 3, Stage = CaptureStage.DuplicateOutput, Error = unchecked((int)0x887A0026) };
        var packet = default(StreamHeader).Encode(63, CaptureSource.GDI, sample);
        check(CaptureSample.Read(packet, 20).Equals(sample) && default(StreamHeader).Encode(63, CaptureSource.GDI).Length == 20,
            "Fixed-size capture diagnostics round trip without changing older headers");
        packet[26] = 77;
        try { CaptureSample.Read(packet, 20); throw new Exception("Invalid picture status accepted"); }
        catch (InvalidDataException) { check(true, "Reject unknown diagnostic states before logging"); }
        try { CaptureSample.Read(packet[..^1], 20); throw new Exception("Truncated sample accepted"); }
        catch (InvalidDataException) { check(true, "Reject partial capture diagnostics"); }
        foreach (var (code, problem) in new[] {
            (0x887A0002u, OutputProblem.NoMatch), (0x80040401u, OutputProblem.NoActiveTarget),
            (0x80040402u, OutputProblem.SizeMismatch), (0x80040403u, OutputProblem.Rotated),
            (0x80040404u, OutputProblem.ActiveWithoutDxgi), (0x80070005u, OutputProblem.None) })
        {
            sample.Error = unchecked((int)code);
            sample.Stage = CaptureStage.FindOutput;
            var read = CaptureSample.Read(default(StreamHeader).Encode(63, CaptureSource.GDI, sample), 20);
            var output = read.Output;
            read.Stage = CaptureStage.Acquire;
            check(output == problem && read.Output == OutputProblem.None,
                $"Only classify FindOutput 0x{code:X8} as {problem}");
        }
        string logs = Path.Combine(temp, "Diagnostics");
        Directory.CreateDirectory(logs);
        string unrelated = Path.Combine(logs, "lan-notes.log");
        File.WriteAllText(unrelated, "untouched");
        for (int i = 0; i < 10; i++)
        {
            using var log = new LanLog(temp);
            log.Connected(ShareAccess.Control, ShareMessage.TraceVersion);
            log.Failed(new IOException("sensitive exception detail"));
            if (i == 9) for (int n = 0; n < 2200; n++) log.Wake();
        }
        var files = new DirectoryInfo(logs).GetFiles("lan-*.log");
        check(files.Length == 9 && File.ReadAllText(unrelated) == "untouched" &&
            files.All(f => f.Length <= 132000 && !File.ReadAllText(f.FullName).Contains("sensitive exception detail")),
            "Bound diagnostic file size and retention, preserve unrelated files and omit exception text");
        using (var blocked = new LanLog(unrelated))
        {
            blocked.Wake();
            check(!blocked.Available && blocked.Report.Contains("Wake display requested"), "Report stays available when local logging fails");
        }
        int locks = 0, states = 0;
        bool RequestLock() { ++locks; return true; }
        check(ConsoleHandoff.PrepareRdp(ShareAccess.View, () => true, () => null, RequestLock, default) == ShareAccess.Decline &&
            ConsoleHandoff.PrepareRdp(ShareAccess.Control, () => false, () => null, RequestLock, default) == ShareAccess.Decline &&
            ConsoleHandoff.PrepareRdp(ShareAccess.Control, () => true, () => ShareAccess.Inactive, RequestLock, default) == ShareAccess.Inactive &&
            locks == 0, "Never lock on view-only, inactive or changed desktops");
        check(ConsoleHandoff.PrepareRdp(ShareAccess.Control, () => true, () => null, () => false, default) == ShareAccess.Unverified,
            "Rejected lock does not authorize RDP return");
        check(ConsoleHandoff.PrepareRdp(ShareAccess.Control, () => true, () => ++states < 3 ? null : ShareAccess.Locked,
            RequestLock, default) == ShareAccess.Locked && states == 3 && locks == 1, "Wait for a Windows lock confirmation, not just request acceptance");
        foreach (var (w, h, count) in new[] { (0, 900, 0), (1602, 900, 4), (1600, 901, 4), (15, 16, 0),
            (33, 16, 0), (0, 0, -3), (0, 0, 2), (0, 0, StreamHeader.MaxAudio + 4) })
        {
            try { _ = new StreamHeader(w, h, count); throw new Exception("Invalid stream header accepted"); }
            catch (InvalidDataException) { check(true, $"Reject invalid media dimensions or PCM length ({w}, {h}, {count})"); }
        }
        check(!new ShareMessage(ShareEvent.Frame, 8).Valid && !new ShareMessage(ShareEvent.Frame, 1, 1).Valid,
            "Reject unknown streaming features");
        var packets = new List<ShareMessage>();
        var pad = new LanGamepad(packets.Add);
        pad.Update(new() { X = 1000, Y = -800, LeftTrigger = 30 });
        check(packets.Count == 0, "Controller dead zone ignores stick drift and resting triggers");
        pad.Update(new() { X = -24000, RightTrigger = 100, Buttons = 4 });
        pad.Key(0x48, true, true);
        pad.Update(new() { X = -24000 });
        pad.Update(default);
        check(packets.Select(x => (x.Kind, x.A, x.B)).SequenceEqual(new[] { (ShareEvent.KeyDown, 72, 1),
            (ShareEvent.KeyDown, 75, 1), (ShareEvent.KeyUp, 75, 1) }), "Pad disconnect preserves a held keyboard arrow");
        pad.Key(0x48, true, false);
        pad.Update(new() { Buttons = 0x1000 });
        pad.Reset();
        pad.Update(default);
        check(packets.Count == 5 && packets[3].Kind == ShareEvent.KeyUp && packets[4].A == 28, "Reset clears gamepad and keyboard ownership");
        using var playback = new LanPlayback();
        playback.Sound(StreamHeader.NotShared, []);
        check(playback.SoundStatus.Contains("Companion"), "Withheld host sound never opens a playback device");
        playback.Mute();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var host = ShareTrust.Identity(Path.Combine(temp, "host"), false);
        using var viewer = ShareTrust.Identity(Path.Combine(temp, "viewer"), false);
        var ready = new TaskCompletionSource<IPEndPoint>(TaskCreationOptions.RunContinuationsAsynchronously);
        var released = new ManualResetEventSlim();
        var server = new DesktopHost();
        int produced = 0, received = 0, sounds = 0;
        var clock = new Stopwatch();
        var worker = Task.Run(() =>
        {
            using var media = requireGpu ? new HostMedia() : null;
            using var capture = requireGpu ? new DesktopCapture(new(1600, 900), bitmap =>
            {
                using var surface = Graphics.FromImage(bitmap);
                surface.Clear(produced % 2 == 0 ? Color.Teal : Color.OrangeRed);
            }) : null;
            byte[] Generate()
            {
                ++produced;
                if (produced == 2 && !released.Wait(2500)) throw new Exception("Input blocked behind capture");
                if (!server.Requested.HasFlag(StreamOptions.Sound)) throw new Exception("Missing sound request");
                var picture = capture?.Frame(stop.Token, media, true) ?? (produced == 2 ? [] : new byte[] { 1, 2, 3 });
                var format = media?.Header(server.Audio, true, false) ?? default;
                if (requireGpu && (format.Width == 0 || format.Audio != StreamHeader.NotShared))
                    throw new Exception("Hardware H.264 required with audio withheld");
                server.Media = new(format.Width, format.Height, 1920);
                server.Audio[0] = (byte)produced;
                return picture;
            }
            try
            {
                server.Serve(IPAddress.Loopback, host, ShareTrust.Pin(viewer), p => ready.SetResult(p),
                    _ => ShareAccess.Control, Generate, p => { if (p.Kind == ShareEvent.Release) released.Set(); },
                    _ => { }, stop.Token);
            }
            catch (Exception) when (stop.IsCancellationRequested) { }
        });
        using var client = new ShareViewer { ProtocolVersion = ShareMessage.StreamVersion,
            Options = StreamOptions.Sound | StreamOptions.Fast | StreamOptions.Hardware,
            Sound = (length, audio) =>
            {
                if (length != 1920 || audio.Length != 1920 || audio[0] != ++sounds) throw new Exception("PCM order");
            }
        };
        try
        {
            var endpoint = await ready.Task.WaitAsync(stop.Token);
            await client.Watch(endpoint, viewer, ShareTrust.Pin(host), _ => { }, async bytes =>
            {
                if (++received == 1)
                {
                    await Task.Delay(50);
                    client.Input(new(ShareEvent.Release));
                }
                if (requireGpu)
                {
                    var rgb = playback.Decode(client.Media, bytes) ?? throw new Exception("H.264 decode failed");
                    int pixel = 4 * (1600 * 450 + 800);
                    if (rgb.Length != 1600 * 900 * 4 || (rgb[pixel+2] > 170) != (received % 2 == 1))
                        throw new Exception("Wrong decoded color");
                }
                if (received == 5) clock.Start();
                if (received == (requireGpu ? 65 : 7)) { clock.Stop(); stop.Cancel(); }
            }, stop.Token);
        }
        catch (Exception ex) when (stop.IsCancellationRequested && ex is IOException or OperationCanceledException or ObjectDisposedException) { }
        finally
        {
            stop.Cancel();
            await worker.WaitAsync(TimeSpan.FromSeconds(4));
            released.Dispose();
        }
        check(received == (requireGpu ? 65 : 7) && sounds == received + (requireGpu ? 0 : 1),
            "Pinned stream carries ordered PCM, including with unchanged video, and handles input during capture");
        if (requireGpu) check(true, $"Generated 1600x900 GPU H.264 over TLS, 60 frames at {60 / clock.Elapsed.TotalSeconds:F1} fps including CPU decode");
    }
}
