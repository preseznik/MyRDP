using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace MyRDP;

public sealed partial class MainWindow
{
    private static readonly string[] DisplayChoices = [
        "Resize remote desktop with window", "Fit existing desktop to window", "Actual pixels (1:1)",
        "Fixed · 1280 × 720", "Fixed · 1920 × 1080", "Fixed · 2560 × 1440"
    ];

    private sealed class StreamPicker
    {
        private readonly ComboBox presets = new() {
            Header = "Stream preset", HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemsSource = new[] { "Desktop · JPEG · 30 fps", "Balanced · H.264 · 30 fps",
                "Gaming · H.264 · 60 fps", "Custom" }
        };
        private readonly CheckBox hardware = new() { Content = "Hardware H.264" };
        private readonly CheckBox fast = new() { Content = "Target 60 fps" };
        private readonly CheckBox sound = new() { Content = "Play system sound" };
        private readonly CheckBox pad = new() { Content = "Gamepad to keyboard" };

        public StreamPicker(StackPanel panel, ConnectionDefaults value, SharedSurface? session = null)
        {
            presets.IsEnabled = hardware.IsEnabled = fast.IsEnabled = session?.Legacy != true;
            sound.IsEnabled = session == null || session.AtConsole && !session.Legacy;
            pad.IsEnabled = session?.CanControl != false;
            hardware.IsChecked = hardware.IsEnabled && value.Hardware;
            fast.IsChecked = fast.IsEnabled && value.Fast;
            sound.IsChecked = value.Sound;
            pad.IsChecked = pad.IsEnabled && value.Gamepad;
            presets.SelectedIndex = (int)Read(value).Preset;
            presets.SelectionChanged += (_, _) =>
            {
                var choice = Read(value).Select((StreamPreset)presets.SelectedIndex);
                hardware.IsChecked = choice.Hardware;
                fast.IsChecked = choice.Fast;
            };
            hardware.Click += (_, _) => presets.SelectedIndex = (int)Read(value).Preset;
            fast.Click += (_, _) => presets.SelectedIndex = (int)Read(value).Preset;
            panel.Children.Add(presets);
            panel.Children.Add(hardware);
            panel.Children.Add(fast);
            panel.Children.Add(Label("If H.264 fails, this session returns to JPEG at 30 fps. Saved settings stay unchanged.", 13));
            panel.Children.Add(sound);
            panel.Children.Add(Label("Requires the physical console and sound sharing in Companion.", 13));
            panel.Children.Add(pad);
            panel.Children.Add(Label(pad.IsEnabled
                ? "With remote input active, the stick and D-pad send arrows, RT/LT accelerate and brake, A confirms, B goes back and X sends Space."
                : "Controller input requires a control pairing.", 13));
        }

        public ConnectionDefaults Read(ConnectionDefaults value) => value with {
            Hardware = hardware.IsChecked == true, Fast = fast.IsChecked == true,
            Sound = sound.IsEnabled ? sound.IsChecked == true : value.Sound,
            Gamepad = pad.IsEnabled ? pad.IsChecked == true : value.Gamepad
        };
    }

    private void SaveDefaults(Server profile, ConnectionDefaults value)
    {
        if (!library.Servers.Any(s => s.Identity == profile.Identity)) return;
        preferences.Remember(profile, value);
        SavePreferences();
        if (Selected?.Id == profile.Id) DisplaySelection();
    }

    private bool LanFirst(Server profile) => profile is { Protocol: Protocol.RDP, Gateway.Length: 0 } &&
        preferences.For(profile).PreferLan && File.Exists(LanPeer.FileName(App.Folder, profile));
}
