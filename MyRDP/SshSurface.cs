using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;
using Renci.SshNet;
using Renci.SshNet.Common;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace MyRDP;

internal delegate Task<bool> VerifyHost(Server server, string fingerprint, CancellationToken token);

internal sealed class SshLogin : IDisposable
{
    private readonly PrivateKeyFile? key;
    public ConnectionInfo Info { get; }

    public SshLogin(Server server, string? password)
    {
        AuthenticationMethod method;
        if (server.KeyPath != "")
        {
            key = new PrivateKeyFile(server.KeyPath, password);
            method = new PrivateKeyAuthenticationMethod(server.User, key);
        }
        else method = new PasswordAuthenticationMethod(server.User, password ?? "");
        Info = new ConnectionInfo(server.Host, server.Port, server.User, method) { Timeout = TimeSpan.FromSeconds(30) };
    }

    public static async Task Authenticate(BaseClient client, Server server, VerifyHost verify, CancellationToken token)
    {
        bool denied = false;
        client.HostKeyReceived += (_, e) =>
        {
            e.CanTrust = false;
            try
            {
                e.CanTrust = verify(server, "SHA256:" + e.FingerPrintSHA256, token).WaitAsync(token).GetAwaiter().GetResult();
            }
            finally { denied = !e.CanTrust; }
        };
        try { await Task.Run(() => client.ConnectAsync(token), token); }
        catch (Exception) when (denied) { throw new HostRejectedException(); }
    }

    public void Dispose() => key?.Dispose();
}

internal sealed class HostRejectedException : Exception;

internal sealed class SshSurface(Server server, Action<Status> report, VerifyHost verify, int fontSize = 15) : IConnection
{
    private readonly WebView2 terminal = new();
    private sealed record Write(string? Input, uint Cols = 0, uint Rows = 0,
        TaskCompletionSource? Sent = null, CancellationToken Approval = default);
    private readonly Channel<Write> output = Channel.CreateBounded<Write>(512);
    private readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private SshClient? client;
    private ShellStream? shell;
    private SshLogin? login;
    private bool disposed;
    private uint width = 90, height = 28;
    private const string Page = "https://terminal.invalid/index.html";
    public string? Fingerprint { get; private set; }
    internal bool AgentReady => !disposed && shell != null && client?.IsConnected == true && Fingerprint != null;
    internal Action? PasteRequested { get; init; }

