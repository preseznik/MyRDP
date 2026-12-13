using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System.Diagnostics;
using System.Net.Http;

namespace MyRDP;

public sealed partial class MainWindow
{
    private readonly CancellationTokenSource updateLifetime = new();
    private readonly AppUpdates updater = new(new HttpClient(new HttpClientHandler
    {
        AllowAutoRedirect = false, UseCookies = false
    }) { MaxResponseContentBufferSize = 1024 * 1024, Timeout = TimeSpan.FromSeconds(20) });
    private AppUpdates.Release? available;

    private void OfferUpdate(AppUpdates.Release? release)
    {
        available = release;
        UpdateNotice.Content = release == null ? "" : $"MyRDP {release.Version} available";
        UpdateNotice.Visibility = VisibilityFor(release != null);
    }

    private async Task CheckOnStartup()
    {
        try
        {
            var release = await updater.Check(updateLifetime.Token);
            if (!updateLifetime.IsCancellationRequested && preferences.CheckForUpdates && release != null)
                OfferUpdate(release);
        }
        catch (Exception) { /* A background check must never interrupt a connection. */ }
    }

    private StackPanel UpdatePanel(CheckBox automatic, CancellationToken closed)
    {
        var title = Label($"MyRDP {AppUpdates.Installed}", 17);
        title.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
        var check = new Button { Content = "Check for updates" };
        var install = new Button { Content = "Download and install" };
        AccentButton(install);
        var status = Label("", 13);
        var progress = new ProgressBar { Visibility = Visibility.Collapsed };
        var heading = new Grid { ColumnSpacing = 18, Children = { title, check } };
        heading.ColumnDefinitions.Add(new());
        heading.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        Grid.SetColumn(check, 1);

        void Refresh()
        {
            status.Text = available == null ? "" : sessions.Count != 0
                ? $"Version {available.Version} is available. Close your session tabs before installing."
                : $"Version {available.Version} is available ({available.Size / 1048576d:0.#} MB). MyRDP will close when setup opens.";
            status.Visibility = VisibilityFor(available != null);
            install.Visibility = VisibilityFor(available != null && sessions.Count == 0);
        }
        Refresh();
        async Task Run(bool download)
        {
            if (closed.IsCancellationRequested || currentDialog is not { } dialog || App.Smoke) return;
            check.IsEnabled = install.IsEnabled = dialog.IsPrimaryButtonEnabled = false;
            progress.Visibility = status.Visibility = Visibility.Visible;
            progress.Value = 0;
            progress.IsIndeterminate = !download;
            string? path = null;
            try
            {
                if (!download)
                {
                    status.Text = "Checking GitHub…";
                    var latest = await updater.Check(closed);
                    closed.ThrowIfCancellationRequested();
                    OfferUpdate(latest);
                    Refresh();
                    if (latest == null) status.Text = "You have the latest version.";
                    return;
                }
                if (available is not { } release || sessions.Count != 0) { Refresh(); return; }
                status.Text = $"Downloading MyRDP {release.Version}…";
                int generation = lockGeneration;
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(closed);
                timeout.CancelAfter(TimeSpan.FromMinutes(10));
                var percent = new Progress<int>(p => { if (!closed.IsCancellationRequested) progress.Value = p; });
                string folder = Path.Combine(App.Folder, "Updates");
                path = await Task.Run(() => updater.Download(release, folder, percent, timeout.Token), timeout.Token);
                closed.ThrowIfCancellationRequested();
                if (sessions.Count != 0 || generation != lockGeneration || currentDialog != dialog)
                    throw new InvalidOperationException("The session changed. Try the update again.");
                status.Text = "Verifying the installer…";
                updater.Install(release, path, start =>
                {
                    using var setup = Process.Start(start) ?? throw new InvalidOperationException("Could not start the installer.");
                });
                path = null;
                dialog.Hide();
                Close();
            }
            catch (Exception ex) when (!updateLifetime.IsCancellationRequested)
            {
                if (closed.IsCancellationRequested) return;
                status.Text = ex switch
                {
                    InvalidDataException or InvalidOperationException => ex.Message,
                    OperationCanceledException => "The request timed out. Try again.",
                    System.ComponentModel.Win32Exception { NativeErrorCode: 1223 } => "Installation cancelled.",
                    _ => download ? "Could not download or open the installer. Check your connection and free space."
                        : "Could not check GitHub. Try again later."
                };
            }
            catch (Exception) when (updateLifetime.IsCancellationRequested) { }
            finally
            {
                if (path != null)
                {
                    try { File.Delete(path); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                }
                if (!closed.IsCancellationRequested)
                {
                    progress.Visibility = Visibility.Collapsed;
                    status.Visibility = VisibilityFor(status.Text.Length > 0);
                    check.IsEnabled = install.IsEnabled = dialog.IsPrimaryButtonEnabled = true;
                }
            }
        }
        check.Click += async (_, _) => await Run(false);
        install.Click += async (_, _) => await Run(true);
        return new StackPanel { Spacing = 6, Children = { heading, automatic, status, progress, install } };
    }
}
