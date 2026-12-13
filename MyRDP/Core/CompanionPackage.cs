using System.Reflection;
using System.Security.Cryptography;

namespace MyRDP;

internal static class CompanionPackage
{
    public const string FileName = "MyRDP.Companion.exe";

    // Bind both transfer paths to the exact executable built with this viewer.
    internal static void Verify(Stream file)
    {
        using var reader = new StreamReader(typeof(CompanionPackage).Assembly.GetManifestResourceStream("CompanionDigest")
            ?? throw new InvalidDataException("This build has no Companion fingerprint."));
        Verify(file, reader.ReadToEnd().Trim());
    }

    internal static void Verify(Stream file, string expected)
    {
        file.Position = 0;
        if (!Convert.ToHexString(SHA256.HashData(file)).Equals(expected, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Companion verification failed. Reinstall MyRDP from a verified package.");
        file.Position = 0;
    }

    public static string VerifiedPath()
    {
        string path = Path.Combine(AppContext.BaseDirectory, "Companion", FileName);
        const string missing = "The matching companion is missing. Open MyRDP from the complete extracted package.";
        if (!File.Exists(path) || path.StartsWith(@"\\") ||
            (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0 ||
            (File.GetAttributes(Path.GetDirectoryName(path)!) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidOperationException(missing);
        var assembly = AssemblyName.GetAssemblyName(path);
        if (assembly.Name != "MyRDP.Companion" || assembly.Version != typeof(CompanionPackage).Assembly.GetName().Version)
            throw new InvalidOperationException(missing);
        return path;
    }
}
