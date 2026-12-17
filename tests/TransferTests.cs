using MyRDP;
using System.Collections.Concurrent;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;

internal static class TransferTests
{
    internal static async Task Run(string temp, DesktopHost host, IPEndPoint endpoint, X509Certificate2 device, string pin,
        ConcurrentQueue<ShareMessage> received, Action<bool, string> check, CancellationToken stop)
    {
        const string text = "Živjo 👋\r\nClipboard";
        var sample = ConsoleTransfer.EncodeText(text);
        check(ConsoleTransfer.DecodeText(sample) == text && !new ShareMessage(ShareEvent.Transfer, 100, 0).Valid &&
            !new ShareMessage(ShareEvent.Transfer, (int)TransferOp.Paste, ConsoleTransfer.MaxPacket + 1).Valid &&
            !new ShareMessage(ShareEvent.Transfer, (int)TransferOp.GetClipboard, 3).Valid, "Clipboard Unicode and request limits");
        var paths = new[] { Path.Combine(temp, "hi.txt"), Path.Combine(temp, "č.bin") };
        File.WriteAllText(paths[0], text);
        File.WriteAllBytes(paths[1], new byte[128 * 1024]);
        var files = ConsoleTransfer.Pack(paths);
        string[] copies = ConsoleTransfer.Save(files, temp);
        check(copies.Zip(paths).All(pair => File.ReadAllBytes(pair.First).SequenceEqual(File.ReadAllBytes(pair.Second))) &&
            ConsoleTransfer.Save(files, temp)[0] != copies[0] && File.ReadAllText(copies[0] + ":Zone.Identifier").Contains("ZoneId=3"),
            "File transfer preserves names and bytes, marks downloads and never overwrites a previous batch");
        void Reject(Action action)
        {
            try { action(); }
            catch (Exception ex) when (ex is InvalidDataException or IOException) { return; }
            throw new Exception("Unsafe transfer accepted");
        }
        foreach (var name in new[] { "..\\bad", "a:bads", "NUL.xx", "b.txt ", "/a.txt", "a\0.txt" })
        {
            var bad = files.ToArray();
            System.Text.Encoding.UTF8.GetBytes(name).CopyTo(bad, 4);
            Reject(() => ConsoleTransfer.Save(bad, temp));
        }
        Reject(() => ConsoleTransfer.Save(files[..^1], temp));
        Reject(() => ConsoleTransfer.Save([.. files, 0], temp));
        Reject(() => ConsoleTransfer.Pack([paths[0], paths[0]]));
        Reject(() => ConsoleTransfer.Pack([@"\\example.invalid\test\a.txt"]));
        Reject(() => ConsoleTransfer.Pack([temp]));
        var large = Path.Combine(temp, "large");
        using (var stream = File.Create(large)) stream.SetLength(ConsoleTransfer.MaxBytes + 1);
        Reject(() => ConsoleTransfer.Pack([large]));
        check(Directory.GetDirectories(Path.Combine(temp, "MyRDP")).Length == 2,
            "Reject traversal, device paths, alternate streams, duplicates, folders, UNC, truncation and oversized files before saving");

        // Exercise the real Windows HGLOBAL formats without opening either machine's clipboard.
        static T Native<T>(byte[] value, Func<nint, T> read)
        {
            nint handle = Marshal.AllocHGlobal(value.Length);
            try
            {
                Marshal.Copy(value, 0, handle, value.Length);
                return read(handle);
            }
            finally { Marshal.FreeHGlobal(handle); }
        }
        check(Native(System.Text.Encoding.Unicode.GetBytes(text + "\0"), ConsoleClipboard.ReadText).SequenceEqual(sample) &&
            Native(ConsoleClipboard.DropList(paths), ConsoleClipboard.ReadPaths).SequenceEqual(paths),
            "Native Windows Unicode and Explorer file-drop formats preserve text and multiple paths");

        int calls = 0;
        host.Transfer = (op, payload) =>
        {
            calls++;
            if (op == TransferOp.ReceiveFiles) return files;
            if (op == TransferOp.Copy) return sample;
            if (op == TransferOp.Paste && payload.SequenceEqual(sample) && received.Last().Kind == ShareEvent.KeyDown ||
                op == TransferOp.SendFiles && payload.SequenceEqual(files)) return [ConsoleTransfer.Done];
            return [ConsoleTransfer.Failed];
        };
        foreach (bool control in new[] { false, true })
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
            using var client = new ShareViewer { ProtocolVersion = ShareMessage.TraceVersion, Options = StreamOptions.Fast };
            var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var watching = client.Watch(endpoint, device, pin, _ => { }, _ => { first.TrySetResult(); return Task.CompletedTask; }, timeout.Token);
            await first.Task.WaitAsync(stop);
            check(client.CanTransfer == control, "Only a paired physical console controller can transfer");
            if (control)
            {
                client.Input(new(ShareEvent.KeyDown, 0x1d));
                var paste = client.Transfer(TransferOp.Paste, () => { Thread.Sleep(20); return sample; });
                client.Input(new(ShareEvent.KeyUp, 0x1d));
                check(await paste.WaitAsync(stop) is [ConsoleTransfer.Done] &&
                    (await client.Transfer(TransferOp.Copy).WaitAsync(stop)).SequenceEqual(sample),
                    "TLS clipboard round-trip preserves Ctrl ordering while fast frames continue");
                try
                {
                    await client.Transfer(TransferOp.Paste, () => throw new IOException("Busy"));
                    throw new Exception("Failed preparation reached host");
                }
                catch (IOException) { }
                check(await client.Transfer(TransferOp.SendFiles, () => files).WaitAsync(stop) is [ConsoleTransfer.Done] &&
                    (await client.Transfer(TransferOp.ReceiveFiles).WaitAsync(stop)).SequenceEqual(files) && calls == 4,
                    "TLS file transfer works both ways after a failed clipboard read without stale paste");
            }
            else
            {
                try { await client.Transfer(TransferOp.Copy); throw new Exception("View-only copy accepted"); }
                catch (InvalidOperationException) { }
            }
            timeout.Cancel();
            try { await watching; }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException) { }
        }
    }
}
