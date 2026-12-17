using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using System.Net.Sockets;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Security.Authentication;
using System.Diagnostics;
using Windows.Graphics.Imaging;
using PointerUpdateKind = Microsoft.UI.Input.PointerUpdateKind;
using Keys = System.Windows.Forms.Keys;

namespace MyRDP;

// The LAN session never authenticates through RDP or the vault.
internal sealed partial class SharedSurface : IConnection
{
    private readonly Server target;
    private readonly Action<Status> report;
    private readonly Action<string> hint;
    private readonly LanLog log;
    private readonly LanGamepad pad;
    private readonly DispatcherTimer poll = new() { Interval = TimeSpan.FromMilliseconds(10) };
    private readonly DispatcherTimer stats = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly Stopwatch sample = new();
    private int displayed;
    private CaptureSource lastSource;
    private string codec = "", padStatus = "", rate = "";
    private bool fast, hardware, sound, gamepad;
    private int framing = ShareMessage.TraceVersion;
    private readonly Stopwatch blankVideo = new();
    private string videoNotice = "";
    private Action? exitFullScreen;
    private readonly WindowsKey shortcuts;
    private bool Active => App.BackgroundSmoke || shortcuts.IsForeground;
    private LanPlayback? playback;
    private ShareViewer viewer = new();
    private readonly Image image = new() { Stretch = Stretch.Uniform };
    private readonly TextBlock displayHelp = new() {
        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap, MaxWidth = 490, FontSize = 17,
        Margin = new Thickness(24), Foreground = new SolidColorBrush(Microsoft.UI.Colors.White),
        IsHitTestVisible = false, Visibility = Visibility.Collapsed
    };
    private readonly ContentControl canvas = new() {
        HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch,
        IsTabStop = false, UseSystemFocusVisuals = false, Background = new SolidColorBrush(Microsoft.UI.Colors.Black)
    };
    private readonly RdpEscape escape = new();
    private bool visible, engaged, disposed;
    private string source = "";
    private WriteableBitmap? pixels;
    public byte[]? Snapshot { get; private set; }
    public WriteableBitmap? Preview => pixels;
    public bool CanControl => viewer.CanControl;
    public bool AtConsole { get; private set; }
    internal Server? Profile { get; init; }
    internal Func<bool>? RequestConsole { get; init; }
    internal bool Legacy => framing == ShareMessage.Version;
    internal bool OlderCompanion => viewer.HostVersion == null || viewer.HostVersion < new Version(0, 4, 2);
    private string HostLabel => viewer.HostVersion is { } version ? $"Companion {version}" :
        Legacy ? "Legacy Companion · update on host" : "Older Companion · update on host";
    private string CaptureLabel => viewer.Source switch
    {
        CaptureSource.DXGI => "DXGI",
        CaptureSource.GDI => "GDI",
        CaptureSource.Masked => "Windows masked content",
        _ => ""
    };
    private string PictureNotice => blankVideo.ElapsedMilliseconds < 1200 || !AtConsole ||
        viewer.Source == CaptureSource.Masked ? "" : OlderCompanion ? "Black picture" :
        log.Output == OutputProblem.NoActiveTarget ? "No active display" :
        log.Output != OutputProblem.None ? "Display unavailable · retrying capture" :
        CanWakeDisplay && blankVideo.ElapsedMilliseconds >= 5000 ? "Black picture · see Stream" : "Black picture · retrying capture";
    internal bool CanWakeDisplay => AtConsole && CanControl && !OlderCompanion && log.Output != OutputProblem.NoActiveTarget &&
        viewer.Source is CaptureSource.DXGI or CaptureSource.GDI && blankVideo.ElapsedMilliseconds >= 1200;

    internal void WakeDisplay()
    {
        if (!CanWakeDisplay) return;
        log.Wake();
        viewer.Input(new(ShareEvent.WakeDisplay));
    }
    internal bool Fast => fast;
    internal bool Hardware => hardware;
    internal bool Sound => sound;
    internal bool Gamepad => gamepad;
    internal string Statistics => string.Join(" · ", new[] { codec, rate, CaptureLabel, PictureNotice, HostLabel, videoNotice, playback?.SoundStatus, padStatus }
        .Where(value => !string.IsNullOrEmpty(value)));

