using System.Text;

namespace MyRDP;

internal record PowerShellResult(int ExitCode, string Output, string Error, bool Truncated)
{
    internal string Summary => $"Windows PowerShell · Exit code {ExitCode}" + (Truncated ? " · Output truncated" : "") +
        (Output.Length == 0 ? "" : "\n" + Output.TrimEnd('\r', '\n')) +
        (Error.Length == 0 ? "" : "\nstderr\n" + Error.TrimEnd('\r', '\n'));
}

internal sealed partial class ToolLink
{
    private string? shellGrant;
    internal bool PowerShellEnabled => shellGrant != null;

    internal Task AuthorizePowerShell(int minutes, CancellationToken token) => Serialize(token, async ct =>
    {
        EndPowerShell();
        if (await OpenCore(ct, activate: false) is not ("active" or "standby"))
            throw new InvalidOperationException("Start Companion 0.8.0 or later in this RDP session.");
        var grant = Guid.NewGuid().ToString("N");
        try
        {
            string answer = await Request($"ps|{grant}|allow|{minutes}", ct);
            ct.ThrowIfCancellationRequested();
            if (answer != "allowed")
                throw new InvalidOperationException(answer == "declined" ? "PowerShell access declined. No key issued." :
                    "Update Companion to 0.8.0 or later in this RDP session to allow PowerShell.");
            shellGrant = grant;
            return true;
        }
        catch { NotifyShell(grant, "end"); throw; }
    });

    internal void EndPowerShell()
    {
        if (shellGrant is not { } grant) return;
        shellGrant = null;
        NotifyShell(grant, "end");
    }

    private void NotifyShell(string id, string action)
    {
        if (session.Length == 0) return;
        try { send($"{Guid.NewGuid():N}|{session}|ps|{id}|{action}"); }
        catch (Exception ex) when (ex is OperationCanceledException or InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            // Channel loss also revokes access in Companion.
        }
    }

    internal Task<PowerShellResult> RunPowerShell(string command, CancellationToken token) => Serialize(token, async ct =>
    {
        if (shellGrant is not { } grant || !ToolWire.ValidScript(command))
            throw new InvalidOperationException("PowerShell permission is unavailable. Issue a new PowerShell key for this session.");
        async Task<string> Exchange(string request)
        {
            ct.ThrowIfCancellationRequested();
            if (grant != shellGrant) throw new OperationCanceledException();
            string response = await Request("ps|" + request, ct);
            ct.ThrowIfCancellationRequested();
            if (grant != shellGrant) throw new OperationCanceledException();
            if (response is "denied" or "locked")
            {
                shellGrant = null;
                throw new InvalidOperationException("Companion cleared PowerShell permission. Check the session before issuing another key.");
            }
            if (response == "timeout") throw new TimeoutException();
            return response;
        }
        var job = await Exchange(grant + "|begin");
        if (!Guid.TryParseExact(job, "N", out _))
            throw new InvalidOperationException("Companion could not accept a PowerShell command. Check the remote session.");
        try
        {
            string data = Convert.ToBase64String(Encoding.UTF8.GetBytes(command));
            for (int i = 0; i < data.Length; i += ToolWire.ScriptChunk)
            {
                string chunk = data.Substring(i, Math.Min(ToolWire.ScriptChunk, data.Length - i));
                if (await Exchange($"{job}|add|{i}|{chunk}") != "added") throw new InvalidDataException();
            }
            var output = new StringBuilder();
            var error = new StringBuilder();
            string reply = await Exchange($"{job}|run|{data.Length}");
            while (true)
            {
                if (reply == "running") await Task.Delay(150, ct);
                else if (reply.StartsWith("out|") || reply.StartsWith("err|"))
                {
                    var stream = reply[0] == 'o' ? output : error;
                    if (reply.Length <= 4 || stream.Length + reply.Length - 4 > ToolWire.OutputLimit * 4)
                        throw new InvalidDataException();
                    stream.Append(reply.AsSpan(4));
                }
                else if (reply.Split('|') is ["exit", var code, "0" or "1"] && int.TryParse(code, out var exit))
                {
                    static string Decode(StringBuilder s) => Encoding.UTF8.GetString(Convert.FromBase64String(s.ToString()));
                    return new PowerShellResult(exit, Decode(output), Decode(error), reply.EndsWith('1'));
                }
                else throw new InvalidDataException();
                reply = await Exchange(job + "|read");
            }
        }
        catch { NotifyShell(job, "stop"); throw; }
    });
}
