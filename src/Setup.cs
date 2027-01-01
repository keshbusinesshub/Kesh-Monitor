// Installer for the admin software. KeshAdminSetup.exe is the same program as KeshServer.exe under another name.
using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Windows.Forms;
using Microsoft.Win32;

namespace Kesh
{
    static class AdminInstaller
    {
        const string AppKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\KeshMonitorAdmin";
        const string Link = "Kesh Monitor Admin.lnk";
        static readonly string Dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Kesh Monitor Admin");
        public static readonly string Exe = Path.Combine(Dir, "KeshServer.exe");
        static string Menu { get { return Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms); } }
        static string Desktop { get { return Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory); } }

        public static bool IsSetup
        {
            get { return Path.GetFileName(Application.ExecutablePath).IndexOf("setup", StringComparison.OrdinalIgnoreCase) >= 0; }
        }

        // Starts this program again with administrator permission. false = refused or failed.
        public static bool Elevate(string args)
        {
            try
            {
                ProcessStartInfo p = new ProcessStartInfo(Application.ExecutablePath, args);
                p.UseShellExecute = true;
                p.Verb = "runas";
                using (Process c = Process.Start(p)) { c.WaitForExit(); return c.ExitCode == 0; }
            }
            catch (System.ComponentModel.Win32Exception) { return false; } // "No" in the Windows question
        }

        // Runs with administrator permission.
        public static int Install(bool desktop, bool firewall)
        {
            Copy(Application.ExecutablePath, Dir, Menu, desktop ? Desktop : null, Registry.LocalMachine);
            if (firewall && Firewall.Apply(Exe) != 0)
                MessageBox.Show("The program is installed, but the firewall rule was not added. Team PCs may not be able to connect.\n\n" +
                    "Use Settings > Allow through firewall in the admin panel.", "Kesh Monitor", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return 0;
        }

        public static void Copy(string from, string dir, string menu, string desktop, RegistryKey root)
        {
            string exe = Path.Combine(dir, "KeshServer.exe");
            Directory.CreateDirectory(dir);
            File.Copy(from, exe, true);
            Shortcut(Path.Combine(menu, Link), exe);
            if (desktop != null) Shortcut(Path.Combine(desktop, Link), exe);
            using (RegistryKey k = root.CreateSubKey(AppKey))
            {
                k.SetValue("DisplayName", "Kesh Monitor Admin");
                k.SetValue("Publisher", "Kesh Security");
                k.SetValue("DisplayVersion", Assembly.GetExecutingAssembly().GetName().Version.ToString(3));
                k.SetValue("DisplayIcon", exe);
                k.SetValue("InstallLocation", dir);
                k.SetValue("UninstallString", "\"" + exe + "\" /uninstall");
                k.SetValue("NoModify", 1);
                k.SetValue("NoRepair", 1);
            }
        }

        static void Shortcut(string file, string exe)
        {
            dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell", true));
            dynamic s = shell.CreateShortcut(file);
            s.TargetPath = exe;
            s.WorkingDirectory = Path.GetDirectoryName(exe);
            s.Description = "Kesh Security live monitor";
            s.Save();
        }

        public static int AskUninstall()
        {
            if (MessageBox.Show("Remove Kesh Monitor Admin from this PC?\n\n" +
                "Accounts, messages and the keys for your team PCs are kept, so you can install it again later.",
                "Kesh Monitor", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return 0;
            if (PanelOpen()) { MessageBox.Show("Close the admin panel first, then try again.", "Kesh Monitor"); return 1; }
            return Elevate("/remove") ? 0 : 1;
        }

        // Runs with administrator permission.
        public static int Uninstall()
        {
            Firewall.Remove(Exe);
            Remove(Menu, Desktop, Registry.LocalMachine);
            // This program cannot delete itself while running, so a short command does it just after it ends.
            ProcessStartInfo p = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"),
                "/c ping -n 4 127.0.0.1 >nul & del /q \"" + Exe + "\" & rmdir \"" + Dir + "\"");
            p.CreateNoWindow = true;
            p.UseShellExecute = false;
            p.WorkingDirectory = Environment.SystemDirectory;
            Process.Start(p);
            return 0;
        }

        public static void Remove(string menu, string desktop, RegistryKey root)
        {
            foreach (string d in new string[] { menu, desktop }) File.Delete(Path.Combine(d, Link));
            root.DeleteSubKeyTree(AppKey, false);
        }

        // Another copy of the panel, from any folder: both would use the same port and data.
        public static bool PanelOpen()
        {
            int me = Process.GetCurrentProcess().Id;
            bool open = false;
            foreach (Process p in Process.GetProcessesByName("KeshServer")) using (p) if (p.Id != me) open = true;
            return open;
        }
    }

    // The one window of the installer: admin user name and password, two options, Install.
    sealed class SetupForm : Form
    {
        readonly Accounts accounts;
        readonly string data;
        readonly bool first;         // no account on this PC yet
        readonly TextBox user = new TextBox(), pass = new TextBox(), again = new TextBox();
        readonly CheckBox desktop, firewall;
        readonly Label error;
        readonly Button ok;
        public Func<string, bool> Run = AdminInstaller.Elevate;
        public Func<bool> PanelOpen = AdminInstaller.PanelOpen;

        public SetupForm(Accounts a, string dataDir)
        {
            accounts = a;
            data = dataDir;
            first = !a.Exists;
            Text = "Kesh Monitor Admin setup";
            Icon = Theme.AppIcon;
            Font = new Font("Segoe UI", 10f);
            BackColor = Theme.Panel;
            ForeColor = Theme.Text;
            AutoScaleMode = AutoScaleMode.None;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;

            int width = Theme.Px(360);
            TableLayoutPanel t = new TableLayoutPanel();
            t.ColumnCount = 1;
            t.AutoSize = true;
            t.Padding = new Padding(Theme.Px(36), Theme.Px(26), Theme.Px(36), Theme.Px(28));
            PictureBox mark = new PictureBox();
            mark.Image = Theme.Mark(Theme.Px(48));
            mark.SizeMode = PictureBoxSizeMode.AutoSize;
            t.Controls.Add(mark);
            t.Controls.Add(LoginForm.MakeLabel("Install Kesh Monitor Admin", new Font("Segoe UI Semibold", 16f), Theme.Text, Theme.Px(12), width));
            t.Controls.Add(LoginForm.MakeLabel(first
                ? "Choose the user name and password for the admin panel. You need them each time you open it."
                : "This PC already has admin accounts. They stay as they are: sign in with your present user name and password.",
                Font, Theme.Soft, Theme.Px(4), width));
            if (first)
            {
                LoginForm.Field(t, "Admin user name", user, false, width);
                LoginForm.Field(t, "Password (at least " + Accounts.MinPassword + " characters)", pass, true, width);
                LoginForm.Field(t, "Repeat the password", again, true, width);
            }
            firewall = Option(t, "Let team PCs on the local network connect (firewall)", Theme.Px(18), width);
            desktop = Option(t, "Put a shortcut on the desktop", Theme.Px(4), width);
            error = LoginForm.MakeLabel("", Font, Theme.Bad, Theme.Px(12), width);
            error.Visible = false;
            t.Controls.Add(error);
            ok = Theme.MakeButton("Install", Theme.Blue);
            ok.AutoSize = false;
            ok.Size = new Size(width, Theme.Px(40));
            ok.Margin = new Padding(0, Theme.Px(18), 0, 0);
            ok.Click += delegate { Go(); };
            t.Controls.Add(ok);
            AcceptButton = ok;
            Controls.Add(t);
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
        }

        static CheckBox Option(TableLayoutPanel t, string text, int top, int width)
        {
            CheckBox c = new CheckBox();
            c.Text = text;
            c.Checked = true;
            c.AutoSize = true;
            c.MaximumSize = new Size(width, 0);
            c.Margin = new Padding(0, top, 0, 0);
            t.Controls.Add(c);
            return c;
        }

        void Fail(string text, Control at)
        {
            error.Text = text;
            error.Visible = true;
            if (at != null) at.Focus();
        }

        void Go()
        {
            error.Visible = false;
            if (first)
            {
                // Checked before anything is installed
                if (user.Text.Trim().Length == 0) { Fail("Enter a user name.", user); return; }
                if (pass.Text.Length < Accounts.MinPassword) { Fail("Use at least " + Accounts.MinPassword + " characters for the password.", pass); return; }
                if (pass.Text != again.Text) { Fail("The two passwords are not the same.", again); return; }
            }
            if (PanelOpen()) { Fail("The admin panel is open. Close it, then click Install again.", null); return; }
            ok.Enabled = false;
            Cursor = Cursors.WaitCursor;
            try
            {
                // The password is never handed to the other process: only the two options are.
                if (!Run("/install" + (desktop.Checked ? " /desktop" : "") + (firewall.Checked ? " /openfirewall" : "")))
                {
                    Fail("Not installed. Windows needs administrator permission for this.", null);
                    return;
                }
                if (firewall.Checked) File.WriteAllText(Path.Combine(data, "firewall.done"), "1");
                if (first)
                {
                    try
                    {
                        Session s = accounts.CreateFirst(user.Text, pass.Text);
                        Activity.Write(s.Name, "Created the first account during setup");
                        if (s.Key != null) s.Key.Dispose();
                    }
                    catch (Exception ex)
                    {
                        MessageBox.Show(this, "The program is installed, but the account could not be saved. You can create it when the panel opens.\n\n" + ex.Message,
                            "Kesh Monitor", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    }
                }
                DialogResult = DialogResult.OK;
            }
            catch (Exception ex) { Fail(ex.Message, null); }
            finally { ok.Enabled = true; Cursor = Cursors.Default; }
        }
    }
}