    public SharedSurface(nint window, Server target, Action<Status> report, Action<string> hint, LanLog log)
    {
        this.target = target;
        clipboardOwner = window;
        this.report = report;
        this.hint = hint;
        this.log = log;
        pad = new(packet => viewer.Input(packet));
        shortcuts = new WindowsKey(window, action => canvas.DispatcherQueue.TryEnqueue(() => action()),
            SendShortcut, console: true) { FullScreen = true };
        stats.Tick += (_, _) =>
        {
            double elapsed = sample.Elapsed.TotalSeconds;
            if (elapsed < .5 || disposed) return;
            // An unchanged desktop sends only heartbeats. Check elapsed time
            // even if the decoder has received no additional frames.
            if (hardware && codec == "H.264 GPU" && blankVideo.ElapsedMilliseconds >= 1200)
                FallBack(decodeFailed: false);
            rate = displayed == 0 ? "Idle" : $"{displayed / elapsed:F0} fps";
            displayed = 0;
            sample.Restart();
            if (visible) UpdateHint();
        };
        poll.Tick += (_, _) =>
        {
            if (!engaged || !visible || !viewer.CanControl || !gamepad || App.Smoke) return;
            string status = pad.Poll() ? "Gamepad" : "No gamepad";
            if (padStatus != status) { padStatus = status; UpdateHint(); }
        };
    }

    internal void Configure(bool fast, bool hardware, bool sound, bool gamepad)
    {
        log.Options(hardware, fast);
        if (hardware != this.hardware || fast != this.fast)
        {
            videoNotice = "";
            blankVideo.Reset();
        }
        (this.fast, this.hardware, this.sound, this.gamepad) = (fast, hardware, sound, gamepad);
        if (!gamepad) { poll.Stop(); pad.Update(default); padStatus = ""; }
        else if (engaged) poll.Start();
        UpdateOptions();
        UpdateHint();
    }

    private void FallBack(bool decodeFailed)
    {
        hardware = fast = false;
        blankVideo.Reset();
        codec = "Requesting JPEG";
        rate = "";
        videoNotice = decodeFailed ? "H.264 decoding failed" : "Black H.264 picture";
        log.Fallback(decodeFailed);
        UpdateOptions();
        UpdateHint();
    }

    private void UpdateOptions()
    {
        bool audio = sound && visible && AtConsole && !Legacy;
        if (!audio) playback?.Mute();
        viewer.Options = (fast && visible ? StreamOptions.Fast : 0) |
            (hardware ? StreamOptions.Hardware : 0) | (audio ? StreamOptions.Sound : 0);
    }

    private void UpdateHint()
    {
        if (AtConsole && blankVideo.ElapsedMilliseconds >= 1200 && log.Output != OutputProblem.None)
        {
            displayHelp.Text = log.DisplayAdvice + "\n\nCompanion is retrying automatically.";
            displayHelp.Visibility = Visibility.Visible;
        }
        else displayHelp.Visibility = Visibility.Collapsed;
        string focus = !CanControl ? "View only" : engaged ? "Remote input · Ctrl+Alt to return" :
            AtConsole ? "Click to control" : "Use Move to console before leaving RDP";
        hint(source + focus + TransferHint + (Statistics.Length == 0 ? "" : " · " + Statistics));
    }

    internal void FocusFullScreen(Action exit)
    {
        canvas.IsTabStop = true;
        if (!canvas.Focus(FocusState.Programmatic) && !App.BackgroundSmoke)
            throw new InvalidOperationException("Click the console and try full screen again.");
        exitFullScreen = exit;
        Engage();
    }

    private void Engage()
    {
        engaged = Active && visible && CanControl;
        if (engaged) shortcuts.StartConsoleTab();
        if (engaged && exitFullScreen != null && !App.BackgroundSmoke) shortcuts.Start();
        if (gamepad && engaged) poll.Start();
        UpdateHint();
    }

    internal void WindowActive(bool foreground)
    {
        if (!foreground) SuspendInput();
        else if (!disposed && visible && exitFullScreen != null &&
            (canvas.Focus(FocusState.Programmatic) || App.BackgroundSmoke)) Engage();
    }

    internal void SendShortcut(int key, bool up)
    {
        if (!engaged || !visible || !CanControl || exitFullScreen == null && key != (int)Keys.Tab) return;
        var vk = (Keys)key;
        var (scan, extended) = SwitchKeys.ConsoleKey(vk);
        if (escape.Change(vk, !up, extended)) { Release(); return; }
        pad.Key(scan, extended, !up);
    }

