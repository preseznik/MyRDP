using System;
using System.ComponentModel;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace MyRDP;

// The owner opts in on the host. A viewer cannot install, remove or choose a
// device. Only the exact control pairing that was enabled gets a layout change.
internal sealed class VirtualDisplay : IDisposable
{
    internal enum Driver { Missing, Owned, Existing, QueryFailed }
    internal const string Install = "--install-virtual-display", Remove = "--remove-virtual-display";
    private const string Digest = "9238068C6288E05445381E7BFB111D71E1A554D44F5F9293D5156D181C83C066";
    private const string Preference = "virtual-display.dat";
    private delegate Driver State();
    [UnmanagedFunctionPointer(CallingConvention.Winapi, CharSet = CharSet.Unicode)]
    private delegate int Configure(string? inf);
    private delegate int Begin(Driver driver, out IntPtr change);
    private delegate bool Primary(Driver driver);
    private delegate int End(IntPtr change, bool restore);
    private readonly NativeModule module = new("DesktopCapture.dll");
    private IntPtr change;
    private Driver selected;
    internal bool IsPrimary => module.Export<Primary>("VirtualDisplayPrimary")(selected);

    internal static Driver Installed()
    {
        using var native = new NativeModule("DesktopCapture.dll");
        return native.Export<State>("VirtualDriverState")();
    }

    internal static Driver Selected(string folder, string pin, ShareAccess access)
    {
        string path = Path.Combine(folder, Preference);
        if (access != ShareAccess.Control || !File.Exists(path)) return Driver.Missing;
        string saved = Encoding.ASCII.GetString(ShareTrust.Load(path));
        if (saved == "owned|" + pin) return Driver.Owned;
        if (saved == "existing|" + pin) return Driver.Existing;
        return Driver.Missing;
    }

    internal static void Select(string folder, string pin, Driver driver)
    {
        string path = Path.Combine(folder, Preference);
        if (driver == Driver.Missing) { File.Delete(path); return; }
        if (!ShareTrust.Valid(pin) || driver is not (Driver.Owned or Driver.Existing))
            throw new InvalidOperationException("Pair a viewer for control first.");
        ShareTrust.Save(path, Encoding.ASCII.GetBytes((driver == Driver.Owned ? "owned|" : "existing|") + pin));
    }

    internal int Activate(Driver driver, Func<bool> allowed, CancellationToken token)
    {
        selected = driver;
        var begin = module.Export<Begin>("BeginVirtualDisplay");
        for (int attempt = 0; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            if (!allowed()) return 5;
            int error = begin(driver, out change);
            if (error == 0 || attempt == 5) return error;
            token.WaitHandle.WaitOne(300); // allow display arrival during the console move
        }
    }

    internal int Restore()
    {
        if (change == IntPtr.Zero) return 0;
        var saved = change;
        change = IntPtr.Zero;
        return module.Export<End>("EndVirtualDisplay")(saved, DesktopInput.AtConsole);
    }

    public void Dispose()
    {
        try { Restore(); }
        finally { module.Dispose(); }
    }

    private static readonly string[] Files = { "MttVDD.inf", "MttVDD.cat", "MttVDD.dll" };
    internal static void Extract(Stream zip, string folder)
    {
        if (ToolReceiver.Hash(zip) != Digest) throw new InvalidDataException("Virtual display package checksum failed.");
        zip.Position = 0;
        using var archive = new ZipArchive(zip, ZipArchiveMode.Read, true);
        foreach (string file in Files)
        {
            var entry = archive.GetEntry(file) ?? throw new InvalidDataException("Incomplete virtual display package.");
            using var input = entry.Open();
            using var output = new FileStream(Path.Combine(folder, file), FileMode.CreateNew, FileAccess.Write);
            input.CopyTo(output);
        }
    }

    // One interactive, fixed operation. No paths, hardware IDs or commands
    // are accepted from the caller. Windows handles driver signature policy.
    internal static int Setup(bool install)
    {
        const string title = "MyRDP Companion · Virtual display";
        try
        {
            using var user = WindowsIdentity.GetCurrent();
            if (!new WindowsPrincipal(user).IsInRole(WindowsBuiltInRole.Administrator))
                throw new InvalidOperationException("Administrator permission is required.");
            string question = install
                ? "Install Virtual Display Driver 26.12.3 for all users on this PC?\n\nThis adds a persistent virtual monitor. Windows may rearrange windows or briefly blank the screen. Remove the device before major GPU driver upgrades."
                : "Remove the MyRDP virtual display device for all users on this PC?\n\nWindows may rearrange windows. The signed package stays in the Windows driver store.";
            if (MessageBox.Show(question, title, MessageBoxButtons.YesNo, MessageBoxIcon.Warning,
                MessageBoxDefaultButton.Button2) != DialogResult.Yes) return 2;
            string folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                "MyRDP-Setup-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            try
            {
                if (install)
                {
                    using var zip = typeof(VirtualDisplay).Assembly.GetManifestResourceStream("VirtualDisplay.zip")
                        ?? throw new InvalidDataException("Virtual display package missing.");
                    Extract(zip, folder);
                }
                using var native = new NativeModule("DesktopCapture.dll", folder);
                int error = native.Export<Configure>("ConfigureVirtualDriver")(install ? Path.Combine(folder, Files[0]) : null);
                if (error == 3010) MessageBox.Show("Windows requires a restart to finish this change.", title);
                else if (error != 0) throw new Win32Exception(error, $"Windows 0x{error:X8} · {new Win32Exception(error).Message}");
                return 0;
            }
            finally
            {
                foreach (string file in Files) File.Delete(Path.Combine(folder, file));
                Directory.Delete(folder);
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, title, MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }
    }
}
