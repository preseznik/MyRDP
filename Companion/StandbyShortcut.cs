using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;

namespace MyRDP;

// Only the desktop user's explicit choice in the companion can change this shortcut.
internal sealed class StandbyShortcut(string folder, string executable)
{
    internal const string Argument = "--standby";
    private readonly string path = Path.Combine(folder, "MyRDP Companion.lnk");

    public void InstallFrom(string source)
    {
        InstallCopy(source);
        Set(true);
    }

    // Installing the per-user executable and opting into sign-in are separate actions.
    public void InstallCopy(string source, bool allowUpgrade = false)
    {
        string destination = Path.GetDirectoryName(executable)!;
        if (executable.StartsWith(@"\\", StringComparison.Ordinal) ||
            new DriveInfo(Path.GetPathRoot(executable)!).DriveType != DriveType.Fixed)
            throw new IOException("Choose a local installation.");
        Directory.CreateDirectory(destination);
        if ((File.GetAttributes(destination) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Cannot install to a linked directory.");
        using var original = File.OpenRead(source);
        using var sha = SHA256.Create();
        var digest = sha.ComputeHash(original);
        bool exists = File.Exists(executable);
        if (exists)
        {
            if ((File.GetAttributes(executable) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Cannot use a linked file.");
            using var installed = File.OpenRead(executable);
            if (sha.ComputeHash(installed).SequenceEqual(digest)) return;
            if (!allowUpgrade) throw new IOException("Another companion version is installed.");
        }
        string staged = Path.Combine(destination, Path.GetRandomFileName());
        try
        {
            using (var copy = new FileStream(staged, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            {
                original.Position = 0;
                original.CopyTo(copy);
                copy.Position = 0;
                if (!sha.ComputeHash(copy).SequenceEqual(digest)) throw new IOException("Incomplete setup file.");
            }
            if (exists)
            {
                if (!CanUpgrade(staged)) throw new IOException("A newer or unrelated file is already installed.");
                File.Replace(staged, executable, null);
            }
            else File.Move(staged, executable);
        }
        finally { if (File.Exists(staged)) File.Delete(staged); }
    }

    private bool CanUpgrade(string source)
    {
        try
        {
            var old = AssemblyName.GetAssemblyName(executable);
            var next = AssemblyName.GetAssemblyName(source);
            return old.Name == "MyRDP.Companion" && next.Name == old.Name && old.Version < next.Version;
        }
        catch (BadImageFormatException) { return false; }
    }

    private static dynamic Shortcut(string file)
    {
        var type = Type.GetTypeFromProgID("WScript.Shell") ?? throw new InvalidOperationException();
        dynamic shell = Activator.CreateInstance(type)!;
        return shell.CreateShortcut(file);
    }

    public bool Enabled
    {
        get
        {
            if (string.IsNullOrEmpty(folder)) throw new IOException("Startup folder unavailable.");
            if (!File.Exists(path)) return false;
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Cannot use a linked shortcut.");
            dynamic shortcut = Shortcut(path);
            if (!string.Equals((string)shortcut.TargetPath, executable, StringComparison.OrdinalIgnoreCase) ||
                (string)shortcut.Arguments != Argument)
                throw new IOException("A different shortcut uses this name.");
            return true;
        }
    }

    public void Set(bool enabled)
    {
        if (Enabled == enabled) return;
        if (!enabled) { File.Delete(path); return; }
        if (!Directory.Exists(folder) || !File.Exists(executable) ||
            executable.StartsWith(@"\\", StringComparison.Ordinal) ||
            new DriveInfo(Path.GetPathRoot(executable)!).DriveType != DriveType.Fixed)
            throw new IOException("Choose a permanent local installation.");
        dynamic shortcut = Shortcut(path);
        shortcut.TargetPath = executable;
        shortcut.Arguments = Argument;
        shortcut.WorkingDirectory = Path.GetDirectoryName(executable);
        shortcut.Description = "Wait for MyRDP Tools approval in this Windows session";
        shortcut.Save();
        if (!Enabled) throw new IOException("Windows did not save the shortcut.");
    }
}
