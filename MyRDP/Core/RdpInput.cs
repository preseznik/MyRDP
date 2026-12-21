using System.Windows.Forms;

namespace MyRDP;

// Only redirect shortcuts started in this foreground desktop. Keep the matching
// key-up even if the user releases the modifier first.
internal sealed class SwitchKeys
{
    private readonly HashSet<Keys> routed = [];
    private bool leftAlt, leftCtrl, rightCtrl;

    internal void Reset()
    {
        routed.Clear();
        leftAlt = leftCtrl = rightCtrl = false;
    }

    internal bool Route(Keys key, bool up, bool console)
    {
        switch (key)
        {
            case Keys.LControlKey: leftCtrl = !up; return false;
            case Keys.RControlKey: rightCtrl = !up; return false;
            case Keys.LMenu:
                // RDP handles Alt natively. The LAN canvas needs the scan code.
                leftAlt = !up;
                if (!console) return false;
                break;
        }
        if (up) return routed.Remove(key);
        if (routed.Contains(key)) return true;

        bool win = routed.Contains(Keys.LWin) || routed.Contains(Keys.RWin);
        bool ctrl = leftCtrl || rightCtrl;
        bool capture = key switch
        {
            Keys.LWin or Keys.RWin or Keys.LMenu or Keys.PrintScreen => true,
            Keys.LShiftKey or Keys.RShiftKey or Keys.RMenu => false,
            Keys.Tab => leftAlt || win || (ctrl && !console),
            Keys.Escape => leftAlt || ctrl || win,
            Keys.F4 or Keys.Space => leftAlt || win,
            Keys.Left or Keys.Right or Keys.Up or Keys.Down => win || (ctrl && leftAlt),
            // Send Win shortcuts through the same queue as the Windows key.
            _ => win && RemoteKeys.ScanCode(key).Scan is > 0 and <= 127
        };
        return capture && routed.Add(key);
    }
}

// Only a chord pressed and released in this desktop may release it.
// Track modifiers, never the characters typed. Right Alt can generate Ctrl (AltGr).
internal sealed class RdpEscape
{
    private bool leftCtrl, rightCtrl, alt, other, armed, used;

    public void Reset() => leftCtrl = rightCtrl = alt = other = armed = used = false;

    public bool Change(Keys key, bool down, bool extended)
    {
        if (key == Keys.RControlKey || key == Keys.ControlKey && extended) rightCtrl = down;
        else if (key is Keys.ControlKey or Keys.LControlKey) leftCtrl = down;
        else if (key == Keys.LMenu || key == Keys.Menu && !extended) alt = down;
        else
        {
            if (leftCtrl || rightCtrl || alt) used = true;
            other = down;
            return false;
        }
        bool ctrl = leftCtrl || rightCtrl;
        if (ctrl || alt)
        {
            used |= other;
            armed |= ctrl && alt;
            return false;
        }
        bool release = armed && !used;
        armed = used = false;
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
