using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using Encoder = System.Drawing.Imaging.Encoder;

namespace MyRDP;

// The capture module is embedded so the per-user, single-file installer still works.
internal sealed class NativeModule : IDisposable
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadLibraryEx(string path, IntPtr file, uint flags);
    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern IntPtr GetProcAddress(IntPtr library, string name);
    [DllImport("kernel32.dll")] private static extern bool FreeLibrary(IntPtr library);
    private readonly string path;
    private IntPtr library;

    public NativeModule(string resource, string? folder = null)
    {
        path = Path.Combine(folder ?? Path.GetTempPath(), "MyRDP-" + Guid.NewGuid().ToString("N") + ".dll");
        using var source = typeof(NativeModule).Assembly.GetManifestResourceStream(resource)
            ?? throw new InvalidDataException("Missing desktop capture module.");
        using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None)) source.CopyTo(file);
        try
        {
            using var image = File.OpenRead(path);
            source.Position = 0;
            if (ToolReceiver.Hash(image) != ToolReceiver.Hash(source)) throw new InvalidDataException();
            library = LoadLibraryEx(path, IntPtr.Zero, 0x800); // LOAD_LIBRARY_SEARCH_SYSTEM32
            if (library == IntPtr.Zero) throw new InvalidOperationException("Windows could not load desktop capture.");
        }
        catch { Dispose(); throw; }
    }

    public T Export<T>(string name) where T : Delegate =>
        (T)Marshal.GetDelegateForFunctionPointer(GetProcAddress(library, name), typeof(T));

    public void Dispose()
    {
        if (library != IntPtr.Zero) FreeLibrary(library);
        library = IntPtr.Zero;
        try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}

internal sealed class CaptureFailure : InvalidOperationException
{
    internal CaptureStage Stage { get; }
    internal CaptureFailure(CaptureStage stage, int code) : base("Display capture interrupted.")
    {
        Stage = stage;
        HResult = code;
    }
}

internal sealed class CaptureModule : IDisposable
{
    private delegate IntPtr Open(int width, int height, out int stage, out int status);
    private delegate int Read(IntPtr capture, IntPtr ptr, int stride, int height, out int stage);
    private delegate void Close(IntPtr capture);
    private readonly NativeModule library = new("DesktopCapture.dll");
    private IntPtr capture;
    private readonly Read read;
    private readonly Close close;

    public CaptureModule()
    {
        read = library.Export<Read>("ReadCapture");
        close = library.Export<Close>("CloseCapture");
    }

    public void Begin(int width, int height)
    {
        capture = library.Export<Open>("OpenCapture")(width, height, out var stage, out var status);
        if (capture == IntPtr.Zero) throw new CaptureFailure((CaptureStage)stage, status);
    }

    public int Copy(Bitmap target)
    {
        var data = target.LockBits(new Rectangle(0, 0, target.Width, target.Height),
            ImageLockMode.ReadWrite, PixelFormat.Format32bppRgb);
        try
        {
            int result = read(capture, data.Scan0, data.Stride, data.Height, out var stage);
            if (result < 0) throw new CaptureFailure((CaptureStage)stage, result);
            return result;
        }
        finally { target.UnlockBits(data); }
    }

    public void Dispose()
    {
        if (capture != IntPtr.Zero) close(capture);
        capture = IntPtr.Zero;
        library.Dispose();
    }
}

// One instance per authenticated stream. A black frame can be followed by
// unchanged heartbeats, so use elapsed time rather than counting pictures.
internal sealed class CaptureRecovery
{
    private long? since;
    private int retries;
    private bool waitingForOutput;

    internal bool Retry(CaptureSource source, bool blank, long now, OutputProblem output = OutputProblem.None)
    {
        if (!blank || source is not (CaptureSource.DXGI or CaptureSource.GDI))
        {
            since = null;
            retries = 0;
            waitingForOutput = false;
            return false;
        }
        // FindOutput is reported only on the frame that reopened GDI. Keep
        // checking every three seconds while a disconnected screen is blank.
        if (source == CaptureSource.DXGI) waitingForOutput = false;
        else if (output != OutputProblem.None)
            waitingForOutput = output is OutputProblem.NoActiveTarget or OutputProblem.ActiveWithoutDxgi;
        since ??= now;
        // A loading screen can be genuinely black. Back off after testing both paths.
        if (now - since.Value < (retries == 0 ? 1200 : retries == 1 || waitingForOutput ? 3000 : 15000)) return false;
        since = now;
        retries++;
        waitingForOutput = false;
        return true;
    }
}

