namespace MyRDP;

internal static class TerminalInput
{
    internal static string For(AgentRequest request) => request.Action switch {
        AgentAction.Key => Key(request.Text!),
        AgentAction.Command => request.Text + "\r",
        AgentAction.Type or AgentAction.TerminalWrite => request.Text!,
        _ => throw new FormatException("This operation does not send terminal input.")
    };

    private static string Key(string key)
    {
        if (key.Length == 1) return key;
        if (key.Length == 6 && key.StartsWith("Ctrl+", StringComparison.OrdinalIgnoreCase) && char.IsAsciiLetter(key[5]))
            return ((char)(char.ToUpperInvariant(key[5]) - 'A' + 1)).ToString();
        if (key.Length == 5 && key.StartsWith("Alt+", StringComparison.OrdinalIgnoreCase)) return "\u001b" + key[4];
        return key.ToLowerInvariant() switch {
            "enter" => "\r", "tab" => "\t", "space" => " ", "backspace" => "\u007f", "esc" or "escape" => "\u001b",
            "up" => "\u001b[A", "down" => "\u001b[B", "right" => "\u001b[C", "left" => "\u001b[D",
            "home" => "\u001b[H", "end" => "\u001b[F", "delete" => "\u001b[3~", "insert" => "\u001b[2~",
            "pageup" => "\u001b[5~", "pagedown" => "\u001b[6~", "shift+tab" => "\u001b[Z",
            _ => throw new FormatException("Unknown terminal key. Use myrdp_terminal_write for terminal sequences.")
        };
    }
}
