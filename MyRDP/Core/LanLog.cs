namespace MyRDP;

// Per LAN tab, including reconnects during the console move. The report is
// assembled only from typed fields. No frame data, profile or exception text.
internal sealed class LanLog : IDisposable
{
    private const int KeepFiles = 8, KeepLines = 192;
    private readonly Queue<string> lines = new();
    private readonly string header = $"MyRDP {StreamHeader.Build.ToString(3)} | Windows {Environment.OSVersion.Version} | LAN picture log (UTC)";
    private readonly string fileName = $"lan-{Guid.NewGuid():N}.log";
    private StreamWriter? writer;
    private bool closed, unavailable;
    private long nextSample, nextChange;
    private int frames, idle;
    private (CaptureSource Source, PictureState Raw, PictureState Scaled, PictureState Decoded, bool Video) last;
    private string diagnosis = "";

    internal OutputProblem Output { get; private set; }
    internal string DisplayAdvice => Output switch
    {
        OutputProblem.NoActiveTarget => "Windows has no active primary display. To keep the TV off, open Companion in RDP and choose Virtual display.",
        OutputProblem.ActiveWithoutDxgi => "Windows reports an active display, but DXGI cannot find it. Check the TV or monitor input.",
        OutputProblem.SizeMismatch => "The primary display size differs from the Windows desktop size.",
        OutputProblem.Rotated => "The primary display is rotated. Only GDI capture is available.",
        OutputProblem.NoMatch => "DXGI could not match the primary display. Check that the TV or monitor is on and showing this PC.",
        _ => ""
    };
    internal bool Available => !unavailable;
    internal string Location => unavailable ? "File unavailable. Recent events are shown below." :
        $@"%LOCALAPPDATA%\MyRDP\Diagnostics\{fileName}";
    internal string Summary => (Output == OutputProblem.None ? "" : DisplayAdvice + "\n") + $"{diagnosis}\n{Location}";
    internal string Report => header + "\n" + string.Join("\n", lines);

