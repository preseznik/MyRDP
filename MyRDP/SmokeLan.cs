using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml.Controls;

namespace MyRDP;

public sealed partial class MainWindow
{
    private IPEndPoint? smokeConsole;
    private System.Diagnostics.ProcessStartInfo? smokeWinRmTool;
    private async Task<LanPeer> SmokeWinRm(WinRmSetup setup, Server profile, string? expected)
    {
        if (!App.Smoke || !setup.Https) throw new InvalidOperationException("Missing WinRM fixture.");
        await Task.Delay(350);
        if (setup.Host != "192.168.1.25") return setup.Verify(profile, expected, "connect");
        using var host = ShareTrust.Identity(Path.Combine(App.Folder, "fixture"), false);
        return setup.Verify(profile, expected, "paired|" + profile.Host + "|" + ShareTrust.Pin(host) + (setup.Control ? "|control" : "|view"));
    }

    private IPEndPoint SmokeConsoleEndpoint() => App.Smoke && smokeConsole != null && IPAddress.IsLoopback(smokeConsole.Address)
        ? smokeConsole : throw new InvalidOperationException("Missing loopback fixture.");

    private async Task SmokeConsoleOnly(Action<bool, string> check, Server sample)
    {
        if (!App.Smoke) throw new InvalidOperationException();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        using var host = ShareTrust.Identity(Path.Combine(App.Folder, "fixture"), true);
        using var viewer = ShareTrust.Identity(App.Folder, true);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        smokeConsole = (IPEndPoint)listener.LocalEndpoint;
        var invite = ConsolePairing.Create(IPAddress.Parse("192.168.1.25"), host);
        string? grant = null;
        var serve = Task.Run(() => invite.Serve(listener, host, ShareAccess.Control, pin => grant = pin, limit.Token));
        var adding = Editor(null, false);
        await Task.Delay(350);
        var dialog = currentDialog!;
        var editor = EditorColumn(dialog, 0);
        editor.Children.OfType<ComboBox>().Single().SelectedIndex = 3;
        editor.Children.OfType<TextBox>().First().Text = "Console workstation";
        StackPanel ConsoleFields() => editor.Children.OfType<StackPanel>().Single(s => s.Children.OfType<ComboBox>().Any(c => c.Header?.ToString() == "Console setup"));
        var console = ConsoleFields();
        console.Children.OfType<ComboBox>().Single().SelectedIndex = 1;
        var field = editor.Children.OfType<StackPanel>().SelectMany(s => s.Children.OfType<PasswordBox>())
            .Single(p => p.Header.ToString() == "One-time pairing code");
        field.Password = invite.Code;
        await Task.Delay(250);
        await Capture("console-pair", dialog);
        Invoke(FindButton(dialog, "Save")!);
        await adding.WaitAsync(limit.Token);
        await serve.WaitAsync(limit.Token);
        var saved = Selected!;
        check(grant == ShareTrust.Pin(viewer) && saved.Protocol == Protocol.ConsoleOnly && saved.Port == ShareTrust.Port &&
            PairedConsole(saved) is { ViewOnly: false } && field.Password.Length == 0 &&
            !File.ReadAllText(libraryFile).Contains(invite.Code), "Console-only editor redeems a code over pinned TLS without RDP or saving the code");
        check(ConnectButton.Content.ToString() == "Connect console" && LanButton.Visibility == Microsoft.UI.Xaml.Visibility.Collapsed &&
            CertificateButton.Visibility == Microsoft.UI.Xaml.Visibility.Collapsed && CredentialButton.Visibility == Microsoft.UI.Xaml.Visibility.Collapsed &&
            BrowseButton.Visibility == Microsoft.UI.Xaml.Visibility.Collapsed && WinRmButton.Visibility == Microsoft.UI.Xaml.Visibility.Collapsed,
            "Console only hides all RDP and vault actions");
        StartupCheck.IsChecked = true;
        ToggleStartup(StartupCheck, new Microsoft.UI.Xaml.RoutedEventArgs());
        check(StartupTarget() == saved && Library.Read(libraryFile).Servers.Contains(saved), "Console startup persists without a vault credential");
        await Task.Delay(200);
        await Capture("console-only");
        async Task ServeConsole()
        {
            using var client = await listener.AcceptTcpClientAsync(limit.Token);
            using var tls = new SslStream(client.GetStream(), false, (_, cert, _, _) => ShareTrust.Matches(cert, grant!));
            await tls.AuthenticateAsServerAsync(host, true, SslProtocols.Tls12, false);
            var bytes = new byte[4];
            await tls.ReadExactlyAsync(bytes, limit.Token);
            if (BitConverter.ToInt32(bytes) != ShareMessage.TraceVersion) throw new Exception("Expected console connection");
            await tls.WriteAsync(new byte[] { (byte)ShareAccess.Control }, limit.Token);
            await tls.ReadExactlyAsync(new byte[9], limit.Token);
            using var frame = new Bitmap(640, 480);
            using (var graphics = Graphics.FromImage(frame)) graphics.Clear(Color.Teal);
            using var buffer = new MemoryStream();
            frame.Save(buffer, ImageFormat.Jpeg);
            await tls.WriteAsync(default(StreamHeader).Encode((int)buffer.Length, CaptureSource.DXGI, new CaptureSample()), limit.Token);
            await tls.WriteAsync(buffer.ToArray(), limit.Token);
            await tls.ReadExactlyAsync(new byte[9], limit.Token);
        }
        var fixture = Task.Run(ServeConsole);
        await Connect(saved, true, startup: true).WaitAsync(limit.Token);
        await fixture;
        listener.Stop();
        await Task.Delay(300);
        var tab = ActiveSession!;
        check(tab.Server.Protocol == Protocol.Companion && tab.State.Phase == Phase.Disconnected && sessions.Count == 1 &&
            FindButton((Grid)tab.Tab.Content, "Return to RDP") == null && FindButton(tab.Cell, "Open RDP") == null,
            "Startup reaches the physical console and disconnects without RDP actions");
        Invoke(FindButton(tab.Cell, "Reconnect")!);
        for (int i = 0; i < 95 && (ActiveSession == tab || ActiveSession?.State.Phase != Phase.Failed); i++) await Task.Delay(75);
        check(ActiveSession is { Server.Protocol: Protocol.Companion, State.Phase: Phase.Failed } failed &&
            failed != tab && sessions.Count == 1 && FindButton(failed.Cell, "Open RDP") == null && !dialogOpen,
            "Offline console retries only Companion without a sign-in or RDP fallback");
        await Task.Delay(200);
        await Capture("console-offline");
        CloseSession(ActiveSession!.Tab);
        File.Delete(LanPeer.FileName(App.Folder, saved));
        await Connect(saved, true, startup: true);
        check(StartupTarget() == null && sessions.Count == 0 && !dialogOpen, "Missing pairing disables console startup without switching to RDP");
        Save(saved, remove: true);
        smokeConsole = null;

        var old = sample with { Id = Guid.NewGuid(), Name = "Existing pairing" };
        Save(old);
        LanPeer.FromReply(old, "paired|192.168.1.20|" + ShareTrust.Pin(host) + "|control").Save(App.Folder, old);
        var converting = Editor(old, false, consoleOnly: true);
        await Task.Delay(300);
        Invoke(FindButton(currentDialog!, "Save")!);
        await converting.WaitAsync(limit.Token);
        check(Selected?.Protocol == Protocol.ConsoleOnly && PairedConsole(Selected)?.HostPin == ShareTrust.Pin(host),
            "Changing an existing profile to Console only preserves its verified pairing");
        try { await Connect(old, true); throw new Exception("Stale RDP connection accepted"); }
        catch (InvalidOperationException) { check(sessions.Count == 0, "A stale RDP action cannot reopen a converted connection"); }
        Save(Selected!, remove: true);
        async Task<PasswordBox> FillWinRm(bool update = false)
        {
            await Task.Delay(350);
            dialog = currentDialog!;
            editor = EditorColumn(dialog, 0);
            console = ConsoleFields();
            var method = console.Children.OfType<ComboBox>().Single();
            if (update)
            {
                check(method.SelectedIndex == 2, "Editing a paired console does not request WinRM unless selected");
                method.SelectedIndex = 0;
            }
            var options = console.Children.OfType<StackPanel>().Single();
            var target = options.Children.OfType<TextBox>().Single();
            if (target.Text.Length == 0) target.Text = "192.168.1.25";
            if (update) options.Children.OfType<CheckBox>().Last().IsChecked = true;
            var credentials = (StackPanel)options.Children.OfType<Expander>().Single().Content;
            credentials.Children.OfType<TextBox>().Single().Text = @"OFFICE\viewer";
            var field = credentials.Children.OfType<PasswordBox>().Single();
            field.Password = "fixture-only";
            return field;
        }
        var automatic = Editor(null, false, consoleOnly: true);
        var secret = await FillWinRm();
        editor.Children.OfType<TextBox>().First().Text = "Office workstation";
        await Task.Delay(200);
        await Capture("winrm-setup", dialog);
        Invoke(FindButton(dialog, "Save")!);
        await automatic.WaitAsync(limit.Token);
        saved = Selected!;
        check(saved.Protocol == Protocol.ConsoleOnly && saved.User == "" && PairedConsole(saved) is { ViewOnly: true, Https: true }
            && secret.Password == "" && !File.ReadAllText(libraryFile).Contains("fixture-only")
            && sessions.Count == 0, "WinRM fixture saves a view-only console pairing without a credential or RDP connection");
        var update = Editor(saved, false);
        await FillWinRm(update: true);
        Invoke(FindButton(dialog, "Save")!);
        await update.WaitAsync(limit.Token);
        check(Selected == saved && PairedConsole(saved) is { ViewOnly: false } updated && updated.HostPin == ShareTrust.Pin(host)
            && sessions.Count == 0, "WinRM update retains the pinned host and saves requested control without RDP");
        Save(saved, remove: true);
        var offline = old with { Host = "192.168.1.26" };
        Save(offline);
        preferences.SetStartup(offline);
        SavePreferences();
        var failure = Editor(offline, false, consoleOnly: true);
        secret = await FillWinRm();
        Invoke(FindButton(dialog, "Save")!);
        try { await failure.WaitAsync(limit.Token); throw new Exception("Offline WinRM succeeded"); }
        catch (InvalidOperationException ex) when (ex.Message.Contains("WinRM HTTPS")) { }
        check(Selected?.Protocol == Protocol.ConsoleOnly && PairedConsole(Selected) == null && sessions.Count == 0 &&
            secret.Password.Length == 0 && WorkspacePreferences.Load(preferencesFile).StartupProfile == null,
            "WinRM failure leaves an unpaired console with no RDP startup, sessions or saved password");
        Save(Selected!, remove: true);
        await SmokeWinRmTools(check);
        Populate(sample.Id);
    }

