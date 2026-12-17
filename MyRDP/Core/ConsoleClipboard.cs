using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace MyRDP;

// Use only CF_UNICODETEXT and CF_HDROP. Never deserialize arbitrary clipboard
// objects or follow a virtual file provider. Keep disk and network I/O outside
// the OpenClipboard transaction.
internal static class ConsoleClipboard
{
    private const uint Unicode = 13, Drop = 15;
    [DllImport("user32.dll")] internal static extern uint GetClipboardSequenceNumber();
    [DllImport("user32.dll")] private static extern bool OpenClipboard(IntPtr owner);
    [DllImport("user32.dll")] private static extern bool CloseClipboard();
    [DllImport("user32.dll")] private static extern bool EmptyClipboard();
    [DllImport("user32.dll")] private static extern IntPtr GetClipboardData(uint format);
    [DllImport("user32.dll")] private static extern bool IsClipboardFormatAvailable(uint format);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern uint RegisterClipboardFormat(string name);
    [DllImport("kernel32.dll")] private static extern IntPtr GlobalLock(IntPtr handle);
    [DllImport("kernel32.dll")] private static extern bool GlobalUnlock(IntPtr handle);
    [DllImport("kernel32.dll")] private static extern UIntPtr GlobalSize(IntPtr handle);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern uint DragQueryFileW(IntPtr drop, uint index, StringBuilder? path, uint length);
    [DllImport("shell32.dll", PreserveSig = false)]
    private static extern void SHGetKnownFolderPath(in Guid folder, uint flags, IntPtr token, [MarshalAs(UnmanagedType.LPWStr)] out string path);

    internal static string Downloads()
    {
        SHGetKnownFolderPath(new Guid("374DE290-123F-4565-9164-39C4925E467B"), 0, IntPtr.Zero, out string path);
        return path;
    }

    private static void Open(IntPtr owner)
    {
        for (int i = 0; i < 10; ++i)
        {
            if (OpenClipboard(owner)) return;
            Thread.Sleep(20);
        }
        throw new IOException("Clipboard busy.");
    }

    internal static byte[] Read(bool filesOnly, uint? expected = null)
    {
        string[] paths;
        Open(IntPtr.Zero);
        try
        {
            uint exclude = RegisterClipboardFormat("ExcludeClipboardContentFromMonitorProcessing");
            if (exclude == 0 || IsClipboardFormatAvailable(exclude) ||
                expected.HasValue && expected.Value != GetClipboardSequenceNumber()) throw new InvalidDataException();
            if (!IsClipboardFormatAvailable(Drop))
            {
                if (filesOnly) throw new InvalidDataException();
                return ReadText(GetClipboardData(Unicode));
            }
            paths = ReadPaths(GetClipboardData(Drop));
        }
        finally { CloseClipboard(); }
        return ConsoleTransfer.Pack(paths);
    }

    internal static byte[] ReadText(IntPtr handle)
    {
        if (handle == IntPtr.Zero) throw new InvalidDataException();
        ulong size = GlobalSize(handle).ToUInt64();
        if (size < 2 || size > 2L * ConsoleTransfer.MaxBytes + 16) throw new InvalidDataException();
        var address = GlobalLock(handle);
        if (address == IntPtr.Zero) throw new IOException();
        try
        {
            var text = Marshal.PtrToStringUni(address, (int)size / 2)!;
            int end = text.IndexOf('\0');
            if (end < 0) throw new InvalidDataException();
            return ConsoleTransfer.EncodeText(text.Substring(0, end));
        }
        finally { GlobalUnlock(handle); }
    }

    internal static string[] ReadPaths(IntPtr drop)
    {
        if (drop == IntPtr.Zero) throw new InvalidDataException();
        uint count = DragQueryFileW(drop, uint.MaxValue, null, 0);
        if (count is 0 or > ConsoleTransfer.MaxFiles) throw new InvalidDataException();
        var paths = new string[count];
        for (uint i = 0; i < count; ++i)
        {
            uint n = DragQueryFileW(drop, i, null, 0);
            if (n is 0 or > 32767) throw new InvalidDataException();
            var path = new StringBuilder((int)n + 1);
            if (DragQueryFileW(drop, i, path, n + 1) != n) throw new InvalidDataException();
            paths[i] = path.ToString();
        }
        return paths;
    }

    internal static byte[] DropList(string[] paths)
    {
        // DROPFILES, fWide = TRUE, followed by double-NUL-terminated paths.
        byte[] names = Encoding.Unicode.GetBytes(string.Join("\0", paths) + "\0\0");
        byte[] data = new byte[20 + names.Length];
        data[0] = 20;
        data[16] = 1;
        names.CopyTo(data, 20);
        return data;
    }

    internal static uint Write(IntPtr owner, byte[] payload, Action check, uint? expected = null)
    {
        check();
        bool files = payload[0] == ConsoleTransfer.Files;
        var data = files ? DropList(ConsoleTransfer.Save(payload, Downloads())) :
            Encoding.Unicode.GetBytes(ConsoleTransfer.DecodeText(payload) + "\0");
        Open(owner);
        try
        {
            check();
            if (owner == IntPtr.Zero || expected.HasValue && expected != GetClipboardSequenceNumber() ||
                !EmptyClipboard() || !SecretClipboard.Put(files ? Drop : Unicode, data)) throw new IOException();
            return GetClipboardSequenceNumber();
        }
        finally { CloseClipboard(); }
    }

    internal static byte[] Serve(TransferOp op, byte[] data, IntPtr owner, Action check, Action<ShareMessage> input)
    {
        void Stroke(int scan)
        {
            input(new ShareMessage(ShareEvent.KeyDown, scan));
            input(new ShareMessage(ShareEvent.KeyUp, scan));
        }

        check();
        if (op == TransferOp.Copy)
        {
            uint before = GetClipboardSequenceNumber();
            Stroke(0x2e);
            for (int i = 0; i < 50 && before == GetClipboardSequenceNumber(); ++i) Thread.Sleep(20);
            if (before == GetClipboardSequenceNumber()) return new[] { ConsoleTransfer.Unchanged };
        }
        try
        {
            check();
            if (op is TransferOp.Copy or TransferOp.GetClipboard or TransferOp.ReceiveFiles)
                return Read(op == TransferOp.ReceiveFiles);
            if (op == TransferOp.SendFiles) ConsoleTransfer.Save(data, Downloads());
            else
            {
                Write(owner, data, check);
                if (op == TransferOp.Paste) Stroke(0x2f);
            }
            return new[] { ConsoleTransfer.Done };
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or
            ArgumentException or NotSupportedException or COMException or InvalidOperationException)
        {
            return new[] { ConsoleTransfer.Failed };
        }
    }
}
