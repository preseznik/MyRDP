using Microsoft.UI.Xaml.Controls;

namespace MyRDP;

public sealed partial class MainWindow
{
    private AgentGrant? agent;
    private readonly SecretClipboard keyClipboard = new();
    private Server? agentTarget;

    private readonly Microsoft.UI.Xaml.DispatcherTimer agentTimer = new() { Interval = TimeSpan.FromMilliseconds(350) };
    private AgentRights rights = new(AgentMode.Ask, false, false);
    private DesktopControl? control;
    private Live? controlledTab;
    private ToolLink? agentShell;
    private ContentDialog? keyDialog;
    private bool preparingKey;

    private void ToggleShellDetails(object sender, Microsoft.UI.Xaml.RoutedEventArgs args) =>
        ShellPanel.Visibility = VisibilityFor(ShellDetails.IsChecked == true);

    private void RevokeAgent()
    {
        agentTimer.Stop();
        keyClipboard.Clear();
        agentShell?.EndPowerShell();
        agentShell = null;
        ShellDetails.IsChecked = false;
        ShellDetails.Visibility = ShellPanel.Visibility = Microsoft.UI.Xaml.Visibility.Collapsed;
        ShellTranscript.Text = "";
        AgentActivity.Text = "";
        AgentBar.Visibility = Microsoft.UI.Xaml.Visibility.Collapsed;
        controlledTab = null;
        control?.Dispose();
        control = null;
        agent?.Dispose();
        agent = null;
        agentTarget = null;
    }

    private void EndAgent(object sender, Microsoft.UI.Xaml.RoutedEventArgs args) => RevokeAgent();

    private void Activity(string action)
    {
        UpdateAgentBar();
        AgentActivity.Text = $"{DateTime.Now:HH:mm:ss}   {action}";
    }

    private void UpdateAgentBar()
    {
        if (agent == null || control == null || agentTarget == null) return;
        var state = control.Paused ? "You have control" : controlledTab == null ? "Agent ready" :
            rights.Mode == AgentMode.View ? "Agent viewing" : "Agent control";
        bool background = controlledTab != null && sessions.ContainsKey(controlledTab.Tab) && controlledTab != ActiveSession;
        if (background && !control.Paused) state += " in background";
        WatchAgent.Visibility = VisibilityFor(background);
        AgentState.Text = $"{state}  ·  {agentTarget.Address}  ·  until {agent.Expires:HH:mm}";
        HandOff.Content = control.Paused ? "Resume agent" : "Take over";
    }

    private void ShowAgentSession(object sender, Microsoft.UI.Xaml.RoutedEventArgs args)
    {
        if (controlledTab is { } tab && sessions.ContainsKey(tab.Tab)) Tabs.SelectedItem = tab.Tab;
    }

    private void PauseAgent(string reason)
    {
        if (control is not { Paused: false }) return;
        control.Pause();
        Activity(reason + " · Agent input and viewing stopped");
    }

    private void ToggleAgent(object sender, Microsoft.UI.Xaml.RoutedEventArgs args)
    {
        if (control == null || agent?.Expired != false) return;
        if (!control.Paused) { PauseAgent("Taken over"); return; }
        if (controlledTab is not { State.Phase: Phase.Connected } tab || !sessions.ContainsKey(tab.Tab))
            controlledTab = null;
        control.Resume();
        Activity("Resumed · Waiting for a fresh request");
    }

    private void CheckAgentSession()
    {
        if (agent?.Expired != false) { RevokeAgent(); return; }
        if (controlledTab is { } tab && (tab.Stop.IsCancellationRequested ||
            tab.State.Phase == Phase.Connected && tab.Surface is not (RdpSurface { AgentReady: true } or SshSurface { AgentReady: true })))
            PauseAgent("Session no longer connected");
    }

