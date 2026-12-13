using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;

namespace MyRDP;

public sealed partial class MainWindow
{
    private readonly DispatcherTimer previewsTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly Dictionary<Live, (Image Image, TextBlock Title, TextBlock Caption, Button Tile)> previews = [];
    private bool capturing;
    private int previewGeneration;

    private void TogglePreviews(object sender, RoutedEventArgs args) => UpdatePreviews();

    private void ClearPreviews()
    {
        previewGeneration++;
        previewsTimer.Stop();
        Previews.IsChecked = false;
        PreviewStrip.Visibility = Visibility.Collapsed;
        PreviewItems.Children.Clear();
        previews.Clear();
    }

    private void UpdatePreviews()
    {
        if (Previews == null) return;
        Previews.Visibility = VisibilityFor(sessions.Count > 0);
        if (sessions.Count == 0 || Previews.IsChecked != true) { ClearPreviews(); return; }
        PreviewStrip.Visibility = Visibility.Visible;
        foreach (var old in previews.Keys.Where(l => !sessions.ContainsKey(l.Tab)).ToList())
        {
            PreviewItems.Children.Remove(previews[old].Tile);
            previews.Remove(old);
        }
        foreach (var live in sessions.Values)
        {
            if (!previews.TryGetValue(live, out var item))
            {
                var image = new Image { Width = 172, Height = 91, Stretch = Stretch.Uniform };
                var caption = Label("", 12);
                var title = Label(live.Server.Name, 13);
                title.TextTrimming = caption.TextTrimming = TextTrimming.CharacterEllipsis;
                title.TextWrapping = caption.TextWrapping = TextWrapping.NoWrap;
                var tile = new Button { Padding = new Thickness(6), Content = new StackPanel { Width = 172, Spacing = 2,
                    Children = { image, title, caption } } };
                ToolTipService.SetToolTip(tile, Account(live.Server));
                tile.Click += (_, _) => { if (sessions.ContainsKey(live.Tab)) Tabs.SelectedItem = live.Tab; };
                PreviewItems.Children.Add(tile);
                previews[live] = item = (image, title, caption, tile);
            }
            if (ActiveSession == live) item.Tile.Style = (Style)Application.Current.Resources["AccentButtonStyle"];
            else item.Tile.ClearValue(FrameworkElement.StyleProperty);
            item.Title.Text = sessions.Values.Any(other => other != live && other.Server.Name == live.Server.Name)
                ? live.Server.Address : live.Server.Name;
            if (live.State.Phase != Phase.Connected)
            {
                item.Image.Source = null;
                item.Caption.Text = live.State.Phase.ToString();
            }
            else if (item.Image.Source == null) item.Caption.Text = "Waiting for picture…";
        }
        if (!previewsTimer.IsEnabled) previewsTimer.Start();
        _ = RefreshAfterLayout(previewGeneration);
    }

    private async Task RefreshAfterLayout(int epoch)
    {
        await Task.Delay(150);
        if (epoch == previewGeneration) await RefreshPreviews();
    }

    private async Task RefreshPreviews()
    {
        if (capturing || dialogOpen || previews.Count == 0 || !Visible) return;
        capturing = true;
        int epoch = previewGeneration;
        try
        {
            foreach (var (live, item) in previews.ToArray())
            {
                bool Valid() => epoch == previewGeneration && !dialogOpen && live.State.Phase == Phase.Connected &&
                    !live.Stop.IsCancellationRequested && previews.ContainsKey(live);
                if (!Valid()) continue;
                try
                {
                    if (live.Surface is SharedSurface { Preview: { } preview })
                    {
                        item.Image.Source = preview;
                        item.Caption.Text = $"Companion · {DateTime.Now:HH:mm:ss}";
                        continue;
                    }
                    var bytes = live.Surface switch {
                        RdpSurface rdp => rdp.Snapshot(320)?.Bytes,
                        SshSurface ssh => await ssh.Snapshot(),
                        _ => null
                    };
                    if (bytes == null || !Valid()) continue;
                    using var stream = new MemoryStream(bytes).AsRandomAccessStream();
                    var source = new BitmapImage { DecodePixelWidth = 320 };
                    await source.SetSourceAsync(stream);
                    if (!Valid()) continue;
                    item.Image.Source = source;
                    item.Caption.Text = $"{live.Server.Protocol} · {DateTime.Now:HH:mm:ss}";
                }
                catch (Exception) { /* A hidden surface may not have a new frame. Keep the timestamp. */ }
                finally
                {
                    if (Valid() && item.Image.Source == null) item.Caption.Text = "Preview unavailable";
                }
                await Task.Yield();
            }
        }
        finally { capturing = false; }
    }
}
