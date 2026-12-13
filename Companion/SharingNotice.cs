using System;
using System.Drawing;
using System.Windows.Forms;

namespace MyRDP;

internal sealed class SharingNotice : Form
{
    protected override bool ShowWithoutActivation => true;

    internal SharingNotice(Action pause, Action? requestConsole, bool virtualScreen = false)
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        Location = Screen.PrimaryScreen!.WorkingArea.Location;
        ClientSize = new Size(294, 34);
        var stop = new Button { Dock = DockStyle.Fill, Text = (virtualScreen ? "Virtual display" : "Sharing desktop") + "  ·  Pause LAN  (Ctrl+Alt+F9)",
            BackColor = Color.FromArgb(120, 25, 45), ForeColor = Color.White, FlatStyle = FlatStyle.Flat };
        stop.Click += (_, _) => pause();
        Controls.Add(stop);
        if (requestConsole == null) return;
        var move = new Button { Dock = DockStyle.Right, Text = "Move to console…", Width = 160 };
        move.Click += (_, _) =>
        {
            move.Enabled = false;
            move.Text = "Check RDP tab…";
            requestConsole();
        };
        Width += move.Width;
        Controls.Add(move);
    }
}
