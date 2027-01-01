# Kesh Monitor

Live screen monitoring, messages and updates for the team, over the office network (LAN) only.

- **Server (admin PC):** `dist\KeshServer.exe`. Admin sign-in, then a CCTV-style wall with every desktop; click one for the single view.
- **Client (team PCs):** `KeshClient.exe`. Shows "Your screen is being monitored by Kesh Security" at the bottom left and sends the screen to the admin PC. The **Messages** button beside the notice opens messages with the admin and the other team PCs.

Runs on Windows 10 and 11 with nothing else to install.

## Set up

1. On the admin PC, run `dist\KeshAdminSetup.exe`. Choose the admin user name and password, leave the firewall option ticked and click **Install**. Windows asks for administrator permission, then the panel opens.
2. Click **Create client setup** and choose a USB drive or shared folder.
3. On each team PC, open the `Kesh Client Setup` folder, run `KeshClient.exe` and click **OK**. Windows asks for administrator permission.
4. The PC appears on the admin screen by itself. It starts again at every sign-in.

### Install on many PCs with Windows Server

`Kesh Client Setup` also holds `KeshMonitorClient.msi`. It has your server settings inside, so the one file is enough, and it installs with no questions (64-bit Windows).

1. Put the `.msi` in a shared folder that **Domain Computers** can read. Use a network path such as `\\server\share\KeshMonitorClient.msi`, not a drive letter. Do not give everyone access: the file holds the key that lets a PC join.
2. In **Group Policy Management**, create a policy for the computers and edit it: **Computer Configuration > Policies > Software Settings > Software installation > New > Package**. Choose the `.msi` by its network path, then **Assigned**.
3. Restart the PCs. Windows installs the client before sign-in; some PCs need a second restart.

- Other tools can run `msiexec /i KeshMonitorClient.msi /qn` as administrator.
- To update, create a new client setup and add the new `.msi` to the policy in the same way. It replaces the old client, also one that was installed with `KeshClient.exe`.
- A silent install does not show the explanation that `KeshClient.exe` shows, so tell the team first. The notice on the screen is always there.

**About the admin setup**

- It installs for the Windows user who runs it. Accounts belong to that Windows user.
- To update, close the panel and run the new `KeshAdminSetup.exe`. Accounts, messages and team PCs are kept, so it does not ask for a password again and cannot be used to reset one.
- To remove it: Windows Settings > Apps > Kesh Monitor Admin > Uninstall. Accounts and keys stay on the PC.
- `KeshServer.exe` also runs without installing. It then asks for the first account when it opens. If you move it, use **Settings > Allow through firewall** once. Use only one copy at a time.

## Use

- **Wall:** all desktops fit in one view, with no scrolling. **Hide offline** leaves out PCs that are off.
- **Single view:** click a desktop. **Previous** / **Next** or the arrow keys change PC; **Esc** or **Back to all screens** returns to the wall.
- **Full screen:** F11 on the wall or the single view.
- **PCs with several screens:** each screen has its own tile on the wall, named "Screen 1", "Screen 2" and so on. Click one to see it alone. At the top of the single view you can switch screens or choose **All its screens**. Clients older than version 1.5 show all screens as one wide picture.
- **Lock** hides the panel until the admin signs in again. **Settings > Change password** changes the password.
- The dot on the client's notice is red when connected to the admin PC and grey when not.
- To remove the client: Windows Settings > Apps > Kesh Monitor Client > Uninstall.

## Messages and attachments