    internal LanLog(string folder)
    {
        try
        {
            string directory = Directory.CreateDirectory(Path.Combine(folder, "Diagnostics")).FullName;
            writer = new StreamWriter(new FileStream(Path.Combine(directory, fileName), FileMode.CreateNew,
                FileAccess.Write, FileShare.Read)) { AutoFlush = true };
            writer.WriteLine(header);
            foreach (var old in new DirectoryInfo(directory).EnumerateFiles("lan-*.log")
                .Where(f => f.Name.Length == 40 && Guid.TryParseExact(f.Name.AsSpan(4, 32), "N", out _) && f.Name != fileName)
                .OrderByDescending(f => f.LastWriteTimeUtc).Skip(KeepFiles - 1))
            {
                try { old.Delete(); } // Active writers deny deletion.
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { StopWriting(); }
        Write("LAN tab opened");
    }

    private void StopWriting()
    {
        unavailable = true;
        try { writer?.Dispose(); } catch (IOException) { }
        writer = null;
    }

    private void Write(string text)
    {
        if (closed) return;
        string line = $"{DateTime.UtcNow:yyyy-MM-dd HH:mm:ss.fff}  {text}";
        if (lines.Count >= KeepLines) lines.Dequeue();
        lines.Enqueue(line);
        if (writer == null) return;
        try
        {
            if (writer.BaseStream.Position >= 128 * 1024)
            {
                writer.BaseStream.SetLength(0);
                writer.BaseStream.Position = 0;
                writer.WriteLine(header);
                foreach (string recent in lines) writer.WriteLine(recent);
            }
            else writer.WriteLine(line);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { StopWriting(); }
    }

    internal void Connected(ShareAccess access, int protocol)
    {
        nextSample = nextChange = 0;
        last = default;
        diagnosis = "";
        Output = OutputProblem.None;
        Write($"Authenticated {access} protocol=0x{protocol:X8}" +
            (protocol == ShareMessage.TraceVersion ? "" : " | viewer only, update Companion for host samples"));
    }

    internal void Moving() => Write("Move to console requested, awaiting fresh desktop");
    internal void Wake() => Write("Wake display requested by viewer");
    internal void Options(bool hardware, bool fast) => Write($"Requested {(hardware ? "H.264" : "JPEG")} at {(fast ? 60 : 30)} fps");
    internal void Fallback(bool decodeFailed) => Write(decodeFailed ? "H.264 decoder failed, requesting JPEG" : "H.264 stayed black, requesting JPEG");
    internal void Failed(Exception error) => Write(error is DesktopNotReady state ? $"Desktop unavailable: {state.State}" :
        $"Connection interrupted HRESULT=0x{error.HResult:X8}");

    internal void Frame(ShareViewer viewer, int bytes, PictureState decoded = PictureState.Unknown, int width = 0, int height = 0)
    {
        if (closed) return;
        if (bytes > 0) frames++;
        if (bytes == 0) idle++;
        var host = viewer.Sample.GetValueOrDefault();
        // Only the first GDI frame carries the preceding DXGI failure. Keep the
        // finding through black frames, but clear it on recovery before log throttling.
        var previous = Output;
        if (viewer.Source != CaptureSource.GDI || !host.Flags.HasFlag(CaptureFlags.Console) ||
            host.Raw != PictureState.Blank || decoded is PictureState.Visible or PictureState.Masked)
            Output = OutputProblem.None;
        else if (host.Stage != CaptureStage.None || (host.Flags & (CaptureFlags.Opened | CaptureFlags.DisplayChanged)) != 0)
            Output = host.Output;
        var key = (viewer.Source, host.Raw, host.Scaled, decoded, viewer.Media.Width != 0);
        long now = Environment.TickCount64;
        // A single black frame followed by unchanged heartbeats is sufficient
        // to reproduce the bug. Keep it even inside the normal sampling period.
        bool firstBlack = decoded == PictureState.Blank && last.Decoded != PictureState.Blank;
        bool important = firstBlack || previous != Output || bytes < 0 || host.Failures > 0 ||
            (host.Flags & (CaptureFlags.WakeRequested | CaptureFlags.DisplayChanged | CaptureFlags.Retry | CaptureFlags.Opened)) != 0;
        if (!important && now < nextSample && (bytes == 0 || key == last || now < nextChange)) return;
        nextSample = now + 5000;
        nextChange = now + 250;
        if (bytes > 0) last = key;
        string output = bytes < 0 ? "capture unavailable" : bytes == 0 ? "unchanged" :
            $"{(viewer.Media.Width == 0 ? "JPEG" : "H.264")} {width}x{height} bytes={bytes} decoded={decoded}";
        string detail = viewer.Sample == null ? "no host sample" :
            $"{host.Width}x{host.Height} monitors={host.Monitors} flags=[{host.Flags}] raw={host.Raw} scaled={host.Scaled} hostMs={host.Milliseconds}";
        if (host.Stage != CaptureStage.None)
            detail += $" failures={host.Failures} last={host.Stage} code=0x{host.Error:X8}";
        if (host.Output != OutputProblem.None) detail += $" output={host.Output}";
        if (host.Flags.HasFlag(CaptureFlags.WakeRequested))
            detail += host.Flags.HasFlag(CaptureFlags.WakeSkipped) ? " wake=skipped" :
                host.Flags.HasFlag(CaptureFlags.WakeAccepted) ? " wake=accepted" : " wake=failed";
        if (bytes != 0)
            diagnosis = bytes < 0 ? $"Host capture unavailable at {host.Stage}." :
                viewer.Sample == null ? "Update Companion to 0.4.3 or later for host diagnostics." :
                host.Raw == PictureState.Masked ? "Windows reports masked content." :
                host.Raw == PictureState.Blank ? $"The {viewer.Source} capture sampled black before resizing." :
                host.Scaled == PictureState.Blank ? "The host picture was black after resizing." :
                decoded == PictureState.Blank ? "The viewer decoded a black picture." : "The decoded picture contains visible pixels.";
        Write($"Companion={viewer.HostVersion?.ToString() ?? "unknown"} {viewer.Source} {detail} | {output} frames={frames} idle={idle}");
    }

    public void Dispose()
    {
        if (closed) return;
        Write($"LAN tab ended frames={frames} idle={idle}");
        closed = true;
        try { writer?.Dispose(); } catch (IOException) { unavailable = true; }
        writer = null;
    }
}
