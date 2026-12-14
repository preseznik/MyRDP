using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace MyRDP;

public sealed partial class MainWindow
{
    private async Task SmokeVault(Action<bool, string> check, Server saved, Func<Task<PasswordBox>> unlock)
    {
        async Task<StackPanel> Form(string title)
        {
            for (int i = 0; i < 120; i++)
            {
                if (currentDialog is { IsLoaded: true } dialog && dialog.Title?.ToString() == title &&
                    ((StackPanel)((ScrollViewer)dialog.Content).Content).Children[0] is StackPanel content && content.IsLoaded)
                {
                    await Task.Delay(150);
                    return content;
                }
                await Task.Delay(50);
            }
            throw new InvalidOperationException("Expected vault dialog " + title);
        }
        void Click(string text) => Invoke(FindButton(currentDialog!, text) ?? throw new InvalidOperationException("Missing " + text));
        async Task Verify()
        {
            (await unlock()).Password = "60382917";
            Click("Unlock");
        }
        var adding = BrowseCredentials(null);
        await Verify();
        await Form("Vault credentials");
        Click("Add credential");
        var fields = await Form("Add credential");
        var password = Guid.NewGuid().ToString("N");
        fields.Children.OfType<TextBox>().First().Text = "Lab operator";
        fields.Children.OfType<TextBox>().Last().Text = "lab-user";
        var secret = fields.Children.OfType<PasswordBox>().Single();
        secret.Password = password;
        Click("Save");
        await Verify();
        var created = await adding.WaitAsync(TimeSpan.FromSeconds(6));
        check(created?.Name == "Lab operator" && secret.Password == "", "Create a standalone credential without retaining the password field");

        var editing = Editor(null, false);
        var editor = await Form("Add server");
        editor.Children.OfType<TextBox>().Single(t => t.Header?.ToString() == "Server").Text = "compute.test";
        var groups = editor.Children.OfType<StackPanel>().SelectMany(p => p.Children.OfType<ComboBox>()).Single(c => c.Header?.ToString() == "Group");
        groups.SelectedItem = saved.Group;
        check((string)groups.SelectedItem == saved.Group && groups.Items.Cast<string>().Count(g => g == saved.Group) == 1,
            "Group menu includes each existing group once");
        Click("Browse vault");
        await Verify();
        var picker = await Form("Browse vault");
        var filter = picker.Children.OfType<TextBox>().Single();
        var results = picker.Children.OfType<ListView>().Single();
        check(results.Items.Count == 2, "Browse standalone and existing connection passwords together");
        filter.Text = "No matching account";
        await Task.Delay(150);
        check(results.Items.Count == 0 && results.SelectedItem == null, "Clearing all results also clears selection");
        filter.Text = "LAB-user operator";
        await Task.Delay(250);
        check(results.Items.Count == 1 && results.SelectedItem != null, "Filter credentials by partial account and label");
        await Capture("vault-picker", currentDialog);
        Click("Use credential");
        editor = await Form("Add server");
        var user = editor.Children.OfType<TextBox>().Single(t => t.Header?.ToString() == "Username");
        check(user.IsReadOnly && user.Text == created!.User && (string)groups.SelectedItem == saved.Group,
            "Picking a credential sets the username and preserves unsaved fields");
        await Capture("vault-assigned", currentDialog);
        Click("Save");
        await Verify();
        await editing.WaitAsync(TimeSpan.FromSeconds(6));
        var target = Selected!;
        check(target.Host == "compute.test" && target.Group == saved.Group && vault.SignInFor(target) == SavedSignIn.Pin &&
            !File.ReadAllText(libraryFile).Contains(password) && !File.ReadAllText(libraryFile).Contains("Lab operator"),
            "Save linked connection with no vault label or password in the library");
        var connect = Password(target, true);
        await Verify();
        check(await connect == password, "Connection resolves the selected credential after verification");
        var cancelled = Editor(target, false);
        await Form("Edit connection");
        Click("Browse vault");
        await Verify();
        picker = await Form("Browse vault");
        results = picker.Children.OfType<ListView>().Single();
        check((results.SelectedItem as ListViewItem)?.Tag is VaultChoice { Assigned: true }, "Current assignment selected when reopening the vault");
        await Capture("vault-current", currentDialog);
        currentDialog!.Hide();
        await Form("Edit connection");
        currentDialog!.Hide();
        await cancelled.WaitAsync(TimeSpan.FromSeconds(5));
        check(vault.Access(target, false, "60382917") == password, "Cancel leaves the saved assignment intact");
        vault.Delete(created!, false, "60382917");
        Save(target, true);
        Save(saved);
    }
}
