using System;
using System.Runtime.InteropServices;
using System.Text;

namespace MyRDP;

// Use one clipboard transaction. Never publish the secret if the Windows
// history/roaming exclusion could not be set. Other local apps can still paste.
internal sealed class SecretClipboard
{
    private IntPtr owner;
    private uint sequence;

    internal bool Copy(IntPtr window, string text)
    {
        if (window == IntPtr.Zero || string.IsNullOrEmpty(text)) return false;
        uint exclude = RegisterClipboardFormat("ExcludeClipboardContentFromMonitorProcessing");
        if (exclude == 0 || !OpenClipboard(window)) return false;
        try
        {
            if (!EmptyClipboard() || !Put(exclude, new byte[] { 1 }) ||
                !Put(13 /* CF_UNICODETEXT */, Encoding.Unicode.GetBytes(text + "\0"))) return false;
            owner = window;
            sequence = GetClipboardSequenceNumber();
            return true;
        }
        finally { CloseClipboard(); }
    }

    internal static bool Put(uint format, byte[] bytes)
    {
        IntPtr handle = GlobalAlloc(2 /* GMEM_MOVEABLE */, (UIntPtr)bytes.Length);
        try
        {
            if (handle == IntPtr.Zero) return false;
            IntPtr data = GlobalLock(handle);
            if (data == IntPtr.Zero) return false;
            try { Marshal.Copy(bytes, 0, data, bytes.Length); }
            finally { GlobalUnlock(handle); }
            if (SetClipboardData(format, handle) == IntPtr.Zero) return false;
            handle = IntPtr.Zero; // Windows owns the memory after a successful call.
            return true;
        }
        finally
        {
            Array.Clear(bytes, 0, bytes.Length);
            if (handle != IntPtr.Zero) GlobalFree(handle);
        }
    }

    internal static bool StillOurs(IntPtr owner, uint sequence, IntPtr current, uint number) =>
        owner != IntPtr.Zero && owner == current && sequence != 0 && sequence == number;

    internal void Clear()
    {
        if (owner == IntPtr.Zero || !OpenClipboard(owner)) return;
        try
        {
            if (StillOurs(owner, sequence, GetClipboardOwner(), GetClipboardSequenceNumber()))
                EmptyClipboard();
            owner = IntPtr.Zero;
        }
        finally { CloseClipboard(); }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern uint RegisterClipboardFormat(string name);
    [DllImport("user32.dll")] private static extern bool OpenClipboard(IntPtr owner);
    [DllImport("user32.dll")] private static extern bool CloseClipboard();
    [DllImport("user32.dll")] private static extern bool EmptyClipboard();
    [DllImport("user32.dll")] private static extern IntPtr SetClipboardData(uint format, IntPtr data);
    [DllImport("user32.dll")] private static extern uint GetClipboardSequenceNumber();
    [DllImport("user32.dll")] private static extern IntPtr GetClipboardOwner();
    [DllImport("kernel32.dll")] private static extern IntPtr GlobalAlloc(uint flags, UIntPtr bytes);
    [DllImport("kernel32.dll")] private static extern IntPtr GlobalLock(IntPtr handle);
    [DllImport("kernel32.dll")] private static extern bool GlobalUnlock(IntPtr handle);
    [DllImport("kernel32.dll")] private static extern IntPtr GlobalFree(IntPtr handle);
}
