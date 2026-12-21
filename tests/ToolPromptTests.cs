using MyRDP;

// Run through offscreen.py. No session channel, system approval, startup change or tool launch.
internal static class ToolPromptTests
{
    public static void Run()
    {
        var thread = new Thread(CheckPrompts);
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
    }

    private static void CheckPrompts()
    {
        Application.EnableVisualStyles();
        using var owner = new Form();
        foreach (bool admin in new[] { false, true })
        foreach (string kind in new[] { "session", "gui", "cli", "powershell" })
        foreach (var choice in new[] { "decline", "approve", "cancel" })
        {
            using var cancel = new CancellationTokenSource();
            bool launch = kind != "session";
            using var dialog = kind == "powershell" ? ToolPrompt.PowerShell(admin, 60) :
                launch ? ToolPrompt.Launch(admin, @"C:\Temp\CVEbula.exe", new string('A', 64), kind == "cli")
                : ToolPrompt.Session(admin, true);
            bool valid = false;
            dialog.Shown += (_, _) =>
            {
                var buttons = dialog.Controls.OfType<FlowLayoutPanel>().Single().Controls.OfType<Button>();
                var allow = buttons.Single(b => b.DialogResult == DialogResult.Yes);
                var warning = dialog.Controls.OfType<Label>().Any(l => l.Text.Contains("Administrator privileges"));
                valid = warning == admin && allow.Text.Contains("administrator") == admin &&
                    dialog.Controls.OfType<Label>().Any(l => l.Text.Contains("terminal stays open")) == (kind == "cli") &&
                    dialog.AcceptButton == dialog.CancelButton && dialog.AcceptButton is Button { Text: "Decline" } &&
                    !dialog.Remember && dialog.Controls.OfType<CheckBox>().Single().Visible == !launch;
                if (choice == "cancel") cancel.Cancel();
                else if (choice == "approve") allow.PerformClick();
                else dialog.AcceptButton!.PerformClick();
            };
            if (dialog.Ask(owner, cancel.Token) != (choice == "approve") || !valid)
                throw new Exception($"Prompt failed for admin={admin} launch={launch} choice={choice}");
        }
        Console.WriteLine("PASS 24 companion prompt checks across standard and administrator sessions");
        foreach (bool admin in new[] { false, true })
        {
            var addresses = new ComboBox { Dock = DockStyle.Top, Items = { "192.168.1.25" } };
            using var dialog = new ConsolePairDialog(admin, true, addresses);
            dialog.Show();
            var labels = dialog.Controls.OfType<Label>();
            var note = labels.Single(label => label.Visible);
            var code = labels.Single(label => !label.Visible);
            if (dialog.Controls.OfType<CheckBox>().Single().Checked || code.Text.Length != 0 ||
                dialog.CancelButton is not Button { Text: "Cancel" } || note.Text.Contains("Administrator privileges") != admin ||
                !note.Text.Contains("replaces") || note.GetPreferredSize(new Size(note.Width, 0)).Height > note.Height)
                throw new Exception("Console pairing must open view-only without a code and show the replacement and privilege warnings.");
            dialog.CancelButton.PerformClick();
        }
        Console.WriteLine("PASS Console pairing opens in view-only mode without creating a code");
        using var move = ToolPrompt.MoveToConsole();
        move.Shown += (_, _) => move.AcceptButton!.PerformClick();
        if (move.AcceptButton != move.CancelButton || move.Ask(owner, CancellationToken.None) ||
            !move.Controls.OfType<Label>().Any(l => l.Text.Contains("unlocked") && l.Text.Contains("disconnect RDP")))
            throw new Exception("Console switch must explain physical exposure and default to decline.");
        Console.WriteLine("PASS Console warning defaults to decline without changing the session");
        int requests = 0, pauses = 0;
        using var regular = new SharingNotice(() => pauses++, null);
        using var sharing = new SharingNotice(() => pauses++, () => requests++);
        sharing.Show();
        var console = sharing.Controls.OfType<Button>().Single(b => b.Text == "Move to console…");
        var pause = sharing.Controls.OfType<Button>().Single(b => b.Text.Contains("Pause LAN"));
        if (console.Bounds.IntersectsWith(pause.Bounds) || !console.Visible || !pause.Visible || regular.Controls.Count != 1)
            throw new Exception("Sharing controls overlap or are shown outside an eligible session.");
        console.PerformClick();
        console.PerformClick();
        pause.PerformClick();
        if (requests != 1 || pauses != 1) throw new Exception("Sharing bar must request a move only once and keep pause available.");
        sharing.Close();
        Console.WriteLine("PASS Separate move and pause actions on the RDP sharing bar");
        foreach (var adapter in new[] { VirtualDisplay.Driver.Missing, VirtualDisplay.Driver.Owned, VirtualDisplay.Driver.Existing })
        foreach (bool control in new[] { false, true })
        {
            bool enabled = control && adapter == VirtualDisplay.Driver.Owned;
            using var settings = VirtualDisplayDialog.Options(adapter, enabled, control ? new string('A', 64) : null);
            settings.Show();
            var buttons = settings.Controls.OfType<FlowLayoutPanel>().Single().Controls.OfType<Button>().ToList();
            var toggle = buttons.Single(b => b.DialogResult == DialogResult.Yes);
            var note = settings.Controls.OfType<Label>().Single();
            if (toggle.Enabled != control || toggle.Text.StartsWith("Install") != (adapter == VirtualDisplay.Driver.Missing) ||
                toggle.Text.StartsWith("Turn off") != enabled || settings.CancelButton is not Button { Text: "Cancel" } ||
                buttons.Single(b => b.DialogResult == DialogResult.No).Visible != (adapter == VirtualDisplay.Driver.Owned) ||
                buttons.Any(b => b.Visible && b.Bottom > b.Parent!.ClientSize.Height) ||
                note.GetPreferredSize(new Size(note.Width, 0)).Height > note.Height)
                throw new Exception($"Invalid display settings for {adapter}, control={control}.");
            settings.CancelButton.PerformClick();
        }
        Console.WriteLine("PASS Six virtual display settings combinations, including an independently installed driver");
    }
}
