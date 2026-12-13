using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System.Diagnostics;
using System.Text.Json;

namespace MyRDP;

internal sealed partial class RdpSurface
{
    internal ToolLink? SwapSmokeTools(ToolLink? fixture)
    {
        if (!App.Smoke || server.Host != "127.0.0.1") throw new InvalidOperationException();
        var old = Tools;
        Tools = fixture;
        return old;
    }
}

public sealed partial class MainWindow
{
    private static Process SmokeMcpClient(string key)
    {
        var start = new ProcessStartInfo(Environment.ProcessPath!, "--mcp") {
            UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, CreateNoWindow = true
        };
        start.Environment["MYRDP_AGENT_KEY"] = key;
        return Process.Start(start)!;
    }

    // Exercise the packaged stdio client and WinUI grant against a synthetic RDP channel.
    // The Companion runner and protocol are tested separately with real PowerShell.
    private async Task SmokePowerShellAgent(Action<bool,string> check, Live desktop, Live other)
    {
        var surface = (RdpSurface)desktop.Surface!;
        bool output = false, ended = false;
        ToolLink? fake = null;
        fake = new ToolLink(packet =>
        {
            string[] parts = packet.Split('|');
            string reply = parts[2] == ToolWire.Version ? "standby" : parts[4] switch {
                "allow" => "allowed", "begin" => Guid.NewGuid().ToString("N"), "add" => "added",
                "run" => "running", "read" when !output => "out|" + Convert.ToBase64String("42\r\n"u8),
                "read" => "exit|0|0", "end" => "ended", _ => "invalid"
            };
            if (reply.StartsWith("out|")) output = true;
            if (reply == "ended") ended = true;
            fake!.Receive(packet[..33] + reply);
        });
        var previous = surface.SwapSmokeTools(fake);
        try
        {
            var issuing = AgentAccess(desktop.Server);
            await Task.Delay(350);
            var form = (StackPanel)((StackPanel)((ScrollViewer)currentDialog!.Content).Content).Children[0];
            var checks = form.Children.OfType<CheckBox>().ToList();
            var shell = checks.Single(b => b.Content.ToString() == "Allow direct PowerShell via Companion");
            check(shell.IsChecked == false, "Direct PowerShell defaults off");
            checks[1].IsChecked = false;
            shell.IsChecked = true;
            await Task.Delay(250);
            await Capture("powershell-grant", currentDialog);
            Invoke(FindButton(currentDialog!, "Issue key")!);
            for (int i = 0; i < 50 && currentDialog?.CloseButtonText != "Done"; i++) await Task.Delay(50);
            string secret = agent!.Key;
            var attached = await AgentGrant.Request(secret, new(AgentAction.Control));
            await issuing;
            check(attached.Success && controlledTab == desktop && !rights.Graphics && fake.PowerShellEnabled,
                "PowerShell grant binds to the approved desktop independently of graphics");
            Tabs.SelectedItem = Home;
            await Task.Delay(200);
            using var client = SmokeMcpClient(secret);
            try
            {
                var call = new { jsonrpc = "2.0", id = 1, method = "tools/call",
                    @params = new { name = "myrdp_powershell", arguments = new { controlId = control!.Id, command = "6 * 7" } } };
                await client.StandardInput.WriteLineAsync(JsonSerializer.Serialize(call));
                string? reply = await client.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10));
                using var response = JsonDocument.Parse(reply!);
                var result = response.RootElement.GetProperty("result").GetProperty("structuredContent");
                check(result.GetProperty("exitCode").GetInt32() == 0 && result.GetProperty("stdout").GetString() == "42\r\n" &&
                    result.GetProperty("stderr").GetString() == "" && !result.GetProperty("truncated").GetBoolean() &&
                    reply!.Contains("Exit code 0") && !reply.Contains("image/jpeg") &&
                    !control.HasFrame && ActiveSession == null && ShellTranscript.Text.Contains("42"),
                    "Packaged PowerShell tool returns text in a background tab with no screenshot or keyboard focus");
                client.StandardInput.Close();
                await client.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }
            finally { if (!client.HasExited) client.Kill(); }
            ShellDetails.IsChecked = true;
            await Task.Delay(350);
            check(ShellPanel.Visibility == Visibility.Visible, "Owner can expand the latest PowerShell result");
            await Capture("powershell-result");
            Invoke(HandOff);
            await Task.Delay(150);
            check(!(await AgentGrant.Request(secret, new(AgentAction.PowerShell, control!.Id, "6 * 7"))).Success,
                "Takeover blocks direct PowerShell");
            RevokeAgent();
            check(ended && ShellTranscript.Text == "", "Revocation ends the Companion grant and clears the result");
        }
        finally
        {
            RevokeAgent();
            surface.SwapSmokeTools(previous);
            Tabs.SelectedItem = other.Tab;
        }
    }

    // This is the generated loopback SSH echo service. No OS shell or real account.
    private async Task SmokeSshAgent(Action<bool,string> check, Server server)
    {
        if (!App.Smoke || server.Host != "127.0.0.1") throw new InvalidOperationException();
        library.Servers.Add(server);
        SaveDefaults(server, new(TerminalSize: 18));
        async Task<string> Issue(AgentMode mode)
        {
            var task = AgentAccess(server);
            await Task.Delay(350);
            var form = (StackPanel)((StackPanel)((ScrollViewer)currentDialog!.Content).Content).Children[0];
            form.Children.OfType<ComboBox>().First().SelectedIndex = (int)mode;
            if (mode == AgentMode.View) form.Children.OfType<CheckBox>().First().IsChecked = false;
            if (mode == AgentMode.Interactive) await Capture("agent-ssh-settings", currentDialog);
            Invoke(FindButton(currentDialog!, "Issue key")!);
            for (int i = 0; i < 50 && currentDialog?.CloseButtonText != "Done"; i++) await Task.Delay(50);
            var key = agent!.Key;
            var status = await AgentGrant.Request(key, new(AgentAction.Status));
            await task;
            check(status.Success && status.Message.Contains("SSH") && !rights.Graphics, "SSH grant advertises terminal access without Companion");
            return key;
        }

        string secret = await Issue(AgentMode.Interactive);
        var attach = await AgentGrant.Request(secret, new(AgentAction.Control)).WaitAsync(TimeSpan.FromSeconds(24));
        var live = controlledTab;
        check(attach.Success && live?.Surface is SshSurface && !live.Cell.IsLoaded && ActiveSession == null &&
            WatchAgent.Visibility == Visibility.Visible, "Open verified SSH in a hidden tab · " + attach.Message + " " +
            string.Join(", ", sessions.Values.Select(s => s.State.Message)));
        var handle = control!.Id;
        Task<AgentReply> Send(AgentAction action, string? text = null) =>
            AgentGrant.Request(secret, new AgentRequest(action, handle, text));
        async Task<bool> ReadUntil(string marker)
        {
            for (int i = 0; i < 25; i++)
            {
                var response = await Send(AgentAction.TerminalRead);
                if (response.Success && response.Message.Contains(marker)) return true;
                await Task.Delay(120);
            }
            return false;
        }
        check(await ReadUntil("loopback ready"), "Agent reads the server prompt without selecting SSH");
        using (var client = SmokeMcpClient(secret))
        {
            int seq = 0;
            async Task<string> Call(string name, object arguments)
            {
                await client.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new {
                    jsonrpc = "2.0", id = ++seq, method = "tools/call", @params = new { name, arguments }
                }));
                string? line = await client.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10));
                using var reply = JsonDocument.Parse(line!);
                var result = reply.RootElement.GetProperty("result");
                if (result.GetProperty("isError").GetBoolean()) throw new InvalidOperationException(name + " failed");
                return result.GetProperty("content")[0].GetProperty("text").GetString()!;
            }
            try
            {
                await Call("myrdp_command", new { controlId = handle, command = "agent-check" });
                check(await ReadUntil("agent-loopback-ok") &&
                    (await Call("myrdp_terminal_read", new { controlId = handle })).Contains("agent-loopback-ok"),
                    "Stdio command reaches the assigned SSH terminal and output returns over MCP");
                client.StandardInput.Close();
                await client.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }
            finally { if (!client.HasExited) client.Kill(); }
        }
        check((await Send(AgentAction.TerminalWrite, "interactive-")).Success && (await Send(AgentAction.Type, "check")).Success &&
            (await Send(AgentAction.Key, "Enter")).Success && await ReadUntil("agent-input-ok"), "Interactive input uses the same SSH shell");
        Invoke(WatchAgent);
        await Task.Delay(550);
        var web = ((WebView2)live!.Cell.Children[0]).CoreWebView2;
        check(ActiveSession == live && await web.ExecuteScriptAsync("term.options.fontSize") == "18" &&
            await web.ExecuteScriptAsync("readTerminal().includes('agent-input-ok')") == "true",
            "Owner sees agent output in the same terminal with the profile font size");
        await Capture("agent-ssh-watch");
        var preview = await ((SshSurface)live.Surface!).Snapshot();
        check(preview is { Length: > 0 }, "Owner can preview the shared SSH terminal");
        await File.WriteAllBytesAsync(Path.Combine(App.Folder, "agent-ssh-terminal.jpg"), preview!);
        Invoke(HandOff);
        await Task.Delay(150);
        check(!(await Send(AgentAction.TerminalRead)).Success && !(await Send(AgentAction.Command, "agent-check")).Success &&
            !(await Send(AgentAction.TerminalWrite, "test")).Success, "Takeover blocks terminal reads and writes");
        Invoke(HandOff);
        await Task.Delay(150);
        check(!(await Send(AgentAction.Command, "agent-check")).Success &&
            (await AgentGrant.Request(secret, new(AgentAction.Control))).Success && control.Id != handle, "SSH resume requires a new handle");
        RevokeAgent();
        await SmokeSshPaste(check, live);
        secret = await Issue(AgentMode.View);
        var viewing = await AgentGrant.Request(secret, new(AgentAction.Control));
        handle = control!.Id;
        check(viewing.Success && controlledTab == live && (await Send(AgentAction.TerminalRead)).Success &&
            !(await Send(AgentAction.Command, "agent-check")).Success && !(await Send(AgentAction.Type, "blocked")).Success,
            "Read-only SSH key reuses the terminal and cannot type or submit commands");
        CloseSession(live.Tab);
        check(control.Paused && !(await Send(AgentAction.TerminalRead)).Success, "Closing SSH pauses the assigned agent");
        RevokeAgent();
        library.Servers.Remove(server);
        preferences.Forget(server);
        SavePreferences();
        Tabs.SelectedItem = Home;
    }
}
