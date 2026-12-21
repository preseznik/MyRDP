using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Text;
using Windows.System;
using Microsoft.Win32;
using Microsoft.UI.Windowing;
using System.Runtime.InteropServices;

namespace MyRDP;

public sealed partial class MainWindow : Window
{
    private readonly string libraryFile = Path.Combine(App.Folder, "servers.json");
    private readonly string preferencesFile = Path.Combine(App.Folder, "workspace.json");
    private readonly WorkspacePreferences preferences;
    private readonly Vault vault = new(App.Folder);
    private Library library;
    private bool recovered, painting;
    private int lockGeneration;
    private object? SelectedRow => (Rows.SelectedItem as ListViewItem)?.Tag;
    private Server? Selected => SelectedRow is Live live ? live.Server : SelectedRow as Server;
    private nint Hwnd => WinRT.Interop.WindowNative.GetWindowHandle(this);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(nint window);
    private static Visibility VisibilityFor(bool show) => show ? Visibility.Visible : Visibility.Collapsed;

    public MainWindow()
    {
        library = Library.Load(libraryFile, out recovered);
        preferences = WorkspacePreferences.Load(preferencesFile);
        InitializeComponent();
        Root.ActualThemeChanged += (_, _) => UpdateChrome();
        ApplyAppearance(preferences.Appearance);
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "MyRDP.ico"));
        var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
        var scale = GetDpiForWindow(Hwnd) / 96d;
        var width = Math.Min((int)(1200 * scale), area.Width - 32);
        var height = Math.Min((int)(820 * scale), area.Height - 32);
        AppWindow.MoveAndResize(new(area.X + (area.Width-width)/2, area.Y + (area.Height-height)/2, width, height));
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.PreferredMinimumWidth = Math.Min(width, (int)(760 * scale));
            presenter.PreferredMinimumHeight = Math.Min(height, (int)(500 * scale));
        }
        Workspace.SizeChanged += (_, _) => ApplyPanels();
        monitor.Tick += async (_, _) => await RefreshAvailability();
        previewsTimer.Tick += async (_, _) => await RefreshPreviews();
        agentTimer.Tick += (_, _) => CheckAgentSession();
        AppWindow.Closing += (_, _) =>
        {
            updateLifetime.Cancel();
            RevokeAgent();
            ClearPreviews();
            monitor.Stop();
            probing?.Cancel();
            SystemEvents.SessionSwitch -= OnSwitch;
            SystemEvents.DisplaySettingsChanged -= OnDisplayChanged;
            foreach (var session in sessions.Values.ToArray()) session.Dispose();
            sessions.Clear();
        };
        SystemEvents.SessionSwitch += OnSwitch;
        Activated += (_, args) =>
        {
            bool active = args.WindowActivationState != WindowActivationState.Deactivated;
            if (ActiveSession?.Surface is SharedSurface shared) shared.WindowActive(active);
            else if (active && ActiveSession?.Surface is RdpSurface rdp) rdp.OwnerActivated();
        };
        SystemEvents.DisplaySettingsChanged += OnDisplayChanged;
        if (recovered) Warn("Recovered the backup server list. The next save preserves the damaged file separately.");
        Populate();
        if (!App.Smoke)
        {
            monitor.Start();
            if (preferences.CheckForUpdates) _ = CheckOnStartup();
        }
#if SMOKE_TESTS
        if (App.Smoke) Root.Loaded += SmokeTest;
