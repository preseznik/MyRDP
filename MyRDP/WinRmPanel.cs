using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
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
        internal readonly ComboBox Method = new() { Header = "Console setup", HorizontalAlignment = HorizontalAlignment.Stretch };
        internal readonly StackPanel Fields;

        internal WinRmPanel(Server source, LanPeer? peer)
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
                account.Header = ip ? "Windows credentials required for an IP address" : "Use another Windows account";
            }
            host.TextChanged += (_, _) => AddressChanged();
            AddressChanged();
            account.Collapsed += (_, _) => { user.Text = ""; Clear(); };
            Fields = new StackPanel { Spacing = 5, Children = {
                host, https, Label("Use a domain hostname for Kerberos (5985). HTTPS requires a matching certificate.", 13),
                control,
                Label("Save to install or update Companion and pair this PC. An idle Companion may restart. Leave control off for viewing only.", 13),
                Label("Sign in as the user of the unlocked console. WinRM access is required.", 13), account
            } };
        }

        internal WinRmSetup Validate() => WinRmSetup.Create(host.Text, https.IsChecked == true,
            control.IsChecked == true, user.Text.Trim(), password.Password);
        internal void Clear() => password.Password = "";
        internal Task<LanPeer> Run(WinRmSetup setup, Server profile, string viewer, string? expected)
        {
            try { return setup.Run(profile, viewer, expected, user.Text.Trim(), password.Password); }
            finally { Clear(); }
        }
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
