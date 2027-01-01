// Sign-in window: first-run account creation, sign-in and password change.
using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Forms;

namespace Kesh
{
    enum LoginMode { SignIn, Create, Change }

    sealed class LoginForm : Form
    {
        static int failures;
        static readonly Stopwatch sinceFailure = new Stopwatch();
        readonly Accounts accounts;
        public Session Session;
        readonly LoginMode mode;
        readonly TextBox user = new TextBox(), current = new TextBox(), pass = new TextBox(), again = new TextBox();
        readonly Label error = new Label();

        public LoginForm(Accounts a, LoginMode m, Session now = null)
        {
            accounts = a; mode = m; Session = now;
            Text = "Kesh Security";
            Icon = Theme.AppIcon;
            Font = new Font("Segoe UI", 10f);
            BackColor = Theme.Panel;
            ForeColor = Theme.Text;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = mode != LoginMode.Change;
            ShowInTaskbar = mode != LoginMode.Change;
            StartPosition = mode == LoginMode.Change ? FormStartPosition.CenterParent : FormStartPosition.CenterScreen;

            int width = Theme.Px(320);
            TableLayoutPanel t = new TableLayoutPanel();
            t.ColumnCount = 1;
            t.AutoSize = true;
            t.Padding = new Padding(Theme.Px(36), Theme.Px(30), Theme.Px(36), Theme.Px(30));

            PictureBox mark = new PictureBox();
            mark.Image = Theme.Mark(Theme.Px(48));
            mark.SizeMode = PictureBoxSizeMode.AutoSize;
            t.Controls.Add(mark);
            string head = mode == LoginMode.Create ? "Create the admin account" : mode == LoginMode.Change ? "Change password" : "Sign in";
            string sub = mode == LoginMode.Create ? "You will use this to open the monitor from now on."
                : mode == LoginMode.Change ? "Enter the current password, then the new one."
                : "Kesh Security live monitor";
            t.Controls.Add(MakeLabel(head, new Font("Segoe UI Semibold", 16f), Theme.Text, Theme.Px(14), width));
            t.Controls.Add(MakeLabel(sub, Font, Theme.Soft, Theme.Px(2), width));

            if (mode != LoginMode.Change) Field(t, "User name", user, false, width);
            if (mode == LoginMode.Change) Field(t, "Current password", current, true, width);
            Field(t, mode == LoginMode.SignIn ? "Password" : "New password (at least " + Accounts.MinPassword + " characters)", pass, true, width);
            if (mode != LoginMode.SignIn) Field(t, "Repeat the password", again, true, width);

            error.AutoSize = true;
            error.MaximumSize = new Size(width, 0);
            error.ForeColor = Theme.Bad;
            error.Margin = new Padding(0, Theme.Px(12), 0, 0);
            error.Visible = false;
            t.Controls.Add(error);

            Button ok = Theme.MakeButton(mode == LoginMode.Create ? "Create account" : mode == LoginMode.Change ? "Change password" : "Sign in", Theme.Blue);
            ok.AutoSize = false;
            ok.Size = new Size(width, Theme.Px(40));
            ok.Margin = new Padding(0, Theme.Px(18), 0, 0);
            ok.Click += delegate { Submit(); };
            t.Controls.Add(ok);
            AcceptButton = ok;
            Controls.Add(t);
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            Activate();
            (mode == LoginMode.Change ? current : user).Focus();
        }

        internal static Label MakeLabel(string text, Font font, Color color, int top, int width)
        {
            Label l = new Label();
            l.Text = text;
            l.Font = font;
            l.ForeColor = color;
            l.AutoSize = true;
            l.MaximumSize = new Size(width, 0);
            l.Margin = new Padding(0, top, 0, 0);
            return l;
        }

        internal static void Field(TableLayoutPanel t, string label, TextBox box, bool secret, int width)
        {
            t.Controls.Add(MakeLabel(label, new Font("Segoe UI", 10f), Theme.Soft, Theme.Px(16), width));
            box.Font = new Font("Segoe UI", 12f);
            box.BackColor = Theme.Back;
            box.ForeColor = Theme.Text;
            box.BorderStyle = BorderStyle.FixedSingle;
            box.Width = width;
            box.MaxLength = 128;
            box.UseSystemPasswordChar = secret;
            box.AccessibleName = label;
            box.Margin = new Padding(0, Theme.Px(4), 0, 0);
            t.Controls.Add(box);
        }

        void Fail(string text)
        {
            error.Text = text;
            error.Visible = true;
        }

        void Submit()
        {
            // Several wrong tries in a row: wait before trying again.
            if (mode != LoginMode.Create && failures >= 5 && sinceFailure.Elapsed.TotalSeconds < 30)
            {
                Fail("Too many wrong tries. Wait " + (30 - (int)sinceFailure.Elapsed.TotalSeconds) + " seconds and try again.");
                return;
            }
            if (mode != LoginMode.Create)
            {
                Cursor = Cursors.WaitCursor;
                Session s;
                try { s = accounts.SignIn(mode == LoginMode.SignIn ? user.Text : Session.Name, mode == LoginMode.SignIn ? pass.Text : current.Text); }
                catch (Exception ex) { Cursor = Cursors.Default; Fail(ex.Message); return; }
                bool ok = s != null;
                if (ok && mode == LoginMode.SignIn) Session = s;
                Cursor = Cursors.Default;
                if (!ok)
                {
                    failures++;
                    sinceFailure.Restart();
                    Activity.Write(mode == LoginMode.SignIn ? user.Text.Trim() : Session.Name, "Wrong password");
                    TextBox box = mode == LoginMode.SignIn ? pass : current;
                    box.Clear();
                    box.Focus();
                    Fail(mode == LoginMode.SignIn ? "Wrong user name or password." : "The current password is wrong.");
                    return;
                }
                failures = 0;
            }
            if (mode != LoginMode.SignIn)
            {
                string name = mode == LoginMode.Create ? user.Text.Trim() : Session.Name;
                if (name.Length == 0) { Fail("Enter a user name."); user.Focus(); return; }
                if (pass.Text.Length < Accounts.MinPassword) { Fail("Use at least " + Accounts.MinPassword + " characters."); pass.Focus(); return; }
                if (pass.Text != again.Text) { Fail("The two passwords are not the same."); again.Focus(); return; }
                try
                {
                    if (mode == LoginMode.Create) Session = accounts.CreateFirst(name, pass.Text);
                    else accounts.ChangeOwnPassword(Session, pass.Text);
                }
                catch (Exception ex) { Fail("Could not save the account. " + ex.Message); return; }
            }
            Activity.Write(Session.Name, mode == LoginMode.Change ? "Changed own password" : "Signed in (" + Session.Role + ")");
            DialogResult = DialogResult.OK;
        }
    }
}
