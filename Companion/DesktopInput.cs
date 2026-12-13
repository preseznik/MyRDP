using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace MyRDP;

// Runs on the sharing worker, never on a service or a different Windows desktop.
internal sealed class DesktopInput : IDisposable
{
    [DllImport("kernel32.dll")] private static extern uint WTSGetActiveConsoleSessionId();
    [DllImport("user32.dll")] private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
    [DllImport("user32.dll")] private static extern IntPtr OpenInputDesktop(uint flags, bool inherit, uint access);
    [DllImport("user32.dll")] private static extern bool CloseDesktop(IntPtr desktop);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetUserObjectInformation(IntPtr handle, int index, System.Text.StringBuilder value, int size, out int needed);
    [DllImport("user32.dll")] private static extern uint SendInput(uint count, NativeInput[] inputs, int size);

    // INPUT layout on the x64 Companion. Mouse and keyboard share the same union.
    [StructLayout(LayoutKind.Explicit, Size = 40)]
    private struct NativeInput
    {
        [FieldOffset(0)] public uint Type;
        [FieldOffset(8)] public int X;
        [FieldOffset(12)] public int Y;
        [FieldOffset(16)] public int Data;
        [FieldOffset(20)] public uint MouseFlags;
        [FieldOffset(10)] public ushort ScanCode;
        [FieldOffset(12)] public uint KeyFlags;
    }

    private static readonly int session = Process.GetCurrentProcess().SessionId;
    internal sealed class DpiScope : IDisposable
    {
        private readonly IntPtr previous = SetThreadDpiAwarenessContext(new IntPtr(-4));
        public void Dispose()
        {
            if (previous != IntPtr.Zero) SetThreadDpiAwarenessContext(previous);
        }
    }
    public static bool AtConsole => WTSGetActiveConsoleSessionId() == session;

    private readonly HashSet<int> held = new();
    private readonly DpiScope dpi = new();
    private Rectangle virtualDesktop;
    public Size Size { get; private set; }
    public bool DisplayChanged => SystemInformation.PrimaryMonitorSize != Size || SystemInformation.VirtualScreen != virtualDesktop;

    public DesktopInput()
    {
        UpdateDisplay();
    }

    public void UpdateDisplay()
    {
        Release();
        Size = SystemInformation.PrimaryMonitorSize;
        virtualDesktop = SystemInformation.VirtualScreen;
    }

    public void Check()
    {
        // Windows can attach the console before the user desktop is ready.
        // End this stream immediately, but allow a new authenticated connection
        // after the switch. A locked session can only report its status.
        if (!AtConsole && !SystemInformation.TerminalServerSession)
            throw new IOException("The desktop changed. Start a new share.");
        IntPtr desktop = OpenInputDesktop(0, false, 1);
        try
        {
            var name = new System.Text.StringBuilder(64);
            if (desktop == IntPtr.Zero || !GetUserObjectInformation(desktop, 2, name, 128, out _) ||
                !string.Equals(name.ToString(), "Default", StringComparison.OrdinalIgnoreCase))
                throw new IOException("Sharing stopped when Windows switched desktops.");
        }
        finally { if (desktop != IntPtr.Zero) CloseDesktop(desktop); }
    }

    private static NativeInput Button(int code, bool up)
    {
        if (code < 0) return new NativeInput { MouseFlags = (uint)(2 << ((-code - 1) * 2 + (up ? 1 : 0))) };
        return new NativeInput { Type = 1, ScanCode = (ushort)(code & 127),
            KeyFlags = 8u | (up ? 2u : 0u) | (uint)(code >> 8) };
    }

    public void Apply(ShareMessage packet)
    {
        Check();
        if (DisplayChanged) { Release(); return; }
        NativeInput input;
        switch (packet.Kind)
        {
            case ShareEvent.Release: Release(); return;
            case ShareEvent.Move:
                input = new NativeInput { MouseFlags = 0xc001,
                    X = Coordinate(packet.A, Size.Width, virtualDesktop.Left, virtualDesktop.Width),
                    Y = Coordinate(packet.B, Size.Height, virtualDesktop.Top, virtualDesktop.Height) };
                break;
            case ShareEvent.Wheel: input = new NativeInput { MouseFlags = 0x800, Data = packet.A }; break;
            default:
                bool up = packet.Kind == ShareEvent.KeyUp || packet.Kind == ShareEvent.Up;
                int code = packet.Kind is ShareEvent.Up or ShareEvent.Down ? -packet.A : packet.A | (packet.B << 8);
                if (up && !held.Contains(code)) return;
                input = Button(code, up);
                Send(input);
                if (up) held.Remove(code); else held.Add(code);
                return;
        }
        Send(input);
    }

    internal static int Coordinate(int value, int size, int origin, int extent) =>
        (int)Math.Round((value * (size - 1d) - origin * 65535d) / (extent - 1));

    private static void Send(NativeInput input)
    {
        if (SendInput(1, new[] { input }, 40) == 0)
            throw new InvalidOperationException("Windows blocked input. End sharing or try a standard desktop app.");
    }

    private void Release()
    {
        foreach (int code in held) SendInput(1, new[] { Button(code, true) }, 40);
        held.Clear();
    }

    public void Dispose()
    {
        Release();
        dpi.Dispose();
    }
}