internal sealed class DesktopCapture : IDisposable
{
    [DllImport("user32.dll")] private static extern bool GetCursorInfo(ref CursorInfo info);
    [StructLayout(LayoutKind.Sequential)]
    private struct CursorInfo { public int Size, Flags; public IntPtr Handle; public Point Position; }

    private readonly CaptureModule? module;
    private readonly Action<Bitmap>? copyDisplay;
    private readonly Bitmap desktop, scaled;
    private readonly ImageCodecInfo jpeg = ImageCodecInfo.GetImageEncoders().Single(c => c.FormatID == ImageFormat.Jpeg.Guid);
    private readonly EncoderParameters options = new(1);
    private bool initialized;
    private bool hardware;
    internal bool Blank { get; private set; }
    internal CaptureSource Source { get; private set; }
    internal PictureState Raw { get; private set; }
    internal PictureState Scaled => Source == CaptureSource.Masked ? PictureState.Masked :
        Blank ? PictureState.Blank : PictureState.Visible;

    public DesktopCapture(Size size, Action<Bitmap>? copyDisplay = null)
    {
        if (size.Width < 1 || size.Height < 1) throw new InvalidOperationException("The primary display is not ready.");
        double ratio = Math.Min(1, Math.Min(1600d / size.Width, 900d / size.Height));
        desktop = new Bitmap(size.Width, size.Height, PixelFormat.Format32bppRgb);
        int Even(double dimension) => Math.Max(1, (int)dimension & ~1);
        scaled = new Bitmap(Even(size.Width * ratio), Even(size.Height * ratio), PixelFormat.Format32bppRgb);
        options.Param[0] = new EncoderParameter(Encoder.Quality, 76L);
        this.copyDisplay = copyDisplay;
        Source = copyDisplay == null ? CaptureSource.DXGI : CaptureSource.GDI;
        if (copyDisplay != null) return;
        try { module = new CaptureModule(); module.Begin(size.Width, size.Height); }
        catch { Dispose(); throw; }
    }

    public byte[] Frame(CancellationToken token, HostMedia? media = null, bool requestHardware = false, bool trace = false)
    {
        token.ThrowIfCancellationRequested();
        if (copyDisplay != null) copyDisplay(desktop);
        for (int attempt = 0; module != null; attempt++)
        {
            token.ThrowIfCancellationRequested();
            int result = module.Copy(desktop);
            if (attempt > 130) throw new CaptureFailure(CaptureStage.FirstFrameTimeout, 0);
            if (initialized && result == 0 && hardware == requestHardware) return Array.Empty<byte>();
            if (result > 0)
            {
                Source = result == 2 ? CaptureSource.Masked : CaptureSource.DXGI;
                initialized = true;
            }
            if (initialized) break;
        }
        hardware = requestHardware;
        if (trace) Raw = Source == CaptureSource.Masked ? PictureState.Masked :
            IsBlank(desktop) ? PictureState.Blank : PictureState.Visible;
        using (var g = Graphics.FromImage(scaled))
        {
            g.InterpolationMode = InterpolationMode.Bilinear;
            g.DrawImage(desktop, new Rectangle(Point.Empty, scaled.Size), 0, 0, desktop.Width, desktop.Height, GraphicsUnit.Pixel);
        }
        // The pointer is composited separately and can be the only visible
        // pixels after a display switch. Test the actual image before drawing it.
        Blank = Source != CaptureSource.Masked && IsBlank(scaled);
        var cursor = new CursorInfo { Size = Marshal.SizeOf(typeof(CursorInfo)) };
        if (GetCursorInfo(ref cursor) && cursor.Flags == 1 && cursor.Handle != IntPtr.Zero)
        {
            using var g = Graphics.FromImage(scaled);
            using var pointer = new Cursor(cursor.Handle);
            var pos = new Point(cursor.Position.X * scaled.Width / desktop.Width - pointer.HotSpot.X,
                cursor.Position.Y * scaled.Height / desktop.Height - pointer.HotSpot.Y);
            pointer.Draw(g, new Rectangle(pos, pointer.Size));
        }
        if (media?.Encode(scaled, requestHardware) is { } compressed) return compressed;
        using var stream = new MemoryStream();
        scaled.Save(stream, jpeg, options);
        return stream.ToArray();
    }

    private static bool IsBlank(Bitmap image)
    {
        var data = image.LockBits(new Rectangle(Point.Empty, image.Size), ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
        try
        {
            return PictureCheck.Blank(data.Width, data.Height,
                (x, y) => Marshal.ReadInt32(data.Scan0, y * data.Stride + 4 * x));
        }
        finally { image.UnlockBits(data); }
    }

    public void Dispose()
    {
        module?.Dispose();
        desktop.Dispose();
        scaled.Dispose();
        options.Dispose();
    }
}
