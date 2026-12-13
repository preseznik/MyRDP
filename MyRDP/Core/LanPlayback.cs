using System.Runtime.InteropServices;

namespace MyRDP;

// Each LAN connection owns its decoder state and bounded WASAPI render queue.
internal sealed class LanPlayback : IDisposable
{
    private const DllImportSearchPath Search = DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32;
    [DefaultDllImportSearchPaths(Search), DllImport("LanMedia.dll")]
    private static extern nint OpenVideo(int width, int height, int encode);
    [DefaultDllImportSearchPaths(Search), DllImport("LanMedia.dll")]
    private static extern int ConvertVideo(nint decoder, byte[] input, int length, [Out] byte[] pixels, int capacity);
    [DefaultDllImportSearchPaths(Search), DllImport("LanMedia.dll")]
    private static extern void CloseVideo(nint decoder);
    [DefaultDllImportSearchPaths(Search), DllImport("LanMedia.dll")]
    private static extern nint OpenSound(int record);
    [DefaultDllImportSearchPaths(Search), DllImport("LanMedia.dll")]
    private static extern int PlaySoundBlock(nint player, byte[] input, int length);
    [DefaultDllImportSearchPaths(Search), DllImport("LanMedia.dll")]
    private static extern void CloseSound(nint player);

    private nint decoder, player;
    private int width, height;
    private byte[] pixels = [];
    public string SoundStatus { get; private set; } = "";

    // Sample RGB only. A decoder can return full-size opaque black pixels
    // without an error, even when the previous JPEG contained a desktop.
    internal static bool Blank(byte[] bgra, int width, int height) =>
        PictureCheck.Blank(width, height, (x, y) => BitConverter.ToInt32(bgra, 4 * (y * width + x)));

    public byte[]? Decode(StreamHeader format, byte[] input)
    {
        if (format.Width == 0) throw new InvalidDataException();
        try
        {
            if (decoder == 0 || width != format.Width || height != format.Height)
            {
                ResetVideo();
                (width, height) = (format.Width, format.Height);
                decoder = OpenVideo(width, height, 0);
                if (decoder == 0) return null;
                pixels = new byte[width * height * 4];
            }
            if (ConvertVideo(decoder, input, input.Length, pixels, pixels.Length) == pixels.Length) return pixels;
            ResetVideo();
        }
        catch (DllNotFoundException) { }
        return null;
    }

    public void ResetVideo()
    {
        if (decoder != 0) CloseVideo(decoder);
        decoder = 0;
        pixels = [];
    }

    public void Sound(int length, byte[] block)
    {
        if (length < 0)
        {
            Mute();
            SoundStatus = length == StreamHeader.NotShared ? "Enable system sound in Companion" : "Host audio unavailable";
            return;
        }
        if (SoundStatus == "Playback unavailable") return;
        SoundStatus = "Sound on";
        if (length == 0) return;
        try
        {
            if (player == 0) player = OpenSound(0);
            if (player != 0 && PlaySoundBlock(player, block, block.Length) >= 0) return;
        }
        catch (DllNotFoundException) { }
        Mute();
        SoundStatus = "Playback unavailable";
    }

    public void Mute()
    {
        if (player != 0) CloseSound(player);
        player = 0;
        SoundStatus = "";
    }

    public void Dispose()
    {
        ResetVideo();
        Mute();
    }
}