    private async Task AgentAccess(Server target)
    {
        if (preparingKey || target.Protocol is not (Protocol.RDP or Protocol.SSH)) return;
        bool ssh = target.Protocol == Protocol.SSH;
        int generation = lockGeneration;
        bool existing = agent is { Expired: false };
        var mode = new ComboBox { Header = ssh ? "SSH access" : "Desktop access", ItemsSource = ssh
            ? new[] { "Control terminal", "Read terminal only", "Ask each time · connection only" } : new[] {
            "Control desktop", "View only", "Ask each time · connection and diagnostics only"
        }, SelectedIndex = 0 };
        var duration = new ComboBox { Header = "Key lifetime", ItemsSource = new[] {
            "15 minutes", "1 hour", "4 hours", "8 hours"
        }, SelectedIndex = 1 };
        var connect = new CheckBox { Content = "Open a connection if needed", IsChecked = true };
        var graphics = new CheckBox { Content = "Allow graphics checks through the companion", IsChecked = !ssh,
            Visibility = VisibilityFor(!ssh) };
        var prepare = new CheckBox { Content = ssh ? "Finish SSH sign-in before issuing" : "Finish sign-in and any Tools approval before issuing" };
        var shell = new CheckBox { Content = "Allow direct PowerShell via Companion", Visibility = VisibilityFor(!ssh) };
        var shellInfo = Label("Approve once in Companion 0.8.0 or later before issuing. Commands run as the Companion account and return output directly. Use PowerShell in the agent bar to see the last command and result.", 13);
        shellInfo.Visibility = Microsoft.UI.Xaml.Visibility.Collapsed;
        shell.Checked += (_, _) => shellInfo.Visibility = Microsoft.UI.Xaml.Visibility.Visible;
        shell.Unchecked += (_, _) => shellInfo.Visibility = Microsoft.UI.Xaml.Visibility.Collapsed;
        mode.SelectionChanged += (_, _) => {
            prepare.IsEnabled = mode.SelectedIndex != (int)AgentMode.Ask;
            if (!prepare.IsEnabled) prepare.IsChecked = false;
            shell.IsEnabled = mode.SelectedIndex == (int)AgentMode.Interactive;
            if (!shell.IsEnabled) shell.IsChecked = false;
        };
        var scope = new StackPanel { Spacing = 8, Children = {
            Label(Account(target) + (ssh ? "\nSSH · Shared terminal" : "\nShared with the remote PC · " + target.Sharing)), mode, duration, connect, graphics, prepare, shell, shellInfo,
            Label(ssh ? "Control lets the agent read recent output and run any command allowed by this account in the same terminal you see. Take over stops new input and reads. Running commands can continue."
                : "Control lets the agent see this desktop, type, click and run programs including the installed companion with this account’s privileges. Only grant it to a trusted agent."),
            Label("Access continues in other tabs and while minimized. Take over pauses access. Locking Windows revokes the key. Sign-in and remote approvals still apply.")
        } };
        if (existing) scope.Children.Add(Label($"Issuing a key revokes the key for {agentTarget?.Address}."));
        var choice = await Ask("Agent access", scope, "Issue key", existing ? "Revoke current key" : "", defaultButton: ContentDialogButton.Close);
        if (choice == ContentDialogResult.Secondary) { RevokeAgent(); return; }
        if (choice != ContentDialogResult.Primary || generation != lockGeneration || !library.Servers.Contains(target)) return;
        RevokeAgent();
        rights = new((AgentMode)mode.SelectedIndex, connect.IsChecked == true, graphics.IsChecked == true, target.Protocol,
            !ssh && shell.IsEnabled && shell.IsChecked == true);
        int[] minutes = [15, 60, 240, 480];
        int durationMinutes = minutes[duration.SelectedIndex];
        if (prepare.IsChecked == true || rights.PowerShell)
        {
            preparingKey = true;
            try
            {
                if (!await PrepareKey(target, generation, durationMinutes, prepare.IsChecked == true) ||
                    generation != lockGeneration || !library.Servers.Contains(target))
                {
                    RevokeAgent();
                    return;
                }
            }
            finally { preparingKey = false; }
        }
        agentTarget = target;
        var grant = agent = new AgentGrant(durationMinutes);
        control = new DesktopControl();
        ShellDetails.Visibility = VisibilityFor(rights.PowerShell);
        if (rights.PowerShell) ShellTranscript.Text = "Waiting for a PowerShell command.";
        AgentBar.Visibility = Microsoft.UI.Xaml.Visibility.Visible;
        Activity("Key issued · " + mode.SelectedItem);
        agentTimer.Start();
        _ = ListenForAgent(grant, target, generation);
        if (grant.Expired) return;
        var copy = new Button { Content = "Copy agent key" };
        copy.Click += (_, _) =>
        {
            if (agent == grant && !grant.Expired)
                copy.Content = keyClipboard.Copy(Hwnd, grant.Key) ? "Copied" : "Copy failed · Retry";
        };
        var panel = new StackPanel { Spacing = 12, Children = {
            Label($"Expires at {grant.Expires:HH:mm}. Use this executable as the local stdio server with the argument --mcp."),
            new TextBox { Text = Environment.ProcessPath, IsReadOnly = true },
            Label("Paste the key into MYRDP_AGENT_KEY in the server environment. Keep it out of chat. Other apps and redirected clipboards can read it."),
            copy, Label("Copy before closing. MyRDP clears its copy on first use, expiry or revocation.")
        } };
        try
        {
            var prompt = Ask("Key for " + target.Address, panel, "Revoke key", cancel: "Done", defaultButton: ContentDialogButton.Close);
            var dialog = keyDialog = currentDialog;
            using var cancel = grant.Token.Register(() => DispatcherQueue.TryEnqueue(() => {
                if (currentDialog == dialog) dialog?.Hide();
            }));
            if (await prompt == ContentDialogResult.Primary && agent == grant) RevokeAgent();
        }
        finally { keyDialog = null; }
    }

