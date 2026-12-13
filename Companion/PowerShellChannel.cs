using System;
using System.Diagnostics;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace MyRDP;

// Owned by one RDP channel reader. Authorization is separate from Tools and standby diagnostics.
// Polling keeps the reader available for cancellation while PowerShell runs.
internal sealed class PowerShellChannel(Func<int, bool> approve, Action<string> show, CancellationToken session,
    Func<string, CancellationToken, PowerShellCommand>? execute = null) : IDisposable
{
    private readonly Stopwatch idle = new();
    private readonly Stopwatch age = new();
    private TimeSpan lifetime;
    private string? grant, job;
    private string input = "";
    private Task<PowerShellCommand>? running;
    private CancellationTokenSource? stop;
    private string? stdout, stderr;

    private void ClearJob()
    {
        stop?.Cancel();
        stop?.Dispose();
        stop = null;
        running = null;
        job = stdout = stderr = null;
        input = "";
        idle.Reset();
    }

    public void Dispose()
    {
        grant = null;
        ClearJob();
    }

    internal void Expire()
    {
        if (grant == null) return;
        if (session.IsCancellationRequested || age.Elapsed >= lifetime)
        {
            Dispose();
            show("PowerShell permission expired.");
        }
        else if (job != null && idle.Elapsed > TimeSpan.FromSeconds(15))
        {
            ClearJob();
            show("PowerShell request stopped. Client no longer responding.");
        }
    }

    internal string Receive(string frame)
    {
        Expire();
        var parts = frame.Split('|');
        if (session.IsCancellationRequested) return "denied";
        if (frame.Length > 730 || parts.Length < 3 || !Guid.TryParseExact(parts[1], "N", out _)) return "invalid";
        string id = parts[1], action = parts[2];
        if (action == "allow" && parts.Length == 4 && int.TryParse(parts[3], out int minutes) &&
            minutes is 15 or 60 or 240 or 480)
        {
            Dispose();
            if (!approve(minutes) || session.IsCancellationRequested) return "declined";
            grant = id;
            lifetime = TimeSpan.FromMinutes(minutes);
            age.Restart();
            show("PowerShell approved for this RDP session. Pause tools to stop.");
            return "allowed";
        }
        if (grant == null) return "denied";
        if (id == grant && action == "end")
        {
            Dispose();
            show("PowerShell permission cleared.");
            return "ended";
        }
        if (id == grant && action == "begin" && parts.Length == 3)
        {
            if (job != null) return "busy";
            idle.Restart();
            return job = Guid.NewGuid().ToString("N");
        }
        if (id != job) return "denied";
        idle.Restart();
        if (action == "stop")
        {
            ClearJob();
            show("PowerShell request cancelled.");
            return "stopped";
        }
        if (action == "add" && running == null && parts.Length == 5 && parts[3] == input.Length.ToString() &&
            parts[4].Length is > 0 and <= ToolWire.ScriptChunk && input.Length + parts[4].Length <= ToolWire.ScriptLimit * 4)
        {
            input += parts[4];
            return "added";
        }
        if (action == "run" && parts.Length == 4 && running == null && parts[3] == input.Length.ToString())
        {
            string script;
            try { script = new UTF8Encoding(false, true).GetString(Convert.FromBase64String(input)); }
            catch (Exception ex) when (ex is FormatException or DecoderFallbackException) { return "invalid"; }
            if (!ToolWire.ValidScript(script)) return "invalid";
            input = "";
            stop = CancellationTokenSource.CreateLinkedTokenSource(session);
            stop.CancelAfter(TimeSpan.FromSeconds(30));
            var token = stop.Token;
            show("Running agent PowerShell. Pause tools to stop.\n" + script);
            running = Task.Run(() => (execute ?? PowerShellCommand.Run)(script, token), token);
            return "running";
        }
        if (action != "read" || parts.Length != 3 || running == null) return "invalid";
        if (running.IsFaulted || running.IsCanceled || !running.IsCompleted && stop!.IsCancellationRequested)
        {
            _ = running.Exception;
            bool timeout = stop!.IsCancellationRequested;
            ClearJob();
            show(timeout ? "PowerShell timed out." : "PowerShell could not finish.");
            return timeout ? "timeout" : "failed";
        }
        if (!running.IsCompleted) return "running";
        var result = running.Result;
        stdout ??= Convert.ToBase64String(Encoding.UTF8.GetBytes(result.Output));
        stderr ??= Convert.ToBase64String(Encoding.UTF8.GetBytes(result.Error));
        if (stdout.Length != 0) return "out|" + Take(ref stdout);
        if (stderr.Length != 0) return "err|" + Take(ref stderr);
        ClearJob();
        show($"PowerShell exited with code {result.ExitCode}. Pause tools to revoke access.");
        return $"exit|{result.ExitCode}|{(result.Truncated ? 1 : 0)}";
    }

    private static string Take(ref string data)
    {
        int n = Math.Min(data.Length, ToolWire.ScriptChunk);
        string part = data.Substring(0, n);
        data = data.Substring(n);
        return part;
    }
}
