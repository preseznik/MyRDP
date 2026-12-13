using System.Globalization;
using System.Security.Cryptography;

namespace MyRDP;

// Each desktop owns its transport and at most one outstanding request.
internal sealed partial class ToolLink(Action<string> send)
{
    private string session = "";
    private TaskCompletionSource<string>? waiting;
    private string? prefix;
    public bool Enabled { get; private set; }
    private bool graphicsOnly;
    private readonly SemaphoreSlim operations = new(1, 1);
    private CancellationTokenSource lifetime = new();
    public bool Busy => operations.CurrentCount == 0;

    // The Tools panel and agent share the channel. Keep discovery, approval and
    // file chunks together. A disconnect must also cancel requests still in line.
    private async Task<T> Serialize<T>(CancellationToken token, Func<CancellationToken, Task<T>> action)
    {
        using var request = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime.Token);
        await operations.WaitAsync(request.Token);
        try
        {
            request.Token.ThrowIfCancellationRequested();
            return await action(request.Token);
        }
        finally { operations.Release(); }
    }

    public void Reset()
    {
        using var old = lifetime;
        lifetime = new();
        old.Cancel();
        Clear();
    }

    private void Clear()
    {
        string previous = session;
        shellGrant = null;
        Enabled = graphicsOnly = false;
        session = "";
        waiting?.TrySetCanceled();
        if (previous == "") return;
        try { send(Guid.NewGuid().ToString("N") + "|" + previous + "|revoke"); }
        catch (Exception ex) when (ex is OperationCanceledException or InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            // On a broken channel the companion clears approval on session disconnect.
        }
    }

    public Task<string> Open(CancellationToken token, bool activate = true) =>
        Serialize(token, ct => OpenCore(ct, activate));

    private async Task<string> OpenCore(CancellationToken token, bool activate)
    {
        if (session == "") session = Guid.NewGuid().ToString("N");
        string current = session;
        Enabled = false;
        try
        {
            // The first discovery packet can arrive before the channel reader opens.
            // Use a fresh request ID for one retry. Never repeat approval or tool actions.
            string result;
            try { result = await Request(ToolWire.Version, token); }
            catch (TimeoutException) when (session == current)
            {
                result = await Request(ToolWire.Version, token);
            }
            if (activate && result == "standby" && session == current)
                result = await Request("enable", token);
            token.ThrowIfCancellationRequested();
            if (session != current) throw new OperationCanceledException();
            Enabled = result == "active";
            if (result != "standby") graphicsOnly = false;
            return result;
        }
        catch
        {
            if (session == current) Clear();
            throw;
        }
    }

    public void Receive(string reply)
    {
        if (prefix == null || reply.Length > 33 + ToolWire.MaxGraphics + 1 || !reply.StartsWith(prefix, StringComparison.Ordinal)) return;
        waiting?.TrySetResult(reply[prefix.Length..].TrimEnd('\0'));
    }

    public Task<string> FindCompanion(CancellationToken token, Func<Task>? start = null) =>
        Serialize(token, ct => FindCompanionCore(ct, start));

    private async Task<string> FindCompanionCore(CancellationToken token, Func<Task>? start)
    {
        // Only a missing discovery reply can trigger launch. Never repeat a
        // launch or treat a declined/timed-out approval as a missing process.
        for (int attempt = 0; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            try { return await OpenCore(token, activate: false); }
            catch (Exception ex) when (start != null && attempt < 3 &&
                ex is TimeoutException or System.Runtime.InteropServices.COMException)
            {
                token.ThrowIfCancellationRequested();
                if (attempt == 0) await start();
                await Task.Delay(750, token);
            }
        }
    }

    public Task<bool> PrepareGraphics(CancellationToken token, Func<Task>? start = null) =>
        Serialize(token, ct => PrepareGraphicsCore(ct, start));

    private async Task<bool> PrepareGraphicsCore(CancellationToken token, Func<Task>? start)
    {
        if (await FindCompanionCore(token, start) != "standby") return Enabled;
        if (await Request("diagnostics", token) == "graphics") return graphicsOnly = true;
        // Existing companions require the remote owner's regular session approval.
        return await OpenCore(token, activate: true) == "active";
    }

    public Task<string> DesktopInfo(CancellationToken token) => Serialize(token, ct => Request("laninfo", ct));

    public Task<string> OpenDisplay(CancellationToken token) => Serialize(token, ct =>
        Enabled ? Request("displaysettings", ct) : throw new InvalidOperationException("Approve Tools first."));

    public Task<string> Pair(string pin, CancellationToken token) => Serialize(token, ct =>
        Enabled && ShareTrust.Valid(pin) ? Request("pair|" + pin, ct) :
            throw new InvalidOperationException("Approve Tools in this desktop first."));

    public Task<GraphicsResult> CheckGraphics(int bits, CancellationToken token) =>
        Serialize(token, ct => CheckGraphicsCore(bits, ct));

    private async Task<GraphicsResult> CheckGraphicsCore(int bits, CancellationToken token)
    {
        if (!(Enabled || graphicsOnly) || bits is not (32 or 64)) throw new InvalidOperationException("Approve Tools in this desktop first.");
        string current = session;
        string json = await Request("graphics" + bits, token);
        token.ThrowIfCancellationRequested();
        if (!(Enabled || graphicsOnly) || session != current) throw new OperationCanceledException();
        return GraphicsResult.Parse(json, bits);
    }

    private async Task<string> Request(string command, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (waiting != null) throw new InvalidOperationException("The companion is busy.");
        prefix = Guid.NewGuid().ToString("N") + "|";
        waiting = new(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            send(prefix + session + "|" + command);
            double seconds = command is ToolWire.Version or "laninfo" ? 1.5 :
                command.StartsWith("ps|", StringComparison.Ordinal) && command.Contains("|allow|") ? 75 :
                command == "enable" || command.StartsWith("run|", StringComparison.Ordinal) ||
                command.StartsWith("pair|", StringComparison.Ordinal) ? 90 : 12;
            var response = await waiting.Task.WaitAsync(TimeSpan.FromSeconds(seconds), token);
            if (response == "locked") Enabled = graphicsOnly = false;
            return response;
        }
        finally { waiting = null; prefix = null; }
    }

    public Task<string> Execute(string action, string name, string hash, string path,
        Action<int> progress, CancellationToken token) =>
        Serialize(token, ct => ExecuteCore(action, name, hash, path, progress, ct));

    private async Task<string> ExecuteCore(string action, string name, string hash, string path,
        Action<int> progress, CancellationToken token)
    {
        if (!Enabled) throw new InvalidOperationException("Enable Tools in this desktop first.");
        if (!ToolWire.ValidTool(name, hash) || action is not ("status" or "copy" or "run" or "delete"))
            throw new InvalidOperationException("Invalid tool or action.");
        if (action != "copy") return await Request($"{action}|{name}|{hash}|0", token);
        string current = session;
        using var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (file.Length is <= 0 or > ToolWire.MaxFile) throw new InvalidOperationException("Choose a file up to 256 MB.");
        if (Convert.ToHexString(await SHA256.HashDataAsync(file, token)) != hash)
            throw new InvalidOperationException("The local file changed. Choose it again to review the new hash.");
        if (current != session || !Enabled) throw new OperationCanceledException();
        file.Position = 0;
        var response = await Request($"copy|{name}|{hash}|{file.Length}", token);
        if (response != "send") return response;
        try
        {
            var buffer = new byte[ToolWire.Chunk * ToolWire.Batch];
            while (file.Position < file.Length)
            {
                int count = await file.ReadAsync(buffer, token);
                if (count == 0) throw new EndOfStreamException();
                for (int i = 0; i < count; i += ToolWire.Chunk)
                {
                    token.ThrowIfCancellationRequested();
                    if (current != session || !Enabled) throw new OperationCanceledException();
                    send("+" + current + "|" + Convert.ToBase64String(buffer, i, Math.Min(ToolWire.Chunk, count - i)));
                }
                if (await Request("sync", token) != file.Position.ToString(CultureInfo.InvariantCulture))
                    throw new IOException("Incomplete transfer.");
                progress((int)(file.Position * 100 / file.Length));
            }
            return await Request("finish", token);
        }
        catch
        {
            try { send(Guid.NewGuid().ToString("N") + "|" + current + "|abort"); }
            catch (Exception) { /* The other end also expires abandoned transfers. */ }
            throw;
        }
    }
}
