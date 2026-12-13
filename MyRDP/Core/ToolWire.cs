using System;

namespace MyRDP;

// One static virtual channel per RDP control. Each UTF-16 message fits a single 1600-byte chunk.
internal static class ToolWire
{
    internal const string Channel = "mytools";
    internal const string SetupName = "Install MyRDP Companion.exe";
    internal const string CompanionPath = @"Programs\MyRDP\Companion\MyRDP.Companion.exe";
    internal const string Version = "tools-v3";
    internal const int MaxGraphics = 720;
    internal const int ScriptLimit = 2048, OutputLimit = 16384, ScriptChunk = 680;
    internal static bool ValidScript(string script) => script.Length <= ScriptLimit &&
        !string.IsNullOrWhiteSpace(script) && script.IndexOf('\0') < 0;
    internal const string Folder = @"C:\Temp";
    internal const int Chunk = 540, Batch = 64, MaxFile = 256 * 1024 * 1024;
    internal static readonly string[] Names = { "CVEbula", "CryptoFixer" };
    internal static bool ValidTool(string name, string hash) =>
        Array.IndexOf(Names, name) >= 0 && hash.Length == 64 && System.Text.RegularExpressions.Regex.IsMatch(hash, "^[0-9A-F]{64}$");
}
