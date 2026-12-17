using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage.Pickers;

namespace MyRDP;

internal sealed partial class SharedSurface
{
    private readonly nint clipboardOwner;
    private volatile int controlGeneration;
    private uint? consoleCopy;
    private bool transferring;
    private string transferStatus = "";
    private readonly Stopwatch transferAge = new();
    internal bool ClipboardEnabled { get; set; }
    internal Func<uint> ClipboardSequence { get; set; } = ConsoleClipboard.GetClipboardSequenceNumber;
    internal Func<uint, byte[]> ReadClipboard { get; set; } = sequence => ConsoleClipboard.Read(false, sequence);
    internal bool CanTransfer => viewer.CanTransfer && !disposed;
    private string TransferHint => transferring || transferAge.IsRunning && transferAge.Elapsed.TotalSeconds < 6
        ? " · " + transferStatus : ClipboardEnabled ? " · Clipboard on" : "";

    internal async Task<string> Exchange(TransferOp op, string[]? paths = null)
    {
        if (!CanTransfer) return "Update Companion to 0.13.0 or later and reconnect to the console.";
        if (transferring) return "Another transfer is in progress.";
        int generation = controlGeneration;
        var connection = viewer;
        void Check()
        {
            if (!connection.CanTransfer || !Active || generation != controlGeneration)
                throw new OperationCanceledException();
        }
        transferring = true;
        transferStatus = "Transferring…";
        UpdateHint();
        try
        {
            Check();
            uint sequence = ClipboardSequence();
            // Until this PC has a new copy, paste inside the remote app as usual.
            // This preserves native formats and avoids sending an older local
            // clipboard if a remote copy is protected or still being downloaded.
            if (op == TransferOp.Copy) consoleCopy = sequence;
            Func<byte[]>? prepare = op switch
            {
                TransferOp.SendFiles => () => ConsoleTransfer.Pack(paths!),
                TransferOp.Paste or TransferOp.SetClipboard => () => ReadClipboard(sequence),
                _ => null
            };
            var result = await connection.Transfer(op, prepare == null ? null : () =>
            {
                Check();
                var payload = prepare();
                Check();
                return payload;
            });
            Check();
            if (result is [ConsoleTransfer.Unchanged]) return transferStatus = "No new copy on the console";
            if (result is [ConsoleTransfer.Failed]) throw new InvalidDataException();
            if (op is TransferOp.Copy or TransferOp.GetClipboard)
            {
                consoleCopy = await Task.Run(() => ConsoleClipboard.Write(clipboardOwner, result, Check, sequence));
                return transferStatus = result[0] == ConsoleTransfer.Files ? "Files ready to paste here" : "Text copied here";
            }
            if (op == TransferOp.ReceiveFiles)
            {
                await Task.Run(() => ConsoleTransfer.Save(result, ConsoleClipboard.Downloads()));
                return transferStatus = @"Received files in Downloads\MyRDP on this PC";
            }
            if (result is not [ConsoleTransfer.Done]) throw new InvalidDataException();
            return transferStatus = op == TransferOp.SendFiles ? @"Sent files to Downloads\MyRDP on the console" :
                op == TransferOp.Paste ? "Paste sent" : "Copied to the console clipboard";
        }
        catch (OperationCanceledException) { return transferStatus = "Transfer canceled"; }
        catch (Exception)
        {
            return transferStatus = "Transfer failed. Copy plain text or up to 32 local files (16 MiB total) and retry.";
        }
        finally
        {
            transferring = false;
            transferAge.Restart();
            if (!disposed) UpdateHint();
        }
    }
}

public sealed partial class MainWindow
{
    private async Task ShowConsoleTransfers(Live live, SharedSurface desktop)
    {
        if (!desktop.CanTransfer)
        {
            await Ask("Clipboard & files", "Update Companion to 0.13.0 or later on this PC and reconnect to the physical console.", "", cancel: "Close");
            return;
        }
        var toggle = new CheckBox { Content = "Share Ctrl+C and Ctrl+V for this session", IsChecked = desktop.ClipboardEnabled };
        toggle.Checked += (_, _) => desktop.ClipboardEnabled = true;
        toggle.Unchecked += (_, _) => desktop.ClipboardEnabled = false;
        var status = Label("");
        var actions = new StackPanel { Spacing = 8 };
        void Add(string name, TransferOp op)
        {
            var button = ActionButton(name, async (_, _) => await Guard(async () =>
            {
                var dialog = currentDialog;
                try
                {
                    foreach (var b in actions.Children.OfType<Button>()) b.IsEnabled = false;
                    string[]? paths = null;
                    if (op == TransferOp.SendFiles)
                    {
                        var picker = new FileOpenPicker();
                        WinRT.Interop.InitializeWithWindow.Initialize(picker, Hwnd);
                        picker.FileTypeFilter.Add("*");
                        var selection = await picker.PickMultipleFilesAsync();
                        if (selection.Count == 0) return;
                        paths = selection.Select(file => file.Path).ToArray();
                    }
                    if (dialog == null || currentDialog != dialog || ActiveSession != live || live.Surface != desktop) return;
                    status.Text = "Transferring…";
                    status.Text = await desktop.Exchange(op, paths);
                }
                finally
                {
                    foreach (var b in actions.Children.OfType<Button>()) b.IsEnabled = true;
                }
            }));
            button.HorizontalAlignment = HorizontalAlignment.Stretch;
            actions.Children.Add(button);
        }
        Add("Copy this clipboard to console", TransferOp.SetClipboard);
        Add("Get console clipboard", TransferOp.GetClipboard);
        actions.Children.Add(Label("File transfer", 17));
        actions.Children.Add(Label(@"Choose files here to send, or copy files in File Explorer on the console before receiving. Files arrive in a new folder under Downloads\MyRDP, including files copied through the clipboard."));
        Add("Send files…", TransferOp.SendFiles);
        Add("Receive copied files", TransferOp.ReceiveFiles);
        var panel = new StackPanel { Spacing = 10, Children = {
            toggle, Label("While controlling the console, Ctrl+C copies here and Ctrl+V pastes there. The buttons below also work with sharing off."),
            actions, Label("Plain text or up to 32 regular files, 16 MiB total. Folders and protected clipboard items aren’t supported."), status
        } };
        await Ask("Clipboard & files", panel, "", cancel: "Close");
    }
}