#endif
        if (!App.Smoke && !recovered && preferences.StartupProfile != null) Root.Loaded += OpenStartup;
    }

    private bool CanStart(Server s) => s.Protocol switch {
        Protocol.ConsoleOnly => PairedConsole(s) != null,
        Protocol.RDP when s.PromptInWindows => false,
        Protocol.RDP or Protocol.SSH => vault.SignInFor(s) is SavedSignIn.Hello or SavedSignIn.Pin,
        _ => false
    };

    private Server? StartupTarget() => library.Servers.FirstOrDefault(s => preferences.OpensAtStartup(s) && CanStart(s));

    private async void OpenStartup(object sender, RoutedEventArgs args)
    {
        Root.Loaded -= OpenStartup;
        if (StartupTarget() is not { } target) return;
        RefreshRows(target.Id);
        await Guard(() => Connect(target, true, startup: true));
    }

    private void ToggleStartup(object sender, RoutedEventArgs args)
    {
        if (Selected is not { } s || !CanStart(s)) return;
        preferences.SetStartup(StartupCheck.IsChecked == true ? s : null);
        SavePreferences();
    }

    private async void SignInOnce(object sender, RoutedEventArgs args)
    {
        if (Selected is { } s) await Guard(() => Connect(s, false));
    }

    private async void InspectSelected(object sender, RoutedEventArgs args)
    {
        if (Selected is { Protocol: Protocol.RDP, Gateway.Length: 0 } s) await Guard(() => CheckCertificate(s));
    }

    private void OnDisplayChanged(object? sender, EventArgs args) =>
        DispatcherQueue.TryEnqueue(() =>
        {
            (ActiveSession?.Surface as RdpSurface)?.ExitFullScreen();
            (ActiveSession?.Surface as SharedSurface)?.Release();
        });

    private void OnSwitch(object sender, SessionSwitchEventArgs args)
    {
        if (args.Reason is SessionSwitchReason.SessionLock or SessionSwitchReason.SessionLogoff or
            SessionSwitchReason.ConsoleDisconnect or SessionSwitchReason.RemoteDisconnect)
        {
            Interlocked.Increment(ref lockGeneration);
            DispatcherQueue.TryEnqueue(() =>
            {
                RevokeAgent();
                ClearPreviews();
                foreach (var shared in sessions.Values.Where(l => l.Server.Protocol == Protocol.Companion).ToArray())
                    CloseSession(shared.Tab);
                foreach (var live in sessions.Values)
                {
                    live.ResetTools?.Invoke();
                    (live.Surface as RdpSurface)?.ExitFullScreen();
                    (live.Surface as RdpSurface)?.Tools?.Reset();
                }
            });
        }
    }

    private void Warn(string message)
    {
        Notice.Message = message;
        Notice.IsOpen = true;
    }

    private void Populate(Guid? selected = null)
    {
        painting = true;
        var group = SelectedGroup;
        int previous = Folders.SelectedIndex;
        Folders.Items.Clear();
        foreach (var name in new[] { "All connections", "Favorites", "Active sessions" }) Folders.Items.Add(name);
        BuildTree();
        Folders.SelectedIndex = selected == null && previous is 1 or 2 ? previous : 0;
        if (selected == null && group != null &&
            Folders.Items.OfType<ListViewItem>().FirstOrDefault(i => i.Tag is string g && g == group) is { } folder)
            Folders.SelectedItem = folder;
        if (selected != null) Search.Text = "";
        painting = false;
        RefreshRows(selected);
        probing?.Cancel();
        probing = null;
        _ = RefreshAvailability();
    }

    private void FolderChanged(object sender, SelectionChangedEventArgs args)
    {
        if (painting || Rows == null) return;
        var server = Node as Server;
        if (server != null) Search.Text = "";
        RefreshRows(server?.Id);
        if (server != null && Rows.SelectedItem != null) Rows.ScrollIntoView(Rows.SelectedItem);
    }
    private void SearchChanged(object sender, TextChangedEventArgs args) { if (!painting && Rows != null) RefreshRows(); }
    private void RowChanged(object sender, SelectionChangedEventArgs args) { if (!painting) DisplaySelection(); }

    private static TextBlock Label(string text, int size = 14) => new() { Text = text, FontSize = size + textDelta,
        VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };

    private void RefreshRows(Guid? preferred = null)
    {
        painting = true;
        var previousSession = SelectedRow as Live;
        preferred ??= Selected?.Id;
        Rows.Items.Clear();
        Heading.Text = SelectedGroup is string groupName ? GroupName(groupName) : Folders.SelectedItem as string ?? "Connections";
        IEnumerable<Server> profiles = Folders.SelectedIndex switch
        {
            1 => library.Servers.Where(s => s.Favorite),
            >= 3 => library.Servers.Where(s => s.Group == SelectedGroup),
            _ => library.Servers
        };
        var source = Folders.SelectedIndex == 2
            ? sessions.Values.Select(live => (Server: live.Server, Session: (Live?)live))
            : profiles.Select(s => (Server: s, Session: (Live?)null));
        foreach (var (s, session) in source.Where(x => x.Server.Matches(Search.Text))
            .OrderByDescending(x => x.Server.Favorite).ThenBy(x => x.Server.Name))
        {
            var row = new Grid { ColumnSpacing = 10 };
            foreach (int width in new[] { 30, 0, 64, 82, 20 })
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = width == 0 ? new(1, GridUnitType.Star) : new(width) });
            var icon = new FontIcon { Glyph = s.Protocol == Protocol.SSH ? "\uE756" : "\uE7F4", FontSize = 21,
                Foreground = AccentInk };
            row.Children.Add(icon);
            var name = Label(s.Name, 15);
            name.FontWeight = FontWeights.SemiBold;
            var address = Label(s.Address, 13);
            address.Opacity = 0.75;
            var labels = new StackPanel { Spacing = 3, Children = { name, address } };
            var group = Label(s.Group, 13);
            foreach (var child in new FrameworkElement[] { labels, Label(s.Protocol is Protocol.ConsoleOnly or Protocol.Companion ? "Console" : s.Protocol.ToString(), 13), group, Label(s.Favorite ? "★" : "") })
            {
                Grid.SetColumn(child, row.Children.Count);
                row.Children.Add(child);
            }
            row.SizeChanged += (_, _) =>
            {
                bool wide = row.ActualWidth > 420;
                group.Visibility = VisibilityFor(wide);
                row.ColumnDefinitions[3].Width = new GridLength(wide ? 82 : 0);
            };
            var item = new ListViewItem { Tag = (object?)session ?? s, Content = row, HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Padding = new Thickness(12, preferences.Appearance.Compact ? 2 : 9, 12, preferences.Appearance.Compact ? 2 : 9) };
            AutomationProperties.SetName(item, $"{s.Name}, {s.Protocol}, {s.Address}, {s.Group}");
            AddConnectionMenu(Rows, item);
            Rows.Items.Add(item);
            if (session == null ? preferred == s.Id : previousSession == session) Rows.SelectedItem = item;
        }
        if (Rows.SelectedItem == null && Rows.Items.Count > 0) Rows.SelectedIndex = 0;
        painting = false;
        DisplaySelection();
    }

    private bool consolePrimary;
    private void DisplaySelection()
    {
        if (Node is Server && Selected is { } current && indicators.TryGetValue(current.Id, out var entry))
        {
            painting = true;
            Folders.SelectedItem = entry.Item;
            painting = false;
        }
        bool active = Folders.SelectedIndex == 2;
        Empty.Visibility = VisibilityFor(Selected == null);
        EmptyTitle.Text = active ? "No active sessions" : library.Servers.Count == 0 ? "Add your first server" : "No matches";
        EmptyHint.Text = library.Servers.Count == 0 && !active ? "Save a server or connect once without saving." : "Choose another group or change your search.";
        Details.Visibility = VisibilityFor(Selected != null && !preferences.DetailsHidden);
        UpdateFooter();
        if (Selected is not { } s) return;
        DetailIcon.Glyph = s.Protocol == Protocol.SSH ? "\uE756" : "\uE7F4";
        DetailName.Text = s.Name;
        DetailStatus.Text = Availability(s).Text;
        bool direct = s.Protocol == Protocol.ConsoleOnly;
        var paired = active ? null : PairedConsole(s);
        DetailProtocol.Text = s.Protocol switch { Protocol.RDP => "Remote Desktop", Protocol.SSH => "SSH terminal",
            Protocol.ConsoleOnly => "Console only", Protocol.Companion => "Shared desktop", _ => "VNC desktop" };
        DetailText.Text = direct ? $"Companion\n{s.Address}\n\n" + (paired == null ? "Pairing required" :
            paired.ViewOnly ? "View only" : "Control enabled") + "\nRDP disabled" :
            s.Protocol == Protocol.Companion ? $"Address\n{s.Address}\n\nPaired console" :
            $"Address\n{s.Address}\n\nAccount\n{(s.User.Length > 0 ? s.User : "Ask when connecting")}" +
            (s.Gateway != "" ? $"\n\nGateway\n{s.Gateway}" : "") +
            (s.Protocol == Protocol.RDP ? $"\n\nLocal resources\n{s.Sharing}" :
             s.Protocol == Protocol.SSH ? $"\n\nAuthentication\n{(s.KeyPath.Length > 0 ? "Private key" : "Password")}" :
             $"\n\nMode\n{(s.ViewOnly ? "View only" : "Interactive")}");
        bool prompt = s.Protocol == Protocol.RDP && s.PromptInWindows;
        var saved = active || prompt || s.Protocol is not (Protocol.RDP or Protocol.SSH) ? SavedSignIn.None : vault.SignInFor(s);
        consolePrimary = !active && (direct || paired != null && LanFirst(s));
        ConnectButton.Content = active ? "Show session" : consolePrimary ? paired != null ? "Connect console" : "Pair console" :
            prompt ? "Connect with Windows prompt" : saved switch
        {
            SavedSignIn.Hello => "Connect with Windows Hello",
            SavedSignIn.Pin => "Connect with MyRDP PIN",
            _ => "Connect"
        };
        OnceButton.Visibility = VisibilityFor(saved != SavedSignIn.None);
        LanButton.Visibility = VisibilityFor(!active && s.Protocol == Protocol.RDP && s.Gateway.Length == 0);
        LanButton.Content = consolePrimary ? "Connect with RDP" : paired != null ? "Connect console" : "Pair console";
        HighlightConnection(paired != null && !consolePrimary);
        WinRmButton.Visibility = CertificateButton.Visibility = VisibilityFor(!active && s.Protocol == Protocol.RDP && s.Gateway.Length == 0);
        StartupCheck.Visibility = VisibilityFor(!active && (direct ? paired != null : saved is SavedSignIn.Hello or SavedSignIn.Pin));
        ToolTipService.SetToolTip(StartupCheck, direct ? "Open this console at startup. No RDP fallback." :
            "Choose one startup connection. Verification is still required.");
        StartupCheck.IsChecked = preferences.OpensAtStartup(s);
        CredentialButton.Content = saved == SavedSignIn.None ? "Save password" : "Manage saved password";
        EditButton.Visibility = FavoriteButton.Visibility = DeleteButton.Visibility = VisibilityFor(!active);
        CredentialButton.Visibility = VisibilityFor(!active && !prompt && s.Protocol is (Protocol.RDP or Protocol.SSH));
        BrowseButton.Visibility = VisibilityFor(!active && !prompt && s.Protocol is (Protocol.RDP or Protocol.SSH) && s.KeyPath.Length == 0);
        FavoriteButton.Content = s.Favorite ? "Remove from favorites" : "Add to favorites";
    }

    private void UpdateFooter() => Footer.Text = $"{sessions.Count} open session{(sessions.Count == 1 ? "" : "s")}     ·     " +
        (vault.Exists ? "Vault locked" : "Credentials on request") + "     ·     " + library.Servers.Count + " saved";

    private void Save(Server server, bool remove = false, bool forgetSharing = false)
    {
        var next = library.Servers.Where(s => s.Id != server.Id).ToList();
        if (!remove) next.Add(server);
        var data = new Library(1, next);
        data.Save(libraryFile, recovered);
        if (library.Servers.FirstOrDefault(s => s.Id == server.Id) is { } oldProfile &&
            (remove || oldProfile.Identity != server.Identity) && preferences.Forget(oldProfile)) SavePreferences();
        if ((remove || library.Servers.Any(old => old.Id == server.Id && old.Identity != server.Identity)) &&
            File.Exists(LanPeer.FileName(App.Folder, server))) File.Delete(LanPeer.FileName(App.Folder, server));
        if (agentTarget?.Id == server.Id && (remove || agentTarget != server)) RevokeAgent();
        if (library.Servers.Any(s => s.Id == server.Id && preferences.OpensAtStartup(s)) &&
            (remove || server.PromptInWindows || !preferences.OpensAtStartup(server)))
        {
            preferences.SetStartup(null);
            SavePreferences();
        }
        if ((remove || forgetSharing || !preferences.Approved(server)) && preferences.ApprovedShares.Remove(server.Id))
            SavePreferences();
        library = data;
        recovered = false;
        Populate(remove ? null : server.Id);
    }

    private void SavePreferences()
    {
        try { preferences.Save(preferencesFile); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Warn("Workspace settings could not be saved. Check access to the MyRDP data folder.");
        }
    }

    private async void ToggleFavorite(object sender, RoutedEventArgs args)
    {
        if (Selected is { } s) await Guard(() => { Save(s with { Favorite = !s.Favorite }); return Task.CompletedTask; });
    }

    private async void RemoveServer(object sender, RoutedEventArgs args)
    {
        if (Selected is not { } s) return;
        await Guard(async () =>
        {
            if (!await Confirm("Remove server?", $"Remove {s.Name} ({s.Address}) from the library? Open sessions stay connected.", "Remove", explicitChoice: true)) return;
            if (vault.MayContain(s)) await Secret(s, true, null);
            Save(s, true);
        });
    }

    private void DoubleClick(object sender, DoubleTappedRoutedEventArgs e)
    {
        for (var element = e.OriginalSource as DependencyObject; element != null && !ReferenceEquals(element, Rows); element = VisualTreeHelper.GetParent(element))
            if (element is ListViewItem) { ConnectSelected(sender, e); return; }
    }
    private void ServerKey(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key == VirtualKey.Enter) { args.Handled = true; ConnectSelected(sender, args); }
    }

    private async void ConnectSelected(object sender, RoutedEventArgs args)
    {
        if (Selected is not { } s) return;
        if (SelectedRow is Live live)
        {
            if (sessions.ContainsKey(live.Tab)) Tabs.SelectedItem = live.Tab;
            return;
        }
        await Guard(() => consolePrimary ? JoinDesktop(s) : Connect(s, true));
    }
}
