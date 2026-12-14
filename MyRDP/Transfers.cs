using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Renci.SshNet;
using System.Text.Json;
using Windows.Storage.Pickers;

namespace MyRDP;

public sealed partial class MainWindow
{
    // SSH.NET raises HostKeyReceived off the UI thread, before authentication.
    private Task<bool> VerifyKey(Server server, string fingerprint, CancellationToken token)
    {
        var result = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!DispatcherQueue.TryEnqueue(async () =>
        {
            try
            {
                if (token.IsCancellationRequested) { result.TrySetResult(false); return; }
                string file = Path.Combine(App.Folder, "known-hosts.json");
                Dictionary<string,string> ReadKeys() => File.Exists(file)
                    ? JsonSerializer.Deserialize<Dictionary<string,string>>(File.ReadAllBytes(file)) ?? throw new InvalidDataException() : [];
                var known = ReadKeys();
                if (known.TryGetValue(server.Address, out var saved))
                {
                    if (fingerprint != saved)
                        await Ask("SSH host key changed", $"Connection blocked for {server.Address}. Verify the new key independently.\n\nStored   {saved}\nReceived   {fingerprint}", "", cancel: "Close");
                    result.TrySetResult(fingerprint == saved);
                    return;
                }
                bool accept = await Confirm("Verify SSH server", $"Check the fingerprint with the administrator before trusting {server.Address}.\n\n{fingerprint}", "Trust this key", explicitChoice: true);
                if (!accept || token.IsCancellationRequested) { result.TrySetResult(false); return; }
                known = ReadKeys();
                if (known.TryAdd(server.Address, fingerprint))
                    Atomic.Write(file, JsonSerializer.SerializeToUtf8Bytes(known));
                result.TrySetResult(known[server.Address] == fingerprint);
            }
            catch { result.TrySetResult(false); }
        })) result.TrySetResult(false);
        return result.Task;
    }

    private async Task Transfer(Live live)
    {
        if (live.Surface is not SshSurface { Fingerprint: string trusted } || live.State.Phase != Phase.Connected)
            throw new InvalidOperationException("Connect to SSH before opening SFTP.");
        var host = live.Server;
        var path = new TextBox { Header = "Remote file path", PlaceholderText = "/home/user/document.txt" };
        var direction = await Ask("SFTP · " + host.Address, path, "Upload", "Download");
        if (direction == ContentDialogResult.None || string.IsNullOrWhiteSpace(path.Text)) return;
        bool upload = direction == ContentDialogResult.Primary;
        string remote = path.Text;
        if (remote.EndsWith('/') || remote.Any(char.IsControl)) throw new FormatException("Enter a remote filename.");
        string local;
        if (upload) local = await Pick("*");
        else
        {
            var picker = new FolderPicker();
            WinRT.Interop.InitializeWithWindow.Initialize(picker, Hwnd);
            picker.FileTypeFilter.Add("*");
            var folder = await picker.PickSingleFolderAsync() ?? throw new OperationCanceledException();
            string name = remote.Split('/').Last();
            if (name is "." or ".." || name.EndsWith('.') || name.EndsWith(' ') || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                throw new FormatException("Invalid Windows filename.");
            local = Path.Combine(folder.Path, name);
        }
        if (!await Confirm(upload ? "Upload file?" : "Download file?", $"{host.Address}\n\nLocal   {local}\nRemote   {remote}\n\nAn existing destination will be replaced only after a successful transfer.", "Continue", explicitChoice: true)) return;
        string? password = await Password(host, library.Servers.Any(s => s.Identity == host.Identity));
        if (live != ActiveSession || live.State.Phase != Phase.Connected) return;
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(live.Stop.Token);
        var token = cancel.Token;
        var label = Label("Connecting…");
        var progress = new Progress<long>(n => label.Text = $"{n:N0} bytes transferred");
        var dialog = new ContentDialog { XamlRoot = Root.XamlRoot, RequestedTheme = Root.RequestedTheme, Title = "SFTP · " + host.Address, Content = label, CloseButtonText = "Cancel" };
        dialog.CloseButtonClick += (_, _) => cancel.Cancel();
        dialog.Closing += (_, _) => cancel.Cancel();
        var shown = dialog.ShowAsync();
        try
        {
            using var login = new SshLogin(host, password);
            using var sftp = new SftpClient(login.Info);
            await SshLogin.Authenticate(sftp, host, (_, key, _) => Task.FromResult(key == trusted), token);
            await FileTransfer.Copy(sftp, local, remote, upload, progress, token);
        }
        finally { dialog.Hide(); await shown; }
        await Ask("Transfer complete", upload ? remote : local, "", cancel: "Close");
    }
}

internal static class FileTransfer
{
    public static async Task Copy(SftpClient sftp, string local, string remote, bool upload, IProgress<long> progress, CancellationToken token)
    {
        string suffix = "." + Guid.NewGuid().ToString("N") + ".part";
        if (upload)
        {
            string temp = remote + suffix;
            try
            {
                using var source = File.OpenRead(local);
                await sftp.UploadFileAsync(source, temp, false, new Progress<UploadFileProgressReport>(
                    p => progress.Report((long)p.TotalBytesUploaded)), token);
                token.ThrowIfCancellationRequested();
                if (await sftp.ExistsAsync(remote, token))
                    await Task.Run(() => sftp.RenameFile(temp, remote, true), token);
                else await sftp.RenameFileAsync(temp, remote, token);
            }
            catch
            {
                try { await sftp.DeleteFileAsync(temp, CancellationToken.None); }
                catch { /* The original error is more useful if the server is gone. */ }
                throw;
            }
        }
        else
        {
            string temp = local + suffix;
            try
            {
                using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    await sftp.DownloadFileAsync(remote, output, new Progress<DownloadFileProgressReport>(
                        p => progress.Report((long)p.TotalBytesDownloaded)), token);
                token.ThrowIfCancellationRequested();
                File.Move(temp, local, true);
            }
            finally { File.Delete(temp); }
        }
    }
}