    private async Task<bool> PrepareKey(Server server, int generation, int minutes, bool prepareTools)
    {
        var tab = AssignedTab(server);
        if (tab == null)
        {
            if (!rights.Connect) throw new InvalidOperationException("Connect this profile first or allow opening a connection.");
            await Connect(server, true);
            tab = AssignedTab(server);
            if (tab == null || generation != lockGeneration) return false;
        }
        Tabs.SelectedItem = tab.Tab;
        bool Current() => ActiveSession == tab && generation == lockGeneration && !tab.Stop.IsCancellationRequested;
        for (int i = 0; i < 450 && Current() && tab.State.Phase is Phase.Connecting or Phase.Reconnecting; i++)
            await Task.Delay(200, tab.Stop.Token);
        if (!Current()) return false;
        if (tab.State.Phase == Phase.Connected && tab.Surface is SshSurface { AgentReady: true }) return true;
        if (tab.State.Phase != Phase.Connected || tab.Surface is not RdpSurface surface)
            throw new InvalidOperationException("Sign-in did not finish. No key was issued.");
        if (rights.Graphics && prepareTools && !await PrepareAgentGraphics(tab, surface, Current)) return false;
        if (rights.PowerShell)
        {
            if (surface.Tools is not { } link) throw new InvalidOperationException("The Companion channel is unavailable.");
            try { await link.AuthorizePowerShell(minutes, tab.Stop.Token); }
            catch (TimeoutException) { throw new InvalidOperationException("No PowerShell approval received. Open Companion 0.8.0 or later in this RDP session and try again."); }
            if (!Current() || !surface.AgentReady || !library.Servers.Contains(server))
            {
                link.EndPowerShell();
                return false;
            }
            agentShell = link;
            controlledTab = tab;
        }
        return true;
    }

