using MyRDP;
using Appearance = MyRDP.Appearance;
using System.Text;
using System.Text.Json;
using System.Security.Cryptography.X509Certificates;

if (args is ["--smoke"])
{
    ToolPromptTests.Run();
    TerminalTests.Run();
    return;
}
if (args is ["--terminal-test"])
{
    Environment.ExitCode = TerminalTests.CheckOutput();
    return;
}

int count = 0;
void Check(bool ok, string description)
{
    if (!ok) throw new Exception(description);
    Console.WriteLine("PASS " + description);
    count++;
}
void Reject<T>(Action action, string message) where T : Exception
{
    try { action(); }
    catch (T) { Check(true, message); return; }
    throw new Exception("Was accepted: " + message);
}

string temp = Directory.CreateTempSubdirectory("MyRDP-tests-").FullName;
try
{
    int setupIndex = Array.IndexOf(args, "--installer");
    await AppUpdateTests.Run(temp, Check, setupIndex >= 0 ? args[setupIndex+1] : null);
    Check(SecretClipboard.StillOurs(1, 23, 1, 23) && !SecretClipboard.StillOurs(1, 23, 1, 24) &&
        !SecretClipboard.StillOurs(1, 23, 2, 23) && !SecretClipboard.StillOurs(0, 0, 0, 0),
        "Clear only the exact clipboard item copied by this window");
    byte[] companionBytes = "companion fixture"u8.ToArray();
    string digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(companionBytes));
    CompanionPackage.Verify(new MemoryStream(companionBytes), digest);
    companionBytes[0] ^= 1;
    Reject<InvalidDataException>(() => CompanionPackage.Verify(new MemoryStream(companionBytes), digest),
        "Reject substituted Companion bytes before deployment");
    await WinRmTests.Run(temp, Check);
    Dirt2Tests.Check(Path.Combine(temp, "Documents"), Check);
    await ShareTests.Run(temp, Check);
    await StreamTests.Run(temp, Check, args.Contains("--media"));
    using (var cli = File.OpenRead(Path.Combine(Environment.SystemDirectory, "where.exe")))
    using (var gui = File.OpenRead(Path.Combine(Environment.SystemDirectory, "notepad.exe")))
        Check(ToolTerminal.IsConsole(cli) && !ToolTerminal.IsConsole(gui), "Recognize Windows console and GUI executables");
    Check(!ToolTerminal.IsConsole(new MemoryStream([0x4d, 0x5a])), "Truncated files cannot request terminal mode");
    File.Copy(Path.Combine(Environment.SystemDirectory, "where.exe"), Path.Combine(temp, "CVEbula.exe"));
    Reject<IOException>(() => ToolTerminal.Run(temp, "CVEbula", new string('0', 64)), "Console host rechecks the approved SHA-256");
    Reject<InvalidDataException>(() => ToolTerminal.Run(temp, "../CVEbula", new string('0', 64)), "Console host rejects paths");
    var direct = new Server { Name = "Example", Host = "example.test", User = "demo", Clipboard = true, Drives = true };
    var consoleProfile = DesktopSharing.FromRdp(direct, 5903, true);
    Check(consoleProfile.Protocol == Protocol.VNC && consoleProfile.Id != direct.Id && consoleProfile.User == "" &&
        consoleProfile.Sharing == "None" && consoleProfile.ViewOnly, "Console connection inherits no RDP credentials or sharing");
    var launch = DesktopSharing.Viewer(consoleProfile, @"C:\Program Files\TigerVNC\vncviewer.exe");
    Check(!launch.UseShellExecute && launch.ArgumentList.SequenceEqual(new[] { "-SecurityTypes=X509Vnc,X509Plain", "-Shared=1",
        "-SendClipboard=0", "-AcceptClipboard=0", "-ViewOnly=1", "example.test::5903" }), "View-only console viewer arguments require X.509");
    Reject<InvalidOperationException>(() => DesktopSharing.FromRdp(direct with { Gateway = "gw.example" }, 5900, true),
        "Never bypass an RD Gateway with a direct viewer");
    Reject<FormatException>(() => DesktopSharing.FromRdp(direct, 0, true), "Reject an invalid VNC port");
    var viewer = new AgentRights(AgentMode.View, false, false);
    var interactive = new AgentRights(AgentMode.Interactive, true, true);
    var ask = new AgentRights(AgentMode.Ask, true, true);
    Check(Enum.GetValues<AgentAction>().All((interactive with { PowerShell = true }).Permits) &&
        Enum.GetValues<AgentAction>().Where(viewer.Permits).ToHashSet().SetEquals(
            [AgentAction.Status, AgentAction.Control, AgentAction.Screen, AgentAction.TerminalRead, AgentAction.Release]) &&
        !ask.Permits(AgentAction.Screen) && !ask.Permits(AgentAction.Terminal), "Key permissions bound all MCP actions");
    var sshAccess = interactive with { Target = Protocol.SSH, Graphics = false };
    Check(!interactive.Permits(AgentAction.PowerShell) && !(sshAccess with { PowerShell = true }).Permits(AgentAction.PowerShell) &&
        !(viewer with { PowerShell = true }).Permits(AgentAction.PowerShell) && !(ask with { PowerShell = true }).Permits(AgentAction.PowerShell),
        "Direct PowerShell requires a separate interactive Windows grant");
    await PowerShellTests.Run(temp, Check);
    Check(sshAccess.Permits(AgentAction.Command) && sshAccess.Permits(AgentAction.TerminalWrite) &&
        !sshAccess.Permits(AgentAction.Click) && !sshAccess.Permits(AgentAction.StartCompanion) &&
        !viewer.Permits(AgentAction.Command) && !viewer.Permits(AgentAction.TerminalWrite) &&
        !ask.Permits(AgentAction.TerminalRead), "Terminal access follows key mode and protocol");
    Check(TerminalInput.For(new(AgentAction.Command, Text: "example")) == "example\r" &&
        TerminalInput.For(new(AgentAction.Key, Text: "Ctrl+C")) == "\u0003" &&
        TerminalInput.For(new(AgentAction.Key, Text: "Up")) == "\u001b[A" &&
        TerminalInput.For(new(AgentAction.TerminalWrite, Text: "test\t")) == "test\t", "Interactive SSH input preserves terminal semantics");
    using (var access = new DesktopControl())
    {
        string id = access.Id;
        var token = access.Token;
        string frame = access.NewFrame(2880, 1800, 1440, 900);
        var click = new AgentRequest(AgentAction.Click, id, Frame: frame, X: 1400, Y: 899, Button: "left");
        Reject<InvalidOperationException>(() => access.MapClick(click, 1800, 2880), "Resizing invalidates a screenshot click");
        Reject<InvalidOperationException>(() => access.MapClick(click with { Y = 900 }, 2880, 1800), "Reject a click outside the image");
        Check(access.MapClick(click, 2880, 1800) == (2801, 1799), "Map screenshot pixels into the correct remote viewport");
        Reject<InvalidOperationException>(() => access.MapClick(click, 2880, 1800), "Frame IDs are single-use");
        access.Pause();
        Check(!access.Allows(id) && token.IsCancellationRequested, "Takeover cancels in-progress input");
        access.Resume();
        Check(!access.Allows(id) && access.Allows(access.Id) && token.IsCancellationRequested,
            "Resuming creates a fresh session without reviving pending input");
        Check(!new AgentRequest(AgentAction.Type, id, "hello\r").Valid() &&
            !new AgentRequest(AgentAction.Command, id, "two\nlines").Valid() &&
            !new AgentRequest(AgentAction.TerminalWrite, id, "a\0b").Valid() &&
            !new AgentRequest(AgentAction.TerminalWrite, id, new string('x', 2049)).Valid() &&
            new AgentRequest(AgentAction.TerminalWrite, id, "\u0003").Valid() &&
            !new AgentRequest(AgentAction.Terminal, id, "unexpected").Valid() &&
            !new AgentRequest(AgentAction.Key, id, new string('x', 49)).Valid(),
            "Reject hidden Enter, terminal arguments and oversized chords");
        Check(RemoteKeys.Chord("Win+R").SequenceEqual([Keys.LWin, Keys.R]) &&
            RemoteKeys.Data(Keys.LWin, true) == unchecked((int)0xC15B0001) &&
            RemoteKeys.Character('A').Contains(Keys.LShiftKey), "Remote Win+R and typing use extended keyboard scan codes");
        Reject<FormatException>(() => RemoteKeys.Chord("R+Win"), "Reject ambiguous key order");
        var sent = new List<Keys[]>();
        await RemoteKeys.Write(new(AgentAction.Terminal, access.Id), sent.Add, access.Token);
        Check(sent.Count == 12 && sent[0].SequenceEqual([Keys.LWin, Keys.R]) && sent[^1].SequenceEqual([Keys.Enter]) &&
            sent.Skip(1).Take(10).Select(k => k.Last()).SequenceEqual("powershell".Select(c => RemoteKeys.Character(c).Last())),
            "Terminal requests Win+R, PowerShell and Enter on the supplied RDP keyboard only");
        sent.Clear();
        await RemoteKeys.Write(new(AgentAction.Command, access.Id, "pwd"), sent.Add, access.Token);
        Check(sent.Select(k => k.Last()).SequenceEqual([Keys.P, Keys.W, Keys.D, Keys.Enter]),
            "RDP command submits one line directly to the focused terminal");
        sent.Clear();
        await RemoteKeys.Write(new(AgentAction.TerminalWrite, access.Id, "a\t\r\nb"), sent.Add, access.Token);
        Check(sent.Select(k => k.Last()).SequenceEqual([Keys.A, Keys.Tab, Keys.Enter, Keys.B]),
            "RDP text supports Tab and CRLF without appending Enter");
        sent.Clear();
        const string companionCommand = "\"%LOCALAPPDATA%\\Programs\\MyRDP\\Companion\\MyRDP.Companion.exe\"";
        Check(interactive.Permits(AgentAction.StartCompanion) && !viewer.Permits(AgentAction.StartCompanion) &&
            !ask.Permits(AgentAction.StartCompanion) && !new AgentRequest(AgentAction.StartCompanion, Text: "other").Valid(),
            "Companion startup requires interactive permission and never accepts a path");
        await RemoteKeys.Write(new(AgentAction.StartCompanion), sent.Add, access.Token);
        Check(sent.Count == companionCommand.Length + 2 && sent.First().SequenceEqual([Keys.LWin, Keys.R]) &&
            companionCommand.Select((c, i) => RemoteKeys.Character(c).SequenceEqual(sent[i + 1])).All(valid => valid) &&
            sent.Last().SequenceEqual([Keys.Enter]), "Run only the installed companion path through the assigned RDP keyboard");
        sent.Clear();
        try
        {
            await RemoteKeys.Write(new(AgentAction.Type, access.Id, "fixture"), k => { sent.Add(k); access.Pause(); }, access.Token);
            throw new Exception("Input did not stop on takeover");
        }
        catch (OperationCanceledException) { Check(sent.Count == 1, "Taking over mid-typing prevents all remaining keystrokes"); }
    }
    using (var grant = new AgentGrant())
    {
        int requests = 0;
        var serving = grant.Listen((operation, _) =>
        {
            requests++;
            return Task.FromResult(new AgentReply(operation.Action == AgentAction.Graphics, "fixture"));
        });
        var agentKey = grant.Key;
        using var buffer = new StringWriter();
        await AgentStdio.Run(new StringReader("""
            {"jsonrpc":"2.0","id":1,"method":"server/discover","params":{"_meta":{"io.modelcontextprotocol/protocolVersion":"2026-07-28"}}}
            {"jsonrpc":"2.0","id":2,"method":"tools/list"}
            {"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"myrdp_connect","arguments":{"host":"unexpected"}}}
            {"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"myrdp_connect"}}
            {"jsonrpc":"2.0","id":5,"method":"tools/call","params":{"name":"myrdp_graphics"}}
            {"jsonrpc":"2.0","method":"notifications/initialized"}
            """), buffer, agentKey);
        var responses = buffer.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        Check(responses.Length == 5 && responses[0].Contains("supportedVersions") && responses[1].Contains("myrdp_graphics") &&
            responses[1].Contains("myrdp_terminal") && responses[1].Contains("myrdp_screen") && responses[1].Contains("myrdp_control") &&
            !buffer.ToString().Contains(agentKey), "MCP discovery and tool responses do not leak the key");
        Check(requests == 2 && responses[2].Contains("-32602") && responses[3].Contains("\"isError\":true") &&
            responses[4].Contains("\"isError\":false"), "MCP refuses supplied targets and asks for each allowed action");
        Check(!(await AgentGrant.Request("bad", new(AgentAction.Connect))).Success && requests == 2, "Invalid agent keys cannot prompt");
        grant.Dispose();
        await serving.WaitAsync(TimeSpan.FromSeconds(3));
        Check(!(await AgentGrant.Request(agentKey, new(AgentAction.Connect))).Success && requests == 2, "Revoked key cannot request a connection");
    }
    using (var grant = new AgentGrant(15))
    {
        var id = Guid.NewGuid().ToString("N");
        var received = new List<AgentRequest>();
        string image = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(115000));
        var serving = grant.Listen((request, _) =>
        {
            received.Add(request);
            return Task.FromResult(new AgentReply(true, "local fixture", request.Action == AgentAction.Screen ? image : null));
        });
        using var buffer = new StringWriter();
        await AgentStdio.Run(new StringReader($$$$"""
            {"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"myrdp_screen","arguments":{"controlId":"{{{{id}}}}"}}}
            {"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"myrdp_terminal","arguments":{"controlId":"{{{{id}}}}","command":"unexpected"}}}
            {"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"myrdp_terminal","arguments":{"controlId":"{{{{id}}}}"}}}
            {"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"myrdp_type","arguments":{"controlId":"{{{{id}}}}","text":"fixture"}}}
            {"jsonrpc":"2.0","id":5,"method":"tools/call","params":{"name":"myrdp_terminal_read","arguments":{"controlId":"{{{{id}}}}"}}}
            {"jsonrpc":"2.0","id":6,"method":"tools/call","params":{"name":"myrdp_terminal_write","arguments":{"controlId":"{{{{id}}}}","input":"a\u0003"}}}
            {"jsonrpc":"2.0","id":7,"method":"tools/call","params":{"name":"myrdp_command","arguments":{"controlId":"{{{{id}}}}","command":"example"}}}
            {"jsonrpc":"2.0","id":8,"method":"tools/call","params":{"name":"myrdp_command","arguments":{"controlId":"{{{{id}}}}","command":"example","host":"other"}}}
            {"jsonrpc":"2.0","method":"notifications/initialized"}
            """), buffer, grant.Key);
        var lines = buffer.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        using var frame = JsonDocument.Parse(lines[0]);
        var screenshot = frame.RootElement.GetProperty("result").GetProperty("content")[1];
        Check(screenshot.GetProperty("mimeType").GetString() == "image/jpeg" && screenshot.GetProperty("data").GetString() == image,
            "Large image result survives the local pipe and MCP serialization");
        Check(lines.Length == 8 && lines[1].Contains("-32602") && lines[7].Contains("-32602") &&
            received.SequenceEqual(new AgentRequest[] {
                new(AgentAction.Screen, id), new(AgentAction.Terminal, id), new(AgentAction.Type, id, "fixture"),
                new(AgentAction.TerminalRead, id), new(AgentAction.TerminalWrite, id, "a\u0003"),
                new(AgentAction.Command, id, "example") }), "MCP passes terminal I/O and rejects unexpected host or command arguments");
        grant.Dispose();
        await serving.WaitAsync(TimeSpan.FromSeconds(3));
    }
    Check(new[] { 0, 121, 258, 996, 1460 }.All(ChannelRecovery.IsIdle) &&
          !ChannelRecovery.IsIdle(109) && !ChannelRecovery.IsIdle(6),
          "Idle WTS reads retain the channel and a broken pipe or handle closes it");
    using (var stop = new CancellationTokenSource())
    {
        int attempts = 0;
        var notices = new List<string>();
        await ChannelRecovery.Watch(() =>
        {
            if (++attempts == 2) stop.Cancel();
            return "Windows 109";
        }, notices.Add, stop.Token);
        Check(attempts == 2 && notices.Count == 1 && notices[0].Contains("109"),
            "Reopen a broken channel, report the error and stop on session cancellation");
    }
    var pendingPackets = new List<string>();
    ToolLink? sharedTools = null;
    sharedTools = new ToolLink(packet =>
    {
        if (packet.EndsWith("|revoke")) return;
        pendingPackets.Add(packet);
        if (pendingPackets.Count > 1)
            sharedTools!.Receive(packet[..33] + (packet.EndsWith("|diagnostics") ? "graphics" : "standby"));
    });
    var preparing = sharedTools.PrepareGraphics(default);
    var refresh = sharedTools.Open(default, false);
    using (var queued = new CancellationTokenSource())
    {
        var abandoned = sharedTools.Open(queued.Token);
        queued.Cancel();
        try { await abandoned; throw new Exception("Stale companion approval"); }
        catch (OperationCanceledException) { Check(sharedTools.Busy && !preparing.IsCompleted && pendingPackets.Count == 1,
            "Cancelling a queued refresh leaves the agent request alone"); }
    }
    sharedTools.Receive(pendingPackets[0][..33] + "standby");
    Check(await preparing && await refresh == "standby" && !sharedTools.Busy && pendingPackets.Count == 3 &&
        pendingPackets[1].EndsWith("|diagnostics") && pendingPackets[2].EndsWith("|" + ToolWire.Version),
        "Refresh waits for agent discovery and diagnostics without overlapping or prompting");
    pendingPackets.Clear();
    var previous = sharedTools.FindCompanion(default);
    var stale = sharedTools.Open(default);
    sharedTools.Reset();
    try { await Task.WhenAll(previous, stale); throw new Exception("Reset allowed a queued operation"); }
    catch (OperationCanceledException) { Check(previous.IsCanceled && stale.IsCanceled && pendingPackets.Count == 1 &&
        await sharedTools.Open(default, false) == "standby", "Session reset cancels active and queued requests and permits fresh discovery"); }
    int probes = 0, prompts = 0;
    string firstRequest = "";
    ToolLink? delayed = null;
    delayed = new ToolLink(packet =>
    {
        if (packet.EndsWith("|revoke")) return;
        if (packet.EndsWith("|enable")) { prompts++; throw new TimeoutException(); }
        if (++probes == 1) { firstRequest = packet[..33]; return; }
        delayed!.Receive(firstRequest + "active");
        delayed.Receive(packet[..33] + "standby");
    });
    Check(await delayed.Open(default, false) == "standby" && probes == 2 && !delayed.Enabled,
        "Retry dropped discovery once and ignore the late reply");
    try { await delayed.Open(default); throw new Exception("Approval timeout ignored"); }
    catch (TimeoutException) { Check(prompts == 1 && !delayed.Enabled, "Do not repeat a timed-out approval"); }
    int starts = 0, discoveries = 0;
    ToolLink? companion = null;
    companion = new ToolLink(packet =>
    {
        if (packet.EndsWith("|revoke")) return;
        if (packet.EndsWith("|" + ToolWire.Version) && ++discoveries <= 3) throw new TimeoutException();
        companion!.Receive(packet[..33] + (packet.EndsWith("|diagnostics") ? "graphics" : "standby"));
    });
    Task StartFixture() { starts++; return Task.CompletedTask; }
    Check(await companion.PrepareGraphics(default, StartFixture) && !companion.Enabled && starts == 1 && discoveries == 4,
        "Missing companion launches once, waits for its reply and requests graphics only");
    Check(await companion.FindCompanion(default, StartFixture) == "standby" && starts == 1,
        "An existing standby companion is detected without relaunching");
    var unreachable = new ToolLink(_ => throw new TimeoutException());
    try { await unreachable.FindCompanion(default, StartFixture); throw new Exception("Unverified launch accepted"); }
    catch (TimeoutException) { Check(starts == 2, "Unresponsive companion is never reported as started or launched twice"); }
    using (var interrupted = new CancellationTokenSource())
    {
        try
        {
            await unreachable.FindCompanion(interrupted.Token, () => { interrupted.Cancel(); return Task.CompletedTask; });
            throw new Exception("Companion retry ignored cancellation");
        }
        catch (OperationCanceledException) { Check(true, "Takeover cancels companion startup discovery"); }
    }
    // Both ends use real wire framing here, with a temporary folder and a fake launch delegate.
    string remote = Path.Combine(temp, "remote");
    string sourceFile = Path.Combine(temp, "inert.bin");
    byte[] payload = System.Security.Cryptography.RandomNumberGenerator.GetBytes(101234);
    File.WriteAllBytes(sourceFile, payload);
    string hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(payload));
    int launches = 0, approvals = 0, measurements = 0;
    string Sample(int bits) => $$"""
        {"Protocol":"RDP","ProcessBits":{{bits}},"RemoteMetric":true,"D3D9Caps":{"Result":"0x00000000","Modes":5},"D3D11Hardware":{"Result":"0x00000000","FeatureLevel":"11.0"},"D3D11Software":{"Result":"0x00000000","FeatureLevel":"11.0"},"DefaultOutput":"0x00000000","LegacyModes":{"Result":"0x887A0022","Count":0},"Modes1":{"Result":"0x00000000","Count":5} }
        """;
    Reject<InvalidDataException>(() => GraphicsResult.Parse(Sample(32), 64), "Reject a graphics reply for the wrong architecture");
    Reject<InvalidDataException>(() => GraphicsResult.Parse("{}", 64), "Reject incomplete graphics results");
    Reject<InvalidDataException>(() => GraphicsResult.Parse(Sample(32).Replace("11.0", "injected text"), 32), "Reject untrusted display text");
    Check(GraphicsResult.Parse(Sample(32), 32).Advice.Contains("windowed"), "Device success alone does not establish display mode support");
    var single = GraphicsResult.Parse(Sample(32).Replace("0x887A0022", "0x00000000")
        .Replace("\"Count\":0", "\"Count\":1").Replace("\"Count\":5", "\"Count\":1").Replace("\"Modes\":5", "\"Modes\":1"), 32);
    Check(single.Summary.Contains("1 mode") && !single.Summary.Contains("1 modes") && single.Advice.Contains("desktop resolution"),
        "Distinguish a working single-mode RDP device from unrestricted fullscreen support");
    bool accept = false, standbyGraphics = false;
    int pairings = 0, displayRequests = 0;
    using (var receiver = new ToolReceiver(remote, () => { approvals++; return accept; },
        (_, _) => { launches++; return false; }, _ => { }, bits => { measurements++; return Sample(bits); }, () => standbyGraphics,
        pin => { pairings++; return "paired|192.168.1.20|" + pin + "|view"; },
        () => "lan|0.6.0|on", () => displayRequests++))
    {
        ToolLink? link = null;
        string scope = "";
        string? Packet(string frame)
        {
            byte[] data = Encoding.Unicode.GetBytes(frame);
            if (data.Length > 1600) throw new Exception("Oversized channel packet");
            var reply = receiver.Receive(data, data.Length);
            return reply == null ? null : Encoding.Unicode.GetString(reply);
        }
        string? Command(string frame) => Packet(Guid.NewGuid().ToString("N") + "|" + scope + "|" + frame)?[33..];
        link = new ToolLink(packet =>
        {
            if (!packet.StartsWith('+')) scope = packet.Substring(33, 32);
            var reply = Packet(packet);
            link!.Receive(Guid.NewGuid().ToString("N") + "|stale");
            if (reply != null) link.Receive(reply);
        });
        Task<string> Send(string action) => link.Execute(action, "CVEbula", hash, sourceFile, _ => { }, default);
        string destination = Path.Combine(remote, "CVEbula.exe");
        scope = Guid.NewGuid().ToString("N");
        foreach (var verb in new[] { "status", "copy", "run", "delete" })
            Check(Command($"{verb}|CVEbula|{hash}|3") == "locked", $"Reject {verb} before companion approval");
        Check(Command("enable") == "locked" && approvals == 0 && !Directory.Exists(remote), "Unsolicited activation refused");
        Check(Command("graphics32") == "locked" && measurements == 0, "Session approval required for graphics checks");
        Check(Packet(Guid.NewGuid().ToString("N") + $"|copy|CVEbula|{hash}|3")?[33..] == "invalid",
            "Legacy client cannot bypass approval");
        Check(await link.Open(default, activate: false) == "standby" && !link.Enabled && approvals == 0,
            "Checking standby does not trigger a remote prompt");
        Check(await link.DesktopInfo(default) == "lan|0.6.0|on" && Command("displaysettings") == "locked" &&
            displayRequests == 0, "Standby reports status without granting access to display settings");
        standbyGraphics = true;
        Check(await link.PrepareGraphics(default) && await link.Open(default, false) == "standby" &&
            !link.Enabled && (await link.CheckGraphics(64, default)).ProcessBits == 64 &&
            Command($"run|CVEbula|{hash}|3") == "locked" && Command($"copy|CVEbula|{hash}|3") == "locked" && approvals == 0,
            "Remote opt-in allows graphics in standby without file access or prompts");
        Check(Command("pair|" + hash) == "locked" && pairings == 0, "Standby diagnostics cannot pair a LAN viewer");
        standbyGraphics = false;
        Check(Command("graphics32") == "locked" && measurements == 1, "Turning off standby diagnostics immediately blocks checks");
        measurements = 0;
        Check(!await link.PrepareGraphics(default, StartFixture) && !link.Enabled && approvals == 1 && starts == 2 && !Directory.Exists(remote),
            "Decline keeps standby inactive");
        Check(Command("enable") == "locked" && approvals == 1, "An old approval request cannot reopen the prompt");
        accept = true;
        Check(await link.Open(default) == "active" && link.Enabled && approvals == 2 && !Directory.Exists(remote),
            "First use activates only the requested session without copying or running");
        Check(await link.Open(default) == "active" && approvals == 2, "Refreshing an approved panel does not prompt again");
        Check(await link.OpenDisplay(default) == "opening" && displayRequests == 1, "Open the host display dialog only with approval");
        Check(await link.Pair(hash, default) == "paired|192.168.1.20|" + hash + "|view" &&
            Command("pair|bad") == "invalid" && Command("pair|" + hash + "|extra") == "invalid" && pairings == 1 &&
            launches == 0, "Pairing requires approval and accepts only a device fingerprint");
        Check(await link.Open(default, activate: false) == "active" && link.Enabled && approvals == 2,
            "Opening Tools reuses current approval without a second prompt");
        Check((await link.CheckGraphics(32, default)).Summary.Contains("0x887A0022") &&
            (await link.CheckGraphics(64, default)).ProcessBits == 64 && measurements == 2 && launches == 0,
            "Read-only 32-bit and 64-bit results round-trip through the approved channel");
        Check(Command("graphics64|arguments") == "invalid" && measurements == 2, "Graphics check accepts no supplied arguments");
        var oldScope = scope;
        Check(await Send("status") == "missing" && launches == 0, "Companion status with no file");
        Check(await Send("copy") == "ready" && File.ReadAllBytes(destination).SequenceEqual(payload) &&
            launches == 0, "Multi-batch transfer, verified contents, no automatic launch");
        Check(await Send("status") == "ready" && await Send("run") == "cancelled" && launches == 1, "Only explicit Run reaches companion consent");
        File.WriteAllText(destination, "different");
        foreach (var verb in new[] { "copy", "run", "delete" })
            Check(await Send(verb) == "changed" && File.ReadAllText(destination) == "different" && launches == 1, "Reject changed file on " + verb);
        File.WriteAllBytes(destination, payload);
        Check(await Send("delete") == "missing" && !File.Exists(destination), "Remove only verified tool");
        Check(Command("copy|../outside|" + hash + "|4") == "invalid" &&
            Command("other|CVEbula|" + hash + "|4") == "invalid", "Companion rejects paths and unknown actions");
        Check(Command("copy|CryptoFixer|" + hash + "|3") == "send" && Packet("+" + scope + "|YWJj") == null &&
            Command("finish") == "changed" && !Directory.EnumerateFiles(remote).Any(), "Discard corrupt transfer");
        Check(Command("copy|CryptoFixer|" + hash + "|3") == "send" &&
            Packet("+" + Guid.NewGuid().ToString("N") + "|YWJj") == null && Command("sync") == "0",
            "Ignore data from another session");
        link.Reset();
        Check(!link.Enabled, "Lock or reconnect resets local authorization");
        Check(Command($"status|CVEbula|{hash}|0") == "locked" && !Directory.EnumerateFiles(remote).Any(),
            "Revoke clears companion access and partial files before reconnect");
        try { await Send("status"); throw new Exception("Access after reset"); }
        catch (InvalidOperationException) { Check(true, "No request issued after reset"); }
        Check(await link.Open(default) == "active" && scope != oldScope && approvals == 3 && !Directory.EnumerateFiles(remote).Any(),
            "New session requires fresh approval and abandons partial data");
        Check(Packet(Guid.NewGuid().ToString("N") + $"|{oldScope}|copy|CVEbula|{hash}|3")?[33..] == "locked",
            "Previous session cannot act on the new approval");
        Check(Packet(Guid.NewGuid().ToString("N") + $"|{oldScope}|revoke")?[33..] == "locked" && await Send("status") == "missing",
            "Stale revocation cannot disrupt the new session");
        using var cancel = new CancellationTokenSource();
        try
        {
            await link.Execute("copy", "CryptoFixer", hash, sourceFile, _ => cancel.Cancel(), cancel.Token);
            throw new Exception("Cancellation failed");
        }
        catch (OperationCanceledException) { Check(!Directory.EnumerateFiles(remote).Any(), "Cancel removes partial copy"); }
        File.WriteAllText(sourceFile, "local change");
        try { await Send("copy"); throw new Exception("Local change went undetected"); }
        catch (InvalidOperationException) { Check(!Directory.EnumerateFiles(remote).Any(), "Reject changed source before sending"); }
    }
    // Test the user-controlled shortcut in a disposable directory only. Never touch Windows Startup.
    string shortcutFolder = Directory.CreateDirectory(Path.Combine(temp, "shortcut-test")).FullName;
    string standin = Path.Combine(temp, "standin.txt");
    File.WriteAllText(standin, "inert");
    var shortcut = new StandbyShortcut(shortcutFolder, standin);
    Reject<IOException>(() => new StandbyShortcut("", standin).Set(false), "Missing startup folder never falls back to working directory");
    Check(!shortcut.Enabled && !Directory.EnumerateFiles(shortcutFolder).Any(), "Standby starts off");
    shortcut.Set(true);
    Check(shortcut.Enabled && Directory.EnumerateFiles(shortcutFolder, "*.lnk").Count() == 1, "Create one opt-in shortcut in test folder");
    Reject<IOException>(() => new StandbyShortcut(shortcutFolder, sourceFile).Set(false), "Never remove another shortcut");
    shortcut.Set(false);
    Check(!shortcut.Enabled && !Directory.EnumerateFiles(shortcutFolder).Any(), "Standby is reversible");
    string installed = Path.Combine(temp, "programs", "standin.txt");
    var setup = new StandbyShortcut(shortcutFolder, installed);
    setup.InstallCopy(standin);
    Check(!setup.Enabled && File.ReadAllText(installed) == "inert" &&
        Directory.GetFiles(Path.GetDirectoryName(installed)!).Length == 1, "Setup installs a verified file without changing startup");
    setup.InstallFrom(standin);
    Check(setup.Enabled && File.ReadAllText(installed) == "inert", "Standby places a matching local copy in a new directory");
    setup.Set(false);
    setup.InstallFrom(installed);
    Check(setup.Enabled, "Already installed copy can re-enable standby");
    setup.Set(false);
    File.WriteAllText(installed, "other");
    Reject<IOException>(() => setup.InstallFrom(standin), "Refuse to replace a different installation");
    Reject<IOException>(() => setup.InstallCopy(standin, true), "Even confirmed upgrades preserve unrelated files");
    Check(!setup.Enabled && File.ReadAllText(installed) == "other", "Conflicting installation stays untouched with startup off");
    if (args is ["--upgrade", string older, string newer, ..])
    {
        string target = Path.Combine(temp, "programs", CompanionPackage.FileName);
        var upgrade = new StandbyShortcut(shortcutFolder, target);
        upgrade.InstallFrom(older);
        Reject<IOException>(() => upgrade.InstallCopy(newer), "Upgrading requires confirmation");
        upgrade.InstallCopy(newer, true);
        Check(upgrade.Enabled && File.ReadAllBytes(target).SequenceEqual(File.ReadAllBytes(newer)),
            "Upgrade replaces the old binary and preserves the user's existing standby shortcut");
        Reject<IOException>(() => upgrade.InstallCopy(older, true), "Reject a downgrade");
        upgrade.Set(false);
        if (System.Reflection.AssemblyName.GetAssemblyName(older).Version is { Major: 0, Minor: >= 4 and <= 10 })
            await ShareTests.Packaged(temp, older, Check, false);
        await ShareTests.Packaged(temp, newer, Check, args.Contains("--media"));
    }
    var escape = new RdpEscape();
    Check(RemoteKeys.Data(Keys.LWin, false) == 0x015B0001 && RemoteKeys.Data(Keys.RWin, false) == 0x015C0001,
        "Both Windows keys use extended scan codes");
    Check(RemoteKeys.Data(Keys.Tab, false) == 0x000F0001 && RemoteKeys.Data(Keys.Tab, true) == unchecked((int)0xC00F0001),
        "SendKeys uses the normal Tab scan code for remote task switching");
    foreach (bool console in new[] { false, true })
    {
        var switching = new SwitchKeys();
        bool Route(Keys key, bool up = false) => switching.Route(key, up, console);
        Check(!Route(Keys.Tab) && !Route(Keys.Tab, true) && !Route(Keys.RMenu) && !Route(Keys.Tab) &&
            !Route(Keys.RMenu, true), "Plain Tab and AltGr stay on the normal input path");
        foreach (var modifier in new[] { Keys.LMenu, Keys.LWin, Keys.RWin })
        {
            bool captureModifier = console || modifier != Keys.LMenu;
            Check(Route(modifier) == captureModifier && Route(Keys.Tab) && Route(Keys.Tab, true) &&
                Route(Keys.Tab) && Route(modifier, true) == captureModifier && Route(Keys.Tab, true) && !Route(Keys.Tab),
                $"Focused desktop forwards repeated {modifier}+Tab and balances early release (console={console})");
            Route(modifier);
            Route(Keys.Tab);
            switching.Reset();
            Check(!Route(modifier, true) && !Route(Keys.Tab, true) && !Route(Keys.Tab),
                $"Focus loss clears {modifier}+Tab and leaves subsequent releases local");
        }
        foreach (var key in new[] { Keys.F4, Keys.Escape, Keys.Space })
        {
            Check(Route(Keys.LMenu) == console && Route(key) && Route(Keys.LMenu, true) == console &&
                Route(key, true) && !Route(key), $"Alt+{key} stays remote only while captured");
        }
        foreach (var key in new[] { Keys.R, Keys.E, Keys.D, Keys.Left, Keys.D1, Keys.Home, Keys.Enter })
        {
            Check(!Route(key) && Route(Keys.LWin) && Route(key) && Route(Keys.LWin, true) && Route(key, true) &&
                !Route(key, true), $"Win+{key} uses one ordered shortcut path with a balanced release");
        }
        foreach (var ctrlKey in new[] { Keys.LControlKey, Keys.RControlKey })
        {
            Check(!Route(ctrlKey) && Route(Keys.Tab) == !console && Route(Keys.Tab, true) == !console &&
                Route(Keys.Escape) && !Route(ctrlKey, true) && Route(Keys.Escape, true) && !Route(Keys.Escape),
                "Ctrl+Esc stays remote and Console Ctrl+Tab uses its existing tab handler");
        }
        Check(Route(Keys.PrintScreen) && Route(Keys.PrintScreen, true) && RemoteKeys.ScanCode(Keys.PrintScreen).Scan > 0,
            "Print Screen targets the focused desktop");
        Check(!Route(Keys.LControlKey) && Route(Keys.LMenu) == console &&
            Route(Keys.Left) && Route(Keys.Left, true) && Route(Keys.Right) && Route(Keys.Right, true),
            "Ctrl+Alt+Left and Ctrl+Alt+Right go to the focused desktop");
        Check(!Route(Keys.End) && !Route(Keys.End, true) && Route(Keys.LMenu, true) == console && !Route(Keys.LControlKey, true),
            "Leave Ctrl+Alt+End on the native input path");
    }
    foreach (var (modifier, scan, extended) in new[] { (Keys.LMenu, 0x38, 0), (Keys.LWin, 0x5B, 1), (Keys.RWin, 0x5C, 1) })
    {
        var sent = new List<ShareMessage>();
        var keyboard = new LanGamepad(sent.Add);
        foreach (var (key, down) in new[] { (modifier, true), (Keys.Tab, true), (Keys.Tab, false), (modifier, false) })
        {
            var code = RemoteKeys.ScanCode(key);
            keyboard.Key(code.Scan, code.Extended, down);
        }
        Check(sent.All(packet => packet.Valid) && sent.SequenceEqual(new ShareMessage[] {
            new(ShareEvent.KeyDown, scan, extended), new(ShareEvent.KeyDown, 15),
            new(ShareEvent.KeyUp, 15), new(ShareEvent.KeyUp, scan, extended) }),
            $"Companion receives balanced {modifier}+Tab scan codes");
    }
    bool Ctrl(bool down) => escape.Change(Keys.ControlKey, down, false);
    bool Alt(bool down) => escape.Change(Keys.Menu, down, false);
    Check(!Ctrl(true) && !Alt(true) && !Ctrl(false) && Alt(false), "Ctrl+Alt releases only after both keys come up");
    Check(!Alt(true) && !Ctrl(true) && !Alt(false) && Ctrl(false), "Alt then Ctrl also releases");
    foreach (var key in new[] { Keys.End, Keys.Delete, Keys.Tab, Keys.Left, Keys.Right, Keys.E, Keys.ShiftKey, Keys.LWin })
    {
        Ctrl(true);
        Alt(true);
        escape.Change(key, true, false);
        escape.Change(key, false, false);
        Ctrl(true); // A repeating modifier cannot rearm a used chord.
        Check(!Alt(false) && !Ctrl(false), $"Preserve Ctrl+Alt+{key}");
    }
    Ctrl(true);
    escape.Change(Keys.Tab, true, false);
    escape.Change(Keys.Tab, false, false);
    Check(!Alt(true) && !Alt(false) && !Ctrl(false), "A shortcut already in progress cannot release the keyboard");
    Check(!Ctrl(true) && !escape.Change(Keys.ControlKey, true, true) && !Alt(true) && !Ctrl(false) &&
        !Alt(false) && escape.Change(Keys.ControlKey, false, true), "Release waits for both Ctrl keys and left Alt");
    Ctrl(true);
    escape.Change(Keys.Menu, true, true);
    escape.Change(Keys.Menu, false, true);
    Check(!Ctrl(false), "AltGr preserves remote focus");
    Ctrl(true);
    Alt(true);
    escape.Reset();
    Check(!Ctrl(false) && !Alt(false), "Never carry a partial gesture across sessions");
    Check(DesktopSize.Fixed(DesktopMode.Fixed720) == new DesktopSize(1280, 720, 100) &&
          DesktopSize.Fixed(DesktopMode.Fixed1080) == new DesktopSize(1920, 1080, 100) &&
          DesktopSize.Fixed(DesktopMode.Fixed1440) == new DesktopSize(2560, 1440, 100) &&
          DesktopSize.Fixed(DesktopMode.Resize) == null && DesktopSize.Fixed(DesktopMode.Fit) == null &&
          DesktopSize.Fixed(DesktopMode.Native) == null, "Fixed modes use standard 16:9 sizes independent of window DPI");
    Check(DesktopSize.FromPixels(1743, 921, 1.5) == new DesktopSize(1742, 921, 150), "Even RDP width and monitor scale");
    Check(DesktopSize.FitPadding(DesktopMode.Fit, new(1280, 720), new(1024, 850)) == new Padding(0, 137, 0, 137) &&
          DesktopSize.FitPadding(DesktopMode.Fixed720, new(1280, 720), new(1100, 680)) == new Padding(0, 30, 0, 31) &&
          DesktopSize.FitPadding(DesktopMode.Resize, new(1600, 1200), new(1280, 720)) == new Padding(160, 0, 160, 0),
          "Center downscaled RDP pictures without stretching either axis");
    Check(DesktopSize.FitPadding(DesktopMode.Native, new(1280, 720), new(1024, 850)) == Padding.Empty &&
          DesktopSize.FitPadding(DesktopMode.Fit, new(1280, 720), new(1024, 576)) == Padding.Empty &&
          DesktopSize.FitPadding(DesktopMode.Fit, new(1280, 720), new(1767, 1225)) == Padding.Empty &&
          DesktopSize.FitPadding(DesktopMode.Resize, default, new(1024, 850)) == Padding.Empty,
          "Keep the full control for actual pixels, matching proportions, enlargement and unknown guest sizes");
    Check(DesktopSize.FitZoom(DesktopMode.Resize, new(1280, 720), new(2560, 1440)) == 200 &&
          DesktopSize.FitZoom(DesktopMode.Fit, new(1024, 768), new(1920, 1080)) == 140 &&
          DesktopSize.FitZoom(DesktopMode.Fixed720, new(1280, 720), new(1600, 1200)) == 125,
          "Enlarge fixed RDP pictures within both viewport dimensions without cropping");
    Check(DesktopSize.FitZoom(DesktopMode.Native, new(800, 600), new(2560, 1440)) == 100 &&
          DesktopSize.FitZoom(DesktopMode.Resize, new(1920, 1080), new(1600, 1200)) == 100 &&
          DesktopSize.FitZoom(DesktopMode.Resize, default, new(1600, 1200)) == 100 &&
          DesktopSize.FitZoom(DesktopMode.Resize, new(800, 600), new(7680, 4320)) == 500,
          "Keep actual pixels, smart downscaling and bounded zoom for unusual RDP sizes");
    Check(DesktopSize.FromPixels(0, 0, 0.5) == new DesktopSize(800, 600, 100) &&
          DesktopSize.FromPixels(9999, 9000, 6) == new DesktopSize(8192, 8192, 500), "Bound remote display settings");
    Check(Status.CanRecover(2308, 1) && Status.CanRecover(1028, 3) && !Status.CanRecover(1028, 4), "Bounded transport recovery");
    foreach (int reason in new[] { 1, 3, 263, 1030, 1798, 2055, 6919, 99999 })
        Check(!Status.CanRecover(reason, 1), $"Skip automatic retry for RDP {reason}");
    var pc = new Server { Host = "desktop.test", Name = "Lab" };
    var dropped = new RdpDetails(false, 0, null, null, null);
    Check(Status.Rdp(3, false, dropped).CanWatch(pc) && Status.Rdp(2308, false, dropped).CanWatch(pc),
        "Offer reachability checks after a server disconnect or lost transport");
    Check(Status.Rdp(2, false, dropped with { Extended = 25 }).CanWatch(pc) &&
          Status.Rdp(3, false, dropped with { Extended = 26 }).Message.Contains("restarting"),
        "Recognize server shutdown and restart");
    foreach (int reason in new[] { 1, 2, 263, 1030, 1798, 2055, 6919, 99999 })
        Check(!Status.Rdp(reason, false, dropped).CanWatch(pc), $"No restart monitor for RDP {reason}");
    foreach (var blocked in new[] { dropped with { Extended = 12 }, dropped with { Logon = -2 },
        dropped with { Fatal = 1 } })
        Check(!Status.Rdp(3, false, blocked).CanWatch(pc), "No restart monitor after logoff or sign-in error");
    Check(!Status.Rdp(3, false, dropped).CanWatch(pc with { Gateway = "gw.test" }) &&
          !Status.Rdp(3, false, dropped).CanWatch(pc with { Protocol = Protocol.SSH }),
          "Never probe a gateway destination or a different protocol after disconnect");
    Check(Server.Parse("[2001:db8::1]:4022", 22) == ("2001:db8::1", 4022), "Bracketed IPv6");
    Check(Server.Parse("EXAMPLE.com:443", 22) == ("example.com", 443), "Hostname and port");
    foreach (string input in new[] { "host:0", "[::1]:65536", "bad host", "user@host", "bad\\host", "-x", "", "[::1]x", "host:abc" })
        Reject<FormatException>(() => Server.Parse(input, 3389), "Reject " + input);
    var sample = new Server { Host = "test.invalid", Name = "Example", User = "demo", Group = "Office" };
    var prefFile = Path.Combine(temp, "workspace.json");
    var prefs = WorkspacePreferences.Load(prefFile);
    Check(prefs.LastResources.NewServer().Sharing == "None", "First RDP profile has no resource defaults");
    Check(prefs.Appearance == new Appearance() && !prefs.ToolbarCollapsed, "Default to Windows appearance");
    prefs.Appearance = new("bad", "#12oops", true, 5);
    prefs.Save(prefFile);
    Check(WorkspacePreferences.Load(prefFile).Appearance == new Appearance(Compact: true), "Reject invalid appearance fields");
    prefs.Appearance = new("Light", "#AD84EE", true, -1);
    prefs.ToolbarCollapsed = true;
    var shared = sample with { Clipboard = true };
    prefs.LastResources = new(true, false, true, true);
    var gaming = new ConnectionDefaults(Display: DesktopMode.Fixed1080, Sound: true, Gamepad: true).Select(StreamPreset.Gaming);
    Check(gaming is { Hardware: true, Fast: true, Sound: true, Gamepad: true } &&
        gaming.Select(StreamPreset.Balanced) is { Hardware: true, Fast: false, Gamepad: true } &&
        gaming.Select(StreamPreset.Desktop) is { Fast: false, Hardware: false, Sound: true } &&
        (gaming with { Hardware = false }).Preset == StreamPreset.Custom, "Preset changes only video options");
    prefs.Remember(sample, gaming);
    prefs.Save(prefFile);
    prefs = WorkspacePreferences.Load(prefFile);
    var fresh = prefs.LastResources.NewServer();
    Check(fresh.Clipboard && !fresh.Drives && fresh.Printers && fresh.Microphone && fresh.User == "" &&
        fresh.Host == "" && fresh.Id != prefs.LastResources.NewServer().Id && !prefs.Approved(fresh),
        "Last RDP choices survive restart without reusing a target, account or approval");
    Check(prefs.For(sample with { Name = "Renamed" }) == gaming &&
        prefs.For(sample with { Host = "changed.invalid" }) == new ConnectionDefaults() &&
        prefs.For(sample with { User = "other" }) == new ConnectionDefaults() &&
        prefs.For(sample with { Id = Guid.NewGuid() }) == new ConnectionDefaults(), "Defaults follow the saved endpoint and account only");
    prefs.Remember(sample, new(Display: (DesktopMode)512));
    Check(prefs.For(sample) == new ConnectionDefaults() && prefs.Forget(sample), "Invalid display preference falls back safely");
    Check(!prefs.Approved(shared), "No implicit sharing consent");
    prefs.Approve(shared);
    Check(!prefs.OpensAtStartup(shared), "Startup sign-in defaults off");
    prefs.SetStartup(shared);
    prefs.LibraryWidth = 350;
    prefs.DetailsWidth = 310;
    prefs.ClosedGroups.Add("Lab");
    prefs.Save(prefFile);
    prefs = WorkspacePreferences.Load(prefFile);
    Check(prefs.Appearance == new Appearance("Light", "#AD84EE", true, -1) && prefs.ToolbarCollapsed, "Appearance and toolbar persist");
    Check(prefs.OpensAtStartup(shared) && !prefs.OpensAtStartup(sample) &&
        !prefs.OpensAtStartup(shared with { User = "other" }) && !prefs.OpensAtStartup(shared with { Host = "other.example" }),
        "Startup is limited to the approved account, target and sharing");
    prefs.SetStartup(sample);
    Check(!prefs.OpensAtStartup(shared) && prefs.OpensAtStartup(sample), "Only one startup target");
    Check(prefs.Approved(shared with { Name = "Renamed" }), "Sharing approval survives reload and display name change");
    foreach (var different in new[] { shared with { Id = Guid.NewGuid() }, shared with { User = "other" },
        shared with { Host = "other.invalid" }, shared with { Port = 3390 }, shared with { Gateway = "gw.invalid" },
        shared with { Drives = true }, shared with { Microphone = true }, shared with { Clipboard = false, Printers = true } })
        Check(!prefs.Approved(different), "Sharing approval is restricted to original PC, account and resources");
    Check(prefs.Fit(1200) == (350,310) && prefs.ClosedGroups.Contains("Lab"), "Remember layout and group choices");
    var small = prefs.Fit(740);
    Check(small.Left >= WorkspacePreferences.MinLibrary && small.Right >= WorkspacePreferences.MinDetails &&
          small.Left + small.Right <= 740 - WorkspacePreferences.MinCenter - 16, "Preserve panel minimums");
    prefs.LibraryHidden = prefs.DetailsHidden = true;
    Check(prefs.Fit(1200) == (WorkspacePreferences.Rail, WorkspacePreferences.Rail), "Collapse panels independently of stored widths");
    File.WriteAllText(prefFile, "{");
    Check(WorkspacePreferences.Load(prefFile).LastResources == default, "Damaged settings clear resource defaults");
    Check(!WorkspacePreferences.Load(prefFile).Approved(shared), "Damaged settings require confirmation");
    using (var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0))
    {
        listener.Start();
        var local = sample with { Host = "127.0.0.1", Port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port };
        Check(await PortStatus.Reachable(local, default), "Reachable saved port");
        Check(!await PortStatus.Reachable(local with { Gateway = "gateway.invalid" }, default), "No direct gateway target check");
        listener.Stop();
        Check(!await PortStatus.Reachable(local, default), "Unreachable saved port");
    }
    Check(sample.Sharing == "None" && sample.Matches("offi") && sample.Matches("INVALID"), "Sharing off and search");
    string file = Path.Combine(temp, "servers.json");
    var data = new Library(1, [sample]);
    data.Save(file, false);
    new Library(1, [sample with { Favorite = true }]).Save(file, false);
    Check(Library.Load(file, out _).Servers.Single().Favorite, "Save and replace");
    File.WriteAllText(file, "{");
    Check(Library.Load(file, out bool restored).Servers.Single() == sample && restored, "Recover interrupted save");
    data.Save(file, true);
    Check(File.Exists(file + ".damaged") && Library.Read(file + ".bak").Servers.Single() == sample, "Preserve damaged and backup files");
    File.WriteAllText(file, "{\"Version\":2,\"Servers\":[]}");
    Reject<NotSupportedException>(() => Library.Load(file, out _), "Prevent destructive downgrade");
    string rdp = Path.Combine(temp, "import.rdp");
    File.WriteAllText(rdp, "full address:s:server.test:3390\r\ngatewayhostname:s:gateway.test\r\nredirectclipboard:i:1\r\npassword 51:b:secret-value\r\nalternate shell:s:unsafe", Encoding.Unicode);
    var preview = RdpImport.Read(rdp);
    Check(preview.Preview.Contains("Requested sharing\nredirectclipboard"), "Identify requested clipboard sharing");
    Check(preview.Server.Port == 3390 && preview.Server.Gateway == "gateway.test" && preview.Server.Sharing == "None" &&
          !preview.Preview.Contains("secret-value") && !preview.Preview.Contains("unsafe"), "Import whitelist and no secret in preview");
    File.AppendAllText(rdp, "\r\nfull address:s:other.test", Encoding.Unicode);
    Reject<FormatException>(() => RdpImport.Read(rdp), "Reject ambiguous destination");
    string secret = Guid.NewGuid().ToString();
    var vault = new Vault(temp);
    vault.Create(null, sample, secret);
    Check(vault.SignInFor(sample) == SavedSignIn.Hello && new Vault(temp).Access(sample, true, null) == secret,
        "Save first password and reopen the Windows-protected vault");
    Reject<UnauthorizedAccessException>(() => vault.Access(sample, false, null), "Unverified access to stored password denied");
    var changed = sample with { User = "other" };
    vault.Access(changed, true, null, true, "replacement", sample);
    Check(!vault.MayContain(sample) && vault.Access(sample, true, null) == null &&
        vault.Access(changed, true, null) == "replacement", "Replace a profile credential without retaining the old identity");
    vault.Reset();
    vault.Create(null);
    Check(!vault.MayContain(sample), "Empty vault never prompts for unlock");
    Reject<UnauthorizedAccessException>(() => vault.Access(sample, false, null), "No consent, no vault access");
    vault.Access(sample, true, null, true, secret);
    Check(vault.MayContain(sample) && !vault.MayContain(sample with { User = "other" }) &&
          !vault.MayContain(sample with { Gateway = "gw.example" }), "Offer saved login only to matching profiles");
    string vaultFile = Path.Combine(temp, "credentials.dat");
    var legacy = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(vaultFile))!.AsObject();
    legacy.Remove("Accounts");
    legacy.Remove("Version");
    File.WriteAllText(vaultFile, legacy.ToJsonString());
    Check(vault.MayContain(sample), "Legacy vault offers unlock until its first update");
    Check(vault.Access(sample, true, null) == secret, "Windows protected storage round trip");
    Check(vault.Access(sample with { Host = "other.test" }, true, null) == null, "Credential bound to destination");
    Check(!File.ReadAllText(Path.Combine(temp, "credentials.dat")).Contains(secret), "No plaintext at rest");
    {
        var ssh = new Server { Protocol = Protocol.SSH, Host = "shell.test", Name = "Build host", Port = 22, User = sample.User };
        var keyFile = ssh with { Id = Guid.NewGuid(), KeyPath = Path.GetFullPath("test-key") };
        var profiles = new[] { sample, ssh, keyFile };
        Reject<UnauthorizedAccessException>(() => vault.Browse(false, null, profiles), "Vault labels require verification");
        var existing = vault.Browse(true, null, profiles).Single();
        Check(existing.Source == sample && existing.Matches("DEmo exaMPle") && !existing.Matches(secret),
            "An old profile password is searchable by username and name without exposing the secret");
        Reject<UnauthorizedAccessException>(() => vault.Assign(ssh, ssh, existing, false, null), "Linking requires verification");
        Reject<InvalidOperationException>(() => vault.Assign(keyFile, keyFile, existing, true, null), "Never use shared passwords as private key passphrases");
        Reject<InvalidOperationException>(() => vault.Assign(changed, sample, existing, true, null), "Prevent silent username substitution");
        vault.Assign(ssh, ssh, existing, true, null);
        var reopened = new Vault(temp);
        var linked = reopened.Browse(true, null, profiles, ssh).Single();
        Check(linked.Assigned && linked.Source == null && linked.Connections.Length == 2 && linked.Matches("buiLD shell.test") &&
            reopened.Access(sample, true, null) == secret && reopened.Access(ssh, true, null) == secret,
            "Promote an existing password and share across RDP and SSH after restart");
        Check(!reopened.MayContain(ssh with { Host = "another.test" }) && !reopened.MayContain(ssh with { Port = 23 }) &&
            !reopened.MayContain(ssh with { Id = Guid.NewGuid() }) && reopened.Access(sample with { Gateway = "gw.example" }, true, null) == null,
            "Shared credentials are still bound to each exact destination");
        var rotated = Guid.NewGuid().ToString();
        var renamed = vault.Store(linked, "Team account", sample.User, rotated, true, null);
        Check(vault.Access(sample, true, null) == rotated && vault.Access(ssh, true, null) == rotated &&
            new[] { rotated, sample.User, renamed.Name, linked.Id.ToString() }.All(text => !File.ReadAllText(vaultFile).Contains(text)),
            "Rotate both passwords with no plain labels, links or passwords in the vault index");
        vault.Access(ssh, true, null, true, secret);
        Check(vault.Access(ssh, true, null) == secret && vault.Access(sample, true, null) == rotated,
            "Replacing one password detaches that profile only");
        vault.Delete(renamed, true, null);
        Check(!vault.MayContain(sample) && vault.Access(ssh, true, null) == secret, "Deletion only clears linked sign-ins");
        Reject<InvalidOperationException>(() => vault.Assign(sample, sample, renamed, true, null), "Reject a stale selection");
        vault.Access(ssh, true, null, true);
        vault.Access(sample, true, null, true, secret);
    }
    vault.Access(sample, true, null, true);
    Check(vault.Access(sample, true, null) == null && !vault.MayContain(sample), "Forget credential and update profile index");
    vault.Reset();
    Reject<FormatException>(() => vault.Create("1234"), "Reject weak PIN length");
    vault.Create("12940863");
    vault.Access(sample, false, "12940863", true, secret);
    var standalone = vault.Store(null, "Personal vault", changed.User, secret, false, "12940863");
    Check(standalone.Connections.Length == 0 && !vault.MayContain(changed), "Adding a named password does not authorize a destination");
    Reject<FormatException>(() => vault.Store(null, "PERSONAL VAULT", changed.User, secret, false, "12940863"), "Reject duplicate credential labels");
    vault.Assign(changed, sample, standalone, false, "12940863");
    Check(!vault.MayContain(sample) && vault.SignInFor(changed) == SavedSignIn.Pin &&
        vault.Access(changed, false, "12940863") == secret, "Assigning a PIN-protected credential changes the account and retires the old link");
    vault.Access(changed, false, "12940863", true);
    Check(vault.Browse(false, "12940863", [changed]).Single().Connections.Length == 0, "Forgetting one link keeps its named credential");
    vault.Access(sample, false, "12940863", true, secret);
    Reject<UnauthorizedAccessException>(() => vault.Access(sample, false, "12345678"), "Wrong PIN");
    Check(vault.Access(sample, false, "12940863") == secret, "PIN protected storage");
    Reject<UnauthorizedAccessException>(() => vault.SwitchToHello("12940863", false), "Require Hello to switch from PIN");
    Reject<UnauthorizedAccessException>(() => vault.SwitchToHello("00000000", true), "Require old PIN to switch to Hello");
    Check(vault.UsesPin && vault.Access(sample, false, "12940863") == secret, "Failed switch preserves the PIN vault");
    vault.SwitchToHello("12940863", true);
    Check(!vault.UsesPin && new Vault(temp).Access(sample, true, null) == secret &&
        vault.Browse(true, null, [sample]).Any(c => c.Id == standalone.Id), "Move reusable and personal credentials to Hello without reset");
    vault.Reset();
    vault.Create("12940863");
    for (int i = 0; i < 3; i++)
        Reject<UnauthorizedAccessException>(() => vault.Access(sample, false, "12345678"), "Count failed unlock");
    Reject<InvalidOperationException>(() => new Vault(temp).Access(sample, false, "12940863"), "Cooldown survives restart");
    vault.Reset();
    Check(!vault.Exists, "Reset clears vault");
    vault.Create(null, password: secret, initial: standalone);
    Check(vault.Browse(true, null, []).Single().Id == standalone.Id && !vault.MayContain(changed),
        "Create a new protected vault and its first reusable credential together");
    vault.Assign(changed, changed, standalone, true, null);
    Check(vault.Access(changed, true, null) == secret, "First credential is usable after assignment");
    vault.Reset();
    string report = Status.Failure(new Exception(secret + sample.Address)).Report(Protocol.RDP);
    Check(!report.Contains(secret) && !report.Contains(sample.Host), "Diagnostic redaction");
    var handshake = Status.Rdp(263, false, new RdpDetails(true, 7, -2, 99, secret + sample.Address));
    var codes = handshake.Report(Protocol.RDP);
    Check(handshake.Phase == Phase.Failed && handshake.Message.Contains("263") &&
        handshake.Message.Contains("certificate") && !handshake.Message.Contains("rejected"), "RDP 263 gives guidance without assuming a bad password");
    Check(codes.Contains("Extended 7") && codes.Contains("Logon -2") && codes.Contains("Fatal 99") &&
        !codes.Contains(secret) && !codes.Contains(sample.Host), "Report includes numeric causes but omits Windows message text");
    var mismatch = new RdpCertificate("desktop.test", "hash", DateTime.Now.AddDays(-1), DateTime.Now.AddDays(1),
        true, X509ChainStatusFlags.UntrustedRoot, true);
    Check(mismatch.Problems().Count() == 2, "Explain name mismatch and unknown issuer independently");
    var trusted = mismatch with { WrongName = false, Chain = X509ChainStatusFlags.NoError };
    Check(!trusted.Problems().Any(), "No diagnostic errors for a matching, trusted certificate");
    Check((trusted with { Until = DateTime.Now.AddMinutes(-1) }).Problems().Any() &&
          (trusted with { From = DateTime.Now.AddMinutes(1) }).Problems().Any() &&
          (trusted with { Chain = X509ChainStatusFlags.Revoked }).Problems().Any() &&
          (trusted with { CredSsp = false }).Problems().Any(), "Certificate diagnostics retain validity, revocation and CredSSP warnings");
    Reject<InvalidOperationException>(() => RdpCertificate.Inspect(sample with { Gateway = "gw.example" }, default)
        .GetAwaiter().GetResult(), "Certificate diagnostics never bypass RD Gateway");
    Reject<InvalidOperationException>(() => RdpCertificate.Inspect(sample with { Protocol = Protocol.SSH }, default)
        .GetAwaiter().GetResult(), "Certificate diagnostics limited to RDP");
    Check(Status.Rdp(123456, false).Message.Contains("123456"), "Unknown RDP codes remain visible");
    var authFailure = Status.Rdp(14087, false, dropped);
    Check(authFailure.Phase == Phase.Failed && authFailure.Message.Contains("Authentication failed") &&
        !authFailure.CanWatch(pc) && !Status.CanRecover(authFailure.Code, 1), "RDP authentication failure stays visible without retry");
    Check(Status.Rdp(260,false).Message.Contains("Name") && Status.Rdp(264,false).Message.Contains("Timed out") &&
        Status.Rdp(2055,false).Message.Contains("Sign-in") && Status.Rdp(6919,false).Message.Contains("Identity") &&
        Status.Rdp(0,true).Message.Contains("gateway"), "RDP failure categories");
    Console.WriteLine($"{count} checks passed");
}
finally { Directory.Delete(temp, true); }
