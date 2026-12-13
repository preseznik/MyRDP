using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Threading;
using System.Windows.Forms;

namespace MyRDP;

// This is an interactive operation on the current sign-in only. Neither endpoint
// of the Windows switch is supplied by the viewer or by a command line.
internal static class ConsoleHandoff
{
    internal const string Argument = "--move-own-desktop";
    internal static string EventName(Guid id) => @"Local\MyRDP.Console." + id.ToString("N");

    // The unelevated Companion owns the request. Closing it, locking the
    // session or pausing LAN must invalidate an outstanding elevated prompt.
    internal static bool Pending(Guid id)
    {
        if (!EventWaitHandle.TryOpenExisting(EventName(id), out var request)) return false;
        using (request) return !request.WaitOne(0);
    }

    private enum Info { User = 5, Domain = 7, State = 8, Protocol = 16, SessionInfoEx = 25 }
    [DllImport("kernel32.dll")] private static extern uint WTSGetActiveConsoleSessionId();
    [DllImport("user32.dll")] private static extern bool LockWorkStation();
    [DllImport("wtsapi32.dll", SetLastError = true, ExactSpelling = true)]
    private static extern bool WTSQuerySessionInformationW(IntPtr server, uint id, Info key, out IntPtr data, out int bytes);
    [DllImport("wtsapi32.dll")] private static extern void WTSFreeMemory(IntPtr data);
    [DllImport("wtsapi32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern bool WTSConnectSessionW(uint session, uint destination, string password, bool wait);

    private static T Read<T>(uint id, Info key, Func<IntPtr, int, T> convert)
    {
        if (!WTSQuerySessionInformationW(IntPtr.Zero, id, key, out var data, out int size))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        try { return convert(data, size); }
        finally { WTSFreeMemory(data); }
    }

    private static int State(uint id) => Read(id, Info.State, (p, n) =>
        n == 4 && p != IntPtr.Zero ? Marshal.ReadInt32(p) : -1);
    private static int Protocol(uint id) => Read(id, Info.Protocol, (p, n) =>
        n == 2 && p != IntPtr.Zero ? Marshal.ReadInt16(p) : -1);
    private static string Name(uint id, Info key) => Read(id, key, (p, n) =>
        n >= 2 && p != IntPtr.Zero ? Marshal.PtrToStringUni(p)! : throw new InvalidOperationException("Windows could not verify the session owner."));

    // WTSINFOEXW on x64 has a DWORD level followed by an 8-byte aligned union.
    // Read only the level, session id, connection state and lock flag.
    internal static ShareAccess? Availability()
    {
        try
        {
            using var process = Process.GetCurrentProcess();
            int session = process.SessionId;
            return Read<ShareAccess?>((uint)session, Info.SessionInfoEx, (p, size) =>
            {
                if (size < 20 || p == IntPtr.Zero || Marshal.ReadInt32(p) != 1 || Marshal.ReadInt32(p, 8) != session)
                    return ShareAccess.Unverified;
                return Availability(Marshal.ReadInt32(p, 12), Marshal.ReadInt32(p, 16));
            });
        }
        catch (Win32Exception) { return ShareAccess.Unverified; }
    }

    internal static ShareAccess? Availability(int state, int flags) =>
        state != 0 ? ShareAccess.Inactive : flags switch
        {
            0 => ShareAccess.Locked,
            1 => null,
            _ => ShareAccess.Unverified
        };

    // Called on the paired listener only after all capture, sound and input
    // resources from the physical console have been released. No session ID
    // comes from the network. LockWorkStation only queues the lock.
    internal static ShareAccess PrepareRdp(ShareAccess grant, Func<bool> sameDesktop, CancellationToken token) =>
        PrepareRdp(grant, () => sameDesktop() && DesktopInput.AtConsole, Availability, LockWorkStation, token);

    internal static ShareAccess PrepareRdp(ShareAccess grant, Func<bool> sameConsole,
        Func<ShareAccess?> state, Func<bool> requestLock, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (grant != ShareAccess.Control || !sameConsole()) return ShareAccess.Decline;
        if (state() is { } problem) return problem;
        token.ThrowIfCancellationRequested();
        if (!sameConsole() || !requestLock()) return ShareAccess.Unverified;
        for (int attempt = 0; attempt < 50; attempt++)
        {
            if (token.WaitHandle.WaitOne(100)) token.ThrowIfCancellationRequested();
            if (state() == ShareAccess.Locked) return ShareAccess.Locked;
        }
        return ShareAccess.Unverified;
    }

    internal static bool Eligible(uint current, int state, int protocol, bool owner,
        uint console, int consoleState, int consoleProtocol, string occupant) =>
        current != 0 && current != uint.MaxValue && state == 0 /* WTSActive */ && protocol == 2 && owner &&
        console != 0 && console != uint.MaxValue && console != current &&
        consoleState == 1 /* WTSConnected, no sign-in */ && consoleProtocol == 0 && occupant == "";

    internal static void ConfirmAndMove(CancellationToken token, Guid? request = null)
    {
        bool Cancelled() => token.IsCancellationRequested || (request.HasValue && !Pending(request.Value));
        try
        {
            if (Cancelled()) return;
            using var process = Process.GetCurrentProcess();
            uint current = (uint)process.SessionId;
            using var identity = WindowsIdentity.GetCurrent();
            if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator) ||
                !LanPairing.Paired || LanPairing.Read().Access != ShareAccess.Control ||
                State(current) != 0 || Protocol(current) != 2)
                throw new InvalidOperationException("Open the paired RDP session with the same administrator account.");
            using var prompt = ToolPrompt.MoveToConsole();
            if (!prompt.Ask(null, token) || Cancelled()) return;
            using var desktop = new DesktopInput();
            desktop.Check();
            var user = new NTAccount(Name(current, Info.Domain), Name(current, Info.User));
            bool owner = user.Translate(typeof(SecurityIdentifier)).Equals(identity.User);
            uint console = WTSGetActiveConsoleSessionId();
            if (console == uint.MaxValue || console == 0 || console == current ||
                !Eligible(current, State(current), Protocol(current), owner, console, State(console),
                    Protocol(console), Name(console, Info.User)) || console != WTSGetActiveConsoleSessionId())
                throw new InvalidOperationException("The console is busy or Windows could not verify an empty console and your own active RDP session.");
            if (!LanPairing.Paired || LanPairing.Read().Access != ShareAccess.Control || Cancelled()) return;
            // Same Windows user. No credentials are requested or saved by Companion.
            // WTS sends session notifications to our window during the move.
            // Never wait on that message pump. The viewer already waits for
            // the authenticated console to return before accepting the move.
            if (!WTSConnectSessionW(current, console, string.Empty, false))
                throw new Win32Exception(Marshal.GetLastWin32Error());
        }
        catch (Exception ex)
        {
            string reason = ex is Win32Exception w ? $"Windows {w.NativeErrorCode} · {w.Message}" : ex.Message;
            MessageBox.Show("Could not move this desktop.\n\n" + reason, "MyRDP Companion", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }
}
