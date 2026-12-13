using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace MyRDP;

internal static class VirtualDisplayDialog
{
    internal static Form Options(VirtualDisplay.Driver installed, bool enabled, string? viewer)
    {
        var description = installed switch
        {
            VirtualDisplay.Driver.Owned => "MyRDP virtual display installed",
            VirtualDisplay.Driver.Existing => "Existing MttVDD adapter detected. Companion will leave it installed.",
            _ => "Setup adds the bundled Virtual Display Driver 26.12.3 to Windows. Administrator approval is required once."
        };
        var dialog = new Form {
            Text = "Virtual display for LAN", Font = new Font("Segoe UI", 10), ClientSize = new Size(496, 330),
            FormBorderStyle = FormBorderStyle.FixedDialog, MaximizeBox = false, MinimizeBox = false,
            StartPosition = FormStartPosition.CenterParent, Padding = new Padding(16),
            AutoScaleDimensions = new SizeF(96, 96), AutoScaleMode = AutoScaleMode.Dpi
        };
        var toggle = new Button { AutoSize = true, Enabled = enabled || viewer != null,
            Text = enabled ? "Turn off for LAN" : installed == VirtualDisplay.Driver.Missing ? "Install and enable" : "Enable for LAN", DialogResult = DialogResult.Yes };
        var remove = new Button { AutoSize = true, Text = "Remove device…", DialogResult = DialogResult.No,
            Visible = installed == VirtualDisplay.Driver.Owned };
        var cancel = new Button { AutoSize = true, Text = "Cancel", DialogResult = DialogResult.Cancel };
        dialog.Controls.Add(new Label { Dock = DockStyle.Fill, Text =
            description + "\n\n" + (viewer != null
                ? (enabled ? "Enabled" : "Off") + " for viewer " + viewer!.Substring(0, 12) + "."
                : "Pair a viewer for control to enable this feature.") +
            "\n\nOn the next LAN connection to the console, the virtual monitor becomes the main screen. The TV can stay off. Other screens stay enabled." +
            "\n\nCompanion tries to restore the layout on disconnect. Turning this off leaves the monitor installed." });
        dialog.Controls.Add(new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 42, Controls = { toggle, remove, cancel } });
        dialog.CancelButton = cancel;
        HostTheme.Apply(dialog);
        return dialog;
    }

    internal static async Task Show(Form owner, Func<bool> sharing)
    {
        try
        {
            var installed = VirtualDisplay.Installed();
            if (installed == VirtualDisplay.Driver.QueryFailed)
                throw new InvalidOperationException("Windows could not list display adapters.");
            var grant = LanPairing.Paired ? LanPairing.Read() : default;
            var selected = VirtualDisplay.Selected(LanPairing.Folder, grant.Pin, grant.Access);
            bool enabled = selected != VirtualDisplay.Driver.Missing;
            bool install = installed == VirtualDisplay.Driver.Missing;
            using var dialog = Options(installed, enabled, grant.Access == ShareAccess.Control ? grant.Pin : null);
            var choice = dialog.ShowDialog(owner);
            if (choice is not (DialogResult.Yes or DialogResult.No)) return;
            bool removing = choice == DialogResult.No;
            if (removing || install && !enabled)
            {
                if (DesktopInput.AtConsole && sharing())
                    throw new InvalidOperationException("Disconnect LAN first. You can manage the device from RDP.");
                using var process = Process.Start(new ProcessStartInfo(Application.ExecutablePath,
                    removing ? VirtualDisplay.Remove : VirtualDisplay.Install) { UseShellExecute = true, Verb = "runas" });
                if (process == null) return;
                await Task.Run(() => process.WaitForExit());
                if (process.ExitCode != 0 || owner.IsDisposed) return;
                installed = VirtualDisplay.Driver.Owned;
            }
            if (!removing && !enabled && (!LanPairing.Paired || LanPairing.Read().Pin != grant.Pin))
                throw new InvalidOperationException("The viewer changed. Reopen virtual display settings.");
            VirtualDisplay.Select(LanPairing.Folder, grant.Pin, removing || enabled ? VirtualDisplay.Driver.Missing : installed);
            MessageBox.Show(owner, removing ? "MyRDP virtual display removed." : enabled ?
                "Future LAN sessions will use the Windows primary display." :
                "Virtual display enabled. Connect with LAN and choose Move to console if you are in RDP.", owner.Text);
        }
        catch (Win32Exception error) when (error.NativeErrorCode == 1223) { } // UAC cancelled
        catch (Exception error) { MessageBox.Show(owner, error.Message, "Virtual display", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
    }
}
