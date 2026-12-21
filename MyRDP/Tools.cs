using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text.Json;

namespace MyRDP;

public sealed partial class MainWindow
{
    private static LanPeer? PairedConsole(Server profile)
    {
        if (profile is not { Protocol: Protocol.RDP or Protocol.ConsoleOnly, Gateway.Length: 0 } ||
            !File.Exists(LanPeer.FileName(App.Folder, profile))) return null;
        try { return LanPeer.Read(App.Folder, profile); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or CryptographicException or JsonException)
        { return null; }
    }

    private async Task<LanPeer> RedeemCode(Server profile, ConsolePairing code)
    {
        using var identity = ShareTrust.Identity(App.Folder, true);
        using var viewer = new ShareViewer();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            var endpoint = new IPEndPoint(code.Address, ShareTrust.Port);
#if SMOKE_TESTS
            if (App.Smoke) endpoint = SmokeConsoleEndpoint();
#endif
            var access = await viewer.Pair(endpoint, identity, code, timeout.Token);
            return new LanPeer(profile.Identity, profile.Host, code.HostPin, access == ShareAccess.View);
        }
        catch (Exception ex) when (ex is IOException or SocketException or AuthenticationException or OperationCanceledException)
        {
            throw new InvalidOperationException("Could not verify the console. Check TCP port 49322 and retry with a fresh code from Companion.");
        }
    }

    private async void JoinSharedDesktop(object sender, RoutedEventArgs args)
    {
        if (Selected is { Protocol: Protocol.RDP, Gateway.Length: 0 } profile)
            await Guard(() => consolePrimary ? Connect(profile, true) : JoinDesktop(profile));
    }

    private Live? OpenLan(Server target) => sessions.Values.FirstOrDefault(l =>
        l.Server.Id == target.Id && l.Server.Protocol == Protocol.Companion &&
        l.Server.DesktopPin == target.DesktopPin && l.Server.Host == target.Host &&
        l.State.Phase is Phase.Connected or Phase.Connecting or Phase.Reconnecting);

    private async Task JoinDesktop(Server profile, Live? replace = null, Live? handoffFrom = null)
    {
        var saved = library.Servers.SingleOrDefault(s => s.Id == profile.Id &&
            s.Protocol is (Protocol.RDP or Protocol.ConsoleOnly) && s.Gateway.Length == 0);
        if (saved == null || saved.Protocol != profile.Protocol)
            throw new InvalidOperationException("Open the current saved connection again.");
        if (handoffFrom != null && (ActiveSession != handoffFrom || handoffFrom.State.Phase != Phase.Connected ||
            handoffFrom.Server.Identity != saved.Identity))
            throw new InvalidOperationException("The saved connection changed. Reopen this RDP session.");
        if (saved.Protocol == Protocol.ConsoleOnly && PairedConsole(saved) == null)
        {
            await Editor(saved, false);
            return;
        }
        if (saved.Protocol == Protocol.RDP && PairedConsole(saved) == null)
        {
            var open = sessions.Values.FirstOrDefault(l => l.Server.Identity == saved.Identity && l.State.Phase == Phase.Connected);
            if (open?.ShowTools != null)
            {
                Tabs.SelectedItem = open.Tab;
                await open.ShowTools();
                return;
            }
            var choice = await Ask("Pair console", new StackPanel { Spacing = 12, Children = {
                Label(saved.Name + "  ·  " + saved.Address, 17),
                Label("Choose Console only to set up Companion with WinRM or pair with a code. This changes the saved profile and never opens RDP."),
                Label("To keep both options, choose WinRM tools → Set up console from Details, or Tools → Pair console in an RDP session.", 13)
            } }, "Console only", "Open RDP");
            if (choice == ContentDialogResult.Primary) await Editor(saved, false, consoleOnly: true);
            else if (choice == ContentDialogResult.Secondary) await Connect(saved, true);
            return;
        }
        var target = LanPeer.Target(App.Folder, saved);
#if SMOKE_TESTS
        if (App.Smoke && saved.Protocol == Protocol.ConsoleOnly)
            target = target with { Host = IPAddress.Loopback.ToString(), Port = SmokeConsoleEndpoint().Port };
#endif
        if (OpenLan(target) is { } existing) { Tabs.SelectedItem = existing.Tab; return; }
        if (replace != null) CloseSession(replace.Tab);
        await OpenSession(target, null, pairedProfile: saved, handoffFrom: target.ViewOnly ? null : handoffFrom);
    }

    private async Task ViewExistingDesktop(Server server)
    {
        var port = new TextBox { Header = "VNC port", Text = "5900" };
        var view = new CheckBox { Content = "View only", IsChecked = true };
        var panel = new StackPanel { Spacing = 10, Children = {
            Label($"View the desktop already running on {server.Host}. This requires a VNC server sharing the physical display with X.509 security."),
            port, view,
            Label("TigerVNC handles sign-in separately. Your RDP password and clipboard stay private."),
            Label("No VNC server? For an attended session, open Quick Assist on both PCs with Ctrl+Windows+Q.")
        } };
        int number = 0;
        if (await Ask("View existing desktop", panel, "Continue", validate: () =>
            int.TryParse(port.Text, out number) && number is >= 1 and <= 65535 ? null : "Enter a port from 1 to 65535.")
            != ContentDialogResult.Primary) return;
        await LaunchVnc(DesktopSharing.FromRdp(server, number, view.IsChecked != false));
    }

    private async Task LaunchVnc(Server server)
    {
        string viewer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "TigerVNC", "vncviewer.exe");
        if (!File.Exists(viewer))
        {
            if (!await Confirm("TigerVNC viewer required", "Choose a local TigerVNC viewer executable. It opens in its own window and handles sign-in.", "Choose viewer")) return;
            viewer = await Pick(".exe");
        }
        var start = DesktopSharing.Viewer(server, viewer);
        if (!await Confirm("Open TigerVNC", $"{server.Address}\n{viewer}\n\n{(server.ViewOnly ? "View only" : "Interactive")} · X.509 encryption · Clipboard off\nVerify any certificate warning before continuing.", "Open viewer")) return;
        Process.Start(start)?.Dispose();
    }

    private record ToolFile(string Path, string Hash);
    private string ToolPath => Path.Combine(App.Folder, "tools.json");
    private Dictionary<string,ToolFile> ReadTools() => !File.Exists(ToolPath) ? [] :
        JsonSerializer.Deserialize<Dictionary<string,ToolFile>>(File.ReadAllBytes(ToolPath)) ?? throw new InvalidDataException();

    private ScrollViewer ToolPanel(Live live, out Button toggle)
    {
        var items = new StackPanel { Spacing = 6 };
        var lan = Label("", 13);
        var join = new Button { HorizontalAlignment = HorizontalAlignment.Stretch };
        AccentButton(join);
        var hostInfo = Label("", 13);
        hostInfo.Visibility = Visibility.Collapsed;
        hostInfo.RegisterPropertyChangedCallback(TextBlock.TextProperty, (_, _) =>
            hostInfo.Visibility = VisibilityFor(hostInfo.Text.Length != 0));
        var message = Label("", 13);
        var companion = Label("Companion", 15);
        var run = new Button { Content = "Run companion", HorizontalAlignment = HorizontalAlignment.Stretch,
            Visibility = Visibility.Collapsed };
        var cancel = new Button { Content = "Cancel copy", Visibility = Visibility.Collapsed };
        var refresh = new Button { Content = "Refresh", HorizontalAlignment = HorizontalAlignment.Stretch };
        var panel = new StackPanel { Spacing = 8, Children = {
            Label(live.Server.Name, 19), Label("RDP · " + live.Server.Address + (live.Server.User == "" ? "" : "\n" + live.Server.User), 13),
            lan, join, companion, hostInfo, message, run, refresh, cancel, items
        } };
        var view = new ScrollViewer { Width = 300, Padding = new Thickness(12), Content = panel, Visibility = Visibility.Collapsed };
        Server? Saved() => library.Servers.FirstOrDefault(s => s.Identity == live.Server.Identity && s.Gateway.Length == 0);
        bool Paired()
        {
            join.Visibility = Visibility.Collapsed;
            var profile = Saved();
            lan.Text = profile == null ? "Pairing requires a saved connection." : "Console · Not paired";
            if (profile == null || !File.Exists(LanPeer.FileName(App.Folder, profile))) return false;
            try
            {
                var target = LanPeer.Target(App.Folder, profile);
                bool open = OpenLan(target) != null;
                lan.Text = "LAN · " + target.Host + (target.ViewOnly ? " · View only" : " · Control");
                join.Content = open ? "Show console" : "Connect console";
                ToolTipService.SetToolTip(join, open || target.ViewOnly ? "Open this paired desktop" :
                    "Open LAN and confirm Move to console in RDP. With an older Companion, use Move in the sharing bar.");
                join.Visibility = Visibility.Visible;
                return true;
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or CryptographicException or JsonException)
            {
                lan.Text = "Pair this desktop again to use LAN.";
                return false;
            }
        }
        CancellationTokenSource? active = null;
        bool standby = false, setupStarted = false;
        int generation = 0;
        bool Current() => generation == lockGeneration && ActiveSession == live && live.State.Phase == Phase.Connected &&
            view.Visibility == Visibility.Visible && !live.Stop.IsCancellationRequested;
        live.ResetTools = () =>
        {
            view.Visibility = Visibility.Collapsed;
            active?.Cancel();
            items.Children.Clear();
        };
        cancel.Click += (_, _) => active?.Cancel();
        live.ShowTools = async () =>
        {
            generation = lockGeneration;
            view.Visibility = Visibility.Visible;
            bool setup = !setupStarted && (live.Surface as RdpSurface)?.SetupLetter != null;
            setupStarted |= setup;
            await Refresh(true, waitForSetup: setup);
        };
        toggle = ActionButton("Tools", async (_, _) =>
        {
            if (view.Visibility == Visibility.Visible) live.ResetTools();
            else await Guard(live.ShowTools);
        });
        refresh.Click += async (_, _) => await Guard(() => Refresh(true));
        run.Click += async (_, _) => await Guard(RunCompanion);
        join.Click += async (_, _) =>
        {
            if (Current() && Paired()) await Guard(() => JoinDesktop(live.Server, handoffFrom: live));
        };

        StackPanel Section(string name, bool expanded = false)
        {
            var body = new StackPanel { Spacing = 8 };
            items.Children.Add(new Expander { Header = name, IsExpanded = expanded, Content = body,
                HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch });
            return body;
        }

        async Task RunCompanion()
        {
            if (!Current() || active != null || live.Surface is not RdpSurface { Tools: not null } desktop) return;
            if (standby) { await Refresh(true, activate: true); return; }
            if (desktop.SetupLetter != null) { await Refresh(true, waitForSetup: true); return; }
            await Connect(live.Server with { Drives = false }, live.UsedSavedPassword, replace: live, setupTools: true);
        }

        async Task Refresh(bool requestAccess, bool activate = false, bool waitForSetup = false)
        {
            if (!Current() || active != null) return;
            items.Children.Clear();
            bool paired = Paired();
            if (requestAccess) { companion.Text = "Companion"; hostInfo.Text = ""; }
            if (!paired) AccentButton(run);
            var surface = live.Surface as RdpSurface;
            var link = surface?.Tools;
            void ShowAction(bool available)
            {
                standby = available;
                run.Content = available ? "Run companion" : surface?.SetupLetter == null ? "Set up or update" : "Check again";
                run.Visibility = Visibility.Visible;
            }
            string instructions = "If the old companion is open, select Stop and close first.\n\n" +
                $"On the remote desktop, open\nThis PC → {surface?.SetupLetter?.TrimEnd(':')} on {Environment.MachineName}\n→ {ToolWire.SetupName}\n\nConfirm setup to start it.";
            var check = requestAccess && link != null;
            if (link == null) message.Text = "The tools channel is unavailable. Reconnect to try again.";
            if (requestAccess) run.Visibility = Visibility.Collapsed;
            if (check) message.Text = waitForSetup
                ? instructions
                : activate ? "Approve Tools on the remote PC." : "Checking companion…";
            var graphics = new Button { Content = "Check graphics", HorizontalAlignment = HorizontalAlignment.Stretch, IsEnabled = false };
            var pair = new Button { Content = paired ? "Pair again" : "Pair console", HorizontalAlignment = HorizontalAlignment.Stretch,
                Visibility = VisibilityFor(Saved() != null), IsEnabled = false };
            if (!paired) { items.Children.Add(pair); AccentButton(pair); }
            var management = Section("Manage Companion");
            if (paired) management.Children.Add(pair);
            var display = ActionButton("Virtual display…", async (_, _) => await Guard(async () =>
            {
                if (!Current() || active != null || link?.Enabled != true) return;
                message.Text = await link.OpenDisplay(live.Stop.Token) == "opening"
                    ? "Review the display settings in Companion, then refresh here." : "Check Companion and refresh.";
            }));
            display.IsEnabled = false;
            management.Children.Add(display);
            var update = ActionButton("Update Companion…", async (_, _) => await Guard(async () =>
            {
                if (Current() && active == null && surface?.SetupLetter == null)
                    await Connect(live.Server with { Drives = false }, live.UsedSavedPassword, replace: live, setupTools: true);
            }));
            update.Visibility = VisibilityFor(surface?.SetupLetter == null);
            management.Children.Add(update);
            pair.Click += async (_, _) => await Guard(async () =>
            {
                if (!Current() || active != null || link?.Enabled != true || surface?.Tools != link) return;
                var server = live.Server;
                using var request = CancellationTokenSource.CreateLinkedTokenSource(live.Stop.Token);
                active = request;
                refresh.IsEnabled = items.IsHitTestVisible = false;
                try
                {
                    using var identity = ShareTrust.Identity(App.Folder, true);
                    string pin = ShareTrust.Pin(identity);
                    if (!await Confirm("Pair console?", server.Name + "  ·  " + server.Address +
                        "\n\nPair this Windows account for future connections without remote prompts. Choose permissions in the Companion window in this RDP session." +
                        "\n\nCheck that the viewer fingerprint starts with " + pin[..16] + ".", "Pair") ||
                        !Current() || request.IsCancellationRequested) return;
                    message.Text = "Choose viewing or control in the remote Companion window.";
                    string reply = await link.Pair(pin, request.Token);
                    if (!Current() || !library.Servers.Any(s => s.Identity == server.Identity)) return;
                    if (reply == "declined") { message.Text = "Pairing cancelled."; return; }
                    if (reply == "network") { message.Text = "The server needs a private IPv4 address."; return; }
                    if (!reply.StartsWith("paired|", StringComparison.Ordinal))
                    {
                        message.Text = "Pairing unavailable. Update Companion to 0.3.0 or later.";
                        return;
                    }
                    var peer = LanPeer.FromReply(server, reply);
                    peer.Save(App.Folder, server);
                    DisplaySelection();
                }
                catch (TimeoutException) { message.Text = "No pairing reply. Check Companion and try again."; }
                finally { refresh.IsEnabled = items.IsHitTestVisible = true; active = null; }
                if (Current() && Paired()) await Refresh(true);
            });
            var remote = Section("Remote tools", expanded: !paired);
            Section("Diagnostics").Children.Add(graphics);
            if (Saved() != null)
            {
                var agents = Section("Agent access");
                agents.Children.Add(ActionButton("Manage agent key", async (_, _) =>
                {
                    if (Current() && Saved() is { } saved) await Guard(() => AgentAccess(saved));
                }));
            }
            graphics.Click += async (_, _) => await Guard(async () =>
            {
                if (!Current() || active != null || link?.Enabled != true || surface?.Tools != link) return;
                using var request = CancellationTokenSource.CreateLinkedTokenSource(live.Stop.Token);
                active = request;
                refresh.IsEnabled = items.IsHitTestVisible = false;
                var results = new List<string>();
                try
                {
                    foreach (int bits in new[] { 32, 64 })
                    {
                        message.Text = $"Checking {bits}-bit graphics…";
                        try
                        {
                            var result = await link.CheckGraphics(bits, request.Token);
                            results.Add(result.Summary + "\n" + result.Advice);
                        }
                        catch (InvalidDataException ex) { results.Add($"{bits}-bit · {ex.Message}"); }
                        if (!Current() || surface.Tools != link || !link.Enabled || request.IsCancellationRequested) return;
                    }
                    await ShowGraphics(live.Server.Address, results);
                }
                catch (Exception ex) when (ex is TimeoutException or System.Runtime.InteropServices.COMException)
                {
                    message.Text = "No reply. Refresh the companion to try again.";
                }
                finally
                {
                    if (message.Text.StartsWith("Checking", StringComparison.Ordinal))
                        message.Text = link.Enabled ? "Tools approved for this session." : "Refresh to request access.";
                    refresh.IsEnabled = items.IsHitTestVisible = true;
                    active = null;
                }
            });
            var actions = new List<Func<Task>>();
            foreach (string name in ToolWire.Names)
            {
                var state = Label("Choose a local executable.", 13);
                var choose = ActionButton("Choose", async (_, _) => await Guard(async () =>
                {
                    if (active != null || !Current()) return;
                    var path = await Pick(".exe");
                    if (!Current()) return;
                    if (path.StartsWith(@"\\") || !path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                        throw new FormatException("Choose a local executable.");
                    using var file = File.OpenRead(path);
                    if (file.Length is <= 0 or > ToolWire.MaxFile) throw new FormatException("Choose a file up to 256 MB.");
                    string hash = Convert.ToHexString(await SHA256.HashDataAsync(file));
                    if (!Current() || !await Confirm("Configure " + name, $"{path}\n\nSHA-256\n{hash}\n\nUse this file for future sessions?", "Save") || !Current()) return;
                    var tools = ReadTools();
                    tools[name] = new(path, hash);
                    Atomic.Write(ToolPath, JsonSerializer.SerializeToUtf8Bytes(tools));
                    await Refresh(false);
                }));
                var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { choose } };
                var commands = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
                remote.Children.Add(new StackPanel { Spacing = 6, Children = { Label(name, 16), state, row, commands } });
                ToolFile? tool;
                try
                {
                    if (!ReadTools().TryGetValue(name, out tool)) continue;
                    if (tool == null || string.IsNullOrEmpty(tool.Hash) || string.IsNullOrEmpty(tool.Path) ||
                        !ToolWire.ValidTool(name, tool.Hash) || !Path.IsPathFullyQualified(tool.Path) ||
                        tool.Path.StartsWith(@"\\") || !tool.Path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                    {
                        state.Text = "Choose this executable again.";
                        continue;
                    }
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
                {
                    message.Text = "Cannot read tools.json. Check the MyRDP data folder.";
                    return;
                }
                ToolTipService.SetToolTip(state, tool.Path + "\nSHA-256  " + tool.Hash);
                state.Text = "Configured · Approval required";
                var copy = new Button { Content = "Copy", IsEnabled = false };
                copy.Click += async (_, _) => await Perform("copy");
                row.Children.Add(copy);
                commands.Children.Add(ActionButton("Run", async (_, _) => await Perform("run")));
                commands.Children.Add(ActionButton("Delete", async (_, _) => await Perform("delete")));
                commands.Visibility = Visibility.Collapsed;

                async Task Perform(string action)
                {
                    if (!Current() || active != null) return;
                    if (link?.Enabled != true || live.Surface is not RdpSurface desktop || desktop.Tools != link)
                    {
                        state.Text = "Refresh to request companion approval.";
                        copy.IsEnabled = false;
                        return;
                    }
                    using var request = CancellationTokenSource.CreateLinkedTokenSource(live.Stop.Token);
                    active = request;
                    refresh.IsEnabled = items.IsHitTestVisible = false;
                    try
                    {
                        string destination = $@"{ToolWire.Folder}\{name}.exe";
                        if (action is "copy" or "delete")
                        {
                            string verb = action == "copy" ? "Copy" : "Delete";
                            if (!await Confirm($"{verb} {name}?", $"{live.Server.Address}  ·  {live.Server.User}\n{destination}\n\nSHA-256\n{tool.Hash}", verb, explicitChoice: action == "delete")) return;
                        }
                        if (!Current() || request.IsCancellationRequested || !link.Enabled) return;
                        commands.Visibility = Visibility.Collapsed;
                        copy.IsEnabled = false;
                        state.Text = action == "run" ? "Confirm Run on the remote PC." : "Checking companion…";
                        cancel.Visibility = VisibilityFor(action == "copy");
                        string result = await link.Execute(action, name, tool.Hash, tool.Path,
                            percent => state.Text = $"Copying… {percent}%", request.Token);
                        if (!Current() || request.IsCancellationRequested) return;
                        bool ready = result is "ready" or "started" or "cancelled";
                        commands.Visibility = VisibilityFor(ready);
                        copy.Visibility = VisibilityFor(!ready);
                        copy.IsEnabled = result == "missing";
                        state.Text = result switch
                        {
                            "ready" => "Verified · " + destination,
                            "started" => "Started on remote PC",
                            "cancelled" => "Launch cancelled",
                            "missing" => action == "delete" ? "Removed from remote PC" : "Ready to copy",
                            "changed" => "File differs. No changes made.",
                            "busy" => "Companion busy. Try Refresh.",
                            "locked" => "Approval expired. Select Refresh.",
                            _ => "Check permissions or close the running tool."
                        };
                    }
                    catch (OperationCanceledException) { state.Text = "Cancelled. Refresh to check the file."; }
                    catch (TimeoutException) { state.Text = "No reply. Check the companion and refresh."; }
                    catch (InvalidOperationException ex) { state.Text = ex.Message; }
                    catch (Exception) { state.Text = "Transfer failed. Check the file and companion."; }
                    finally
                    {
                        cancel.Visibility = Visibility.Collapsed;
                        refresh.IsEnabled = items.IsHitTestVisible = true;
                        active = null;
                    }
                }
                actions.Add(() => Perform("status"));
            }
            if (link == null) return;
            if (check)
            {
                using var request = CancellationTokenSource.CreateLinkedTokenSource(live.Stop.Token);
                active = request;
                refresh.IsEnabled = items.IsHitTestVisible = false;
                cancel.Content = "Stop waiting";
                bool queued = link.Busy;
                if (queued && !waitForSetup) message.Text = "Waiting for the current companion request to finish…";
                cancel.Visibility = VisibilityFor(waitForSetup || queued);
                try
                {
                    var until = DateTime.UtcNow.AddSeconds(90);
                    string result;
                    while (true)
                    {
                        try
                        {
                            result = await link.Open(request.Token, activate);
                            if (!waitForSetup || result != "locked" || DateTime.UtcNow >= until) break;
                            await Task.Delay(1000, request.Token);
                        }
                        catch (Exception ex) when (ex is TimeoutException or System.Runtime.InteropServices.COMException &&
                            waitForSetup && Current() && DateTime.UtcNow < until)
                        {
                            await Task.Delay(750, request.Token);
                        }
                    }
                    if (!Current()) return;
                    if (waitForSetup && result == "standby")
                    {
                        message.Text = "Companion found. Approve access on the remote PC.";
                        cancel.Visibility = Visibility.Collapsed;
                        result = await link.Open(request.Token);
                        if (!Current()) return;
                    }
                    if (result != "active") ShowAction(result is "standby" or "declined");
                    message.Text = result switch
                    {
                        "active" => @"Tools approved · Files go to C:\Temp.",
                        "standby" => paired ? "Standby · Approve Tools only to manage this PC." : "Standby · Run companion to enable pairing.",
                        "declined" => "Access declined or timed out.",
                        _ => surface?.SetupLetter == null ? "Update the companion to match this version of MyRDP." : instructions
                    };
                    if (result is "active" or "standby")
                    {
                        string info;
                        try { info = await link.DesktopInfo(request.Token); }
                        catch (TimeoutException) { info = ""; }
                        if (!Current()) return;
                        if (info.Split('|') is ["lan", var version, var state] && Version.TryParse(version, out var build))
                        {
                            companion.Text = "Companion " + build;
                            hostInfo.Text = state switch
                            {
                                "on" => "Virtual display enabled",
                                "off" => "Virtual display off",
                                "view" => "View only",
                                "none" => "No viewer paired on this PC",
                                "paused" => "Resume LAN in Companion",
                                _ => "Check pairing in Companion"
                            };
                            if (state is "none" or "paused")
                            {
                                join.Visibility = Visibility.Collapsed;
                                lan.Text = state == "none" ? "Console · Not paired" : "Console · Paused";
                                pair.Content = "Pair console";
                                if (state == "none" && paired)
                                {
                                    management.Children.Remove(pair);
                                    items.Children.Insert(0, pair);
                                    message.Text = link.Enabled ? "Pair again to reconnect." : "Run companion to enable pairing.";
                                }
                            }
                            display.IsEnabled = link.Enabled && state is "on" or "off";
                        }
                        else hostInfo.Text = "Update Companion for display status and guided console switching.";
                    }
                }
                catch (Exception ex) when (ex is TimeoutException or OperationCanceledException or System.Runtime.InteropServices.COMException)
                {
                    if (!Current()) return;
                    ShowAction(activate || (queued && request.IsCancellationRequested && standby));
                    message.Text = request.IsCancellationRequested ? "Stopped waiting. Refresh when ready."
                        : activate ? "No reply. Check the companion on the remote PC and try again."
                        : surface?.SetupLetter != null ? instructions + "\n\nMissing drive? Remote policy may block setup."
                        : "No reply from the companion. Retry with Refresh or install the latest version on this PC.";
                    return;
                }
                finally
                {
                    cancel.Visibility = Visibility.Collapsed;
                    cancel.Content = "Cancel copy";
                    active = null;
                    refresh.IsEnabled = items.IsHitTestVisible = true;
                }
            }
            pair.IsEnabled = graphics.IsEnabled = link.Enabled;
            if (!check) display.IsEnabled = paired && link.Enabled;
            foreach (var action in actions)
            {
                if (!Current() || !link.Enabled) return;
                await action();
            }
        }
        return view;
    }

    private Task<ContentDialogResult> ShowGraphics(string address, List<string> results) =>
        Ask("Graphics on " + address, new TextBlock {
            Text = string.Join("\n\n", results) + "\n\nThese checks run in the current desktop. They do not launch the game or test video and input.",
            TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true
        }, "", cancel: "Close");
}
