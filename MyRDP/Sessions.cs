using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Automation;

namespace MyRDP;

public sealed partial class MainWindow
{
    private readonly Dictionary<TabViewItem, Live> sessions = [];
    private Live? ActiveSession => Tabs.SelectedItem is TabViewItem tab ? sessions.GetValueOrDefault(tab) : null;

    private sealed class Live(Server server, bool fromLibrary) : IDisposable
    {
        public Server Server { get; } = server;
        public bool FromLibrary { get; } = fromLibrary;
        public TabViewItem Tab { get; } = new() { Header = server.Name };
        public CancellationTokenSource Stop { get; } = new();
        public Grid Cell { get; } = new();
        public TextBlock Indicator { get; } = Label("Connecting…", 13);
        public TextBlock Quality { get; } = Label("", 12);
        public Status State { get; set; } = new(Phase.Connecting, "Connecting…");
        public ToggleSwitch? AutoReconnect { get; set; }
        public IConnection? Surface { get; set; }
        public Action? ResetTools { get; set; }
        public Func<Task>? ShowTools { get; set; }
        public Action? RefreshToolbar { get; set; }
        public bool UsedSavedPassword { get; init; }
        public void Dispose()
        {
            if (Stop.IsCancellationRequested) return;
            ResetTools?.Invoke();
            Stop.Cancel();
            Surface?.Dispose();
            Surface = null;
        }
    }

    private void TabChanged(object sender, SelectionChangedEventArgs args)
    {
        if (agent != null) UpdateAgentBar();
        foreach (var live in sessions.Values)
        {
            if (ActiveSession != live) live.ResetTools?.Invoke();
            live.Surface?.Show(ActiveSession == live && !dialogOpen);
        }
        if (Home != null && ReferenceEquals(Tabs.SelectedItem, Home) && Folders?.SelectedIndex == 2) RefreshRows();
        UpdatePreviews();
    }

    private void CloseTab(TabView sender, TabViewTabCloseRequestedEventArgs args) => CloseSession(args.Tab);
    private void CloseSession(TabViewItem tab)
    {
        if (!sessions.Remove(tab, out var live)) return;
        if (live.Surface is SharedSurface { AtConsole: true, CanControl: true } &&
            recentConsoles.TryGetValue(live.Server.Id, out var previous) && previous.Target == live.Server)
            recentConsoles[live.Server.Id] = (previous.Identity, live.Server, Environment.TickCount64);
        if (controlledTab == live) PauseAgent("Desktop closed");
        live.Dispose();
        Tabs.TabItems.Remove(tab);
        PaintStatus();
        RefreshTabTitles();
        if (Folders.SelectedIndex == 2) RefreshRows();
        UpdateFooter();
    }

    private void RefreshTabTitles()
    {
        UpdatePreviews();
        foreach (var group in sessions.Values.GroupBy(l => l.Server.Name, StringComparer.OrdinalIgnoreCase))
        {
            foreach (var live in group)
            {
                var server = live.Server;
                string title = group.Count() == 1 ? server.Name : $"{server.Name} · {server.Address}";
                live.Tab.Header = title + (live.State.Phase switch
                {
                    Phase.Connected => "  ●", Phase.Reconnecting => "  ↻", Phase.Failed => "  !", _ => ""
                });
            }
        }
    }

