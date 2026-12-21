using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System.Diagnostics;
using System.Net;

namespace MyRDP;

public sealed partial class MainWindow
{
    private sealed class WinRmPanel
    {
        private readonly TextBox host = new() { Header = "WinRM host", PlaceholderText = "server.example.com or private IPv4" };
        private readonly CheckBox https = new() { Content = "Use trusted HTTPS (5986)" };
        private readonly TextBox user = new() { Header = "Windows account", PlaceholderText = @"DOMAIN\user or PC\user" };
        private readonly PasswordBox password = new() { Header = "WinRM password · used once" };
        private readonly CheckBox control = new() { Content = "Allow control, clipboard and file transfers" };
        private readonly CheckBox prompt = new() { Content = "Prompt for Windows credentials in PowerShell" };
        internal bool Prompt => prompt.IsChecked == true;
        internal readonly ComboBox Method = new() { Header = "Console setup", HorizontalAlignment = HorizontalAlignment.Stretch };
        internal readonly StackPanel Fields;

        internal WinRmPanel(Server source, LanPeer? peer, RadioButtons? actions = null)
        {
            Method.ItemsSource = peer == null ? new[] { "Set up with WinRM", "Pair manually with a code" } :
                new[] { "Update and pair with WinRM", "Pair manually with a code", "Keep current pairing" };
            Method.SelectedIndex = peer == null ? 0 : 2;
            host.Text = peer?.WinRmHost ?? (source.Protocol is Protocol.ConsoleOnly or Protocol.RDP ? source.Host : "");
            https.IsChecked = peer?.WinRmHost != null ? peer.Https : IPAddress.TryParse(host.Text, out _);
            control.IsChecked = peer?.ViewOnly == false;
            var account = new Expander { HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch, Content = new StackPanel { Spacing = 6, Children = { user, password } } };
            void AddressChanged()
            {
                bool ip = IPAddress.TryParse(host.Text.Trim(), out var parsed) && parsed.ToString() == host.Text.Trim();
                if (ip) https.IsChecked = account.IsExpanded = true;
                if (actions != null)
                {
                    if (ip) prompt.IsChecked = true;
                    https.IsEnabled = prompt.IsEnabled = !ip;
                }
                account.Header = ip ? "Windows credentials required for an IP address" : "Use another Windows account";
            }
            host.TextChanged += (_, _) => AddressChanged();
            AddressChanged();
            account.Collapsed += (_, _) => { user.Text = ""; Clear(); };
            var install = Label("Install or update Companion and pair this PC. An idle Companion may restart. Leave control off for viewing only.", 13);
            var owner = Label("Sign in as the user of the unlocked console. WinRM access is required.", 13);
            Fields = new StackPanel { Spacing = 5, Children = { host, https,
                Label("Use a domain hostname for Kerberos (5985). HTTPS requires a matching certificate.", 13),
                control, install, owner, account } };
            if (actions == null) return;
            host.IsReadOnly = !IPAddress.TryParse(source.Host, out _);
            if (!host.IsReadOnly && source.Name.Contains('.') && Uri.CheckHostName(source.Name) == UriHostNameType.Dns)
            {
                var name = ActionButton("Use " + source.Name, (_, _) =>
                {
                    host.Text = source.Name;
                    https.IsChecked = false;
                });
                void ShowName() => name.Visibility = VisibilityFor(!source.Name.Equals(host.Text, StringComparison.OrdinalIgnoreCase));
                host.TextChanged += (_, _) => ShowName();
                ShowName();
                Fields.Children.Insert(1, name);
            }
            Fields.Children.Add(prompt);
            void ShowAccount()
            {
                bool pairing = actions.SelectedIndex == (int)WinRmAction.Console;
                control.Visibility = install.Visibility = owner.Visibility = account.Visibility = VisibilityFor(pairing);
                prompt.Visibility = VisibilityFor(!pairing);
                if (!pairing) Clear();
            }
            actions.SelectionChanged += (_, _) => ShowAccount();
            ShowAccount();
        }

        internal WinRmSetup ValidateTool() => WinRmSetup.Create(host.Text, https.IsChecked == true, false, "", "", Prompt);
        internal WinRmSetup Validate() => WinRmSetup.Create(host.Text, https.IsChecked == true,
            control.IsChecked == true, user.Text.Trim(), password.Password);
        internal void Clear() => password.Password = "";
        internal Task<LanPeer> Run(WinRmSetup setup, Server profile, string viewer, string? expected)
        {
            try { return setup.Run(profile, viewer, expected, user.Text.Trim(), password.Password); }
            finally { Clear(); }
        }
    }

    private async void WinRmSelected(object sender, RoutedEventArgs args)
    {
        if (Selected is { } server) await Guard(() => WinRmTools(server));
    }

