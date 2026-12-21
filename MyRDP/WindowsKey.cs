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
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool IsChild(nint parent, nint child);

    private readonly nint window;
    private readonly DesktopWindow? desktop;
    private readonly Action<Action> post;
    private readonly bool console;
    private readonly SwitchKeys switches = new();
    private readonly Action<int, bool> send;
    private readonly Filter filter;
    private nint hook;
    private readonly Filter tabFilter;
    private nint tabHook;
    private int generation;
    private readonly HashSet<int> held = [];
    internal bool Active => hook != 0;

    public WindowsKey(DesktopWindow host, Action<int, bool> send)
        : this(host.Handle, action => host.BeginInvoke(action), send, false) => desktop = host;

    internal WindowsKey(nint window, Action<Action> post, Action<int, bool> send, bool console)
    {
        this.window = window;
        this.post = post;
        this.console = console;
        this.send = send;
        filter = OnKey;
        tabFilter = OnTab;
    }

    public void Start()
    {
        if (!Active && IsForeground) hook = SetWindowsHookExW(13, filter, GetModuleHandleW(0), 0);
    }

    public void Stop()
    {
        if (tabHook != 0)
        {
            UnhookWindowsHookEx(tabHook);
            tabHook = 0;
        }
        if (!Active) return;
        UnhookWindowsHookEx(hook);
        hook = 0;
        generation++;
        switches.Reset();
        // Release the shortcut before its modifiers, including keys such as F4.
        foreach (var key in held.OrderBy(k => (Keys)k is Keys.LWin or Keys.RWin or Keys.LMenu).ToArray())
            send(key, true);
        held.Clear();
    }

    // WinUI can consume Tab for focus navigation before PreviewKeyDown.
    // Handle only messages removed from this viewer's UI thread queue.
    internal void StartConsoleTab()
    {
        const int whGetMessage = 3;
        if (console && tabHook == 0)
            tabHook = SetWindowsHookExW(whGetMessage, tabFilter, 0, GetCurrentThreadId());
    }

    private nint OnTab(int code, nint removed, nint message)
    {
        const int keyDown = 0x100, keyUp = 0x101, wmNull = 0;
        if (code == 0 && removed == 1 && tabHook != 0)
        {
            // MSG starts with HWND, UINT message and pointer-aligned WPARAM.
            int kind = Marshal.ReadInt32(message, nint.Size);
            if (kind is keyDown or keyUp && Marshal.ReadIntPtr(message, 2 * nint.Size) == (int)Keys.Tab &&
                (IsForeground || App.BackgroundSmoke))
            {
                var target = Marshal.ReadIntPtr(message);
                if (target == window || IsChild(window, target))
                {
                    Marshal.WriteInt32(message, nint.Size, wmNull);
                    send((int)Keys.Tab, kind == keyUp);
                }
            }
        }
        return CallNextHookEx(tabHook, code, removed, message);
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
        if (!Foreground || !switches.Route((Keys)key, up, console)) return false;
        // A swallowed shortcut may never reach WM_INPUT. It still counts as a
        // third key, so Ctrl+Alt+Tab must not trigger the release gesture.
        desktop?.KeyboardGesture((Keys)key, (ushort)(up ? 1 : 0));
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
