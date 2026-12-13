using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace MyRDP;

// One channel reader per RDP session. Tools and PowerShell have distinct approvals.
internal sealed class ToolReceiver(string folder, Func<bool> approve, Func<string, string, bool> run, Action<string> show,
    Func<int, string>? graphics = null, Func<bool>? standbyGraphics = null, Func<string, string>? pair = null,
    Func<string>? desktopInfo = null, Action? openDisplay = null, PowerShellChannel? powershell = null) : IDisposable
{
    private string? pending, approved;
    private FileStream? output;
    private string? partial;
    private string target = "", digest = "";
    private int expected;
    private DateTime lastData;
    private bool failed;

    internal static string Hash(Stream stream)
    {
        using var sha = SHA256.Create();
        return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "");
    }

    private void CheckFolder()
    {
        if ((File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Cannot use a linked folder.");
    }

    public void Expire()
    {
        powershell?.Expire();
        if (output != null && DateTime.UtcNow - lastData > TimeSpan.FromSeconds(30)) Cancel();
    }

    private void Cancel()
    {
        output?.Dispose();
        output = null;
        if (partial == null) return;
        try { File.Delete(partial); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            show("Incomplete copy left at " + partial);
        }
        partial = null;
    }

    public void Dispose()
    {
        powershell?.Dispose();
        approved = pending = null;
        Cancel();
    }

    public byte[]? Receive(byte[] buffer, int count)
    {
        if (count < 2 || count > 1608 || (count & 1) != 0) return null;
        // Static channels normally deliver just the payload. Some clients include CHANNEL_PDU_HEADER.
        int start = count >= 8 && BitConverter.ToInt32(buffer, 0) == count - 8 ? 8 : 0;
        string message = Encoding.Unicode.GetString(buffer, start, count - start).TrimEnd('\0');
        if (message.StartsWith("+", StringComparison.Ordinal))
        {
            if (approved != null && message.StartsWith("+" + approved + "|", StringComparison.Ordinal))
                Handle("+" + message.Substring(34));
            return null;
        }
        if (message.Length < 34 || message[32] != '|' || !Guid.TryParseExact(message.Substring(0, 32), "N", out _)) return null;
        var reply = Dispatch(message.Substring(33));
        return reply == null ? null : Encoding.Unicode.GetBytes(message.Substring(0, 33) + reply);
    }

    // The WTS channel selects the Windows session. A new client connection must obtain
    // fresh approval before it can even examine the fixed tool destinations.
    private string? Dispatch(string request)
    {
        if (request.Length < 34 || request[32] != '|' || !Guid.TryParseExact(request.Substring(0, 32), "N", out _))
            return "invalid";
        string session = request.Substring(0, 32);
        string command = request.Substring(33);
        if (command == "revoke" && (session == pending || session == approved))
        {
            Dispose();
            show("Standby · Approval cleared.");
            return "locked";
        }
        if (command is ToolWire.Version or "tools-v2")
        {
            if (approved == session) return "active";
            if (session != pending) powershell?.Dispose();
            Cancel();
            approved = null;
            pending = session;
            return "standby";
        }
        if (command == "enable" && session == pending)
        {
            if (!approve()) { Dispose(); return "declined"; }
            pending = null;
            approved = session;
            return "active";
        }
        if (command.StartsWith("ps|", StringComparison.Ordinal) && powershell != null)
        {
            if (session != pending && session != approved) return "denied";
            if (output != null && !command.EndsWith("|end", StringComparison.Ordinal) &&
                !command.EndsWith("|stop", StringComparison.Ordinal)) return "busy";
            return powershell.Receive(command);
        }
        if (command == "laninfo" && (session == pending || session == approved))
            return desktopInfo?.Invoke() ?? "invalid";
        if (session == pending && standbyGraphics?.Invoke() == true)
        {
            if (command == "diagnostics") return "graphics";
            if (command is "graphics32" or "graphics64") return Handle(command);
        }
        if (session != approved) return "locked";
        if (command == "displaysettings" && openDisplay != null)
        {
            if (output != null) return "busy";
            openDisplay();
            return "opening";
        }
        if (command.StartsWith("+", StringComparison.Ordinal)) return "invalid";
        return Handle(command);
    }

    // Data frames get one acknowledgement per batch. Only completed, hash-matched files are published.
    private string? Handle(string frame)
    {
        bool data = frame.StartsWith("+", StringComparison.Ordinal);
        try
        {
            if (frame.Length > 760) throw new InvalidDataException();
            if (data)
            {
                if (output == null) return null;
                var bytes = Convert.FromBase64String(frame.Substring(1));
                if (bytes.Length == 0 || bytes.Length > ToolWire.Chunk || output.Length + bytes.Length > expected)
                    throw new InvalidDataException();
                output.Write(bytes, 0, bytes.Length);
                lastData = DateTime.UtcNow;
                return null;
            }
            if (frame == "abort") { Cancel(); return "cancelled"; }
            if (frame.StartsWith("pair|", StringComparison.Ordinal) && pair != null)
            {
                if (output != null) return "busy";
                string pin = frame.Substring(5);
                return ShareTrust.Valid(pin) ? pair(pin) : "invalid";
            }
            if (frame is "graphics32" or "graphics64")
            {
                if (output != null) return "busy";
                return graphics?.Invoke(frame == "graphics32" ? 32 : 64) ?? "unavailable";
            }
            if (frame == "sync") return output == null || failed ? "failed" : output.Length.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (frame == "finish")
            {
                if (output == null || failed || output.Length != expected) { Cancel(); return "failed"; }
                output.Position = 0;
                if (Hash(output) != digest) { Cancel(); return "changed"; }
                output.Dispose();
                output = null;
                CheckFolder();
                File.Move(partial!, target); // Never replace an existing file.
                partial = null;
                show("Verified " + target);
                return "ready";
            }
            var parts = frame.Split('|');
            if (parts.Length != 4 || !ToolWire.ValidTool(parts[1], parts[2]) ||
                parts[0] is not ("status" or "copy" or "run" or "delete")) return "invalid";
            if (output != null) return "busy";
            string action = parts[0], name = parts[1], hash = parts[2];
            string path = Path.Combine(folder, name + ".exe");
            if (action == "copy") Directory.CreateDirectory(folder);
            if (!Directory.Exists(folder)) return "missing";
            CheckFolder();
            if (File.Exists(path))
            {
                if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) return "changed";
                using (var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    if (file.Length > ToolWire.MaxFile || Hash(file) != hash) return "changed";
                    if (action == "run") return run(path, hash) ? "started" : "cancelled";
                    if (action != "delete") return "ready";
                }
                File.Delete(path);
                show("Removed " + path);
                return "missing";
            }
            if (action != "copy") return "missing";
            if (!int.TryParse(parts[3], out expected) || expected < 1 || expected > ToolWire.MaxFile) return "invalid";
            target = path;
            digest = hash;
            failed = false;
            lastData = DateTime.UtcNow;
            string temp = Path.Combine(folder, ".myrdp-" + Guid.NewGuid().ToString("N") + ".part");
            output = new FileStream(temp, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
            partial = temp;
            show("Receiving " + target);
            return "send";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or InvalidDataException or System.ComponentModel.Win32Exception)
        {
            failed = true;
            Cancel();
            show("Operation failed. Check file permissions and close any running copy before deleting.");
            return data ? null : "failed";
        }
    }
}
