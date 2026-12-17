using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace MyRDP;

internal sealed partial class Companion
{
    [DllImport("user32.dll")] private static extern bool RegisterHotKey(IntPtr hwnd, int id, uint modifiers, int key);
    [DllImport("user32.dll")] private static extern bool UnregisterHotKey(IntPtr hwnd, int id);
    [DllImport("kernel32.dll")] private static extern uint SetThreadExecutionState(uint flags);
    private readonly Label lanStatus = new() { Dock = DockStyle.Bottom, Height = 50, UseMnemonic = false };
    private readonly Button toggleLan = new() { Text = "Pause LAN", AutoSize = true };
    private readonly Button forget = new() { Text = "Forget viewer", AutoSize = true };
    private readonly Button virtualDisplay = new() { Text = "Virtual display…", AutoSize = true };
    private CancellationTokenSource? lan;
    private CancellationTokenSource? pairing;
    private CancellationTokenSource? consoleMove;
    private readonly DesktopHost desktopHost = new();
    private int desktopGeneration;
    private int displayRevision;
    private bool lanPaused, resumeLan, hotkey;
    private volatile bool shareSound;
    private readonly CheckBox soundPermission = new() { Dock = DockStyle.Bottom, Height = 34,
        Text = "Allow LAN viewer to hear system sound until I close this app" };
    private Form? liveNotice;
    private string CompanionTitle => $"MyRDP Companion {StreamHeader.Build.ToString(3)}" + (administrator ? " · Administrator" : "");

    private void Sharing(bool active, Action? requestConsole = null, bool virtualScreen = false)
    {
        liveNotice?.Dispose();
        liveNotice = null;
        Text = CompanionTitle + (active ? " · Sharing desktop" : "");
        if (!active) return;
        liveNotice = new SharingNotice(PauseLan, requestConsole, virtualScreen);
        liveNotice.Show();
    }

    private async Task MoveToConsole(CancellationToken token)
    {
        if (token.IsCancellationRequested || closing || paused || lanPaused) return;
        // Drain the old RDP virtual channel before asking Windows to switch
        // transports. A timed read can take up to 500 ms to finish.
        restart = false;
        current?.Cancel();
        for (int i = 0; current != null && i < 40 && !token.IsCancellationRequested; i++) await Task.Delay(50);
        if (token.IsCancellationRequested || closing || paused || lanPaused) return;
        if (current != null) throw new InvalidOperationException("The RDP tools channel is still closing. Retry the move.");
        UpdateLan("Confirm the move in your RDP tab. The LAN viewer will reconnect.");
        if (administrator) { ConsoleHandoff.ConfirmAndMove(token); return; }
        try
        {
            // Elevate only the interactive one-shot dialog, never the sharing server.
            var id = Guid.NewGuid();
            using var pending = new EventWaitHandle(false, EventResetMode.ManualReset, ConsoleHandoff.EventName(id));
            using var cancel = token.Register(() => pending.Set());
            using var prompt = Process.Start(new ProcessStartInfo(Application.ExecutablePath, ConsoleHandoff.Argument + " " + id.ToString("N"))
                { UseShellExecute = true, Verb = "runas" });
            if (prompt != null) await Task.Run(() => prompt.WaitForExit());
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223) { } // UAC cancelled
    }

    private string DesktopInfo()
    {
        string prefix = "lan|" + StreamHeader.Build.ToString(3) + "|";
        if (!LanPairing.Paired) return prefix + "none";
        try
        {
            var grant = LanPairing.Read();
            if (lanPaused) return prefix + "paused";
            if (grant.Access == ShareAccess.View) return prefix + "view";
            var driver = VirtualDisplay.Selected(LanPairing.Folder, grant.Pin, grant.Access);
            return prefix + (driver == VirtualDisplay.Driver.Missing ? "off" : "on");
        }
        catch (Exception ex) when (ex is System.IO.IOException or System.IO.InvalidDataException or
            UnauthorizedAccessException or System.Security.Cryptography.CryptographicException) { return prefix + "unknown"; }
    }

