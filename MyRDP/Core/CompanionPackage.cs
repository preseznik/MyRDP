using System.Reflection;

namespace MyRDP;

internal static class CompanionPackage
{
    public const string FileName = "MyRDP.Companion.exe";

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
