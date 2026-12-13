using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;

namespace MyRDP;

public sealed partial class MainWindow
{
    // Only the same profile and pin that just controlled the console are
    // eligible. Closing a tab or losing the connection never locks Windows.
    private readonly Dictionary<Guid, (string Identity, Server Target, long Seen)> recentConsoles = [];

    private async Task<bool> PrepareConsoleReturn(Server profile, Func<bool> current)
    {
        if (!recentConsoles.TryGetValue(profile.Id, out var recent) || recent.Identity != profile.Identity)
            return true;
        var target = recent.Target;
        var active = sessions.Values.FirstOrDefault(tab => tab.Server == target &&
            tab.Surface is SharedSurface { AtConsole: true, CanControl: true });
        if (active == null && Environment.TickCount64 - recent.Seen >= 600000) return true;
        var action = await Ask("Return to RDP?", $"Close LAN sharing and lock the physical console on {profile.Name} before connecting? " +
            "Your apps stay open. LAN access resumes only after Windows is unlocked. Requires Companion 0.4.1.",
            "Lock and connect", "Connect directly");
        if (action == ContentDialogResult.None || !current()) return false;
        if (action == ContentDialogResult.Secondary)
        {
            recentConsoles.Remove(profile.Id);
            return true;
        }
        if (!library.Servers.Contains(profile) || !File.Exists(LanPeer.FileName(App.Folder, profile)) ||
            LanPeer.Target(App.Folder, profile) != target || target.ViewOnly)
            throw new InvalidOperationException("The LAN pairing changed. Open the saved connection again.");
        using var identity = ShareTrust.Identity(App.Folder, false);
        if (active != null) CloseSession(active.Tab);
        recentConsoles.Remove(profile.Id);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var client = new ShareViewer();
        try
        {
            var state = await client.PrepareRdp(new IPEndPoint(IPAddress.Parse(target.Host), target.Port),
                identity, target.DesktopPin, timeout.Token);
            if (state != ShareAccess.Locked)
                throw new InvalidOperationException("Companion could not confirm a locked console. RDP was not started. Check the desktop before retrying.");
        }
        catch (AuthenticationException)
        {
            throw new InvalidOperationException("LAN pairing verification failed. Check the host before connecting.");
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException)
        {
            throw new InvalidOperationException("No lock confirmation from Companion. Check for version 0.4.1 or later. RDP was not started.");
        }
        return true;
    }

    private async Task ShowStreamOptions(SharedSurface desktop)
    {
        var body = new StackPanel { Spacing = 5, MaxWidth = 410, Children = { Label(desktop.Statistics, 14) } };
        var current = new ConnectionDefaults(Fast: desktop.Fast, Hardware: desktop.Hardware, Sound: desktop.Sound, Gamepad: desktop.Gamepad);
        var picker = new StreamPicker(body, current, desktop);
        var remember = new CheckBox { Content = "Save as default for this connection" };
        if (desktop.Profile is { } profile && !desktop.Legacy && library.Servers.Contains(profile))
            body.Children.Add(remember);
        body.Children.Add(Label(desktop.OlderCompanion
            ? "Update Companion on the host for capture recovery."
            : "Press and release Ctrl+Alt to release input and leave full screen.", 13));
        bool wake = desktop.CanWakeDisplay;
        if (wake) body.Children.Insert(1, Label("Wake display asks Windows to turn on the physical monitor once and retries capture. Anyone at the PC may see the desktop.", 14));
        var choice = await Ask("LAN stream", body, "Apply", wake ? "Wake display" : "");
        if (ActiveSession?.Surface != desktop || ActiveSession.State.Phase != Phase.Connected) return;
        if (choice == ContentDialogResult.Secondary && wake) desktop.WakeDisplay();
        if (choice != ContentDialogResult.Primary) return;
        var settings = picker.Read(current);
        desktop.Configure(settings.Fast, settings.Hardware, settings.Sound, settings.Gamepad);
        if (remember.IsChecked == true && desktop.Profile is { } saved)
            SaveDefaults(saved, picker.Read(preferences.For(saved)));
    }

    private void FullScreenLan(Live live, SharedSurface desktop, Grid panel)
    {
        // Keep the takeover bar reachable if an agent is using another tab.
        panel.Children.Remove(live.Cell);
        live.Cell.Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Black);
        Grid.SetRowSpan(live.Cell, 3);
        Root.Children.Add(live.Cell);
        var exit = ActionButton("Exit full screen", (_, _) => desktop.Release());
        var stream = ActionButton("Stream", async (_, _) =>
        {
            desktop.Release();
            if (live == ActiveSession) await Guard(() => ShowStreamOptions(desktop));
            live.RefreshToolbar?.Invoke();
        });
        var start = ActionButton("Win", (_, _) => desktop.RemoteStart());
        start.Visibility = VisibilityFor(desktop.CanControl);
        var controls = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Padding = new Thickness(6),
            Visibility = Visibility.Collapsed, Children = { start, stream, exit } };
        foreach (var b in controls.Children.OfType<Button>()) b.AllowFocusOnInteraction = false;
        var reveal = new Button();
        reveal.Click += (_, _) => Reveal();
        IconAction(reveal, "Show controls", "\uE70D", "Show full-screen controls");
        reveal.AllowFocusOnInteraction = false;
        reveal.Width = 108;
        reveal.Height = 12;
        reveal.MinHeight = 0;
        reveal.Padding = new Thickness(0);
        ((FontIcon)reveal.Content).FontSize = 10;
        var overlay = new Border { CornerRadius = new CornerRadius(0,0,8,8), HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Top, Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(
                Root.ActualTheme == ElementTheme.Dark ? Microsoft.UI.Colors.DarkSlateGray : Microsoft.UI.Colors.WhiteSmoke),
            Child = new StackPanel { Children = { controls, reveal } } };
        void Reveal()
        {
            controls.Visibility = Visibility.Visible;
            reveal.Visibility = Visibility.Collapsed;
        }
        overlay.PointerEntered += (_, _) => Reveal();
        overlay.PointerExited += (_, _) =>
        {
            controls.Visibility = Visibility.Collapsed;
            reveal.Visibility = Visibility.Visible;
        };
        live.Cell.Children.Add(overlay);
        void Restore()
        {
            live.Cell.Children.Remove(overlay);
            Root.Children.Remove(live.Cell);
            live.Cell.Background = null;
            Grid.SetRowSpan(live.Cell, 1);
            panel.Children.Add(live.Cell);
            if (!App.BackgroundSmoke) AppWindow.SetPresenter(AppWindowPresenterKind.Default);
        }
        try
        {
            if (!App.BackgroundSmoke) AppWindow.SetPresenter(AppWindowPresenterKind.FullScreen);
            Root.UpdateLayout();
            desktop.FocusFullScreen(Restore);
        }
        catch { Restore(); throw; }
    }
}