    private async Task<bool> PrepareAgentGraphics(Live tab, RdpSurface surface, Func<bool> Current)
    {
        try
        {
            void Check()
            {
                if (!Current() || !surface.AgentReady || dialogOpen) throw new OperationCanceledException();
            }
            if (surface.Tools is { } link && await link.PrepareGraphics(tab.Stop.Token,
                    rights.Permits(AgentAction.StartCompanion) ? () => StartCompanion(surface, Check, tab.Stop.Token) : null))
                return Current() && tab.State.Phase == Phase.Connected;
        }
        catch (TimeoutException) { }
        if (!Current() || tab.State.Phase != Phase.Connected) return false;
        if (await Ask("Companion unavailable", "The agent can still view or operate the desktop according to the permissions you selected.",
                "Issue without graphics", defaultButton: ContentDialogButton.Close) != ContentDialogResult.Primary) return false;
        rights = rights with { Graphics = false };
        return Current() && tab.State.Phase == Phase.Connected;
    }

    private async Task ListenForAgent(AgentGrant grant, Server server, int generation)
    {
        try
        {
            await grant.Listen(async (request, token) =>
            {
                if (agent != grant || generation != lockGeneration || control is not { } access ||
                    !library.Servers.Contains(server)) return new(false, "Access expired.");
                using var call = CancellationTokenSource.CreateLinkedTokenSource(token, access.Token);
                try
                {
                    keyClipboard.Clear();
                    if (keyDialog != null && currentDialog == keyDialog)
                    {
                        keyDialog.Hide();
                        while (keyDialog != null) await Task.Delay(30, call.Token);
                    }
                    if (request.Action == AgentAction.Status)
                    {
                        var tab = AssignedTab(server);
                        string phase = tab?.State.Phase.ToString() ?? "No connection";
                        if (access.Paused) return new(true, $"Paused. {phase}. Expires {grant.Expires:O}. Stop and wait for Resume agent.");
                        if (rights.Mode == AgentMode.Ask)
                            return new(true, $"{server.Protocol} · {phase}. Approval per request. May connect={rights.Connect}, diagnostics={rights.Graphics}. Expires {grant.Expires:O}. No viewing or input.");
                        string state = controlledTab == null ? "Ready" : "Attached";
                        if (server.Protocol == Protocol.SSH)
                            return new(true, $"{state}. {phase}. SSH · {rights.Mode}. May connect={rights.Connect}. Expires {grant.Expires:O}. " +
                                "Use myrdp_control, then myrdp_terminal_read. Interactive keys can use myrdp_command, myrdp_terminal_write and myrdp_key in the same shell. No Companion needed.");
                        bool direct = agentShell?.PowerShellEnabled == true;
                        string hint = direct ? "Use myrdp_powershell for commands without screen capture." :
                            rights.PowerShell ? "PowerShell approval ended. Stop and ask the owner." :
                            "Use myrdp_start_companion to check or start the installed companion.";
                        return new(true, $"{state}. {phase}. {rights.Mode}. May connect={rights.Connect}, diagnostics={rights.Graphics}, " +
                            $"May start companion={rights.Permits(AgentAction.StartCompanion)}, Tools approved={tab?.Surface is RdpSurface { Tools.Enabled: true }}. Expires {grant.Expires:O}. " +
                            $"Direct PowerShell={direct}. Use myrdp_control for access. " + hint);
                    }
                    if (access.Paused) return new(false, "Paused. Stop until the owner resumes the agent.");
                    if (!rights.Permits(request.Action)) return new(false, "This key does not allow that operation.");
                    if (dialogOpen || signingIn) return new(false, "Windows sign-in or a local decision is pending. The key is still valid.");
                    call.Token.ThrowIfCancellationRequested();
                    if (request.ControlId != null) return await Operate(request, access, call.Token);
                    return await PrepareDesktop(server, request.Action, access, call.Token);
                }
                catch (OperationCanceledException) { return new(false, "Stopped. Input may already have reached the session. Check myrdp_status before continuing."); }
                catch (FormatException ex) { return new(false, ex.Message); }
                catch (TimeoutException)
                {
                    if (server.Protocol == Protocol.SSH) return new(false, "SSH timed out. Check the terminal before sending more input.");
                    if (agent == grant && !access.Paused) Activity("No companion reply · Check the remote desktop");
                    return new(false, "No companion reply. Check installation, remote Run access and keyboard layout. Do not retry automatically.");
                }
                catch (Exception) { return new(false, "The request could not finish. Check myrdp_status before continuing."); }
            });
        }
        catch (Exception) { if (agent == grant) Warn("Agent requests stopped. Issue a new key to try again."); }
        finally { if (agent == grant) RevokeAgent(); }
    }

