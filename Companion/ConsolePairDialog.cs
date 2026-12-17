using System;
using System.Drawing;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace MyRDP;

internal sealed class ConsolePairDialog : Form
{
    private readonly Label info = new() { Dock = DockStyle.Top, Height = 146 };
    private readonly CheckBox control = new() { Dock = DockStyle.Top, Height = 38, Text = "Allow control (otherwise view only)" };
    private readonly Label code = new() { Dock = DockStyle.Top, Height = 68, Visible = false };
    private readonly Button create = new() { Text = "Create code", AutoSize = true };
    private readonly ComboBox addresses;

    internal ConsolePairDialog(bool administrator, bool paired, ComboBox addresses)
    {
        this.addresses = addresses;
        Text = "Pair console";
        Font = new Font("Segoe UI", 10);
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        ClientSize = new Size(510, 365);
        Padding = new Padding(16);
        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        info.Text =
            "Choose a private LAN address. The first viewer to use your code can reconnect while this desktop is unlocked." +
            (paired ? " This replaces your current viewer." : "") +
            "\n\nControl allows typing, running apps, and clipboard and file transfers." +
            (administrator ? " Administrator privileges are active." : "");
        create.Enabled = addresses.Items.Count > 0;
        var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, AutoSize = true };
        if (!create.Enabled) info.Text = "No private LAN address is available.";
        Controls.Add(code);
        Controls.Add(control);
        Controls.Add(addresses);
        Controls.Add(info);
        Controls.Add(new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 42, Controls = { cancel, create } });
        CancelButton = cancel;
        HostTheme.Apply(this);
    }

    internal async Task<bool> Pair(Form owner, CancellationTokenSource stop)
    {
        using var cert = ShareTrust.Identity(LanPairing.Folder, true);
        var clipboard = new SecretClipboard();
        FormClosing += (_, _) => clipboard.Clear();
        using var timer = new System.Windows.Forms.Timer { Interval = 250 };
        Task? pending = null;
        bool paired = false;
        timer.Tick += (_, _) =>
        {
            if (stop.IsCancellationRequested || pending?.IsCompleted == true) Close();
        };
        create.Click += (_, _) =>
        {
            if (pending != null)
            {
                create.Text = !stop.IsCancellationRequested && clipboard.Copy(Handle, code.Text)
                    ? "Copied" : "Copy failed · Retry";
                return;
            }
            if (addresses.SelectedItem is not IPAddress address || stop.IsCancellationRequested) return;
            var pairing = ConsolePairing.Create(address, cert);
            var access = control.Checked ? ShareAccess.Control : ShareAccess.View;
            var listener = new TcpListener(address, ShareTrust.Port) { ExclusiveAddressUse = true };
            try { listener.Start(2); }
            catch (SocketException)
            {
                listener.Stop();
                info.Text = "Cannot listen on this address. Check TCP port 49322 and try again.";
                return;
            }
            addresses.Enabled = control.Enabled = false;
            info.Text = "In MyRDP choose Add server → Console only. Paste this code within two minutes.\n\n" +
                "Keep it private. Anyone on the LAN with the code can pair for " + (control.Checked ? "control." : "viewing.");
            code.Text = pairing.Code;
            code.Visible = true;
            create.Text = "Copy code";
            stop.CancelAfter(TimeSpan.FromMinutes(2));
            pending = Task.Run(() =>
            {
                try
                {
                    pairing.Serve(listener, cert, access, pin =>
                    {
                        stop.Token.ThrowIfCancellationRequested();
                        if (!DesktopInput.AtConsole || ConsoleHandoff.Availability() != null) throw new OperationCanceledException();
                        LanPairing.Save(address, pin, access);
                        paired = true;
                    }, stop.Token);
                }
                finally { listener.Stop(); }
            });
        };
        timer.Start();
        ShowDialog(owner);
        timer.Stop();
        stop.Cancel();
        if (pending != null)
        {
            try { await pending; }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException or InvalidOperationException) { }
        }
        return paired;
    }
}
