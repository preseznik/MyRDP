using Microsoft.UI.Xaml;
using System.Windows.Forms;

namespace MyRDP;

public partial class App : Microsoft.UI.Xaml.Application
{
    private MainWindow? window;
    private Mutex? mutex;
#if SMOKE_TESTS
    internal static readonly bool Smoke = Environment.GetCommandLineArgs().Contains("--smoke");
    internal static readonly bool BackgroundSmoke = Smoke && !Environment.GetCommandLineArgs().Contains("--check-focus");
#else
    internal static bool Smoke => false;
    internal static bool BackgroundSmoke => false;
#endif
    internal static readonly string Folder = Smoke
        ? Path.Combine(Environment.CurrentDirectory, "artifacts", "smoke", Guid.NewGuid().ToString("N"))
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MyRDP");

    public App() => InitializeComponent();

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        if (!Smoke && Environment.GetCommandLineArgs().Contains("--smoke"))
        {
            Environment.ExitCode = 2;
            Exit();
            return;
        }
        if (Environment.GetCommandLineArgs() is [_, "--mcp"])
        {
            try
            {
                Task.Run(async () =>
                {
                    using var input = new StreamReader(Console.OpenStandardInput(), System.Text.Encoding.UTF8);
                    using var output = new StreamWriter(Console.OpenStandardOutput(), new System.Text.UTF8Encoding(false));
                    await AgentStdio.Run(input, output, Environment.GetEnvironmentVariable("MYRDP_AGENT_KEY"));
                }).GetAwaiter().GetResult();
            }
            catch (IOException) { /* Stdio client disconnected. */ }
            Exit();
            return;
        }
        try
        {
            Directory.CreateDirectory(Folder);
            mutex = new Mutex(true, @"Local\MyRDP-" + (Smoke ? Guid.NewGuid().ToString() : Environment.UserName), out bool first);
            if (!first) { MessageBox.Show("MyRDP is already open.", "MyRDP"); Exit(); return; }
            Environment.SetEnvironmentVariable("WEBVIEW2_USER_DATA_FOLDER", Path.Combine(Folder, "TerminalCache"));
            window = new MainWindow();
            if (BackgroundSmoke)
            {
                // Render the test UI outside the virtual screen without interrupting the user's desktop.
                try { window.AppWindow.IsShownInSwitchers = false; }
                catch (NotImplementedException) { /* No task switcher on the isolated test desktop. */ }
                var screen = SystemInformation.VirtualScreen;
                window.AppWindow.Move(new(screen.Left - window.AppWindow.Size.Width - 256, screen.Top));
                window.AppWindow.Show(false);
            }
            else window.Activate();
        }
        catch (Exception ex)
        {
            if (Smoke) File.WriteAllText("artifacts/smoke-failure.log", ex.ToString());
            else MessageBox.Show("Could not start MyRDP. Check the profile data in " + Folder + ". No profiles were overwritten.", "MyRDP");
            Environment.ExitCode = 1;
            Exit();
        }
    }
}
