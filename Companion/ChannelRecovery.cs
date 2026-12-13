using System;
using System.Threading;
using System.Threading.Tasks;

namespace MyRDP;

internal static class ChannelRecovery
{
    // A timed WTS read can return ERROR_IO_INCOMPLETE (996) while the channel is idle.
    // Keep the receiver, its approval and any unfinished batch until a real break.
    internal static bool IsIdle(int error) => error is 0 or 121 or 258 or 996 or 1460;

    // Only re-open our channel within the same Windows session. Never replay a command.
    internal static async Task Watch(Func<string> serve, Action<string> status, CancellationToken token)
    {
        int seconds = 1;
        while (!token.IsCancellationRequested)
        {
            string reason = await Task.Run(serve, token);
            if (token.IsCancellationRequested) return;
            status($"{reason} Retrying in {seconds}s…");
            await Task.Delay(TimeSpan.FromSeconds(seconds), token);
            seconds = Math.Min(5, seconds * 2);
        }
    }
}
