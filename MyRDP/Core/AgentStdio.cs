using System.Text.Json;

namespace MyRDP;

// The stdio process never opens the application's vault or profile files.
internal static class AgentStdio
{
    private const string Modern = "2026-07-28", Legacy = "2025-11-25";
    private static readonly object Info = new { name = "MyRDP", version = typeof(AgentStdio).Assembly.GetName().Version!.ToString(3) };
    private static readonly object Capabilities = new { tools = new { } };

    public static async Task Run(TextReader input, TextWriter output, string? key)
    {
        var next = input.ReadLineAsync();
        while (await next is { } line)
        {
            using var cancel = new CancellationTokenSource();
            var pending = Handle(line, key, cancel.Token);
            next = Task.Run(() => input.ReadLineAsync());
            // While the local owner decides, allow the client to withdraw this request.
            if (!pending.IsCompleted && await Task.WhenAny(pending, next) == next &&
                (await next is not string following || Cancels(following, line)))
                cancel.Cancel();
            string? reply = await pending;
            if (cancel.IsCancellationRequested) continue;
            if (reply == null) continue;
            await output.WriteLineAsync(reply);
            await output.FlushAsync();
        }
    }

    private static bool Cancels(string notification, string request)
    {
        try
        {
            using var json = JsonDocument.Parse(notification);
            using var original = JsonDocument.Parse(request);
            var root = json.RootElement;
            return root.GetProperty("method").GetString() == "notifications/cancelled" &&
                JsonElement.DeepEquals(root.GetProperty("params").GetProperty("requestId"), original.RootElement.GetProperty("id"));
        }
        catch (Exception ex) when (ex is KeyNotFoundException or JsonException or InvalidOperationException) { return false; }
    }

    private static async Task<string?> Handle(string line, string? key, CancellationToken token)
    {
        JsonElement? id = null;
        string Error(int code, string message) => JsonSerializer.Serialize(new { jsonrpc = "2.0", id, error = new { code, message } });
        string Result(object result) => JsonSerializer.Serialize(new { jsonrpc = "2.0", id, result });
        if (line.Length > 16384) return Error(-32600, "Request too long");
        try
        {
            using var document = JsonDocument.Parse(line, new() { MaxDepth = 16 });
            var root = document.RootElement;
            if (root.GetProperty("jsonrpc").GetString() != "2.0") return Error(-32600, "Invalid request");
            string? method = root.GetProperty("method").GetString();
            if (!root.TryGetProperty("id", out var requestId)) return null;
            if (requestId.ValueKind is not (JsonValueKind.String or JsonValueKind.Number)) return Error(-32600, "Invalid request ID");
            id = requestId.Clone();
            root.TryGetProperty("params", out var parameters);
            if (parameters.ValueKind == JsonValueKind.Object && parameters.TryGetProperty("_meta", out var meta) &&
                meta.TryGetProperty("io.modelcontextprotocol/protocolVersion", out var protocol) && protocol.GetString() != Modern)
                return JsonSerializer.Serialize(new { jsonrpc = "2.0", id, error = new { code = -32022,
                    message = "Unsupported protocol version", data = new { supported = new[] { Modern, Legacy } } } });
            switch (method)
            {
                case "server/discover":
                    return Result(new { supportedVersions = new[] { Modern, Legacy }, capabilities = Capabilities,
                        _meta = new Dictionary<string, object> { ["io.modelcontextprotocol/serverInfo"] = Info } });
                case "initialize":
                    return Result(new { protocolVersion = Legacy, capabilities = Capabilities, serverInfo = Info });
                case "ping": return Result(new { });
                case "tools/list":
                    return Result(new { tools = AgentTools.List() });
                case "tools/call":
                    if (AgentTools.Parse(parameters) is not { } request) return Error(-32602, "Unknown tool or invalid arguments");
                    var answer = await AgentGrant.Request(key, request, token);
                    var content = new List<object> { new { type = "text", text = answer.Message } };
                    if (answer.Success && answer.Image != null)
                        content.Add(new { type = "image", mimeType = "image/jpeg", data = answer.Image });
                    if (answer.PowerShell is { } ps)
                        return Result(new { isError = !answer.Success, content, structuredContent = new {
                            exitCode = ps.ExitCode, stdout = ps.Output, stderr = ps.Error, truncated = ps.Truncated
                        } });
                    return Result(new { isError = !answer.Success, content });
                default: return Error(-32601, "Method not found");
            }
        }
        catch (JsonException) { return Error(-32700, "Parse error"); }
        catch (Exception ex) when (ex is KeyNotFoundException or InvalidOperationException)
        {
            return Error(-32600, "Invalid request");
        }
    }
}
