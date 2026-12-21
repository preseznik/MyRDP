using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Microsoft.UI.Text;
using Microsoft.UI.Input;
using Windows.System;

namespace MyRDP;

public sealed partial class PanelGrip : Grid
{
    public PanelGrip() => ProtectedCursor = InputSystemCursor.Create(InputSystemCursorShape.SizeWestEast);
}

public sealed partial class MainWindow
{
    private readonly Dictionary<Guid, (Ellipse Dot, ListViewItem Item)> indicators = [];
    private readonly Dictionary<string, bool> reachable = [];
    private readonly DispatcherTimer monitor = new() { Interval = TimeSpan.FromSeconds(30) };
    private CancellationTokenSource? probing;
    private object? Node => (Folders.SelectedItem as ListViewItem)?.Tag;
    private string? SelectedGroup => Node is Server server ? server.Group : Node as string;
    private static string GroupName(string group) => group.Length == 0 ? "Ungrouped" : group;

    private void ApplyPanels()
    {
        if (Workspace.ActualWidth <= 0) return;
        var (left, right) = preferences.Fit(Workspace.ActualWidth);
        Workspace.ColumnDefinitions[0].Width = new(left);
        Workspace.ColumnDefinitions[4].Width = new(right);
        bool hideLeft = preferences.LibraryHidden, hideRight = preferences.DetailsHidden;
        Folders.Visibility = LibraryActions.Visibility = LibraryTitle.Visibility = LeftGrip.Visibility = VisibilityFor(!hideLeft);
        DetailsTitle.Visibility = RightGrip.Visibility = VisibilityFor(!hideRight);
        Details.Visibility = VisibilityFor(!hideRight && Selected != null);
        LeftChevron.Glyph = hideLeft ? "\uE76C" : "\uE76B";
        RightChevron.Glyph = hideRight ? "\uE76B" : "\uE76C";
        string leftLabel = hideLeft ? "Show library" : "Collapse library";
        string rightLabel = hideRight ? "Show details" : "Collapse details";
        ToolTipService.SetToolTip(LeftToggle, leftLabel);
        ToolTipService.SetToolTip(RightToggle, rightLabel);
        AutomationProperties.SetName(LeftToggle, leftLabel);
        AutomationProperties.SetName(RightToggle, rightLabel);
    }

    private void TogglePanel(object sender, RoutedEventArgs args)
    {
        if (ReferenceEquals(sender, LeftToggle)) preferences.LibraryHidden = !preferences.LibraryHidden;
        else preferences.DetailsHidden = !preferences.DetailsHidden;
        ApplyPanels();
        SavePreferences();
    }

    private void Resize(bool left, double delta)
    {
        var current = preferences.Fit(Workspace.ActualWidth);
        double available = Workspace.ActualWidth - WorkspacePreferences.MinCenter - 16;
        if (left)
            preferences.LibraryWidth = Math.Clamp(current.Left + delta, WorkspacePreferences.MinLibrary,
                Math.Max(WorkspacePreferences.MinLibrary, available - current.Right));
        else
            preferences.DetailsWidth = Math.Clamp(current.Right - delta, WorkspacePreferences.MinDetails,
                Math.Max(WorkspacePreferences.MinDetails, available - current.Left));
        ApplyPanels();
    }

