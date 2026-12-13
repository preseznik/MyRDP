using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace MyRDP;

internal static class ToolTerminal
{
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AllocConsole();

    // PE32 and PE32+ both store Subsystem at offset 68 in the optional header.
    internal static bool IsConsole(Stream file)
    {
        using var reader = new BinaryReader(file, Encoding.UTF8, leaveOpen: true);
        file.Position = 0;
        if (file.Length < 64 || reader.ReadUInt16() != 0x5A4D) return false;
        file.Position = 0x3c;
        long pe = reader.ReadUInt32();
        if (pe < 64 || pe + 24 + 70 > file.Length) return false;
        file.Position = pe;
        if (reader.ReadUInt32() != 0x4550) return false;
        file.Position = pe + 20;
        if (reader.ReadUInt16() < 70) return false;
        file.Position = pe + 24;
        if (reader.ReadUInt16() is not (0x10b or 0x20b)) return false;
        file.Position = pe + 24 + 68;
        return reader.ReadUInt16() == 3; // IMAGE_SUBSYSTEM_WINDOWS_CUI
    }

    // A separate console owner survives fast exits and can be closed without
    // closing the session companion. Never start a shell or accept tool arguments.
    internal static void Open(string folder, string name, string hash)
    {
        if (!ToolWire.ValidTool(name, hash) || !AllocConsole()) return;
        Console.Title = "MyRDP · " + name;
        try
        {
            int code = Run(folder, name, hash);
            Console.WriteLine($"\n{name} finished with exit code {code}.");
        }
        catch (Exception ex) { Console.WriteLine("\nCould not run " + name + ". " + ex.Message); }
        Console.WriteLine("Press Enter to close.");
        while (Console.ReadKey(true).Key != ConsoleKey.Enter) { }
    }

    internal static int Run(string folder, string name, string hash)
    {
        if (!ToolWire.ValidTool(name, hash)) throw new InvalidDataException();
        string path = Path.Combine(folder, name + ".exe");
        if (((File.GetAttributes(folder) | File.GetAttributes(path)) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Cannot run a linked file.");
        Process child;
        using (var file = File.OpenRead(path))
        {
            // Revalidate in this process and hold the file until Windows opens the image.
            if (file.Length > ToolWire.MaxFile || ToolReceiver.Hash(file) != hash || !IsConsole(file))
                throw new IOException("The verified console file changed.");
            child = Process.Start(new ProcessStartInfo(path) { UseShellExecute = false, WorkingDirectory = folder })
                ?? throw new IOException("Windows could not start the tool.");
        }
        using (child)
        {
            child.WaitForExit();
            return child.ExitCode;
        }
    }
}
