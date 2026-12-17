using System.Runtime.InteropServices;

namespace MyRDP;

// Driver-free XInput controls. Share the key state with the keyboard so
// releasing a trigger cannot lift an arrow still held on the local keyboard.
internal sealed class LanGamepad(Action<ShareMessage> send)
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct State
    {
        public uint Packet;
        public ushort Buttons;
        public byte LeftTrigger, RightTrigger;
        public short X, Y, RightX, RightY;
    }

    [DllImport("xinput1_4.dll"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint XInputGetState(uint index, out State state);

    private readonly HashSet<int> keyboard = [];
    private readonly HashSet<int> pad = [];
    private readonly HashSet<int> next = [];
    private uint? connected;
    private long nextScan;

    internal bool CtrlOnly => (keyboard.Contains(0x1d) || keyboard.Contains(0x11d)) &&
        !keyboard.Overlaps([0x2a, 0x36, 0x38, 0x138, 0x15b, 0x15c]);

    private void Change(int key, bool pressed) =>
        send(new(pressed ? ShareEvent.KeyDown : ShareEvent.KeyUp, key & 127, key >> 8));

    public void Key(int scan, bool extended, bool down)
    {
        int key = scan | (extended ? 256 : 0);
        if ((down ? keyboard.Add(key) : keyboard.Remove(key)) && !pad.Contains(key)) Change(key, down);
    }

    public bool Poll()
    {
        if (connected is uint index)
        {
            if (XInputGetState(index, out var state) == 0) { Update(state); return true; }
            connected = null;
            Update(default);
        }
        if (Environment.TickCount64 < nextScan) return false;
        nextScan = Environment.TickCount64 + 1000;
        for (uint i = 0; i < 4; i++)
            if (XInputGetState(i, out var state) == 0)
            {
                connected = i;
                Update(state);
                return true;
            }
        return false;
    }

    internal void Update(State state)
    {
        next.Clear();
        int buttons = state.Buttons;
        if ((buttons & 1) != 0 || state.Y > 12000 || state.RightTrigger > 30) next.Add(0x148);
        if ((buttons & 2) != 0 || state.Y < -12000 || state.LeftTrigger > 30) next.Add(0x150);
        if ((buttons & 4) != 0 || state.X < -12000) next.Add(0x14b);
        if ((buttons & 8) != 0 || state.X > 12000) next.Add(0x14d);
        if ((buttons & 0x1000) != 0) next.Add(0x1c); // A → Enter
        if ((buttons & 0x2010) != 0) next.Add(0x01); // B / Start → Esc
        if ((buttons & 0x4000) != 0) next.Add(0x39); // X → Space
        if ((buttons & 0x8000) != 0) next.Add(0x13); // Y → R
        if ((buttons & 0x0020) != 0) next.Add(0x0e); // Back → Backspace
        if ((buttons & 0x0100) != 0) next.Add(0x2c); // LB → Z
        if ((buttons & 0x0200) != 0) next.Add(0x1e); // RB → A
        foreach (int key in pad)
            if (!next.Contains(key) && !keyboard.Contains(key)) Change(key, false);
        foreach (int key in next)
            if (!pad.Contains(key) && !keyboard.Contains(key)) Change(key, true);
        pad.Clear();
        pad.UnionWith(next);
    }

    public void Reset()
    {
        connected = null;
        nextScan = 0;
        keyboard.Clear();
        pad.Clear();
    }
}
