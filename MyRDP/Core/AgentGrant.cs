using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text.Json;

namespace MyRDP;

internal record AgentReply(bool Success, string Message, string? Image = null, PowerShellResult? PowerShell = null);

// One local endpoint per grant. Authenticate the full request, including input.
internal sealed class AgentGrant(int minutes = 60) : IDisposable
{
    private readonly byte[] key = RandomNumberGenerator.GetBytes(32);
    private readonly CancellationTokenSource lifetime = new(TimeSpan.FromMinutes(minutes));
    public DateTimeOffset Expires { get; } = DateTimeOffset.Now.AddMinutes(minutes);
    private static string Pipe(byte[] secret) => "MyRDP-" + Convert.ToHexString(SHA256.HashData(secret));
    private static byte[] Sign(byte[] secret, byte[] challenge, byte[] payload)
    {
        byte[] message = [.. challenge, .. payload];
        return HMACSHA256.HashData(secret, message);
    }
    public string Key => Convert.ToHexString(key);
    public CancellationToken Token => lifetime.Token;
    public bool Expired => lifetime.IsCancellationRequested;
    public void Dispose()
    {
        lifetime.Cancel();
        CryptographicOperations.ZeroMemory(key);
    }

    public async Task Listen(Func<AgentRequest, CancellationToken, Task<AgentReply>> approve)
    {
        while (!Expired)
        {
            using var pipe = new NamedPipeServerStream(Pipe(key), PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            try
            {
                await pipe.WaitForConnectionAsync(lifetime.Token);
                using var call = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                call.CancelAfter(TimeSpan.FromSeconds(4));
                byte[] challenge = RandomNumberGenerator.GetBytes(32);
                await pipe.WriteAsync(challenge, call.Token);
                byte[] header = new byte[36];
                await pipe.ReadExactlyAsync(header, call.Token);
                int size = BitConverter.ToInt32(header);
                if (size is < 1 or > 16384) continue;
                byte[] payload = new byte[size];
                await pipe.ReadExactlyAsync(payload, call.Token);
                if (!CryptographicOperations.FixedTimeEquals(Sign(key, challenge, payload), header.AsSpan(4))) continue;
                var request = JsonSerializer.Deserialize<AgentRequest>(payload);
                if (request?.Valid() != true) continue;
                call.CancelAfter(TimeSpan.FromSeconds(90));
                var disconnected = pipe.ReadAsync(new byte[1].AsMemory(), call.Token).AsTask();
                var decision = approve(request, call.Token);
                if (await Task.WhenAny(disconnected, decision) == disconnected) call.Cancel();
                var reply = await decision;
                call.Token.ThrowIfCancellationRequested();
                var data = JsonSerializer.SerializeToUtf8Bytes(reply);
                await pipe.WriteAsync(BitConverter.GetBytes(data.Length), call.Token);
                await pipe.WriteAsync(data, call.Token);
                // Let the client finish reading before Windows discards the pipe buffer.
                call.CancelAfter(TimeSpan.FromSeconds(2));
                await disconnected;
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or JsonException) { }
        }
    }

    public static async Task<AgentReply> Request(string? keyText, AgentRequest request, CancellationToken token = default)
    {
        if (keyText?.Length != 64 || !keyText.All(char.IsAsciiHexDigit) || !request.Valid())
            return new(false, "Provide a current MyRDP agent key.");
        byte[] secret = Convert.FromHexString(keyText);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(95));
        using var pipe = new NamedPipeClientStream(".", Pipe(secret), PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, System.Security.Principal.TokenImpersonationLevel.Identification);
        try
        {
            await pipe.ConnectAsync(1500, timeout.Token);
            byte[] challenge = new byte[32];
            await pipe.ReadExactlyAsync(challenge, timeout.Token);
            byte[] payload = JsonSerializer.SerializeToUtf8Bytes(request);
            byte[] proof = [.. BitConverter.GetBytes(payload.Length), .. Sign(secret, challenge, payload), .. payload];
            await pipe.WriteAsync(proof, timeout.Token);
            var size = new byte[4];
            await pipe.ReadExactlyAsync(size, timeout.Token);
            int length = BitConverter.ToInt32(size);
            if (length is > 0 and <= 4_194_304)
            {
                var data = new byte[length];
                await pipe.ReadExactlyAsync(data, timeout.Token);
                if (JsonSerializer.Deserialize<AgentReply>(data) is { } reply) return reply;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TimeoutException or OperationCanceledException or JsonException) { }
        finally { CryptographicOperations.ZeroMemory(secret); }
        return new(false, "MyRDP did not answer. Check the app is open, both executables match and the key is current. Do not retry repeatedly.");
    }
}
