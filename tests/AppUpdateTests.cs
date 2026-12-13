using MyRDP;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;

internal static class AppUpdateTests
{
    private sealed class Fixture : HttpMessageHandler
    {
        internal Func<HttpRequestMessage, HttpResponseMessage> Respond = _ => throw new Exception("Unexpected request");
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.Method != HttpMethod.Get || request.Headers.Authorization != null || !request.Headers.UserAgent.Any())
                throw new Exception("Unexpected update request");
            return Task.FromResult(Respond(request));
        }
    }

    internal static async Task Run(string root, Action<bool, string> check, string? installer)
    {
        var fixture = new Fixture();
        using var http = new HttpClient(fixture);
        using var signer = RSA.Create(3072);
        using var other = RSA.Create(3072);
        string trusted = Convert.ToBase64String(signer.ExportSubjectPublicKeyInfo());
        string next = Convert.ToBase64String(other.ExportSubjectPublicKeyInfo());
        var app = new AppUpdates(http, new Version(0, 10, 0), [trusted]);
        var folder = Directory.CreateDirectory(Path.Combine(root, "Updates")).FullName;
        var payload = "verified fixture"u8.ToArray();
        string hash = Convert.ToHexString(SHA256.HashData(payload));
        var update = new AppUpdates.Release(new Version(0, 11, 0), payload.Length, hash);
        HttpResponseMessage Manifest(string tag = "v0.11.0", bool draft = false, bool prerelease = false,
            string? url = null, string? digest = null, long size = 16) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(new
            {
                tag_name = tag, draft, prerelease, assets = new[] { new {
                    name = AppUpdates.Installer, browser_download_url = url ?? update.Url.AbsoluteUri,
                    digest = digest ?? "sha256:" + hash, size
                } }
            }))
        };
        async Task Reject(Func<Task> test, string reason)
        {
            try { await test(); }
            catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException)
            {
                check(!Directory.EnumerateFiles(folder).Any(), reason);
                return;
            }
            throw new Exception("Accepted " + reason);
        }

        byte[] sums = System.Text.Encoding.ASCII.GetBytes($"# MyRDP {update.Version}\n{hash.ToLowerInvariant()}  {AppUpdates.Installer}\n" +
            $"{hash}  MyRDP-{update.Version}-win-x64.zip\n{hash}  MyRDP-Companion-{update.Version}-win-x64.zip\n");
        byte[] signature = signer.SignData(sums, HashAlgorithmName.SHA256, RSASignaturePadding.Pss);
        HttpResponseMessage Signed(HttpRequestMessage req, byte[]? proof)
        {
            if (req.RequestUri?.AbsoluteUri == AppUpdates.Latest) return Manifest();
            if (req.RequestUri == new Uri(update.Url, ReleaseTrust.Manifest))
                return new(HttpStatusCode.OK) { Content = new ByteArrayContent(sums) };
            if (req.RequestUri != new Uri(update.Url, ReleaseTrust.Manifest + ".sig")) throw new Exception("Unexpected proof URL");
            return proof == null ? new(HttpStatusCode.NotFound) : new(HttpStatusCode.OK) { Content = new ByteArrayContent(proof) };
        }
        fixture.Respond = req => Signed(req, signature);
        check(await app.Check(default) == update, "Stable release is authenticated by the embedded publisher key");
        await Reject(() => new AppUpdates(http, new Version(0, 10, 0), [next]).Check(default), "Reject a different publisher");
        await Reject(() => new AppUpdates(http, new Version(0, 10, 0)).Check(default), "Production key rejects a fixture signature");
        ReleaseTrust.Verify(update, sums, signature, [next, trusted]);
        ReleaseTrust.Verify(update, sums, other.SignData(sums, HashAlgorithmName.SHA256, RSASignaturePadding.Pss), [trusted, next]);
        check(true, "Overlapping trusted keys support rotation");
        foreach (var changed in new[] { update with { Digest = new string('0', 64) }, update with { Version = new Version(0, 11, 1) } })
            await Reject(() => { ReleaseTrust.Verify(changed, sums, signature, [trusted]); return Task.CompletedTask; },
                "Reject signed manifest with mismatched version or digest");
        sums[10] ^= 1;
        await Reject(() => app.Check(default), "Reject a modified manifest");
        sums[10] ^= 1;
        fixture.Respond = req => Signed(req, null);
        await Reject(() => app.Check(default), "Reject an unsigned release");
        fixture.Respond = req => Signed(req, signature[..^1]);
        await Reject(() => app.Check(default), "Reject a truncated signature");
        fixture.Respond = _ => new(HttpStatusCode.NotFound);
        await Reject(() => app.Check(default), "Private or unpublished channel is not reported as up to date");
        foreach (var tag in new[] { "v0.10.0", "v0.9.9" })
        {
            fixture.Respond = _ => Manifest(tag);
            check(await app.Check(default) == null, "Reject reinstallation or downgrade from " + tag);
        }
        foreach (var bad in new[] { Manifest(draft:true), Manifest(prerelease:true), Manifest("v0.11.0-rc1"),
            Manifest(url:"https://github.com/example/other/setup.exe"), Manifest(digest:"sha256:abc"), Manifest(size:long.MaxValue) })
        {
            fixture.Respond = _ => bad;
            await Reject(() => app.Check(default), "Reject nonstable or unverifiable GitHub release");
        }
        fixture.Respond = _ => new(HttpStatusCode.Redirect) { Headers = { Location = new Uri("https://example.org/setup.exe") } };
        await Reject(() => app.Download(update, folder, null, default), "Reject non-GitHub download redirects");
        foreach (var content in new[] { payload[..^1], new byte[16], new byte[17] })
        {
            fixture.Respond = _ => new(HttpStatusCode.OK) { Content = new ByteArrayContent(content) };
            await Reject(() => app.Download(update, folder, null, default), "Remove incomplete or mismatched installer");
        }
        fixture.Respond = req => req.RequestUri == update.Url
            ? new(HttpStatusCode.Redirect) { Headers = { Location = new Uri("https://release-assets.githubusercontent.com/fixture") } }
            : new(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) };
        string path = await app.Download(update, folder, null, default);
        check(File.ReadAllBytes(path).SequenceEqual(payload), "Stream verified installer via GitHub release asset redirect");
        try { app.Install(update, path, _ => throw new Exception("Launched inert file")); }
        catch (InvalidDataException) { check(true, "A checksum alone cannot launch the wrong product"); }
        File.Delete(path);
        if (installer == null) return;

        var version = Version.Parse(FileVersionInfo.GetVersionInfo(installer).FileVersion!.TrimEnd());
        using var file = File.OpenRead(installer);
        var release = new AppUpdates.Release(version, file.Length, Convert.ToHexString(SHA256.HashData(file)));
        var actualSums = Path.Combine(Path.GetDirectoryName(installer)!, ReleaseTrust.Manifest);
        ReleaseTrust.Verify(release, File.ReadAllBytes(actualSums), File.ReadAllBytes(actualSums + ".sig"));
        check(true, "Production key authenticates the released installer");
        fixture.Respond = _ => new(HttpStatusCode.OK) { Content = new StreamContent(File.OpenRead(installer)) };
        path = await app.Download(release, folder, null, default);
        ProcessStartInfo? launched = null;
        app.Install(release, path, start => launched = start);
        check(launched is { UseShellExecute: true, Arguments: "" } && launched.FileName == path &&
            File.ReadAllText(path + ":Zone.Identifier").Contains("ZoneId=3"), "Real installer passes verification and retains Windows download checks");
        File.AppendAllText(path, "tampered");
        try { app.Install(release, path, _ => throw new Exception("Launched changed installer")); }
        catch (InvalidDataException) { check(true, "Reject changes immediately before installer launch"); }
        File.Delete(path);
    }
}