    private async Task ChooseDisplay(Live live, bool fullScreen)
    {
        if (live.Surface is not RdpSurface { DisplayConnected: true } desktop) return;
        var screens = System.Windows.Forms.Screen.AllScreens;
        var options = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
        if (fullScreen)
        {
            foreach (var screen in screens)
                options.Items.Add($"Display {options.Items.Count + 1} · {screen.Bounds.Width} × {screen.Bounds.Height}" +
                    (screen.Primary ? " · Primary" : ""));
            options.SelectedIndex = Math.Max(0, Array.IndexOf(screens, System.Windows.Forms.Screen.FromHandle(Hwnd)));
        }
        else
        {
            options.ItemsSource = DisplayChoices;
            options.SelectedIndex = (int)desktop.Mode;
        }
        var panel = new StackPanel { Spacing = 12, Children = { options, Label(fullScreen
            ? "Press and release Ctrl+left Alt alone to return to this window. Other shortcuts stay on the remote desktop."
            : "Resize asks the remote PC to match this window. Fit scales the current picture locally. Fixed requests a specific resolution. If the server keeps its own resolution, MyRDP fits the picture unless you choose Actual pixels.") } };
        panel.Children.Add(Label(desktop.DisplaySummary, 13));
        var remember = new CheckBox { Content = "Save as default for this connection" };
        if (!fullScreen && live.FromLibrary) panel.Children.Add(remember);
        if (await Ask(fullScreen ? "Full screen" : "Desktop size", panel, fullScreen ? "Enter full screen" : "Apply")
            != ContentDialogResult.Primary || live != ActiveSession || live.Surface != desktop ||
            !desktop.DisplayConnected || options.SelectedIndex < 0) return;
        if (fullScreen)
        {
            var screen = screens[options.SelectedIndex];
            if (!System.Windows.Forms.Screen.AllScreens.Any(s => s.DeviceName == screen.DeviceName && s.Bounds == screen.Bounds))
                throw new InvalidOperationException("The monitor layout changed. Choose a display again.");
            desktop.EnterFullScreen(screen.Bounds);
        }
        else
        {
            desktop.SetMode((DesktopMode)options.SelectedIndex);
            if (remember.IsChecked == true)
                SaveDefaults(live.Server, preferences.For(live.Server) with { Display = desktop.Mode });
        }
    }

    private static Button ActionButton(string text, RoutedEventHandler action)
    {
        var b = new Button { Content = text, VerticalAlignment = VerticalAlignment.Center };
        b.Click += action;
        return b;
    }

    private async Task PasteTerminal(Live live)
    {
        if (live != ActiveSession || dialogOpen || live.State.Phase != Phase.Connected ||
            live.Surface is not SshSurface terminal) return;
        int generation = lockGeneration;
        string text;
        try
        {
#if SMOKE_TESTS
            if (App.Smoke) text = smokeClipboard;
            else
#endif
            text = System.Windows.Forms.Clipboard.GetText();
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            throw new InvalidOperationException("The clipboard is busy. Try pasting again.");
        }
        if (text.Length == 0) { Warn("The clipboard contains no text to paste."); return; }
        if (text.Any(c => char.IsControl(c) && c is not ('\r' or '\n' or '\t')))
        {
            Warn("The clipboard contains terminal control characters. Copy plain text and try again.");
            return;
        }
        if (text.AsSpan().ContainsAny('\r', '\n') && !await Confirm("Paste multiple lines?",
            $"The text contains line breaks that could run commands immediately on {live.Server.Address}.", "Paste", explicitChoice: true)) return;
        if (generation == lockGeneration && ActiveSession == live && live.Surface == terminal && live.State.Phase == Phase.Connected)
            terminal.Paste(text);
    }

    private async Task<string?> Password(Server server, bool saved)
    {
        if (WindowsPrompt(server)) return null;
        if (saved && vault.MayContain(server) && await Secret(server) is string secret) return secret;
        if (server.Protocol != Protocol.SSH) return null;
        if (saved && server.KeyPath.Length != 0)
        {
            try
            {
                using var key = new Renci.SshNet.PrivateKeyFile(server.KeyPath);
                return null;
            }
            catch (Renci.SshNet.Common.SshPassPhraseNullOrEmptyException) { /* Ask locally for the passphrase. */ }
        }
        var field = new PasswordBox { Header = server.KeyPath == "" ? "Password" : "Private key passphrase (if needed)" };
        if (await Ask(server.User + "@" + server.Address, field, "Connect") != ContentDialogResult.Primary)
            throw new OperationCanceledException();
        return field.Password;
    }

