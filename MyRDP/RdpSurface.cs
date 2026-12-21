using AxMSTSCLib;
using MSTSCLib;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml;
using System.ComponentModel;
using System.Runtime.InteropServices;
using Forms = System.Windows.Forms;

namespace MyRDP;

// WinUI composites its background over GDI child windows, even when they
// receive pointer input. Keep the ActiveX control on an owned native surface.
internal sealed partial class RdpSurface : IConnection
{
    [DllImport("user32.dll")] private static extern bool ClientToScreen(nint window, ref System.Drawing.Point point);
    [DllImport("user32.dll")] private static extern bool IsIconic(nint window);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] private static extern int GetWindowLong(nint window, int index);
    private sealed class Owner(nint handle) : Forms.IWin32Window
    {
        public nint Handle => handle;
    }

    private readonly Window window;
    private readonly Owner owner;
    private readonly DesktopWindow host = new()
    {
        FormBorderStyle = Forms.FormBorderStyle.None, ShowInTaskbar = false, BackColor = System.Drawing.Color.Black,
        StartPosition = Forms.FormStartPosition.Manual, AutoScaleMode = Forms.AutoScaleMode.None
    };
    public Action? CloseRequested { get; set; }
    public AxMsRdpClient10NotSafeForScripting Client { get; } = new();

    private readonly Server server;
    private readonly Action<Status> report;
    private Grid? cell;
    private bool visible, disposed, signedIn, reconnecting;
    internal bool DisplayConnected { get; private set; }
    private readonly DispatcherTimer resize = new() { Interval = TimeSpan.FromMilliseconds(350) };
    private DesktopSize? requestedSize;
    private System.Drawing.Size remoteSize;
    private uint zoom = 100;
    private bool zoomUnavailable;
    internal string DisplaySummary => $"Remote {remoteSize.Width} × {remoteSize.Height} · View {host.ClientSize.Width} × {host.ClientSize.Height}" +
        (zoomUnavailable ? " · Local zoom unavailable" : zoom > 100 ? $" · Zoom {zoom}%" :
            Mode == DesktopMode.Native ? " · Actual pixels" : " · Smart sizing");
    private System.Drawing.Rectangle? fullScreen;
    private Forms.Panel? fullScreenBar;
    public DesktopMode Mode { get; private set; } = DesktopMode.Resize;
    public Action? ReleaseFocus { get; set; }
    public Action<bool>? KeyboardChanged { get; set; }
    public Action<string>? KeyboardWarning { get; set; }
    public Action<uint>? NetworkQuality { get; init; }
    private readonly WindowsKey windowsKey;
    public Action? ResizeUnavailable { get; set; }
    public ToolLink? Tools { get; private set; }
    public bool SetupCompanion { get; init; }
    internal Func<bool>? MovingToConsole { get; init; }
    private SetupDrive? setupDrive;
    public string? SetupLetter => setupDrive?.Name;
    public RdpSurface(Window window, Server server, Action<Status> report, DesktopMode mode = DesktopMode.Resize)
    {
        Mode = mode;
        this.window = window;
        owner = new(WinRT.Interop.WindowNative.GetWindowHandle(window));
        this.server = server;
        this.report = report;
        ((ISupportInitialize)Client).BeginInit();
        Client.Dock = Forms.DockStyle.Fill;
        host.Controls.Add(Client);
        _ = host.Handle;
        ((ISupportInitialize)Client).EndInit();
        _ = Client.Handle;
        windowsKey = new(host, SendShortcutKey);
        host.ReleaseFocus += ReturnToHost;
        host.FocusChanged += active =>
        {
            if (active && CanDisplay) windowsKey.Start();
            else windowsKey.Stop();
            if (!disposed) KeyboardChanged?.Invoke(active);
            if (active && CanDisplay && !windowsKey.Active)
                KeyboardWarning?.Invoke("Use the Win button to send the Windows key.");
        };
        resize.Tick += (_, _) => ResizeDesktop();
        host.FormClosing += (_, e) =>
        {
            if (disposed || e.CloseReason != Forms.CloseReason.UserClosing) return;
            e.Cancel = true;
            window.DispatcherQueue.TryEnqueue(() => CloseRequested?.Invoke());
        };
        window.AppWindow.Changed += WindowChanged;
    }

    private void ReturnToHost()
    {
        // Dispatch after the RDP control has received both modifier releases.
        window.DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (!CanDisplay || !host.ContainsFocus) return;
            windowsKey.Stop();
            ExitFullScreen();
            ReleaseFocus?.Invoke();
        });
    }

    public void FocusDesktop()
    {
        if (!CanDisplay) return;
        host.Activate();
        Client.Focus();
        host.ListenInForeground();
        if (Client.ContainsFocus && host.Listening) windowsKey.Start();
    }

    internal void OwnerActivated()
    {
        // Alt+Tab can activate the WinUI owner instead of the owned desktop.
        // Only transfer focus if the owner is still in front after activation.
        if (fullScreen == null) return;
        window.DispatcherQueue.TryEnqueue(() =>
        {
            if (fullScreen != null && !disposed && GetForegroundWindow() == owner.Handle) FocusDesktop();
        });
    }

    private void SendShortcutKey(int key, bool up)
    {
        if (disposed || !DisplayConnected || reconnecting) return;
        try
        {
            int data = key == (int)Forms.Keys.Tab ? RemoteKeys.Data(Forms.Keys.Tab, up) : WindowsKeyData.Encode(key, up);
            var input = (IMsRdpClientNonScriptable)Client.GetOcx()!;
            input.SendKeys(1, ref up, ref data);
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or ArgumentException or FormatException)
        {
            KeyboardWarning?.Invoke("Could not send this shortcut to the remote desktop.");
        }
    }

    public void ShowRemoteStart()
    {
        if (!CanDisplay) return;
        FocusDesktop();
        try { Client.SendRemoteAction(RemoteSessionActionType.RemoteSessionActionStartScreen); }
        catch (Exception ex) when (ex is COMException or NotSupportedException or InvalidOperationException)
        {
            SendShortcutKey(0x5B, false);
            SendShortcutKey(0x5B, true);
        }
    }

    internal bool KeyboardEngaged => CanDisplay && host.Listening &&
        Client.ContainsFocus && windowsKey.Foreground;

    public void EnterFullScreen(System.Drawing.Rectangle bounds)
    {
        FocusDesktop();
        if (disposed || cell == null || !KeyboardEngaged)
            throw new InvalidOperationException("MyRDP could not capture the keyboard. Activate the desktop and try full screen again.");
        fullScreen = bounds;
        windowsKey.FullScreen = true;
        Arrange(cell);
        ShowFullScreenBar();
        FocusDesktop();
        if (fullScreen == null || !KeyboardEngaged)
        {
            ExitFullScreen();
            throw new InvalidOperationException("Keyboard focus changed. The desktop stayed windowed.");
        }
    }

    public void ExitFullScreen()
    {
        if (fullScreen == null) return;
        fullScreen = null;
        windowsKey.FullScreen = false;
        fullScreenBar?.Dispose();
        fullScreenBar = null;
        if (cell != null) Arrange(cell);
    }

    // The owned ActiveX window covers WinUI, so keep its controls on that window.
    private void ShowFullScreenBar()
    {
        fullScreenBar?.Dispose();
        int Px(int units) => units * host.DeviceDpi / 96;
        var bar = fullScreenBar = new Forms.Panel { BackColor = System.Drawing.Color.FromArgb(48, 48, 48) };
        var start = new Forms.Button { Text = "Win", AccessibleName = "Open remote Start", TabStop = false };
        var exit = new Forms.Button { Text = "Exit full screen   Ctrl+Alt", TabStop = false };
        start.Click += (_, _) => ShowRemoteStart();
        exit.Click += (_, _) => ReturnToHost();
        bar.Controls.AddRange([start, exit]);
        void Expand(bool show)
        {
            int width = Px(show ? 256 : 108);
            bar.SetBounds((host.ClientSize.Width - width) / 2, 0, width, Px(show ? 40 : 6));
            start.SetBounds(Px(4), Px(4), Px(60), Px(32));
            exit.SetBounds(Px(68), Px(4), Px(184), Px(32));
            start.Visible = exit.Visible = show;
        }
        bar.MouseEnter += (_, _) => Expand(true);
        void Leave(object? sender, EventArgs args)
        {
            if (!bar.ClientRectangle.Contains(bar.PointToClient(Forms.Cursor.Position))) Expand(false);
        }
        bar.MouseLeave += Leave;
        start.MouseLeave += Leave;
        exit.MouseLeave += Leave;
        Expand(false);
        host.Controls.Add(bar);
        bar.BringToFront();
    }

    public void Configure(string? password)
    {
        if (SetupCompanion) setupDrive = new SetupDrive();
        Client.Server = server.Host;
        if (server.User.Length > 0) Client.UserName = server.User;
        Client.ColorDepth = 32;
        Client.SecuredSettings2.KeyboardHookMode = 1; // Apply Windows shortcuts on the remote PC, even windowed.
        var a = Client.AdvancedSettings9;
        a.EnableWindowsKey = 1;
        a.RDPPort = server.Port;
        bool interactive = server.PromptInWindows || password == null;
        // Windows checks the certificate on the actual connection. Level 2 shows
        // its warning and remembers the user's choice for the presented certificate.
        a.AuthenticationLevel = interactive || server.Gateway.Length == 0 ? 2u : 1u;
        a.EnableCredSspSupport = true;
        a.RedirectClipboard = server.Clipboard;
        a.RedirectDrives = !SetupCompanion && server.Drives;
        a.RedirectPrinters = server.Printers;
        a.AudioCaptureRedirectionMode = server.Microphone;
        a.RedirectDevices = a.RedirectPorts = a.RedirectSmartCards = false;
        a.EnableAutoReconnect = true;
        a.MaxReconnectAttempts = Status.RetryLimit;
        a.GrabFocusOnConnect = false;
        a.SmartSizing = Mode != DesktopMode.Native;
        var secure = (IMsRdpClientNonScriptable5)Client.GetOcx()!;
        setupDrive?.SelectOnly(secure);
        secure.AllowCredentialSaving = false;
        secure.AllowPromptingForCredentials = true;
        secure.PromptForCredentials = interactive;
        secure.PromptForCredsOnClient = true;
        if (!interactive) secure.ClearTextPassword = password!;
        if (server.Gateway.Length > 0)
        {
            var g = Client.TransportSettings2;
            if (g.GatewayIsSupported == 0) throw new NotSupportedException("RD Gateway is unavailable.");
            g.GatewayProfileUsageMethod = 1;
            g.GatewayHostname = server.Gateway;
            g.GatewayUsageMethod = 1;
            g.GatewayCredSharing = 0;
            g.GatewayCredsSource = 0;
        }
    }

    public Task StartAsync(Grid cell, string? password, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        this.cell = cell;
        // Tab selection can change before WinUI reattaches the session content.
        cell.Loaded += Layout;
        cell.LayoutUpdated += Layout;
        Arrange(cell);
        // A newly opened background tab has no XAML layout yet. Give the
        // native control a usable viewport until the user first opens it.
        if (!host.Visible) host.ClientSize = new(1280, 720);
        var initial = CurrentSize();
        Client.DesktopWidth = initial.Width;
        Client.DesktopHeight = initial.Height;
        Configure(password);
        try
        {
            Client.CreateVirtualChannels(ToolWire.Channel);
            Tools = new ToolLink(frame =>
            {
                if (disposed || !signedIn || reconnecting) throw new OperationCanceledException();
                Client.SendOnVirtualChannel(ToolWire.Channel, frame);
            });
            Client.OnChannelReceivedData += (_, e) =>
            {
                if (!disposed && string.Equals(e.chanName, ToolWire.Channel, StringComparison.OrdinalIgnoreCase))
                    Tools.Receive(e.data);
            };
        }
        catch (Exception ex) when (ex is COMException or ArgumentException or NotSupportedException)
        {
            // An unavailable optional channel must not block desktop sign-in.
            Tools = null;
        }
        int? logonError = null, fatalError = null;
        void Ready(bool login)
        {
            if (disposed || token.IsCancellationRequested) return;
            // Some RDP servers present a desktop without a Windows logon
            // notification. Display and keyboard do not authorize Tools or MCP.
            if (!login && (DisplayConnected || reconnecting)) return;
            DisplayConnected = true;
            if (login)
            {
                logonError = null;
                signedIn = true;
                reconnecting = false;
            }
            if (visible && host.ContainsFocus)
            {
                host.ListenInForeground();
                if (host.Listening) windowsKey.Start();
            }
            if (remoteSize.IsEmpty) remoteSize = new(Client.DesktopWidth, Client.DesktopHeight);
            requestedSize = null;
            ScheduleResize();
            report(login ? new(Phase.Connected, "Connected") : new(Phase.Connecting, "RDP connected · Ctrl+Alt returns the keyboard"));
        }
        Client.OnConnected += (_, _) => Ready(false);
        Client.OnLoginComplete += (_, _) => Ready(true);
        Client.OnRemoteDesktopSizeChange += (_, e) =>
        {
            if (disposed || token.IsCancellationRequested || e.width <= 0 || e.height <= 0 ||
                remoteSize.Width == e.width && remoteSize.Height == e.height) return;
            remoteSize = new(e.width, e.height);
            // Avoid changing ActiveX properties inside its own notification.
            window.DispatcherQueue.TryEnqueue(ApplyLocalScale);
        };
        Client.OnAutoReconnecting += (_, e) =>
        {
            if (disposed || token.IsCancellationRequested || !signedIn || MovingToConsole?.Invoke() == true ||
                !Status.CanRecover(e.disconnectReason, e.attemptCount))
            {
                e.pArcContinueStatus = AutoReconnectContinueState.autoReconnectContinueStop;
                return;
            }
            e.pArcContinueStatus = AutoReconnectContinueState.autoReconnectContinueAutomatic;
            windowsKey.Stop();
            reconnecting = true;
            DisplayConnected = false;
            Tools?.Reset();
            ExitFullScreen();
            resize.Stop();
            report(new(Phase.Reconnecting, $"Reconnecting {e.attemptCount} of {Status.RetryLimit}"));
        };
        Client.OnAutoReconnecting2 += (_, e) =>
        {
            if (reconnecting && !e.networkAvailable)
                report(new(Phase.Reconnecting, $"Waiting for network · {e.attemptCount} of {Status.RetryLimit}"));
        };
        Client.OnAutoReconnected += (_, _) => { if (reconnecting) Ready(true); };
        bool interactive = server.PromptInWindows || password == null;
        Client.OnLogonError += (_, e) => logonError = e.lError;
        Client.OnFatalError += (_, e) => fatalError = e.errorCode;
        Client.OnDisconnected += (_, e) =>
        {
            if (disposed || token.IsCancellationRequested) return;
            DisplayConnected = signedIn = reconnecting = false;
            Tools?.Reset();
            windowsKey.Stop();
            resize.Stop();
            int extended = 0;
            string? explanation = null;
            try
            {
                extended = (int)Client.ExtendedDisconnectReason;
                explanation = Client.GetErrorDescription((uint)e.discReason, (uint)extended);
            }
            catch (COMException) { /* The control may already have torn down the session. */ }
            report(Status.Rdp(e.discReason, server.Gateway.Length > 0,
                new RdpDetails(interactive, extended, logonError, fatalError, explanation)));
        };
        Client.OnFocusReleased += (_, _) => ReturnToHost();
        Client.OnNetworkStatusChanged += (_, e) =>
        {
            if (signedIn && !disposed && !reconnecting) NetworkQuality?.Invoke(e.qualityLevel);
        };
        Client.Connect();
        return Task.CompletedTask;
    }

    private DesktopSize CurrentSize() => DesktopSize.Fixed(Mode) ?? DesktopSize.FromPixels(host.ClientSize.Width, host.ClientSize.Height,
        fullScreen == null ? cell?.XamlRoot?.RasterizationScale ?? 1 : host.DeviceDpi / 96d);

    public void SetMode(DesktopMode mode)
    {
        if (disposed) return;
        Mode = mode;
        requestedSize = null;
        ApplyLocalScale();
        ScheduleResize();
    }

    private bool CanDisplay => !disposed && DisplayConnected && !reconnecting && visible && host.Visible;
    private bool CanResize => CanDisplay && (Mode == DesktopMode.Resize || DesktopSize.Fixed(Mode) != null);

    private void FitClient() => host.Padding = DesktopSize.FitPadding(Mode, remoteSize, host.ClientSize);

    private void ApplyLocalScale()
    {
        if (!CanDisplay) return;
        FitClient();
        uint target = DesktopSize.FitZoom(Mode, remoteSize, host.ClientSize);
        try
        {
            var settings = Client.AdvancedSettings9;
            // ZoomLevel requires a live ActiveX connection. A queued layout
            // can outlive that connection, even before OnDisconnected arrives.
            if (Client.Connected != 1)
            {
                settings.SmartSizing = Mode != DesktopMode.Native;
                return;
            }
            if (target != zoom)
            {
                // Zoom and SmartSizing are mutually exclusive. MyRDP's full
                // screen is a monitor-sized host, with ActiveX still windowed.
                if (settings.SmartSizing) settings.SmartSizing = false;
                object percent = target;
                ((IMsRdpExtendedSettings)Client.GetOcx()!).set_Property("ZoomLevel", ref percent);
                zoom = target;
            }
            bool smart = Mode != DesktopMode.Native && target == 100;
            if (settings.SmartSizing != smart) settings.SmartSizing = smart;
            zoomUnavailable = false;
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException or ArgumentException or InvalidOperationException or NotSupportedException)
        {
            zoomUnavailable = true;
            try { if (zoom == 100) Client.AdvancedSettings9.SmartSizing = Mode != DesktopMode.Native; }
            catch (COMException) { /* The control can disconnect during a layout change. */ }
        }
    }

    private void ScheduleResize()
    {
        resize.Stop();
        if (CanDisplay) resize.Start();
    }

    private void ResizeDesktop()
    {
        resize.Stop();
        if (!CanDisplay) return;
        var size = CurrentSize();
        if (!CanResize || size == requestedSize)
        {
            ApplyLocalScale();
            return;
        }
        requestedSize = size;
        try
        {
            Client.UpdateSessionDisplaySettings((uint)size.Width, (uint)size.Height, size.Millimeters(size.Width),
                size.Millimeters(size.Height), 0, (uint)size.Scale, size.DeviceScale);
            // A server mirroring a fixed display may accept the request but
            // never send a size change. Fit the last confirmed picture then.
            resize.Start();
        }
        catch (Exception ex) when (ex is COMException or ArgumentException or InvalidOperationException or NotSupportedException)
        {
            ApplyLocalScale();
            ResizeUnavailable?.Invoke();
        }
    }

    private void Layout(object? sender, object args)
    {
        if (visible && cell != null) Arrange(cell);
    }

    private void WindowChanged(Microsoft.UI.Windowing.AppWindow sender, Microsoft.UI.Windowing.AppWindowChangedEventArgs args)
    {
        if (args.DidPositionChange || args.DidSizeChange || args.DidPresenterChange || args.DidVisibilityChange)
            Layout(sender, args);
    }

    public void Show(bool show)
    {
        if (disposed) return;
        visible = show;
        if (!visible)
        {
            windowsKey.Stop();
            fullScreen = null;
            windowsKey.FullScreen = false;
            fullScreenBar?.Dispose();
            fullScreenBar = null;
        }
        if (show && cell != null) Arrange(cell);
        else host.Hide();
    }

    public void Arrange(FrameworkElement cell)
    {
        if (disposed) return;
        if (cell.XamlRoot == null || !visible || !cell.IsLoaded || !window.Visible || IsIconic(owner.Handle) ||
            cell.ActualWidth <= 0 || cell.ActualHeight <= 0) { host.Hide(); return; }
        var origin = cell.TransformToVisual(null).TransformPoint(default);
        int Px(double d) => (int)Math.Round(d * cell.XamlRoot.RasterizationScale);
        var topLeft = new System.Drawing.Point(Px(origin.X), Px(origin.Y));
        if (!ClientToScreen(owner.Handle, ref topLeft)) { host.Hide(); return; }
        var bounds = fullScreen ?? new System.Drawing.Rectangle(topLeft.X, topLeft.Y, Px(cell.ActualWidth), Px(cell.ActualHeight));
        bool resized = host.Size != bounds.Size;
        if (host.Bounds != bounds) host.Bounds = bounds;
        if (resized && DisplayConnected) FitClient();
        if (!host.Visible)
        {
            host.TopMost = (GetWindowLong(owner.Handle, -20) & 8) != 0; // Match the owner's WS_EX_TOPMOST band.
            host.Show(owner);
            resized = true;
        }
        if (resized || CanResize && !resize.IsEnabled && requestedSize != CurrentSize()) ScheduleResize();
    }

    public void Dispose()
    {
        if (disposed) return;
        windowsKey.Stop();
        DisplayConnected = false;
        disposed = true;
        Tools?.Reset();
        resize.Stop();
        window.AppWindow.Changed -= WindowChanged;
        if (cell != null)
        {
            cell.Loaded -= Layout;
            cell.LayoutUpdated -= Layout;
        }
        host.Hide();
        try { if (Client.Connected != 0) Client.Disconnect(); }
        catch (COMException) { /* Already closing. */ }
        finally
        {
            try { host.Dispose(); }
            finally { setupDrive?.Dispose(); }
        }
    }
}
