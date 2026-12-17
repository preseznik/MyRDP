using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace MyRDP;

// Both endpoints must present the original per-user identity after pairing.
internal static class ShareTrust
{
    internal const int Port = 49322;
    public static bool Private(IPAddress ip)
    {
        if (ip.AddressFamily != AddressFamily.InterNetwork) return false;
        byte[] b = ip.GetAddressBytes();
        return b[0] == 10 || b[0] == 192 && b[1] == 168 || b[0] == 172 && b[1] >= 16 && b[1] <= 31;
    }

    public static string Pin(X509Certificate certificate)
    {
        using var sha = SHA256.Create();
        return BitConverter.ToString(sha.ComputeHash(certificate.GetRawCertData())).Replace("-", "");
    }

    public static bool Valid(string pin) => pin is { Length: 64 } && System.Text.RegularExpressions.Regex.IsMatch(pin, @"\A[A-F0-9]{64}\z");

    public static bool Matches(X509Certificate? certificate, string pin)
    {
        if (certificate == null || !Valid(pin) || Pin(certificate) != pin) return false;
        return Current(certificate);
    }

    internal static bool Current(X509Certificate certificate)
    {
        using var cert = new X509Certificate2(certificate);
        return DateTime.Now >= cert.NotBefore && DateTime.Now <= cert.NotAfter;
    }

    public static X509Certificate2 Identity(string folder, bool create)
    {
        string path = Path.Combine(folder, "desktop-identity.dat");
        if (create && !File.Exists(path))
        {
            using var rsa = RSA.Create();
            rsa.KeySize = 2048;
            var req = new CertificateRequest("CN=MyRDP LAN desktop", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            var now = DateTimeOffset.UtcNow;
            using var cert = req.CreateSelfSigned(now.AddMinutes(-5), now.AddYears(5));
            var bytes = cert.Export(X509ContentType.Pfx);
            try { Save(path, bytes); }
            finally { Array.Clear(bytes, 0, bytes.Length); }
        }
        var pfx = Load(path);
        try
        {
#if NETFRAMEWORK
            return new X509Certificate2(pfx, "", X509KeyStorageFlags.UserKeySet);
#else
            return X509CertificateLoader.LoadPkcs12(pfx, "", X509KeyStorageFlags.UserKeySet);
#endif
        }
        finally { Array.Clear(pfx, 0, pfx.Length); }
    }

    public static void Save(string path, byte[] bytes)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temporary, ProtectedData.Protect(bytes, null, DataProtectionScope.CurrentUser));
            if (File.Exists(path)) File.Replace(temporary, path, null);
            else File.Move(temporary, path);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    public static byte[] Load(string path) => ProtectedData.Unprotect(File.ReadAllBytes(path), null, DataProtectionScope.CurrentUser);
}

internal enum ShareAccess : byte { Decline, View, Control, RdpView, RdpControl, Switching, Locked, Inactive, PreparingDisplay, Unverified, VirtualUnavailable }
internal enum ShareEvent : byte { Frame, Release, Move, Down, Up, Wheel, KeyDown, KeyUp, WakeDisplay, RequestConsole, Transfer }

[Flags]
internal enum StreamOptions { None = 0, Hardware = 1, Sound = 2, Fast = 4 }

internal enum CaptureSource : byte { Unknown, DXGI, GDI, Masked }

