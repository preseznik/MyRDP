using System;
using System.Diagnostics;
using System.IO;
using System.Threading;

namespace MyRDP;

// Only the two read-only probes built into this exact companion can run here.
internal static class GraphicsProbe
{
    internal static string Measure(int bits, CancellationToken token)
    {
        string name = bits switch {
            32 => "GraphicsCheck-x86.exe", 64 => "GraphicsCheck-x64.exe",
            _ => throw new ArgumentOutOfRangeException(nameof(bits))
        };
        token.ThrowIfCancellationRequested();
        using var resource = typeof(GraphicsProbe).Assembly.GetManifestResourceStream(name);
        if (resource == null) return "unavailable";
        string folder = Path.Combine(Path.GetTempPath(), "MyRDP-check-" + Guid.NewGuid().ToString("N"));
        string path = Path.Combine(folder, name);
        Directory.CreateDirectory(folder);
        try
        {
            using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                resource.CopyTo(output);
            resource.Position = 0;
            using var image = File.OpenRead(path);
            if (ToolReceiver.Hash(image) != ToolReceiver.Hash(resource)) return "failed";
            token.ThrowIfCancellationRequested();
            using var child = Process.Start(new ProcessStartInfo(path) {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, WorkingDirectory = folder
            });
            if (child == null) return "failed";
            var read = child.StandardOutput.ReadToEndAsync();
            var elapsed = Stopwatch.StartNew();
            while (!child.WaitForExit(100))
            {
                if (!token.IsCancellationRequested && elapsed.Elapsed < TimeSpan.FromSeconds(8)) continue;
                try { child.Kill(); child.WaitForExit(1000); }
                catch (InvalidOperationException) { /* Already exited. */ }
                return "timeout";
            }
            if (child.ExitCode != 0) return "failed";
            string json = read.GetAwaiter().GetResult().Trim();
            return json.Length <= ToolWire.MaxGraphics && json.StartsWith("{", StringComparison.Ordinal) ? json : "failed";
        }
        finally
        {
            try { File.Delete(path); Directory.Delete(folder); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }
}