    private void AddLanControls()
    {
        var pair = new Button { Dock = DockStyle.Bottom, Height = 36, Text = "Pair console…" };
        pair.Click += async (_, _) => await PairConsole();
        Height += soundPermission.Height + pair.Height;
        soundPermission.CheckedChanged += (_, _) => shareSound = soundPermission.Checked;
        Controls.Add(soundPermission);
        Controls.Add(pair);
        Controls.Add(lanStatus);
        Controls.Add(new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 44, Controls = { toggleLan, forget, virtualDisplay } });
        virtualDisplay.Click += async (_, _) =>
        {
            virtualDisplay.Enabled = false;
            await VirtualDisplayDialog.Show(this, () => liveNotice != null);
            if (!closing) virtualDisplay.Enabled = true;
        };
        toggleLan.Click += (_, _) =>
        {
            if (lan != null && !lan.IsCancellationRequested) PauseLan();
            else { lanPaused = false; StartLan(); }
        };
        forget.Click += (_, _) =>
        {
            soundPermission.Checked = false;
            PauseLan();
            try { LanPairing.Forget(); VirtualDisplay.Select(LanPairing.Folder, "", VirtualDisplay.Driver.Missing); UpdateLan(); }
            catch (Exception) { lanStatus.Text = "LAN paused. Could not remove pairing. Check your user folder."; }
        };
        UpdateLan();
    }

    private async Task PairConsole()
    {
        if (pairing != null || closing) return;
        if (!watching || paused || !DesktopInput.AtConsole || ConsoleHandoff.Availability() != null || liveNotice != null)
        {
            MessageBox.Show(this, "Open Companion on the unlocked physical console. Resume tools and end any active sharing first.", Text);
            return;
        }
        bool resume = lan != null && !lanPaused;
        using var request = new CancellationTokenSource();
        pairing = request;
        try
        {
            StopLan();
            while (lan != null) await Task.Delay(50, request.Token);
            using var dialog = new ConsolePairDialog(administrator, LanPairing.Paired, LanPairing.Addresses());
            if (await dialog.Pair(this, request))
            {
                soundPermission.Checked = false;
                lanPaused = false;
                resume = true;
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception) { if (!closing) MessageBox.Show(this, "Pairing failed. Check the LAN address and try again.", Text); }
        finally
        {
            pairing = null;
            if (resume && !closing) StartLan();
        }
    }

    private string PairViewer(string pin, CancellationToken token) => (string)Invoke(new Func<string>(() =>
    {
        if (token.IsCancellationRequested || !watching || closing || paused || pairing != null) return "declined";
        try
        {
            WindowState = FormWindowState.Normal;
            var result = LanPairing.Configure(this, pin, administrator, token);
            if (result.StartsWith("paired|", StringComparison.Ordinal))
            {
                soundPermission.Checked = false;
                StopLan();
                lanPaused = false;
                StartLan();
            }
            return result;
        }
        catch (Exception) { return "failed"; }
    }));

    private void UpdateLan(string? message = null)
    {
        bool paired = LanPairing.Paired;
        soundPermission.Enabled = paired;
        forget.Enabled = toggleLan.Enabled = paired;
        toggleLan.Text = lan != null && !lan.IsCancellationRequested ? "Pause LAN" : "Resume LAN";
        lanStatus.Text = !paired ? "Choose Pair console here or pair from MyRDP → Tools." : message ?? "Console sharing paused.";
    }

    private void StopLan()
    {
        resumeLan = false;
        lan?.Cancel();
        if (hotkey) { UnregisterHotKey(Handle, 1); hotkey = false; }
        InterruptLan();
        UpdateLan();
    }

    private void InterruptLan()
    {
        Interlocked.Increment(ref desktopGeneration);
        consoleMove?.Cancel();
        desktopHost.Interrupt();
        Sharing(false);
        UpdateLan("Desktop changed. Waiting for the paired viewer.");
    }

    private void PauseLan()
    {
        lanPaused = true;
        StopLan();
    }

    private async void StartLan(ConsoleSetup? setup = null)
    {
        if (closing || paused || !watching || lanPaused || pairing != null || setup == null && !LanPairing.Paired) return;
        if (lan != null) { resumeLan = lan.IsCancellationRequested; return; }
        using var request = new CancellationTokenSource();
        lan = request;
        var token = request.Token;
        string? failure = null;
        try
        {
            var grant = setup?.Grant ?? LanPairing.Read();
            var clipboardOwner = Handle;
            hotkey = RegisterHotKey(Handle, 1, 3, (int)Keys.F9);
            if (!hotkey) throw new InvalidOperationException("Free Ctrl+Alt+F9 and select Resume LAN.");
            string ready = $"LAN · {grant.Address}:{ShareTrust.Port} · {grant.Access}\nViewer {grant.Pin.Substring(0, 16)} · Ctrl+Alt+F9 pauses";
            void ReportLan(string text, bool active, Action? requestConsole = null, bool virtualScreen = false)
            {
                if (token.IsCancellationRequested) return;
                BeginInvoke(new Action(() =>
                {
                    if (token.IsCancellationRequested) return;
                    UpdateLan(text);
                    Sharing(active, requestConsole, virtualScreen);
                }));
            }
            await Task.Run(() =>
            {
                using var cert = ShareTrust.Identity(LanPairing.Folder, false);
                DesktopInput? input = null;
                VirtualDisplay? display = null;
                string? displayError = null;
                DesktopCapture? capture = null;
                HostMedia? media = null;
                int moving = 0, generation = 0, confirming = 0, wakeDisplay = 0;
                int seenDisplay = 0;
                bool sentFrame = false;
                bool encodingVideo = false;
                var elapsed = Stopwatch.StartNew();
                var recovery = new CaptureRecovery();
                bool tryGdi = false;
                void CheckSession()
                {
                    token.ThrowIfCancellationRequested();
                    if (generation != Volatile.Read(ref desktopGeneration)) throw new System.IO.IOException("Windows changed sessions.");
                    input!.Check();
                }
                ShareAccess Open(IPAddress peer)
                {
                    token.ThrowIfCancellationRequested();
                    if (Volatile.Read(ref confirming) != 0) return ShareAccess.Switching;
                    generation = Volatile.Read(ref desktopGeneration);
                    seenDisplay = Volatile.Read(ref displayRevision);
                    if (ConsoleHandoff.Availability() is { } problem) return problem;
                    Interlocked.Exchange(ref moving, 0);
                    Interlocked.Exchange(ref wakeDisplay, 0);
                    sentFrame = false;
                    encodingVideo = false;
                    recovery = new CaptureRecovery();
                    tryGdi = false;
                    input = new DesktopInput();
                    try { CheckSession(); }
                    catch (System.IO.IOException) { return ShareAccess.Unverified; }
                    var access = DesktopInput.AtConsole ? grant.Access :
                        grant.Access == ShareAccess.Control ? ShareAccess.RdpControl : ShareAccess.RdpView;
                    if (access == ShareAccess.Control)
                    {
                        try
                        {
                            var driver = VirtualDisplay.Selected(LanPairing.Folder, grant.Pin, access);
                            if (driver != VirtualDisplay.Driver.Missing)
                            {
                                display = new VirtualDisplay();
                                int error = display.Activate(driver, () =>
                                {
                                    CheckSession();
                                    return DesktopInput.AtConsole && ConsoleHandoff.Availability() == null;
                                }, token);
                                if (error != 0) throw new Win32Exception(error);
                                CheckSession();
                                input.UpdateDisplay();
                            }
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            displayError = "Virtual display unavailable. " + ex.Message;
                            return ShareAccess.VirtualUnavailable;
                        }
                    }
                    if (input.Size.Width <= 0 || input.Size.Height <= 0) return ShareAccess.PreparingDisplay;
                    ReportLan($"Sharing with {peer} · {grant.Access}\nCtrl+Alt+F9 pauses LAN access", true,
                        access == ShareAccess.RdpControl ? () => Interlocked.Exchange(ref moving, 1) : null, display != null);
                    return access;
                }
                void CopyConsole(System.Drawing.Bitmap target)
                {
                    // This path is only for the signed-in, unlocked console after
                    // DXGI failed or stayed black. Check both sides of the copy.
                    if (!DesktopInput.AtConsole || ConsoleHandoff.Availability() != null)
                        throw new System.IO.IOException("The console is unavailable.");
                    CheckSession();
                    using var graphics = System.Drawing.Graphics.FromImage(target);
                    try { graphics.CopyFromScreen(0, 0, 0, 0, target.Size); }
                    catch (Win32Exception error) { throw new CaptureFailure(CaptureStage.CopyFromScreen, error.NativeErrorCode); }
                    CheckSession();
                    if (!DesktopInput.AtConsole || ConsoleHandoff.Availability() != null)
                        throw new System.IO.IOException("The console is unavailable.");
                }
                byte[]? NextFrame()
                {
                    ref var sample = ref desktopHost.Sample;
                    long started = elapsed.ElapsedMilliseconds;
                    if (desktopHost.Tracing)
                    {
                        sample.Monitors = (byte)Math.Min(255, SystemInformation.MonitorCount);
                        if (DesktopInput.AtConsole) sample.Flags |= CaptureFlags.Console;
                        if (SystemInformation.TerminalServerSession) sample.Flags |= CaptureFlags.RemoteFlag;
                    }
                    // Entering exclusive full screen can invalidate duplication
                    // even if the primary monitor kept the same resolution.
                    for (int attempt = 0; ; attempt++)
                    {
                        CheckSession();
                        if (Interlocked.Exchange(ref wakeDisplay, 0) != 0)
                        {
                            sample.Flags |= CaptureFlags.WakeRequested;
                            if (capture is { Blank: true } && DesktopInput.AtConsole && ConsoleHandoff.Availability() == null)
                            {
                                // Request acceptance does not prove that the monitor woke.
                                if (SetThreadExecutionState(0x00000002) != 0) sample.Flags |= CaptureFlags.WakeAccepted;
                                capture.Dispose();
                                capture = null;
                                recovery = new CaptureRecovery();
                            }
                            else sample.Flags |= CaptureFlags.WakeSkipped;
                        }
                        var options = desktopHost.Requested;
                        bool hardware = (options & StreamOptions.Hardware) != 0;
                        // A codec fallback must not recompress a cached black DXGI surface.
                        // HDMI can return at exactly the old resolution. Reopen even then.
                        int revision = Volatile.Read(ref displayRevision);
                        bool changed = input!.DisplayChanged || revision != seenDisplay;
                        if (changed)
                        {
                            if (display != null && !display.IsPrimary)
                                throw new System.IO.IOException("The virtual display is no longer primary.");
                            seenDisplay = revision;
                            sample.Flags |= CaptureFlags.DisplayChanged;
                            recovery = new CaptureRecovery();
                            tryGdi = false;
                        }
                        if (changed || encodingVideo && !hardware) { capture?.Dispose(); capture = null; }
                        encodingVideo = hardware;
                        try
                        {
                            if (capture == null)
                            {
                                lock (input) input.UpdateDisplay();
                                bool copy = (tryGdi || attempt >= 3) && DesktopInput.AtConsole;
                                tryGdi = false;
                                desktopHost.Source = copy ? CaptureSource.GDI : CaptureSource.DXGI;
                                sample.Width = (ushort)input.Size.Width;
                                sample.Height = (ushort)input.Size.Height;
                                capture = new DesktopCapture(input.Size, copy ? CopyConsole : null);
                                sample.Flags |= CaptureFlags.Opened;
                            }
                            if (options != StreamOptions.None) media ??= new HostMedia();
                            var bytes = capture.Frame(token, media, hardware, desktopHost.Tracing);
                            desktopHost.Source = capture.Source;
                            sample.Width = (ushort)input.Size.Width;
                            sample.Height = (ushort)input.Size.Height;
                            sample.Raw = capture.Raw;
                            sample.Scaled = capture.Scaled;
                            sample.Milliseconds = (ushort)Math.Min(ushort.MaxValue, elapsed.ElapsedMilliseconds - started);
                            if (DesktopInput.AtConsole && recovery.Retry(capture.Source, capture.Blank, elapsed.ElapsedMilliseconds, sample.Output))
                            {
                                sample.Flags |= CaptureFlags.Retry;
                                tryGdi = capture.Source == CaptureSource.DXGI;
                                capture.Dispose();
                                capture = null;
                            }
                            if (media != null)
                                desktopHost.Media = media.Header(desktopHost.Audio,
                                    (options & StreamOptions.Sound) != 0, shareSound && DesktopInput.AtConsole);
                            CheckSession();
                            if (desktopHost.Media.Audio > 0 && !shareSound)
                                desktopHost.Media = media!.Header(desktopHost.Audio, true, false);
                            if (sentFrame && Volatile.Read(ref moving) != 0) return null;
                            sentFrame = true;
                            return bytes;
                        }
                        catch (Exception ex) when (ex is InvalidOperationException or ExternalException or ArgumentException)
                        {
                            sample.Failures++;
                            sample.Stage = ex is CaptureFailure captureFailure ? captureFailure.Stage :
                                capture == null ? CaptureStage.OpenCapture : CaptureStage.ProcessFrame;
                            sample.Error = ex.HResult;
                            sample.Milliseconds = (ushort)Math.Min(ushort.MaxValue, elapsed.ElapsedMilliseconds - started);
                            capture?.Dispose();
                            capture = null;
                            if (attempt >= 4) throw new InvalidOperationException("Display capture unavailable.", ex);
                            // Do not wait for three identical first-frame timeouts on a headless console.
                            if (sample.Stage is CaptureStage.FirstFrameTimeout or CaptureStage.FindOutput && DesktopInput.AtConsole)
                            {
                                tryGdi = true;
                                continue;
                            }
                            token.WaitHandle.WaitOne(250);
                        }
                    }
                }
                void End(bool move)
                {
                    if (input == null) return;
                    input.Dispose();
                    capture?.Dispose();
                    media?.Dispose();
                    media = null;
                    input = null;
                    capture = null;
                    if (display != null)
                    {
                        int restore = display.Restore();
                        display.Dispose();
                        display = null;
                        if (restore != 0) displayError = $"Virtual display layout changed. Check Windows display settings ({restore}).";
                    }
                    ReportLan(displayError ?? ready, false);
                    displayError = null;
                    if (!move || token.IsCancellationRequested) return;
                    int requested = generation;
                    Volatile.Write(ref confirming, 1);
                    BeginInvoke(new Action(async () =>
                    {
                        try
                        {
                            if (token.IsCancellationRequested || requested != desktopGeneration) return;
                            using var operation = CancellationTokenSource.CreateLinkedTokenSource(token);
                            consoleMove = operation;
                            await MoveToConsole(operation.Token);
                            // The switch request returns before WTS notifies the
                            // window. Hold off reopening Tools during that gap.
                            for (int i = 0; i < 40 && !operation.IsCancellationRequested && !DesktopInput.AtConsole; i++)
                                await Task.Delay(50);
                            if (!token.IsCancellationRequested) UpdateLan(ready);
                        }
                        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or UnauthorizedAccessException)
                        {
                            if (!token.IsCancellationRequested) UpdateLan("Could not open the confirmation. " + ex.Message);
                        }
                        finally
                        {
                            consoleMove = null;
                            Volatile.Write(ref confirming, 0);
                            if (!token.IsCancellationRequested && requested == desktopGeneration && !DesktopInput.AtConsole)
                                StartSession();
                        }
                    }));
                }
                desktopHost.PrepareRdp = stop => ConsoleHandoff.PrepareRdp(grant.Access,
                    () => generation == Volatile.Read(ref desktopGeneration) && Volatile.Read(ref confirming) == 0, stop);
                void Apply(ShareMessage packet)
                {
                    CheckSession();
                    if (packet.Kind == ShareEvent.WakeDisplay) Interlocked.Exchange(ref wakeDisplay, 1);
                    else if (packet.Kind == ShareEvent.RequestConsole) Interlocked.Exchange(ref moving, 1);
                    else lock (input!) input.Apply(packet);
                }
                desktopHost.Transfer = (op, data) => ConsoleClipboard.Serve(op, data, clipboardOwner, CheckSession, Apply);
                desktopHost.Serve(grant.Address, cert, grant.Pin, _ =>
                {
                    token.ThrowIfCancellationRequested();
                    setup?.Ready(ShareTrust.Pin(cert));
                    setup = null;
                    ReportLan(ready, false);
                }, Open, NextFrame, Apply, End, token);
            });
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            failure = ex is InvalidOperationException ? ex.Message : "Console unavailable. Check the address and pairing, then resume.";
        }
        catch (Exception) when (token.IsCancellationRequested) { }
        finally
        {
            setup?.Reply("listener");
            lan = null;
            if (closing && !IsDisposed && current == null) Close();
            if (!closing && !IsDisposed)
            {
                bool restartLan = resumeLan;
                StopLan();
                if (failure != null) UpdateLan(failure);
                if (restartLan) StartLan();
            }
        }
    }
}
