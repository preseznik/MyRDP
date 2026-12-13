using MyRDP;
using System.Xml;
using System.Xml.Linq;

internal static class Dirt2Tests
{
    public static string WriteFixture(string documents)
    {
        string folder = Directory.CreateDirectory(Path.Combine(documents, @"My Games\DiRT2\hardwaresettings")).FullName;
        string path = Path.Combine(folder, "hardware_settings_config.xml");
        File.WriteAllText(path, """
            <?xml version="1.0" encoding="UTF-8" ?>
            <hardware_settings_config version="51">
                <!-- preserve me -->
                <graphics_card>
                    <directx forcedx9="false" />
                    <resolution width="1920" height="1080" fullscreen="true" vsync="1">
                        <refreshRate rate="60" />
                    </resolution>
                </graphics_card>
                <audio_card volume="7" />
            </hardware_settings_config>
            """);
        return path;
    }

    public static void Check(string documents, Action<bool, string> check)
    {
        void Reject<T>(Action attempt, string name) where T : Exception
        {
            try { attempt(); }
            catch (T) { check(true, name); return; }
            throw new Exception(name);
        }
        check(!Dirt2Settings.HasBackup(documents), "No game option for a PC without an old backup");
        string file = WriteFixture(documents);
        string backup = file + ".myrdp.bak";
        var baseline = File.ReadAllBytes(file);
        void LegacyTrial()
        {
            File.Copy(file, backup);
            File.WriteAllText(file, File.ReadAllText(file).Replace("fullscreen=\"true\"", "fullscreen=\"false\"")
                .Replace("forcedx9=\"false\"", "forcedx9=\"true\""));
        }
        LegacyTrial();
        check(Dirt2Settings.HasBackup(documents), "Recognize the 0.2.11 backup");
        new Dirt2Settings(documents).Restore();
        check(File.ReadAllBytes(file).SequenceEqual(baseline) && !File.Exists(backup), "Undo recovers original bytes");
        LegacyTrial();
        var stale = new Dirt2Settings(documents);
        File.WriteAllText(file, File.ReadAllText(file).Replace("volume=\"7\"", "volume=\"4\""));
        Reject<IOException>(() => stale.Restore(), "Detect settings changes during confirmation");
        new Dirt2Settings(documents).Restore();
        string result = File.ReadAllText(file);
        check(result.Contains("volume=\"4\"") && result.Contains("fullscreen=\"true\"") && result.Contains("forcedx9=\"false\""),
            "Restore keeps other settings changed by the game");
        File.WriteAllText(backup, "<!DOCTYPE x><x/>");
        Reject<XmlException>(() => new Dirt2Settings(documents), "Disallow external definitions");
        check(File.ReadAllText(file) == result, "Invalid legacy backup leaves the original intact");
    }
}