- **Admin:** click **Messages**, choose a PC or **All PCs**, write and click **Send**. New messages show as a number on the button and on that PC in the wall.
- **Team PC:** click **Messages** beside the notice, then choose the admin, a group or a team PC on the left. A Windows pop-up and a blue button show new messages.
- **Enter** sends, **Shift+Enter** starts a new line. Add files with **Attach files** or by dragging them in, up to 200 MB each. Zip a folder to send it.
- If the other PC is off, the message waits and goes when both are connected again. Keep the original file in place until it says **Delivered**.
- Received files are saved in `Downloads\Kesh Monitor` (one folder per PC; files from the admin go straight in it). Click a file to show it in its folder; files never open by themselves. Only open files you expect.
- **Groups:** every team PC is in **All team PCs** automatically (PCs not seen for 30 days are left out until they connect again). Make your own under **Settings > Chat groups** on the admin panel: name it, tick the PCs, **Create group**. Only the admin can change groups.
- In a group, everyone in it sees each message and who wrote it. A PC added later does not get earlier messages.
- **Between team PCs:** messages pass through the admin PC, so the admin panel must be open. The panel does not show these chats. Messages and files for a PC that is off wait on the admin PC and are deleted there once delivered. Waiting text is encrypted; waiting files are not.
- Between team PCs, **Sent** means the admin PC has the message and passes it on. You get a note if the other PC cannot save it.
- Message history is kept on each PC, encrypted for that Windows user.
- PCs with an older client still show on the wall but need the new client setup to chat with other team PCs and in groups. Run it over the old one; no uninstall needed.

## Accounts and roles

An Administrator adds, changes and deletes accounts under **Settings > Panel accounts**.

| Role | Can do |
| --- | --- |
| Monitor | Watch screens, use messages |
| System | Monitor, plus Windows and software updates, restarts, client setup, firewall |
| Administrator | System, plus accounts, chat groups and the activity log |

- The account from before version 1.4 is now an Administrator. There is always at least one.
- **Settings > Activity log** shows sign-ins, wrong passwords, account changes, client setups and every update order, with the account name.
- To switch account, click **Lock** and sign in as the other one.

## Windows and software updates

Each team PC needs a client setup created **after** the first Administrator sign-in to version 1.4. It adds the Windows service "Kesh Monitor Update Service". Updates work while the admin panel is open, also when nobody is signed in on the team PC.

1. Click **Updates** and tick the PCs.
2. **Check for Windows updates**, untick any you do not want, then **Install Windows updates**. The PC's own Windows Update downloads them, so that PC needs internet or a local update server for this. Kesh Monitor itself never uses the internet.
3. **Install a file** sends an `.msi`, `.msp`, `.msu` or `.exe` from the admin PC over the LAN and installs it silently. This also works for PCs without internet. An `.exe` needs its maker's silent switches, such as `/S`.
4. PCs never restart by themselves. If **Restart** says Needed, use **Restart**: people get 10 minutes' notice, and **Cancel restart** stops it.

- **Installed software** shows the programs and versions on each PC. It does not know whether a newer version exists.
- Files run with full rights on the team PC. Only send installers from a maker you trust, and try them on one PC first.
- Update orders are signed with a key that is locked with the System and Administrator passwords. Team PCs refuse anything not signed for them.

## Keep in mind

- **Forgotten password:** close the server, an Administrator can set a new password for any other account. If no Administrator can sign in, close the server, delete `%LOCALAPPDATA%\KeshMonitorServer\accounts.dat` and open it again to create a new account. Updates then need a new client setup on every PC, because the update key is lost. Leave the other files there, or nothing will connect. Anyone using the same Windows account can do this too, so also protect the admin PC with a Windows password.
- Keep the `Kesh Client Setup` folder private. Its `client.cfg` holds the key that lets a PC join.
- Client setups belong to one server, for one Windows user on that PC. If you change the admin PC or its Windows user, create a new client setup and install it on every PC again.
- The programs are not code-signed, so Windows SmartScreen may show a warning the first time.
- The lock screen and Windows permission prompts cannot be seen.

## Network and security

- TCP 47800 (pictures, messages, updates) and UDP 47801 (finding the server). Both programs refuse addresses that are not private LAN addresses, and the firewall rule allows the local subnet only. PCs on another subnet or VLAN cannot connect.
- Traffic is encrypted (TLS 1.2). Clients accept only your server's certificate; the server accepts only PCs with your team key.
- Screens are view only: no remote control, no recording, no keyboard logging. The update service can install files and restart the PC, only on a signed order.

## Build

    powershell -ExecutionPolicy Bypass -File build.ps1
