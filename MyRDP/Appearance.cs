using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;
using Windows.UI.ViewManagement;

namespace MyRDP;

public sealed partial class MainWindow
{
    // One workspace per process. Text in the remote desktop and terminal keeps its own scale.
    private static int textDelta;
    private readonly SolidColorBrush AccentInk = new();
    private readonly SolidColorBrush accentFill = new();
    private readonly SolidColorBrush accentLabel = new();
    private readonly UISettings uiSettings = new();

    private void AccentButton(Button button)
    {
        button.Style = (Style)Application.Current.Resources["AccentButtonStyle"];
        if (System.Windows.Forms.SystemInformation.HighContrast) return;
        button.Background = accentFill;
        button.Foreground = accentLabel;
    }

    private void HighlightConnection(bool secondaryConsole)
    {
        var plain = secondaryConsole ? ConnectButton : LanButton;
        plain.ClearValue(FrameworkElement.StyleProperty);
        plain.ClearValue(Control.BackgroundProperty);
        plain.ClearValue(Control.ForegroundProperty);
        AccentButton(secondaryConsole ? LanButton : ConnectButton);
    }

    private void UpdateChrome()
    {
        bool highContrast = System.Windows.Forms.SystemInformation.HighContrast;
        bool dark = Root.ActualTheme == ElementTheme.Dark;
        var title = AppWindow.TitleBar;
        var background = dark ? Color.FromArgb(255, 32, 32, 32) : Color.FromArgb(255, 243, 243, 243);
        title.BackgroundColor = title.ButtonBackgroundColor = highContrast ? null : background;
        title.ForegroundColor = title.ButtonForegroundColor = highContrast ? null : dark ? Colors.White : Colors.Black;
        if (highContrast)
        {
            AccentInk.Color = uiSettings.GetColorValue(UIColorType.Foreground);
            return;
        }
        var color = uiSettings.GetColorValue(dark ? UIColorType.AccentLight2 : UIColorType.AccentDark1);
        if (preferences.Appearance.Accent is { Length: 7 } hex)
            color = Color.FromArgb(255, Convert.ToByte(hex[1..3], 16), Convert.ToByte(hex[3..5], 16), Convert.ToByte(hex[5..7], 16));
        static double Linear(byte value) => value <= 10 ? value / 3294.6 : Math.Pow((value / 255d + .055) / 1.055, 2.4);
        double luminance = .2126 * Linear(color.R) + .7152 * Linear(color.G) + .0722 * Linear(color.B);
        accentFill.Color = color;
        accentLabel.Color = luminance > .179 ? Colors.Black : Colors.White;
        AccentInk.Color = dark && luminance < .22 ? Colors.White : !dark && luminance > .4 ? Colors.Black : color;
        Brand.Background = accentFill;
        BrandIcon.Foreground = accentLabel;
        DetailIcon.Foreground = AccentInk;
        foreach (var button in new[] { AddButton, HandOff }) AccentButton(button);
        HighlightConnection(LanButton.Visibility == Visibility.Visible && !consolePrimary && Selected is { } s && PairedConsole(s) != null);
    }

    private void ApplyAppearance(Appearance appearance)
    {
        preferences.Appearance = appearance;
        Root.RequestedTheme = appearance.Theme switch {
            "Light" => ElementTheme.Light, "Dark" => ElementTheme.Dark, _ => ElementTheme.Default };
        if (currentDialog != null) currentDialog.RequestedTheme = Root.RequestedTheme;
        textDelta = appearance.TextStep * 2;
        Tabs.FontSize = Folders.FontSize = Rows.FontSize = Search.FontSize = DetailText.FontSize = 14 + textDelta;
        Heading.FontSize = DetailName.FontSize = 20 + textDelta;
        DetailStack.Spacing = appearance.Compact ? 5 : 12;
        foreach (var button in DetailStack.Children.OfType<Button>())
        {
            button.FontSize = 14 + textDelta;
            button.Padding = new Thickness(10, appearance.Compact ? 2 : 5, 10, appearance.Compact ? 2 : 6);
        }
        foreach (var live in sessions.Values)
        {
            live.Indicator.FontSize = 13 + textDelta;
            live.RefreshToolbar?.Invoke();
        }
        UpdateChrome();
        if (Rows.Items.Count > 0) RefreshRows();
    }

    private async void OpenSettings(object sender, RoutedEventArgs args) => await Guard(ShowSettings);