    internal void Paste(string text)
    {
        if (!AgentReady || !terminal.IsLoaded) return;
        terminal.Focus(Microsoft.UI.Xaml.FocusState.Programmatic);
        // Send data, never script. xterm handles line endings and bracketed paste mode.
        terminal.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(new { paste = text }));
    }

    internal async Task<string> ReadTerminal(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!AgentReady) throw new OperationCanceledException();
        // Only a fixed function in our bundled xterm page. No remote text is evaluated.
        var json = await terminal.CoreWebView2.ExecuteScriptAsync("readTerminal()").AsTask(token);
        return JsonSerializer.Deserialize<string>(json) ?? throw new InvalidOperationException("Terminal unavailable.");
    }

    internal async Task SendTerminal(string input, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!AgentReady) throw new OperationCanceledException();
        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await output.Writer.WriteAsync(new(input, Sent: sent, Approval: token), token);
        await sent.Task.WaitAsync(token);
    }

    public static Status Describe(Exception error) => error switch
    {
        HostRejectedException => new(Phase.Failed, "Host key rejected. Verify the fingerprint with the administrator."),
        SshAuthenticationException or SshPassPhraseNullOrEmptyException => new(Phase.Failed, "SSH sign-in failed. Check your username, key or password."),
        SshOperationTimeoutException => new(Phase.Failed, "SSH timed out. Check network access."),
        _ => Status.Failure(error)
    };

    public async Task StartAsync(Grid cell, string? password, CancellationToken token)
    {
        cell.Children.Add(terminal);
        await terminal.EnsureCoreWebView2Async();
        token.ThrowIfCancellationRequested();
        var core = terminal.CoreWebView2;
        var paste = new MenuFlyoutItem { Text = "Paste", Icon = new SymbolIcon(Symbol.Paste),
            KeyboardAcceleratorTextOverride = "Ctrl+V" };
        paste.Click += (_, _) => PasteRequested?.Invoke();
        terminal.ContextFlyout = new MenuFlyout { Items = { paste } };
        core.Settings.AreDevToolsEnabled = false;
        core.Settings.AreDefaultContextMenusEnabled = false;
        core.Settings.AreHostObjectsAllowed = false;
        core.NavigationStarting += (_, e) => e.Cancel = e.Uri != Page;
        core.NewWindowRequested += (_, e) => e.Handled = true;
        core.PermissionRequested += (_, e) => e.State = CoreWebView2PermissionState.Deny;
        core.SetVirtualHostNameToFolderMapping("terminal.invalid", Path.Combine(AppContext.BaseDirectory, "Terminal"),
            CoreWebView2HostResourceAccessKind.Deny);
        core.WebMessageReceived += Receive;
        core.Navigate(Page);
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(15), token);
        if (fontSize != 15) await core.ExecuteScriptAsync($"term.options.fontSize={fontSize}; fit.fit()");
        token.ThrowIfCancellationRequested();
        login = new(server, password);
        client = new(login.Info) { KeepAliveInterval = TimeSpan.FromSeconds(25) };
        await SshLogin.Authenticate(client, server, async (s, key, ct) =>
        {
            if (Fingerprint != null) return key == Fingerprint;
            if (!await verify(s, key, ct)) return false;
            Fingerprint = key;
            return true;
        }, token);
        token.ThrowIfCancellationRequested();
        var connected = client;
        var stream = await Task.Run(() => connected.CreateShellStream("xterm-256color", width, height, 0, 0, 65536), token);
        if (token.IsCancellationRequested) { stream.Dispose(); return; }
        shell = stream;
        report(new(Phase.Connected, "Connected"));
        _ = Pump(stream, token);
    }

    private void Receive(CoreWebView2 sender, CoreWebView2WebMessageReceivedEventArgs args)
    {
        if (disposed || args.Source != Page) return;
        using var json = JsonDocument.Parse(args.WebMessageAsJson);
        var message = json.RootElement;
        if (AgentReady && terminal.IsLoaded && message.TryGetProperty("paste", out _))
            PasteRequested?.Invoke();
        if (AgentReady && terminal.IsLoaded && message.TryGetProperty("menu", out _))
        {
            terminal.ContextFlyout.ShowAt(terminal, new Microsoft.UI.Xaml.Controls.Primitives.FlyoutShowOptions {
                Position = new Windows.Foundation.Point(message.GetProperty("x").GetDouble(), message.GetProperty("y").GetDouble())
            });
        }
        if (message.TryGetProperty("cols", out var cols))
        {
            width = Math.Clamp(cols.GetUInt32(), 2, 1000);
            height = Math.Clamp(message.GetProperty("rows").GetUInt32(), 1, 1000);
            if (shell != null) output.Writer.TryWrite(new(null, width, height));
        }
        if (message.TryGetProperty("ready", out _)) ready.TrySetResult();
        if (shell != null && message.TryGetProperty("input", out var data) && !output.Writer.TryWrite(new(data.GetString())))
            report(new(Phase.Failed, "Terminal input queue is full. Reconnect to continue."));
    }

    private async Task Pump(ShellStream stream, CancellationToken token)
    {
        var queue = terminal.DispatcherQueue;
        try
        {
            var reader = Task.Run(async () =>
            {
                var buffer = new byte[16384];
                while (await stream.ReadAsync(buffer, token) is int read && read > 0)
                {
                    var data = Convert.ToBase64String(buffer, 0, read);
                    var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    if (!queue.TryEnqueue(() =>
                    {
                        try { if (!disposed) terminal.CoreWebView2.PostWebMessageAsString(data); sent.TrySetResult(); }
                        catch (Exception e) { sent.TrySetException(e); }
                    })) return;
                    await sent.Task.WaitAsync(token);
                }
            }, token);
            var writer = Task.Run(async () =>
            {
                await foreach (var item in output.Reader.ReadAllAsync(token))
                {
                    if (item.Input != null)
                    {
                        // A queued agent write must not survive takeover or key revocation.
                        var permission = item.Sent == null ? token : item.Approval;
                        if (permission.IsCancellationRequested) continue;
                        try
                        {
                            await stream.WriteAsync(Encoding.UTF8.GetBytes(item.Input), permission);
                            await stream.FlushAsync(permission);
                            item.Sent?.TrySetResult();
                        }
                        catch (OperationCanceledException) when (permission.IsCancellationRequested) { }
                        catch (Exception ex) { item.Sent?.TrySetException(ex); throw; }
                    }
                    else stream.ChangeWindowSize(item.Cols, item.Rows, 0, 0);
                }
            }, token);
            await await Task.WhenAny(reader, writer);
            if (!disposed) report(new(Phase.Disconnected, "SSH session ended."));
        }
        catch (Exception e) { if (!disposed) report(Describe(e)); }
    }

    public void Show(bool visible) { } // XAML manages the lifetime of the selected view.
    internal async Task<byte[]?> Snapshot()
    {
        if (disposed || shell == null || terminal.CoreWebView2 == null) return null;
        using var stream = new Windows.Storage.Streams.InMemoryRandomAccessStream();
        await terminal.CoreWebView2.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Jpeg, stream);
        if (disposed || stream.Size is 0 or > 8_000_000) return null;
        stream.Seek(0);
        using var reader = new BinaryReader(stream.AsStreamForRead());
        return reader.ReadBytes((int)stream.Size);
    }
    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        output.Writer.TryComplete();
        terminal.Close();
        _ = Task.Run(() => { shell?.Dispose(); client?.Dispose(); login?.Dispose(); });
    }
}
