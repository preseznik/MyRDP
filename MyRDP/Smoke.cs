using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media.Imaging;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using Renci.SshNet;
using System.Text.Json;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Media;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Keys = System.Windows.Forms.Keys;

namespace MyRDP;

public sealed partial class MainWindow
{
    private string smokeClipboard = "";

    private static StackPanel EditorColumn(ContentDialog dialog, int index)
    {
        var content = (StackPanel)((ScrollViewer)dialog.Content).Content;
        return (StackPanel)((Grid)content.Children[0]).Children[index];
    }

    private static Dictionary<string,TextBox> EditorFields(StackPanel column) => column.Children.OfType<TextBox>()
        .Concat(column.Children.OfType<Grid>().SelectMany(g => g.Children.OfType<TextBox>()))
        .ToDictionary(t => t.Header.ToString()!);

    private static CheckBox[] ResourceChoices(ContentDialog dialog) => EditorColumn(dialog, 1).Children.OfType<StackPanel>()
        .SelectMany(p => p.Children.OfType<Grid>()).Single().Children.OfType<CheckBox>().ToArray();

    [DllImport("user32.dll")] private static extern nint WindowFromPoint(System.Drawing.Point point);
    [DllImport("user32.dll")] private static extern nint GetDC(nint hwnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(nint hwnd, nint dc);
    [DllImport("gdi32.dll")] private static extern uint GetPixel(nint dc, int x, int y);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint hwnd, out uint pid);

    private static async Task<string> ProbeSurface(RdpSurface surface)
    {
        var host = surface.Client.Parent!;
        using var marker = new System.Windows.Forms.Panel
        {
            BackColor = System.Drawing.Color.FromArgb(15, 195, 106),
            Bounds = new System.Drawing.Rectangle(50, 50, 64, 64)
        };
        host.Controls.Add(marker);
        marker.BringToFront();
        await Task.Delay(180);
        if (App.BackgroundSmoke)
        {
            // Screen pixels are undefined offscreen. Verify the native bounds, z-order and hit target here.
            var sample = new System.Drawing.Point(marker.Left + 32, marker.Top + 32);
            bool offscreen = !System.Windows.Forms.SystemInformation.VirtualScreen.IntersectsWith(host.Bounds);
            return $"offscreen={offscreen} visible={marker.Visible} top={host.Controls.GetChildIndex(marker) == 0} " +
                $"hit={host.GetChildAtPoint(sample) == marker} host={host.Bounds}";
        }
        var point = marker.PointToScreen(new(32,32));
        var hit = WindowFromPoint(point);
        GetWindowThreadProcessId(hit, out uint pid);
        if (pid != Environment.ProcessId) return $"Obscured or offscreen, host={host.Bounds} visible={host.Visible}";
        var dc = GetDC(0);
        try
        {
            uint pixel = GetPixel(dc, point.X, point.Y);
            return $"marker={pixel == 0x6ac30f} pointer={hit == marker.Handle} host={host.Bounds} visible={host.Visible} actual={pixel:X}";
        }
        finally { ReleaseDC(0, dc); }
    }

