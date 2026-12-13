using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using System.Runtime.InteropServices;

namespace MyRDP;

public sealed partial class MainWindow
{
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();

    private Task Reconnect(Live live)
    {
        if (live.AutoReconnect != null) live.AutoReconnect.IsOn = false;
        // A one-time Windows sign-in must stay one-time, even on a saved profile.
        bool saved = live.State.Details?.Interactive != true &&
            library.Servers.Any(s => s.Identity == live.Server.Identity);
        return Connect(live.Server, saved, replace: live);
    }

    private async Task WatchRestart(Live live, StackPanel result, Button retry)
    {
        var server = live.Server;
        var token = live.Stop.Token;
        var status = Label("Checking RDP availability…");
        AutomationProperties.SetLiveSetting(status, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        var dot = new Ellipse { Width = 12, Height = 12, Fill = new SolidColorBrush(Microsoft.UI.Colors.Gray) };
        const string option = "Reconnect automatically when available";
        var toggle = new ToggleSwitch { OffContent = option, OnContent = option };
        AutomationProperties.SetName(toggle, option);
        live.AutoReconnect = toggle;
        var hint = Label("Checks every 5 seconds. Sign-in still requires verification.", 13);
        hint.Opacity = .8;
        result.MaxWidth = 440;
        retry.HorizontalAlignment = HorizontalAlignment.Stretch;
        retry.Style = (Style)Application.Current.Resources["AccentButtonStyle"];
        result.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { dot, status } });
        result.Children.Add(retry);
        result.Children.Add(new StackPanel { Spacing = 4, Children = { toggle, hint } });
        int generation = lockGeneration;
        toggle.Toggled += (_, _) =>
        {
            generation = lockGeneration;
            hint.Text = toggle.IsOn ? "Keep this tab in front to verify sign-in when the PC returns."
                : "Checks every 5 seconds. Sign-in still requires verification.";
        };
        bool ProfileChanged() => live.FromLibrary &&
            !library.Servers.Any(s => s.Identity == server.Identity && s.Sharing == server.Sharing);
        int successes = 0;
        bool waitingForShutdown = live.State.Details?.Extended is 25 or 26;
        while (!token.IsCancellationRequested)
        {
            bool online = !ProfileChanged() && await PortStatus.Reachable(server, token);
            token.ThrowIfCancellationRequested();
            if (ProfileChanged())
            {
                toggle.IsOn = toggle.IsEnabled = false;
                retry.IsEnabled = false;
                live.Tab.IconSource = null;
                status.Text = live.Indicator.Text = "Checks stopped · Connection changed";
                dot.Fill = new SolidColorBrush(Microsoft.UI.Colors.Gray);
                hint.Text = "Connect from the updated library entry.";
                return;
            }
            if (!online) waitingForShutdown = false;
            successes = online ? successes + 1 : 0;
            // A reboot can leave the old listener up briefly. Don't race it or a flapping port.
            bool ready = successes >= (waitingForShutdown ? 7 : 2);
            string state = !online ? "RDP port offline" : ready ? "RDP port available" : "RDP port responding · Confirming…";
            if (status.Text != state)
            {
                var color = !online ? Windows.UI.Color.FromArgb(255, 231, 74, 80) :
                    ready ? Windows.UI.Color.FromArgb(255, 25, 181, 104) : Microsoft.UI.Colors.Orange;
                dot.Fill = new SolidColorBrush(color);
                live.Tab.IconSource = new FontIconSource { Glyph = "\uE915", Foreground = dot.Fill };
                status.Text = live.Indicator.Text = state;
                AutomationProperties.SetName(live.Tab, $"{server.Address} · {state}");
                reachable[server.Address] = online;
                PaintStatus();
            }
            if (generation != lockGeneration) toggle.IsOn = false;
            if (ready && toggle.IsOn)
            {
                if (sessions.Values.Any(s => s != live && s.Server.Identity == server.Identity &&
                    s.State.Phase is Phase.Connected or Phase.Connecting or Phase.Reconnecting))
                {
                    toggle.IsOn = false;
                    hint.Text = "Another session is already open for this connection.";
                }
                else if (ActiveSession == live && GetForegroundWindow() == Hwnd && !signingIn && !dialogOpen)
                {
                    await Guard(() => Reconnect(live));
                }
            }
            await Task.Delay(TimeSpan.FromSeconds(5), token);
        }
    }
}
