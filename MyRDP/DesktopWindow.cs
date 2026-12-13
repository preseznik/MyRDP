using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace MyRDP;

// The ActiveX control owns keyboard routing and may handle shortcuts before
// WinUI sees them. Observe the release gesture only in the foreground desktop.
internal sealed class DesktopWindow : Form
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Device
    {
        public ushort Page, Usage;
        public uint Flags;
        public nint Target;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Header
    {
        public uint Type, Size;
        public nint Device, Param;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KeyboardInput
    {
        public Header Header;
        public ushort Scan, Flags, Reserved, Key;
        public uint Message, Extra;
    }

    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool RegisterRawInputDevices(in Device device, uint count, uint size);
    [DllImport("user32.dll")] private static extern uint GetRawInputData(nint handle, uint command,
        out KeyboardInput input, ref uint size, uint headerSize);

    private readonly RdpEscape escape = new();
    internal event Action? ReleaseFocus;
    internal event Action<bool>? FocusChanged;
    public bool Listening { get; private set; }
    internal bool IsForeground => IsHandleCreated && GetForegroundWindow() == Handle;
    protected override bool ShowWithoutActivation => true;

    protected override void OnActivated(EventArgs e)
    {
        base.OnActivated(e);
        // An owned form can receive activation within a background application.
        // Recheck after Windows finishes moving focus to its ActiveX child.
        ListenInForeground();
        if (!Listening && IsHandleCreated) BeginInvoke(ListenInForeground);
    }

    internal void ListenInForeground()
    {
        if (Listening || !IsForeground || !Visible) return;
        // Generic Desktop / Keyboard. No background input or suppression of normal input.
        Listening = RegisterRawInputDevices(new Device { Page = 1, Usage = 6, Target = Handle },
            1, (uint)Marshal.SizeOf<Device>());
        FocusChanged?.Invoke(Listening);
    }

    protected override void OnDeactivate(EventArgs e)
    {
        StopListening();
        FocusChanged?.Invoke(false);
        base.OnDeactivate(e);
    }

    private void StopListening()
    {
        escape.Reset();
        if (!Listening) return;
        Listening = false;
        const uint remove = 1;
        RegisterRawInputDevices(new Device { Page = 1, Usage = 6, Flags = remove }, 1, (uint)Marshal.SizeOf<Device>());
    }

    protected override void OnHandleDestroyed(EventArgs e)
    {
        StopListening();
        base.OnHandleDestroyed(e);
    }

    protected override void WndProc(ref Message m)
    {
        const int wmInput = 0xff;
        const uint inputData = 0x10000003;
        if (m.Msg == wmInput && Listening && IsForeground && ContainsFocus && m.WParam == 0)
        {
            uint size = (uint)Marshal.SizeOf<KeyboardInput>();
            if (GetRawInputData(m.LParam, inputData, out var input, ref size, (uint)Marshal.SizeOf<Header>()) == size &&
                input.Header.Type == 1) KeyboardGesture((Keys)input.Key, input.Flags);
        }
        base.WndProc(ref m);
    }

    internal void KeyboardGesture(Keys key, ushort flags)
    {
        const ushort keyUp = 1, extended = 2;
        if (escape.Change(key, (flags & keyUp) == 0, (flags & extended) != 0)) ReleaseFocus?.Invoke();
    }
}
