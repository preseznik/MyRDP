using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Security.Credentials.UI;
using Windows.Storage.Pickers;

namespace MyRDP;

public sealed partial class MainWindow
{
    private ContentDialog? currentDialog;
    private bool dialogOpen => currentDialog != null;
    private async Task<ContentDialogResult> Ask(string title, object content, string primary, string secondary = "", string cancel = "Cancel",
        Func<string?>? validate = null, ContentDialogButton? defaultButton = null, bool wide = false)
    {
        if (dialogOpen) return ContentDialogResult.None;
        ActiveSession?.Surface?.Show(false);
        try
        {
            var message = Label("");
            message.Visibility = Visibility.Collapsed;
            var panel = new StackPanel { Spacing = 10, Padding = new Thickness(0,0,10,0),
                Children = { content is UIElement element ? element : Label(content.ToString()!), message } };
            var dialog = new ContentDialog { XamlRoot = Root.XamlRoot, RequestedTheme = Root.RequestedTheme, Title = title, Content = new ScrollViewer { Content = panel,
                MaxHeight = Math.Max(140, Root.ActualHeight - 230) }, PrimaryButtonText = primary, SecondaryButtonText = secondary,
                CloseButtonText = cancel, DefaultButton = defaultButton ?? (primary.Length != 0 ? ContentDialogButton.Primary :
                    cancel.Length != 0 ? ContentDialogButton.Close : ContentDialogButton.None) };
            if (wide) dialog.Resources["ContentDialogMaxWidth"] = 840d;
            dialog.PrimaryButtonClick += (_, e) =>
            {
                if (validate?.Invoke() is string error)
                {
                    message.Text = error;
                    message.Visibility = Visibility.Visible;
                    message.StartBringIntoView();
                    e.Cancel = true;
                }
            };
            currentDialog = dialog;
            var result = await dialog.ShowAsync();
            panel.Children.Clear(); // The editor can return from browsing without losing form values.
            return result;
        }
        finally { currentDialog = null; ActiveSession?.Surface?.Show(true); }
    }

    private async Task<bool> Confirm(string title, string message, string action, bool explicitChoice = false) =>
        await Ask(title, message, action, defaultButton: explicitChoice ? ContentDialogButton.Close : ContentDialogButton.Primary)
            == ContentDialogResult.Primary;

