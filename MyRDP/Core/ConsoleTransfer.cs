using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using System.Text;
using System.Text.RegularExpressions;

namespace MyRDP;

internal enum TransferOp { Copy = 1, Paste, GetClipboard, SetClipboard, ReceiveFiles, SendFiles }

// No paths, shell objects or serialized clipboard formats cross the connection.
// A reply is either one status byte or a bounded Unicode text / file payload.
internal static class ConsoleTransfer
{
    internal const int MaxFiles = 32, MaxBytes = 16 * 1024 * 1024, MaxPacket = MaxBytes + 32768;
    internal const byte Done = 0, Text = 1, Files = 2, Failed = 3, Unchanged = 4;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    internal static bool ValidRequest(TransferOp op, int size) => op switch
    {
        TransferOp.Copy or TransferOp.GetClipboard or TransferOp.ReceiveFiles => size == 0,
        TransferOp.Paste or TransferOp.SetClipboard or TransferOp.SendFiles => size > 1 && size <= MaxPacket,
        _ => false
    };

    internal static byte[] EncodeText(string text)
    {
        if (text.Length == 0 || text.Length > MaxBytes || text.IndexOf('\0') >= 0)
            throw new InvalidDataException();
        int n = Utf8.GetByteCount(text);
        if (n > MaxBytes) throw new InvalidDataException();
        var result = new byte[1 + n];
        result[0] = Text;
        Utf8.GetBytes(text, 0, text.Length, result, 1);
        return result;
    }

    internal static string DecodeText(byte[] data)
    {
        if (data.Length < 2 || data.Length > MaxBytes + 1 || data[0] != Text || Array.IndexOf(data, (byte)0, 1) >= 0)
            throw new InvalidDataException();
        return Utf8.GetString(data, 1, data.Length - 1);
    }

    private static void CheckName(string name, HashSet<string> names)
    {
        if (name.Length is 0 or > 200 || name.TrimEnd(' ', '.') != name ||
            name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || !names.Add(name) ||
            Regex.IsMatch(name.Split('.')[0].TrimEnd(), @"\A(CON|PRN|AUX|NUL|CONIN\$|CONOUT\$|COM[0-9¹²³]|LPT[0-9¹²³])\z",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            throw new InvalidDataException();
    }

    // Reject UNC, devices, mapped drives and links, including parent junctions.
    private static void CheckLocal(string path)
    {
        if (path.Length < 3 || path[1] != ':' || path[2] != '\\' || path.IndexOf(':', 2) >= 0 ||
            new DriveInfo(path.Substring(0, 3)).DriveType is not (DriveType.Fixed or DriveType.Removable) ||
            Path.GetFullPath(path) != path) throw new InvalidDataException();
        var parents = new Stack<string>();
        for (string? p = path; p != null; p = Path.GetDirectoryName(p)) parents.Push(p);
        foreach (var p in parents)
            if ((File.GetAttributes(p) & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException();
    }

    internal static byte[] Pack(string[] paths)
    {
        if (paths.Length is < 1 or > MaxFiles) throw new InvalidDataException();
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer, Utf8);
        writer.Write(Files);
        writer.Write((byte)paths.Length);
        int remaining = MaxBytes;
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string path in paths)
        {
            string name = Path.GetFileName(path);
            CheckName(name, names);
            CheckLocal(path);
            if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.Device)) != 0)
                throw new InvalidDataException();
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (file.Length > remaining) throw new InvalidDataException();
            int size = (int)file.Length;
            remaining -= size;
            byte[] label = Utf8.GetBytes(name);
            writer.Write((ushort)label.Length);
            writer.Write(label);
            writer.Write(size);
            long start = buffer.Position;
            file.CopyTo(buffer);
            if (buffer.Position - start != size) throw new InvalidDataException();
        }
        return buffer.ToArray();
    }

    internal static string[] Save(byte[] data, string downloads)
    {
        if (data.Length < 2 || data.Length > MaxPacket || data[0] != Files || data[1] is < 1 or > MaxFiles)
            throw new InvalidDataException();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var entries = new List<(string Name, int Offset, int Size)>();
        using var buffer = new MemoryStream(data);
        using var reader = new BinaryReader(buffer);
        buffer.Position = 2;
        int remaining = MaxBytes;
        for (int i = 0; i < data[1]; ++i)
        {
            int length = reader.ReadUInt16();
            if (length > 800 || length > buffer.Length - buffer.Position) throw new InvalidDataException();
            string name = Utf8.GetString(reader.ReadBytes(length));
            CheckName(name, names);
            int size = reader.ReadInt32();
            if (size < 0 || size > remaining || size > buffer.Length - buffer.Position) throw new InvalidDataException();
            remaining -= size;
            entries.Add((name, (int)buffer.Position, size));
            buffer.Position += size;
        }
        if (buffer.Position != buffer.Length) throw new InvalidDataException();

        CheckLocal(downloads);
        string root = Directory.CreateDirectory(Path.Combine(downloads, "MyRDP")).FullName;
        CheckLocal(root);
        string folder = Directory.CreateDirectory(Path.Combine(root, Guid.NewGuid().ToString("N"))).FullName;
        CheckLocal(folder);
        var paths = new List<string>();
        try
        {
            foreach (var item in entries)
            {
                string path = Path.Combine(folder, item.Name);
                using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    paths.Add(path);
                    MarkDownload(path);
                    file.Write(data, item.Offset, item.Size);
                }
            }
            return paths.ToArray();
        }
        catch
        {
            foreach (var path in paths) File.Delete(path);
            Directory.Delete(folder);
            throw;
        }
    }

    // Framework's legacy path parser rejects alternate streams. Mark the new
    // file before writing peer data and fail closed on unsupported volumes.
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security,
        uint disposition, uint attributes, IntPtr template);

    private static void MarkDownload(string path)
    {
        using var handle = CreateFileW(path + ":Zone.Identifier", 0x40000000, 0, IntPtr.Zero, 2, 0x80, IntPtr.Zero);
        if (handle.IsInvalid) throw new IOException("Unable to mark the download.");
        using var stream = new FileStream(handle, FileAccess.Write);
        byte[] zone = Encoding.ASCII.GetBytes("[ZoneTransfer]\r\nZoneId=3\r\n");
        stream.Write(zone, 0, zone.Length);
    }
}