    private async Task SmokeWinRmTools(Action<bool, string> check)
    {
        var saved = new Server { Name = "office.invalid", Host = "192.168.1.25", User = @"OFFICE\viewer" };
        Save(saved);
        preferences.SetStartup(saved);
        SavePreferences();
        await Task.Delay(200);
        await ChooseMenu(Rows.Items.OfType<ListViewItem>().Single(i => ReferenceEquals(i.Tag, saved)), "WinRM tools");
        StackPanel Content() => (StackPanel)((StackPanel)((ScrollViewer)currentDialog!.Content).Content).Children[0];
        RadioButtons Actions() => Content().Children.OfType<RadioButtons>().Single();
        StackPanel Fields() => Content().Children.OfType<StackPanel>().Single();
        check(currentDialog?.DefaultButton == ContentDialogButton.Close && Actions().SelectedIndex == 0 &&
            Fields().Children.OfType<CheckBox>().Last() is { IsChecked: true, IsEnabled: false },
            "Direct RDP menu offers WinRM with an explicit account and trusted HTTPS for an IP");
        await Capture("winrm-tools", currentDialog);
        Invoke(FindButton(currentDialog!, "Use " + saved.Name)!);
        await Task.Delay(200);
        check(Fields().Children.OfType<TextBox>().Single().Text == saved.Name &&
            Fields().Children.OfType<CheckBox>().First() is { IsChecked: false, IsEnabled: true },
            "Selecting the saved DNS name offers Kerberos");
        currentDialog!.Hide();
        await Task.Delay(300);
        check(smokeWinRmTool == null && PairedConsole(saved) == null, "Cancelling WinRM tools does not launch a process or pair");
        foreach (var action in new[] { WinRmAction.PowerShell, WinRmAction.Updates, WinRmAction.Restart })
        {
            var open = WinRmTools(saved);
            await Task.Delay(300);
            Actions().SelectedIndex = (int)action;
            Invoke(FindButton(currentDialog!, "Continue")!);
            await open.WaitAsync(TimeSpan.FromSeconds(4));
            check(smokeWinRmTool?.Environment["MYRDP_ACTION"] == action.ToString() &&
                smokeWinRmTool.Environment["MYRDP_HOST"] == saved.Host && smokeWinRmTool.Environment["MYRDP_PROMPT"] == "1",
                "WinRM routes " + action + " to the selected RDP computer");
        }
        smokeWinRmTool = null;
        var setup = WinRmTools(saved);
        await Task.Delay(300);
        Actions().SelectedIndex = (int)WinRmAction.Console;
        var account = (StackPanel)Fields().Children.OfType<Expander>().Single().Content;
        account.Children.OfType<TextBox>().Single().Text = saved.User;
        var secret = account.Children.OfType<PasswordBox>().Single();
        secret.Password = "fixture-only";
        Invoke(FindButton(currentDialog!, "Continue")!);
        for (int i = 0; i < 80 && currentDialog?.Title.ToString() != "Console paired"; i++) await Task.Delay(50);
        check(currentDialog?.Title.ToString() == "Console paired" && PairedConsole(saved) is { ViewOnly: true },
            "WinRM pairs a view-only console with the existing RDP profile");
        currentDialog!.Hide();
        await setup.WaitAsync(TimeSpan.FromSeconds(4));
        check(Selected == saved && Library.Read(libraryFile).Servers.Contains(saved) &&
            WorkspacePreferences.Load(preferencesFile).OpensAtStartup(saved) && secret.Password == "" && sessions.Count == 0,
            "Closing setup clears the password and preserves RDP and startup without connecting");
        Save(saved, remove: true);
    }

