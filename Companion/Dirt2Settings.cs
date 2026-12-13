using System;
using System.IO;
using System.Linq;
using System.Xml;
using System.Xml.Linq;

namespace MyRDP;

// Restore only, for users who tried the 0.2.11 graphics experiment.
internal sealed class Dirt2Settings
{
    private const string RelativePath = @"My Games\DiRT2\hardwaresettings\hardware_settings_config.xml";
    public static bool HasBackup(string documents) =>
        !string.IsNullOrEmpty(documents) && File.Exists(Path.Combine(documents, RelativePath + ".myrdp.bak"));
    private string FileName { get; }
    private string Backup => FileName + ".myrdp.bak";
    private readonly Config current;
    private readonly Config original;

    public Dirt2Settings(string documents)
    {
        if (string.IsNullOrEmpty(documents) || !Path.IsPathRooted(documents))
            throw new DirectoryNotFoundException("Windows could not locate your Documents folder.");
        FileName = Path.Combine(documents, RelativePath);
        current = new Config(FileName);
        original = new Config(Backup);
    }

    public void Restore()
    {
        var next = new Config(FileName);
        if (!current.Bytes.SequenceEqual(next.Bytes) || !original.Bytes.SequenceEqual(new Config(Backup).Bytes))
            throw new IOException("The settings changed. Close the game and retry.");
        next.Fullscreen.Value = original.Fullscreen.Value;
        next.Dx9.Value = original.Dx9.Value;

        string temp = FileName + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                // Recover the exact file when possible. Keep any unrelated edits the game made.
                if (XNode.DeepEquals(next.Xml, original.Xml))
                    stream.Write(original.Bytes, 0, original.Bytes.Length);
                else next.Xml.Save(stream, SaveOptions.DisableFormatting);
            }
            File.Replace(temp, FileName, null);
            File.Delete(Backup);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    private sealed class Config
    {
        public readonly byte[] Bytes;
        public readonly XDocument Xml;
        public readonly XAttribute Fullscreen, Dx9;

        public Config(string path)
        {
            const int limit = 512 * 1024;
            var file = new FileInfo(path);
            if (!file.Exists) throw new FileNotFoundException("No DiRT 2 settings for this user. Start the game once at the PC, then close it.");
            if (file.Length > limit || (file.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("This settings file is too large or is a link.");
            Bytes = File.ReadAllBytes(path);
            using var reader = XmlReader.Create(new MemoryStream(Bytes), new XmlReaderSettings {
                DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = limit
            });
            Xml = XDocument.Load(reader, LoadOptions.PreserveWhitespace);
            var graphics = Xml.Element("hardware_settings_config")?.Elements("graphics_card").SingleOrDefault();
            XAttribute Flag(string section, string name)
            {
                var flag = graphics?.Elements(section).SingleOrDefault()?.Attribute(name);
                if (flag == null || flag.Value is not ("true" or "false"))
                    throw new InvalidDataException("Unrecognized DiRT 2 graphics settings. No changes made.");
                return flag;
            }
            Fullscreen = Flag("resolution", "fullscreen");
            Dx9 = Flag("directx", "forcedx9");
        }
    }
}
