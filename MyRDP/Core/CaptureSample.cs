using System;
using System.IO;

namespace MyRDP;

internal enum PictureState : byte { Unknown, Blank, Visible, Masked }

// FindOutput only. Older hosts use DXGI_ERROR_NOT_FOUND for all four cases.
internal enum OutputProblem
{
    None = 0, NoMatch = unchecked((int)0x887A0002),
    NoActiveTarget = unchecked((int)0x80040401), SizeMismatch, Rotated, ActiveWithoutDxgi
}

// Values 1 to 7 also come from DesktopCapture.cpp. Never accept error text
// or arbitrary paths from the host into a local diagnostic report.
internal enum CaptureStage : byte
{
    None, Factory, FindOutput, Device, DuplicateOutput, Staging, Acquire, Map,
    FirstFrameTimeout, OpenCapture, CopyFromScreen, ProcessFrame
}

[Flags]
internal enum CaptureFlags : byte
{
    None = 0, Console = 1, RemoteFlag = 2, Opened = 4, DisplayChanged = 8,
    Retry = 16, WakeRequested = 32, WakeAccepted = 64, WakeSkipped = 128
}

// Fixed-size V4 extension. No image content, session identifiers or remote strings.
internal struct CaptureSample
{
    internal const int Length = 16;
    internal ushort Width, Height, Milliseconds;
    internal byte Monitors, Failures;
    internal CaptureFlags Flags;
    internal PictureState Raw, Scaled;
    internal CaptureStage Stage;
    internal int Error;
    internal readonly OutputProblem Output => Stage == CaptureStage.FindOutput &&
        Enum.IsDefined(typeof(OutputProblem), Error) ? (OutputProblem)Error : OutputProblem.None;

    internal void Write(byte[] data, int offset)
    {
        BitConverter.GetBytes(Width).CopyTo(data, offset);
        BitConverter.GetBytes(Height).CopyTo(data, offset + 2);
        data[offset + 4] = Monitors;
        data[offset + 5] = (byte)Flags;
        data[offset + 6] = (byte)Raw;
        data[offset + 7] = (byte)Scaled;
        data[offset + 8] = (byte)Stage;
        data[offset + 9] = Failures;
        BitConverter.GetBytes(Milliseconds).CopyTo(data, offset + 10);
        BitConverter.GetBytes(Error).CopyTo(data, offset + 12);
    }

    internal static CaptureSample Read(byte[] data, int offset)
    {
        if (offset < 0 || data.Length - offset != Length ||
            data[offset + 6] > (byte)PictureState.Masked || data[offset + 7] > (byte)PictureState.Masked ||
            data[offset + 8] > (byte)CaptureStage.ProcessFrame || data[offset + 9] > 5)
            throw new InvalidDataException("Invalid capture diagnostics.");
        return new CaptureSample {
            Width = BitConverter.ToUInt16(data, offset), Height = BitConverter.ToUInt16(data, offset + 2),
            Monitors = data[offset + 4], Flags = (CaptureFlags)data[offset + 5],
            Raw = (PictureState)data[offset + 6], Scaled = (PictureState)data[offset + 7],
            Stage = (CaptureStage)data[offset + 8], Failures = data[offset + 9],
            Milliseconds = BitConverter.ToUInt16(data, offset + 10), Error = BitConverter.ToInt32(data, offset + 12)
        };
    }
}