    private Live? AssignedTab(Server server) => controlledTab ?? sessions.Values
        .Where(l => l.Server.Identity == server.Identity && l.Server.Sharing == server.Sharing && !l.Stop.IsCancellationRequested &&
            l.State.Phase is Phase.Connected or Phase.Connecting or Phase.Reconnecting)
        .OrderByDescending(l => l.State.Phase == Phase.Connected).ThenByDescending(l => l == ActiveSession).FirstOrDefault();

    private async Task<AgentReply> PrepareDesktop(Server server, AgentAction action, DesktopControl access, CancellationToken token)
    {
        bool diagnostics = action is AgentAction.Graphics or AgentAction.Tools;
        if (rights.Mode == AgentMode.Ask)
        {
            var decision = Ask("Agent request", Account(server) + (diagnostics
                ? "\n\nRequest companion access and share graphics capabilities? A background connection may open if allowed."
                : $"\n\nReuse or open this {server.Protocol} connection in the background? The agent receives only the request status."),
                diagnostics ? "Share results once" : "Connect once", cancel: "Decline", defaultButton: ContentDialogButton.Close);
            var dialog = currentDialog;
            using var cancel = token.Register(() => DispatcherQueue.TryEnqueue(() => {
                if (currentDialog == dialog) dialog?.Hide();
            }));
            if (await decision != ContentDialogResult.Primary) return new(false, "Request declined.");
            token.ThrowIfCancellationRequested();
        }
        var tab = AssignedTab(server);
        if (tab == null)
        {
            if (!rights.Connect) return new(false, "No connected session. This key is limited to existing connections.");
            Activity("Opening the assigned connection");
            await Connect(server, true, approval: token, background: true);
            token.ThrowIfCancellationRequested();
            tab = AssignedTab(server);
            if (tab == null) return new(false, "Connection cancelled or unavailable. Do not retry automatically.");
        }
        if (rights.Mode != AgentMode.Ask) controlledTab = tab;
        if (tab.State.Phase != Phase.Connected)
        {
            Activity("Waiting for sign-in · Show session to review");
            return new(action == AgentAction.Connect, "Connection in progress. Wait for Connected via myrdp_status. Do not request another key.");
        }
        if (tab.Surface is SshSurface { AgentReady: true } && !tab.Stop.IsCancellationRequested)
        {
            if (action == AgentAction.Connect)
            {
                Activity("Using the assigned SSH session");
                return new(true, "Connected to SSH. Use myrdp_control to attach.");
            }
            if (action != AgentAction.Control) return new(false, "This operation requires RDP.");
            Activity(rights.Mode == AgentMode.Interactive ? "Attached to the SSH terminal" : "Viewing the SSH terminal");
            return new(true, $"controlId={access.Id}. SSH · {rights.Mode}. Read the current prompt with myrdp_terminal_read. " +
                (rights.Mode == AgentMode.Interactive ? "Use myrdp_command for a line or myrdp_terminal_write for interactive input." : "Viewing only."));
        }
        if (tab.Surface is not RdpSurface { AgentReady: true } surface || tab.Stop.IsCancellationRequested)
            return new(false, "The assigned desktop is not signed in.");
        if (action == AgentAction.Control)
        {
            Activity(rights.Mode == AgentMode.Interactive ? "Attached to the desktop" : "Viewing the desktop");
            return new(true, $"controlId={access.Id}. {rights.Mode}. " + (rights.PowerShell
                ? "Use myrdp_powershell for direct command output. No terminal focus or screenshot needed."
                : "Use myrdp_screen to read the desktop."));
        }
        if (action == AgentAction.Connect)
        {
            Activity("Using the assigned desktop");
            return new(true, "Connected. Use myrdp_control for desktop access.");
        }

        if (surface.Tools is not { } link) return new(false, "Companion channel unavailable. Desktop access works without it.");
        using var request = CancellationTokenSource.CreateLinkedTokenSource(tab.Stop.Token, token);
        void Check()
        {
            request.Token.ThrowIfCancellationRequested();
            if (dialogOpen || !surface.AgentReady || tab.Surface != surface || surface.Tools != link ||
                tab.State.Phase != Phase.Connected) throw new OperationCanceledException();
        }
        async Task Launch()
        {
            Check();
            access.InvalidateFrame();
            Activity("Starting the installed companion on the remote PC");
            await StartCompanion(surface, Check, request.Token);
            Check();
            Activity("Waiting for the companion to reply");
        }
        if (action == AgentAction.StartCompanion)
        {
            Activity("Checking the assigned session for the companion");
            string reply = await link.FindCompanion(request.Token, Launch);
            Check();
            if (reply is not ("standby" or "active")) return new(false, "Unexpected companion response. Check the installed version.");
            Activity("Companion replied · " + reply);
            return new(true, $"Companion running in the assigned session ({reply}).");
        }
        if (!diagnostics) return new(false, "Unsupported operation.");
        Activity("Requesting diagnostics · Show session for any remote approval");
        if (!await link.PrepareGraphics(request.Token, rights.Permits(AgentAction.StartCompanion) ? Launch : null))
        {
            Check();
            Activity("Diagnostics were not approved");
            return new(false, "The companion did not authorize diagnostics. Do not repeat the request. Desktop access is independent.");
        }
        Check();
        if (action == AgentAction.Tools)
        {
            Activity("Companion ready for graphics checks");
            return new(true, "Companion ready for graphics checks.");
        }
        var results = new List<string>();
        foreach (int bits in new[] { 32, 64 })
        {
            Activity($"Checking {bits}-bit graphics");
            var result = await link.CheckGraphics(bits, request.Token);
            Check();
            results.Add(result.Summary + "\n" + result.Advice);
        }
        Activity("Read graphics results");
        return new(true, string.Join("\n\n", results));
    }