    // Private desktop fixture. Only generated frames and disposable identities.
    private async Task SmokeProfileDefaults(Action<bool, string> check, Server sample)
    {
        if (!App.Smoke) throw new InvalidOperationException();
        LanPeer.FromReply(sample, "paired|192.168.1.20|" + new string('A', 64) + "|control").Save(App.Folder, sample);
        DisplaySelection();
        check(LanButton.Content.ToString() == "Connect console" && LanButton.Background == accentFill &&
            ConnectButton.Background != accentFill, "Paired host highlights Connect console without changing the configured default");
        await Task.Delay(200);
        await Capture("console-highlight");
        var editing = Editor(sample, false);
        await Task.Delay(350);
        var dialog = currentDialog!;
        var scroll = (ScrollViewer)dialog.Content;
        var editor = EditorColumn(dialog, 1);
        var section = editor.Children.OfType<Expander>()
            .Single(e => e.Header.ToString() == "Display and LAN defaults");
        section.IsExpanded = true;
        var panel = (StackPanel)section.Content;
        panel.Children.OfType<ComboBox>().Single().SelectedIndex = (int)DesktopMode.Fixed1080;
        var lan = panel.Children.OfType<StackPanel>().Single();
        lan.Children.OfType<CheckBox>().First().IsChecked = true;
        lan.Children.OfType<ComboBox>().Single().SelectedIndex = (int)StreamPreset.Balanced;
        await Task.Delay(350);
        scroll.ChangeView(null, scroll.ScrollableHeight, null, true);
        await Task.Delay(150);
        await Capture("profile-defaults", dialog);
        Invoke(FindButton(dialog, "Save")!);
        await editing;
        check(WorkspacePreferences.Load(preferencesFile).For(sample) is
            { PreferLan: true, Display: DesktopMode.Fixed1080, Preset: StreamPreset.Balanced } &&
            ConnectButton.Content.ToString() == "Connect console" && LanButton.Content.ToString() == "Connect with RDP",
            "Paired profile remembers display and stream defaults and keeps RDP available");
        File.Delete(LanPeer.FileName(App.Folder, sample));
        check(!LanFirst(sample), "Missing pairing disables the LAN preference");
        SaveDefaults(sample, new());
    }