    private async Task WinRmTools(Server server, Live? failed = null)
    {
        if (server is not { Protocol: Protocol.RDP, Gateway.Length: 0 } || signingIn || dialogOpen) return;
        int generation = lockGeneration;
        bool saved = failed?.FromLibrary ?? true;
        bool Current() => generation == lockGeneration && (failed == null ? Selected?.Identity == server.Identity :
            ActiveSession == failed && !failed.Stop.IsCancellationRequested) &&
            (!saved || library.Servers.Any(s => s.Identity == server.Identity));
        if (!Current()) throw new InvalidOperationException("The saved connection changed. Open it again.");
        var peer = saved ? PairedConsole(server) : null;
        var actions = new RadioButtons { Header = "Action", MaxColumns = 2,
            ItemsSource = new[] { "Open PowerShell", "Set up console", "Windows Update", "Restart computer" }, SelectedIndex = 0 };
        var panel = new WinRmPanel(server, peer, actions);
        var hint = Label("", 13);
        void Describe() => hint.Text = (WinRmAction)actions.SelectedIndex switch
        {
            WinRmAction.Console => saved ? "Keep this RDP profile and add a console connection." : "Save a separate Console only profile.",
            WinRmAction.Updates => "Review recommended Windows updates in PowerShell. Installation requires confirmation. Restart separately.",
            WinRmAction.Restart => "Restart disconnects all users on this computer. PowerShell will ask you to confirm the computer name.",
            _ => "Open an interactive Windows PowerShell window using WinRM. RDP credentials stay in the vault."
        };
        actions.SelectionChanged += (_, _) => Describe();
        Describe();
        var content = new StackPanel { Spacing = 10, Children = {
            Label(server.Name + "  ·  " + server.Address), actions, hint, panel.Fields } };
        WinRmSetup? setup = null;
        WinRmAction action = default;
        string? Validate()
        {
            action = (WinRmAction)actions.SelectedIndex;
            if (!Enum.IsDefined(action)) return "Choose an action.";
            try { setup = action == WinRmAction.Console ? panel.Validate() : panel.ValidateTool(); }
            catch (FormatException e) { return e.Message; }
            return null;
        }
        try
        {
            if (await Ask("WinRM tools", content, "Continue", validate: Validate, defaultButton: ContentDialogButton.Close)
                != ContentDialogResult.Primary || !Current()) return;
            if (App.Smoke && !IPAddress.TryParse(setup!.Host, out _)) throw new InvalidOperationException("Missing WinRM fixture.");
            string address = await setup!.Resolve();
            if (!Current() || dialogOpen || signingIn) return;
            if (action != WinRmAction.Console)
            {
                var start = setup.Tool(action, server, address, panel.Prompt);
#if SMOKE_TESTS
                if (App.Smoke) { smokeWinRmTool = start; return; }
#endif
                using var process = Process.Start(start) ?? throw new InvalidOperationException("Windows PowerShell is unavailable.");
                return;
            }
            setup.CheckTarget(server, address);
            if (sessions.Values.Any(l => l.Server.Id == server.Id && l.Server.Protocol == Protocol.Companion && l.Surface != null))
                throw new InvalidOperationException("Close this computer’s console tab before pairing again.");
            var console = new Server { Name = server.Name + " (console)", Protocol = Protocol.ConsoleOnly,
                Host = address, Port = ShareTrust.Port, Group = server.Group };
            var paired = await SetupConsole(panel, setup, console, peer?.HostPin);
            if (!Current()) return;
            var profile = saved ? server : console;
            if (!saved) Save(profile);
            (paired with { Profile = profile.Identity }).Save(App.Folder, profile);
            DisplaySelection();
            if (await Ask("Console paired", profile.Name, "Connect console", cancel: "Close") == ContentDialogResult.Primary &&
                generation == lockGeneration && library.Servers.Contains(profile))
                await JoinDesktop(profile);
        }
        finally { panel.Clear(); }
    }

    private async Task<LanPeer> SetupConsole(WinRmPanel panel, WinRmSetup setup, Server profile, string? expected)
    {
        using var identity = ShareTrust.Identity(App.Folder, true);
        if (!ShareTrust.Current(identity)) throw new InvalidOperationException("The viewer certificate has expired.");
        var progress = Ask("Setting up " + setup.Host, new StackPanel { Spacing = 12, Children = {
            new ProgressBar { IsIndeterminate = true },
            Label("Checking the Windows console, updating Companion and pairing this PC over WinRM…")
        } }, "", cancel: "");
        var dialog = currentDialog;
        try
        {
#if SMOKE_TESTS
            if (App.Smoke) return await SmokeWinRm(setup, profile, expected);
#endif
            return await panel.Run(setup, profile, ShareTrust.Pin(identity), expected);
        }
        finally
        {
            dialog?.Hide();
            await progress;
        }
    }
}
