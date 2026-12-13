using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using MyRDP;

// Only called from the private desktop test. A Windows fixture exits immediately
// without arguments. Never run a configured tool or send keyboard input.
internal static class TerminalTests
{
    [DllImport("kernel32.dll")] private static extern nint GetStdHandle(int id);
    [DllImport("kernel32.dll")] private static extern bool FreeConsole();
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern bool ReadConsoleOutputCharacter(nint handle, StringBuilder text, int length, int origin, out int read);

    internal static void Run()
    {
        var folder = Directory.CreateTempSubdirectory("MyRDP-terminal-");
        string fixture = Path.Combine(folder.FullName, "CVEbula.exe");
        try
        {
            File.Copy(Path.Combine(Environment.SystemDirectory, "where.exe"), fixture);
            using var child = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, "--terminal-test") {
                UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = folder.FullName
            })!;
            if (!child.WaitForExit(10000)) { child.Kill(true); throw new Exception("Test terminal timed out"); }
            if (child.ExitCode != 0) throw new Exception("Test terminal failed " + child.ExitCode);
            Console.WriteLine("PASS Console shows exit code and waits after the child exits");
        }
        finally { File.Delete(fixture); folder.Delete(); }
    }

    internal static int CheckOutput()
    {
        // The test runner is a console EXE, unlike the WinForms companion.
        // Detach its initial hidden console before exercising AllocConsole.
        FreeConsole();
        string hash;
        using (var file = File.OpenRead(Path.Combine(Environment.SystemDirectory, "where.exe"))) hash = ToolReceiver.Hash(file);
        var open = Task.Run(() => ToolTerminal.Open(Environment.CurrentDirectory, "CVEbula", hash));
        var screen = new StringBuilder(8000);
        for (int i = 0; i < 100; i++)
        {
            Thread.Sleep(50);
            if (open.IsCompleted) return open.IsFaulted ? 4 : 1;
            if (!ReadConsoleOutputCharacter(GetStdHandle(-11), screen, screen.Capacity, 0, out _)) continue;
            if (screen.ToString().Contains("CVEbula finished with exit code") && screen.ToString().Contains("Press Enter to close."))
            {
                Thread.Sleep(500);
                return open.IsCompleted ? 2 : 0;
            }
        }
        return 3;
    }
}
