using System.Security.Cryptography;
using System.Text;

namespace MyRDP;

internal static class ReleaseTrust
{
    internal const string Manifest = "SHA256SUMS.txt";

    private static string[] LoadKeys()
    {
        using var keys = new StreamReader(typeof(ReleaseTrust).Assembly.GetManifestResourceStream("ReleaseKeys")
            ?? throw new InvalidDataException("This build has no release keys."));
        return keys.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    // Only keys compiled into the current viewer may authorize its successor.
    // Ship the next public key before changing the signing key.
    internal static void Verify(AppUpdates.Release release, byte[] sums, byte[] signature, string[]? keys = null)
    {
        foreach (string key in keys ?? LoadKeys())
        {
            using var rsa = RSA.Create();
            rsa.ImportSubjectPublicKeyInfo(Convert.FromBase64String(key), out _);
            if (signature.Length != rsa.KeySize / 8 ||
                !rsa.VerifyData(sums, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pss)) continue;

            string[] lines = Encoding.ASCII.GetString(sums).Replace("\r\n", "\n").TrimEnd('\n').Split('\n');
            string installer = $"{release.Digest.ToLowerInvariant()}  {AppUpdates.Installer}";
            if (lines.Length == 4 && lines[0] == $"# MyRDP {release.Version}" && lines[1] == installer &&
                lines[2].EndsWith($"  MyRDP-{release.Version}-win-x64.zip", StringComparison.Ordinal) &&
                lines[3].EndsWith($"  MyRDP-Companion-{release.Version}-win-x64.zip", StringComparison.Ordinal))
                return;
            break;
        }
        throw new InvalidDataException("Release signature or installer digest does not match. Nothing was installed.");
    }
}
