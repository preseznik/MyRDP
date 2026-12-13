using System;
using System.Diagnostics;
using System.Drawing;
using System.Threading;
using System.Windows.Forms;

namespace MyRDP;

internal sealed class ToolPrompt : Form
{
    private readonly CheckBox remember = new() {
        Text = "Keep the companion ready at sign-in for this account.\nSave a local copy and add a Windows Startup shortcut.",
        Dock = DockStyle.Bottom, Height = 68, TabIndex = 2
    };
    internal bool Remember => remember.Checked;

    internal static ToolPrompt PowerShell(bool administrator, int minutes) =>
        new(administrator, $"Allow agent PowerShell on {Environment.MachineName} as {Environment.UserName} for up to {minutes} minutes?\n\n" +
            "The agent can run commands and read output with this account’s privileges without further prompts. " +
            "Only approve while issuing a PowerShell key in MyRDP.\n\nPause tools, lock or disconnect to revoke access. This prompt expires in 60 seconds.",
            administrator ? "Allow PowerShell as administrator" : "Allow PowerShell", false);

    internal static ToolPrompt Session(bool administrator, bool offerStandby) =>
        new(administrator, "Allow MyRDP Tools on " + Environment.MachineName + " for " + Environment.UserName +
            "?\n\nThis client can check graphics and check, copy or remove CVEbula.exe and CryptoFixer.exe in C:\\Temp. " +
            "Each launch needs separate approval.\n\nOnly approve a request you just made in Tools. This expires in 60 seconds.",
            administrator ? "Allow as administrator" : "Allow this session", offerStandby);

    internal static ToolPrompt Launch(bool administrator, string path, string hash, bool terminal = false) =>
        new(administrator, "Run " + path + " as " + Environment.UserName + "?\n\nVerify the file source and SHA-256 before continuing.\n" +
            hash + (terminal ? "\n\nThe terminal stays open until you press Enter after the tool exits." : "") +
            "\n\nThis request expires in 60 seconds.", administrator ? "Run as administrator" : "Run", false);

    private ToolPrompt(bool administrator, string question, string action, bool offerStandby)
    {
        Text = administrator ? "MyRDP Companion · Administrator" : "MyRDP Companion";
        Font = new Font("Segoe UI", 10);
        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        Padding = new Padding(16);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        StartPosition = FormStartPosition.CenterParent;
        var deny = new Button { Text = "Decline", DialogResult = DialogResult.Cancel, TabIndex = 0, AutoSize = true };
        var allow = new Button { Text = action, DialogResult = DialogResult.Yes, TabIndex = 1, AutoSize = true };
        ClientSize = new Size(520, 305 + (administrator ? 74 : 0) + (offerStandby ? remember.Height : 0));
        Controls.Add(new Label { Dock = DockStyle.Fill, Text = question });
        if (administrator)
            Controls.Add(new Label { Dock = DockStyle.Top, Height = 68, BackColor = SystemColors.Info,
                ForeColor = SystemColors.InfoText, Padding = new Padding(8),
                Text = "Administrator privileges are active. Tools you approve can change system files and settings for all users." });
        remember.Visible = offerStandby;
        Controls.Add(remember);
        Controls.Add(new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 42, Controls = { deny, allow } });
        AcceptButton = CancelButton = deny;
        HostTheme.Apply(this);
    }

    internal static ToolPrompt MoveToConsole() => new(false,
        $"Move {Environment.UserName}’s desktop to the monitor on {Environment.MachineName}?\n\n" +
        "Windows will disconnect RDP. The desktop will be unlocked and visible to anyone at that PC, even after you close LAN desktop.\n\n" +
        "Only continue if the PC is physically secure. Lock Windows when you finish. This request expires in 60 seconds.",
        "Move to console", false) { StartPosition = FormStartPosition.CenterScreen, TopMost = true };

    internal bool Ask(IWin32Window? owner, CancellationToken token)
    {
        if (token.IsCancellationRequested) return false;
        var elapsed = Stopwatch.StartNew();
        bool Expired() => token.IsCancellationRequested || elapsed.Elapsed >= TimeSpan.FromSeconds(60);
        using var timer = new System.Windows.Forms.Timer { Interval = 250 };
        timer.Tick += (_, _) => { if (Expired()) Close(); };
        timer.Start();
        return ShowDialog(owner) == DialogResult.Yes && !Expired();
    }
}