    private async Task SmokeLanViewer(Action<bool, string> check, bool control, bool oldStream = false)
    {
        if (!App.Smoke) throw new InvalidOperationException();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var identity = ShareTrust.Identity(App.Folder, true);
        using var host = ShareTrust.Identity(Path.Combine(App.Folder, "fixture"), true);
        string viewerPin = ShareTrust.Pin(identity);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var saved = Selected!;
        var profile = new Server { Id = saved.Id, Name = "LAN fixture", Host = "127.0.0.1", Port = ((IPEndPoint)listener.LocalEndpoint).Port,
            Protocol = Protocol.Companion, DesktopPin = ShareTrust.Pin(host), ViewOnly = !control };
        byte[] Frame(Color color)
        {
            using var bitmap = new Bitmap(800, 450);
            using var graphics = Graphics.FromImage(bitmap);
            graphics.Clear(Color.FromArgb(21, 33, 54));
            using var fill = new SolidBrush(color);
            graphics.FillRectangle(fill, 100, 95, 600, 260);
            using var font = new Font("Segoe UI", 32, GraphicsUnit.Pixel);
            using var format = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            graphics.DrawString("MyRDP    /    LAN test", font, Brushes.White, new RectangleF(0, 0, 800, 450), format);
            using var data = new MemoryStream();
            bitmap.Save(data, ImageFormat.Jpeg);
            return data.ToArray();
        }
        byte[] first = Frame(Color.DarkSlateBlue), second = Frame(Color.Teal);
        byte[] CursorOnly()
        {
            using var bitmap = new Bitmap(800, 450);
            using (var graphics = Graphics.FromImage(bitmap))
            {
                graphics.Clear(Color.Black);
                graphics.FillPolygon(Brushes.White, new Point[] { new(308, 4), new(308, 22), new(320, 16) });
            }
            using var data = new MemoryStream();
            bitmap.Save(data, ImageFormat.Jpeg);
            return data.ToArray();
        }
        var stop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var move = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var consoleReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var retryCapture = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var dropOutput = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var restoreOutput = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var shortcut = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var windowKeys = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var switched = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sendVideo = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sendBlank = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        string? sample = Environment.GetEnvironmentVariable("MYRDP_TEST_VIDEO");
        async Task Stream(ShareAccess access)
        {
            async Task<SslStream> Connect()
            {
                var socket = await listener.AcceptSocketAsync(limit.Token);
                var tls = new SslStream(new NetworkStream(socket, true), false, (_, cert, _, _) => ShareTrust.Matches(cert, viewerPin));
                await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions {
                    ServerCertificate = host, ClientCertificateRequired = true, EnabledSslProtocols = SslProtocols.Tls12
                }, limit.Token);
                return tls;
            }
            byte[] data = new byte[9];
            int protocol = control ? ShareMessage.TraceVersion : oldStream ? ShareMessage.StreamVersion : ShareMessage.Version;
            foreach (int previous in new[] { ShareMessage.TraceVersion, ShareMessage.CaptureVersion, ShareMessage.StreamVersion })
            {
                if (previous == protocol) break;
                using var legacy = await Connect();
                await legacy.ReadExactlyAsync(data.AsMemory(0, 4), limit.Token);
                if (BitConverter.ToInt32(data) != previous) throw new InvalidDataException();
            }
            using var ssl = await Connect();
            await ssl.ReadExactlyAsync(data.AsMemory(0, 4), limit.Token);
            if (BitConverter.ToInt32(data) != protocol) throw new InvalidDataException();
            if (access == ShareAccess.Switching)
            {
                await ssl.WriteAsync(new byte[] { (byte)access }, limit.Token);
                return;
            }
            if (access == ShareAccess.Control) await consoleReady.Task.WaitAsync(limit.Token);
            await ssl.WriteAsync(new byte[] { (byte)access }, limit.Token);
            var sampleInfo = new CaptureSample { Width = 2560, Height = 1440, Monitors = 1,
                Flags = access == ShareAccess.Control ? CaptureFlags.Console : CaptureFlags.RemoteFlag,
                Raw = PictureState.Visible, Scaled = PictureState.Visible, Milliseconds = 14 };
            if (access == ShareAccess.Control)
            {
                var black = CursorOnly();
                var blankInfo = sampleInfo;
                blankInfo.Raw = blankInfo.Scaled = PictureState.Blank;
                blankInfo.Stage = CaptureStage.DuplicateOutput;
                blankInfo.Error = unchecked((int)0x887A0026);
                blankInfo.Failures = 3;
                do
                {
                    await ssl.ReadExactlyAsync(data, limit.Token);
                    if (data[0] == (byte)ShareEvent.Release) continue;
                    if (data.SequenceEqual(new ShareMessage(ShareEvent.WakeDisplay).Encode()))
                    {
                        retryCapture.SetResult();
                        break;
                    }
                    if (data[0] != 0) throw new InvalidDataException();
                    await ssl.WriteAsync(default(StreamHeader).Encode(black.Length, CaptureSource.GDI, blankInfo), limit.Token);
                    await ssl.WriteAsync(black, limit.Token);
                    blankInfo.Stage = CaptureStage.None;
                    blankInfo.Error = blankInfo.Failures = 0;
                    await Task.Delay(80, limit.Token);
                } while (true);
                sampleInfo.Flags |= CaptureFlags.WakeRequested | CaptureFlags.WakeAccepted;
            }
            foreach (var frame in new[] { first, second })
            {
                if (access == ShareAccess.RdpControl && frame == second)
                {
                    await ssl.ReadExactlyAsync(data, limit.Token);
                    if (!data.SequenceEqual(new ShareMessage(ShareEvent.RequestConsole).Encode()))
                        throw new InvalidDataException("Expected one request for host confirmation after the first picture.");
                }
                do { await ssl.ReadExactlyAsync(data, limit.Token); } while (data[0] == (byte)ShareEvent.Release);
                var options = oldStream ? StreamOptions.Fast | StreamOptions.Hardware : StreamOptions.None;
                if (data[0] != 0 || !control && !data.SequenceEqual(new ShareMessage(ShareEvent.Frame, (int)options).Encode()))
                    throw new InvalidDataException("Unexpected LAN frame request.");
                await ssl.WriteAsync(control ? default(StreamHeader).Encode(frame.Length, CaptureSource.GDI, sampleInfo) :
                    oldStream ? default(StreamHeader).Encode(frame.Length) : BitConverter.GetBytes(frame.Length), limit.Token);
                await ssl.WriteAsync(frame, limit.Token);
                sampleInfo.Flags &= ~(CaptureFlags.WakeRequested | CaptureFlags.WakeAccepted);
            }
            if (access == ShareAccess.RdpControl)
            {
                foreach (var kind in new[] { ShareEvent.KeyDown, ShareEvent.KeyUp })
                {
                    do { await ssl.ReadExactlyAsync(data, limit.Token); } while (data[0] == (byte)ShareEvent.Frame);
                    if (!data.SequenceEqual(new ShareMessage(kind, 0x5B, 1).Encode())) throw new InvalidDataException();
                }
                shortcut.SetResult();
                await move.Task.WaitAsync(limit.Token);
                await ssl.WriteAsync(BitConverter.GetBytes(ShareMessage.MovingToConsole), limit.Token);
                return;
            }
            if (control)
            {
                async Task<bool> ReadCredit()
                {
                    do { await ssl.ReadExactlyAsync(data, limit.Token); } while (data[0] == (byte)ShareEvent.Release);
                    if (data[0] != 0) throw new InvalidDataException();
                    return (data[1] & (int)StreamOptions.Hardware) != 0;
                }
                await dropOutput.Task.WaitAsync(limit.Token);
                var black = CursorOnly();
                var lost = sampleInfo;
                lost.Raw = lost.Scaled = PictureState.Blank;
                lost.Stage = CaptureStage.FindOutput;
                lost.Error = (int)OutputProblem.NoActiveTarget;
                lost.Failures = 1;
                do
                {
                    await ReadCredit();
                    await ssl.WriteAsync(default(StreamHeader).Encode(black.Length, CaptureSource.GDI, lost), limit.Token);
                    await ssl.WriteAsync(black, limit.Token);
                    lost.Stage = CaptureStage.None;
                    lost.Error = lost.Failures = 0;
                    await Task.Delay(80, limit.Token);
                } while (!restoreOutput.Task.IsCompleted);
                await ReadCredit();
                var restored = sampleInfo;
                restored.Flags |= CaptureFlags.DisplayChanged | CaptureFlags.Opened;
                await ssl.WriteAsync(default(StreamHeader).Encode(first.Length, CaptureSource.DXGI, restored), limit.Token);
                await ssl.WriteAsync(first, limit.Token);
                bool hardware = await ReadCredit();
                async Task Expect(params ShareMessage[] packets)
                {
                    foreach (var expected in packets)
                    {
                        await ssl.ReadExactlyAsync(data, limit.Token);
                        if (!data.SequenceEqual(expected.Encode()))
                            throw new InvalidDataException($"Console expected {expected.Kind} {expected.A}, got {(ShareEvent)data[0]} {BitConverter.ToInt32(data, 1)}.");
                    }
                }
                ShareMessage[] tabs = [
                    new(ShareEvent.KeyDown, 15), new(ShareEvent.KeyUp, 15),
                    new(ShareEvent.KeyDown, 0x2a), new(ShareEvent.KeyDown, 15),
                    new(ShareEvent.KeyUp, 15), new(ShareEvent.KeyUp, 0x2a),
                    new(ShareEvent.KeyDown, 0x1d), new(ShareEvent.KeyDown, 15),
                    new(ShareEvent.KeyUp, 15), new(ShareEvent.KeyUp, 0x1d)
                ];
                await Expect(tabs);
                await Expect(
                    new(ShareEvent.KeyDown, 0x38), new(ShareEvent.KeyDown, 15), new(ShareEvent.KeyUp, 15),
                    new(ShareEvent.KeyUp, 0x38),
                    new(ShareEvent.KeyDown, 0x5C, 1), new(ShareEvent.KeyDown, 15), new(ShareEvent.KeyUp, 15),
                    new(ShareEvent.KeyUp, 0x5C, 1));
                foreach (var op in new[] { TransferOp.Copy, TransferOp.Paste })
                {
                    if (op == TransferOp.Paste)
                        await Expect(new(ShareEvent.KeyDown, 0x1d), new(ShareEvent.KeyDown, 0x2f),
                            new(ShareEvent.KeyUp, 0x2f), new(ShareEvent.KeyUp, 0x1d));
                    var payload = op == TransferOp.Copy ? Array.Empty<byte>() : ConsoleTransfer.EncodeText("Paste fixture");
                    await Expect(new(ShareEvent.KeyDown, 0x1d), new(ShareEvent.Transfer, (int)op, payload.Length));
                    var actual = new byte[payload.Length];
                    await ssl.ReadExactlyAsync(actual, limit.Token);
                    if (!actual.SequenceEqual(payload)) throw new InvalidDataException("Incorrect paste payload");
                    await Expect(new ShareMessage(ShareEvent.KeyUp, 0x1d));
                    await ssl.WriteAsync(BitConverter.GetBytes(ShareMessage.TransferReply), limit.Token);
                    await ssl.WriteAsync(BitConverter.GetBytes(1), limit.Token);
                    await ssl.WriteAsync(new byte[] { op == TransferOp.Copy ? ConsoleTransfer.Unchanged : ConsoleTransfer.Done }, limit.Token);
                    await ssl.WriteAsync(default(StreamHeader).Encode(0, CaptureSource.DXGI, restored), limit.Token);
                    hardware = await ReadCredit();
                }
                await Expect(new(ShareEvent.KeyDown, 0x1d), new(ShareEvent.KeyDown, 0x38),
                    new(ShareEvent.KeyUp, 0x38), new(ShareEvent.Release));
                windowKeys.SetResult();
                await Expect(tabs);
                await Expect(
                    new(ShareEvent.KeyDown, 0x38), new(ShareEvent.KeyDown, 15), new(ShareEvent.KeyUp, 15),
                    new(ShareEvent.KeyUp, 0x38), new(ShareEvent.Release),
                    new(ShareEvent.KeyDown, 0x5B, 1), new(ShareEvent.KeyDown, 15), new(ShareEvent.KeyUp, 15),
                    new(ShareEvent.KeyUp, 0x5B, 1));
                switched.SetResult();
                if (sample == null) { await stop.Task.WaitAsync(limit.Token); return; }
                await sendVideo.Task.WaitAsync(limit.Token);
                while (!hardware)
                {
                    await ssl.WriteAsync(default(StreamHeader).Encode(0, CaptureSource.GDI, sampleInfo), limit.Token);
                    hardware = await ReadCredit();
                }
                var frame = File.ReadAllBytes(sample);
                await ssl.WriteAsync(new StreamHeader(1280, 720, 0).Encode(frame.Length, CaptureSource.GDI, sampleInfo), limit.Token);
                await ssl.WriteAsync(frame, limit.Token);
                await sendBlank.Task.WaitAsync(limit.Token);
                if (!await ReadCredit()) throw new InvalidDataException();
                var blank = File.ReadAllBytes(Path.ChangeExtension(sample, ".black"));
                await ssl.WriteAsync(new StreamHeader(1280, 720, 0).Encode(blank.Length, CaptureSource.GDI, sampleInfo), limit.Token);
                await ssl.WriteAsync(blank, limit.Token);
                while (await ReadCredit())
                {
                    await Task.Delay(20, limit.Token);
                    await ssl.WriteAsync(new StreamHeader(1280, 720, 0).Encode(0, CaptureSource.GDI, sampleInfo), limit.Token);
                }
                if (data[1] != 0) throw new InvalidDataException("Expected 30 fps recovery");
                await ssl.WriteAsync(default(StreamHeader).Encode(second.Length, CaptureSource.GDI, sampleInfo), limit.Token);
                await ssl.WriteAsync(second, limit.Token);
            }
            await stop.Task.WaitAsync(limit.Token);
        }
        var fixture = Task.Run(async () =>
        {
            if (control)
            {
                await Stream(ShareAccess.RdpControl);
                await Stream(ShareAccess.Switching);
            }
            await Stream(control ? ShareAccess.Control : ShareAccess.View);
        });
        var rdp = new Live(saved, true) { State = new(Phase.Connected, "Simulated RDP session") };
        if (control)
        {
            rdp.Tab.Content = Label("Simulated RDP session");
            sessions.Add(rdp.Tab, rdp);
            Tabs.TabItems.Add(rdp.Tab);
        }
        if (!control) SaveDefaults(saved, new ConnectionDefaults(Gamepad: true).Select(StreamPreset.Gaming));
        var session = OpenSession(profile, null, pairedProfile: saved, handoffFrom: control ? rdp : null);
        for (int i = 0; i < 80 && !fixture.IsFaulted && !session.IsCompleted; ++i)
        {
            if (ActiveSession?.Surface is SharedSurface { Snapshot: { } latest } && latest.SequenceEqual(second)) break;
            await Task.Delay(75);
        }
        if (fixture.IsFaulted) await fixture;
        var live = ActiveSession!;
        check(live is { Surface: SharedSurface { Snapshot: { } picture }, State.Phase: Phase.Connected } &&
            picture.SequenceEqual(second) && live.Indicator.Text.StartsWith(control ? "RDP session · " : "Physical console · View only") && !dialogOpen,
            "Mutually authenticated viewer draws two synthetic frames with no host prompt · " + (control ? "control" : "view"));
        if (control)
        {
            Invoke(FindButton((Microsoft.UI.Xaml.Controls.Grid)live.Tab.Content, "Win")!);
            await shortcut.Task.WaitAsync(limit.Token);
            check(true, "LAN Win button sends balanced extended scan codes to the loopback sink");
        }
        await Capture(control ? "lan-control" : oldStream ? "lan-older" : "lan-desktop");
        var desktop = (SharedSurface)live.Surface!;
        if (!control)
        {
            check(!desktop.FocusForControl(), "A view-only console cannot capture Tab");
            check(desktop.Fast == oldStream && desktop.Hardware == oldStream && !desktop.Gamepad &&
                preferences.For(saved).Gamepad, "Saved stream options respect legacy and view-only limits");
            SaveDefaults(saved, new());
        }
        check(desktop.Legacy == (!control && !oldStream) && desktop.Statistics.Contains("JPEG") &&
            (control ? desktop.Statistics.Contains($"Companion {StreamHeader.Build.ToString(3)}") :
                desktop.Statistics.Contains("update on host")), "LAN reports the running version or flags an older Companion");
        if (control)
        {
            check(sessions.Count == 2 && !rdp.Stop.IsCancellationRequested, "Keep RDP until a confirmed console picture");
            move.SetResult();
            for (int i = 0; i < 50 && live.State.Phase == Phase.Connected; ++i) await Task.Delay(50);
            check(live is { Surface: SharedSurface { Snapshot: null, CanControl: false }, State.Phase: Phase.Reconnecting },
                "Authenticated move clears the RDP frame and releases control");
            check(ActiveSession == rdp, "Move opens the matching RDP tab for Windows confirmation");
            for (int i = 0; i < 80 && !live.Indicator.Text.Contains("Retrying"); ++i) await Task.Delay(50);
            check(live.Indicator.Text.Contains("Companion is waiting") && live.State.Phase == Phase.Reconnecting,
                "Console move displays authenticated host status while retrying");
            Tabs.SelectedItem = live.Tab;
            await Task.Delay(200);
            await Capture("lan-moving");
            Tabs.SelectedItem = rdp.Tab;
            rdp.State = new(Phase.Disconnected, "Simulated RDP disconnect");
            consoleReady.SetResult();
            // Closing the previous tab is queued after the connected report.
            for (int i = 0; i < 90 && !fixture.IsFaulted &&
                (live.State.Phase == Phase.Reconnecting || live.State.Phase == Phase.Connected && !rdp.Stop.IsCancellationRequested); ++i)
                await Task.Delay(50);
            if (fixture.IsFaulted) await fixture;
            check(live is { Surface: SharedSurface { Snapshot: not null, AtConsole: true, CanControl: true }, State.Phase: Phase.Connected }
                && live.Indicator.Text.StartsWith("Physical console · ") && ActiveSession == live && sessions.Count == 1 && rdp.Stop.IsCancellationRequested,
                "Same LAN tab reauthenticates and displays a simulated physical console");
            for (int i = 0; i < 80 && !live.Indicator.Text.Contains("retrying capture") && !fixture.IsFaulted; i++) await Task.Delay(50);
            if (fixture.IsFaulted) await fixture;
            check(live.Indicator.Text.Contains("retrying capture") && desktop.Statistics.Contains("GDI"),
                "Cursor-only JPEG after console switch is reported even while frames keep arriving");
            await Capture("lan-blank");
            Invoke(FindButton((Microsoft.UI.Xaml.Controls.Grid)live.Tab.Content, "Stream")!);
            await Task.Delay(350);
            check(currentDialog?.SecondaryButtonText == "Wake display" && !retryCapture.Task.IsCompleted,
                "A sustained black console offers display wake only on request");
            await Capture("lan-retry", currentDialog);
            Invoke(FindButton(currentDialog!, "Wake display")!);
            await retryCapture.Task.WaitAsync(limit.Token);
            for (int i = 0; i < 60 && desktop.Snapshot?.SequenceEqual(second) != true && !fixture.IsFaulted; i++) await Task.Delay(50);
            if (fixture.IsFaulted) await fixture;
            check(desktop.Snapshot?.SequenceEqual(second) == true && desktop.Statistics.Contains("GDI") &&
                !desktop.Statistics.Contains("Black picture"), "Recovered console JPEG clears the warning in the same LAN tab");
            await Task.Delay(350);
            await Capture("lan-console");
            var panel = (Microsoft.UI.Xaml.Controls.Grid)live.Tab.Content;
            Invoke(FindButton(panel, "Gamepad")!);
            check(desktop.Gamepad && !desktop.Sound && !desktop.Fast && !desktop.Hardware, "Quick gamepad toggle preserves stream settings");
            Invoke(FindButton(panel, "Gamepad")!);
            Invoke(FindButton(panel, "Sound")!);
            check(desktop.Sound && !desktop.Gamepad, "Quick sound toggle is independent of gamepad mapping");
            Invoke(FindButton(panel, "Sound")!);
            dropOutput.SetResult();
            for (int i = 0; i < 80 && !live.Indicator.Text.Contains("No active display") && !fixture.IsFaulted; i++) await Task.Delay(50);
            if (fixture.IsFaulted) await fixture;
            var advice = live.Cell.Children.OfType<Microsoft.UI.Xaml.Controls.TextBlock>().Single(t => t.Text.Contains("choose Virtual display"));
            check(advice.Visibility == Microsoft.UI.Xaml.Visibility.Visible && !desktop.CanWakeDisplay &&
                FindButton(panel, "Return to RDP")?.Visibility == Microsoft.UI.Xaml.Visibility.Visible,
                "Loss of the display after a visible frame explains how to restore it and keeps Return to RDP");
            await Capture("lan-no-display");
            restoreOutput.SetResult();
            for (int i = 0; i < 60 && desktop.Snapshot?.SequenceEqual(first) != true && !fixture.IsFaulted; i++) await Task.Delay(50);
            if (fixture.IsFaulted) await fixture;
            check(desktop.Snapshot?.SequenceEqual(first) == true && desktop.Statistics.Contains("DXGI") &&
                advice.Visibility == Microsoft.UI.Xaml.Visibility.Collapsed && !live.Indicator.Text.Contains("No active display"),
                "Same-size display return clears the warning and restores the LAN picture without reconnecting");
            await Capture("lan-display-restored");
            Invoke(FindButton(panel, "Stream")!);
            await Task.Delay(350);
            check(currentDialog?.Title.ToString() == "LAN stream" && !desktop.Fast && !desktop.Hardware && !desktop.Sound && !desktop.Gamepad,
                "LAN begins in JPEG at 30 fps with audio and controller off");
            var streamOptions = (Microsoft.UI.Xaml.Controls.StackPanel)((Microsoft.UI.Xaml.Controls.ScrollViewer)currentDialog!.Content).Content;
            var picker = (Microsoft.UI.Xaml.Controls.StackPanel)streamOptions.Children[0];
            var preset = picker.Children.OfType<Microsoft.UI.Xaml.Controls.ComboBox>().Single();
            var fields = picker.Children.OfType<Microsoft.UI.Xaml.Controls.CheckBox>().ToArray();
            preset.SelectedIndex = (int)StreamPreset.Gaming;
            check(fields[0].IsChecked == true && fields[1].IsChecked == true && fields[2].IsChecked == false,
                "Gaming enables H.264 and 60 fps without enabling sound");
            await Task.Delay(150);
            await Capture("lan-stream", currentDialog);
            if (sample != null)
            {
                fields.Last().IsChecked = true;
            }
            else preset.SelectedIndex = (int)StreamPreset.Desktop;
            Invoke(FindButton(currentDialog!, "Apply")!);
            await Task.Delay(350);
            var other = new Live(saved, true);
            sessions.Add(other.Tab, other);
            Tabs.TabItems.Add(other.Tab);
            Invoke(FindButton(panel, "Clipboard & files")!);
            await Task.Delay(350);
            check(currentDialog?.Title.ToString() == "Clipboard & files" && !desktop.ClipboardEnabled &&
                FindButton(currentDialog!, "Receive copied files") != null && FindButton(currentDialog!, "Send files…") != null,
                "Console offers manual transfers with clipboard shortcuts off by default");
            var transferPanel = (Microsoft.UI.Xaml.Controls.StackPanel)((Microsoft.UI.Xaml.Controls.ScrollViewer)currentDialog!.Content).Content;
            var optionsPanel = (Microsoft.UI.Xaml.Controls.StackPanel)transferPanel.Children[0];
            ((Microsoft.UI.Xaml.Controls.CheckBox)optionsPanel.Children[0]).IsChecked = true;
            uint clipboardSequence = 1;
            desktop.ClipboardSequence = () => clipboardSequence;
            desktop.ReadClipboard = _ => ConsoleTransfer.EncodeText("Paste fixture");
            await Capture("lan-transfers", currentDialog);
            Invoke(FindButton(currentDialog!, "Close")!);
            await Task.Delay(350);
            check(desktop.ClipboardEnabled && desktop.FocusForControl(), "Windowed console accepts keyboard focus");
            await CheckTab();
            Switch((int)System.Windows.Forms.Keys.LMenu);
            Switch((int)System.Windows.Forms.Keys.RWin);
            foreach (var (vk, scan, outcome) in new[] { (67, 0x2e, "No new copy"), (86, 0x2f, "Paste sent") })
            {
                if (vk == 86)
                {
                    // No new local data. Paste remotely without sharing the old local clipboard.
                    PostConsoleKey(17, 0x1d, false);
                    PostConsoleKey(vk, scan, false);
                    PostConsoleKey(vk, scan, true);
                    PostConsoleKey(17, 0x1d, true);
                    await Task.Delay(150);
                    clipboardSequence++;
                }
                PostConsoleKey(17, 0x1d, false);
                PostConsoleKey(vk, scan, false);
                PostConsoleKey(vk, scan, true);
                PostConsoleKey(17, 0x1d, true);
                for (int i = 0; i < 50 && !live.Indicator.Text.Contains(outcome) && !fixture.IsFaulted; i++) await Task.Delay(50);
                if (fixture.IsFaulted) await fixture;
                check(live.Indicator.Text.Contains(outcome), $"Console Ctrl+{(char)vk} reaches the paired peer before Ctrl release");
            }
            PostConsoleKey(17, 0x1d, false);
            await Task.Delay(100);
            desktop.SendShortcut((int)System.Windows.Forms.Keys.LMenu, false);
            desktop.SendShortcut((int)System.Windows.Forms.Keys.LMenu, true);
            PostConsoleKey(17, 0x1d, true);
            await Task.WhenAny(fixture, windowKeys.Task).WaitAsync(limit.Token);
            if (fixture.IsFaulted) await fixture;
            check(!live.Indicator.Text.Contains("Remote input"), "Ctrl+Alt alone returns windowed Tab navigation to the viewer");
            var fullButton = FindButton(panel, "Full screen")!;
            fullButton.Focus(Microsoft.UI.Xaml.FocusState.Programmatic);
            await Task.Delay(150);
            Invoke(fullButton);
            await Task.Delay(150);
            if (fixture.IsFaulted) await fixture;
            check(live.Cell.Parent == Root && live.Cell.ActualWidth >= Root.ActualWidth - 1 && live.Cell.Background != null,
                $"LAN picture expands beyond tab chrome ({live.State.Phase}, {live.Cell.ActualWidth}/{Root.ActualWidth})");
            await Capture("lan-fullscreen");
            void PostConsoleKey(int key, int scan, bool up)
            {
                var target = GetFocus();
                if (target == 0) target = Hwnd;
                GetWindowThreadProcessId(target, out uint pid);
                int flags = (scan << 16) | 1 | (up ? unchecked((int)0xc0000000) : 0);
                if (pid != Environment.ProcessId || !PostMessageW(target, up ? 0x101u : 0x100u, key, flags))
                    throw new InvalidOperationException("Expected a MyRDP test window.");
            }
            async Task CheckTab()
            {
                PostConsoleKey(9, 15, false);
                PostConsoleKey(9, 15, true);
                PostConsoleKey(16, 0x2a, false);
                PostConsoleKey(9, 15, false);
                PostConsoleKey(9, 15, true);
                PostConsoleKey(16, 0x2a, true);
                PostConsoleKey(17, 0x1d, false);
                PostConsoleKey(9, 15, false);
                PostConsoleKey(9, 15, true);
                PostConsoleKey(17, 0x1d, true);
                await Task.Delay(250);
                if (fixture.IsFaulted) await fixture;
                check(live.Indicator.Text.Contains("Remote input") && ActiveSession == live && ReferenceEquals(Tabs.SelectedItem, live.Tab) &&
                    sessions.ContainsKey(other.Tab), "Tab, Shift+Tab and Ctrl+Tab keep the current MyRDP tab selected");
            }
            await CheckTab();
            void Switch(int modifier)
            {
                desktop.SendShortcut(modifier, false);
                desktop.SendShortcut(9, false);
                desktop.SendShortcut(9, true);
                desktop.SendShortcut(modifier, true);
            }
            Switch((int)System.Windows.Forms.Keys.LMenu);
            desktop.WindowActive(false);
            Switch((int)System.Windows.Forms.Keys.RWin); // must be ignored
            check(live.Cell.Parent == Root && !live.Indicator.Text.Contains("Remote input"),
                "Losing focus suspends console input without leaving full screen");
            desktop.WindowActive(true);
            check(live.Cell.Parent == Root && live.Indicator.Text.Contains("Remote input"),
                "Returning to the full-screen console restores input");
            Switch((int)System.Windows.Forms.Keys.LWin);
            await Task.WhenAny(fixture, switched.Task).WaitAsync(limit.Token);
            if (fixture.IsFaulted) await fixture;
            check(switched.Task.IsCompletedSuccessfully, "LAN peer receives balanced Tab, Shift+Tab, Alt+Tab and Win+Tab in both modes");
            Invoke(FindButton(live.Cell, "Show controls")!);
            await Task.Delay(150);
            await Capture("lan-overlay");
            Invoke(FindButton(live.Cell, "Exit full screen")!);
            await Task.Delay(150);
            check(live.Cell.Parent == panel && live.State.Phase == Phase.Connected, "Release restores the LAN tab without reconnecting");
            CloseSession(other.Tab);
            desktop.WindowActive(false);
            desktop.WindowActive(true);
            check(live.Cell.Parent == panel && !live.Indicator.Text.Contains("Remote input"),
                "Explicit exit stays windowed and leaves input local on activation");
            if (sample != null)
            {
                sendVideo.SetResult();
                for (int i = 0; i < 80 && desktop.Preview?.PixelWidth != 1280 && !fixture.IsFaulted; ++i) await Task.Delay(50);
                if (fixture.IsFaulted) await fixture;
                var pictureBuffer = desktop.Preview!.PixelBuffer.AsStream();
                using (pictureBuffer)
                {
                    var pixel = new byte[4];
                    pictureBuffer.ReadExactly(pixel);
                    check(desktop.Preview.PixelWidth == 1280 && desktop.Statistics.Contains("H.264") &&
                        pixel[0] < 15 && pixel[1] is > 80 and < 110 && pixel[2] > 220,
                        "WinUI LAN viewer draws the generated GPU frame after switching from JPEG");
                }
                sendBlank.SetResult();
                for (int i = 0; i < 100 && desktop.Snapshot == null && !fixture.IsFaulted; ++i) await Task.Delay(50);
                if (fixture.IsFaulted) await fixture;
                check(desktop.Snapshot?.SequenceEqual(second) == true && !desktop.Hardware && !desktop.Fast &&
                    desktop.Statistics.Contains("Black H.264") && live.Indicator.Text.Contains("JPEG"),
                    "One black GPU frame and idle heartbeats recover JPEG at 30 fps in the same tab");
                await Capture("lan-recovered");
                check(WorkspacePreferences.Load(preferencesFile).For(saved).Preset == StreamPreset.Gaming,
                    "JPEG recovery leaves the saved Gaming preset intact");
                SaveDefaults(saved, new());
            }
            check(FindButton(panel, "Return to RDP")?.Visibility == Microsoft.UI.Xaml.Visibility.Visible,
                "Physical console controller offers a return to RDP");
            var decision = PrepareConsoleReturn(saved, () => true);
            await Task.Delay(350);
            check(currentDialog?.PrimaryButtonText == "Lock and connect", "A console lock needs a separate user choice");
            await Capture("lan-return", currentDialog);
            currentDialog!.Hide();
            check(!await decision && desktop.CanControl, "Cancelling RDP return keeps the LAN session");
            Invoke(FindButton((Microsoft.UI.Xaml.Controls.Grid)live.Tab.Content, "Report")!);
            await Task.Delay(350);
            var report = ((Microsoft.UI.Xaml.Controls.ScrollViewer)currentDialog!.Content).Content as Microsoft.UI.Xaml.Controls.StackPanel;
            string details = report!.Children.OfType<Microsoft.UI.Xaml.Controls.TextBox>().Single().Text;
            await Capture("lan-report", currentDialog);
            check(details.Contains("Companion is waiting") && details.Contains("Physical console") &&
                !details.Contains(viewerPin) && !details.Contains(profile.Host), "LAN report retains move stages without pins or addresses");
            check(details.Contains("raw=Blank scaled=Blank") && details.Contains("decoded=Blank") &&
                details.Contains("DuplicateOutput code=0x887A0026") && details.Contains("wake=accepted") &&
                currentDialog!.PrimaryButtonText == "Open log folder", "Report shows capture failure, pre-cursor state, viewer outcome and wake result");
            check(details.Contains("FindOutput code=0x80040401 output=NoActiveTarget") && details.Contains("DisplayChanged"),
                "Report retains the missing display and its return after recovery");
            if (sample != null)
                check(details.Split('\n').Any(line => line.Contains("raw=Visible scaled=Visible") && line.Contains("H.264") &&
                    line.Contains("decoded=Blank")), "Log distinguishes a single black H.264 decode from a blank source before the cursor");
            currentDialog.Hide();
            await Task.Delay(300);
        }
        stop.SetResult();
        await fixture;
        await session.WaitAsync(limit.Token);
        await Task.Delay(150);
        check(live.State.Phase == Phase.Disconnected && live.Surface == null, "LAN disconnect clears the last frame");
        check(FindButton(live.Cell, "Open RDP") != null && sessions.Count == 1,
            "LAN recovery offers RDP without automatically signing in");
        CloseSession(live.Tab);
        if (control)
        {
            string trace = Directory.EnumerateFiles(Path.Combine(App.Folder, "Diagnostics"), "lan-*.log")
                .Select(File.ReadAllText).Single(text => text.Contains("Move to console requested"));
            check(trace.Contains("LAN tab ended") && trace.Contains("raw=Blank scaled=Blank") && trace.Contains("decoded=Visible") &&
                !trace.Contains(viewerPin) && !trace.Contains(profile.Host) && !trace.Contains(profile.Name) && !trace.Contains(profile.DesktopPin),
                "Local diagnostics survive LAN closure without profile, address or certificate pins");
            check(await PrepareConsoleReturn(saved with { User = "unrelated" }, () => true) && currentDialog == null,
                "Another account never inherits a console lock request");
            var decision = PrepareConsoleReturn(saved, () => true);
            await Task.Delay(350);
            check(currentDialog?.PrimaryButtonText == "Lock and connect", "RDP after a closed LAN tab still offers the handoff");
            currentDialog!.Hide();
            check(!await decision, "No console change or RDP sign-in on cancellation");
        }
        recentConsoles.Remove(saved.Id);
    }
}
