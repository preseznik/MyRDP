using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace MyRDP;

// One invocation per request. No elevation, shell association, profile, or console input.
internal sealed class PowerShellCommand
{
    internal int ExitCode;
    internal string Output = "", Error = "";
    internal bool Truncated;

    internal static PowerShellCommand Run(string script, CancellationToken token)
    {
        if (!ToolWire.ValidScript(script)) throw new ArgumentException(nameof(script));
        // Keep script text out of process arguments. Normal PowerShell logging still applies.
        const string runner = "[Console]::InputEncoding = [Console]::OutputEncoding = [Text.UTF8Encoding]::new($false); " +
            ". ([scriptblock]::Create([Console]::In.ReadToEnd()))";
        var start = new ProcessStartInfo {
            FileName = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"),
            Arguments = "-NoLogo -NoProfile -NonInteractive -Command \"" + runner + "\"",
            WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        token.ThrowIfCancellationRequested();
        using var process = Process.Start(start) ?? throw new InvalidOperationException();
        try
        {
            var output = Task.Run(() => Read(process.StandardOutput, token), token);
            var error = Task.Run(() => Read(process.StandardError, token), token);
            byte[] input = Encoding.UTF8.GetBytes(script);
            try { process.StandardInput.BaseStream.WriteAsync(input, 0, input.Length, token).GetAwaiter().GetResult(); }
            finally
            {
                Array.Clear(input, 0, input.Length);
                process.StandardInput.Close();
            }
            while (!process.WaitForExit(100)) token.ThrowIfCancellationRequested();
            Task.WaitAll(new Task[] { output, error }, token);
            return new PowerShellCommand {
                ExitCode = process.ExitCode,
                Output = output.Result.Item1, Error = error.Result.Item1,
                Truncated = output.Result.Item2 || error.Result.Item2
            };
        }
        finally
        {
            // Cancellation interrupts the shell. A program it started may outlive it.
            try { if (!process.HasExited) process.Kill(); }
            catch (InvalidOperationException) { }
            process.StandardOutput.Dispose();
            process.StandardError.Dispose();
        }
    }

    private static async Task<(string, bool)> Read(StreamReader reader, CancellationToken token)
    {
        var output = new StringBuilder();
        var buffer = new char[2048];
        bool truncated = false;
        int n;
        // Continue draining both pipes after the cap so a noisy command cannot deadlock.
        while ((n = await reader.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false)) != 0)
        {
            token.ThrowIfCancellationRequested();
            int keep = Math.Min(n, ToolWire.OutputLimit - output.Length);
            output.Append(buffer, 0, keep);
            if (n != keep) truncated = true;
        }
        return (output.ToString(), truncated);
    }
}