// V2 adds three fields after a nonnegative video length. Zero dimensions
// mean JPEG. Otherwise the payload is a single Annex B H.264 access unit.
// V3 adds the running Companion version and capture source to each header.
internal readonly struct StreamHeader
{
    internal static readonly Version Build = typeof(StreamHeader).Assembly.GetName().Version!;
    public const int MaxAudio = 15360; // 80 ms, 48 kHz stereo PCM16
    public const int NoDevice = -1, NotShared = -2;
    public readonly int Width, Height, Audio;
    public StreamHeader(int width, int height, int audio)
    {
        if ((width != 0 || height != 0) &&
            (width < 16 || width > 1600 || height < 16 || height > 900 || ((width | height) & 1) != 0) ||
            audio < NotShared || audio > MaxAudio || audio > 0 && audio % 4 != 0)
            throw new InvalidDataException("Invalid media format.");
        Width = width;
        Height = height;
        Audio = audio;
    }

    public byte[] Encode(int length, CaptureSource? source = null, CaptureSample? sample = null)
    {
        if (sample.HasValue && !source.HasValue) throw new ArgumentException("Capture source required.");
        var data = new byte[sample.HasValue ? 20 + CaptureSample.Length : source.HasValue ? 20 : 16];
        BitConverter.GetBytes(length).CopyTo(data, 0);
        BitConverter.GetBytes(Width).CopyTo(data, 4);
        BitConverter.GetBytes(Height).CopyTo(data, 8);
        BitConverter.GetBytes(Audio).CopyTo(data, 12);
        if (source.HasValue)
        {
            data[16] = checked((byte)Build.Major);
            data[17] = checked((byte)Build.Minor);
            data[18] = checked((byte)Build.Build);
            data[19] = (byte)source.Value;
            sample?.Write(data, 20);
        }
        return data;
    }
}

// The viewer grants at most one frame ahead of display. Input and credit use the
// same ordered writer. Only a paired physical console controller can request
// a transfer. Its reply precedes the next picture on the same connection.
internal readonly struct ShareMessage
{
    public const int Version = 0x3144524D;
    public const int StreamVersion = 0x3244524D;
    public const int CaptureVersion = 0x3344524D;
    public const int TraceVersion = 0x3444524D;
    public const int PairConsole = 0x5044524D;
    // A separate pinned connection to the same serial listener. No capture
    // or input is started. Only a recent console controller can request it.
    public const int PrepareRdp = 0x5244524D;
    // Server-to-viewer only, in place of a JPEG length. RequestConsole only
    // opens the same host confirmation as the sharing bar's Move button.
    public const int MovingToConsole = -1;
    public const int CaptureUnavailable = -2;
    public const int TransferReply = -3;
    public const int MaxFrame = 4 * 1024 * 1024;
    public readonly ShareEvent Kind;
    public readonly int A, B;

    public ShareMessage(ShareEvent kind, int a = 0, int b = 0)
    {
        Kind = kind;
        A = a;
        B = b;
    }

    public bool Valid => Kind switch {
        ShareEvent.Transfer => ConsoleTransfer.ValidRequest((TransferOp)A, B),
        ShareEvent.Frame => ((StreamOptions)A & ~(StreamOptions.Hardware | StreamOptions.Sound | StreamOptions.Fast)) == 0 && B == 0,
        ShareEvent.Release or ShareEvent.WakeDisplay or ShareEvent.RequestConsole => A == 0 && B == 0,
        ShareEvent.Move => A >= 0 && A <= 65535 && B >= 0 && B <= 65535,
        ShareEvent.Down or ShareEvent.Up => A >= 1 && A <= 3 && B == 0,
        ShareEvent.Wheel => A >= -1200 && A <= 1200 && B == 0,
        ShareEvent.KeyDown or ShareEvent.KeyUp => A >= 1 && A <= 127 && (B == 0 || B == 1),
        _ => false
    };

    public byte[] Encode()
    {
        if (!Valid) throw new InvalidDataException();
        var data = new byte[9];
        data[0] = (byte)Kind;
        BitConverter.GetBytes(A).CopyTo(data, 1);
        BitConverter.GetBytes(B).CopyTo(data, 5);
        return data;
    }

    public static ShareMessage Read(BinaryReader reader)
    {
        var message = new ShareMessage((ShareEvent)reader.ReadByte(), reader.ReadInt32(), reader.ReadInt32());
        if (!message.Valid) throw new InvalidDataException();
        return message;
    }
}
