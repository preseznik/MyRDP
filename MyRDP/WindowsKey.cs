using System.Runtime.InteropServices;

namespace MyRDP;

// Windows can open local Start before an embedded control receives a key message.
// Route only VK_LWIN/VK_RWIN while the signed-in desktop is the foreground window.
internal sealed class WindowsKey
{
    private delegate nint Filter(int code, nint message, nint data);
    [DllImport("user32.dll")] private static extern nint SetWindowsHookExW(int type, Filter callback, nint module, uint thread);
    [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(nint hook);
    [DllImport("user32.dll")] private static extern nint CallNextHookEx(nint hook, int code, nint message, nint data);
    [DllImport("kernel32.dll")] private static extern nint GetModuleHandleW(nint name);

    private readonly DesktopWindow host;
    private readonly Action<int, bool> send;
    private readonly Filter filter;
    private nint hook;
    private int generation;
    private int held;
    internal bool Active => hook != 0;

    public WindowsKey(DesktopWindow host, Action<int, bool> send)
    {
        this.host = host;
        this.send = send;
        filter = OnKey;
    }

    public void Start()
    {
        if (!Active && host.IsForeground && host.Listening) hook = SetWindowsHookExW(13, filter, GetModuleHandleW(0), 0);
    }

    public void Stop()
    {
        if (!Active) return;
        UnhookWindowsHookEx(hook);
        hook = 0;
        generation++;
        if (held != 0) send(held, true);
        held = 0;
    }

    private nint OnKey(int code, nint message, nint data)
    {
        if (code == 0 && Foreground &&
            Route(Marshal.ReadInt32(data), message == 0x101 || message == 0x105)) return 1;
        return CallNextHookEx(hook, code, message, data);
    }

    internal bool Foreground => Active && host.IsForeground;

    internal bool Route(int key, bool up)
    {
        if (key is not (0x5B or 0x5C) || !Foreground) return false;
        int current = generation;
        // Keep COM work out of the system callback. A hidden or replaced tab drops queued input.
        host.BeginInvoke(() =>
        {
            if (generation != current || !Foreground) return;
            if (up ? held != key : held != 0) return;
            held = up ? 0 : key;
            send(key, up);
        });
        return true;
    }
}
