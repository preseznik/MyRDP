using MSTSCLib;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;

namespace MyRDP;

// The control redirects whole drives. Give this connection a single, temporary
// drive containing only the installer, never a user's system or download drive.
internal sealed class SetupDrive : IDisposable
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool DefineDosDevice(uint flags, string name, string target);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint QueryDosDevice(string name, [Out] char[] target, int length);

    private const uint RawNoBroadcast = 1 | 8, RemoveExact = 2 | 4;
    private readonly DirectoryInfo folder;
    private readonly string target, file;
    private DirectorySecurity? permissions;
    private FileStream? hold;
    public string Name { get; private set; } = "";

    public SetupDrive()
    {
        string source = CompanionPackage.VerifiedPath();
        folder = Directory.CreateTempSubdirectory("MyRDP-setup-");
        file = Path.Combine(folder.FullName, ToolWire.SetupName);
        target = @"\??\" + folder.FullName;
        try
        {
            File.Copy(source, file);
            hold = File.OpenRead(file);
            CompanionPackage.Verify(hold);
            permissions = folder.GetAccessControl();
            var read = new DirectorySecurity();
            read.SetAccessRuleProtection(true, false);
            using var user = WindowsIdentity.GetCurrent();
            read.AddAccessRule(new FileSystemAccessRule(user.User!, FileSystemRights.ReadAndExecute,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            folder.SetAccessControl(read);
            var buffer = new char[32768];
            for (char letter = 'M'; letter <= 'Z'; letter++)
            {
                string drive = letter + ":";
                if (QueryDosDevice(drive, buffer, buffer.Length) != 0 || Marshal.GetLastWin32Error() != 2) continue;
                if (!DefineDosDevice(RawNoBroadcast, drive, target)) continue;
                Name = drive;
                if (QueryDosDevice(drive, buffer, buffer.Length) == 0 || new string(buffer).Split('\0')[0] != target ||
                    !File.Exists(Path.Combine(drive + "\\", ToolWire.SetupName)))
                    throw new IOException("Windows could not verify the setup drive.");
                return;
            }
            throw new IOException("No free setup drive letter from M to Z.");
        }
        catch { Dispose(); throw; }
    }

    public void SelectOnly(IMsRdpClientNonScriptable5 control)
    {
        control.RedirectDynamicDrives = false;
        var drives = control.DriveCollection;
        drives.RescanDrives(false);
        // mstscax can include the terminating NUL in the length of the drive name BSTR.
        bool Match(IMsRdpDrive drive) => drive.Name.TrimEnd('\0', '\\').Equals(Name, StringComparison.OrdinalIgnoreCase);
        for (uint i = 0; i < drives.DriveCount; i++)
        {
            var drive = drives.get_DriveByIndex(i);
            drive.RedirectionState = Match(drive);
        }
        int selected = 0;
        for (uint i = 0; i < drives.DriveCount; i++)
        {
            var drive = drives.get_DriveByIndex(i);
            if (drive.RedirectionState != Match(drive)) throw new IOException("Drive selection failed.");
            if (drive.RedirectionState) selected++;
        }
        if (selected != 1 || control.RedirectDynamicDrives) throw new IOException("Setup drive unavailable.");
    }

    public void Dispose()
    {
        if (Name != "") DefineDosDevice(RawNoBroadcast | RemoveExact, Name, target);
        Name = "";
        hold?.Dispose();
        hold = null;
        try
        {
            if (permissions != null)
            {
                permissions.SetAccessRuleProtection(permissions.AreAccessRulesProtected, true);
                folder.SetAccessControl(permissions);
            }
            File.Delete(file);
            folder.Delete();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* Never recursively remove leftovers. */ }
    }
}
