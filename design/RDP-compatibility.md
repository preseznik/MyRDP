# Why some applications refuse Remote Desktop

## DiRT 2

The reported popup says the game cannot run remotely. The exact wording, the component that produced it and the stage at which it appeared are still unknown. No reliable source located documents that particular DiRT 2 failure or a verified RDP fix.

Two explanations fit the evidence. A game or launcher may refuse a remote session explicitly. An older graphics path can also fail during startup and produce a generic remote-desktop error. A working RDP desktop or a powerful GPU does not settle that question.

* Microsoft documents [how a program detects a remote session](https://learn.microsoft.com/en-us/windows/win32/termserv/detecting-the-terminal-services-environment). Its [Games for Windows requirements](https://learn.microsoft.com/en-us/windows/win32/dxtecharts/games-for-windows-technical-requirements-1-1-0006) allowed 3D games to stop with a warning under Remote Desktop.
* The legacy [DXGI display-mode query](https://learn.microsoft.com/en-us/windows/win32/api/dxgi/nf-dxgi-idxgioutput-getdisplaymodelist) can return `DXGI_ERROR_NOT_CURRENTLY_AVAILABLE` in Remote Desktop Services. A successful Direct3D device test alone cannot rule that out.
* Even a successful mode query leaves a separate failure point. Microsoft lists Terminal Server as a reason [switching a DXGI swap chain to full screen](https://learn.microsoft.com/en-us/windows/win32/api/dxgi/nf-dxgi-idxgiswapchain-setfullscreenstate) can fail. The supplied 32-bit and 64-bit results showed one mode and working Direct3D 11 on the tested RDP session. They did not measure this transition or establish what happened on the gaming PC.

## Companion LAN desktop

The reported windowed test still produced an error. The screenshot shows no diagnostic text that identifies the underlying cause. The launcher and the game can each fail before a game window is created. The earlier DirectX probe also came from a different PC.

The 0.3.0 screenshot shows **RDP session** in the LAN tab. The viewer received pictures from the RDP desktop. Closing RDP delivered a [session disconnect](https://learn.microsoft.com/en-us/windows/win32/termserv/wm-wtssession-change), which stops capture and the LAN listener. That explains the lost stream. The blank game error alone does not establish its cause.

In 0.3.1, [Move to console](../README.md#leave-rdp-and-keep-lan-desktop) is a separate, interactive action on Companion’s sharing bar. It asks Windows to [route the current signed-in session](https://learn.microsoft.com/en-us/windows/win32/api/wtsapi32/nf-wtsapi32-wtsconnectsessionw) to the vacant physical console. The user must confirm in RDP because this exposes the unlocked desktop at the PC. No session ID or Windows credentials come from the LAN client. The server stops capture and releases input before confirmation. The viewer waits only on a move notification from an authenticated RDP control stream, verifies both certificates again and labels the returned desktop after its first frame. Lock, logoff, revocation and ordinary disconnect still stop sharing.

Two 0.3.1 attempts ended in the same timeout. That message did not distinguish a lost listener, a locked or disconnected session and a display that could not be captured. The specific cause on the reported PC remains unknown.

In 0.3.2 the paired listener stays bound through the move. A session change invalidates the current stream. Reconnects check the Windows [connection state and lock flag](https://learn.microsoft.com/en-us/windows/win32/api/wtsapi32/ns-wtsapi32-wtsinfoex_level1_w) before opening capture. Only an authenticated peer receives status. The LAN report keeps up to ten status changes in memory for the lifetime of the tab. A failed display initialization ends that attempt and leaves the listener available for another. After repeated DXGI failures, the active, unlocked physical console can use [GDI screen copy](https://learn.microsoft.com/en-us/dotnet/api/system.drawing.graphics.copyfromscreen?view=netframework-4.8.1).

The owner subsequently confirmed that DiRT 2 launched on the test PC with **Physical console** and only the LAN tab open. The screenshot showed the game loading past its earlier error. This validates launch and video through the console path. It leaves in-race input, pacing and audio to be measured.

With H.264 and 60 fps in 0.4.0, the owner reported a black picture. The 0.4.1 test feeds the viewer a hardware-encoded black frame and then only idle updates. The viewer must request JPEG at 30 fps and display the recovered picture in the same tab. This exercises a decoder that succeeds with blank pixels. It does not identify which stage produced the blank picture on the remote PC.

The owner then reported JPEG at 12–13 fps with only a pointer, including after updating Companion. The H.264 fallback had completed. The worker draws the pointer separately, so a moving pointer can conceal a blank capture. A synthetic 3840 × 2160 XRGB image produced the same two sampled JPEG colors on the 0.3.2, 0.4.0, 0.4.1 and 0.4.2 binaries.

In 0.4.2 the worker checks the scaled image before adding the pointer. It tracks elapsed time across unchanged frames and tries the other capture path on an unlocked physical console. A Windows-masked frame resets the retry timer. A separate [display idle timer reset](https://learn.microsoft.com/en-us/windows/win32/api/winbase/nf-winbase-setthreadexecutionstate) is available only on explicit request from a paired controller with a blank console. The request uses ES_DISPLAY_REQUIRED once. Tests simulate the wake action without powering a monitor or switching a Windows session. The source of black pixels on the remote hardware remains unverified.

The owner confirmed **Return to RDP** worked with 0.4.2. The console stayed black after Wake display and changing codecs. The reported status showed GDI and JPEG at 13 fps. That confirms delivery of frames but does not tell us where the picture became black. Version 0.4.3 adds [local picture logs](../README.md#lan-picture-logs). Look for the first blank stage after the transition, any failed DXGI operation before GDI took over, and whether the next sample changed after a wake request. A wake acceptance only confirms that Windows accepted the request.

In the 0.4.3 trace, DXGI timed out three times before GDI delivered a 3840 × 2160 source. The visible samples had identical JPEG lengths for about 32 seconds. This is consistent with a static or stale image. At frame 269 the raw GDI sample turned black before resizing, and DXGI retries returned `FindOutput 0x887A0002`. Wake and a codec change left the source black. The TV and headset were off. The trace cannot distinguish a missing primary output from a size or rotation mismatch, or establish any link to input.

In 0.4.4, when DXGI cannot find a primary output, Companion checks [active display paths](https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-querydisplayconfig) and target availability. It reports distinct results through the existing V4 error field. A failed query stays inconclusive. On a blank console with a missing output, Companion retries every three seconds and reopens capture on a display change even at the same resolution. Test with the TV on and the PC input selected through the move and at least a minute of interaction. A synthetic disconnect and reconnect exercise the UI only. Hardware confirmation is pending.

Windows previously reported a session blocked by Local Session Manager when returning to RDP. Its message did not identify the blocking operation. In 0.4.1 Companion closes the RDP Tools channel before moving and requests the [session switch](https://learn.microsoft.com/en-us/windows/win32/api/wtsapi32/nf-wtsapi32-wtsconnectsessionw) without waiting on the window thread. On [return to RDP](../README.md#return-from-lan-to-rdp), the paired controller can request a lock once after the physical stream closes. Because [LockWorkStation](https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-lockworkstation) is asynchronous, Companion checks the Windows session flag before confirming the lock.

### Virtual monitor on the console

Version 0.5.0 embeds the unmodified [Virtual Display Driver 26.12.3 x64 driver-only ZIP](https://github.com/VirtualDrivers/Virtual-Display-Driver/releases/tag/26.12.3) under the MIT license. Its SHA-256 is `9238068C6288E05445381E7BFB111D71E1A554D44F5F9293D5156D181C83C066`. The catalog and driver DLL had valid SignPath Foundation signatures at packaging. Setup checks the archive hash and stages only the INF, catalog and DLL in a temporary directory under Program Files. Windows driver trust policy applies. No certificate installation, driver signing changes, external control app or shared settings file is required by Companion.

Setup uses a separately confirmed, elevated process and registers a single `ROOT\MYRDPVDD\0000` device. Existing MttVDD devices can be selected without reinstalling. The signed-in user's DPAPI-protected preference identifies the paired viewer and whether the adapter belongs to MyRDP. The authenticated console worker resolves a display path by its adapter or monitor parent. It uses [SetDisplayConfig](https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-setdisplayconfig) to validate and apply a temporary arrangement without saving it to the Windows display database. An inactive target requests 1920 × 1080. An already active one keeps its mode. The normal primary-screen capture and input paths then share the same coordinates.

The native tests use synthetic Windows paths and a stub display change. The loopback test verifies package extraction and reads adapter state. Neither test installs the driver or switches a real screen. The owner reported success with 0.5.0. Actual game performance and layout restoration on all configurations remain unmeasured.

### Guided console switching in 0.6.0

The RDP Tools panel can query Companion's version and virtual display preference in standby. Opening the host display settings requires approval. Driver changes still require interaction on the host. A paired viewer can open LAN independently of Tools access.

For a new LAN tab opened by **Switch to LAN desktop**, the viewer waits for a decoded picture and checks that the original saved RDP session is still connected. Only a paired RDP controller on the trace protocol with Companion 0.6.0 or later can request the host's existing confirmation. There are no parameters. The request runs once, even if the owner declines and the viewer reconnects to the RDP desktop. The manual sharing bar remains available. The console frame triggers cleanup of the disconnected source tab.

The upgrade test runs both packaged Companions with generated frames over loopback. The WinUI test simulates the confirmation, temporary unavailability and return of the console. It does not exercise a live Windows session move or elevation.

Pre-login control remains pending. Companion runs under the signed-in user. An ordinary [Windows service](https://learn.microsoft.com/en-us/windows/win32/services/interactive-services) runs in session 0 and cannot directly provide the user's interactive sign-in surface. The Companion-only build does not install a MyRDP service, change Windows authentication or capture protected desktops.

Capture uses [DXGI desktop duplication](https://learn.microsoft.com/en-us/windows-hardware/drivers/display/desktop-duplication-api). A [full-screen transition](https://learn.microsoft.com/en-us/windows/win32/api/dxgi1_2/nf-dxgi1_2-idxgioutputduplication-acquirenextframe) may invalidate the duplication interface. Companion tries to recreate it on a mode change. [Windows input](https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-sendinput) is subject to privilege restrictions and application input handling. The Windows [secure desktop](https://learn.microsoft.com/en-us/windows/win32/api/dxgi1_2/nf-dxgi1_2-idxgioutput1-duplicateoutput) remains protected.

Test the existing configuration first. Version 0.2.11’s game-specific settings editor was retired. Only the restore operation is retained for existing backups.

## Similar reports

| Software | What the evidence supports |
|---|---|
| [Batman: Arkham City](https://steamcommunity.com/app/200260/discussions/0/1744483505459727785/) | A player reproduced a remote-desktop error by enabling DirectX 11 graphics options. |
| [XCOM 2](https://steamcommunity.com/app/268500/discussions/0/1291817837621026751/) | A player reported the warning in a local session, with resolution selection in the log. |
| [Paladins](https://steamcommunity.com/app/444090/discussions/2/1692662484251435900/) | A player reported that reducing resolution affected startup. These game reports are anecdotal. |
| [ArcGIS Desktop](https://support.esri.com/en-us/knowledge-base/problem-loadlibrary-fails-to-load-with-error-126-or-err-000023067) | Esri documents graphics-adapter selection conflicts when connecting over RDP. |
| [InfoWorks WS Pro 2025](https://www.autodesk.com/support/technical/article/caas/sfdcarticles/sfdcarticles/Error-Application-cannot-run-on-remote-desktop-session-appears-when-starting-InfoWorks-WS-Pro-2025.html) | Autodesk identifies a licensing and installation issue behind a similar message. Check the supported edition and entitlement. |
| [SketchUp](https://help.sketchup.com/en/sketchup-requirements-compatibility-considerations) | The vendor explicitly excludes Remote Desktop from its supported configurations. |

## Controlled test after approval

1. Establish a working console baseline. Record the exact build, launcher, resolution, display mode, rendering API and any modifications. Keep the same Windows account and application settings across all three sessions.
2. Compare the console, Windows Remote Desktop and MyRDP. Capture the precise popup title and text, whether a game window appeared, and any relevant application log line. Mark a remote-session popup as **RemoteRefused**. Distinguish no video and input failure. Confirm actual gameplay for a working result.
3. Close the game and launcher. Keep RDP open, start the paired LAN desktop and choose **Move to console** if the PC is physically secure. Confirm in RDP. Verify that RDP ends and the LAN tab shows **Physical console** before restarting the same launcher with the same settings. Verify motion and input during a race.
4. Compare the local and streamed console results. If the local console fails too, investigate that launch independently. Record fullscreen switches, input, pauses and reconnects separately. Keep app-specific settings unchanged throughout the comparison.

## Collecting evidence

In MyRDP 0.2.8 select **Tools → Check graphics** after the remote user approves access. Record the selectable results for both architectures. On a PC with a separate VNC server already configured to share its physical display, try **View existing desktop** on the saved RDP profile before establishing a new RDP session. This uses a separate TigerVNC connection. Check that the server is really displaying the local console before treating it as a comparison.

For an attended comparison, [Quick Assist](https://learn.microsoft.com/en-us/windows/client-management/quick-assist) lets the person at the PC grant screen sharing and optionally grant control. Ordinary [session shadowing](https://learn.microsoft.com/en-us/windows-server/administration/windows-commands/shadow) has documented console restrictions. [Windows Desktop Sharing](https://learn.microsoft.com/en-us/previous-versions/windows/desktop/rdp/rdp-portal) is a possible native alternative that would require a separate invitation and consent flow. None of these routes has been validated with DiRT 2.

Build the portable checks with `tests\Build-GraphicsCheck.ps1` from PowerShell 7 with the Visual Studio C++ desktop tools. The resulting two executables and two PowerShell scripts work together. Run the measurement on the machine running the application in each authorized session. The tools do not start a game, connect to another PC or change display settings.

```powershell
.\Measure-Graphics.ps1 -Client Console -Application Example -AppVersion 1.0 -RenderingApi DX11 -DisplayMode Windowed -Result Working
.\Measure-Graphics.ps1 -Client Mstsc -Application Example -AppVersion 1.0 -RenderingApi DX11 -DisplayMode Windowed -Result RemoteRefused -Observation 'Record exact dialog text here'
.\Measure-Graphics.ps1 -Client MyRDP -Application Example -AppVersion 1.0 -RenderingApi DX11 -DisplayMode Windowed -Result RemoteRefused
.\Compare-Graphics.ps1 -Path $consoleFile,$mstscFile,$myrdpFile
```

Replace the example observations with actual results and use the three JSON paths in the last command. Each record includes a computer-name hash for matching hosts, Windows build, available display inventory and any text entered. Exclude secrets from observations. Windows can distinguish a [console session from RDP](https://learn.microsoft.com/en-us/windows/win32/api/wtsapi32/nf-wtsapi32-wtsquerysessioninformationw). The operator identifies which RDP client was used.

The probes check Direct3D 9 capabilities and mode count, [Direct3D 11 hardware and software device creation](https://learn.microsoft.com/en-us/windows/win32/api/d3d11/nf-d3d11-d3d11createdevice) with the default feature list, and two DXGI mode queries on the default output. A zero result code means the individual call succeeded. These probes cannot establish which adapter or API the game used, whether frames reached the client, or whether controls work.