    public void RemoteStart()
    {
        if (!visible || !viewer.CanControl) return;
        viewer.Input(new(ShareEvent.KeyDown, 0x5B, 1));
        viewer.Input(new(ShareEvent.KeyUp, 0x5B, 1));
    }

    public async Task StartAsync(Grid cell, string? password, CancellationToken token)
    {
        var endpoint = new System.Net.IPEndPoint(System.Net.IPAddress.Parse(target.Host), target.Port);
        if (App.Smoke != System.Net.IPAddress.IsLoopback(endpoint.Address)) throw new InvalidOperationException();
        canvas.Content = image;
        canvas.PointerPressed += Pointer;
        canvas.PointerReleased += Pointer;
        canvas.PointerMoved += Pointer;
        canvas.PointerWheelChanged += Pointer;
        canvas.PointerCanceled += (_, _) => SuspendInput();
        canvas.LostFocus += (_, _) => SuspendInput();
        canvas.PreviewKeyDown += (_, args) => Key(args, true);
        canvas.PreviewKeyUp += (_, args) => Key(args, false);
        cell.Children.Add(canvas);
        cell.Children.Add(displayHelp);
        report(new(Phase.Connecting, "Verifying the paired desktop…"));
        bool connected = false, moving = false;
        var waiting = new TextBlock { HorizontalAlignment = HorizontalAlignment.Center, MaxWidth = 580, Margin = new Thickness(24),
            VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap, Foreground = new SolidColorBrush(Microsoft.UI.Colors.White) };
        string? lastProblem = null;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        try
        {
            using var identity = ShareTrust.Identity(App.Folder, false);
            while (true)
            {
                using var media = new LanPlayback();
                playback = media;
                viewer.Dispose();
                viewer = new ShareViewer { ProtocolVersion = framing, Sound = media.Sound, ConsoleOnly = Profile?.Protocol == Protocol.ConsoleOnly,
                    NonPicture = (client, length) => log.Frame(client, length) };
                try
                {
                    await viewer.Watch(endpoint, identity, target.DesktopPin, access =>
                    {
                        AtConsole = access is ShareAccess.View or ShareAccess.Control;
                        if (Legacy) hardware = fast = sound = false;
                        if (!CanControl) gamepad = false;
                        log.Connected(access, framing);
                        blankVideo.Reset();
                        source = AtConsole ? "Physical console · " : "RDP session · ";
                        UpdateOptions();
                        sample.Restart();
                        displayed = 0;
                        rate = "";
                    }, async bytes =>
                    {
                        if (!await Draw(bytes, media)) return;
                        if (disposed || connected && !moving) return;
                        bool requestMove = !connected && !AtConsole && viewer.CanControl && !target.ViewOnly &&
                            framing == ShareMessage.TraceVersion && viewer.HostVersion >= new Version(0, 6, 0) &&
                            RequestConsole?.Invoke() == true;
                        lifetime.CancelAfter(Timeout.Infinite);
                        connected = true;
                        moving = false;
                        lastProblem = null;
                        canvas.Content = image;
                        canvas.IsTabStop = viewer.CanControl;
                        stats.Start();
                        report(new(Phase.Connected, source + (!viewer.CanControl ? "View only" :
                            AtConsole ? "Click the desktop to send input" : "Use Move to console in the sharing bar before leaving RDP")));
                        UpdateHint();
                        if (requestMove) viewer.Input(new(ShareEvent.RequestConsole));
                    }, lifetime.Token);

                    // The authenticated host has stopped capture for an explicit move.
                    // Release all local state before showing the Windows confirmation.
                    Release();
                    stats.Stop();
                    moving = true;
                    log.Moving();
                    Snapshot = null;
                    pixels = null;
                    image.Source = null;
                    canvas.IsTabStop = false;
                    waiting.Text = "Confirm Move to console in the RDP tab. Waiting for the desktop…";
                    canvas.Content = waiting;
                    report(new(Phase.Reconnecting, waiting.Text));
                    lifetime.CancelAfter(TimeSpan.FromSeconds(90));
                }
                catch (LegacyDesktop) when (!Legacy)
                {
                    framing = framing switch {
                        ShareMessage.TraceVersion => ShareMessage.CaptureVersion,
                        ShareMessage.CaptureVersion => ShareMessage.StreamVersion,
                        _ => ShareMessage.Version
                    };
                    continue;
                }
                catch (Exception ex) when (moving && !lifetime.IsCancellationRequested &&
                    ex is not DesktopNotReady { State: ShareAccess.VirtualUnavailable } &&
                    ex is SocketException or IOException or OperationCanceledException)
                {
                    log.Failed(ex);
                    string problem = ex switch {
                        DesktopNotReady state => state.Message,
                        SocketException socket => $"Cannot reach Companion on TCP port {target.Port} (Windows {socket.ErrorCode}).",
                        OperationCanceledException => "Companion did not respond to the connection or frame request.",
                        _ => "The LAN connection closed before a new desktop picture arrived."
                    };
                    if (lastProblem != problem)
                    {
                        lastProblem = problem;
                        waiting.Text = problem + " Retrying…";
                        report(new(Phase.Reconnecting, waiting.Text));
                    }
                }
                viewer.Dispose();
                await Task.Delay(750, lifetime.Token);
            }
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            log.Failed(ex);
            string reason = ex switch {
                AuthenticationException => "Pairing verification failed. Check the server and pair again.",
                DesktopNotReady { State: ShareAccess.Switching } when Profile?.Protocol == Protocol.ConsoleOnly =>
                    "The physical console is changing sessions. Try again when it is unlocked.",
                DesktopNotReady state => state.Message,
                UnauthorizedAccessException => "The desktop is unavailable. Check that the session is unlocked.",
                InvalidDataException => "The companion sent an invalid picture.",
                _ when moving => lastProblem ?? "The console move timed out before the first desktop picture arrived.",
                SocketException when !connected => "Cannot reach Companion. Check sign-in, LAN access and TCP port 49322.",
                OperationCanceledException => "The shared desktop timed out.",
                _ when connected && !AtConsole => "The shared RDP desktop ended. To leave RDP, use Move to console in Companion’s sharing bar while both tabs are open. This requires Companion 0.3.1 or later.",
                _ => connected ? "Desktop sharing ended." : "No paired desktop available. Check Companion on the host."
            };
            report(new(connected ? Phase.Disconnected : Phase.Failed, reason));
        }
        catch (Exception) when (token.IsCancellationRequested) { }
        finally { playback = null; stats.Stop(); Release(); }
    }

