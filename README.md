# MyRDP

Windows x64 desktop client built with C# and WinUI 3. Windows supplies the Remote Desktop control. SSH needs the WebView2 Runtime. VNC opens a separately installed TigerVNC viewer.

## Install and update

- Run **MyRDP-Setup-x64.exe** on Windows 10 version 2004 or later. Setup installs for your account under `%LOCALAPPDATA%\Programs\MyRDP\Client` and adds a Start menu shortcut. The desktop shortcut is optional. No administrator access is required for the client. Windows may show an unknown publisher. The downloads use a signed checksum manifest and have no Windows Authenticode certificate.
- For a portable copy, extract the full client ZIP and open **MyRDP.exe**. Keep the adjacent files together. The separate Companion ZIP is for a Windows host. Installing the client does not enable desktop sharing.
- MyRDP checks [GitHub Releases](https://github.com/preseznik/MyRDP/releases) on startup by default. Change this in **Settings** or select **Check for updates** there. Checks use the public GitHub API without account credentials. A private repository or draft-only release has no public update feed.
- Close your session tabs and select **Download and install**. MyRDP verifies the release signature against a built-in public key, then checks the URL, size, SHA-256 digest and installer version. Windows may ask for confirmation. MyRDP closes when setup starts. Portable users can install this way or extract the newer ZIP separately. Update remote Companions separately from their connection profiles.

For a first install or an upgrade from 0.11.0, place the download beside `SHA256SUMS.txt` and `SHA256SUMS.txt.sig`. From a previously trusted checkout, use PowerShell 7 to run `.\installer\Verify-Release.ps1 -File .\MyRDP-Setup-x64.exe -Version 0.14.0` before opening the installer. You can substitute either ZIP path. Use a copy of the verification key you trust independently of the download.
- Windows **Installed apps** removes the installed client. Profiles, vault data, pairings and preferences remain under `%LOCALAPPDATA%\MyRDP`.

## First connection

- Select **Add server** or **Quick connect**. Use a DNS name, IPv4 address or bracketed IPv6 address with an optional port. Quick connect leaves the library unchanged.
- Choose **RDP** for a desktop. Use the hostname matching the server certificate. Windows checks the Server field, regardless of the display name. Clipboard, drives, printers and microphone start off. A configured RD Gateway uses a separate prompt.
- Choose **Add server → Console only** to keep an existing Windows session running without opening RDP. See [Pair without RDP](#pair-without-rdp).
- Choose **SSH** for a terminal. Enter a username and optionally select a local key file. Verify the SHA-256 host fingerprint independently before trusting it. A changed key blocks connection. After independently verifying a rotation, close MyRDP and remove only that endpoint from `known-hosts.json` before connecting again.
- Paste text into the active SSH tab with **Ctrl+V**, **Ctrl+Shift+V**, **Shift+Insert**, the **Paste** toolbar button or **right-click → Paste**. MyRDP asks before sending line breaks, including a trailing newline. It respects the shell's bracketed paste mode and never adds Enter. Clipboard text stays local until you paste.
- In an SSH tab, select **SFTP**, specify the full remote file path and choose upload or download. Transfers use a separate login and require the same host key. Existing remote files require server support for an atomic replacement. A lost connection can leave a temporary file ending in `.part`.
- **VNC** launches TigerVNC separately with X509Vnc or X509Plain, clipboard sharing disabled and view-only selected by default. Check the viewer's certificate information. Closing MyRDP leaves external viewer windows alone.
- For an application that refuses an RDP session, right-click a saved direct RDP connection and choose **View existing desktop**. This opens a separate [TigerVNC viewer](https://tigervnc.org/doc/vncviewer.html) for the same host. The remote PC needs a compatible VNC server already sharing its physical display. Confirm the VNC port and leave **View only** enabled for the first check. The viewer handles its own sign-in. Profiles using RD Gateway do not offer this direct route.

Use Alt to show access keys for Add, Search and Quick connect. A session tab shows the host and account. Use **Report** (the information icon) for a selectable diagnostic summary.

## Appearance and session controls

- Open the **Settings** gear at the top right. **System** follows Windows. Choose **Light** or **Dark** to override it, select a Windows or custom accent, and adjust density and text size. Changes preview immediately. **Save** remembers them on this PC and **Cancel** restores the previous appearance. Companion uses the host's Windows theme when its windows open.
- Point to any session icon for its action. The chevron collapses or expands the toolbar across tabs. The input status stays visible. On narrower windows, use the wrench for **Tools** and the gear beside the LAN controls for **Stream**.
- RDP shows a link rating from 1 to 4 when [Windows reports a connection speed](https://learn.microsoft.com/en-us/windows/win32/termserv/imstscaxevents-onnetworkstatuschanged). LAN shows the codec, picture rate, capture method and input state. Hover over the status line for the full text. Toggle sound and gamepad mapping directly in the LAN toolbar when available.
- Click an RDP desktop or a controllable LAN console to send shortcuts to the remote PC, in a window or full screen. **Left Alt+Tab** switches remote apps, **Win+Tab** opens remote Task View and **Alt+F4** closes the remote app. Input pauses if another local window takes focus.
- In full screen, move the pointer to the top center for **Win** and **Exit full screen**. LAN also offers **Stream**, which restores the tab before opening settings. Press and release **Ctrl+left Alt** to release input and exit full screen.

Select **Previews** next to Quick connect to expand the session strip. Click a thumbnail to switch tabs. MyRDP requests new pictures roughly every two seconds while expanded. A hidden or accelerated desktop may keep its last available picture. Check the timestamp. Collapsing the strip or locking Windows clears the thumbnails.

## Per-connection preferences

Right-click a saved connection and choose **Edit connection**. New tabs use its saved preferences. Quick connect and other profiles keep their own settings.

- For RDP, expand **Display and LAN defaults**. Choose live resize, fit, actual pixels or a fixed resolution. Direct connections also have LAN stream, sound and controller settings.
- For a paired RDP profile, **Connect console by default** makes the main button, Enter and double-click open the paired desktop. **Connect with RDP** stays available underneath. Startup sign-in and RDP agent keys still use RDP.
- For machines that must never enter RDP from this profile, set **Protocol → Console only**. **Stream defaults** controls the codec, frame rate, sound and controller settings.
- For SSH, select a **Terminal text size** of 12, 15, 18 or 21. The default is 15.
- To keep changes made in a running tab, check **Save as default for this connection** in **Display** or **Stream** before applying. Quick toggles affect the current tab only. Renaming or regrouping preserves defaults. Changing the server, port, account, protocol, gateway or key path clears the previous defaults.

## Groups

In **Add server** or **Edit connection**, choose a **Group** or select **Create new group…** and enter its name. Saving the connection creates the group. Select **Ungrouped** to remove a connection from its group. A group appears in the sidebar while it has at least one saved connection.

## Reusable credentials

- Open **Vault credentials → Add credential**. Give the login a name, enter its username and password, and save it. You can also reuse an existing connection’s saved password without retyping it.
- In an RDP or SSH connection, choose **Browse vault**. Search by credential name, username, connection name or address. Select a result and choose **Use credential**. Check the destination and username, then select **Save**. MyRDP verifies access when you browse and again when you authorize the final destination. Cancelling the editor leaves the original assignment intact.
- In **Vault credentials**, select an entry to see which connections use it. **Edit** updates the shared password for all of them. **Delete** removes their saved sign-ins and keeps the connections. To replace or forget a password for only one connection, use **Manage saved password** in its details.
- SSH private key passphrases remain tied to their own connection. Quick connect, VNC, console pairing and WinRM setup do not use shared credentials.

The first reusable entry upgrades the encrypted vault format. Use MyRDP 0.12.0 or later to read it. Existing single-connection passwords continue to work.

## Saved sign-in

1. In **Add server** or **Edit connection**, enter the remote username and check **Save password securely**. Enter the remote account password twice, select **Save** and choose Windows Hello or a MyRDP PIN when creating the vault. An existing profile also has a **Save password** button in Details.
2. Choose **Connect with Windows Hello** or **Connect with RDP** if LAN is your default. After any resource-sharing confirmation, verify once to start the session. **Sign in once** skips the vault. To replace or forget a password choose **Manage saved password**.
3. Optionally check **Connect when MyRDP opens** on one saved connection. For RDP and SSH the app asks for verification before connecting. Cancel to stay in the library. Changing the account, target or requested resources clears this choice.

Windows encrypts saved passwords for this account. Hello verifies you inside MyRDP. Other software running as you may be able to decrypt the data without Hello. A MyRDP PIN adds a separate secret to the encryption. Switching to Hello in **Vault settings** removes that extra protection after verifying both. Quick connect never saves a password.

When saving or replacing a password or SSH key passphrase, enter it twice. Leave both password fields blank to rename a vault credential without changing its password. Press **Enter** for the highlighted dialog action. Deleting a credential or resetting the vault requires an explicit choice.

If Windows refuses saved credentials for an RDP server, select **Edit connection → Always prompt in Windows → Save**. MyRDP keeps the username and vault entry, clears startup sign-in for that profile and opens Windows Security for the password. This respects [Windows credential delegation policy](https://learn.microsoft.com/en-us/windows/client-management/mdm/policy-csp-admx-credssp#allowsavedcredentials). Clear the option to use the saved password again.

## RDP certificate warnings

- Connect normally. For a direct connection, Windows checks the certificate during sign-in. If it warns about the server's identity, check the target. Choose **Yes** to continue once. Check **Don't ask me again for connections to this computer** before choosing **Yes** to let Windows remember the certificate. If the certificate changes, expect a new warning. Choose **No** if you are unsure. Proceeding may send credentials to an unverified PC.
- The certificate choice is managed by Windows and can be subject to policy. It is separate from Windows Hello and sharing permissions. Saved connections through RD Gateway still require successful server authentication.
- **Check certificate** in Details or a failed direct RDP tab is optional. It shows the name, dates, SHA-256 fingerprint and local chain issues without sending credentials or starting a new sign-in. **Report** shows the disconnect codes if a connection still ends with RDP 263.

## WinRM tools for RDP

Select **WinRM tools** in Details, right-click a saved direct RDP connection, or use the button on a failed or disconnected RDP tab. The server must already allow PowerShell remoting. These actions run independently of RDP and never use the saved RDP password.

Use the domain name for Kerberos on port 5985 or **Use trusted HTTPS** for port 5986. The name must resolve to one private IPv4 address. For an IP-based profile you can enter a matching DNS name or choose **Use** followed by the profile’s DNS name. Using an IP directly requires trusted HTTPS and explicit credentials. See [WinRM authentication](https://learn.microsoft.com/en-us/powershell/scripting/security/remoting/winrm-security).

- **Open PowerShell** opens a separate Windows PowerShell window using your Windows account or a one-time credential prompt. Close the window to end that session.
- **Set up console** installs or updates Companion and pairs the unlocked desktop. The saved RDP profile stays intact. Quick connect creates a separate Console only profile after successful setup. See [Pair without RDP](#pair-without-rdp) for account requirements.
- **Windows Update** lists recommended software updates using the server’s [Windows Update provider](https://github.com/microsoft/MSLab/blob/master/Scenarios/Windows%20Update/readme.md). Review the list and type **INSTALL** to install it, or press Enter to cancel. MyRDP does not request a restart during installation.
- **Restart computer** requires typing the displayed target name or IP. A restart disconnects users on that computer. Updates and restarts require administrative rights.

## RDP keyboard and display

- Click the desktop or select **Focus desktop** to use remote shortcuts. Both Windows keys go to the focused desktop. The **Win** button opens remote Start directly. Use **Ctrl+Alt+End** for the [remote Windows security screen](https://learn.microsoft.com/en-us/windows/win32/termserv/terminal-services-shortcut-keys). Windows reserves Ctrl+Alt+Delete for the local PC.
- To return to MyRDP, press **Ctrl+left Alt** together and release both without pressing another key. This is the only keyboard shortcut for releasing input and also exits full screen. **Ctrl+Alt+Left** and **Ctrl+Alt+Right** stay remote. Right Alt remains available for AltGr. Press Enter on **Focus desktop** to return to the session.
- **Display** requests a new remote resolution after resizing stops. If the server keeps its own resolution, MyRDP scales the picture to fit the window or full screen, preserving its proportions. Choose **Fit** to always scale locally or **Actual pixels** for 1:1. **Full screen** lets you choose a monitor. **Report** shows the remote resolution, viewer size and scaling mode.
- After sign-in, the Windows control can attempt to recover an interrupted network connection up to three times. Use **Cancel** to close the session. Identity and sign-in failures require manual action.

## Waiting for a PC to restart

Leave the disconnected RDP tab open. After a server disconnect or network loss, MyRDP checks the direct RDP port about every five seconds. The tab dot turns red when unreachable, amber while confirming and green when the service responds consistently. A reachable port does not guarantee a successful sign-in. RD Gateway, certificate failures, authentication failures and explicit logoffs are excluded.

**Reconnect automatically when available** is off by default. Switch it on for one attempt. Checks continue on other tabs. Return to the waiting tab to verify sign-in when the service is ready. This preserves one-time sign-in, resource prompts and vault verification. Cancelling leaves the tab open. Locking Windows disarms the attempt, and closing the tab stops checks.

## Library and sharing

- Right-click a PC in the library tree or connection list for connection, edit, credential, favorite and removal actions. **Active sessions** offers **Show session** and **Disconnect** or **Close tab** for the selected tab, even if several tabs use the same profile.
- Expand a group on the left to select a PC. Double-click it or press Enter to connect. Drag either divider or focus it and use the arrow keys to resize. Use the chevrons beside **Library** and **Details** to hide or restore a panel. MyRDP remembers panel widths, visibility and collapsed groups.
- Every 30 seconds MyRDP checks the configured TCP port of each saved direct connection without signing in. Green means connected or reachable. Red means the service could not be reached. A firewall or a stopped service can produce a red dot even when the PC is on. Gray means checking or unknown. MyRDP skips direct checks for RD Gateway destinations.
- **Local resources** shows Clipboard, Local drives, Printers and Microphone beside the RDP connection fields. **Add server** and **Quick connect** start with the choices you last saved for a new RDP profile, changed in an existing one or confirmed in Quick connect. Existing profiles keep their own choices. New installations and imported RDP files start with sharing off.
- For a saved RDP connection, check **Don’t ask again for this PC** and select **Connect** to remember approval for those resources. Changing the destination, account, gateway or resources resets this choice. To restore the prompt manually, choose **Edit connection → Local resources → Ask before sharing again** and save. Quick connect asks for approval each time you share.

## Data and trust

MyRDP stores per-user data in `%LOCALAPPDATA%\MyRDP`. Server names, addresses, usernames, key file paths, SSH fingerprints and tool paths are local metadata. Treat that directory as private. `servers.json.bak` holds the previous successful library. A damaged primary file is preserved on the next save after recovery. Newer schema versions stop loading to avoid a destructive downgrade.

The app asks for verification on each access. Windows DPAPI protects the credential file for the signed-in user. Windows Hello supplies an application-level consent check. It cannot isolate the data from malicious software running as the same Windows account. You can choose a separate 8–32 digit MyRDP PIN. The app derives additional DPAPI entropy from it and applies a retry delay. Reset in **Vault settings** erases all saved credentials and preserves the library.

## Connect console

Companion shares an unlocked Windows desktop on a private IPv4 LAN. A highlighted **Connect console** button indicates a saved pairing. Companion must still be running and reachable on TCP 49322. It makes no firewall changes.

### Pair without RDP

**Remote setup or update with WinRM**

1. Select **Add server → Protocol → Console only → Set up with WinRM**. For a paired host, close its tabs and choose **Edit connection → Console setup → Update and pair with WinRM**.
2. Enter a domain computer name for Kerberos on TCP 5985, or select **Use trusted HTTPS** for TCP 5986. The name must resolve to a single private IPv4 address. A private IP literal requires HTTPS, a certificate valid for that IP and explicit Windows credentials. See [Microsoft’s WinRM authentication guidance](https://learn.microsoft.com/en-us/powershell/scripting/security/remoting/winrm-security) and [New-PSSession](https://learn.microsoft.com/en-us/powershell/module/microsoft.powershell.core/new-pssession?view=powershell-5.1).
3. Use your Windows account or expand the account section for one-time credentials. The account must own the unlocked physical desktop and have access to the Windows PowerShell WinRM endpoint and Task Scheduler. MyRDP does not save the WinRM password, configure remoting, change TrustedHosts or open firewall ports.
4. Choose **Allow control, clipboard and file transfers** if needed, then **Save**. Setup transfers the bundled Companion, checks its SHA-256 hash and runs a temporary, limited interactive task for the console user. Companion installs or upgrades in `%LOCALAPPDATA%\Programs\MyRDP\Companion`, starts on the taskbar and exchanges certificate fingerprints. The viewer grant is saved only after the listener starts. Choose **Connect console**.

An idle installed copy can restart during setup. Close active shares, elevated copies and standalone copies before updating. Setup preserves the existing sign-in preference, refuses downgrades and stops for a changed host or different paired viewer. To replace a viewer, use a manual code. A locked PC or sign-in screen requires an unlocked desktop first. Startup and reconnect use the paired console directly with no WinRM or RDP fallback.

**Manual pairing**

1. On the host, start **MyRDP.Companion.exe** from Companion 0.9.0 or later in the signed-in physical console. Choose **Pair console** and the private address your viewer can reach. Leave **Allow control** unchecked for viewing or check it for keyboard and mouse control.
2. Select **Create code**. Transfer the code privately to the viewer. Anyone on the LAN who redeems it first receives the chosen access. The code expires after two minutes or on cancellation. Successful pairing replaces the previous viewer for this Windows account.
3. In MyRDP choose **Add server → Protocol → Console only → Pair manually with a code**. Paste the code, check the address, then choose **Save → Connect console**. To renew a pairing use **Edit connection** and select the manual option again.
4. Optionally enable **Connect when MyRDP opens**. Startup and reconnect use only the paired console. A missing pairing skips startup. An offline, locked or RDP-hosted session cannot fall back to RDP. **Enable standby at sign-in** in Companion starts it after Windows sign-in. It cannot unlock Windows or show the sign-in screen.

**Already paired through RDP?** Close that profile’s tabs, then choose **Edit connection → Protocol → Console only → Save**. The pairing and stream settings carry over. MyRDP asks before removing any saved RDP password. Changing protocol clears the old startup choice and revokes agent keys for that profile. Separate profiles and Quick connect remain independent.

A control pairing can switch the primary display if the host has enabled the virtual display for this viewer. For sensitive apps, use view-only access or turn off automatic display selection in Companion before connecting.

### Keep RDP and console on one profile

1. Choose a saved, direct RDP profile. With the new MyRDP open, stop any old remote companion and use **Tools → Refresh → Set up or update**. Approve Tools in the RDP session.
2. Select **Tools → Pair console**. Check the viewer fingerprint in the remote Companion window and select the address your PC can reach. Choose **Pair for viewing** or **Pair for control**. This replaces any previous viewer for that Windows account. Control includes keyboard, mouse and the ability to open programs with that account’s privileges.
3. Keep Companion running. **Enable standby at sign-in** is optional. It starts Companion when that Windows user signs in. It does not sign in for you. If Windows asks about network access, restrict it to your trusted private network. Companion listens on TCP 49322 on the selected address. It makes no firewall changes.
4. Choose **Tools → Connect console** in the RDP tab, or **Connect console** from Connections. **Show console** selects an existing tab. On this type of profile, **Open RDP** remains available after a failure.
5. Click the picture to control it. **Tab** and **Shift+Tab** move between controls on the remote PC in both windowed and full-screen Console sessions. **Ctrl+Tab** switches tabs in the remote application while MyRDP stays on the current session. Press **Ctrl+left Alt** to release input and use Tab locally again. The host can pause connections with **Ctrl+Alt+F9** or **Pause LAN**, and permanently revoke them with **Forget viewer**. Locking or disconnecting Windows immediately ends the stream. While Companion is still running, a paired viewer can check whether Windows is locked or disconnected. Pictures and input require an active, unlocked session. Pause, revocation, closing Companion and sign-out stop the listener.

Both methods use mutual TLS for sharing. Direct pairing pins the host certificate from the code and binds the viewer certificate to the one-time proof. RDP pairing exchanges certificate fingerprints through the approved Tools channel. Windows DPAPI protects local identities and pairings for each Windows user. No desktop password or private key crosses the pairing channel. A changed server address, account or certificate requires re-pairing. Removing a local profile removes its local pairing. Use **Forget viewer** on the host for revocation.

### Console clipboard and file transfers

Update the viewer and Companion to 0.13.0 or later. A **control** pairing allows clipboard and file transfers on the unlocked physical console. View-only pairings and LAN previews of RDP sessions cannot transfer data. Existing control pairings gain this capability when you update Companion.

Open **Clipboard & files** on the Console toolbar. Enable **Share Ctrl+C and Ctrl+V for this session**, then click the desktop. **Ctrl+C** copies the remote selection to this PC. **Ctrl+V** sends this PC's clipboard to the console and pastes it. These shortcuts start off at each connection. MyRDP does not continuously synchronize the clipboards.

For a one-time transfer, use the clipboard buttons with sharing off. Choose **Send files…** to pick local files. To download, copy files in File Explorer on the console and choose **Receive copied files**. Both methods use the paired encrypted connection. No RDP session or additional port is required.

Transfers support plain Unicode text or up to 32 regular local files, 16 MiB total. Folders, links, network paths and clipboard items marked for exclusion from monitoring are unsupported. Received files, including clipboard copies, stay in a new folder under `Downloads\MyRDP` on the receiving PC. They are marked as downloads, so the folder must support Windows alternate data streams. Remove copies you no longer need.

### Use the LAN console with the TV off

1. Open Companion on the host. For a Console only profile, use the standalone Companion package. Keep the existing control pairing. If the virtual display is already enabled, skip the installation step.
2. In the remote **MyRDP Companion** window, select **Virtual display… → Install and enable**. Approve Windows administrator access and confirm installation. If an MttVDD adapter already exists, choose **Enable for LAN** to use it. Windows may briefly rearrange screens.
3. Choose **Connect console**. If switching from an RDP tab, confirm the handoff. Leave the TV off. The tab still identifies the Windows session as **Physical console**. Look for **Virtual display** in the sharing bar before opening the game.

With Tools approved, **Manage Companion → Virtual display…** opens the same settings on the remote PC. Choose **Refresh** after making changes. Driver installation and removal still require separate confirmation.

The virtual monitor stays installed for the whole PC. Only the opted-in controller can have Companion make it primary during a LAN session. Other screens stay enabled. Windows can still show your unlocked desktop to anyone there. On disconnect Companion attempts to restore the previous layout unless the layout changed or Windows left the console. If Windows cannot activate the selected display, check the status in Companion on the host.

**Turn off for LAN** stops future automatic selection. **Remove device…** removes only the adapter installed by MyRDP and leaves the package in the Windows driver store. Disconnect LAN before removal. The [driver project](https://github.com/VirtualDrivers/Virtual-Display-Driver/tree/26.12.3) recommends removing the virtual display before major GPU or chipset driver updates. The feature requires a signed-in, unlocked Windows console. It does not provide sign-in after a reboot.

### Stream a game or desktop

In a LAN tab choose **Stream**. Presets change only the requested codec and frame rate. The status line and **Report** show the actual codec, recent picture rate, capture method and running Companion version. A static desktop may show **Idle**.

| Preset | Video | Target |
| --- | --- | --- |
| Desktop (default) | JPEG | 30 fps |
| Balanced | Hardware H.264 | 30 fps |
| Gaming | Hardware H.264 | 60 fps |
| Custom | Choose **Hardware H.264** and **Target 60 fps** independently | 30 or 60 fps |

- If H.264 decoding fails or the picture stays black for about two seconds, MyRDP returns to JPEG at 30 fps in the same tab and keeps your saved preset for next time. Companion reopens capture when switching back. A genuinely black loading screen can also trigger recovery. You can try H.264 again in **Stream**. The maximum picture size is 1600 × 900. A 0.3.x peer uses the original JPEG stream.
- **Sound** starts off. In the remote Companion window check **Allow LAN viewer to hear system sound**. This permission lasts until Companion exits, you clear the box or you change the pairing. In the **Physical console** tab choose **Stream → Play system sound → Apply**. This sends the entire default playback mix, including other applications, in 48 kHz stereo over the existing encrypted connection. It leaves local playback on and never opens a microphone. Switching tabs stops playback. If you change output devices, toggle sound off and on.
- **Gamepad to keyboard** starts off and requires a control pairing. Enable it under **Stream**, apply and click the picture or enter full screen. MyRDP polls one local XInput controller while you control the desktop. The left stick and D-pad send arrows, RT/LT send up/down, A sends Enter, B/Start send Escape, X sends Space, Y sends R, Back sends Backspace and LB/RB send Z/A. Configure the game's keyboard bindings accordingly. Steering and triggers are digital. This mode does not install a virtual controller or provide rumble.
- **Full screen** fills the current monitor while preserving aspect ratio. Press and release **Ctrl+left Alt** together to release input and return to the tab. View-only sessions can also use Escape. Losing focus releases held controls.

The host uses DXGI desktop duplication and can fall back to Windows GDI on an unlocked physical console. Performance and exclusive full-screen support may be limited in that mode. Relative mouse capture, protected screens and the Windows sign-in screen remain unsupported. Some games ignore software input.

### If only the pointer appears after moving to the console

1. For a PC with no active monitor, [enable a virtual display](#use-the-lan-console-with-the-tv-off). If you prefer a physical screen, select the monitor's PC input. Companion retries automatically when the display returns.
2. Leave JPEG selected for the first check. Companion looks at the picture before drawing the pointer. If the physical console stays black, Companion automatically tries the other capture method after about 1.2 seconds. It spaces out further retries while the screen stays dark. Watch for **DXGI** or **GDI** in the status line.
3. If offered, a paired controller can choose **Stream → Wake display**. This resets the Windows display idle timer once and retries capture. It cannot supply a missing monitor or select a TV input. It does not change power settings or unlock Windows.
4. If the picture stays black, leave the LAN tab open for about 15 seconds. **Report** shows the latest finding and **Open log folder** opens the local folder. Only profiles with RDP enabled offer **Return to RDP**. The log stays on the viewing PC.

Check for **Companion 0.6.0 or later** in the LAN tab. Closing Companion from a LAN-only connection will disconnect you.

### LAN picture logs

MyRDP automatically writes one log per LAN tab in `%LOCALAPPDATA%\MyRDP\Diagnostics`. Sort by modification time to find the newest `lan-*.log`. The app keeps the latest eight files, allowing active tabs to finish, and trims each at about 128 KiB. If writing fails, **Report** still has recent events for that tab.

The log records UTC times, versions, session transitions, monitor count, resolution, capture method, Windows failure codes, retry decisions, wake requests, frame sizes and picture checks. With Companion 0.4.3 or later, `raw` describes the source before resizing, `scaled` describes the resized picture before adding the pointer, and `decoded` describes the viewer's pixels. A genuinely dark scene can also sample as blank. Earlier Companions provide viewer diagnostics only.

In 0.4.4, `FindOutput` can report `NoActiveTarget` (Windows has no available primary display), `ActiveWithoutDxgi` (Windows reports one but DXGI cannot find it), `SizeMismatch` or `Rotated`. Treat `NoMatch` as inconclusive. The desktop dimensions and monitor count alone cannot confirm a live display.

No screenshots, pixel values, window titles, input, audio, account names, addresses, passwords or certificate pins are written to this log. Logs stay local unless you share them.

### Leave RDP and keep the console open

**Moving to the physical monitor leaves the PC unlocked and usable by anyone there, even after the LAN tab closes.** Use this only in a secure location. Lock Windows on the remote PC when finished.

1. Use MyRDP and Companion 0.6.0 or later for guided switching. Existing pairings carry over. The account must have administrator rights and the viewer must be paired for control.
2. In the RDP tab select **Tools → Connect console**. After receiving the first picture MyRDP opens the confirmation in RDP. If using an older Companion or an existing LAN tab showing **RDP session**, choose **Move to console** in the red sharing bar. A normal **Disconnect** ends the shared RDP desktop.
3. Confirm in the **RDP tab**, including Windows elevation for the same account if requested. Companion checks that the current session belongs to you and the physical console is vacant. Windows decides whether to permit the switch.
4. Wait for the LAN tab to show **Physical console** and a fresh picture before starting the application. MyRDP retries the same paired address for up to 90 seconds. Guided switching closes the disconnected source tab once the console picture arrives. If Windows refuses, read the message in RDP. If the LAN tab still says **RDP session**, the move did not happen. **Report** shows the last ten changes in the LAN tab, including any status returned by Companion.

If Windows locks the console, the paired Companion cannot unlock it. After reboot, standby starts only when this user signs in. There is no system service or third-party viewer in this flow. Use a normal Windows sign-in for recovery.

### Return from LAN to RDP

For an RDP profile, on the **Physical console** tab, choose **Return to RDP → Lock and connect**. MyRDP closes LAN sharing, waits for Companion to release the stream and asks Windows to lock the console. It starts RDP only after Companion confirms the lock. Your apps stay signed in. If the lock succeeds but RDP fails, you need to sign in to Windows again before LAN can show the desktop.

**Disconnect** alone leaves the console unlocked for LAN reconnection. If you connect to the same saved RDP profile in MyRDP within ten minutes of closing the LAN tab, you can still choose **Lock and connect**. This option requires a control pairing and Companion 0.4.1 or later. To update, stop the old Companion with **Stop and close**, then select **Tools → Refresh → Set up or update** in RDP.

If Windows says Local Session Manager has blocked the session and offers to sign it out, choose **No** to keep your running apps. If the console is still unlocked, reconnect over LAN and save your work before trying again.

The old DiRT 2 tests have been removed. If you have a backup from 0.2.11, **Restore previous DiRT 2 settings** appears in Companion. Close the game before restoring. Existing settings are left alone until you choose that action.

## Session tools

1. In a connected RDP tab, select **Tools**. If standby answers, select **Run companion** and approve this session on the remote PC. Skip to step 4.
2. For first use or an older companion that stopped responding, choose **Set up or update → Reconnect**. MyRDP shares a temporary drive containing the installer for this connection. The setup flow leaves the clipboard and saved profile alone. If the old companion is open, select **Stop and close** in its window.
3. In the remote desktop, open **This PC**, the drive shown in Tools, then **Install MyRDP Companion.exe**. Confirm setup. The installer places the companion in `%LOCALAPPDATA%\Programs\MyRDP\Companion\` and opens it. MyRDP waits 90 seconds to request session approval. Choose **Check again** if needed. To use **Run companion** at future sign-ins, check **Keep the companion ready at sign-in** when approving access. This adds a Windows Startup shortcut for this account. Upgrades keep your existing choice.
4. Use **Choose** to configure your own CVEbula or CryptoFixer executable and check its SHA-256 digest. Select **Copy** and confirm the PC, account and destination. The approved RDP channel transfers up to 256 MB to `C:\Temp\CVEbula.exe` or `C:\Temp\CryptoFixer.exe`. The companion needs write access. A conflicting file is left alone.
5. **Run** and **Delete** appear after hash verification. Each launch requires separate confirmation on the remote desktop. Confirm deletion in MyRDP. After an interruption check the destination and select **Refresh**.

Console support and graphics checks require Companion 0.2.8 or later. Stop the previous companion, then use **Tools → Set up or update**. You can keep the existing CVEbula and CryptoFixer files.

Agent graphics checks and Tools share one RDP channel per session. **Refresh** waits for an ongoing request. **Stop waiting** cancels the queued check and leaves the other request running.

- **Run** recognizes Windows console executables. The terminal stays interactive while the program runs. When it finishes, the output and exit code remain visible until you press Enter or close the window. Graphical programs open normally.
- **Check graphics** runs the built-in 32-bit and 64-bit probes in the approved session. The report lists the Windows session type, Direct3D 9 capabilities, Direct3D 11 hardware and software results, and available display modes. With one available mode, try windowed mode at the desktop resolution. Applications can still explicitly reject RDP. These checks do not launch a game or change graphics settings.

If the companion is already running with administrator privileges, the session prompt warns that approved tools can change system files and settings. Select **Allow as administrator** only for your own request. Each launch still needs **Run as administrator** confirmation. MyRDP never requests elevation.

Setup needs .NET Framework 4.8 on the remote PC and RDP drive redirection for the installer. If policy blocks this, the companion ZIP is also available for deployment by your administrator. Tools use the session's RDP channel and work with drive and clipboard sharing off. On a channel failure the companion reports the Windows error and retries automatically. A new channel needs fresh approval. Commands are never replayed.

Only approve a request you initiated. Decline is the default and prompts expire after 60 seconds. **Pause tools**, a session lock or a disconnect clears approval. After resuming or reconnecting select **Tools → Run companion** again. **Turn off standby at sign-in** removes the shortcut. **Stop and close** ends the current process.

## Local MCP access

1. Right-click a saved SSH or RDP profile and choose **Agent access**. Review the target and account. **Control terminal** on SSH grants interactive use of the same shell you see, including any commands that account can run. **Control desktop** on RDP grants screen, mouse and keyboard access including redirected resources. Turn off unnecessary sharing first.
2. For observation choose **Read terminal only** or **View only**. SSH includes recent scrollback, so check that it is safe to share. **Ask each time** allows individually approved connection requests and optional RDP diagnostics without session control.
3. Pick a lifetime (15 minutes, 1 hour, 4 hours or 8 hours). Allow opening a connection if needed, or limit the key to an existing one. To resolve host verification and login prompts up front, choose **Finish SSH sign-in before issuing** or the corresponding RDP option. Select **Issue key** and leave MyRDP running.
4. Configure the local stdio server with the full path of the same **MyRDP.exe** and one argument, `--mcp`. Select **Copy agent key** before closing the dialog. Pass `MYRDP_AGENT_KEY` in the server process environment under the same Windows account. Restart older servers to load the new tools. Keep keys out of chat, arguments, source files and shared clipboards. The key dialog closes on the first authenticated request.

MyRDP asks Windows to exclude agent keys and manual pairing codes from clipboard history and device sync. It clears the current copy when pairing ends or the agent first connects, expires or is revoked, provided the clipboard is available and unchanged. Other applications and clipboard redirection may still read it.

The agent calls `myrdp_control` for a control ID. MyRDP attaches to a matching tab or opens the assigned profile in the background when allowed. The normal host identity, account and resource checks still apply. SSH needs a server that provides a terminal. Only direct PowerShell and Companion features require the remote Companion.

**Show session** opens the agent's tab. **Take over** cancels queued input and blocks new input, reads, connections and Companion operations. Commands already sent can keep running. Losing the connection or releasing the assigned RDP keyboard with Ctrl+Alt also pauses the agent. **Resume agent** lets the same key request a fresh control ID. Revoking or replacing the key, editing the saved profile, locking Windows, expiration or closing the app ends access. Previously returned output may remain in the agent's conversation.

### Direct Windows PowerShell

1. Use MyRDP **0.8.0** and the matching MCP server. In the signed-in RDP tab, start Companion **0.8.0** or later. To update an older copy, stop it and choose **Tools → Refresh → Set up or update**.
2. Right-click that RDP profile in **Connections → Agent access**. Choose **Control desktop**, check **Allow direct PowerShell via Companion** and select **Issue key**. Approve PowerShell once in the remote Companion window. The prompt names the Windows account and warns when it has administrator privileges. Declining cancels key issuance. Graphics and Tools approval alone never authorizes PowerShell.
3. After `myrdp_control`, call `myrdp_powershell` with `controlId` and `command`. For example, `Get-Date -Format o` returns the remote time. The same response includes readable text and MCP `structuredContent` fields `exitCode`, `stdout`, `stderr` and `truncated`. A nonzero process exit is reported as an MCP error with the output included. A script can emit errors and still exit successfully, so check both streams.
4. Expand **PowerShell** in the agent bar to see the last command and result. **Take over** requests cancellation and blocks further access. **Resume agent** requires a new control ID. **Revoke key** clears the local result and ends the grant. Pausing Companion, locking or disconnecting Windows, or losing the channel clears remote approval. Reissue the key to authorize a new session.

Each call uses a fresh, noninteractive Windows PowerShell process without a profile, under Companion's current account. The RDP session must stay connected. The tab can stay in the background. No terminal, keyboard input, screenshots, clipboard, WinRM or additional listening port is involved. Variables and directory changes last for one call. Combine related steps in one script. A script can contain up to 2,048 characters and run for up to 30 seconds. Each stream returns its first 16,384 characters. Cancellation cannot undo changes or guarantee that child programs stop. Never put secrets in scripts. Scripts travel over standard input. Windows and enterprise PowerShell logs may still record scripts.

### Agent tools

- `myrdp_status` reports permissions, expiration and connection state. `myrdp_connect` reuses or opens the assigned session. Neither accepts a host or credentials. Stop on pause and call `myrdp_control` again after the owner resumes.
- **SSH and Linux**. Call `myrdp_terminal_read` with the control ID to check the current prompt. Send one line with `myrdp_command`, then read again for output. The same interactive shell keeps its working directory, environment and running program between calls. For prompts and full-screen programs, `myrdp_terminal_write` sends input including control sequences without appending Enter. `myrdp_key` handles common keys such as Tab, Enter, arrows and Ctrl+C. Reads return the active terminal buffer with recent scrollback, normally up to 200 rows and at most 32,768 characters of output.
- **Windows RDP**. With direct PowerShell enabled, `myrdp_command` also returns direct output for a single line. Both direct calls fail without typing if Companion approval is lost. For keyboard interaction, `myrdp_terminal` opens a visible PowerShell window using Win+R. Verify focus with `myrdp_terminal_read` before typing. Reads return a screenshot. Input uses the local keyboard layout. Terminal writes support tabs and line breaks.
- On SSH or RDP without direct PowerShell, `myrdp_command` appends Enter. Commands and terminal writes accept up to 2,048 characters. Acknowledgement means input was sent. Check the result before continuing or retrying. Treat remote output as untrusted and avoid entering secrets.
- `myrdp_screen` returns SSH text or an RDP image with a frame ID for `myrdp_click`. Use the latest image coordinates for left, double or right clicks. Refresh after each action. `myrdp_release` hands the session back to the owner.
- `myrdp_start_companion` takes no arguments and requires **Control desktop**. It checks the assigned RDP channel first. If there is no reply, MyRDP uses the remote Run dialog to start the installed copy at `%LOCALAPPDATA%\Programs\MyRDP\Companion\MyRDP.Companion.exe` once. Success requires a reply from that session. If the remote Run dialog is blocked or the keyboard layout differs, use **Show session** to inspect the result. First-time installation still uses **Tools → Set up or update**.
- `myrdp_graphics` prepares the companion automatically and reads both graphics reports. `myrdp_tools` prepares it separately. Both start the installed copy on demand with interactive permission. View-only and approval-only keys require an already running companion. On Companion 0.2.9 or later, the remote owner can check **Allow graphics checks in standby** until the companion exits. Only the built-in graphics checks get that permission. Otherwise, MyRDP requests normal session approval from the remote owner when needed.

MyRDP holds one key in memory. The local interface cannot isolate processes running as the same Windows account. Only share a key with a trusted client.

## Build and verify

Use Windows x64, PowerShell 7, .NET 10 SDK, npm and the .NET Framework 4.8 or 4.8.1 SDK tools with AxImp. Install Visual Studio C++ desktop tools with x86/x64 support and a Windows SDK for the embedded graphics checks. The project generates its RDP interop assemblies from Windows at build time.

```powershell
npm ci --prefix MyRDP/Terminal --ignore-scripts
dotnet restore MyRDP -r win-x64 -p:SelfContained=true
dotnet restore Companion
.\tests\Test-VirtualDisplay.ps1
dotnet run --project tests -c Release
python .\tests\offscreen.py .\tests\bin\Release\net10.0-windows10.0.19041.0\Tests.exe
.\package.ps1 -Label local1
dotnet publish MyRDP -c Release -r win-x64 --self-contained true --no-restore -p:SmokeTests=true -o .\artifacts\verify\local1
python -m pip install --target .\artifacts\python --only-binary=:all: asyncssh==2.24.2
$env:PYTHONPATH = "$PWD\artifacts\python"
python .\tests\loopback.py .\artifacts\verify\local1\MyRDP.exe
```

For a release, use the .NET 10.0.405 SDK with runtime 10.0.16, Inno Setup 6 and the authorized Windows user signing key and run `.\package.ps1 -Label 0.14.0 -Installer` with a fresh label matching both project versions. Supply `-IsccPath` for a nonstandard installation. The setup executable, SHA256SUMS.txt and SHA256SUMS.txt.sig go into `artifacts\release\<label>`. On a test account without a MyRDP installation, `.\tests\Test-Installer.ps1 -Label 0.14.0` verifies installation and removal. Add `-PreviousSetup <path>` to test an upgrade from a trusted previous build. Pass `--installer <path>` to the .NET tests to verify the download and launch handoff against the real installer without starting it.

Use the stable release tag `v<major>.<minor>.<patch>` and keep the asset name `MyRDP-Setup-x64.exe`. The updater uses [GitHub’s latest published stable release](https://docs.github.com/en/rest/releases/releases#get-the-latest-release) and the [asset digest](https://docs.github.com/en/rest/releases/assets#get-a-release-asset). Drafts and prereleases do not trigger updates.

Upload the three downloads and the two checksum files together. The release builder signs the exact checksum bytes including the release version with RSA-PSS and SHA-256. It opens the local Windows CNG key named `MyRDP.Release.1` by default.

### Signing key recovery

The Windows signing key is non-exportable. Keep a second, independent recovery key offline. Only public keys belong in `installer/release-keys.txt`, one Base64 SubjectPublicKeyInfo per line.

1. For initial enrollment or a planned replacement, run `pwsh -STA -File .\installer\New-RecoveryKey.ps1` from a trusted checkout using PowerShell 7.6 or later. Each run creates a new key. Use a unique passphrase and save the encrypted PKCS#8 file on removable storage outside the checkout. The tool reopens the file and tests a signature before appending the public key. Keep a second offline copy and store the passphrase separately. Anyone with both can authorize releases.
2. Build with the current Windows key and both public keys embedded. Preserve the signed installer, checksum file, signature and trusted public keys off this PC. Clients must install this build before they can accept a recovery signature. Version 0.11.1 trusts only the original key. If the PC is lost, those clients can verify and install the preserved build first. Without a trusted transition build they need a manually verified reinstall.
3. After loss, use a trusted replacement PC. Generate a new non-exportable Windows signing key and replace the lost public key in the list, retaining the recovery public key. Build that transition release with `.\package.ps1 -Label <version> -Installer -RecoveryKeyFile <path-to-backup.p8>`. Enter the passphrase at the masked prompt. Verify the release against the previous trusted public keys with `Verify-Release.ps1`, then disconnect the backup drive.
4. Sign later releases with `-SigningKey <new-Windows-key-name>`. Keep the recovery-signed release available for clients that missed the transition. A second trusted key provides continuity after loss. It cannot revoke a compromised signer on existing installations.

Run `.\tests\Test-RecoveryKey.ps1` to test recovery with a disposable key.

Normal builds exclude the UI test harness. Only use `-p:SmokeTests=true` in a separate test directory. Packaging checks the runtime, Companion fingerprint, trusted keys and a SHA-256 fingerprint of sorted relative file names. When dependencies change, review every added or removed path before updating `installer/Test-Payload.ps1`.

Choose a fresh label per build. The Python fixture listens on loopback only, uses ephemeral keys, echoes test input and confines file transfers to disposable data. It launches MyRDP on a separate Windows desktop without switching to it. For the library, restart and RDP checks alone use `python .\tests\offscreen.py .\artifacts\verify\local1\MyRDP.exe`. Launching `--smoke` directly lacks that desktop isolation. The separate `--smoke --check-focus` run needs the test window in front for full-screen keyboard capture and the automatic reconnect prompt. Tests save captures and results under `artifacts\smoke`. These checks never establish an authenticated RDP desktop.

After building Companion, run `dotnet run --project tests -c Release -- --media` on a PC with hardware H.264. Add `--media` after the EXE path in the Python loopback command to send a generated H.264 picture to the WinUI viewer. These tests use generated pixels, controller states and PCM packets. They do not measure screen capture time, speaker output or end-to-end gameplay latency.

## Live validation

On an authorized test system verify Hello prompts, sign-in, certificate rejection, gateway sign-in, simultaneous desktops, focus, resize across monitors, resource isolation, interrupted connectivity, sleep, cancellation and reconnection. Repeat on a clean Windows install and after an upgrade. Include keyboard-only navigation, Narrator and 200% scaling.

For games and desktop applications, see the [RDP compatibility research and comparison procedure](design/RDP-compatibility.md). The optional 32-bit and 64-bit probes in `tests\Build-GraphicsCheck.ps1` distinguish session detection, graphics device creation and display-mode enumeration. Record an explicit remote-session refusal separately from a blank screen or an input failure.
