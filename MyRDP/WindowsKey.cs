using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace MyRDP;

// Windows handles task switching before an embedded desktop gets a normal
// key message. Scope the filter to the foreground desktop and its lifetime.
internal sealed class WindowsKey
{
    private delegate nint Filter(int code, nint message, nint data);
    [DllImport("user32.dll")] private static extern nint SetWindowsHookExW(int type, Filter callback, nint module, uint thread);
    [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(nint hook);
    [DllImport("user32.dll")] private static extern nint CallNextHookEx(nint hook, int code, nint message, nint data);
    [DllImport("kernel32.dll")] private static extern nint GetModuleHandleW(nint name);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();

    private readonly nint window;
    private readonly Action<Action> post;
    private readonly bool console;
    private readonly SwitchKeys switches = new();
    private readonly Action<int, bool> send;
    private readonly Filter filter;
    private nint hook;
    private int generation;
    private readonly HashSet<int> held = [];
    internal bool FullScreen { get; set; }
    internal bool Active => hook != 0;

    public WindowsKey(DesktopWindow host, Action<int, bool> send)
        : this(host.Handle, action => host.BeginInvoke(action), send, false) { }

    internal WindowsKey(nint window, Action<Action> post, Action<int, bool> send, bool console)
    {
        this.window = window;
        this.post = post;
        this.console = console;
        this.send = send;
        filter = OnKey;
    }

    public void Start()
    {
        if (!Active && IsForeground) hook = SetWindowsHookExW(13, filter, GetModuleHandleW(0), 0);
    }

    public void Stop()
    {
        if (!Active) return;
        UnhookWindowsHookEx(hook);
        hook = 0;
        generation++;
        switches.Reset();
        foreach (var key in held.Order().ToArray()) send(key, true); // Tab before its modifiers
        held.Clear();
    }

    private nint OnKey(int code, nint message, nint data)
    {
        if (code == 0 && Foreground &&
            Route(Marshal.ReadInt32(data), message == 0x101 || message == 0x105)) return 1;
        return CallNextHookEx(hook, code, message, data);
    }

    internal bool IsForeground => window == GetForegroundWindow();
    internal bool Foreground => Active && IsForeground;

    internal bool Route(int key, bool up)
    {
        if (!Foreground || !switches.Route((Keys)key, up, FullScreen, console)) return false;
        int current = generation;
        // Keep COM work out of the system callback. A hidden or replaced tab drops queued input.
        post(() =>
        {
            if (generation != current || !Foreground) return;
            if (up ? !held.Remove(key) : !held.Add(key)) return;
            send(key, up);
        });
        return true;
    }
}
