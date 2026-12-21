using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using MSTSCLib;

namespace MyRDP;

internal sealed partial class RdpSurface
{
    [DllImport("user32.dll")] private static extern bool PrintWindow(nint hwnd, nint dc, uint flags);
    [DllImport("gdi32.dll")] private static extern bool SetViewportOrgEx(nint dc, int x, int y, out Point previous);
    [DllImport("user32.dll")] private static extern nint ChildWindowFromPointEx(nint parent, Point point, uint flags);
    [DllImport("user32.dll")] private static extern int MapWindowPoints(nint from, nint to, ref Point point, uint count);
    [DllImport("user32.dll")] private static extern bool IsChild(nint parent, nint child);
    [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW", SetLastError = true)]
    private static extern nint SendMessageTimeout(nint hwnd, uint message, nuint wparam, nint lparam, uint flags, uint timeout, out nuint result);

    internal bool AgentReady => !disposed && signedIn && !reconnecting && Client.IsHandleCreated;

    internal Size Viewport => Client.ClientSize;

    // Capture only the native RDP window. Never sample screen coordinates, which
    // can include unrelated applications or local credential/approval dialogs.
    internal (byte[] Bytes, Size Size)? Snapshot(int limit)
    {
        var source = Viewport;
        if (disposed || !signedIn || reconnecting || source.Width < 2 || source.Height < 2 ||
            (long)source.Width * source.Height > 36_000_000) return null;
        double scale = Math.Min(1, (double)limit / Math.Max(source.Width, source.Height));
        var size = new Size(Math.Max(1, (int)(source.Width * scale)), Math.Max(1, (int)(source.Height * scale)));
        try
        {
            if (Client.GetOcx() is IRemoteDesktopClient remote)
            {
                string uri = remote.Actions.GetSnapshot(SnapshotEncodingType.SnapshotEncodingDataUri,
                    SnapshotFormatType.SnapshotFormatJpeg, (uint)size.Width, (uint)size.Height);
                if (uri?.StartsWith("data:image/jpeg;base64,", StringComparison.OrdinalIgnoreCase) == true)
                    return (Convert.FromBase64String(uri[(uri.IndexOf(',') + 1)..].TrimEnd('\0')), size);
            }
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException or FormatException or NotSupportedException) { }
        // The fallback paints the entire host. Crop its margins so frame
        // coordinates still match clicks relative to the ActiveX control.
        var canvas = host.ClientSize;
        if (canvas.Width < 2 || canvas.Height < 2 || (long)canvas.Width * canvas.Height > 36_000_000) return null;
        using var bitmap = new Bitmap(canvas.Width, canvas.Height, PixelFormat.Format32bppRgb);
        var image = host.Visible ? PaintSurface(bitmap, size, true) : null;
        image ??= PaintSurface(bitmap, size, false);
        return image == null ? null : (image, size);
    }

    private byte[]? PaintSurface(Bitmap bitmap, Size size, bool printHost)
    {
        using (var graphics = Graphics.FromImage(bitmap))
        {
            var dc = graphics.GetHdc();
            try
            {
                if (printHost)
                {
                    if (!PrintWindow(host.Handle, dc, 3)) return null; // client area and full content
                }
                else
                {
                    // Hidden and recently restored forms may skip their children.
                    // Ask the native controls to paint directly without activation.
                    foreach (Control child in host.Controls.Cast<Control>().Reverse())
                    {
                        if (!child.IsHandleCreated) continue;
                        SetViewportOrgEx(dc, child.Left, child.Top, out var previous);
                        SendMessageTimeout(child.Handle, 0x317, (nuint)dc, 0x1C, 2, 200, out _);
                        SetViewportOrgEx(dc, previous.X, previous.Y, out _);
                    }
                }
            }
            finally { graphics.ReleaseHdc(dc); }
        }
        using var scaled = new Bitmap(size.Width, size.Height);
        using (var graphics = Graphics.FromImage(scaled))
            graphics.DrawImage(bitmap, new Rectangle(Point.Empty, size), Client.Bounds, GraphicsUnit.Pixel);
        // A hidden or accelerated control may decline to paint. Keep the last
        // preview instead of replacing it with an empty frame.
        var first = scaled.GetPixel(0, 0);
        bool blank = true;
        for (int y = 0; y < size.Height && blank; y += Math.Max(1, size.Height / 32))
            for (int x = 0; x < size.Width; x += Math.Max(1, size.Width / 32))
                if (scaled.GetPixel(x, y) != first) { blank = false; break; }
        if (blank) return null;
        using var stream = new MemoryStream();
        scaled.Save(stream, ImageFormat.Jpeg);
        return stream.ToArray();
    }

    internal void Press(Keys[] keys)
    {
        if (!AgentReady) throw new OperationCanceledException();
        var input = (IMsRdpClientNonScriptable)Client.GetOcx()!;
        void Send(Keys key, bool up)
        {
            int data = RemoteKeys.Data(key, up);
            input.SendKeys(1, ref up, ref data);
        }
        int held = 0;
        try
        {
            for (; held < keys.Length; held++) Send(keys[held], false);
        }
        finally
        {
            while (held > 0)
            {
                try { Send(keys[--held], true); }
                catch (COMException) when (held > 0) { /* Still release the other modifiers. */ }
            }
        }
    }

    internal void Click(int x, int y, string button)
    {
        if (!AgentReady || !Client.ClientRectangle.Contains(x, y)) throw new OperationCanceledException();
        var point = new Point(x, y);
        nint target = Client.Handle;
        for (int i = 0; i < 12; i++)
        {
            // A hidden parent makes even its active input child invisible.
            var next = ChildWindowFromPointEx(target, point, host.Visible ? 7u : 6u);
            if (next == 0 || next == target) break;
            MapWindowPoints(target, next, ref point, 1);
            target = next;
        }
        // Route only to this control's child hierarchy, never the global mouse.
        void Send(uint msg, nuint state)
        {
            if ((target != Client.Handle && !IsChild(Client.Handle, target)) ||
                SendMessageTimeout(target, msg, state, (point.Y << 16) | (point.X & 65535), 2, 200, out _) == 0)
                throw new InvalidOperationException("The remote desktop did not accept the click.");
        }
        bool right = button == "right";
        Send(0x200, 0);
        Send(right ? 0x204u : 0x201u, right ? 2u : 1u);
        Send(right ? 0x205u : 0x202u, 0);
        if (button == "double") { Send(0x203, 1); Send(0x202, 0); }
    }
}
