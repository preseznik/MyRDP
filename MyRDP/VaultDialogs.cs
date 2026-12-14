using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace MyRDP;

public sealed partial class MainWindow
{
    private async void ManageVaultCredentials(object sender, RoutedEventArgs args) =>
        await Guard(async () => await BrowseCredentials(null));

    private async void BrowseForConnection(object sender, RoutedEventArgs args) => await Guard(async () =>
    {
        if (Selected is not { } target) return;
        var choice = await BrowseCredentials(target);
        if (choice != null && library.Servers.Contains(target)) await Editor(target, false, selectedCredential: choice);
    });

    // Browsing returns labels and account names only. A separate verified write
    // binds the selection to the final, validated destination when Save is pressed.
    private async Task<VaultChoice?> BrowseCredentials(Server? target)
    {
        int generation = lockGeneration;
        bool picking = target != null;
        var profiles = library.Servers.ToArray();
        VaultChoice[] choices = vault.Exists
            ? await Verified("Browse vault credentials", (hello, pin) => vault.Browse(hello, pin, profiles, target))
            : [];
        var search = new TextBox { PlaceholderText = "Search by name, username or connection" };
        AutomationProperties.SetName(search, "Search credentials");
        var list = new ListView { MaxHeight = 255, SelectionMode = ListViewSelectionMode.Single };
        AutomationProperties.SetName(list, "Stored credentials");
        var status = Label("", 13);
        var usage = Label("", 13);
        VaultChoice? SelectedChoice() => (list.SelectedItem as ListViewItem)?.Tag as VaultChoice;
        list.SelectionChanged += (_, _) =>
        {
            var choice = SelectedChoice();
            usage.Text = choice == null ? "" : choice.Connections.Length == 0 ? "No linked connections" :
                string.Join("\n", choice.Connections);
            usage.Visibility = VisibilityFor(choice != null);
        };
        void Filter()
        {
            list.Items.Clear();
            usage.Visibility = Visibility.Collapsed;
            foreach (var choice in choices.Where(c => c.Matches(search.Text)))
            {
                string description = choice.Source != null ? "Saved on one connection" :
                    choice.Connections.Length == 1 ? "1 connection" : $"{choice.Connections.Length} connections";
                var row = new ListViewItem { Tag = choice, Content = new StackPanel { Spacing = 2,
                    Margin = new Thickness(0, 5, 0, 5), Children = {
                        Label(choice.Name + (choice.Assigned ? "  ·  Current" : ""), 15),
                        Label(choice.User + "  ·  " + description, 13)
                    } } };
                list.Items.Add(row);
                if (choice.Assigned) list.SelectedItem = row;
            }
            if (list.Items.Count == 1) list.SelectedIndex = 0;
            list.Visibility = VisibilityFor(list.Items.Count > 0);
            status.Text = choices.Length == 0 ? "Add a username and password to reuse across RDP and SSH connections."
                : list.Items.Count == 0 ? "No matching credentials."
                : picking ? "Select a password to share. Save the connection to apply it." : "Select a credential to edit or delete.";
        }
        search.TextChanged += (_, _) => Filter();
        Filter();
        var panel = new StackPanel { Spacing = 8, Children = { search, status, list, usage } };
        if (choices.Length == 0) search.Visibility = Visibility.Collapsed;
        var result = await Ask(picking ? "Browse vault" : "Vault credentials", panel,
            choices.Length == 0 ? "" : picking ? "Use credential" : "Edit", "Add credential", picking ? "Cancel" : "Close",
            () => SelectedChoice() == null ? "Select a credential first." : null,
            defaultButton: choices.Length == 0 ? ContentDialogButton.Secondary : ContentDialogButton.Primary);
        if (generation != lockGeneration || result == ContentDialogResult.None) return null;
        var selected = result == ContentDialogResult.Primary ? SelectedChoice() : null;
        if (picking && selected != null) return selected;
        return await EditCredential(selected, choices);
    }

    private async Task<VaultChoice?> EditCredential(VaultChoice? choice, VaultChoice[] choices)
    {
        int generation = lockGeneration;
        var name = new TextBox { Header = "Credential name", PlaceholderText = "For example, Office administrator",
            Text = choice?.Name ?? "", MaxLength = 128 };
        var user = new TextBox { Header = "Username", Text = choice?.User ?? "", IsReadOnly = choice != null };
        var password = new PasswordFields();
        if (choice != null) password.First.Header = "New password (leave both blank to keep)";
        var panel = new StackPanel { Spacing = 9, Children = { name, user, password.First, password.Repeat } };
        if (choice != null)
            panel.Children.Add(Label(choice.Source != null ? "Saving makes this password reusable and keeps the original connection linked."
                : $"Password changes apply to all linked connections ({choice.Connections.Length}).", 13));
        string? Check()
        {
            if (string.IsNullOrWhiteSpace(name.Text) || string.IsNullOrWhiteSpace(user.Text) ||
                (name.Text + user.Text).Any(char.IsControl)) return "Enter a credential name and username.";
            if (password.Check(optional: choice != null) is string error) return error;
            if (choices.Any(c => c.Source == null && c.Id != choice?.Id && c.Name.Equals(name.Text.Trim(), StringComparison.OrdinalIgnoreCase)))
                return "This credential name is already in use.";
            return null;
        }
        try
        {
            var result = await Ask(choice == null ? "Add credential" : "Edit credential", panel,
                "Save", choice == null ? "" : "Delete", validate: Check);
            if (result == ContentDialogResult.None || generation != lockGeneration) return null;
            var label = name.Text.Trim();
            var account = user.Text.Trim();
            string secret = password.Take();
            if (result == ContentDialogResult.Secondary && choice != null)
            {
                if (!await Confirm("Delete credential?", $"Remove “{choice.Name}” and its saved sign-in from {choice.Connections.Length} connection(s)? The connections will stay in your library.", "Delete", explicitChoice: true)
                    || generation != lockGeneration) return null;
                var startup = StartupTarget();
                await Verified("Delete " + choice.Name, (hello, pin) => { vault.Delete(choice, hello, pin); return true; });
                if (startup != null && !CanStart(startup)) { preferences.SetStartup(null); SavePreferences(); }
                return null;
            }
            if (!vault.Exists && choice == null)
            {
                var initial = new VaultChoice(Guid.NewGuid(), label, account, null, []);
                await CreateVault(password: secret, initial: initial);
                return generation == lockGeneration ? initial : null;
            }
            if (generation != lockGeneration) return null;
            return await Verified("Save " + label + " in the vault", (hello, pin) =>
                vault.Store(choice, label, account, secret, hello, pin));
        }
        finally { password.Clear(); DisplaySelection(); }
    }
}