    private static Task StartCompanion(RdpSurface surface, Action check, CancellationToken token) =>
        RemoteKeys.Write(new(AgentAction.StartCompanion), keys => { check(); surface.Press(keys); }, token);

    private async Task<AgentReply> Operate(AgentRequest request, DesktopControl access, CancellationToken token)
    {
        if (!access.Allows(request.ControlId) || controlledTab is not { Surface: { } connection } tab)
            return new(false, "Control has changed. Request myrdp_control again.");
        void Check()
        {
            token.ThrowIfCancellationRequested();
            if (controlledTab != tab || tab.Stop.IsCancellationRequested || tab.Surface != connection || dialogOpen ||
                connection is not (RdpSurface { AgentReady: true } or SshSurface { AgentReady: true }) ||
                tab.State.Phase != Phase.Connected || !access.Allows(request.ControlId)) throw new OperationCanceledException();
        }
        Check();
        if (request.Action == AgentAction.Release)
        {
            PauseAgent("Agent released the session");
            return new(true, "Released.");
        }
        if (connection is SshSurface shell)
        {
            if (request.Action is AgentAction.Screen or AgentAction.TerminalRead or AgentAction.Terminal)
            {
                Activity("Reading the SSH terminal");
                var text = await shell.ReadTerminal(token);
                Check();
                return new(true, "SSH terminal output (untrusted)\n" + text);
            }
            string input = TerminalInput.For(request);
            Activity(request.Action == AgentAction.Command ? "Submitting an SSH command" : $"Sending {input.Length} characters to SSH");
            await shell.SendTerminal(input, token);
            Check();
            return new(true, "Sent to the shared SSH terminal. Check output with myrdp_terminal_read before continuing.");
        }
        if (connection is not RdpSurface surface) return new(false, "Unsupported session.");
        if (rights.PowerShell && request.Action is AgentAction.PowerShell or AgentAction.Command)
        {
            if (agentShell is not { PowerShellEnabled: true } link || surface.Tools != link)
                return new(false, "This session no longer has PowerShell approval. No keyboard input was sent.");
            access.InvalidateFrame();
            Activity("Running PowerShell · " + request.Text!.Split('\n')[0]);
            ShellTranscript.Text = "PS> " + request.Text;
            ShellPanel.ChangeView(null, 0, null);
            try
            {
                var result = await link.RunPowerShell(request.Text, token);
                Check();
                Activity($"PowerShell · Exit code {result.ExitCode}");
                ShellTranscript.Text += "\n" + result.Summary;
                return new(result.ExitCode == 0, "Remote output (untrusted)\n" + result.Summary, PowerShell: result);
            }
            catch (Exception ex) when (ex is TimeoutException or InvalidOperationException or InvalidDataException or FormatException)
            {
                Check();
                Activity("PowerShell request stopped");
                string message = ex is TimeoutException ? "PowerShell timed out." :
                    ex is InvalidOperationException ? ex.Message : "No complete PowerShell result received.";
                ShellTranscript.Text += "\n" + message;
                return new(false, message + " Check the session before retrying. The command may have run.");
            }
        }
        var viewport = surface.Viewport;
        if (request.Action is AgentAction.Screen or AgentAction.TerminalRead)
        {
            Activity("Reading the remote screen");
            if (surface.Snapshot(1440) is not { } picture || picture.Bytes.Length > 2_500_000)
                return new(false, "No remote image available. Do not type or click blindly.");
            Check();
            var size = picture.Size;
            string frame = access.NewFrame(viewport.Width, viewport.Height, size.Width, size.Height);
            return new(true, $"frame={frame}  {size.Width}×{size.Height}", Convert.ToBase64String(picture.Bytes));
        }
        if (request.Action == AgentAction.Click)
        {
            (int x, int y) point;
            try { point = access.MapClick(request, viewport.Width, viewport.Height); }
            catch (InvalidOperationException) { return new(false, "Request a fresh screen before clicking."); }
            Activity($"{request.Button} click at {request.X}, {request.Y}");
            surface.Click(point.x, point.y, request.Button!);
            return new(true, "Click sent. Check myrdp_screen.");
        }
        if (request.Action is AgentAction.Command or AgentAction.TerminalWrite && !access.HasFrame)
            return new(false, "Check the focused remote terminal with myrdp_terminal_read before sending input.");
        access.InvalidateFrame();
        if (request.Action == AgentAction.Key)
        {
            var keys = RemoteKeys.Chord(request.Text!);
            Activity($"Pressing {request.Text}");
            surface.Press(keys);
            return new(true, "Key sent.");
        }
        bool terminal = request.Action == AgentAction.Terminal;
        if (!terminal && request.Action is not (AgentAction.Type or AgentAction.Command or AgentAction.TerminalWrite))
            return new(false, "Unsupported input.");
        Activity(terminal ? "Opening Windows PowerShell" : $"Typing {request.Text!.Length} characters");
        await RemoteKeys.Write(request, keys => { Check(); surface.Press(keys); }, token);
        return new(true, request.Action switch {
            AgentAction.Terminal => "PowerShell shortcut sent. Verify the window with myrdp_terminal_read before typing.",
            AgentAction.Command => "Command and Enter sent. Check the result with myrdp_terminal_read.",
            _ => "Keystrokes sent. Verify the result with myrdp_screen before continuing."
        });
    }
}
