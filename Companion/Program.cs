using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace MyRDP;

internal sealed partial class Companion : Form
{
    [DllImport("wtsapi32.dll", ExactSpelling = true, CharSet = CharSet.Ansi, SetLastError = true)]
    private static extern IntPtr WTSVirtualChannelOpen(IntPtr server, int session, string name);
    [DllImport("wtsapi32.dll", SetLastError = true)]
    private static extern bool WTSVirtualChannelRead(IntPtr channel, uint timeout, [Out] byte[] bytes, int length, out int read);
    [DllImport("wtsapi32.dll", SetLastError = true)]
    private static extern bool WTSVirtualChannelWrite(IntPtr channel, byte[] bytes, int length, out int written);
    [DllImport("wtsapi32.dll")]
    private static extern bool WTSVirtualChannelClose(IntPtr channel);
    [DllImport("wtsapi32.dll")]
    private static extern bool WTSRegisterSessionNotification(IntPtr window, uint flags);
    [DllImport("wtsapi32.dll")]
    private static extern bool WTSUnRegisterSessionNotification(IntPtr window);

    private readonly Label status = new() { Dock = DockStyle.Fill, Text = "Checking this Windows session…" };
    private readonly Button startup = new() { Dock = DockStyle.Bottom, Height = 38 };
    private readonly Button pause = new() { Dock = DockStyle.Bottom, Height = 38, Text = "Pause tools", Enabled = false };
    private static readonly string InstalledPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        ToolWire.CompanionPath);
    private readonly StandbyShortcut shortcut = new(Environment.GetFolderPath(Environment.SpecialFolder.Startup), InstalledPath);
    private CancellationTokenSource? current;
    private readonly bool administrator;
    private bool watching, closing, restart, paused, standbyEnabled;
    private volatile bool standbyGraphics;

    [STAThread]
    private static void Main(string[] args)
    {
        if (args.Length == 3 && args[0] == "--terminal") { ToolTerminal.Open(ToolWire.Folder, args[1], args[2]); return; }
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        if (args.Length == 1 && args[0] is VirtualDisplay.Install or VirtualDisplay.Remove)
        {
            Environment.ExitCode = VirtualDisplay.Setup(args[0] == VirtualDisplay.Install);
            return;
        }
        if (args.Length == 2 && args[0] == ConsoleHandoff.Argument && Guid.TryParseExact(args[1], "N", out var request))
        {
            ConsoleHandoff.ConfirmAndMove(CancellationToken.None, request);
            return;
        }
        ConsoleSetup? remote = null;
        if (args.Length != 0 && args[0] is ConsoleSetup.Install or ConsoleSetup.Listen)
        {
            try
            {
                remote = new ConsoleSetup(args);
                if (!remote.Check(InstalledPath)) return;
                if (args[0] == ConsoleSetup.Install) { remote.Update(InstalledPath); return; }
            }
            catch (Exception) { remote?.Reply("install"); return; }
        }
        bool standby = remote != null || args.Length == 1 && args[0] == StandbyShortcut.Argument;
        bool setup = string.Equals(Path.GetFileName(Application.ExecutablePath), ToolWire.SetupName, StringComparison.OrdinalIgnoreCase);
        using (var single = new Mutex(true, @"Local\MyRDP.Companion", out bool first))
        {
            if (!first)
            {
                remote?.Reply("busy");
                if (!standby) MessageBox.Show(setup
                    ? "Select Stop and close in the running companion, then open this installer again."
                    : "Open MyRDP Companion from the taskbar in this session.", "MyRDP Companion");
                return;
            }
            if (!setup) { Application.Run(new Companion(standby, remote)); return; }
            if (MessageBox.Show("Install or update MyRDP Companion for " + Environment.UserName + " and open it now?\n\n" +
                InstalledPath + "\n\nThis keeps your current standby setting. Tools still require your approval.",
                "MyRDP Companion", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
            try
            {
                new StandbyShortcut("", InstalledPath).InstallCopy(Application.ExecutablePath, allowUpgrade: true);
            }
            catch (Exception ex)
            {
                MessageBox.Show("Could not install MyRDP Companion.\n\n" + ex.Message, "MyRDP Companion");
                return;
            }
        }
        // Release the single-instance lock before starting the installed copy.
        try
        {
            Process.Start(new ProcessStartInfo(InstalledPath) {
                UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(InstalledPath)
            })?.Dispose();
        }
        catch (Exception ex) { MessageBox.Show("Could not open " + InstalledPath + "\n\n" + ex.Message, "MyRDP Companion"); }
    }

    private Companion(bool standby, ConsoleSetup? remote)
    {
        using var identity = WindowsIdentity.GetCurrent();
        administrator = new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        Text = CompanionTitle;
        if (standby) WindowState = FormWindowState.Minimized;
        StartPosition = FormStartPosition.CenterScreen;
        Font = new Font("Segoe UI", 10);
        ClientSize = new Size(500, 455);
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        Padding = new Padding(18);
        var close = new Button { Dock = DockStyle.Bottom, Height = 36, Text = "Stop and close" };
        close.Click += (_, _) => Close();
        startup.Click += (_, _) => ChangeStartup();
        pause.Click += (_, _) =>
        {
            paused = !paused;
            pause.Text = paused ? "Resume standby" : "Pause tools";
            if (paused) SuspendTools("Paused. Approval has been cleared.");
            else { StartSession(); StartLan(); }
        };
        Controls.Add(status);
        Controls.Add(new Label { Dock = DockStyle.Top, Height = 86,
            Text = Environment.MachineName + "   ·   " + Environment.UserName +
                "\nApprove Tools for this session only. Locking or disconnecting clears approval. Each launch needs a separate confirmation." });
        var diagnostics = new CheckBox { Dock = DockStyle.Bottom, Height = 38,
            Text = "Allow graphics checks in standby until I close this app" };
        diagnostics.CheckedChanged += (_, _) => standbyGraphics = diagnostics.Checked;
        Controls.Add(diagnostics);
        AddLanControls();
        var documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        if (Dirt2Settings.HasBackup(documents))
        {
            Height += 38;
            var undo = new Button { Dock = DockStyle.Bottom, Height = 38, Text = "Restore previous DiRT 2 settings…" };
            undo.Click += (_, _) =>
            {
                try
                {
                    var settings = new Dirt2Settings(documents);
                    if (MessageBox.Show(this, "Close DiRT 2 first. Restore the original renderer and display mode from the 0.2.11 backup?",
                        Text, MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
                    foreach (var name in new[] { "dirt2", "dirt2_game" })
                    {
                        var games = Process.GetProcessesByName(name);
                        foreach (var game in games) game.Dispose();
                        if (games.Length > 0) throw new InvalidOperationException("Close DiRT 2 first.");
                    }
                    settings.Restore();
                    undo.Text = "Settings restored";
                    undo.Enabled = false;
                }
                catch (Exception ex) { MessageBox.Show(this, ex.Message, Text); }
            };
            Controls.Add(undo);
        }
        Controls.Add(pause);
        Controls.Add(startup);
        Controls.Add(close);
        HostTheme.Apply(this);
        FormClosing += (_, e) =>
        {
            closing = true;
            SuspendTools("Closing…");
            // Let the LAN worker restore a temporary display layout before exiting.
            e.Cancel = (current != null || lan != null) && e.CloseReason == CloseReason.UserClosing;
        };
        FormClosed += (_, _) => { if (watching) WTSUnRegisterSessionNotification(Handle); };
        Shown += (_, _) =>
        {
            UpdateStartup();
            watching = WTSRegisterSessionNotification(Handle, 0); // NOTIFY_FOR_THIS_SESSION
            if (!watching) { remote?.Reply("listener"); status.Text = "Cannot monitor session locks. Reopen the companion to try again."; return; }
            pause.Enabled = true;
            StartSession();
            StartLan(remote);
        };
    }

    private void UpdateStartup()
    {
        try
        {
            standbyEnabled = shortcut.Enabled;
            startup.Text = standbyEnabled ? "Turn off standby at sign-in" : "Enable standby at sign-in…";
        }
        catch (Exception) { startup.Text = "Check your MyRDP Companion startup shortcut"; startup.Enabled = false; }
    }

    private void ChangeStartup(bool confirmed = false)
    {
        try
        {
            bool enable = !shortcut.Enabled;
            if (enable)
            {
                if (!confirmed && MessageBox.Show(this, "Start minimized when " + Environment.UserName + " signs in to this PC?\n\n" +
                    "MyRDP will keep a copy here and add a shortcut to your Windows Startup folder.\n\n" +
                    InstalledPath + "\n\nThe companion stays on the taskbar " +
                    "and waits for Tools. A paired LAN viewer can reconnect to your unlocked desktop. You can turn this off here.",
                    Text, MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
                shortcut.InstallFrom(Application.ExecutablePath);
            }
            else if (!confirmed) shortcut.Set(false);
            UpdateStartup();
        }
        catch (Exception) { MessageBox.Show(this, "Could not change standby. Check for an older copy or restrictions on Startup.\n\n" + InstalledPath, Text); }
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == 0x0312 && m.WParam == new IntPtr(1)) { PauseLan(); return; }
        if (m.Msg == 0x007e) Interlocked.Increment(ref displayRevision); // WM_DISPLAYCHANGE
        const int sessionChange = 0x02b1;
        if (m.Msg == sessionChange && watching && !closing)
        {
            switch ((int)m.WParam)
            {
                case 6: // logoff
                    SuspendTools("Signing out. Approval cleared.");
                    break;
                case 2: case 4: case 7: // console or remote disconnect, or lock
                    SuspendTools("Session inactive. Approval cleared.", keepListener: true);
                    break;
                case 1: case 3: case 8: // console or remote connect, or unlock
                    SuspendTools("Session changed. Approval cleared.", keepListener: true);
                    StartSession();
                    StartLan();
                    break;
                case 15: // WTS_SESSION_DESKTOP_READY
                    StartLan();
                    break;
            }
        }
        base.WndProc(ref m);
    }

    private void SuspendTools(string message, bool keepListener = false)
    {
        pairing?.Cancel();
        if (keepListener) InterruptLan();
        else StopLan();
        restart = false;
        current?.Cancel();
        status.Text = message;
    }

    private async void StartSession()
    {
        if (paused || closing || !watching || consoleMove != null) return;
        if (current != null) { restart = true; return; }
        if (DesktopInput.AtConsole || !SystemInformation.TerminalServerSession) { status.Text = "Physical console · Use Pair console for direct access."; return; }
        using var request = new CancellationTokenSource();
        current = request;
        try
        {
            status.Text = "Standby · Select Run companion in MyRDP.";
            await ChannelRecovery.Watch(() => Serve(request.Token), message => status.Text = message, request.Token);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception) { status.Text = "Channel stopped. Pause and resume to retry."; }
        finally
        {
            current = null;
            if (closing) Close();
            else if (restart) { restart = false; StartSession(); }
        }
    }

    private bool Confirm(Func<ToolPrompt> create, CancellationToken token) => (bool)Invoke(new Func<bool>(() =>
    {
        if (token.IsCancellationRequested) return false;
        WindowState = FormWindowState.Normal;
        using var dialog = create();
        if (!dialog.Ask(this, token)) return false;
        if (dialog.Remember) ChangeStartup(confirmed: true);
        return !token.IsCancellationRequested;
    }));

    private string Serve(CancellationToken token)
    {
        void ShowStatus(string message) => BeginInvoke(new Action(() => { if (!token.IsCancellationRequested) status.Text = message; }));
        bool Approve()
        {
            bool allowed = Confirm(() => ToolPrompt.Session(administrator, startup.Enabled && !standbyEnabled), token);
            ShowStatus(allowed ? "Tools enabled for this session." : "Standby · Tools declined.");
            return allowed;
        }
        bool RunVerified(string path, string hash)
        {
            using var image = File.OpenRead(path);
            bool terminal = ToolTerminal.IsConsole(image);
            if (!Confirm(() => ToolPrompt.Launch(administrator, path, hash, terminal), token) || token.IsCancellationRequested)
                return false;
            var start = terminal
                ? new ProcessStartInfo(Application.ExecutablePath, $"--terminal {Path.GetFileNameWithoutExtension(path)} {hash}") {
                    WorkingDirectory = Path.GetDirectoryName(Application.ExecutablePath)
                }
                : new ProcessStartInfo(path) { WorkingDirectory = ToolWire.Folder };
            start.UseShellExecute = false;
            using var child = Process.Start(start);
            ShowStatus(terminal ? "Opened terminal for " + path : "Started " + path);
            return child != null;
        }
        var channel = WTSVirtualChannelOpen(IntPtr.Zero, -1, ToolWire.Channel);
        if (channel == IntPtr.Zero) return $"Channel open failed (Windows {Marshal.GetLastWin32Error()}).";
        try
        {
            using var receiver = new ToolReceiver(ToolWire.Folder, Approve, RunVerified, ShowStatus,
                bits => GraphicsProbe.Measure(bits, token), () => standbyGraphics, pin => PairViewer(pin, token),
                DesktopInfo, () => BeginInvoke(new Action(() =>
                {
                    if (closing || token.IsCancellationRequested || !virtualDisplay.Enabled) return;
                    WindowState = FormWindowState.Normal;
                    virtualDisplay.PerformClick();
                })), new PowerShellChannel(minutes => Confirm(() => ToolPrompt.PowerShell(administrator, minutes), token),
                    ShowStatus, token));
            bool ready = false;
            var buffer = new byte[1608];
            while (!token.IsCancellationRequested)
            {
                if (!WTSVirtualChannelRead(channel, 500, buffer, buffer.Length, out int count))
                {
                    int error = Marshal.GetLastWin32Error();
                    if (!ChannelRecovery.IsIdle(error)) return $"Channel read failed (Windows {error}).";
                    count = 0;
                }
                receiver.Expire();
                if (count == 0)
                {
                    if (!ready) ShowStatus("Standby · Select Run companion in MyRDP.");
                    ready = true;
                    token.WaitHandle.WaitOne(20);
                    continue;
                }
                if (token.IsCancellationRequested) break;
                if (!ready) ShowStatus("Connected · Waiting for a Tools request.");
                ready = true;
                var bytes = receiver.Receive(buffer, count);
                if (bytes == null || token.IsCancellationRequested) continue;
                if (!WTSVirtualChannelWrite(channel, bytes, bytes.Length, out int written))
                    return $"Channel write failed (Windows {Marshal.GetLastWin32Error()}).";
                if (written != bytes.Length) return "Incomplete channel reply.";
            }
        }
        finally { WTSVirtualChannelClose(channel); }
        return "Channel stopped.";
    }
}