    private static void Invoke(Button button) =>
        ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)).Invoke();

    private async Task ChooseMenu(ListViewItem item, string command, bool capture = false)
    {
        var menu = (MenuFlyout)item.ContextFlyout;
        menu.ShowAt(item);
        await Task.Delay(350);
        var action = menu.Items.OfType<MenuFlyoutItem>().Single(x => x.Text == command && x.Visibility == Visibility.Visible);
        if (capture)
        {
            DependencyObject? parent = action;
            while (parent != null && parent is not MenuFlyoutPresenter) parent = VisualTreeHelper.GetParent(parent);
            if (parent is MenuFlyoutPresenter presenter) await Capture("context-menu", presenter);
        }
        ((IInvokeProvider)new MenuFlyoutItemAutomationPeer(action).GetPattern(PatternInterface.Invoke)).Invoke();
        await Task.Delay(350);
    }

    // Send gestures only to this test WebView. Never read or modify the Windows clipboard.
    private async Task SmokeSshPaste(Action<bool, string> check, Live live)
    {
        var terminal = (WebView2)live.Cell.Children[0];
        var web = terminal.CoreWebView2;
        var paste = FindButton((Grid)live.Tab.Content, "Paste")!;
        await web.ExecuteScriptAsync("term.focus(); window.pasted=[]; window.spy=term.onData(d=>pasted.push(d));");
        async Task Expect(string text, string label)
        {
            for (int i = 0; i < 30 && await web.ExecuteScriptAsync("pasted.length") == "0"; i++) await Task.Delay(50);
            await Task.Delay(75);
            var input = await web.ExecuteScriptAsync("pasted.splice(0)");
            check(JsonSerializer.Deserialize<string[]>(input)!.SequenceEqual([text]), label);
        }
        async Task Shortcut(string text, int modifiers, string key, int vk, string label)
        {
            smokeClipboard = text;
            foreach (string type in new[] { "rawKeyDown", "keyUp" })
                await web.CallDevToolsProtocolMethodAsync("Input.dispatchKeyEvent", JsonSerializer.Serialize(new {
                    type, key, code = vk == 86 ? "KeyV" : "Insert", modifiers, windowsVirtualKeyCode = vk
                }));
            await Expect(text, label);
        }
        smokeClipboard = "paste-";
        Invoke(paste);
        await Expect(smokeClipboard, "SSH toolbar pastes once without adding Enter");
        await Shortcut("ž-", 2, "v", 86, "Ctrl+V pastes Unicode into SSH");
        await Shortcut("文-", 10, "V", 86, "Ctrl+Shift+V pastes into SSH");
        await Shortcut("'quoted'-", 8, "Insert", 45, "Shift+Insert preserves quotes");
        smokeClipboard = "ok";
        foreach (string type in new[] { "mousePressed", "mouseReleased" })
            await web.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent", JsonSerializer.Serialize(new {
                type, x = 70, y = 55, button = "right", clickCount = 1
            }));
        await Task.Delay(350);
        var menu = (MenuFlyout)terminal.ContextFlyout;
        check(menu.IsOpen, "Terminal right-click opens a paste menu");
        var item = menu.Items.OfType<MenuFlyoutItem>().Single(i => i.Text == "Paste");
        ((IInvokeProvider)new MenuFlyoutItemAutomationPeer(item).GetPattern(PatternInterface.Invoke)).Invoke();
        await Expect(smokeClipboard, "Right-click Paste uses the same SSH input path");
        await web.ExecuteScriptAsync("term.input('\\r',true)");
        for (int i = 0; i < 40 && await web.ExecuteScriptAsync("readTerminal().includes('paste-roundtrip-ok')") != "true"; i++)
            await Task.Delay(75);
        check(await web.ExecuteScriptAsync("readTerminal().includes('paste-roundtrip-ok')") == "true",
            "Loopback SSH server receives pasted text intact");
        var preview = await ((SshSurface)live.Surface!).Snapshot();
        await File.WriteAllBytesAsync(Path.Combine(App.Folder, "ssh-paste.jpg"), preview!);
        smokeClipboard = "first\r\nsecond\n";
        await web.ExecuteScriptAsync("pasted.length=0; term.write('\\x1b[?2004h')");
        Invoke(paste);
        await Task.Delay(350);
        check(currentDialog?.PrimaryButtonText == "Paste", "Multiline SSH paste waits for confirmation");
        await Capture("ssh-paste-confirm", currentDialog);
        currentDialog!.Hide();
        for (int i = 0; i < 40 && dialogOpen; i++) await Task.Delay(50);
        check(await web.ExecuteScriptAsync("pasted.length") == "0", "Cancelled paste sends no data");
        Invoke(paste);
        for (int i = 0; i < 40 && (currentDialog == null || FindButton(currentDialog, "Paste") == null); i++) await Task.Delay(50);
        Invoke(FindButton(currentDialog!, "Paste")!);
        await Expect("\u001b[200~first\rsecond\r\u001b[201~", "SSH paste respects bracketed paste mode and normalizes CRLF once");
        await web.ExecuteScriptAsync("spy.dispose(); term.write('\\x1b[?2004l')");
        smokeClipboard = "";
    }

    private async void SmokeTest(object sender, RoutedEventArgs args)
    {
        Root.Loaded -= SmokeTest;
        var log = Path.Combine(App.Folder, "smoke.txt");
        void Check(bool success, string name)
        {
            if (!success) throw new InvalidOperationException(name);
            File.AppendAllText(log, "PASS " + name + "\n");
        }
        try
        {
            await Task.Delay(400);
            await Capture("empty");
            if (int.TryParse(Environment.GetEnvironmentVariable("MYRDP_TEST_PORT"), out int agentPort))
            {
                var server = new Server { Name = "Development server", Host = "127.0.0.1", Port = agentPort, Protocol = Protocol.SSH,
                    User = "smoke", KeyPath = Environment.GetEnvironmentVariable("MYRDP_CLIENT_KEY")! };
                Atomic.Write(Path.Combine(App.Folder, "known-hosts.json"), JsonSerializer.SerializeToUtf8Bytes(
                    new Dictionary<string,string> { [server.Address] = Environment.GetEnvironmentVariable("MYRDP_TEST_KEY")! }));
                await SmokeSshAgent(Check, server);
            }
            bool checkFocus = !App.BackgroundSmoke;
            if (App.BackgroundSmoke)
            {
                var area = new System.Drawing.Rectangle(AppWindow.Position.X, AppWindow.Position.Y, AppWindow.Size.Width, AppWindow.Size.Height);
                Check(!System.Windows.Forms.SystemInformation.VirtualScreen.IntersectsWith(area) && GetForegroundWindow() != Hwnd,
                    "Background test window starts offscreen without activation");
            }
            async Task WaitForForeground()
            {
                if (!checkFocus) return;
                File.AppendAllText(log, "Waiting for foreground test window\n");
                for (int i = 0; i < 80 && GetForegroundWindow() != Hwnd; i++) await Task.Delay(100);
                Check(GetForegroundWindow() == Hwnd, "MyRDP owns foreground before keyboard or sign-in test");
            }
            var hello = await Windows.Security.Credentials.UI.UserConsentVerifier.CheckAvailabilityAsync();
            File.AppendAllText(log, $"Windows Hello availability: {hello}\n");
            var sample = new Server { Name = "Design workstation", Host = "design-01.lab", Group = "Studio", Favorite = true };
            var edit = Editor(null, false);
            await Task.Delay(500);
            if (edit.IsFaulted) await edit;
            var dialog = currentDialog ?? throw new InvalidOperationException("Editor did not open.");
            var editor = EditorColumn(dialog, 0);
            var fields = EditorFields(editor);
            fields["Display name"].Text = sample.Name;
            fields["Server"].Text = sample.Host;
            var groupFields = EditorColumn(dialog, 1).Children.OfType<StackPanel>().Single(p => p.Children.OfType<ComboBox>().Any(c => c.Header?.ToString() == "Group"));
            var groups = groupFields.Children.OfType<ComboBox>().Single();
            groups.SelectedItem = "Create new group…";
            groupFields.Children.OfType<TextBox>().Single().Text = sample.Group;
            var mode = editor.Children.OfType<ComboBox>().Single();
            mode.SelectedIndex = 1;
            Check(fields["Port"].Text == "22", "SSH default port");
            mode.SelectedIndex = 0;
            Check(fields["Port"].Text == "3389", "RDP default port");
            var resources = ResourceChoices(dialog);
            Check(resources.Length == 4 && resources.All(c => c.IsChecked == false), "First RDP profile shares nothing");
            foreach (var choice in resources) choice.IsChecked = true;
            await Task.Delay(150);
            await Capture("editor", dialog);
            bool VisibleInEditor(ContentDialog form, CheckBox choice)
            {
                var scroll = (ScrollViewer)form.Content;
                var origin = choice.TransformToVisual(scroll).TransformPoint(new(0, 0));
                return choice.ActualHeight > 0 && origin.Y >= 0 && origin.Y + choice.ActualHeight <= scroll.ActualHeight + 1 &&
                    origin.X >= 0 && origin.X + choice.ActualWidth <= scroll.ActualWidth + 1;
            }
            Check(resources.All(c => VisibleInEditor(dialog, c)), "Resource choices fit beside a new group without scrolling");
            var button = FindButton(dialog, "Save") ?? throw new InvalidOperationException("No save button.");
            Invoke(button);
            await edit.WaitAsync(TimeSpan.FromSeconds(4));
            Check(Selected?.Host == sample.Host && Selected.Group == sample.Group, "Create a group and save through the server editor");
            var last = new RdpResources(true, true, true, true);
            Check(WorkspacePreferences.Load(preferencesFile).LastResources == last && !preferences.Approved(Selected!),
                "Saving resources remembers all four choices without authorizing sharing");
            var editorWindowSize = AppWindow.Size;
            var scale = Root.XamlRoot.RasterizationScale;
            AppWindow.Resize(new((int)(760 * scale), (int)(500 * scale)));
            await Task.Delay(220);
            var another = Editor(null, false);
            await Task.Delay(400);
            var small = currentDialog!;
            var choices = ResourceChoices(small);
            await Capture("editor-small", small);
            Check(choices.All(c => c.IsChecked == true && VisibleInEditor(small, c)),
                "New RDP profile shows last resources in a minimum-size window");
            foreach (var choice in choices) choice.IsChecked = false;
            small.Hide();
            await another;
            AppWindow.Resize(editorWindowSize);
            await Task.Delay(220);
            var once = Editor(null, true);
            await Task.Delay(400);
            Check(ResourceChoices(currentDialog!).All(c => c.IsChecked == true), "Quick connect uses the last saved choices");
            EditorFields(EditorColumn(currentDialog!, 0))["Server"].Text = "127.0.0.1";
            ResourceChoices(currentDialog!)[0].IsChecked = false;
            Invoke(FindButton(currentDialog!, "Connect once")!);
            for (int i = 0; i < 50 && currentDialog?.Title.ToString() != "Share local resources?"; i++) await Task.Delay(50);
            Check(currentDialog?.Title.ToString() == "Share local resources?", "Prefilled Quick connect still requires sharing approval");
            currentDialog!.Hide();
            await once;
            Check(WorkspacePreferences.Load(preferencesFile).LastResources == last && preferences.LastResources == last &&
                sessions.Count == 0, "Cancellation preserves resource choices and opens no session");
            sample = Selected! with { Favorite = true, Clipboard = false, Drives = false, Printers = false, Microphone = false };
            Save(sample);
            var existing = Editor(sample, false);
            await Task.Delay(350);
            Check(ResourceChoices(currentDialog!).All(c => c.IsChecked == false), "Saved profiles keep their own resources");
            currentDialog!.Hide();
            await existing;
            RememberResources(sample);
            Save(new() { Name = "Build server", Host = "build-02.lab", Protocol = Protocol.SSH, Port = 22, User = "demo", Group = "Studio", Favorite = true });
            Save(new() { Name = "File server", Host = "files.office", Group = "Office" });
            Save(new() { Name = "Staging", Host = "stage-01.lab", Protocol = Protocol.SSH, Port = 22, User = "demo", Group = "Lab" });
            Save(new() { Name = "Test desktop", Host = "win11.lab", Group = "Lab" });
            Populate(sample.Id);
            Check(Rows.Items.Count == 5 && Selected?.Id == sample.Id, "Add and select profiles");
            foreach (var s in library.Servers) reachable[s.Address] = s.Name is not ("Staging" or "File server");
            PaintStatus();
            await Task.Delay(450);
            await Capture("library");
            async Task PreviewSettings(bool save)
            {
                var editing = ShowSettings();
                await Task.Delay(350);
                var dialog = currentDialog!;
                var body = (StackPanel)((StackPanel)((ScrollViewer)dialog.Content).Content).Children[0];
                Invoke((Button)((StackPanel)body.Children[1]).Children[save ? 1 : 2]);
                Invoke((Button)((StackPanel)body.Children[3]).Children[2]);
                ((ComboBox)((Grid)body.Children[4]).Children[0]).SelectedIndex = 1;
                await Task.Delay(350);
                Check(Root.RequestedTheme == (save ? ElementTheme.Light : ElementTheme.Dark) &&
                    preferences.Appearance is { Compact: true, Accent: "#16B7A0" }, "Live theme, density and accent");
                var updates = (StackPanel)body.Children.Last();
                var toggle = updates.Children.OfType<CheckBox>().Single();
                Check(toggle.IsChecked == true && FindButton(dialog, "Check for updates") != null,
                    "Settings exposes a manual update check and a startup preference");
                toggle.IsChecked = false;
                if (save) { await Capture("settings", dialog); Invoke(FindButton(dialog, "Save")!); }
                else dialog.Hide();
                await editing;
            }
            await PreviewSettings(false);
            Check(preferences.Appearance == new Appearance(), "Cancel restores system appearance");
            OfferUpdate(new(new Version(0, 12, 0), 65000000, new string('A', 64)));
            await PreviewSettings(true);
            Check(UpdateNotice.Visibility == Visibility.Visible && !WorkspacePreferences.Load(preferencesFile).CheckForUpdates,
                "Update notice is nonblocking and the opt-out survives a reload");
            OfferUpdate(null);
            Check(WorkspacePreferences.Load(preferencesFile).Appearance == preferences.Appearance, "Save workspace appearance");
            await Capture("library-light");
            ApplyAppearance(new());
            SavePreferences();
            Invoke(LanButton);
            await Task.Delay(350);
            Check(currentDialog?.Title.ToString() == "Pair console" && currentDialog.PrimaryButtonText == "Console only" &&
                currentDialog.SecondaryButtonText == "Open RDP", "Unpaired server offers direct pairing before optional RDP setup");
            await Capture("lan-pairing", currentDialog);
            currentDialog!.Hide();
            await Task.Delay(300);
            Check(sessions.Count == 0, "Cancelling LAN setup opens no connection");
            await SmokeProfileDefaults(Check, sample);
            await SmokeConsoleOnly(Check, sample);
            await SmokeLanViewer(Check, false);
            await SmokeLanViewer(Check, false, oldStream: true);
            await SmokeLanViewer(Check, true);
            Populate(sample.Id);
            await Task.Delay(250);
            var staging = library.Servers.Single(s => s.Name == "Staging");
            await ChooseMenu(Rows.Items.OfType<ListViewItem>().Single(i => ReferenceEquals(i.Tag, staging)), "Edit connection", true);
            Check(Selected == staging && currentDialog?.Title.ToString() == "Edit connection", "Context menu edits the clicked row");
            currentDialog!.Hide();
            await Task.Delay(300);
            await ChooseMenu(indicators[sample.Id].Item, "Remove server");
            Check(Selected == sample && currentDialog?.Title.ToString() == "Remove server?", "Tree context menu selects target and confirms removal");
            await Task.Delay(250);
            DialogEnter();
            for (int i = 0; i < 40 && dialogOpen; i++) await Task.Delay(50);
            Check(!dialogOpen && library.Servers.Contains(sample), "Enter defaults to Cancel on the removal prompt");
            var entry = indicators[sample.Id].Item;
            await ChooseMenu(entry, "View existing desktop");
            var sharingPanel = (StackPanel)((StackPanel)((ScrollViewer)currentDialog!.Content).Content).Children[0];
            Check(sharingPanel.Children.OfType<CheckBox>().Single().IsChecked == true &&
                sharingPanel.Children.OfType<TextBox>().Single().Text == "5900",
                "Existing desktop opens view-only and requires an explicit VNC decision");
            await Capture("console-sharing", currentDialog);
            currentDialog.Hide();
            await Task.Delay(300);
            Check(sessions.Count == 0 && library.Servers.Contains(sample), "Cancel sharing without connecting or editing the RDP profile");
            await ChooseMenu(entry, "Agent access");
            Check(currentDialog?.PrimaryButtonText == "Issue key" && agent == null, "Agent access stays off until a key is issued");
            await Capture("agent-settings", currentDialog);
            var options = (StackPanel)((StackPanel)((ScrollViewer)currentDialog!.Content).Content).Children[0];
            options.Children.OfType<ComboBox>().First().SelectedIndex = (int)AgentMode.Ask;
            Invoke(FindButton(currentDialog!, "Issue key")!);
            for (int i = 0; i < 50 && currentDialog?.CloseButtonText != "Done"; i++) await Task.Delay(50);
            Check(agent != null && agentTarget == sample && currentDialog?.CloseButtonText == "Done", "Issue a disposable scoped MCP key");
            currentDialog!.Hide();
            await Task.Delay(350);
            using (var client = SmokeMcpClient(agent!.Key))
            {
                try
                {
                    await client.StandardInput.WriteLineAsync("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-11-25"}}""");
                    string? init = await client.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10));
                    Check(init?.Contains("2025-11-25") == true, "Packaged stdio MCP responds without starting a second desktop");
                    await client.StandardInput.WriteLineAsync("""{"jsonrpc":"2.0","method":"notifications/initialized"}""");
                    await client.StandardInput.WriteLineAsync("""{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"myrdp_connect","arguments":{}}}""");
                    for (int i = 0; i < 75 && !dialogOpen; i++) await Task.Delay(60);
                    Check(currentDialog?.PrimaryButtonText == "Connect once" && sessions.Count == 0, "Ask each time requires approval before connecting");
                    for (int i = 0; i < 30 && currentDialog!.ActualWidth == 0; i++) await Task.Delay(30);
                    await Capture("agent-request", currentDialog);
                    Invoke(FindButton(currentDialog!, "Decline")!);
                    string? reply = await client.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(6));
                    Check(reply?.Contains("Request declined.") == true && !reply.Contains(sample.Host) &&
                        !reply.Contains(agent.Key) && sessions.Count == 0, "Declining MCP reveals no endpoint or key and opens no session");
                    await client.StandardInput.WriteLineAsync("""{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"myrdp_connect"}}""");
                    for (int i = 0; i < 75 && !dialogOpen; i++) await Task.Delay(60);
                    Check(currentDialog?.PrimaryButtonText == "Connect once", "Each agent request requires fresh approval");
                    await client.StandardInput.WriteLineAsync("""{"jsonrpc":"2.0","method":"notifications/cancelled","params":{"requestId":3}}""");
                    for (int i = 0; i < 75 && dialogOpen; i++) await Task.Delay(60);
                    Check(!dialogOpen && sessions.Count == 0, "Withdrawing an MCP request closes the prompt without connecting");
                    client.StandardInput.Close();
                    await client.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
                }
                finally
                {
                    if (!client.HasExited) client.Kill();
                    RevokeAgent();
                }
            }
            Folders.SelectedItem = entry;
            Check(Rows.Items.Count == 2 && Selected?.Id == sample.Id && DetailStatus.Text == "Online", "Select PC from Studio");
            Rows.SelectedIndex = 0;
            Check(Node is Server selected && selected.Id == Selected?.Id && selected.Id != sample.Id, "Keep tree selection in sync");
            var group = Folders.Items.OfType<ListViewItem>().Single(i => i.Tag is "Studio");
            var arrow = (Button)((Grid)group.Content).Children[0];
            Invoke(arrow);
            await Task.Delay(120);
            Check(entry.Visibility == Visibility.Collapsed && WorkspacePreferences.Load(preferencesFile).ClosedGroups.Contains("Studio"), "Collapse group");
            Invoke(arrow);
            await Task.Delay(120);
            Check(entry.Visibility == Visibility.Visible, "Expand group");
            Folders.SelectedIndex = 0;
            Resize(true, -1000);
            Resize(false, 1000);
            await Task.Delay(120);
            Check(Workspace.ColumnDefinitions[0].Width.Value == WorkspacePreferences.MinLibrary &&
                  Workspace.ColumnDefinitions[4].Width.Value == WorkspacePreferences.MinDetails, "Panel minimum widths");
            Invoke(LeftToggle);
            Invoke(RightToggle);
            await Task.Delay(200);
            Check(WorkspacePreferences.Load(preferencesFile) is { LibraryHidden: true, DetailsHidden: true } &&
                  Folders.Visibility == Visibility.Collapsed && Details.Visibility == Visibility.Collapsed, "Collapse both panels");
            await Capture("collapsed");
            Invoke(LeftToggle);
            Invoke(RightToggle);
            await Task.Delay(200);
            Check(Folders.Visibility == Visibility.Visible && Details.Visibility == Visibility.Visible, "Restore both panels");
            Resize(true, 62);
            Resize(false, -72);
            var sharing = sample with { Clipboard = true };
            Save(sharing);
            foreach (bool allow in new[] { false, true })
            {
                var decision = ConfirmSharing(sharing);
                await Task.Delay(350);
                var prompt = currentDialog!;
                var content = (StackPanel)((StackPanel)((ScrollViewer)prompt.Content).Content).Children[0];
                var remember = content.Children.OfType<CheckBox>().Single();
                Check(remember.Visibility == Visibility.Visible && remember.IsChecked == false, "Sharing prompt defaults to ask");
                remember.IsChecked = true;
                await Task.Delay(120);
                if (allow) await Capture("sharing", prompt);
                Invoke(FindButton(prompt, allow ? "Connect" : "Cancel")!);
                Check(await decision.WaitAsync(TimeSpan.FromSeconds(4)) == allow &&
                    WorkspacePreferences.Load(preferencesFile).Approved(sharing) == allow, "Remember only on Connect, allow=" + allow);
            }
            Check(await ConfirmSharing(sharing).WaitAsync(TimeSpan.FromSeconds(1)) && !dialogOpen, "Skip approved sharing prompt");
            Save(sharing with { Drives = true });
            Check(!WorkspacePreferences.Load(preferencesFile).Approved(sharing), "Resource changes revoke remembered approval");
            Save(sample);
            vault.Create("60382917");
            Check(await Password(sample, true) == null && !dialogOpen, "Unsaved profile skips vault unlock");
            var unlock = Secret(sample);
            await Task.Delay(280);
            currentDialog!.Hide();
            try { await unlock; throw new Exception("Cancelled unlock succeeded"); }
            catch (OperationCanceledException) { Check(true, "Cancelled PIN blocks access"); }
            unlock = Secret(sample);
            await Task.Delay(300);
            var unlockPanel = (StackPanel)((ScrollViewer)currentDialog!.Content).Content;
            ((PasswordBox)unlockPanel.Children[0]).Password = "60382917";
            OnSwitch(this, new Microsoft.Win32.SessionSwitchEventArgs(Microsoft.Win32.SessionSwitchReason.SessionLock));
            Invoke(FindButton(currentDialog, "Unlock")!);
            try { await unlock; throw new Exception("Lock did not invalidate unlock"); }
            catch (OperationCanceledException) { Check(true, "Simulated Windows lock invalidates pending PIN"); }
            // Exercise the real credential UI with a disposable PIN. Never request biometric consent in smoke tests.
            async Task<PasswordBox> PinPrompt()
            {
                for (int i = 0; i < 80; i++)
                {
                    if (currentDialog is { PrimaryButtonText: "Unlock" } pinDialog &&
                        ((StackPanel)((ScrollViewer)pinDialog.Content).Content).Children[0] is PasswordBox pinField &&
                        pinField.IsLoaded) return pinField;
                    await Task.Delay(50);
                }
                throw new InvalidOperationException("Expected a single direct verification prompt");
            }
            var editPassword = Editor(sample, false, true);
            await Task.Delay(450);
            var editContent = EditorColumn(currentDialog!, 0);
            editContent.Children.OfType<TextBox>().Single(x => x.Header.ToString() == "Username").Text = "demo";
            var secretField = editContent.Children.OfType<StackPanel>().SelectMany(x => x.Children).OfType<PasswordBox>()
                .Single(x => x.Header.ToString() == "Password");
            await Task.Delay(150);
            await Capture("save-password", currentDialog);
            var disposable = Guid.NewGuid().ToString("N");
            secretField.Password = disposable;
            var repeat = editContent.Children.OfType<StackPanel>().SelectMany(x => x.Children.OfType<PasswordBox>())
                .Single(x => x.Header.ToString() == "Confirm password");
            var editorDialog = currentDialog!;
            Invoke(FindButton(editorDialog, "Save")!);
            await Task.Delay(200);
            Check(currentDialog == editorDialog && editorDialog.DefaultButton == ContentDialogButton.Primary && !vault.MayContain(sample),
                "Missing confirmation blocks saving a connection before vault access");
            repeat.Password = disposable;
            Invoke(FindButton(currentDialog!, "Save")!);
            (await PinPrompt()).Password = "60382917";
            Invoke(FindButton(currentDialog!, "Unlock")!);
            await editPassword.WaitAsync(TimeSpan.FromSeconds(8));
            var saved = Selected!;
            Check(saved.User == "demo" && vault.SignInFor(saved) == SavedSignIn.Pin &&
                secretField.Password == "" && repeat.Password == "" && !File.ReadAllText(libraryFile).Contains(disposable),
                "Save password from Edit without profile plaintext");
            var resolve = Password(saved, true);
            var unlockField = await PinPrompt();
            unlockField.Password = "60382917";
            unlockField.Focus(FocusState.Programmatic);
            await Task.Delay(250);
            DialogEnter();
            Check(await resolve.WaitAsync(TimeSpan.FromSeconds(8)) == disposable && !dialogOpen, "Direct verified sign-in without intermediate choice");
            Check(await Password(saved, false) == null && !dialogOpen, "Sign in once bypasses the saved secret");
            await SmokeVault(Check, saved, PinPrompt);
            ((IToggleProvider)new CheckBoxAutomationPeer(StartupCheck).GetPattern(PatternInterface.Toggle)).Toggle();
            await Task.Delay(150);
            Check(StartupTarget() == saved && WorkspacePreferences.Load(preferencesFile).OpensAtStartup(saved), "Opt in to one startup PC");
            var auto = Connect(saved, true, startup: true);
            await PinPrompt();
            currentDialog!.Hide();
            try { await auto; throw new Exception("Cancelled startup continued"); }
            catch (OperationCanceledException) { Check(sessions.Count == 0, "Cancel startup verification without opening a session"); }
            vault.Reset();
            Check(StartupTarget() == null, "Missing vault prevents startup sign-in");
            vault.Create(null, saved, disposable);
            DisplaySelection();
            Check(ConnectButton.Content.ToString() == "Connect with Windows Hello" && OnceButton.Visibility == Visibility.Visible,
                "Windows Hello action visible for saved account");
            await Task.Delay(300);
            await Capture("hello");
            vault.Reset();
            Save(sample);
            // Exercise the real certificate reader on loopback. No logon service or trusted root.
            using (var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0))
            using (var key = RSA.Create(2048))
            using (var generated = new CertificateRequest("CN=desktop.test", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
                .CreateSelfSigned(DateTimeOffset.Now.AddDays(-1), DateTimeOffset.Now.AddDays(1)))
            using (var cert = X509CertificateLoader.LoadPkcs12(generated.Export(X509ContentType.Pfx), null))
            {
                listener.Start();
                var test = new Server { Host = "127.0.0.1", Name = "Lab desktop", User = "demo",
                    Port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port };
                Save(test);
                vault.Create("60382917", test, disposable);
                async Task ServeCertificate()
                {
                    using var socket = await listener.AcceptTcpClientAsync();
                    using var stream = socket.GetStream();
                    byte[] request = new byte[19];
                    await stream.ReadExactlyAsync(request);
                    Check(request is [3,0,0,19,14,0xe0,0,0,0,0,0,1,0,8,0,3,0,0,0], "Certificate check sends no account or cookie");
                    await stream.WriteAsync(new byte[] {3,0,0,19,14,0xd0,0,0,0,1,0,2,0,8,0,2,0,0,0});
                    using var tls = new System.Net.Security.SslStream(stream);
                    try
                    {
                        await tls.AuthenticateAsServerAsync(cert);
                        Check(await tls.ReadAsync(new byte[1]) == 0, "No authentication data after certificate inspection");
                    }
                    catch (Exception ex) when (ex is IOException or System.Security.Authentication.AuthenticationException)
                    {
                        File.AppendAllText(log, "Loopback TLS stopped at certificate validation.\n");
                    }
                }
                var serving = ServeCertificate();
                var inspection = CheckCertificate(test);
                await serving.WaitAsync(TimeSpan.FromSeconds(10));
                for (int i = 0; i < 50 && currentDialog == null && !inspection.IsCompleted; i++) await Task.Delay(50);
                await Task.Delay(400);
                if (inspection.IsFaulted) await inspection;
                var review = currentDialog ?? throw new Exception("Missing certificate details");
                Check(review.Title.ToString() == "RDP certificate", "Read the RDP certificate before sign-in");
                var contents = (StackPanel)((StackPanel)((ScrollViewer)review.Content).Content).Children[0];
                Check(contents.Children.OfType<TextBox>().Single().Text == cert.GetCertHashString(HashAlgorithmName.SHA256) &&
                    contents.Children.OfType<TextBlock>().Any(x => x.Text.Contains("desktop.test")), "Display the actual certificate name and SHA-256");
                await Capture("certificate", review);
                Check(!contents.Children.OfType<CheckBox>().Any() && review.PrimaryButtonText == "",
                    "Optional certificate details never prompt for approval or sign-in");
                review.Hide();
                await inspection;
                Check(sessions.Count == 0, "Closing details leaves the vault and sessions alone");

                // One PIN confirmation should lead straight to the native certificate-aware connection.
                var connecting = Connect(test, true);
                (await PinPrompt()).Password = "60382917";
                Invoke(FindButton(currentDialog!, "Unlock")!);
                await connecting.WaitAsync(TimeSpan.FromSeconds(8));
                using var pending = await listener.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds(8));
                var failed = ActiveSession!;
                var client = ((RdpSurface)failed.Surface!).Client;
                Check(currentDialog == null && sessions.Count == 1 && client.AdvancedSettings9.AuthenticationLevel == 2,
                    "Saved sign-in uses the Windows certificate warning on the first attempt");
                new AxMSTSCLib.AxMsRdpClient10NotSafeForScriptingEventMulticaster(client).OnDisconnected(263);
                await Task.Delay(350);
                File.AppendAllText(log, failed.State.Report(Protocol.RDP) + "\n");
                Check(failed.State.Code == 263 && FindButton(failed.Cell, "Check certificate") != null &&
                    FindButton(failed.Cell, "Sign in with Windows prompt") != null && !listener.Pending() &&
                    currentDialog == null && failed.AutoReconnect == null, "RDP 263 never retries or asks for another unlock automatically");
                await Capture("rdp-263");
                CloseSession(failed.Tab);
                vault.Reset();
                Save(test, remove: true);
                Populate(sample.Id);
            }
            Search.Text = "stage-01";
            for (int i = 0; i < 50 && Rows.Items.Count != 1; i++) await Task.Delay(40);
            Check(Rows.Items.Count == 1, "Search");
            Search.Text = "";
            for (int i = 0; i < 50 && Rows.Items.Count != 5; i++) await Task.Delay(40);
            Folders.SelectedIndex = 1;
            Check(Rows.Items.Count == 2, "Favorites");
            Folders.SelectedIndex = 0;
            var loopback = new Server { Host = "127.0.0.1", Name = "Local test", Port = 1 };
            var controls = NativeLibrary.Load("comctl32.dll");
            try
            {
                Check(NativeLibrary.TryGetExport(controls, "TaskDialogIndirect", out _),
                    "RDP authentication dialogs can resolve TaskDialogIndirect in the running client");
            }
            finally { NativeLibrary.Free(controls); }
            for (int i = 0; i < 4; i++)
            {
                bool viaGateway = i == 2;
                var testProfile = viaGateway ? loopback with { Gateway = "gateway.example" } : loopback with { PromptInWindows = i == 3 };
                using var surface = new RdpSurface(this, testProfile, _ => {});
                bool interactive = i is 0 or 3;
                surface.Configure(i == 0 ? null : "disposable-smoke-value");
                surface.Show(true);
                surface.Arrange(Rows);
                var settings = surface.Client.AdvancedSettings9;
                Check(surface.Client.SecuredSettings2.KeyboardHookMode == 1 && settings.EnableWindowsKey != 0, "Windowed and full-screen RDP shortcuts");
                Check(settings.HotKeyFocusReleaseLeft == 0 && settings.HotKeyFocusReleaseRight == 0,
                    "Native RDP focus release shortcuts are disabled");
                Check(settings.HotKeyFullScreen == 0, "Ctrl+Alt+Break cannot toggle the native RDP window");
                Check(settings.EnableAutoReconnect && settings.MaxReconnectAttempts == Status.RetryLimit, "Native reconnect limit");
                var prompts = (MSTSCLib.IMsRdpClientNonScriptable5)surface.Client.GetOcx()!;
                Check(settings.AuthenticationLevel == (viaGateway ? 1u : 2u) && settings.EnableCredSspSupport &&
                      !settings.RedirectDrives && !settings.RedirectClipboard &&
                      prompts.AllowPromptingForCredentials && prompts.PromptForCredentials == interactive,
                      $"RDP {surface.Client.Version} authentication level {settings.AuthenticationLevel}, interactive={interactive}, gateway={viaGateway}");
                surface.Show(false);
            }
            // Hold a local connection open without authenticating while checking the native host.
            using (var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0))
            {
                listener.Start();
                await OpenSession(loopback with { Port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port }, null);
                var desktop = ActiveSession!;
                Check(desktop.Surface is RdpSurface, "Embedded RDP connection attempt " + desktop.State);
                var probe = (RdpSurface)desktop.Surface!;
                Check(probe.Tools != null, "ActiveX session created a dedicated tools channel");
                var host = probe.Client.Parent!;
                var result = await ProbeSurface(probe);
                if (App.BackgroundSmoke)
                {
                    Check(result.StartsWith("offscreen=True visible=True top=True hit=True"), "Native RDP layout " + result);
                    File.AppendAllText(log, "SKIP monitor pixels and foreground keyboard checks in background mode\n");
                }
                else if (result.StartsWith("Obscured")) File.AppendAllText(log, "SKIP RDP paint " + result + "\n");
                else Check(result.StartsWith("marker=True pointer=True"), "RDP paint " + result);
                var bounds = host.Bounds;
                var position = AppWindow.Position;
                AppWindow.Move(new(position.X + 12, position.Y));
                await Task.Delay(160);
                Check(host.Left - bounds.Left == AppWindow.Position.X - position.X, "RDP moves with window");
                AppWindow.Move(position);
                var size = AppWindow.Size;
                AppWindow.Resize(new(size.Width - 48, size.Height - 36));
                bool Resized() => host.Width < bounds.Width && host.Height < bounds.Height && probe.Client.Size == host.ClientSize;
                for (int i = 0; i < 40 && !Resized(); i++) await Task.Delay(50);
                Check(Resized(), $"RDP resizes with window (before={bounds.Size}, host={host.ClientSize}, control={probe.Client.Size})");
                AppWindow.Resize(size);
                Tabs.SelectedItem = Home;
                await Task.Delay(160);
                Check(!host.Visible, "RDP hidden on library");
                Tabs.SelectedItem = desktop.Tab;
                await Task.Delay(200);
                Check(host.Visible, $"RDP restored on tab selection (selected={ActiveSession == desktop}, loaded={desktop.Cell.IsLoaded}, disposed={host.IsDisposed}, phase={desktop.State.Phase})");
                var report = Ask("Test report", "Local desktop", "", cancel: "Close");
                await Task.Delay(220);
                Check(!host.Visible, "RDP hidden during dialog");
                currentDialog!.Hide();
                await report;
                Check(host.Visible, "RDP restored after dialog");
                // Simulate control notifications only. There is no authenticated desktop on loopback.
                var events = new AxMSTSCLib.AxMsRdpClient10NotSafeForScriptingEventMulticaster(probe.Client);
                events.OnConnected();
                await Task.Delay(150);
                var sessionPanel = (Grid)desktop.Tab.Content;
                var displayButton = FindButton(sessionPanel, "Display")!;
                Check(probe.DisplayConnected && !probe.AgentReady &&
                    ((StackPanel)displayButton.Parent).Visibility == Visibility.Visible &&
                    FindButton(sessionPanel, "Full screen") != null && FindButton(sessionPanel, "Tools")?.Visibility == Visibility.Collapsed,
                    "RDP exposes display controls before Windows logon without granting Tools or agent access");
                var original = host.ClientSize;
                events.OnRemoteDesktopSizeChange(640, 360);
                await Task.Delay(850);
                Check(probe.DisplaySummary.Contains("Remote 640 × 360") && probe.Client.AdvancedSettings9.SmartSizing &&
                    probe.Mode == DesktopMode.Resize, "Track the guest size and defer zoom until ActiveX connects");
                probe.SetMode(DesktopMode.Native);
                Check(probe.DisplaySummary.Contains("Actual pixels") && !probe.Client.AdvancedSettings9.SmartSizing,
                    "Actual pixels keeps local scaling off");
                probe.SetMode(DesktopMode.Fit);
                events.OnRemoteDesktopSizeChange(original.Width * 2, original.Height);
                await Task.Delay(150);
                var fitted = probe.Client.Bounds;
                Check(fitted.Width == original.Width && Math.Abs(fitted.Height * 2 - original.Height) <= 1 &&
                    Math.Abs(fitted.Top * 2 + fitted.Height - original.Height) <= 1 && probe.Viewport == fitted.Size,
                    "Fit centers the ActiveX picture and input area when only the width needs shrinking");
                probe.SetMode(DesktopMode.Native);
                Check(probe.Client.Bounds == host.ClientRectangle, "Actual pixels removes fit margins");
                probe.SetMode(DesktopMode.Fit);
                events.OnRemoteDesktopSizeChange(original.Width, original.Height);
                await Task.Delay(150);
                Check(probe.Client.Bounds == host.ClientRectangle && probe.Client.AdvancedSettings9.SmartSizing &&
                    probe.DisplaySummary.Contains("Smart sizing"),
                    "Guest resolution change keeps the fitted view");
                probe.SetMode(DesktopMode.Resize);
                events.OnLoginComplete();
                await Task.Delay(150);
                Check(desktop.State.Phase == Phase.Connected && probe.AgentReady,
                    "Simulated RDP login updates session actions");
                // Configure a nonexistent fixture in the isolated smoke profile. No companion is running.
                Atomic.Write(ToolPath, JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, ToolFile>
                {
                    ["CVEbula"] = new(Path.Combine(App.Folder, "inert.exe"), new string('A', 64))
                }));
                events.OnNetworkStatusChanged(3, 5000, 20);
                Check(desktop.Quality.Text == "Link 3/4", "RDP network status uses the ActiveX event");
                Invoke(FindButton(sessionPanel, "Collapse toolbar")!);
                Check(preferences.ToolbarCollapsed && WorkspacePreferences.Load(preferencesFile).ToolbarCollapsed,
                    "Collapsing the session bar persists");
                Invoke(FindButton(sessionPanel, "Expand toolbar")!);
                library.Servers.Add(desktop.Server);
                var testPeer = LanPeer.FromReply(desktop.Server, "paired|192.168.1.20|" + new string('A', 64) + "|control");
                testPeer.Save(App.Folder, desktop.Server);
                var toolsButton = FindButton(sessionPanel, "Tools")!;
                Invoke(toolsButton);
                await Task.Delay(250);
                Check(FindButton(sessionPanel, "Connect console")?.Visibility == Visibility.Visible,
                    "Paired LAN is available in the active RDP panel even before Tools approval");
                await Capture("tools-paired");
                AppWindow.Resize(new((int)(760 * Root.XamlRoot.RasterizationScale), size.Height));
                await Task.Delay(250);
                Check(toolsButton.Content is FontIcon && desktop.Cell.ActualWidth > 300, "Narrow RDP toolbar preserves room for the desktop");
                await Capture("tools-narrow");
                AppWindow.Resize(size);
                File.Delete(LanPeer.FileName(App.Folder, desktop.Server));
                library.Servers.Remove(desktop.Server);
                Check(FindButton(sessionPanel, "Choose") != null, "Tools sidebar available without clipboard");
                Check(FindButton(sessionPanel, "Check graphics")?.IsEnabled == false,
                    "Graphics probes unavailable before remote approval");
                Check(FindButton(sessionPanel, "Pair console")?.IsEnabled != true, "No pairing without Tools approval");
                for (int i = 0; i < 45 && FindButton(sessionPanel, "Refresh")?.IsEnabled != true; i++) await Task.Delay(100);
                Check(FindButton(sessionPanel, "Refresh")?.IsEnabled == true && FindButton(sessionPanel, "Copy")?.IsEnabled == false &&
                    probe.Tools?.Enabled == false, "Missing companion allows retry and blocks copying a configured tool");
                using (var agentCheck = new CancellationTokenSource())
                {
                    // This loopback session never replies. Hold discovery open while the panel refreshes.
                    var discovery = probe.Tools!.FindCompanion(agentCheck.Token,
                        () => Task.Delay(Timeout.Infinite, agentCheck.Token));
                    Invoke(FindButton(sessionPanel, "Refresh")!);
                    await Task.Delay(200);
                    var cancelRefresh = FindButton(sessionPanel, "Stop waiting");
                    Check(cancelRefresh?.Visibility == Visibility.Visible && !FindButton(sessionPanel, "Refresh")!.IsEnabled &&
                        !dialogOpen && !discovery.IsCompleted, "Refresh waits inline during agent discovery without a busy dialog");
                    await Capture("companion-queued-refresh");
                    Invoke(cancelRefresh!);
                    await Task.Delay(200);
                    Check(FindButton(sessionPanel, "Refresh")!.IsEnabled && !discovery.IsCompleted && !dialogOpen,
                        "Stopping a queued refresh does not cancel the agent");
                    agentCheck.Cancel();
                    try { await discovery; } catch (OperationCanceledException) { }
                }
                var setup = FindButton(sessionPanel, "Set up or update")!;
                Check(setup.Visibility == Visibility.Visible && setup.IsEnabled, "Tools offers setup with clipboard disabled");
                await Capture("tools");
                Invoke(setup);
                await Task.Delay(350);
                Check(currentDialog?.PrimaryButtonText == "Reconnect", "Temporary drive needs consent even when all other sharing is off");
                await Capture("companion-reconnect", currentDialog);
                currentDialog!.Hide();
                await Task.Delay(350);
                Check(ActiveSession == desktop && !probe.Client.AdvancedSettings9.RedirectClipboard && desktop.State.Phase == Phase.Connected,
                    "Cancelling setup preserves the original session and clipboard settings");
                var modeCheck = new GraphicsResult.Check("0x00000000", 12, 12, "11.0");
                var sampleReport = new[] { 32, 64 }.Select(bits => new GraphicsResult(bits, "RDP", true, modeCheck,
                    modeCheck, modeCheck, "0x00000000", new("0x887A0022"), modeCheck));
                var graphics = ShowGraphics("127.0.0.1", sampleReport.Select(r => r.Summary + "\n" + r.Advice).ToList());
                await Task.Delay(350);
                Check(currentDialog?.Title.ToString() == "Graphics on 127.0.0.1", "Graphics report identifies the target");
                await Capture("graphics-example", currentDialog);
                currentDialog!.Hide();
                await graphics;
                Invoke(toolsButton);
                await Task.Delay(100);
                var display = ChooseDisplay(desktop, false);
                await Task.Delay(350);
                var displayPanel = (StackPanel)((StackPanel)((ScrollViewer)currentDialog!.Content).Content).Children[0];
                var sizes = displayPanel.Children.OfType<ComboBox>().Single();
                sizes.SelectedIndex = (int)DesktopMode.Fixed1080;
                Check(sizes.Items.Count == 6 && sizes.SelectedItem.ToString()!.Contains("1920"), "Display offers fixed RDP sizes");
                await Capture("display", currentDialog);
                Invoke(FindButton(currentDialog!, "Apply")!);
                await display;
                Check(probe.Mode == DesktopMode.Fixed1080 && probe.Client.AdvancedSettings9.SmartSizing,
                    "Fixed remote resolution scales locally");
                probe.SetMode(DesktopMode.Native);
                Check(!probe.Client.AdvancedSettings9.SmartSizing, "1:1 disables smart sizing");
                probe.SetMode(DesktopMode.Fit);
                Check(probe.Client.AdvancedSettings9.SmartSizing, "Fit enables smart sizing");
                var native = (DesktopWindow)host;
                // Feed the viewer only. Never inject test keystrokes into Windows.
                void CtrlAlt(Keys extra = Keys.None)
                {
                    native.KeyboardGesture(Keys.ControlKey, 0);
                    native.KeyboardGesture(Keys.Menu, 0);
                    if (extra != Keys.None)
                    {
                        native.KeyboardGesture(extra, 2);
                        native.KeyboardGesture(extra, 3);
                    }
                    native.KeyboardGesture(Keys.Menu, 1);
                    native.KeyboardGesture(Keys.ControlKey, 1);
                }
                if (App.BackgroundSmoke)
                {
                    Check(!probe.KeyboardEngaged && !native.Listening, "Background desktop leaves keyboard input alone");
                    int releases = 0;
                    void Released() => releases++;
                    native.ReleaseFocus += Released;
                    CtrlAlt(Keys.Left);
                    CtrlAlt(Keys.Right);
                    CtrlAlt(Keys.End);
                    Check(releases == 0, "Ctrl+Alt with arrows or End never requests a keyboard release");
                    CtrlAlt();
                    native.ReleaseFocus -= Released;
                    Check(releases == 1, "Ctrl+Alt alone requests one keyboard release");
                }
                if (checkFocus)
                {
                    await WaitForForeground();
                    Invoke(FindButton(desktop.Tab, "Focus desktop") ?? FindButton((Grid)desktop.Tab.Content, "Focus desktop")!);
                    await Task.Delay(150);
                    Check(probe.KeyboardEngaged, "Native keyboard and Windows key active only in foreground desktop");
                    var routed = new List<int>();
                    var testKeys = new WindowsKey(native, (key, up) => routed.Add(RemoteKeys.Data((Keys)key, up)));
                    testKeys.Start();
                    Check(testKeys.Active && testKeys.Route(0x5B, false) && testKeys.Route(0x52, false) &&
                        testKeys.Route(0x52, true) && testKeys.Route(0x5B, true), "Windowed desktop captures Win+R");
                    await Task.Delay(150);
                    Check(routed.SequenceEqual(new[] { 0x015B0001, RemoteKeys.Data(Keys.R, false), RemoteKeys.Data(Keys.R, true),
                        unchecked((int)0xC15B0001) }), "Win+R sent in order");
                    native.KeyboardGesture(Keys.ControlKey, 0);
                    native.KeyboardGesture(Keys.Menu, 0);
                    testKeys.Route((int)Keys.LMenu, false);
                    Check(testKeys.Route((int)Keys.Tab, false) && testKeys.Route((int)Keys.Tab, true),
                        "Windowed desktop captures Alt+Tab");
                    testKeys.Route((int)Keys.LMenu, true);
                    native.KeyboardGesture(Keys.Menu, 1);
                    native.KeyboardGesture(Keys.ControlKey, 1);
                    await Task.Delay(150);
                    testKeys.Stop();
                    Check(probe.KeyboardEngaged && !testKeys.Route(0x5B, false),
                        "Intercepted Ctrl+Alt+Tab leaves RDP in control and stopped hooks ignore input");
                    Check(FindButton((Grid)desktop.Tab.Content, "Win") != null, "Dedicated remote Start action");
                    CtrlAlt(Keys.Left);
                    events.OnFocusReleased(-1);
                    await Task.Delay(150);
                    Check(probe.KeyboardEngaged, "Ctrl+Alt+Left keeps the windowed desktop focused");
                    CtrlAlt();
                    await Task.Delay(300);
                    Check(!probe.KeyboardEngaged && !native.ContainsFocus, "Ctrl+Alt alone releases the windowed desktop");
                    var monitor = System.Windows.Forms.Screen.FromHandle(Hwnd);
                    var full = ChooseDisplay(desktop, true);
                    await Task.Delay(320);
                    await Capture("fullscreen", currentDialog);
                    Invoke(FindButton(currentDialog!, "Enter full screen")!);
                    await full;
                    await Task.Delay(160);
                    Check(host.Bounds == monitor.Bounds && probe.KeyboardEngaged, "Full-screen native bounds and remote keyboard engaged");
                    CtrlAlt(Keys.Right);
                    events.OnFocusReleased(1);
                    await Task.Delay(150);
                    Check(host.Bounds == monitor.Bounds && probe.KeyboardEngaged, "Ctrl+Alt+Right keeps full screen focused");
                    CtrlAlt();
                    await Task.Delay(300);
                    Check(!probe.KeyboardEngaged && !native.Listening && !native.ContainsFocus && host.Bounds != monitor.Bounds,
                        "Simulated Ctrl+Alt releases keyboard and returns to host");
                    Check(FindButton((Grid)desktop.Tab.Content, "Focus desktop")?.FocusState == FocusState.Keyboard, "Host focus lands on Focus desktop");
                }
                using var second = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
                second.Start();
                await OpenSession(loopback with { Port = ((System.Net.IPEndPoint)second.LocalEndpoint).Port, Clipboard = true }, null);
                var other = ActiveSession!;
                var otherRdp = (RdpSurface)other.Surface!;
                await Task.Delay(180);
                Check(!host.Visible && otherRdp.Client.Parent!.Visible && !Equals(desktop.Tab.Header, other.Tab.Header) &&
                    !probe.Client.AdvancedSettings9.RedirectClipboard && otherRdp.Client.AdvancedSettings9.RedirectClipboard,
                    "Separate RDP hosts, same-name tabs and clipboard settings");
                var otherEvents = new AxMSTSCLib.AxMsRdpClient10NotSafeForScriptingEventMulticaster(otherRdp.Client);
                otherEvents.OnLoginComplete();
                await Task.Delay(150);
                // Two local, unauthenticated ActiveX hosts. Only the test markers are painted.
                using (var marker = new System.Windows.Forms.Panel {
                    BackColor = System.Drawing.Color.MediumSeaGreen, Bounds = new(25, 30, 230, 160) })
                using (var secondMarker = new System.Windows.Forms.Panel {
                    BackColor = System.Drawing.Color.CornflowerBlue, Bounds = new(40, 35, 185, 110) })
                {
                    // The preview strip can move the fitted picture inside its host.
                    static void AddMarker(RdpSurface surface, System.Windows.Forms.Panel panel)
                    {
                        var client = surface.Client;
                        var offset = panel.Location;
                        void Align(object? sender, EventArgs args) =>
                            panel.Location = new(client.Left + offset.X, client.Top + offset.Y);
                        client.Parent!.Controls.Add(panel);
                        client.LocationChanged += Align;
                        panel.Disposed += (_, _) => client.LocationChanged -= Align;
                        Align(null, EventArgs.Empty);
                        _ = panel.Handle;
                        panel.BringToFront();
                    }
                    AddMarker(probe, marker);
                    AddMarker(otherRdp, secondMarker);
                    library.Servers.Add(desktop.Server);
                    var issue = AgentAccess(desktop.Server);
                    await Task.Delay(350);
                    Invoke(FindButton(currentDialog!, "Issue key")!);
                    for (int i = 0; i < 50 && currentDialog?.CloseButtonText != "Done"; i++) await Task.Delay(50);
                    string testKey = agent!.Key;
                    var attach = await AgentGrant.Request(testKey, new(AgentAction.Control));
                    await issue;
                    Check(attach.Success && controlledTab == desktop && ActiveSession == other && !dialogOpen &&
                        !host.Visible && WatchAgent.Visibility == Visibility.Visible && probe.Tools?.Enabled == false && sessions.Count == 2,
                        "Key attaches to the exact hidden desktop without switching tabs or needing Tools");
                    string handle = this.control!.Id;
                    Check(attach.Message.Contains(handle), "Control returns a fresh session handle");
                    Check(!(await AgentGrant.Request(testKey, new(AgentAction.PowerShell, handle, "1+1"))).Success,
                        "Existing interactive grants do not gain direct PowerShell");
                    Check(!(await AgentGrant.Request(testKey, new(AgentAction.Command, handle, "pwd"))).Success &&
                        !(await AgentGrant.Request(testKey, new(AgentAction.TerminalWrite, handle, "pwd"))).Success,
                        "RDP terminal input requires a screen check first");
                    Previews.IsChecked = true;
                    UpdatePreviews();
                    for (int i = 0; i < 15 && previews.Values.Any(p => p.Image.Source == null); i++)
                    {
                        await Task.Delay(200);
                        await RefreshPreviews();
                    }
                    var picture = await AgentGrant.Request(testKey, new(AgentAction.Screen, handle));
                    Check(picture.Success && picture.Image != null && picture.Message.Contains("frame="),
                        "MCP screen returns the assigned background window " + picture.Message);
                    void CheckMarker(string image)
                    {
                        using var decoded = new System.Drawing.Bitmap(new MemoryStream(Convert.FromBase64String(image)));
                        var pixel = decoded.GetPixel(100 * decoded.Width / probe.Viewport.Width, 90 * decoded.Height / probe.Viewport.Height);
                        Check(pixel.G > pixel.R + 40 && pixel.G > pixel.B + 25, "Image contains the assigned green marker");
                    }
                    CheckMarker(picture.Image!);
                    Check(previews.Count == 2 && previews[desktop].Image.Source != null && previews[other].Image.Source != null,
                        "Expanded strip paints the active and hidden desktop");
                    await Capture("session-previews");
                    Invoke(HandOff);
                    await Task.Delay(200);
                    Check(this.control.Paused && !(await AgentGrant.Request(testKey, new(AgentAction.Screen, handle))).Success &&
                        !(await AgentGrant.Request(testKey, new(AgentAction.Control))).Success &&
                        !(await AgentGrant.Request(testKey, new(AgentAction.Connect))).Success &&
                        !(await AgentGrant.Request(testKey, new(AgentAction.StartCompanion))).Success,
                        "Background takeover blocks screen, reattach, connect and companion startup");
                    await Capture("agent-paused");
                    Invoke(HandOff);
                    await Task.Delay(200);
                    Check(!(await AgentGrant.Request(testKey, new(AgentAction.Screen, handle))).Success &&
                        (await AgentGrant.Request(testKey, new(AgentAction.Control))).Success && this.control.Id != handle && ActiveSession == other,
                        "Resume keeps the key, invalidates the old handle and preserves the user's tab");
                    Invoke(WatchAgent);
                    await Task.Delay(350);
                    Check(ActiveSession == desktop && host.Visible && !this.control.Paused, "Show session opens the assigned desktop on demand");
                    Invoke(previews[other].Tile);
                    await Task.Delay(650);
                    Check(ActiveSession == other && !this.control.Paused && controlledTab == desktop,
                        "Switching tabs preserves background control of the original session");
                    var backgroundFrame = await AgentGrant.Request(testKey, new(AgentAction.Screen, this.control.Id));
                    Check(backgroundFrame.Success && backgroundFrame.Image != null,
                        $"Background screen after tab switch (control={probe.Client.Bounds}, marker={marker.Bounds})");
                    CheckMarker(backgroundFrame.Image!);
                    await Capture("both-previews");
                    Check(previews[other].Image.Source != null && previews[desktop].Image.Source != null, "Both sessions have previews after switching tabs");
                    if (App.BackgroundSmoke && AppWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter window)
                    {
                        window.Minimize();
                        await Task.Delay(500);
                        Check(window.State == Microsoft.UI.Windowing.OverlappedPresenterState.Minimized &&
                            (await AgentGrant.Request(testKey, new(AgentAction.Screen, this.control.Id))).Success &&
                            !this.control.Paused && !host.Visible, "Minimizing preserves background capture without activation");
                        window.Restore(false);
                        await Task.Delay(350);
                    }
                    RevokeAgent();
                    ClearPreviews();
                    Check(previews.Count == 0 && !previewsTimer.IsEnabled, "Hiding the strip clears thumbnails and stops capture");
                    await SmokePowerShellAgent(Check, desktop, other);
                    var viewKey = AgentAccess(desktop.Server);
                    await Task.Delay(350);
                    var grantOptions = (StackPanel)((StackPanel)((ScrollViewer)currentDialog!.Content).Content).Children[0];
                    grantOptions.Children.OfType<ComboBox>().First().SelectedIndex = (int)AgentMode.View;
                    var checks = grantOptions.Children.OfType<CheckBox>().ToList();
                    checks[0].IsChecked = checks[1].IsChecked = false;
                    checks[2].IsChecked = true;
                    Invoke(FindButton(currentDialog!, "Issue key")!);
                    for (int i = 0; i < 50 && currentDialog?.CloseButtonText != "Done"; i++) await Task.Delay(50);
                    Check(ActiveSession == desktop && agent != null && currentDialog?.CloseButtonText == "Done",
                        "Optional preparation selects a signed-in tab before issuing the key");
                    string viewerKey = agent!.Key;
                    var viewing = await AgentGrant.Request(viewerKey, new(AgentAction.Control));
                    await viewKey;
                    Check(rights == new AgentRights(AgentMode.View, false, false), "Key respects view-only options " + rights);
                    Check(viewing.Success, "Attach with view-only key " + (viewing.Success ? "" : viewing.Message));
                    marker.BringToFront();
                    var viewImage = await AgentGrant.Request(viewerKey, new(AgentAction.Screen, this.control!.Id));
                    Check(viewImage.Success, "View-only key can read the assigned tab " + (viewImage.Success ? "" : viewImage.Message));
                    foreach (var verb in new[] { AgentAction.Tools, AgentAction.Connect, AgentAction.Terminal, AgentAction.StartCompanion })
                    {
                        var deniedRequest = new AgentRequest(verb, verb == AgentAction.Terminal ? this.control.Id : null);
                        var deniedResult = await AgentGrant.Request(viewerKey, deniedRequest);
                        Check(!deniedResult.Success && deniedResult.Message.Contains("does not allow"), $"View-only key refuses {verb} over the pipe");
                    }
                    RevokeAgent();
                    library.Servers.Remove(desktop.Server);
                    Tabs.SelectedItem = other.Tab;
                    await Task.Delay(200);
                }
                using (var pendingServer = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0))
                {
                    pendingServer.Start();
                    var target = loopback with { Id = Guid.NewGuid(), Port = ((System.Net.IPEndPoint)pendingServer.LocalEndpoint).Port };
                    library.Servers.Add(target);
                    var issue = AgentAccess(target);
                    await Task.Delay(350);
                    Invoke(FindButton(currentDialog!, "Issue key")!);
                    for (int i = 0; i < 50 && currentDialog?.CloseButtonText != "Done"; i++) await Task.Delay(50);
                    var connecting = await AgentGrant.Request(agent!.Key, new(AgentAction.Connect));
                    await issue;
                    var pendingTab = controlledTab!;
                    Check(connecting.Success && pendingTab.Server == target && ActiveSession == other &&
                        pendingTab.Surface is RdpSurface { Viewport.Width: 1280, Viewport.Height: 720 } background &&
                        !background.Client.Parent!.Visible && !pendingTab.Cell.IsLoaded, "Agent opens a new connection without selecting its tab");
                    using var socket = await pendingServer.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds(6));
                    Check((await AgentGrant.Request(agent.Key, new(AgentAction.Connect))).Success && sessions.Count == 3,
                        "A pending background connection is reused");
                    CloseSession(pendingTab.Tab);
                    Check(this.control!.Paused && ActiveSession == other, "Closing a background connection cuts off its agent");
                    RevokeAgent();
                    library.Servers.Remove(target);
                }
                await other.ShowTools!();
                await Task.Delay(200);
                Invoke(FindButton((Grid)other.Tab.Content, "Set up or update")!);
                await Task.Delay(350);
                Check(currentDialog?.PrimaryButtonText == "Reconnect" && otherRdp.Tools?.Enabled == false,
                    "Setup asks before sharing a drive even when clipboard is on");
                currentDialog!.Hide();
                await Task.Delay(300);
                Check(currentDialog == null && !other.Stop.IsCancellationRequested && otherRdp.Tools?.Enabled == false,
                    "Cancelling setup leaves companion access off");
                otherEvents.OnDisconnected(14087);
                for (int i = 0; i < 50 && other.Surface != null; i++) await Task.Delay(50);
                Check(other.Surface == null && other.State.Code == 14087 && sessions.Count == 2 &&
                    desktop.State.Phase == Phase.Connected && desktop.Surface == probe && !host.IsDisposed,
                    "RDP authentication failure releases only the failed desktop and keeps both tabs open");
                await Task.Delay(200);
                await Capture("auth-failure");
                Invoke(FindButton(other.Cell, "WinRM tools")!);
                await Task.Delay(350);
                Check(currentDialog?.Title.ToString() == "WinRM tools" && desktop.Surface == probe && sessions.Count == 2,
                    "WinRM tools opens from the failed tab without disturbing the other desktop");
                currentDialog!.Hide();
                await Task.Delay(300);
                CloseSession(other.Tab);
                var before = Environment.GetLogicalDrives();
                await OpenSession(loopback with { Port = ((System.Net.IPEndPoint)second.LocalEndpoint).Port }, null, setupTools: true);
                var setupSession = ActiveSession!;
                var setupRdp = (RdpSurface)setupSession.Surface!;
                var letter = setupRdp.SetupLetter;
                Check(letter != null && !before.Contains(letter + "\\") && !setupRdp.Client.AdvancedSettings9.RedirectClipboard &&
                    setupSession.State.Phase == Phase.Connecting, "ActiveX accepts the isolated setup drive without clipboard");
                var control = (MSTSCLib.IMsRdpClientNonScriptable5)setupRdp.Client.GetOcx()!;
                var drives = control.DriveCollection;
                var shared = Enumerable.Range(0, (int)drives.DriveCount).Select(i => drives.get_DriveByIndex((uint)i))
                    .Where(d => d.RedirectionState).Select(d => d.Name.TrimEnd('\0', '\\')).ToArray();
                Check(!control.RedirectDynamicDrives && shared.Length == 1 && shared[0] == letter,
                    "Only the installer drive remains selected when ActiveX starts connecting");
                var setupFiles = Directory.GetFiles(letter + "\\");
                Check(setupFiles.Length == 1 && Path.GetFileName(setupFiles[0]) == ToolWire.SetupName &&
                    File.ReadAllBytes(setupFiles[0]).SequenceEqual(File.ReadAllBytes(CompanionPackage.VerifiedPath())),
                    "Setup shares only the matching packaged companion");
                bool denied = false;
                try { File.WriteAllText(letter + "\\inert.txt", "test"); }
                catch (UnauthorizedAccessException) { denied = true; }
                Check(denied, "Setup drive disallows remote file creation");
                new AxMSTSCLib.AxMsRdpClient10NotSafeForScriptingEventMulticaster(setupRdp.Client).OnLoginComplete();
                await Task.Delay(550);
                var setupPanel = (Grid)setupSession.Tab.Content;
                var stopWaiting = FindButton(setupPanel, "Stop waiting")!;
                Check(stopWaiting.Visibility == Visibility.Visible && FindButton(setupPanel, "Refresh")?.IsEnabled == false,
                    "Setup opens automatically and waits for companion without clipboard");
                await Capture("companion-wait");
                Invoke(stopWaiting);
                await Task.Delay(300);
                Check(FindButton(setupPanel, "Check again")?.Visibility == Visibility.Visible && setupRdp.Tools?.Enabled == false,
                    "Stopping setup re-enables discovery without granting access");
                CloseSession(setupSession.Tab);
                Check(!Environment.GetLogicalDrives().Contains(letter + "\\"), "Closing the tab releases the temporary setup drive");
                Tabs.SelectedItem = desktop.Tab;
                await Task.Delay(200);
                Check(host.Visible && desktop.State.Phase == Phase.Connected && sessions.Count == 1, "Closing one RDP preserves the other");
                events.OnAutoReconnecting(2308, 1, out var retry);
                Check(retry == MSTSCLib.AutoReconnectContinueState.autoReconnectContinueAutomatic &&
                    desktop.State.Phase == Phase.Reconnecting, "Simulated network interruption");
                events.OnAutoReconnecting2(2308, false, 1, 3);
                Check(desktop.State.Message.Contains("Waiting"), "Show unavailable network");
                events.OnAutoReconnected();
                Check(desktop.State.Phase == Phase.Connected, "Simulated recovery");
                events.OnAutoReconnecting(263, 1, out retry);
                Check(retry == MSTSCLib.AutoReconnectContinueState.autoReconnectContinueStop, "Stop on server trust failure");
                events.OnAutoReconnecting(2308, 2, out retry);
                CloseSession(desktop.Tab);
                events.OnAutoReconnected();
                Check(host.IsDisposed, "RDP host disposed");
            }
            await Task.Delay(450);
            Check(sessions.Count == 0, "Closed session stays closed");
            using (var restart = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0))
            {
                restart.Start();
                var test = loopback with { Name = "Restart test", Port = ((System.Net.IPEndPoint)restart.LocalEndpoint).Port, User = "demo" };
                Save(test);
                vault.Create("60382917", test, disposable);
                await OpenSession(test, disposable);
                var waiting = ActiveSession!;
                using var first = await restart.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds(8));
                await OpenSession(test, disposable);
                var duplicate = ActiveSession!;
                using var second = await restart.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds(8));
                Tabs.SelectedItem = Home;
                Folders.SelectedIndex = 2;
                await Task.Delay(300);
                await ChooseMenu(Rows.Items.OfType<ListViewItem>().Single(i => i.Tag == duplicate), "Show session");
                Check(ActiveSession == duplicate, "Same-profile session menu shows the selected tab");
                Tabs.SelectedItem = Home;
                await Task.Delay(300);
                await ChooseMenu(Rows.Items.OfType<ListViewItem>().Single(i => i.Tag == duplicate), "Close tab");
                Check(sessions.Count == 1 && sessions.ContainsKey(waiting.Tab), "Session menu closes only its own tab");
                Tabs.SelectedItem = waiting.Tab;
                var events = new AxMSTSCLib.AxMsRdpClient10NotSafeForScriptingEventMulticaster(((RdpSurface)waiting.Surface!).Client);
                events.OnLoginComplete();
                restart.Stop();
                events.OnDisconnected(3);
                async Task WaitForState(string state)
                {
                    for (int i = 0; i < 160 && waiting.Indicator.Text != state; i++) await Task.Delay(100);
                    Check(waiting.Indicator.Text == state && waiting.Tab.IconSource != null, state + " and tab indicator");
                }
                await WaitForState("RDP port offline");
                Check(waiting.AutoReconnect is { IsOn: false }, "Automatic reconnect starts off");
                await Capture("offline");
                waiting.AutoReconnect!.IsOn = true;
                Tabs.SelectedItem = Home;
                using var online = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, test.Port);
                online.Start();
                await WaitForState("RDP port available");
                Check(!dialogOpen && sessions.Count == 1 && waiting.AutoReconnect.IsOn, "Port recovery in background does not steal focus");
                Tabs.SelectedItem = waiting.Tab;
                await Task.Delay(280);
                await Capture("available");
                await WaitForForeground();
                if (checkFocus)
                {
                    for (int i = 0; i < 75 && !dialogOpen; i++) await Task.Delay(100);
                    Check(dialogOpen && !waiting.AutoReconnect.IsOn, "Automatic reconnect requests verification once");
                }
                else Invoke(FindButton(waiting.Cell, "Reconnect")!);
                await PinPrompt();
                currentDialog!.Hide();
                await Task.Delay(400);
                Check(sessions.Count == 1 && ActiveSession == waiting && !waiting.AutoReconnect.IsOn,
                    "Cancel preserves the disconnected tab and disarms retry");
                waiting.AutoReconnect.IsOn = true;
                CloseSession(waiting.Tab);
                Check(waiting.Stop.IsCancellationRequested && sessions.Count == 0, "Closing disarms background checks");
                vault.Reset();
                Save(test, remove: true);
                Folders.SelectedIndex = 0;
            }
            using (var gateway = new RdpSurface(this, loopback with { Gateway = "gateway.example", Clipboard = true }, _ => {}))
            {
                gateway.Configure(null);
                var transport = gateway.Client.TransportSettings2;
                Check(transport.GatewayUsageMethod == 1 && transport.GatewayCredSharing == 0 &&
                      gateway.Client.AdvancedSettings9.RedirectClipboard && !gateway.Client.AdvancedSettings9.RedirectDrives,
                      "Gateway requires separate sign-in and only requested sharing");
            }
            Check(Library.Read(libraryFile).Servers.Count == 5, "One-off connection leaves library unchanged");
            if (int.TryParse(Environment.GetEnvironmentVariable("MYRDP_TEST_PORT"), out int port))
            {
                string key = Environment.GetEnvironmentVariable("MYRDP_TEST_KEY")!;
                string password = Environment.GetEnvironmentVariable("MYRDP_TEST_TOKEN")!;
                var test = new Server { Host = "127.0.0.1", Port = port, Name = "Loopback SSH", Protocol = Protocol.SSH, User = "smoke" };
                Atomic.Write(Path.Combine(App.Folder, "known-hosts.json"),
                    JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string,string> { [test.Address] = key }));
                await OpenSession(test, password);
                var live = ActiveSession!;
                Check(live.State.Phase == Phase.Connected, "SSH login " + live.State);
                var web = ((WebView2)live.Cell.Children[0]).CoreWebView2;
                await web.ExecuteScriptAsync("term.input('ping\\r',true)");
                bool echoed = false;
                for (int i = 0; i < 40 && !echoed; i++)
                {
                    await Task.Delay(100);
                    echoed = await web.ExecuteScriptAsync("Array.from({length:term.buffer.active.length},(_,i)=>term.buffer.active.getLine(i).translateToString()).join('').includes('loopback-ok')") == "true";
                }
                Check(echoed, "Terminal round trip");
                Previews.IsChecked = true;
                UpdatePreviews();
                for (int i = 0; i < 25 && previews[live].Image.Source == null; i++) await Task.Delay(100);
                Check(previews[live].Image.Source != null, "Preview the SSH terminal in the session strip");
                ClearPreviews();
                await Task.Delay(250);
                await web.ExecuteScriptAsync("term.input('resized\\r',true)");
                bool resized = false;
                for (int i = 0; i < 30 && !resized; i++)
                {
                    await Task.Delay(100);
                    resized = await web.ExecuteScriptAsync("Array.from({length:term.buffer.active.length},(_,i)=>term.buffer.active.getLine(i).translateToString()).join('').includes('resize-ok')") == "true";
                }
                Check(resized, "SSH still echoes after expanding and collapsing previews");
                await OpenSession(loopback, null);
                Check(sessions.Count == 2, "Two session tabs");
                CloseSession(ActiveSession!.Tab);
                Tabs.SelectedItem = live.Tab;
                await Task.Delay(350);
                Check(ActiveSession == live && live.State.Phase == Phase.Connected, "Closing RDP preserves SSH");
                using var login = new SshLogin(test, password);
                using var bad = new SftpClient(login.Info);
                try
                {
                    await SshLogin.Authenticate(bad, test, (_, _, _) => Task.FromResult(false), default);
                    throw new Exception("Untrusted host connected");
                }
                catch (HostRejectedException) { Check(!bad.IsConnected, "Reject unknown SSH key"); }
                using var good = new SshLogin(test, password);
                using var client = new SftpClient(good.Info);
                await SshLogin.Authenticate(client, test, (_, hash, _) => Task.FromResult(hash == key), default);
                string local = Path.Combine(App.Folder, "sample.bin");
                var progress = new Progress<long>();
                File.WriteAllText(local, "MyRDP transfer");
                await FileTransfer.Copy(client, local, "/transfer.bin", true, progress, default);
                File.WriteAllText(local, "original");
                try { await FileTransfer.Copy(client, local, "/transfer.bin", false, progress, new CancellationToken(true)); }
                catch (OperationCanceledException) { }
                Check(File.ReadAllText(local) == "original", "Cancelled transfer preserves destination");
                await FileTransfer.Copy(client, local, "/transfer.bin", false, progress, default);
                Check(File.ReadAllText(local) == "MyRDP transfer", "SFTP upload and download");
                CloseSession(live.Tab);
                var keyPath = Environment.GetEnvironmentVariable("MYRDP_CLIENT_KEY")!;
                await OpenSession(test with { KeyPath = keyPath }, "");
                Check(ActiveSession?.State.Phase == Phase.Connected, "SSH private key login");
                CloseSession(ActiveSession!.Tab);
            }
            if (App.BackgroundSmoke) Check(GetForegroundWindow() != Hwnd, "Background test finished without foreground focus");
            File.AppendAllText(log, "DONE\n");
        }
        catch (Exception e) { File.AppendAllText(log, e.ToString()); Environment.ExitCode = 1; }
        finally { Close(); }
    }

    private static Button? FindButton(DependencyObject node, string content)
    {
        if (node is Button button && (button.Content?.ToString() == content || button.Tag as string == content)) return button;
        if (node is Expander { IsExpanded: false, Content: DependencyObject body } && FindButton(body, content) is { } hidden)
            return hidden;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
            if (FindButton(VisualTreeHelper.GetChild(node, i), content) is { } result) return result;
        return null;
    }

    private async Task Capture(string name, UIElement? element = null)
    {
        var bitmap = new RenderTargetBitmap();
        await bitmap.RenderAsync(element ?? Root);
        var pixels = await bitmap.GetPixelsAsync();
        using var stream = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, (uint)bitmap.PixelWidth, (uint)bitmap.PixelHeight, 96, 96, pixels.ToArray());
        await encoder.FlushAsync();
        stream.Seek(0);
        using var file = File.Create(Path.Combine(App.Folder, name + ".png"));
        await stream.AsStreamForRead().CopyToAsync(file);
    }
}