    private async Task<bool> Draw(byte[] bytes, LanPlayback media)
    {
        var format = viewer.Media;
        int w = format.Width, h = format.Height;
        byte[]? decoded;
        if (w != 0)
        {
            if (!hardware) return false; // One last picture may already be in flight.
            decoded = await Task.Run(() => media.Decode(format, bytes));
            if (decoded == null)
            {
                FallBack(decodeFailed: true);
                return false;
            }
        }
        else
        {
            media.ResetVideo();
            using var stream = new MemoryStream(bytes, false).AsRandomAccessStream();
            var decoder = await BitmapDecoder.CreateAsync(BitmapDecoder.JpegDecoderId, stream);
            if (decoder.PixelWidth is 0 or > 1600 || decoder.PixelHeight is 0 or > 900) throw new InvalidDataException();
            var data = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore,
                new BitmapTransform(), ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage);
            decoded = data.DetachPixelData();
            w = (int)decoder.PixelWidth;
            h = (int)decoder.PixelHeight;
        }
        if (disposed) return false;
        bool blank = viewer.Source != CaptureSource.Masked && LanPlayback.Blank(decoded, w, h);
        if (blank) blankVideo.Start();
        else blankVideo.Reset();
        if (pixels == null || pixels.PixelWidth != w || pixels.PixelHeight != h)
            image.Source = pixels = new WriteableBitmap(w, h);
        using var buffer = pixels.PixelBuffer.AsStream();
        buffer.Write(decoded);
        pixels.Invalidate();
        var previousOutput = log.Output;
        log.Frame(viewer, bytes.Length, viewer.Source == CaptureSource.Masked ? PictureState.Masked :
            blank ? PictureState.Blank : PictureState.Visible, w, h);
        Snapshot = format.Width == 0 ? bytes : null;
        var current = format.Width == 0 ? "JPEG" : "H.264 GPU";
        bool formatChanged = current != codec || viewer.Source != lastSource;
        if (formatChanged)
        {
            lastSource = viewer.Source;
            codec = current;
            rate = "";
        }
        if (previousOutput != log.Output || visible && formatChanged) UpdateHint();
        displayed++;
        if (!visible) await Task.Delay(750);
        return true;
    }

    internal bool FocusForControl()
    {
        if (!Active || !visible || !CanControl || !canvas.Focus(FocusState.Pointer)) return false;
        Engage();
        return engaged;
    }

    private void Pointer(object sender, PointerRoutedEventArgs args)
    {
        if (!Active || !visible || !viewer.CanControl || pixels == null) return;
        var point = args.GetCurrentPoint(canvas);
        var properties = point.Properties;
        bool inside = ShareViewer.Position(point.Position.X, point.Position.Y, canvas.ActualWidth, canvas.ActualHeight,
            pixels.PixelWidth, pixels.PixelHeight, out var move);
        var change = properties.PointerUpdateKind;
        int button = change switch {
            PointerUpdateKind.LeftButtonPressed or PointerUpdateKind.LeftButtonReleased => 1,
            PointerUpdateKind.RightButtonPressed or PointerUpdateKind.RightButtonReleased => 2,
            PointerUpdateKind.MiddleButtonPressed or PointerUpdateKind.MiddleButtonReleased => 3,
            _ => 0
        };
        bool down = change is PointerUpdateKind.LeftButtonPressed or PointerUpdateKind.RightButtonPressed or PointerUpdateKind.MiddleButtonPressed;
        if (inside && down)
        {
            if (!FocusForControl()) return;
            canvas.CapturePointer(args.Pointer);
        }
        if (!engaged) return;
        args.Handled = true;
        if (inside) viewer.Input(move);
        if (button != 0 && (inside || !down)) viewer.Input(new(down ? ShareEvent.Down : ShareEvent.Up, button));
        if (button != 0 && !down && !point.IsInContact) canvas.ReleasePointerCapture(args.Pointer);
        if (inside && properties.MouseWheelDelta != 0)
            viewer.Input(new(ShareEvent.Wheel, Math.Clamp(properties.MouseWheelDelta, -1200, 1200)));
    }

    private void Key(KeyRoutedEventArgs args, bool down)
    {
        if (!Active || !visible || !engaged && exitFullScreen == null) return;
        args.Handled = true;
        var key = args.KeyStatus;
        if (escape.Change((Keys)(int)args.OriginalKey, down, key.IsExtendedKey) ||
            !CanControl && args.OriginalKey == Windows.System.VirtualKey.Escape) { Release(); return; }
        if (!engaged || !CanControl) return;
        if (down && !key.WasKeyDown && ClipboardEnabled && CanTransfer && pad.CtrlOnly &&
            (args.OriginalKey == Windows.System.VirtualKey.C ||
             args.OriginalKey == Windows.System.VirtualKey.V && consoleCopy != ClipboardSequence()))
        {
            // Companion applies the C/V stroke in order. LanGamepad ignores
            // the matching key-up because this key never entered its held set.
            _ = Exchange(args.OriginalKey == Windows.System.VirtualKey.C ? TransferOp.Copy : TransferOp.Paste);
            return;
        }
        if (key.ScanCode is > 0 and <= 127 && (!down || !key.WasKeyDown))
            pad.Key((int)key.ScanCode, key.IsExtendedKey, down);
    }

    // Losing foreground stops input but keeps the presenter and overlay intact.
    private void SuspendInput()
    {
        escape.Reset();
        if (!engaged) return;
        engaged = false;
        ++controlGeneration;
        shortcuts.Stop();
        poll.Stop();
        pad.Reset();
        padStatus = "";
        canvas.ReleasePointerCaptures();
        viewer.Input(new(ShareEvent.Release));
        UpdateHint();
    }

    public void Release()
    {
        if (!engaged && exitFullScreen == null) return;
        var exit = exitFullScreen;
        exitFullScreen = null;
        SuspendInput();
        exit?.Invoke();
        canvas.IsTabStop = CanControl;
    }

    public void Show(bool show)
    {
        if (!show && visible) ++controlGeneration;
        visible = show;
        UpdateOptions();
        if (!show) Release();
    }

    public void Dispose()
    {
        Release();
        stats.Stop();
        disposed = true;
        log.Dispose();
        viewer.Dispose();
        image.Source = null;
        Snapshot = null;
        pixels = null;
    }
}