    private void ResizePanel(object sender, DragDeltaEventArgs args) => Resize(ReferenceEquals(sender, LeftGrip), args.HorizontalChange);
    private void PanelResized(object sender, DragCompletedEventArgs args) => SavePreferences();
    private void ResizeKey(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key is not (VirtualKey.Left or VirtualKey.Right)) return;
        Resize(ReferenceEquals(sender, LeftGrip), args.Key == VirtualKey.Left ? -12 : 12);
        SavePreferences();
        args.Handled = true;
    }

    private void BuildTree()
    {
        indicators.Clear();
        foreach (var group in library.Servers.GroupBy(s => s.Group).OrderBy(g => GroupName(g.Key)))
        {
            bool open = !preferences.ClosedGroups.Contains(group.Key);
            var title = new TextBlock { Text = GroupName(group.Key), FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
            var arrow = new FontIcon { Glyph = open ? "\uE70D" : "\uE76C", FontSize = 11 };
            var toggle = new Button { Content = arrow, Height = 30, Width = 28, Padding = new Thickness(0),
                Style = (Style)Application.Current.Resources["SubtleButtonStyle"] };
            var count = Label(group.Count().ToString(), 12);
            count.Opacity = .7;
            var header = new Grid { ColumnSpacing = 5, Children = { toggle, title, count } };
            header.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            header.ColumnDefinitions.Add(new());
            header.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            Grid.SetColumn(title, 1);
            Grid.SetColumn(count, 2);
            var parent = new ListViewItem { Tag = group.Key, Content = header };
            AutomationProperties.SetName(parent, GroupName(group.Key));
            Folders.Items.Add(parent);
            var children = new List<ListViewItem>();
            foreach (var server in group.OrderBy(s => s.Name))
            {
                var dot = new Ellipse { Width = 10, Height = 10, VerticalAlignment = VerticalAlignment.Center };
                var name = new TextBlock { Text = server.Name, TextTrimming = TextTrimming.CharacterEllipsis,
                    VerticalAlignment = VerticalAlignment.Center };
                var row = new Grid { Padding = new Thickness(25,0,0,0), ColumnSpacing = 10, Children = { dot, name } };
                row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new());
                Grid.SetColumn(name, 1);
                var item = new ListViewItem { Content = row, Tag = server, Visibility = VisibilityFor(open) };
                AddConnectionMenu(Folders, item);
                Folders.Items.Add(item);
                children.Add(item);
                indicators[server.Id] = (dot, item);
            }
            void SetExpanded(bool expanded)
            {
                open = expanded;
                if (open) preferences.ClosedGroups.Remove(group.Key);
                else preferences.ClosedGroups.Add(group.Key);
                if (!open && Folders.SelectedItem is ListViewItem child && children.Contains(child))
                    Folders.SelectedItem = parent;
                foreach (var item in children) item.Visibility = VisibilityFor(open);
                arrow.Glyph = open ? "\uE70D" : "\uE76C";
                AutomationProperties.SetName(toggle, (open ? "Collapse " : "Expand ") + GroupName(group.Key));
                SavePreferences();
            }
            AutomationProperties.SetName(toggle, (open ? "Collapse " : "Expand ") + GroupName(group.Key));
            toggle.Click += (_, _) => SetExpanded(!open);
            parent.KeyDown += (_, e) =>
            {
                if (e.Key is VirtualKey.Left or VirtualKey.Right or VirtualKey.Enter)
                {
                    SetExpanded(e.Key == VirtualKey.Right || e.Key == VirtualKey.Enter && !open);
                    e.Handled = true;
                }
            };
        }
        PaintStatus();
    }

    private void AddConnectionMenu(ListView list, ListViewItem item)
    {
        var menu = new MenuFlyout();
        item.ContextFlyout = menu;
        menu.Opening += (_, _) =>
        {
            list.SelectedItem = item;
            if (list == Folders && !ReferenceEquals(SelectedRow, item.Tag))
            {
                Search.Text = "";
                RefreshRows(((Server)item.Tag).Id);
            }
        };
        // Use the same labels, visibility and handlers as Details. Never act on a different row.
        void Command(Button button, RoutedEventHandler handler)
        {
            var command = new MenuFlyoutItem();
            menu.Opening += (_, _) =>
            {
                command.Text = button.Content.ToString();
                command.Visibility = button.Visibility;
                if (command.Text == "Connect console")
                {
                    command.Icon = new FontIcon { Glyph = "\uE7F4", Foreground = AccentInk };
                    command.Foreground = AccentInk;
                }
                else { command.Icon = null; command.ClearValue(Control.ForegroundProperty); }
            };
            command.Click += (sender, args) =>
            {
                if (ReferenceEquals(SelectedRow, item.Tag)) handler(sender, args);
            };
            menu.Items.Add(command);
        }
        Command(ConnectButton, ConnectSelected);
        if (item.Tag is Live live)
        {
            var close = new MenuFlyoutItem();
            menu.Opening += (_, _) => close.Text = live.State.Phase == Phase.Connected ? "Disconnect" : "Close tab";
            close.Click += (_, _) => CloseSession(live.Tab);
            menu.Items.Add(close);
            return;
        }
        Command(OnceButton, SignInOnce);
        if (item.Tag is Server { Protocol: Protocol.RDP or Protocol.SSH } target)
        {
            var access = new MenuFlyoutItem { Text = "Agent access" };
            access.Click += async (_, _) =>
            {
                if (ReferenceEquals(SelectedRow, target)) await Guard(() => AgentAccess(target));
            };
            menu.Items.Add(access);
        }
        if (item.Tag is Server { Protocol: Protocol.RDP, Gateway.Length: 0 } server)
        {
            Command(LanButton, JoinSharedDesktop);
            Command(WinRmButton, WinRmSelected);
            var console = new MenuFlyoutItem { Text = "View existing desktop" };
            console.Click += async (_, _) =>
            {
                if (ReferenceEquals(SelectedRow, server)) await Guard(() => ViewExistingDesktop(server));
            };
            menu.Items.Add(console);
        }
        menu.Items.Add(new MenuFlyoutSeparator());
        Command(EditButton, EditServer);
        Command(CredentialButton, Credential);
        Command(BrowseButton, BrowseForConnection);
        Command(CertificateButton, InspectSelected);
        Command(FavoriteButton, ToggleFavorite);
        menu.Items.Add(new MenuFlyoutSeparator());
        Command(DeleteButton, RemoveServer);
    }

    private void TreeKey(object sender, KeyRoutedEventArgs e)
    {
        if (Node is Server server && e.Key == VirtualKey.Enter && server.Id == Selected?.Id)
        {
            e.Handled = true;
            ConnectSelected(sender, e);
        }
    }

    private void TreeDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        for (var element = e.OriginalSource as DependencyObject; element != null && !ReferenceEquals(element, Folders); element = VisualTreeHelper.GetParent(element))
        {
            if (element is ListViewItem { Tag: Server s } && Selected?.Id == s.Id) { ConnectSelected(sender, e); return; }
        }
    }

    private (string Text, Windows.UI.Color Color) Availability(Server s)
    {
        if (sessions.Values.Any(x => x.State.Phase == Phase.Connected && (x.Server.Identity == s.Identity ||
            s.Protocol == Protocol.ConsoleOnly && x.Server.Id == s.Id && x.Server.Protocol == Protocol.Companion)))
            return ("Connected", Windows.UI.Color.FromArgb(255, 25, 181, 104));
        if (s.Gateway != "") return ("Via gateway · status unknown", Microsoft.UI.Colors.Gray);
        if (!reachable.TryGetValue(s.Address, out bool online)) return ("Checking…", Microsoft.UI.Colors.Gray);
        return online ? ("Online", Windows.UI.Color.FromArgb(255, 25, 181, 104))
            : ("Offline or port unreachable", Windows.UI.Color.FromArgb(255, 231, 74, 80));
    }

    private void PaintStatus()
    {
        foreach (var (dot, item) in indicators.Values)
        {
            var s = (Server)item.Tag;
            var state = Availability(s);
            dot.Fill = new SolidColorBrush(state.Color);
            var text = $"{s.Name} · {s.Protocol} · {s.Address} · {state.Text}";
            AutomationProperties.SetName(item, text);
            ToolTipService.SetToolTip(item, text);
        }
        if (Selected is { } selected) DetailStatus.Text = Availability(selected).Text;
    }

    private async Task RefreshAvailability()
    {
        if (App.Smoke || probing != null) return;
        using var request = new CancellationTokenSource();
        probing = request;
        var direct = library.Servers.Where(s => s.Gateway.Length == 0).DistinctBy(s => s.Address).ToArray();
        try
        {
            var results = new System.Collections.Concurrent.ConcurrentDictionary<string,bool>();
            await Parallel.ForEachAsync(direct, new ParallelOptions { CancellationToken = request.Token, MaxDegreeOfParallelism = 6 },
                async (s, token) => results[s.Address] = await PortStatus.Reachable(s, token));
            if (request.IsCancellationRequested) return;
            reachable.Clear();
            foreach (var pair in results) reachable.Add(pair.Key, pair.Value);
            PaintStatus();
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        finally { if (probing == request) probing = null; }
    }
}