    private async Task Guard(Func<Task> action)
    {
        try { await action(); }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            string reason = ex is FormatException or InvalidDataException or InvalidOperationException or UnauthorizedAccessException
                ? ex.Message : "Could not complete the operation. Check the file, permissions and connection settings.";
            await Ask("MyRDP", reason, "", cancel: "Close");
        }
    }

    private async Task<string> Pick(string filter)
    {
        var picker = new FileOpenPicker();
        WinRT.Interop.InitializeWithWindow.Initialize(picker, Hwnd);
        picker.FileTypeFilter.Add(filter);
        return (await picker.PickSingleFileAsync())?.Path ?? throw new OperationCanceledException();
    }

    private async void Import(object sender, RoutedEventArgs args) => await Guard(async () =>
    {
        var import = RdpImport.Read(await Pick(".rdp"));
        if (await Confirm("Review RDP import", import.Preview, "Review settings")) await Editor(import.Server, false);
    });

    private async void AddServer(object sender, RoutedEventArgs args) => await Guard(() => Editor(null, false));
    private async void EditServer(object sender, RoutedEventArgs args) => await Guard(() => Editor(Selected, false));
    private async void Quick(object sender, RoutedEventArgs args) => await Guard(() => Editor(null, true));

    // Used only when saving a new secret. A sign-in or vault unlock stays single-entry.
    private sealed class PasswordFields
    {
        public PasswordBox First { get; } = new() { Header = "Password", PasswordRevealMode = PasswordRevealMode.Hidden };
        public PasswordBox Repeat { get; } = new() { Header = "Confirm password", PasswordRevealMode = PasswordRevealMode.Hidden };

        public void SetKey(bool key)
        {
            First.Header = key ? "Private key passphrase" : "Password";
            Repeat.Header = key ? "Confirm passphrase" : "Confirm password";
        }

        public string? Check(bool optional = false)
        {
            if (First.Password != Repeat.Password) return "The two entries don’t match. Enter the same value twice.";
            return !optional && First.Password.Length == 0 ? "Enter the password or passphrase twice." : null;
        }

        public string Take()
        {
            var value = First.Password;
            Clear();
            return value;
        }

        public void Clear() => First.Password = Repeat.Password = "";
    }

    private async Task Editor(Server? original, bool quick, bool savingPassword = false, bool consoleOnly = false,
        VaultChoice? selectedCredential = null)
    {
        var source = original ?? preferences.LastResources.NewServer();
        var name = new TextBox { Header = "Display name", Text = source.Name, PlaceholderText = "Defaults to address", Visibility = VisibilityFor(!quick) };
        var protocol = new ComboBox { Header = "Protocol", ItemsSource = quick ? new[] { "RDP", "SSH", "VNC" } :
            new[] { "RDP", "SSH", "VNC", "Console only" }, SelectedIndex = source.Protocol == Protocol.ConsoleOnly ? 3 : (int)source.Protocol,
            HorizontalAlignment = HorizontalAlignment.Stretch };
        var host = new TextBox { Header = "Server", PlaceholderText = "server.example.com or [IPv6]:port", Text = source.Host };
        var port = new TextBox { Header = "Port", Text = source.Port.ToString() };
        var addressFields = new Grid { ColumnSpacing = 12, Children = { host, port } };
        addressFields.ColumnDefinitions.Add(new());
        addressFields.ColumnDefinitions.Add(new() { Width = new GridLength(84) });
        Grid.SetColumn(port, 1);
        var user = new TextBox { Header = "Username", Text = source.User };
        var windowsPrompt = new CheckBox { Content = "Always prompt in Windows", IsChecked = source.PromptInWindows };
        var promptHint = Label("For PCs that reject saved credentials. Enter the password in Windows Security each time. This skips the vault and turns off startup sign-in.", 13);
        var stored = !quick && vault.MayContain(source);
        var remember = new CheckBox { Content = stored ? "Replace saved password" : "Save password securely",
            IsChecked = savingPassword };
        var password = new PasswordFields();
        var hint = Label("Connect using Windows Hello or your existing MyRDP PIN.", 13);
        bool browsing = false;
        var browseVault = ActionButton("Browse vault", (_, _) =>
        {
            browsing = true;
            currentDialog?.Hide();
        });
        var selectedLabel = Label("", 13);
        var clearChoice = new Button { Content = "Undo selection" };
        var vaultButtons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { browseVault, clearChoice } };
        var signIn = new StackPanel { Spacing = 5, Children = { vaultButtons, selectedLabel, remember, password.First, password.Repeat, hint } };
        string manualUser = user.Text;
        clearChoice.Click += (_, _) => SetChoice(null);
        void SetChoice(VaultChoice? choice)
        {
            if (!user.IsReadOnly) manualUser = user.Text;
            selectedCredential = choice;
            user.Text = choice?.User ?? manualUser;
            user.IsReadOnly = choice != null;
            selectedLabel.Text = choice == null ? "" : $"Use “{choice.Name}” when you save. Password changes will be shared.";
            selectedLabel.Visibility = clearChoice.Visibility = VisibilityFor(choice != null);
            remember.Visibility = hint.Visibility = VisibilityFor(choice == null);
            if (choice != null) remember.IsChecked = false;
            ShowPassword();
        }
        void ShowPassword()
        {
            password.First.Visibility = password.Repeat.Visibility = VisibilityFor(remember.IsChecked == true);
            if (remember.IsChecked != true) password.Clear();
        }
        remember.Click += (_, _) => ShowPassword();
        SetChoice(selectedCredential);
        const string createGroup = "Create new group…";
        var groups = library.Servers.Select(s => s.Group).Append(source.Group).Where(g => g.Length != 0)
            .Distinct().Order(StringComparer.CurrentCultureIgnoreCase).ToArray();
        var group = new ComboBox { Header = "Group", HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemsSource = new[] { "Ungrouped", createGroup }.Concat(groups).ToArray(),
            SelectedIndex = source.Group.Length == 0 ? 0 : Array.IndexOf(groups, source.Group) + 2 };
        var newGroup = new TextBox { Header = "New group name", Visibility = Visibility.Collapsed };
        bool CreatingGroup() => group.SelectedIndex == 1;
        group.SelectionChanged += (_, _) =>
        {
            newGroup.Visibility = VisibilityFor(CreatingGroup());
            if (CreatingGroup()) newGroup.Focus(FocusState.Programmatic);
        };
        var groupFields = new StackPanel { Spacing = 6, Visibility = VisibilityFor(!quick), Children = { group, newGroup } };
        var gateway = new TextBox { Header = "RD Gateway (optional)", Text = source.Gateway, PlaceholderText = "Separate sign-in" };
        var clipboard = new CheckBox { Content = "Clipboard", IsChecked = source.Clipboard };
        var drives = new CheckBox { Content = "Local drives", IsChecked = source.Drives };
        var printers = new CheckBox { Content = "Printers", IsChecked = source.Printers };
        var microphone = new CheckBox { Content = "Microphone", IsChecked = source.Microphone };
        var askAgain = new CheckBox { Content = "Ask before sharing again", Visibility = VisibilityFor(preferences.Approved(source)) };
        var resources = new Grid { ColumnSpacing = 8, Children = { clipboard, drives, printers, microphone } };
        resources.ColumnDefinitions.Add(new());
        resources.ColumnDefinitions.Add(new());
        resources.RowDefinitions.Add(new() { Height = GridLength.Auto });
        resources.RowDefinitions.Add(new() { Height = GridLength.Auto });
        Grid.SetColumn(drives, 1);
        Grid.SetRow(printers, 1);
        Grid.SetRow(microphone, 1);
        Grid.SetColumn(microphone, 1);
        var resourceTitle = Label("Local resources");
        resourceTitle.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
        var rdp = new StackPanel { Spacing = 6, Children = { resourceTitle, resources, askAgain, gateway } };
        var defaults = preferences.For(source);
        var display = new ComboBox { Header = "RDP display", ItemsSource = DisplayChoices,
            SelectedIndex = (int)defaults.Display, HorizontalAlignment = HorizontalAlignment.Stretch };
        var peer = PairedConsole(source);
        var preferLan = new CheckBox { Content = "Connect console by default", IsChecked = LanFirst(source) };
        var lan = new StackPanel { Spacing = 4, Children = { preferLan } };
        var stream = new StreamPicker(lan, defaults);
        void GatewayChanged() => lan.Visibility = VisibilityFor(string.IsNullOrWhiteSpace(gateway.Text));
        gateway.TextChanged += (_, _) => GatewayChanged();
        GatewayChanged();
        var defaultsPanel = new Expander {
            Header = "Display and LAN defaults", HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Content = new StackPanel { Spacing = 8, Children = { display, lan } }
        };
        var winRm = new WinRmPanel(source, peer);
        var manualHint = Label("Open Companion → Pair console → Create code on the host. Paste the code here and save.", 13);
        var pairCode = new PasswordBox { Header = "One-time pairing code", MaxLength = 100 };
        var consoleHint = Label("", 13);
        var console = new StackPanel { Spacing = 8, Children = {
            Label("Connect to the unlocked physical console. This profile never starts RDP."),
            winRm.Method, winRm.Fields, manualHint, pairCode, consoleHint,
            Label("If the host has a virtual display enabled for control, connecting can change its primary display.", 13)
        } };
        string PairingLabel() => peer == null ? "" : peer.Address + (peer.ViewOnly ? " · View only" : " · Control");
        void PairingFields()
        {
            winRm.Fields.Visibility = VisibilityFor(winRm.Method.SelectedIndex == 0);
            manualHint.Visibility = pairCode.Visibility = VisibilityFor(winRm.Method.SelectedIndex == 1);
            consoleHint.Visibility = VisibilityFor(winRm.Method.SelectedIndex != 0);
            pairCode.Password = "";
            winRm.Clear();
            consoleHint.Text = PairingLabel();
        }
        winRm.Method.SelectionChanged += (_, _) => PairingFields();
        PairingFields();
        pairCode.PasswordChanged += (_, _) =>
        {
            try { consoleHint.Text = ConsolePairing.Parse(pairCode.Password).Address.ToString(); }
            catch (FormatException) { consoleHint.Text = pairCode.Password.Length == 0 ? PairingLabel() : "Check the pairing code."; }
        };
        var key = new TextBox { Header = "Private key file (optional)", Text = source.KeyPath };
        var browse = new Button { Content = "Choose key file" };
        browse.Click += async (_, _) => { try { key.Text = await Pick("*"); } catch (Exception) { key.PlaceholderText = "No file selected"; } };
        var font = new ComboBox { Header = "Terminal text size", ItemsSource = new[] { "12", "15 (default)", "18", "21" },
            SelectedIndex = (defaults.TerminalSize - 12) / 3, Visibility = VisibilityFor(!quick) };
        var ssh = new StackPanel { Spacing = 5, Children = { key, browse, font } };
        var view = new CheckBox { Content = "View only in TigerVNC", IsChecked = source.ViewOnly };
        var account = new StackPanel { Spacing = 8, Children = { name, protocol, addressFields, user, windowsPrompt, promptHint, signIn, console } };
        var options = new StackPanel { Spacing = 14, Children = { groupFields, rdp, defaultsPanel, ssh, view } };
        var panel = new Grid { ColumnSpacing = 28, Children = { account, options } };
        panel.ColumnDefinitions.Add(new());
        panel.ColumnDefinitions.Add(new());
        Grid.SetColumn(options, 1);
        if (!quick && defaults != new ConnectionDefaults())
            options.Children.Add(Label("Changing the connection address, account or sign-in method resets its display and terminal preferences.", 13));
        Protocol Mode() => protocol.SelectedIndex == 3 ? Protocol.ConsoleOnly : (Protocol)protocol.SelectedIndex;
        bool Prompt() => !quick && Mode() == Protocol.RDP && windowsPrompt.IsChecked == true;
        ConsolePairing? code = null;
        WinRmSetup? setup = null;
        void Fields()
        {
            bool direct = Mode() == Protocol.ConsoleOnly;
            console.Visibility = VisibilityFor(direct);
            addressFields.Visibility = VisibilityFor(!direct);
            defaultsPanel.Visibility = VisibilityFor(!quick && (direct || Mode() == Protocol.RDP));
            defaultsPanel.Header = direct ? "Stream defaults" : "Display and LAN defaults";
            display.Visibility = VisibilityFor(!direct);
            preferLan.Visibility = VisibilityFor(!direct && peer != null);
            lan.Visibility = VisibilityFor(direct || string.IsNullOrWhiteSpace(gateway.Text));
            rdp.Visibility = VisibilityFor(Mode() == Protocol.RDP);
            ssh.Visibility = VisibilityFor(Mode() == Protocol.SSH);
            view.Visibility = VisibilityFor(Mode() == Protocol.VNC);
            user.Visibility = VisibilityFor(Mode() is Protocol.RDP or Protocol.SSH);
            windowsPrompt.Visibility = VisibilityFor(!quick && Mode() == Protocol.RDP);
            promptHint.Visibility = VisibilityFor(Prompt());
            signIn.Visibility = VisibilityFor(!quick && !Prompt() && Mode() is (Protocol.RDP or Protocol.SSH));
            bool useKey = Mode() == Protocol.SSH && !string.IsNullOrWhiteSpace(key.Text);
            vaultButtons.Visibility = VisibilityFor(!useKey);
            password.SetKey(useKey);
        }
        windowsPrompt.Checked += (_, _) =>
        {
            remember.IsChecked = false;
            SetChoice(null);
            Fields();
        };
        windowsPrompt.Unchecked += (_, _) => Fields();
        protocol.SelectionChanged += (_, _) =>
        {
            SetChoice(null);
            password.Clear();
            winRm.Clear();
            pairCode.Password = "";
            port.Text = Server.DefaultPort(Mode()).ToString();
            Fields();
        };
        if (consoleOnly) protocol.SelectedIndex = 3;
        Fields();
        key.TextChanged += (_, _) =>
        {
            SetChoice(null);
            password.Clear();
            Fields();
        };
        bool SaveSecret() => !quick && !Prompt() && Mode() is (Protocol.RDP or Protocol.SSH) && remember.IsChecked == true;
        Server? edited = null;
        string? Check()
        {
            try
            {
                code = null;
                setup = null;
                string groupName = group.SelectedIndex <= 0 ? "" : CreatingGroup() ? newGroup.Text.Trim() : (string)group.SelectedItem;
                if (CreatingGroup())
                {
                    if (groupName.Length == 0 || groupName.Equals("Ungrouped", StringComparison.OrdinalIgnoreCase) || groupName == createGroup)
                        return "Enter a new group name or choose Ungrouped.";
                    groupName = groups.FirstOrDefault(g => g.Equals(groupName, StringComparison.OrdinalIgnoreCase)) ?? groupName;
                }
                bool direct = Mode() == Protocol.ConsoleOnly;
                if (direct)
                {
                    if (sessions.Values.Any(l => l.Server.Id == source.Id) &&
                        (source.Protocol != Protocol.ConsoleOnly || winRm.Method.SelectedIndex != 2))
                        return "Close this connection’s open tabs before changing its protocol or pairing.";
                    if (winRm.Method.SelectedIndex == 0) setup = winRm.Validate();
                    else if (winRm.Method.SelectedIndex == 1 || peer == null) code = ConsolePairing.Parse(pairCode.Password);
                }
                if (!int.TryParse(port.Text, out int number)) return "Enter a valid port.";
                var address = Server.Parse(direct ? setup?.Host ?? code?.Address.ToString() ?? peer!.Address : host.Text, direct ? ShareTrust.Port : number);
                bool desktop = Mode() == Protocol.RDP;
                edited = source with { Host = address.Host, Port = address.Port, Name = string.IsNullOrWhiteSpace(name.Text) ? address.Host : name.Text.Trim(),
                    Protocol = Mode(), User = Mode() is Protocol.RDP or Protocol.SSH ? user.Text.Trim() : "", Group = groupName,
                    PromptInWindows = Prompt(),
                    Gateway = desktop ? gateway.Text.Trim().ToLowerInvariant() : "", KeyPath = Mode() == Protocol.SSH ? key.Text.Trim() : "",
                    Clipboard = desktop && clipboard.IsChecked == true, Drives = desktop && drives.IsChecked == true,
                    Printers = desktop && printers.IsChecked == true, Microphone = desktop && microphone.IsChecked == true, ViewOnly = view.IsChecked == true };
                if (setup == null) edited.Validate();
                if (SaveSecret() && edited.User.Length == 0) return "Enter the username for this saved password.";
                return SaveSecret() ? password.Check() : null;
            }
            catch (Exception e) when (e is FormatException or InvalidDataException) { return e.Message; }
        }
        int generation = lockGeneration;
        try
        {
            while (true)
            {
                browsing = false;
                var result = await Ask(quick ? "Quick connect" : library.Servers.Contains(source) ? "Edit connection" : "Add server",
                    panel, quick ? "Connect once" : "Save", validate: Check, wide: true);
                if (generation != lockGeneration) return;
                if (!browsing)
                {
                    if (result != ContentDialogResult.Primary) return;
                    break;
                }
                await Guard(async () =>
                {
                    if (await BrowseCredentials(source) is { } choice) SetChoice(choice);
                });
                if (generation != lockGeneration) return;
            }
            if (quick) { await Connect(edited!, false, quickConnect: true); return; }
            if (setup != null)
            {
                if (generation != lockGeneration) return;
                // DNS may fail before we can persist a valid console address.
                // Do not let the previous RDP startup survive that failure.
                if (source.Protocol == Protocol.RDP && preferences.OpensAtStartup(source))
                {
                    preferences.SetStartup(null);
                    SavePreferences();
                    StartupCheck.IsChecked = false;
                }
                if (App.Smoke && !System.Net.IPAddress.TryParse(setup.Host, out _)) throw new InvalidOperationException("Missing WinRM fixture.");
                edited = edited! with { Host = await setup.Resolve() };
                edited.Validate();
                if (generation != lockGeneration || original != null && !library.Servers.Contains(source)) return;
            }
            if (selectedCredential != null && !Prompt())
            {
                var chosen = selectedCredential;
                await Verified($"Use {chosen.Name} for {Account(edited!)}", (hello, pin) =>
                {
                    vault.Assign(edited!, source, chosen, hello, pin);
                    return true;
                });
            }
            else if (SaveSecret())
            {
                if (generation != lockGeneration) throw new OperationCanceledException();
                await SavePassword(edited!, password.Take(), source);
            }
            else if (library.Servers.Contains(source) && source.Identity != edited!.Identity && vault.MayContain(source))
            {
                if (!await Confirm("Connection changed", "Changing this target or account removes its saved sign-in. Shared credentials stay in the vault. Unlock to continue.", "Continue")) return;
                await Secret(source, true, null);
            }
            if (generation != lockGeneration) return;
            // Converting an existing RDP entry must disable its old startup action
            // even if the host becomes unreachable during pairing.
            bool converting = edited!.Protocol == Protocol.ConsoleOnly && source.Protocol == Protocol.RDP && library.Servers.Contains(source);
            if (converting)
            {
                Save(edited, forgetSharing: true);
                if (setup != null && peer?.Address == edited.Host)
                    (peer with { Profile = edited.Identity }).Save(App.Folder, edited);
            }
            if (code != null || setup != null)
            {
                peer = setup == null ? await RedeemCode(edited, code!) : await SetupConsole(winRm, setup, edited, peer?.HostPin);
                if (generation != lockGeneration || (converting ? !library.Servers.Contains(edited) :
                    original != null && !library.Servers.Contains(source))) return;
            }
            if (!converting) Save(edited, forgetSharing: askAgain.IsChecked == true);
            if (edited.Protocol == Protocol.RDP && original?.Sharing != edited.Sharing)
                RememberResources(edited);
            if (edited.Protocol == Protocol.ConsoleOnly)
            {
                SaveDefaults(edited, stream.Read(new()));
                if (peer != null && (code != null || setup != null || source.Identity != edited.Identity))
                    (peer with { Profile = edited.Identity }).Save(App.Folder, edited);
                DisplaySelection();
            }
            else if (source.Identity == edited.Identity || string.IsNullOrEmpty(source.Host) || defaults == new ConnectionDefaults())
            {
                if (edited.Protocol == Protocol.RDP)
                    SaveDefaults(edited, stream.Read(new()) with { Display = (DesktopMode)display.SelectedIndex,
                        PreferLan = source.Identity == edited.Identity && preferLan.IsChecked == true });
                else if (edited.Protocol == Protocol.SSH)
                    SaveDefaults(edited, new(TerminalSize: 12 + 3 * font.SelectedIndex));
            }
        }
        finally { password.Clear(); pairCode.Password = ""; winRm.Clear(); }
    }

    private void RememberResources(Server server)
    {
        var resources = new RdpResources(server.Clipboard, server.Drives, server.Printers, server.Microphone);
        if (preferences.LastResources == resources) return;
        preferences.LastResources = resources;
        SavePreferences();
    }

    private async Task<bool> ConfirmSharing(Server server, bool setupTools = false)
    {
        if (setupTools)
            return await Confirm("Set up MyRDP Companion?",
                $"Reconnect to {server.Address} and share a temporary drive containing only the installer until you disconnect?\n\n" +
                "Open the installer once under This PC on the remote desktop. It installs and starts the companion in your local AppData there.\n\n" +
                $"Other sharing for this session · {server.Sharing}\nSaved settings stay unchanged.", "Reconnect");
        if (server.Sharing == "None") return true;
        bool saved = library.Servers.Any(s => s.Identity == server.Identity && s.Sharing == server.Sharing);
        if (saved && preferences.Approved(server)) return true;

        var remember = new CheckBox { Content = "Don’t ask again for this PC", Visibility = VisibilityFor(saved) };
        var content = new StackPanel { Spacing = 12, Children = {
            Label($"Share {server.Sharing} with {server.Address} for this session?"), remember
        } };
        if (await Ask("Share local resources?", content, "Connect") != ContentDialogResult.Primary) return false;
        if (saved && remember.IsChecked == true)
        {
            preferences.Approve(server);
            SavePreferences();
        }
        return true;
    }

    private async Task VerifyHello(string reason)
    {
        if (await UserConsentVerifier.CheckAvailabilityAsync() != UserConsentVerifierAvailability.Available)
            throw new InvalidOperationException("Windows Hello is unavailable. Use Sign in once or restore Windows Hello in Windows Settings.");
        var result = await UserConsentVerifierInterop.RequestVerificationForWindowAsync(Hwnd, reason);
        if (result == UserConsentVerificationResult.Canceled) throw new OperationCanceledException();
        if (result != UserConsentVerificationResult.Verified)
            throw new InvalidOperationException("Windows Hello could not verify you. Try again or use Sign in once.");
    }

    private static string Account(Server server) => server.User.Length == 0 ? server.Address : $"{server.User} on {server.Address}";

    private Task<string?> Secret(Server server, bool write = false, string? value = null, Server? previous = null)
    {
        string action = !write ? "Connect to" : value == null ? "Forget the password for" : "Save the password for";
        return Verified($"{action} {Account(server)}", (hello, pin) => vault.Access(server, hello, pin, write, value, previous));
    }

    private async Task<T> Verified<T>(string reason, Func<bool, string?, T> operation)
    {
        int generation = lockGeneration;
        bool usePin = vault.UsesPin;
        string? pin = null;
        if (usePin)
        {
            var input = new PasswordBox { Header = "MyRDP PIN", MaxLength = 32 };
            try
            {
                if (await Ask(reason, input, "Unlock") != ContentDialogResult.Primary)
                    throw new OperationCanceledException();
                pin = input.Password;
            }
            finally { input.Password = ""; }
        }
        else await VerifyHello(reason);
        if (generation != lockGeneration) throw new OperationCanceledException();
        var result = await Task.Run(() => operation(!usePin, pin));
        if (generation != lockGeneration) throw new OperationCanceledException();
        return result;
    }

    private async Task SavePassword(Server server, string password, Server? previous = null)
    {
        if (vault.Exists) await Secret(server, true, password, previous);
        else await CreateVault(server, password);
    }

    private const string HelloProtection = "Windows encrypts passwords for your account. MyRDP asks for Windows Hello when you use them. Other apps running as you may be able to decrypt them without Hello.";

    private async Task CreateVault(Server? server = null, string? password = null, VaultChoice? initial = null)
    {
        int generation = lockGeneration;
        var availability = await UserConsentVerifier.CheckAvailabilityAsync();
        bool hello = availability == UserConsentVerifierAvailability.Available;
        if (hello)
        {
            var choice = await Ask("Protect saved passwords", HelloProtection + "\n\nA separate MyRDP PIN adds a secret to the encryption and is required each time.",
                "Use Windows Hello", "Use a PIN");
            if (choice == ContentDialogResult.None || generation != lockGeneration) throw new OperationCanceledException();
            hello = choice == ContentDialogResult.Primary;
        }
        if (hello)
        {
            await VerifyHello(server == null ? "Enable Windows Hello for MyRDP" : "Save the password for " + Account(server));
            if (generation != lockGeneration) throw new OperationCanceledException();
            vault.Create(null, server, password, initial);
        }
        else if (availability is UserConsentVerifierAvailability.Available or UserConsentVerifierAvailability.NotConfiguredForUser or UserConsentVerifierAvailability.DeviceNotPresent)
        {
            var first = new PasswordBox { Header = "New MyRDP PIN (8–32 digits)", MaxLength = 32 };
            var again = new PasswordBox { Header = "Repeat PIN", MaxLength = 32 };
            try
            {
                if (await Ask("Set up a MyRDP PIN", new StackPanel { Spacing = 10, Children = {
                    Label("Choose a separate app PIN. If forgotten, reset the vault and re-enter your credentials."), first, again } },
                    "Set PIN", validate: () => first.Password == again.Password && first.Password.Length >= 8 && first.Password.All(char.IsAsciiDigit)
                        ? null : "Enter matching PINs of at least eight digits.") != ContentDialogResult.Primary || generation != lockGeneration)
                    throw new OperationCanceledException();
                string pin = first.Password;
                await Task.Run(() => vault.Create(pin, server, password, initial));
            }
            finally { first.Password = again.Password = ""; }
        }
        else throw new InvalidOperationException("Windows Hello is busy or disabled by policy. Check Windows sign-in settings.");
    }

    private async Task ConfigureVault()
    {
        if (vault.Exists)
        {
            bool usePin = vault.UsesPin;
            string mode = usePin ? "Windows encrypts saved passwords for your account using your MyRDP PIN as an additional secret." : HelloProtection;
            var choice = await Ask("Vault settings", $"{mode}\n\nReset permanently removes all saved passwords and keeps your server list.",
                usePin ? "Use Windows Hello" : "", "Reset vault", "Close");
            if (choice == ContentDialogResult.Primary && usePin)
            {
                int generation = lockGeneration;
                var input = new PasswordBox { Header = "Current MyRDP PIN", MaxLength = 32 };
                try
                {
                    var panel = new StackPanel { Spacing = 10, Children = { Label(HelloProtection),
                        Label("Switching removes the extra PIN protection from all saved passwords."), input } };
                    if (await Ask("Switch to Windows Hello", panel, "Continue") != ContentDialogResult.Primary) return;
                    string pin = input.Password;
                    input.Password = "";
                    await VerifyHello("Switch your MyRDP vault to Windows Hello");
                    if (generation != lockGeneration) throw new OperationCanceledException();
                    await Task.Run(() => vault.SwitchToHello(pin, true));
                }
                finally { input.Password = ""; }
            }
            else if (choice == ContentDialogResult.Secondary && await Confirm("Delete all saved credentials?", "This cannot be undone.", "Delete credentials", explicitChoice: true))
            {
                vault.Reset();
                if (StartupTarget()?.Protocol != Protocol.ConsoleOnly) preferences.SetStartup(null);
                SavePreferences();
            }
        }
        else await CreateVault();
        DisplaySelection();
    }

    private async void VaultSettings(object sender, RoutedEventArgs args) => await Guard(ConfigureVault);
    private async void Credential(object sender, RoutedEventArgs args) => await Guard(async () =>
    {
        if (Selected is not { } s) return;
        if (s.User.Length == 0) { await Editor(s, false, true); return; }
        var password = new PasswordFields();
        password.SetKey(s.KeyPath.Length > 0);
        int generation = lockGeneration;
        try
        {
            bool stored = vault.MayContain(s);
            var panel = new StackPanel { Spacing = 8, Children = { password.First, password.Repeat } };
            if (stored && s.KeyPath.Length == 0)
                panel.Children.Add(Label("Changes here affect only this connection. To update a shared password everywhere, open Vault credentials.", 13));
            var result = await Ask(Account(s), panel, stored ? "Replace" : "Save", stored ? "Forget" : "",
                validate: () => password.Check());
            if (result == ContentDialogResult.None || generation != lockGeneration) return;
            if (result == ContentDialogResult.Primary)
            {
                await SavePassword(s, password.Take());
            }
            else
            {
                await Secret(s, true, null);
                if (preferences.OpensAtStartup(s)) { preferences.SetStartup(null); SavePreferences(); }
            }
            DisplaySelection();
        }
        finally { password.Clear(); }
    });
}
