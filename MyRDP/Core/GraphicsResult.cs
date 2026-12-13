using System.Text.Json;
using System.Text.RegularExpressions;

namespace MyRDP;

internal sealed record GraphicsResult(int ProcessBits, string Protocol, bool RemoteMetric,
    GraphicsResult.Check? D3D9Caps, GraphicsResult.Check D3D11Hardware, GraphicsResult.Check D3D11Software,
    string DefaultOutput, GraphicsResult.Check? LegacyModes, GraphicsResult.Check? Modes1)
{
    internal sealed record Check(string Result, int Count = 0, int Modes = 0, string? FeatureLevel = null)
    {
        public bool Success => Result == "0x00000000";
        public string Device => Success ? $"available · level {FeatureLevel}" : Result;
        public string Display(int number) => Success ? number == 1 ? "1 mode" : $"{number} modes" : Result;
    }

    public static GraphicsResult Parse(string payload, int bits)
    {
        const string invalid = "The companion returned an incomplete graphics result.";
        if (payload == "timeout") throw new InvalidDataException("The graphics check timed out.");
        if (payload is "failed" or "unavailable") throw new InvalidDataException("Windows could not run the built-in graphics check.");
        static bool Code(string? value) => value != null && Regex.IsMatch(value, @"\A0x[0-9A-F]{8}\z");
        static bool Device(Check? check) => check != null && Code(check.Result) &&
            (!check.Success || check.FeatureLevel != null && Regex.IsMatch(check.FeatureLevel, @"\A[0-9]{1,2}\.[0-9]\z"));
        static bool Modes(Check? check) => check == null || Code(check.Result) && check.Count >= 0 && check.Modes >= 0;
        try
        {
            if (payload.Length > ToolWire.MaxGraphics) throw new InvalidDataException(invalid);
            var value = JsonSerializer.Deserialize<GraphicsResult>(payload);
            if (value == null || value.ProcessBits != bits || value.Protocol is not ("RDP" or "Console" or "Other" or "Unknown") ||
                !Device(value.D3D11Hardware) || !Device(value.D3D11Software) || !Code(value.DefaultOutput) ||
                !Modes(value.D3D9Caps) || !Modes(value.LegacyModes) || !Modes(value.Modes1) ||
                value.DefaultOutput == "0x00000000" && (value.LegacyModes == null || value.Modes1 == null))
                throw new InvalidDataException(invalid);
            return value;
        }
        catch (JsonException) { throw new InvalidDataException(invalid); }
    }

    public string Summary =>
        $"{ProcessBits}-bit · {Protocol} · Windows remote flag {(RemoteMetric ? "on" : "off")}\n" +
        $"Direct3D 9 · {D3D9Caps?.Display(D3D9Caps.Modes) ?? "unavailable"}\n" +
        $"Direct3D 11 hardware · {D3D11Hardware.Device}\nDirect3D 11 software · {D3D11Software.Device}\n" +
        (DefaultOutput != "0x00000000" ? $"Display output · {DefaultOutput}" :
            $"DXGI · {LegacyModes!.Display(LegacyModes.Count)}\nDXGI 1.2 · {Modes1!.Display(Modes1.Count)}");

    public string Advice => !D3D11Hardware.Success ? "Hardware Direct3D 11 could not start in this session." :
        D3D9Caps is not { Success: true, Modes: > 0 } || LegacyModes is not { Success: true, Count: > 0 } ||
        Modes1 is not { Success: true, Count: > 0 } || DefaultOutput != "0x00000000"
            ? "Some display modes are unavailable. Try a windowed launch and compare with the physical desktop."
            : D3D9Caps.Modes == 1 || LegacyModes.Count == 1 || Modes1.Count == 1
                ? "Direct3D works, but only one mode was reported. Try windowed mode at the desktop resolution. An app may still reject RDP."
                : "Direct3D and display mode checks passed. An app can still reject a remote session.";
}
