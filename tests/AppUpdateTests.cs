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
        var app = new AppUpdates(http, new Version(0, 10, 0));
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

        fixture.Respond = req => req.RequestUri?.AbsoluteUri == AppUpdates.Latest ? Manifest() : throw new Exception();
        check(await app.Check(default) == update, "Stable release has a fixed installer URL, version, size and digest");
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
