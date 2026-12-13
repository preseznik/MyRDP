using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;

namespace MyRDP;

internal sealed class HostMedia : IDisposable
{
    private delegate IntPtr OpenVideo(int width, int height, int encode);
    private delegate int ConvertVideo(IntPtr video, IntPtr data, int stride, [Out] byte[] dest, int capacity);
    private delegate IntPtr OpenSound(int record);
    private delegate int ReadSound(IntPtr sound, [Out] byte[] data, int capacity);
    private delegate void Close(IntPtr handle);

    private readonly NativeModule? library;
    private readonly ConvertVideo? convert;
    private readonly ReadSound? read;
    private byte[]? output;
    private IntPtr encoder, sound;
    private bool encoderFailed, soundFailed;
    private Size size;

    public HostMedia()
    {
        try
        {
            library = new NativeModule("LanMedia.dll");
            convert = library.Export<ConvertVideo>("ConvertVideo");
            read = library.Export<ReadSound>("ReadSound");
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            // Media Foundation can be absent on Windows N or Server. JPEG still works.
            library?.Dispose();
            library = null;
        }
    }

    public byte[]? Encode(Bitmap bitmap, bool enable)
    {
        if (library == null) return null;
        if (!enable || bitmap.Size != size)
        {
            CloseEncoder();
            encoderFailed = false;
        }
        if (!enable || encoderFailed) return null;
        if (encoder == IntPtr.Zero)
        {
            size = bitmap.Size;
            encoder = library.Export<OpenVideo>("OpenVideo")(size.Width, size.Height, 1);
            if (encoder == IntPtr.Zero) { encoderFailed = true; return null; }
        }
        output ??= new byte[ShareMessage.MaxFrame];
        var pixels = bitmap.LockBits(new Rectangle(Point.Empty, size), ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
        int length;
        try { length = convert!(encoder, pixels.Scan0, pixels.Stride, output, output.Length); }
        finally { bitmap.UnlockBits(pixels); }
        if (length <= 0 || length > output.Length)
        {
            CloseEncoder();
            encoderFailed = true;
            return null;
        }
        var packet = new byte[length];
        Buffer.BlockCopy(output, 0, packet, 0, length);
        return packet;
    }

    public StreamHeader Header(byte[] audio, bool request, bool allowed)
    {
        int length = 0;
        if (!request || !allowed)
        {
            CloseAudio();
            soundFailed = false;
            if (request) length = StreamHeader.NotShared;
        }
        else
        {
            if (sound == IntPtr.Zero && !soundFailed && library != null)
                sound = library.Export<OpenSound>("OpenSound")(1);
            length = sound == IntPtr.Zero ? -1 : read!(sound, audio, audio.Length);
            if (length < 0)
            {
                CloseAudio();
                soundFailed = true;
                length = StreamHeader.NoDevice;
            }
        }
        return encoder != IntPtr.Zero ? new(size.Width, size.Height, length) : new(0, 0, length);
    }

    private void CloseEncoder()
    {
        if (encoder != IntPtr.Zero) library!.Export<Close>("CloseVideo")(encoder);
        encoder = IntPtr.Zero;
    }

    private void CloseAudio()
    {
        if (sound != IntPtr.Zero) library!.Export<Close>("CloseSound")(sound);
        sound = IntPtr.Zero;
    }

    public void Dispose()
    {
        CloseEncoder();
        CloseAudio();
        library?.Dispose();
    }
}