    private async Task ShowSettings()
    {
        if (dialogOpen) return;
        var original = preferences.Appearance;
        var selected = original;
        var themes = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var buttons = new Dictionary<string,Button>();
        var swatches = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7 };
        var custom = new TextBox { PlaceholderText = "#RRGGBB", Text = original.Accent, MaxLength = 7, Width = 104 };
        AutomationProperties.SetName(custom, "Custom accent in hexadecimal");
        var windows = new Button { Content = "Windows" };
        var sizes = new ComboBox { Header = "Text size", ItemsSource = new[] { "Small", "Default", "Large" },
            SelectedIndex = original.TextStep + 1, HorizontalAlignment = HorizontalAlignment.Stretch };
        var density = new ComboBox { Header = "Density", ItemsSource = new[] { "Comfortable", "Compact" },
            SelectedIndex = original.Compact ? 1 : 0, HorizontalAlignment = HorizontalAlignment.Stretch };
        var options = new Grid { ColumnSpacing = 12, Children = { density, sizes } };
        options.ColumnDefinitions.Add(new());
        options.ColumnDefinitions.Add(new());
        Grid.SetColumn(sizes, 1);
        void Preview()
        {
            ApplyAppearance(selected);
            foreach (var (name, button) in buttons)
            {
                bool active = name == selected.Theme;
                button.BorderThickness = new Thickness(active ? 2 : 1);
                if (active) button.BorderBrush = AccentInk;
                else button.ClearValue(Control.BorderBrushProperty);
                AutomationProperties.SetName(button, name + (active ? " theme, selected" : " theme"));
            }
            windows.IsEnabled = custom.Text.Length != 0;
        }
        foreach (var (name, glyph) in new[] { ("System", "\uE7F4"), ("Light", "\uE706"), ("Dark", "\uE708") })
        {
            var button = new Button { Width = 120, Height = 68, Content = new StackPanel { Spacing = 5, Children = {
                new FontIcon { Glyph = glyph, FontSize = 20 }, Label(name) } } };
            button.Click += (_, _) => { selected = selected with { Theme = name }; Preview(); };
            themes.Children.Add(button);
            buttons.Add(name, button);
        }
        swatches.Children.Add(windows);
        windows.Click += (_, _) => custom.Text = "";
        foreach (var (name, hex) in new[] { ("Blue", "#3785E8"), ("Teal", "#16B7A0"), ("Purple", "#AD84EE"), ("Orange", "#F79B43") })
        {
            var chip = new Button { Padding = new Thickness(0), Width = 32, Height = 32,
                Content = new Microsoft.UI.Xaml.Shapes.Ellipse { Width = 19, Height = 19,
                    Fill = new SolidColorBrush(Color.FromArgb(255, Convert.ToByte(hex[1..3],16),
                        Convert.ToByte(hex[3..5],16), Convert.ToByte(hex[5..7],16))) } };
            AutomationProperties.SetName(chip, name + " accent");
            ToolTipService.SetToolTip(chip, name);
            chip.Click += (_, _) => custom.Text = hex;
            swatches.Children.Add(chip);
        }
        swatches.Children.Add(custom);
        custom.TextChanged += (_, _) =>
        {
            windows.IsEnabled = custom.Text.Length != 0;
            if (custom.Text.Length != 0 && !Appearance.ValidAccent(custom.Text)) return;
            selected = selected with { Accent = custom.Text.ToUpperInvariant() };
            Preview();
        };
        sizes.SelectionChanged += (_, _) => { selected = selected with { TextStep = sizes.SelectedIndex - 1 }; Preview(); };
        density.SelectionChanged += (_, _) => { selected = selected with { Compact = density.SelectedIndex == 1 }; Preview(); };
        var title = Label("Appearance", 18);
        title.FontWeight = FontWeights.SemiBold;
        using var updates = CancellationTokenSource.CreateLinkedTokenSource(updateLifetime.Token);
        var automatic = new CheckBox { Content = "Check GitHub when MyRDP opens", IsChecked = preferences.CheckForUpdates };
        var stack = new StackPanel { Spacing = 12, Children = {
            title, themes, Label("Accent color"), swatches, options,
            Label("System follows Windows. Remote desktops keep their own appearance.", 13),
            UpdatePanel(automatic, updates.Token)
        } };
        Preview();
        try
        {
            if (await Ask("Settings", stack, "Save", validate: () => custom.Text == "" || Appearance.ValidAccent(custom.Text)
                    ? null : "Enter a color like #3785E8 or select Windows.") == ContentDialogResult.Primary)
            {
                original = selected;
                preferences.CheckForUpdates = automatic.IsChecked == true;
                SavePreferences();
            }
        }
        finally
        {
            updates.Cancel();
            if (original != selected) ApplyAppearance(original);
        }
    }
}
