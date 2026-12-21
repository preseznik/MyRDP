using System.Windows.Forms;

namespace MyRDP;

// Only capture Tab if the switching modifier was pressed in this foreground
// session. Keep its matching key-up even when the modifier is released first.
internal sealed class SwitchKeys
{
    private bool leftWin, rightWin, leftAlt, tab;

    internal void Reset() => leftWin = rightWin = leftAlt = tab = false;

    internal bool Route(Keys key, bool up, bool fullScreen, bool console)
    {
        switch (key)
        {
            case Keys.LWin when !up || leftWin: leftWin = !up; return true;
            case Keys.RWin when !up || rightWin: rightWin = !up; return true;
            case Keys.LMenu:
                // RDP handles Alt natively. The LAN canvas needs the scan code.
                if (up && !leftAlt) return false;
                leftAlt = !up;
                return console && fullScreen;
            case Keys.Tab:
                if (!tab && (up || !fullScreen || !(leftAlt || leftWin || rightWin))) return false;
                tab = !up;
                return true;
            default: return false;
        }
    }

    internal static (int Scan, bool Extended) ConsoleKey(Keys key) => key switch
    {
        Keys.LWin or Keys.RWin => ((int)key, true),
        Keys.LMenu => (0x38, false),
        Keys.Tab => (0x0F, false),
        _ => throw new ArgumentOutOfRangeException(nameof(key))
    };
}

internal static class WindowsKeyData
{
    // IMsRdpClientNonScriptable.SendKeys takes WM_KEYDOWN/UP lParam data.
    public static int Encode(int key, bool up)
    {
        if (key is not (0x5B or 0x5C)) throw new ArgumentOutOfRangeException(nameof(key));
        return (key << 16) | 0x01000001 | (up ? unchecked((int)0xC0000000) : 0);
    }
}

// Only a chord pressed and released in this desktop may release it.
// Track modifiers, never the characters typed. Right Alt can generate Ctrl (AltGr).
internal sealed class RdpEscape
{
    private bool ctrl, alt, other, armed;

    public void Reset() => ctrl = alt = other = armed = false;

    public bool Change(Keys key, bool down, bool extended)
    {
        if (key is Keys.ControlKey or Keys.LControlKey or Keys.RControlKey) ctrl = down;
        else if (key == Keys.LMenu || key == Keys.Menu && !extended) alt = down;
        else
        {
            if (down || ctrl || alt) armed = false;
            other = down;
            return false;
        }
        if (down && ctrl && alt && !other) armed = true;
        if (ctrl || alt) return false;
        bool release = armed;
        armed = false;
        return release;
    }
}

internal enum DesktopMode { Resize, Fit, Native, Fixed720, Fixed1080, Fixed1440 }

internal readonly record struct DesktopSize(int Width, int Height, int Scale)
{
    public static DesktopSize? Fixed(DesktopMode mode) => mode switch
    {
        DesktopMode.Fixed720 => new(1280, 720, 100),
        DesktopMode.Fixed1080 => new(1920, 1080, 100),
        DesktopMode.Fixed1440 => new(2560, 1440, 100),
        _ => null
    };

    public static DesktopSize FromPixels(int width, int height, double scale) =>
        new(Math.Clamp(width, 800, 8192) & ~1, Math.Clamp(height, 600, 8192),
            Math.Clamp((int)Math.Round(scale * 100), 100, 500));

    public uint Millimeters(int pixels) => (uint)Math.Round(pixels * 25.4 * 100 / (96 * Scale));
    public uint DeviceScale => Scale >= 180 ? 180u : Scale >= 140 ? 140u : 100u;

    // SmartSizing shrinks each axis independently. Give it a centered control
    // with the guest's aspect ratio so the picture and input area stay aligned.
    internal static Padding FitPadding(DesktopMode mode, System.Drawing.Size remote, System.Drawing.Size viewport)
    {
        if (mode == DesktopMode.Native || remote.Width <= 0 || remote.Height <= 0 ||
            viewport.Width <= 0 || viewport.Height <= 0) return Padding.Empty;
        double scale = Math.Min((double)viewport.Width / remote.Width, (double)viewport.Height / remote.Height);
        if (scale >= 1) return Padding.Empty;
        int x = viewport.Width - Math.Max(1, (int)Math.Round(remote.Width * scale));
        int y = viewport.Height - Math.Max(1, (int)Math.Round(remote.Height * scale));
        return new(x / 2, y / 2, x - x / 2, y - y / 2);
    }

    // SmartSizing shrinks a large picture. Enlarge a smaller one with the
    // control's own zoom so mouse coordinates still match the remote pixels.
    internal static uint FitZoom(DesktopMode mode, System.Drawing.Size remote, System.Drawing.Size viewport)
    {
        if (mode == DesktopMode.Native || remote.Width <= 0 || remote.Height <= 0) return 100;
        long fit = Math.Min(100L * viewport.Width / remote.Width, 100L * viewport.Height / remote.Height);
        return (uint)Math.Clamp(fit, 100, 500);
    }
}