    private bool signingIn;
    private bool WindowsPrompt(Server server) => server.Protocol == Protocol.RDP &&
        (server.PromptInWindows || library.Servers.Any(s => s.Id == server.Id && s.PromptInWindows));

    // A reconnect, an agent or an awaiting sign-in may still hold the old profile.
    private bool RdpBlocked(Server server) => server.Protocol == Protocol.RDP &&
        library.Servers.Any(s => s.Id == server.Id && s.Protocol == Protocol.ConsoleOnly);

    private async Task Connect(Server s, bool saved, bool startup = false, Live? replace = null, bool setupTools = false,
        CancellationToken approval = default, bool background = false, bool quickConnect = false)
    {
        s.Validate();
        if (RdpBlocked(s)) throw new InvalidOperationException("This connection is now Console only.");
        if (s.Protocol == Protocol.ConsoleOnly)
        {
            if (!background && !setupTools && !approval.IsCancellationRequested && (!startup || StartupTarget() == s))
                await JoinDesktop(s, replace);
            return;
        }
        if (s.Protocol == Protocol.VNC) { await LaunchVnc(s); return; }
        if (signingIn || dialogOpen) return;
        bool Current() => !approval.IsCancellationRequested && !RdpBlocked(s) &&
            (replace == null || (ActiveSession == replace && !replace.Stop.IsCancellationRequested));
        if (!Current()) return;
        string? password;
        signingIn = true;
        try
        {
            int generation = lockGeneration;
            if (!await ConfirmSharing(s, setupTools) || generation != lockGeneration || !Current()) return;
            if (startup && StartupTarget() != s) return;
            password = startup ? await Secret(s) : await Password(s, saved);
            if (generation != lockGeneration || !Current() || startup && (password == null || StartupTarget() != s)) return;
            if (!startup && !background && !setupTools && s.Protocol == Protocol.RDP &&
                (!await PrepareConsoleReturn(s, () => generation == lockGeneration && Current()) ||
                    generation != lockGeneration || !Current())) return;
        }
        finally { signingIn = false; }
        if (replace != null && !setupTools) CloseSession(replace.Tab);
        await OpenSession(s, password, setupTools, setupTools ? replace : null, background);
        if (quickConnect && s.Protocol == Protocol.RDP) RememberResources(s);
    }

    private async Task CheckCertificate(Server server, Live? failed = null)
    {
        if (signingIn || dialogOpen || RdpBlocked(server)) return;
        int generation = lockGeneration;
        bool Current() => generation == lockGeneration && (failed == null
            ? ActiveSession == null && Selected == server : ActiveSession == failed && !failed.Stop.IsCancellationRequested);
        signingIn = true;
        try
        {
            RdpCertificate cert;
            try { cert = await RdpCertificate.Inspect(server, failed?.Stop.Token ?? default); }
            catch (Exception ex) when (ex is IOException or System.Net.Sockets.SocketException or
                System.Security.Authentication.AuthenticationException or OperationCanceledException or InvalidDataException)
            {
                if (App.Smoke) File.AppendAllText(Path.Combine(App.Folder, "errors.txt"), ex.ToString());
                if (Current()) await Ask("Certificate unavailable",
                    $"Could not read the RDP certificate from {server.Address}. Check the address and network. No credentials were sent by this check.",
                    "", cancel: "Close");
                return;
            }
            if (!Current()) return;
            var panel = new StackPanel { Spacing = 10, Children = {
                Label($"Server   {server.Address}\nCertificate name   {cert.Name}\nValid   {cert.From:d} – {cert.Until:d}"),
                Label(string.Join("\n", cert.Problems().DefaultIfEmpty("This check found no name or chain error."))),
                new TextBox { Header = "SHA-256 fingerprint", Text = cert.Sha256, IsReadOnly = true, TextWrapping = TextWrapping.Wrap },
                Label("This check sent no credentials. Windows checks the certificate when you connect.", 13)
            } };
            await Ask("RDP certificate", panel, "", cancel: "Close");
        }
        finally { signingIn = false; }
    }

