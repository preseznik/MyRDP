using MyRDP;
using System.Text;
using System.Text.Json;

internal static class PowerShellTests
{
    internal static async Task Run(string temp, Action<bool, string> check)
    {
        var handle = Guid.NewGuid().ToString("N");
        AgentRequest? Parse(string args)
        {
            using var json = JsonDocument.Parse("{\"name\":\"myrdp_powershell\",\"arguments\":" + args + "}");
            return AgentTools.Parse(json.RootElement);
        }
        check(Parse(JsonSerializer.Serialize(new { controlId = handle, command = "1+1\n2+2" }))?.Action == AgentAction.PowerShell &&
            Parse(JsonSerializer.Serialize(new { controlId = handle, command = " " })) == null &&
            Parse(JsonSerializer.Serialize(new { controlId = handle, command = "1", host = "other" })) == null &&
            Parse(JsonSerializer.Serialize(new { controlId = handle, command = new string('x', 2049) })) == null,
            "PowerShell tool accepts bounded scripts and cannot select a host");

        using var session = new CancellationTokenSource();
        bool allow = false;
        int approvals = 0, executions = 0;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        PowerShellCommand Execute(string text, CancellationToken token)
        {
            Interlocked.Increment(ref executions);
            if (text == "wait-fixture")
            {
                started.TrySetResult();
                token.WaitHandle.WaitOne(5000);
                if (token.IsCancellationRequested) cancelled.TrySetResult();
                token.ThrowIfCancellationRequested();
            }
            return PowerShellCommand.Run(text, token);
        }
        using var receiver = new ToolReceiver(temp, () => true, (_, _) => false, _ => { },
            powershell: new PowerShellChannel(m => { approvals++; return allow && m == 15; }, _ => { }, session.Token, Execute));
        var packets = new List<string>();
        string Dispatch(string message)
        {
            byte[] data = Encoding.Unicode.GetBytes(message);
            if (data.Length > 1598) throw new Exception("Oversized RDP packet");
            byte[] reply = receiver.Receive(data, data.Length)!;
            if (reply.Length > 1598) throw new Exception("Oversized RDP reply");
            return Encoding.Unicode.GetString(reply);
        }
        ToolLink? link = null;
        link = new ToolLink(packet => { packets.Add(packet); link!.Receive(Dispatch(packet)); });
        async Task<bool> Refused(Func<Task> request)
        {
            try { await request(); return false; }
            catch (InvalidOperationException) { return true; }
        }
        check(await link.Open(default) == "active" && await Refused(() => link.RunPowerShell("1", default)) &&
            await Refused(() => link.AuthorizePowerShell(15, default)) && !link.PowerShellEnabled && approvals == 1 && executions == 0,
            "Tools approval and declined shell access cannot execute commands");
        allow = true;
        await link.AuthorizePowerShell(15, default);
        string script = "[Console]::Error.WriteLine('warning')\nWrite-Output \"Živjo | 世界 $((2+3))\"\n# " + new string('ž', 1900);
        var first = await link.RunPowerShell(script, default);
        check(first.ExitCode == 0 && first.Output.Trim() == "Živjo | 世界 5" && first.Error.Trim() == "warning" && !first.Truncated,
            "Windows PowerShell returns separate Unicode stdout and stderr across RDP chunks");
        string marker = Guid.NewGuid().ToString("N");
        var argsCheck = PowerShellCommand.Run($"if ([Environment]::CommandLine.Contains('{marker}')) {{ exit 1 }}; '{marker}'", default);
        check(argsCheck.ExitCode == 0 && argsCheck.Output.Trim() == marker, "Script input stays out of process arguments");
        string run = packets.Single(p => p.Contains("|run|"));
        string wrong = run.Substring(0, 33) + Guid.NewGuid().ToString("N") + run.Substring(65);
        check(Dispatch(run).EndsWith("|denied") && Dispatch(wrong).EndsWith("|denied") && executions == 1,
            "Replayed execution and wrong RDP session are refused");
        var second = await link.RunPowerShell("'x' * 22000; [Console]::Error.WriteLine('fixture-error'); exit 7", default);
        check(second.ExitCode == 7 && second.Error.Trim() == "fixture-error" && second.Output.Length == ToolWire.OutputLimit &&
            second.Truncated && approvals == 2, "Truncated output and nonzero exit survive one authorization");
        using var takeover = new CancellationTokenSource();
        var blocked = link.RunPowerShell("wait-fixture", takeover.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        takeover.Cancel();
        try { await blocked; throw new Exception("Takeover failed"); } catch (OperationCanceledException) { }
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        check(!link.Busy && link.PowerShellEnabled, "Takeover cancels a running request and releases the RDP channel");
        link.EndPowerShell();
        check(!link.PowerShellEnabled && await Refused(() => link.RunPowerShell("1", default)) &&
            Dispatch(packets.First(p => p.EndsWith("|begin"))).EndsWith("|denied"),
            "Ending a key clears Companion permission without another prompt");
        await link.AuthorizePowerShell(15, default);
        link.Reset();
        check(!link.PowerShellEnabled && !link.Enabled && await Refused(() => link.RunPowerShell("1", default)),
            "Disconnect clears PowerShell and Tools approvals");
        await link.AuthorizePowerShell(15, default);
        check(link.PowerShellEnabled && !link.Enabled, "Direct authorization works without granting file or graphics access");
        session.Cancel();
        receiver.Expire();
        check(await Refused(() => link.RunPowerShell("1", default)) && !link.PowerShellEnabled,
            "Companion session cancellation prevents another PowerShell command");
        using var old = new ToolReceiver(temp, () => true, (_, _) => false, _ => { });
        ToolLink? previous = null;
        previous = new ToolLink(packet =>
        {
            byte[] data = Encoding.Unicode.GetBytes(packet);
            previous!.Receive(Encoding.Unicode.GetString(old.Receive(data, data.Length)!));
        });
        check(await Refused(() => previous.AuthorizePowerShell(15, default)) && !previous.PowerShellEnabled,
            "Older Companion fails closed without keyboard fallback");
    }
}
