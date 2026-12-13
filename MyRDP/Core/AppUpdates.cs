using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;

namespace MyRDP;

internal sealed class AppUpdates(HttpClient http, Version? current = null, string[]? releaseKeys = null)
{
    internal const string Repository = "preseznik/MyRDP";
    internal const string Installer = "MyRDP-Setup-x64.exe";
    internal const string Latest = $"https://api.github.com/repos/{Repository}/releases/latest";
    internal static readonly Version Installed = new(typeof(AppUpdates).Assembly.GetName().Version!.ToString(3));
    internal sealed record Release(Version Version, long Size, string Digest)
    {
        internal Uri Url => new($"https://github.com/{Repository}/releases/download/v{Version}/{Installer}");
    }

    private static HttpRequestMessage Request(Uri url)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.UserAgent.ParseAdd($"MyRDP/{Installed}");
        return request;
    }

    internal async Task<Release?> Check(CancellationToken token)
    {
        using var request = Request(new Uri(Latest));
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        using var response = await http.SendAsync(request, token);
        if (response.StatusCode == HttpStatusCode.NotFound)
            throw new InvalidOperationException("No public release is available yet. The repository may still be private.");
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"GitHub returned HTTP {(int)response.StatusCode}. Try again later.");
        using var document = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token));
        var release = document.RootElement;
        string? tag = release.GetProperty("tag_name").GetString();
        if (release.GetProperty("draft").GetBoolean() || release.GetProperty("prerelease").GetBoolean() ||
            tag is not ['v', ..] || !Version.TryParse(tag[1..], out var version) || version.Build < 0 ||
            version.Revision >= 0 || tag != "v" + version)
            throw new InvalidDataException("Expected a stable GitHub release.");
        if (version <= (current ?? Installed)) return null;
        foreach (var asset in release.GetProperty("assets").EnumerateArray())
        {
            if (asset.GetProperty("name").GetString() != Installer) continue;
            var size = asset.GetProperty("size").GetInt64();
            var hash = asset.TryGetProperty("digest", out var digest) ? digest.GetString() : null;
            if (size is <= 0 or > 300 * 1024 * 1024 || hash is not { Length: 71 } ||
                !hash.StartsWith("sha256:", StringComparison.Ordinal) || !hash.Skip(7).All(char.IsAsciiHexDigit)) break;
            var result = new Release(version, size, hash[7..]);
            if (asset.GetProperty("browser_download_url").GetString() != result.Url.AbsoluteUri) break;
            var manifest = new Uri(result.Url, ReleaseTrust.Manifest);
            byte[] sums = await ReadProof(manifest, 4096, token);
            byte[] signature = await ReadProof(new Uri(result.Url, ReleaseTrust.Manifest + ".sig"), 1024, token);
            ReleaseTrust.Verify(result, sums, signature, releaseKeys);
            return result;
        }
        throw new InvalidDataException("GitHub has no verifiable x64 installer for this release.");
    }

    private async Task<byte[]> ReadProof(Uri url, int limit, CancellationToken token)
    {
        using var response = await Fetch(url, token);
        await response.Content.LoadIntoBufferAsync(limit, token);
        return await response.Content.ReadAsByteArrayAsync(token);
    }

    private async Task<HttpResponseMessage> Fetch(Uri url, CancellationToken token)
    {
        // GitHub normally redirects browser_download_url to a short-lived asset URL.
        for (int hop = 0; hop <= 3; hop++)
        {
            using var request = Request(url);
            var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
            if (response.StatusCode == HttpStatusCode.OK) return response;
            using (response)
            {
                if ((int)response.StatusCode is not (301 or 302 or 303 or 307 or 308) ||
                    response.Headers.Location is not { IsAbsoluteUri: true } next || next.Scheme != "https" ||
                    !next.IsDefaultPort || next.UserInfo != "" ||
                    next.Host is not ("release-assets.githubusercontent.com" or "objects.githubusercontent.com")) break;
                url = next;
            }
        }
        throw new InvalidDataException("GitHub could not deliver this installer. Check for updates again.");
    }

    internal async Task<string> Download(Release release, string directory, IProgress<int>? progress, CancellationToken token)
    {
        using var response = await Fetch(release.Url, token);
        const string invalid = "Installer verification failed. Nothing was installed.";
        if (response.Content.Headers.ContentLength is long size && size != release.Size) throw new InvalidDataException(invalid);
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, $"MyRDP-{release.Version}-{Guid.NewGuid():N}.exe");
        await using var source = await response.Content.ReadAsStreamAsync(token);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        try
        {
            await using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true);
            long total = 0;
            int last = -1;
            var buffer = new byte[65536];
            int count;
            while ((count = await source.ReadAsync(buffer, token)) > 0)
            {
                total += count;
                if (total > release.Size) throw new InvalidDataException(invalid);
                hash.AppendData(buffer, 0, count);
                await output.WriteAsync(buffer.AsMemory(0, count), token);
                int percent = (int)(100 * total / release.Size);
                if (percent != last) progress?.Report(last = percent);
            }
            if (total != release.Size || !Convert.ToHexString(hash.GetHashAndReset()).Equals(release.Digest, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException(invalid);
            return path;
        }
        catch
        {
            File.Delete(path);
            throw;
        }
    }

    // Keep Windows' Internet zone check, and hold the verified file open
    // without write/delete sharing through the handoff to Setup.
    internal void Install(Release release, string path, Action<ProcessStartInfo> launch)
    {
        File.WriteAllText(path + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n");
        using var file = File.OpenRead(path);
        var info = FileVersionInfo.GetVersionInfo(path);
        // Inno Setup pads the string resources to fixed widths.
        if (release.Version <= (current ?? Installed) || info.ProductName?.TrimEnd(' ') != "MyRDP" ||
            info.FileVersion?.TrimEnd(' ') != release.Version.ToString() ||
            file.Length != release.Size || !Convert.ToHexString(SHA256.HashData(file)).Equals(release.Digest, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The installer changed or belongs to a different version. Nothing was installed.");
        launch(new ProcessStartInfo(path) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(path)! });
    }
}
