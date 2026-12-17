using System;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace MyRDP;

// Both pairing methods produce the same per-user grant.
internal static class LanPairing
{
    internal static readonly string Folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MyRDP");
    private static string Grant => Path.Combine(Folder, "desktop-viewer.dat");
    public static bool Paired => File.Exists(Grant);
    public static void Forget() => File.Delete(Grant);

    public static (IPAddress Address, string Pin, ShareAccess Access) Read()
    {
        var fields = Encoding.ASCII.GetString(ShareTrust.Load(Grant)).Split('|');
        if (fields.Length != 3 || !IPAddress.TryParse(fields[0], out var ip) || !ShareTrust.Private(ip) ||
            !ShareTrust.Valid(fields[1]) || fields[2] is not ("view" or "control")) throw new InvalidDataException();
        return (ip, fields[1], fields[2] == "control" ? ShareAccess.Control : ShareAccess.View);
    }

    internal static ComboBox Addresses()
    {
        var addresses = new ComboBox { Dock = DockStyle.Top, DropDownStyle = ComboBoxStyle.DropDownList };
        foreach (var ip in NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
            .SelectMany(n => n.GetIPProperties().UnicastAddresses).Select(a => a.Address).Where(ShareTrust.Private).Distinct())
            addresses.Items.Add(ip);
        if (addresses.Items.Count != 0) addresses.SelectedIndex = 0;
        return addresses;
    }

    internal static void Save(IPAddress address, string pin, ShareAccess access)
    {
        if (!ShareTrust.Private(address) || !ShareTrust.Valid(pin) || access is not (ShareAccess.Control or ShareAccess.View))
            throw new InvalidDataException();
        ShareTrust.Save(Grant, Encoding.ASCII.GetBytes(address + "|" + pin + (access == ShareAccess.Control ? "|control" : "|view")));
    }

    public static string Configure(Form owner, string pin, bool administrator, CancellationToken token)
    {
        if (token.IsCancellationRequested || !ShareTrust.Valid(pin)) return "declined";
        using var dialog = new Form { Text = "Pair this PC for LAN access", Font = new Font("Segoe UI", 10),
            StartPosition = FormStartPosition.CenterParent, FormBorderStyle = FormBorderStyle.FixedDialog,
            MaximizeBox = false, MinimizeBox = false, ClientSize = new Size(520, 360), Padding = new Padding(16),
            AutoScaleDimensions = new SizeF(96, 96), AutoScaleMode = AutoScaleMode.Dpi };
        var addresses = Addresses();
        if (addresses.Items.Count == 0) return "network";
        var decline = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, AutoSize = true };
        var view = new Button { Text = "Pair for viewing", DialogResult = DialogResult.No, AutoSize = true };
        var control = new Button { Text = "Pair for control", DialogResult = DialogResult.Yes, AutoSize = true };
        dialog.Controls.Add(addresses);
        dialog.Controls.Add(new Label { Dock = DockStyle.Top, Height = 228, UseMnemonic = false,
            Text = "Viewer fingerprint   " + pin.Substring(0, 16) +
                "\n\nThis viewer can reconnect without a prompt while Companion is running and your desktop is unlocked. Control allows typing, running apps, and clipboard and file transfers." +
                (administrator ? " Administrator privileges are active." : "") +
                (Paired ? "\nThis replaces the previously paired viewer." : "") +
                "\n\nChoose this server’s private LAN address. Use Forget viewer in Companion to revoke access." });
        dialog.Controls.Add(new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 42, Controls = { decline, view, control } });
        dialog.AcceptButton = dialog.CancelButton = decline;
        using var timer = new System.Windows.Forms.Timer { Interval = 250 };
        var until = DateTime.UtcNow.AddSeconds(60);
        timer.Tick += (_, _) => { if (token.IsCancellationRequested || DateTime.UtcNow >= until) dialog.Close(); };
        timer.Start();
        HostTheme.Apply(dialog);
        var result = dialog.ShowDialog(owner);
        if (result is not (DialogResult.Yes or DialogResult.No) || token.IsCancellationRequested ||
            DateTime.UtcNow >= until || addresses.SelectedItem is not IPAddress address) return "declined";
        using var cert = ShareTrust.Identity(Folder, true);
        string mode = result == DialogResult.Yes ? "control" : "view";
        token.ThrowIfCancellationRequested();
        Save(address, pin, result == DialogResult.Yes ? ShareAccess.Control : ShareAccess.View);
        return "paired|" + address + "|" + ShareTrust.Pin(cert) + "|" + mode;
    }
}