    private async Task OpenSession(Server server, string? password, bool setupTools = false, Live? replaceAfterSetup = null,
        bool background = false, Server? pairedProfile = null, Live? handoffFrom = null)
    {
        if (RdpBlocked(server) || server.Protocol == Protocol.ConsoleOnly)
            throw new InvalidOperationException("Console only requires a paired Companion.");
        if (WindowsPrompt(server)) password = null;
        bool shared = server.Protocol == Protocol.Companion;
        bool consoleOnly = pairedProfile?.Protocol == Protocol.ConsoleOnly;
        var live = new Live(server, library.Servers.Any(s => s.Identity == server.Identity)) { UsedSavedPassword = !shared && password != null };
        var token = live.Stop.Token;
        var tab = live.Tab;
        string target = $"{server.Protocol}   {server.Address}" + (server.User == "" ? "" : "   ·   " + server.User);
        if (server.Gateway.Length > 0) target += "   via   " + server.Gateway;
        ToolTipService.SetToolTip(tab, target);
        AutomationProperties.SetName(tab, target);
        var panel = new Grid { Padding = new Thickness(12,6,12,4), RowSpacing = 8, ColumnSpacing = 8 };
        panel.RowDefinitions.Add(new() { Height = GridLength.Auto });
        panel.RowDefinitions.Add(new());
        panel.ColumnDefinitions.Add(new());
        panel.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        var bar = new Grid { ColumnSpacing = 10 };
        bar.ColumnDefinitions.Add(new());
        bar.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        var endpoint = new TextBlock { Text = target, TextTrimming = TextTrimming.CharacterEllipsis };
        ToolTipService.SetToolTip(endpoint, target);
        var details = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { endpoint, live.Indicator } };
        bar.Children.Add(details);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        if (server.Protocol == Protocol.RDP)
        {
            live.Quality.VerticalAlignment = VerticalAlignment.Center;
            live.Quality.Margin = new Thickness(0, 0, 6, 0);
            ToolTipService.SetToolTip(live.Quality, "Connection speed reported by Windows · 4 is fastest");
            actions.Children.Add(live.Quality);
        }
        Grid.SetColumn(actions, 1);
        bar.Children.Add(actions);
        Grid.SetColumnSpan(bar, 2);
        panel.Children.Add(bar);
        Grid.SetRow(live.Cell, 1);
        panel.Children.Add(live.Cell);
        tab.Content = panel;
        var disconnect = ActionButton("Cancel", (_, _) => CloseSession(tab));
        var keyboard = ActionButton("Focus desktop", (_, _) => (live.Surface as RdpSurface)?.FocusDesktop());
        var desktopActions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Visibility = Visibility.Collapsed };
        var lanActions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Visibility = Visibility.Collapsed };
        var returnToRdp = ActionButton("Return to RDP", async (_, _) =>
        {
            if (live == ActiveSession && live.Surface is SharedSurface { AtConsole: true, CanControl: true } &&
                pairedProfile?.Protocol == Protocol.RDP && library.Servers.Contains(pairedProfile))
                await Guard(() => Connect(pairedProfile, true));
        });
        live.Indicator.TextTrimming = TextTrimming.CharacterEllipsis;
        live.Indicator.TextWrapping = TextWrapping.NoWrap;
        Live? confirmationTab = null;
        var lanHistory = new Queue<string>();
        void Report(Status status)
        {
            if (token.IsCancellationRequested || live.State.Phase is Phase.Disconnected or Phase.Failed) return;
            bool wasMoving = live.State.Phase == Phase.Reconnecting;
            if (shared && status != live.State)
            {
                if (lanHistory.Count == 10) lanHistory.Dequeue();
                lanHistory.Enqueue($"{DateTime.Now:HH:mm:ss}  {status.Message}");
            }
            live.State = status;
            if (status.Phase != Phase.Connected && controlledTab == live) PauseAgent("Connection changed");
            if (status.Phase != Phase.Connected) live.ResetTools?.Invoke();
            PaintStatus();
            live.Indicator.Text = status.Phase == Phase.Connected && server.Protocol == Protocol.RDP
                ? "Connected · Ctrl+Alt returns the keyboard" : status.Message;
            bool displayOnly = status.Phase == Phase.Connecting && live.Surface is RdpSurface { DisplayConnected: true };
            desktopActions.Visibility = VisibilityFor(displayOnly || status.Phase == Phase.Connected &&
                (!shared || live.Surface is SharedSurface { CanControl: true }));
            lanActions.Visibility = VisibilityFor(shared && status.Phase == Phase.Connected);
            bool physicalControl = status.Phase == Phase.Connected && pairedProfile?.Protocol == Protocol.RDP && !server.ViewOnly &&
                live.Surface is SharedSurface { AtConsole: true, CanControl: true };
            returnToRdp.Visibility = VisibilityFor(physicalControl);
            if (physicalControl)
                recentConsoles[server.Id] = (pairedProfile!.Identity, server, Environment.TickCount64);
            else if (status.Phase == Phase.Connected && server.Protocol == Protocol.RDP)
                recentConsoles.Remove(server.Id);
            if (shared && !wasMoving && status.Phase == Phase.Reconnecting && pairedProfile != null)
            {
                confirmationTab = handoffFrom != null && sessions.ContainsKey(handoffFrom.Tab) ? handoffFrom :
                    sessions.Values.FirstOrDefault(l => l.Server.Identity == pairedProfile.Identity && l.State.Phase == Phase.Connected);
                if (ActiveSession == live && confirmationTab != null && !dialogOpen)
                    Tabs.SelectedItem = confirmationTab.Tab;
            }
            if (confirmationTab != null && status.Phase is Phase.Connected or Phase.Disconnected or Phase.Failed)
            {
                if (ActiveSession == confirmationTab && !dialogOpen &&
                    (live.Surface is SharedSurface { AtConsole: true } || confirmationTab.State.Phase is Phase.Disconnected or Phase.Failed))
                    Tabs.SelectedItem = live.Tab;
                if (physicalControl && confirmationTab == handoffFrom)
                {
                    var original = confirmationTab;
                    DispatcherQueue.TryEnqueue(() =>
                    {
                        if (!token.IsCancellationRequested && live.State.Phase == Phase.Connected &&
                            original.State.Phase is Phase.Disconnected or Phase.Failed) CloseSession(original.Tab);
                    });
                }
                confirmationTab = handoffFrom = null;
            }
            if (setupTools && status.Phase == Phase.Connected)
            {
                setupTools = false;
                DispatcherQueue.TryEnqueue(async () =>
                {
                    if (ActiveSession == live && live.ShowTools != null && !token.IsCancellationRequested)
                        await Guard(live.ShowTools);
                });
            }
            disconnect.Content = displayOnly ? "Disconnect" : status.Phase switch { Phase.Connected => "Disconnect", Phase.Connecting or Phase.Reconnecting => "Cancel", _ => "Close" };
            if (status.Phase != Phase.Connected) live.Quality.Text = "";
            live.RefreshToolbar?.Invoke();
            RefreshTabTitles();
            if (status.Phase is Phase.Disconnected or Phase.Failed)
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (token.IsCancellationRequested || live.State != status) return;
                    if (server.Protocol == Protocol.RDP && ActiveSession == live && !dialogOpen)
                    {
                        var waiting = sessions.Values.FirstOrDefault(l => l.Server.Id == server.Id &&
                            l.Server.Protocol == Protocol.Companion && l.State.Phase == Phase.Reconnecting);
                        if (waiting != null) Tabs.SelectedItem = waiting.Tab;
                    }
                    live.Surface?.Dispose();
                    live.Surface = null;
                    live.Cell.Children.Clear();
                    var retry = ActionButton("Reconnect", async (_, _) =>
                        await Guard(() => shared && pairedProfile != null ? JoinDesktop(pairedProfile, live) : Reconnect(live)));
                    retry.HorizontalAlignment = HorizontalAlignment.Center;
                    var result = new StackPanel { Spacing = 16, MaxWidth = 640, Padding = new Thickness(18),
                        VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center,
                        Children = { Label(status.Message, 18) } };
                    if (status.Phase == Phase.Failed && !string.IsNullOrWhiteSpace(status.Details?.LocalExplanation))
                        result.Children.Add(Label(status.Details.LocalExplanation));
                    if (server.Protocol == Protocol.RDP && server.Gateway.Length == 0 &&
                        status.Code is 263 or 1798 or 6919 or 1542 or 1030)
                    {
                        result.Children.Add(Label($"Windows checks {server.Address}. The tab title is only a display name."));
                        var check = ActionButton("Check certificate", async (_, _) => await Guard(() => CheckCertificate(server, live)));
                        check.HorizontalAlignment = HorizontalAlignment.Center;
                        result.Children.Add(check);
                    }
                    if (status is { Code: 263 or 1798 or 6919 or 1542 or 1030, Details.Interactive: false })
                    {
                        var prompt = ActionButton("Sign in with Windows prompt", async (_, _) =>
                            await Guard(() => Connect(server, false, replace: live)));
                        prompt.HorizontalAlignment = HorizontalAlignment.Center;
                        result.Children.Add(prompt);
                    }
                    if (server is { Protocol: Protocol.RDP, Gateway.Length: 0 })
                    {
                        var tools = ActionButton("WinRM tools", async (_, _) => await Guard(() => WinRmTools(server, live)));
                        tools.HorizontalAlignment = HorizontalAlignment.Center;
                        result.Children.Add(tools);
                    }
                    if (status.CanWatch(server)) _ = Guard(() => WatchRestart(live, result, retry));
                    else result.Children.Add(retry);
                    if (consoleOnly)
                        result.Children.Add(Label("Console only · Check that Companion is running and Windows is unlocked. Reconnect retries only the console."));
                    else if (shared && pairedProfile != null && library.Servers.Contains(pairedProfile))
                    {
                        result.Children.Add(Label("If Windows is locked or Companion is offline, use RDP to sign in or check Tools."));
                        var signIn = ActionButton("Open RDP", async (_, _) => await Guard(async () =>
                        {
                            if (!library.Servers.Contains(pairedProfile))
                                throw new InvalidOperationException("The saved profile changed. Open it from Connections.");
                            var open = sessions.Values.FirstOrDefault(l => l.Server.Identity == pairedProfile.Identity &&
                                l.State.Phase is Phase.Connected or Phase.Connecting or Phase.Reconnecting);
                            if (open != null) Tabs.SelectedItem = open.Tab;
                            else await Connect(pairedProfile, true, replace: live);
                        }));
                        signIn.HorizontalAlignment = HorizontalAlignment.Center;
                        result.Children.Add(signIn);
                    }
                    live.Cell.Children.Add(new ScrollViewer { Content = result, VerticalContentAlignment = VerticalAlignment.Center });
                });
        }

        if (server.Protocol == Protocol.RDP)
        {
            ToolTipService.SetToolTip(keyboard, "Send shortcuts to the remote desktop. Press and release Ctrl+left Alt alone to return here.");
            desktopActions.Children.Add(keyboard);
            var win = ActionButton("Win", (_, _) => (live.Surface as RdpSurface)?.ShowRemoteStart());
            ToolTipService.SetToolTip(win, "Open Start on the remote PC");
            AutomationProperties.SetName(win, "Send Windows key");
            desktopActions.Children.Add(win);
            desktopActions.Children.Add(ActionButton("Display", async (_, _) => await Guard(() => ChooseDisplay(live, false))));
            desktopActions.Children.Add(ActionButton("Full screen", async (_, _) => await Guard(() => ChooseDisplay(live, true))));
            actions.Children.Add(desktopActions);
            var tools = ToolPanel(live, out var toggleTools);
            Grid.SetRow(tools, 1);
            Grid.SetColumn(tools, 1);
            panel.Children.Add(tools);
            desktopActions.Children.Add(toggleTools);
        }
        else if (shared)
        {
            desktopActions.Children.Add(ActionButton("Win", (_, _) => (live.Surface as SharedSurface)?.RemoteStart()));
            desktopActions.Children.Add(ActionButton("Release input", (_, _) => (live.Surface as SharedSurface)?.Release()));
            actions.Children.Add(desktopActions);
            lanActions.Children.Add(ActionButton("Clipboard & files", async (_, _) =>
            {
                if (ActiveSession == live && live.Surface is SharedSurface desktop)
                    await Guard(() => ShowConsoleTransfers(live, desktop));
                live.RefreshToolbar?.Invoke();
            }));
            lanActions.Children.Add(ActionButton("Stream", async (_, _) =>
            {
                if (live.Surface is SharedSurface desktop) await Guard(() => ShowStreamOptions(desktop));
                live.RefreshToolbar?.Invoke();
            }));
            lanActions.Children.Add(ActionButton("Sound", (_, _) =>
            {
                if (ActiveSession == live && live.Surface is SharedSurface { AtConsole: true, Legacy: false } desktop)
                    desktop.Configure(desktop.Fast, desktop.Hardware, !desktop.Sound, desktop.Gamepad);
                live.RefreshToolbar?.Invoke();
            }));
            lanActions.Children.Add(ActionButton("Gamepad", (_, _) =>
            {
                if (ActiveSession == live && live.Surface is SharedSurface { CanControl: true } desktop)
                    desktop.Configure(desktop.Fast, desktop.Hardware, desktop.Sound, !desktop.Gamepad);
                live.RefreshToolbar?.Invoke();
            }));
            var full = ActionButton("Full screen", async (_, _) => await Guard(() =>
            {
                if (live == ActiveSession && live.Surface is SharedSurface desktop && live.State.Phase == Phase.Connected)
                    FullScreenLan(live, desktop, panel);
                return Task.CompletedTask;
            }));
            ToolTipService.SetToolTip(full, "Press and release Ctrl+Alt to return to the window");
            lanActions.Children.Add(full);
            if (!consoleOnly) lanActions.Children.Add(returnToRdp);
            actions.Children.Add(lanActions);
        }
        else
        {
            actions.Children.Add(ActionButton("Paste", async (_, _) => await Guard(() => PasteTerminal(live))));
            actions.Children.Add(ActionButton("SFTP", async (_, _) => await Guard(() => Transfer(live))));
        }
        var log = shared ? new LanLog(App.Folder) : null;
        actions.Children.Add(ActionButton("Report", async (_, _) => await Guard(async () =>
        {
            var report = new TextBox { AcceptsReturn = true, Text = live.State.Report(server.Protocol) +
                (live.Surface is RdpSurface rdp ? "\n\n" + rdp.DisplaySummary : "") +
                (live.Surface is SharedSurface desktop ? "\n\n" + desktop.Statistics : "") +
                (log == null ? "" : "\n\n" + log.Summary + "\n\nLAN activity\n" + string.Join("\n", lanHistory) + "\n\n" + log.Report),
                IsReadOnly = true, TextWrapping = TextWrapping.Wrap };
            if (await Ask("Connection report", report, log?.Available == true ? "Open log folder" : "", cancel: "Close")
                == ContentDialogResult.Primary)
            {
                var folder = await Windows.Storage.StorageFolder.GetFolderFromPathAsync(Path.Combine(App.Folder, "Diagnostics"));
                await Windows.System.Launcher.LaunchFolderAsync(folder);
            }
        })));
        actions.Children.Add(disconnect);
        SessionToolbar(live, bar, actions, endpoint, disconnect);
        sessions.Add(tab, live);
        RefreshTabTitles();
        Tabs.TabItems.Add(tab);
        if (!background) Tabs.SelectedItem = tab;
        UpdateFooter();
        try
        {
            if (!background && !live.Cell.IsLoaded)
            {
                var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                live.Cell.Loaded += (_, _) => ready.TrySetResult();
                await ready.Task.WaitAsync(TimeSpan.FromSeconds(8), token);
            }
            token.ThrowIfCancellationRequested();
            var defaults = preferences.For(pairedProfile ?? server);
            live.Surface = server.Protocol == Protocol.RDP
                ? new RdpSurface(this, server, Report, defaults.Display) {
                    SetupCompanion = setupTools,
                    MovingToConsole = () => sessions.Values.Any(other => other.Server.Id == server.Id &&
                        other.Server.Protocol == Protocol.Companion && other.State.Phase == Phase.Reconnecting),
                    ReleaseFocus = () =>
                    {
                        if (controlledTab == live) PauseAgent("Keyboard returned to host");
                        if (App.BackgroundSmoke || ActiveSession != live || dialogOpen || token.IsCancellationRequested) return;
                        Activate();
                        if (!keyboard.Focus(FocusState.Keyboard)) SettingsButton.Focus(FocusState.Keyboard);
                    },
                    KeyboardChanged = active =>
                    {
                        if (live.State.Phase == Phase.Connected)
                            live.Indicator.Text = active ? "Remote keyboard · Ctrl+Alt to return" : "Connected · Local keyboard";
                    },
                    KeyboardWarning = message => live.Indicator.Text = message,
                    NetworkQuality = quality => live.Quality.Text = quality is >= 1 and <= 4 ? $"Link {quality}/4" : "",
                    ResizeUnavailable = () => live.Indicator.Text = "Live resize unavailable · Fitting desktop",
                    CloseRequested = () => CloseSession(tab)
                }
                : shared ? new SharedSurface(Hwnd, server, Report, message => live.Indicator.Text = message, log!) {
                    Profile = pairedProfile,
                    RequestConsole = () => handoffFrom != null && ActiveSession == live && !dialogOpen &&
                        handoffFrom.State.Phase == Phase.Connected && !handoffFrom.Stop.IsCancellationRequested &&
                        pairedProfile != null && library.Servers.Contains(pairedProfile)
                }
                : new SshSurface(server, Report, VerifyKey, defaults.TerminalSize) {
                    PasteRequested = async () => await Guard(() => PasteTerminal(live))
                };
            if (live.Surface is SharedSurface lan)
                lan.Configure(defaults.Fast, defaults.Hardware, defaults.Sound, defaults.Gamepad && !server.ViewOnly);
            live.Surface.Show(ActiveSession == live && !dialogOpen);
            await live.Surface.StartAsync(live.Cell, password, token);
            if (replaceAfterSetup != null) CloseSession(replaceAfterSetup.Tab);
        }
        catch (Exception ex)
        {
            if (App.Smoke && !token.IsCancellationRequested) File.AppendAllText(Path.Combine(App.Folder, "errors.txt"), ex.ToString());
            Report(setupTools && ex is not NotSupportedException
                ? new(Phase.Failed, "Could not share the setup drive. Check the extracted MyRDP package and drive redirection settings.")
                : server.Protocol == Protocol.RDP && ex is NotSupportedException && server.Gateway.Length > 0
                ? new(Phase.Failed, "RD Gateway unavailable. Check the Windows RDP client. Direct connection is disabled.")
                : SshSurface.Describe(ex));
        }
    }
}
