using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace MyRDP;

public sealed partial class MainWindow
{
    private static void IconAction(Button button, string name, string glyph, string description, bool showLabel = false)
    {
        button.Tag = name;
        button.Style = (Style)Application.Current.Resources["SubtleButtonStyle"];
        FrameworkElement icon = name == "Win" ? Label("Win", 13) : new FontIcon { Glyph = glyph, FontSize = 16 };
        button.Content = showLabel ? new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6,
            Children = { icon, Label(name, 13) } } : icon;
        AutomationProperties.SetName(button, description);
        ToolTipService.SetToolTip(button, description);
    }

    private void SessionToolbar(Live live, Grid bar, StackPanel actions, TextBlock endpoint, Button disconnect)
    {
        var collapse = ActionButton("", (_, _) =>
        {
            preferences.ToolbarCollapsed = !preferences.ToolbarCollapsed;
            foreach (var session in sessions.Values) session.RefreshToolbar?.Invoke();
            SavePreferences();
        });
        bar.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        Grid.SetColumn(collapse, 2);
        bar.Children.Add(collapse);
        var buttons = new List<(Button Action, string Name)>();
        foreach (var child in actions.Children)
        {
            if (child is StackPanel group)
            {
                group.Spacing = 2;
                foreach (var button in group.Children.OfType<Button>()) buttons.Add((button, (string)button.Content));
            }
            else if (child is Button button && button != disconnect) buttons.Add((button, (string)button.Content));
        }
        actions.Spacing = 2;
        bool wide = false;
        void Refresh()
        {
            bool collapsed = preferences.ToolbarCollapsed;
            bool compact = preferences.Appearance.Compact;
            endpoint.FontSize = 14 + textDelta;
            endpoint.Visibility = VisibilityFor(!collapsed);
            actions.Visibility = VisibilityFor(!collapsed);
            string label = collapsed ? "Expand toolbar" : "Collapse toolbar";
            IconAction(collapse, label, collapsed ? "\uE70D" : "\uE70E", label);
            collapse.Padding = new Thickness(6, 3, 6, 3);
            disconnect.Padding = new Thickness(9, 3, 9, 3);
            disconnect.FontSize = 13 + textDelta;
            wide = bar.ActualWidth >= 970;
            foreach (var (b, name) in buttons)
            {
                var lan = live.Surface as SharedSurface;
                var (glyph, description) = name switch
                {
                    "Win" => ("", "Open Start on the remote PC"),
                    "Focus desktop" => ("\uE765", "Capture keyboard and shortcuts · Press and release Ctrl+left Alt alone to return"),
                    "Release input" => ("\uE765", "Release remote input · Ctrl+Alt"),
                    "Display" => ("\uE7F4", "Display size and scaling"),
                    "Full screen" => ("\uE740", "Full screen · Ctrl+Alt to return"),
                    "Tools" => ("\uE90F", "Session tools and console"),
                    "Stream" => ("\uE713", "LAN stream settings"),
                    "Clipboard & files" => ("\uE77F", "Console clipboard and file transfers"),
                    "Sound" => lan?.Sound == true ? ("\uE767", "Mute LAN audio") : ("\uE74F", "Play LAN audio"),
                    "Gamepad" => ("\uE7FC", lan?.Gamepad == true ? "Turn off gamepad mapping" : "Map gamepad to keyboard"),
                    "Return to RDP" => ("\uE72B", "Return to RDP"),
                    "Paste" => ("\uE77F", "Paste clipboard text · Ctrl+V, Ctrl+Shift+V or Shift+Insert"),
                    "SFTP" => ("\uE8B7", "Transfer files with SFTP"),
                    _ => ("\uE946", "Connection report")
                };
                if (name == "Sound") b.Visibility = VisibilityFor(lan is { AtConsole: true, Legacy: false });
                if (name == "Paste") b.IsEnabled = live.State.Phase == Phase.Connected;
                if (name == "Tools") b.Visibility = VisibilityFor(live.State.Phase == Phase.Connected);
                if (name == "Gamepad") b.Visibility = VisibilityFor(lan is { CanControl: true });
                if (name == "Clipboard & files") b.Visibility = VisibilityFor(lan is { AtConsole: true, CanControl: true });
                if (name == "Gamepad" && lan?.Gamepad == true || name == "Sound" && lan?.Sound == true ||
                    name == "Clipboard & files" && lan?.ClipboardEnabled == true)
                    b.Foreground = AccentInk;
                else b.ClearValue(Control.ForegroundProperty);
                b.Padding = new Thickness(compact ? 6 : 8, 4, compact ? 6 : 8, 4);
                IconAction(b, name, glyph, description, wide && !compact && name is "Tools" or "Stream" or "Return to RDP" or "Paste" or "SFTP" or "Clipboard & files");
            }
        }
        live.RefreshToolbar = Refresh;
        bar.SizeChanged += (_, e) => { if (wide != (e.NewSize.Width >= 970)) Refresh(); };
        live.Indicator.RegisterPropertyChangedCallback(TextBlock.TextProperty, (_, _) =>
            ToolTipService.SetToolTip(live.Indicator, live.Indicator.Text));
        Refresh();
    }
}
