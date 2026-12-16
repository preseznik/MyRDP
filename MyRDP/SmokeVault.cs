using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace MyRDP;

public sealed partial class MainWindow
{
    [DllImport("user32.dll")] private static extern nint GetFocus();
    [DllImport("user32.dll")] private static extern bool PostMessageW(nint window, uint message, nint key, nint data);

    private void DialogEnter()
    {
        var target = GetFocus();
        if (target == 0) target = Hwnd;
        GetWindowThreadProcessId(target, out uint pid);
        if (currentDialog == null || pid != Environment.ProcessId || !PostMessageW(target, 0x100, 13, 0x001C0001) ||
            !PostMessageW(target, 0x101, 13, unchecked((int)0xC01C0001)))
            throw new InvalidOperationException("Expected a MyRDP test dialog.");
    }

    private async Task SmokeVault(Action<bool, string> check, Server saved, Func<Task<PasswordBox>> unlock)
    {
        async Task<StackPanel> Form(string title)
        {
            for (int i = 0; i < 120; i++)
            {
                if (currentDialog is { IsLoaded: true } dialog && dialog.Title?.ToString() == title &&
                    ((StackPanel)((ScrollViewer)dialog.Content).Content).Children[0] is FrameworkElement { IsLoaded: true } content)
                {
                    await Task.Delay(150);
                    return content as StackPanel ?? EditorColumn(dialog, 0);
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
        var secret = fields.Children.OfType<PasswordBox>().First();
        var confirm = fields.Children.OfType<PasswordBox>().Last();
        secret.Password = password;
        confirm.Password = password + " ";
        confirm.Focus(FocusState.Programmatic);
        await Task.Delay(180);
        var addingDialog = currentDialog!;
        DialogEnter();
        await Task.Delay(320);
        var validation = (StackPanel)((ScrollViewer)addingDialog.Content).Content;
        check(currentDialog == addingDialog && validation.Children.OfType<TextBlock>().Any(label =>
            label.Visibility == Visibility.Visible && label.Text.Contains("don’t match")),
            "Enter validates a password mismatch without accepting an extra space or opening the vault");
        await Capture("password-mismatch", currentDialog);
        confirm.Password = password;
        DialogEnter();
        await Verify();
        var created = await adding.WaitAsync(TimeSpan.FromSeconds(6));
        check(created?.Name == "Lab operator" && secret.Password == "" && confirm.Password == "",
            "Enter saves a standalone credential and clears both password fields");

        var editing = Editor(null, false);
        var editor = await Form("Add server");
        EditorFields(editor)["Server"].Text = "compute.test";
        var groups = EditorColumn(currentDialog!, 1).Children.OfType<StackPanel>().SelectMany(p => p.Children.OfType<ComboBox>()).Single(c => c.Header?.ToString() == "Group");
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
        preferences.SetStartup(target);
        var promptEdit = Editor(target, false);
        editor = await Form("Edit connection");
        editor.Children.OfType<CheckBox>().Single(c => c.Content.ToString() == "Always prompt in Windows").IsChecked = true;
        await Task.Delay(200);
        await Capture("windows-prompt", currentDialog);
        Click("Save");
        await promptEdit.WaitAsync(TimeSpan.FromSeconds(4));
        var manual = Library.Read(libraryFile).Servers.Single(s => s.Id == target.Id);
        check(manual.PromptInWindows && manual.User == target.User && manual.Identity == target.Identity &&
            preferences.StartupProfile == null && !CanStart(manual) && ConnectButton.Content?.ToString() == "Connect with Windows prompt",
            "Windows prompt preference persists, preserves username and disables saved startup sign-in");
        check(await Password(manual, true) == null && await Password(target, true) == null && !dialogOpen &&
            vault.Access(manual, false, "60382917") == password,
            "Manual RDP prompt skips vault access even on stale reconnect and preserves its link");
        Save(target);
        check(CanStart(target) && ConnectButton.Content?.ToString() == "Connect with MyRDP PIN",
            "Switching back restores the saved sign-in");
        vault.Delete(created!, false, "60382917");
        Save(target, true);
        Save(saved);
    }
}
