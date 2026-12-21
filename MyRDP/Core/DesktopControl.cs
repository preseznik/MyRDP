using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace MyRDP;

// Each hand-off invalidates all old requests, even when resuming the same tab.
internal sealed class DesktopControl : IDisposable
{
    private CancellationTokenSource lifetime = new();
    private string? frame;
    private int width, height, imageWidth, imageHeight;
    public string Id { get; private set; } = Guid.NewGuid().ToString("N");
    public CancellationToken Token => lifetime.Token;
    public bool Paused => lifetime.IsCancellationRequested;
    public bool Allows(string? id) => !Paused && id == Id;
    public void Pause()
    {
        frame = null;
        lifetime.Cancel();
    }

    public void Resume()
    {
        if (!Paused) return;
        lifetime.Dispose();
        lifetime = new();
        Id = Guid.NewGuid().ToString("N");
    }

    public void Dispose() { Pause(); lifetime.Dispose(); }

    public string NewFrame(int width, int height, int imageWidth, int imageHeight)
    {
        Token.ThrowIfCancellationRequested();
        (this.width, this.height, this.imageWidth, this.imageHeight) = (width, height, imageWidth, imageHeight);
        return frame = Guid.NewGuid().ToString("N");
    }

    public void InvalidateFrame() => frame = null;
    public bool HasFrame => frame != null;

    public (int X, int Y) MapClick(AgentRequest request, int currentWidth, int currentHeight)
    {
        if (!Allows(request.ControlId) || request.Action != AgentAction.Click || !request.Valid() ||
            frame == null || request.Frame != frame || width != currentWidth || height != currentHeight ||
            request.X >= imageWidth || request.Y >= imageHeight)
            throw new InvalidOperationException("Request a new screen before clicking.");
        InvalidateFrame();
        return ((int)((request.X + .5) * width / imageWidth), (int)((request.Y + .5) * height / imageHeight));
    }
}

internal static class RemoteKeys
{
    [DllImport("user32.dll", EntryPoint = "VkKeyScanW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern short VkKeyScan(char ch);
    [DllImport("user32.dll", EntryPoint = "MapVirtualKeyW")] private static extern uint MapVirtualKey(uint key, uint mode);

    private static readonly Dictionary<string, Keys> Names = new(StringComparer.OrdinalIgnoreCase) {
        ["enter"] = Keys.Enter, ["esc"] = Keys.Escape, ["escape"] = Keys.Escape, ["tab"] = Keys.Tab,
        ["space"] = Keys.Space, ["backspace"] = Keys.Back, ["delete"] = Keys.Delete, ["home"] = Keys.Home,
        ["end"] = Keys.End, ["insert"] = Keys.Insert, ["left"] = Keys.Left, ["right"] = Keys.Right,
        ["up"] = Keys.Up, ["down"] = Keys.Down, ["pageup"] = Keys.PageUp, ["pagedown"] = Keys.PageDown,
        ["win"] = Keys.LWin, ["shift"] = Keys.LShiftKey, ["ctrl"] = Keys.LControlKey, ["alt"] = Keys.LMenu
    };

    internal static Keys[] Chord(string chord)
    {
        var parts = chord.Split('+', StringSplitOptions.TrimEntries);
        if (parts.Length is < 1 or > 4) throw new FormatException("Invalid key chord.");
        var keys = new List<Keys>();
        foreach (var part in parts)
        {
            if (!Names.TryGetValue(part, out var key))
            {
                if (part.Length == 1 && char.IsAsciiLetterOrDigit(part[0])) key = (Keys)char.ToUpperInvariant(part[0]);
                else if (part.Length is 2 or 3 && part[0] is 'F' or 'f' && int.TryParse(part[1..], out int n) && n is >= 1 and <= 12)
                    key = Keys.F1 + (n - 1);
                else throw new FormatException("Unknown key.");
            }
            if (keys.Contains(key) || keys.Count < parts.Length - 1 &&
                key is not (Keys.LWin or Keys.LShiftKey or Keys.LMenu or Keys.LControlKey))
                throw new FormatException("Use modifiers followed by one key.");
            keys.Add(key);
        }
        return keys.ToArray();
    }

    internal static Keys[] Character(char c)
    {
        int value = VkKeyScan(c);
        if (char.IsControl(c) || value < 0 || value >> 8 > 7)
            throw new FormatException("Character unavailable in the local keyboard layout.");
        var keys = new List<Keys>();
        if ((value & 0x200) != 0) keys.Add(Keys.LControlKey);
        if ((value & 0x400) != 0) keys.Add(Keys.LMenu);
        if ((value & 0x100) != 0) keys.Add(Keys.LShiftKey);
        keys.Add((Keys)(value & 255));
        return keys.ToArray();
    }

    internal static async Task Write(AgentRequest request, Action<Keys[]> press, CancellationToken token)
    {
        string text = request.Action switch {
            AgentAction.Terminal => "powershell",
            AgentAction.StartCompanion => "\"%LOCALAPPDATA%\\" + ToolWire.CompanionPath + "\"",
            AgentAction.Type or AgentAction.Command => request.Text!,
            AgentAction.TerminalWrite => request.Text!.ReplaceLineEndings("\r"),
            _ => throw new InvalidOperationException()
        };
        bool run = request.Action is AgentAction.Terminal or AgentAction.StartCompanion;
        // Validate the entire text before sending the first key.
        var letters = text.Select(c => c switch {
            '\r' => Chord("Enter"), '\t' => Chord("Tab"), _ => Character(c)
        }).ToArray();
        token.ThrowIfCancellationRequested();
        if (run)
        {
            press(Chord("Win+R"));
            await Task.Delay(750, token);
        }
        foreach (var keys in letters)
        {
            token.ThrowIfCancellationRequested();
            press(keys);
            await Task.Delay(12, token);
        }
        token.ThrowIfCancellationRequested();
        if (run || request.Action == AgentAction.Command) press(Chord("Enter"));
    }

    internal static (int Scan, bool Extended) ScanCode(Keys key)
    {
        uint scan = MapVirtualKey((uint)key, 4);
        return ((int)(scan & 255), scan >> 8 == 0xe0);
    }

    internal static int Data(Keys key, bool up)
    {
        var (scan, extended) = ScanCode(key);
        if (scan == 0) throw new FormatException("Key unavailable on this keyboard.");
        return (scan << 16) | 1 | (extended ? 1 << 24 : 0) |
            (up ? unchecked((int)0xc0000000) : 0);
    }
}
