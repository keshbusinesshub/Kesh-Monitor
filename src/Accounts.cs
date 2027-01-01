// Accounts for the admin panel, their roles, and the key that signs update orders.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Forms;

namespace Kesh
{
    enum Role : byte { Monitor = 1, System = 2, Administrator = 3 }

    // Who is signed in now. Key is there only for roles that may install updates.
    sealed class Session
    {
        public string Name;
        public Role Role;
        public RSA Key;
        public bool IsAdmin { get { return Role == Role.Administrator; } }
        public bool MayUpdate { get { return Role >= Role.System; } }
    }

    // Passwords are kept only as salted hashes. The update key is locked with the password of each System and
    // Administrator account, so nobody can install anything on team PCs without one of those passwords,
    // not even by changing files on this PC.
    sealed class Accounts
    {
        sealed class Entry { public string Name, Salt, Hash; public Role Role; public int Rounds; public byte[] Locked = new byte[0]; }

        const int Rounds = 200000;
        public const int MinPassword = 8;
        readonly string dir, file;
        readonly List<Entry> list = new List<Entry>();

        public Accounts(string dataDir)
        {
            dir = dataDir;
            file = Path.Combine(dir, "accounts.dat");
            string old = Path.Combine(dir, "admin.dat");
            if (File.Exists(file))
            {
                BinaryReader r = new BinaryReader(new MemoryStream(Identity.Open(file)));
                if (r.ReadInt32() != 1) throw new InvalidDataException("The accounts file was made by a newer version: " + file);
                int n = r.ReadInt32();
                for (int i = 0; i < n; i++)
                {
                    Entry e = new Entry();
                    e.Name = r.ReadString(); e.Role = (Role)r.ReadByte(); e.Salt = r.ReadString(); e.Rounds = r.ReadInt32(); e.Hash = r.ReadString();
                    e.Locked = r.ReadBytes(r.ReadInt32());
                    list.Add(e);
                }
            }
            else if (File.Exists(old))
            {
                // The single account from earlier versions becomes the first Administrator.
                string[] p = Encoding.UTF8.GetString(Identity.Open(old)).Split('\n');
                if (p.Length != 4) throw new InvalidDataException("The admin account file is damaged: " + old);
                Entry e = new Entry();
                e.Name = p[0]; e.Role = Role.Administrator; e.Salt = p[1]; e.Rounds = int.Parse(p[2]); e.Hash = p[3];
                Save(new List<Entry> { e });
                File.Delete(old);
            }
        }

        public bool Exists { get { return list.Count > 0; } }
        public string PublicFile { get { return Path.Combine(dir, "update.pub"); } }

        public List<KeyValuePair<string, Role>> Names()
        {
            List<KeyValuePair<string, Role>> n = list.ConvertAll(e => new KeyValuePair<string, Role>(e.Name, e.Role));
            n.Sort((a, b) => string.Compare(a.Key, b.Key, StringComparison.OrdinalIgnoreCase));
            return n;
        }

        Entry Find(string name) { return list.Find(e => string.Equals(e.Name, name.Trim(), StringComparison.OrdinalIgnoreCase)); }

        // null = wrong name or password
        public Session SignIn(string name, string password)
        {
            Entry e = Find(name);
            string hash = Hash(password, e == null ? Convert.ToBase64String(new byte[16]) : e.Salt, e == null ? Rounds : e.Rounds);
            if (e == null || !Net.SameSecret(hash, e.Hash)) return null;
            Session s = new Session();
            s.Name = e.Name;
            s.Role = e.Role;
            if (!s.MayUpdate) return s;
            if (e.Locked.Length > 0) s.Key = Unlock(password, e.Locked);
            else if (e.Role == Role.Administrator && !list.Exists(x => x.Locked.Length > 0))
            {
                s.Key = RSA.Create();
                s.Key.KeySize = 3072;
                e.Locked = Lock(password, s.Key);
                Save(new List<Entry>(list));
                File.Delete(PublicFile);
            }
            if (s.Key != null && !File.Exists(PublicFile)) File.WriteAllText(PublicFile, Job.PublicText(s.Key));
            return s;
        }

        public Session CreateFirst(string name, string password)
        {
            if (Exists) throw new InvalidOperationException("There is already an account.");
            List<Entry> next = new List<Entry>();
            next.Add(Make(name, Role.Administrator, password, null));
            Save(next);
            return SignIn(name, password);
        }

        static Entry Make(string name, Role role, string password, RSA key)
        {
            name = name.Trim();
            if (name.Length == 0) throw new ArgumentException("Enter a user name.");
            if (password.Length < MinPassword) throw new ArgumentException("Use a password of at least " + MinPassword + " characters.");
            Entry e = new Entry();
            byte[] salt = Random(16);
            e.Name = name; e.Role = role; e.Salt = Convert.ToBase64String(salt); e.Rounds = Rounds;
            e.Hash = Hash(password, e.Salt, Rounds);
            if (role >= Role.System && key != null) e.Locked = Lock(password, key);
            return e;
        }

        public void ChangeOwnPassword(Session me, string password) { Replace(me.Name, Make(me.Name, me.Role, password, me.Key)); }

        // Used by Administrators. old = null adds an account; password "" keeps the present one.
        public void Put(Session me, string old, string name, Role role, string password)
        {
            if (!me.IsAdmin) throw new UnauthorizedAccessException("Only an Administrator can change accounts.");
            Entry was = old == null ? null : Find(old), same = Find(name);
            if (same != null && same != was) throw new ArgumentException("There is already an account with this name.");
            if (was != null && was.Role == Role.Administrator && role != Role.Administrator) NeedOtherAdmin(was);
            Entry e;
            if (password.Length > 0 || was == null) e = Make(name, role, password, me.Key);
            else
            {
                if (role >= Role.System && was.Locked.Length == 0)
                    throw new ArgumentException("Set a new password too. The " + role + " role needs one to unlock updates.");
                if (name.Trim().Length == 0) throw new ArgumentException("Enter a user name.");
                e = new Entry();
                e.Name = name.Trim(); e.Role = role; e.Salt = was.Salt; e.Rounds = was.Rounds; e.Hash = was.Hash;
                if (role >= Role.System) e.Locked = was.Locked;
            }
            Replace(old, e);
            if (old != null && string.Equals(old, me.Name, StringComparison.OrdinalIgnoreCase)) { me.Name = e.Name; me.Role = e.Role; }
        }

        public void Delete(Session me, string name)
        {
            if (!me.IsAdmin) throw new UnauthorizedAccessException("Only an Administrator can change accounts.");
            Entry e = Find(name);
            if (string.Equals(name, me.Name, StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("You cannot delete the account you are using.");
            if (e.Role == Role.Administrator) NeedOtherAdmin(e);
            Save(list.FindAll(x => x != e));
        }

        void NeedOtherAdmin(Entry e)
        {
            if (!list.Exists(x => x != e && x.Role == Role.Administrator)) throw new ArgumentException("There must be at least one Administrator.");
        }

        void Replace(string old, Entry e)
        {
            Entry was = old == null ? null : Find(old);
            List<Entry> next = list.FindAll(x => x != was);
            next.Add(e);
            Save(next);
        }

        void Save(List<Entry> next)
        {
            MemoryStream ms = new MemoryStream();
            BinaryWriter w = new BinaryWriter(ms);
            w.Write(1); w.Write(next.Count);
            foreach (Entry e in next)
            {
                w.Write(e.Name); w.Write((byte)e.Role); w.Write(e.Salt); w.Write(e.Rounds); w.Write(e.Hash);
                w.Write(e.Locked.Length); w.Write(e.Locked);
            }
            // A power cut while saving must not lose the accounts.
            Identity.Save(file + ".new", ms.ToArray());
            if (File.Exists(file)) File.Replace(file + ".new", file, null); else File.Move(file + ".new", file);
            if (next != list) { list.Clear(); list.AddRange(next); }
        }

        // ---- cryptography

        static byte[] Random(int n)
        {
            byte[] b = new byte[n];
            using (RandomNumberGenerator r = RandomNumberGenerator.Create()) r.GetBytes(b);
            return b;
        }

        static byte[] Stretch(string password, byte[] salt, int rounds, int bytes)
        {
            using (Rfc2898DeriveBytes k = new Rfc2898DeriveBytes(password, salt, rounds, HashAlgorithmName.SHA256)) return k.GetBytes(bytes);
        }

        static string Hash(string password, string salt, int rounds)
        {
            return Convert.ToBase64String(Stretch(password, Convert.FromBase64String(salt), rounds, 32));
        }

        // salt(16) iv(16) check(32) data
        static byte[] Lock(string password, RSA key)
        {
            byte[] salt = Random(16), iv = Random(16), k = Stretch(password, salt, Rounds, 64);
            byte[] plain = Encoding.UTF8.GetBytes(key.ToXmlString(true)), data;
            using (Aes a = Aes.Create())
            using (ICryptoTransform t = a.CreateEncryptor(Part(k, 0, 32), iv)) data = t.TransformFinalBlock(plain, 0, plain.Length);
            MemoryStream ms = new MemoryStream();
            ms.Write(salt, 0, 16); ms.Write(iv, 0, 16); ms.Write(Check(k, iv, data), 0, 32); ms.Write(data, 0, data.Length);
            return ms.ToArray();
        }

        static RSA Unlock(string password, byte[] box)
        {
            byte[] iv = Part(box, 16, 16), data = Part(box, 64, box.Length - 64), k = Stretch(password, Part(box, 0, 16), Rounds, 64);
            if (!Job.Same(Check(k, iv, data), Part(box, 32, 32))) throw new CryptographicException("The update key in the accounts file is damaged.");
            using (Aes a = Aes.Create())
            using (ICryptoTransform t = a.CreateDecryptor(Part(k, 0, 32), iv))
            {
                RSA r = RSA.Create();
                r.FromXmlString(Encoding.UTF8.GetString(t.TransformFinalBlock(data, 0, data.Length)));
                return r;
            }
        }

        static byte[] Check(byte[] k, byte[] iv, byte[] data)
        {
            byte[] all = new byte[iv.Length + data.Length];
            iv.CopyTo(all, 0);
            data.CopyTo(all, iv.Length);
            using (HMACSHA256 h = new HMACSHA256(Part(k, 32, 32))) return h.ComputeHash(all);
        }

        static byte[] Part(byte[] b, int at, int n)
        {
            byte[] r = new byte[n];
            Buffer.BlockCopy(b, at, r, 0, n);
            return r;
        }
    }

    // Who did what in the panel, one line each.
    static class Activity
    {
        public static string FilePath;
        static readonly object gate = new object();

        public static void Write(string who, string what)
        {
            if (FilePath == null) return;
            string line = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "\t" + who + "\t" + what.Replace("\r", "").Replace("\n", "; ") + "\r\n";
            try { lock (gate) File.AppendAllText(FilePath, line, Encoding.UTF8); } catch (Exception) { }
        }

        public static void Show(IWin32Window owner)
        {
            using (Form f = new Form())
            {
                f.Text = "Activity log";
                f.Icon = Theme.AppIcon;
                f.Font = new Font("Segoe UI", 10f);
                f.StartPosition = FormStartPosition.CenterParent;
                f.ShowInTaskbar = false;
                f.ClientSize = new Size(Theme.Px(820), Theme.Px(500));
                ListView v = new ListView();
                v.Dock = DockStyle.Fill;
                v.View = View.Details;
                v.FullRowSelect = true;
                v.BorderStyle = BorderStyle.None;
                v.BackColor = Theme.Back;
                v.ForeColor = Theme.Text;
                v.Columns.Add("Time", Theme.Px(150));
                v.Columns.Add("Account", Theme.Px(130));
                v.Columns.Add("What", Theme.Px(510));
                string[] lines = File.Exists(FilePath) ? File.ReadAllLines(FilePath) : new string[0];
                for (int i = lines.Length - 1; i >= Math.Max(0, lines.Length - 1000); i--) // newest first
                {
                    string[] p = lines[i].Split('\t');
                    if (p.Length == 3) v.Items.Add(new ListViewItem(p));
                }
                f.Controls.Add(v);
                f.ShowDialog(owner);
            }
        }
    }

    sealed class AccountsForm : Form
    {
        readonly Accounts accounts;
        readonly Session me;
        readonly ListBox list = new ListBox();
        readonly TextBox name = new TextBox(), pass = new TextBox(), again = new TextBox();
        readonly ComboBox role = new ComboBox();
        readonly Label about = new Label(), passLabel = new Label(), error = new Label();
        readonly Button save, delete;
        List<KeyValuePair<string, Role>> names;
        string edit;                 // null = a new account
        bool filling;

        public AccountsForm(Accounts a, Session s)
        {
            accounts = a; me = s;
            Text = "Panel accounts";
            Icon = Theme.AppIcon;
            Font = new Font("Segoe UI", 10f);
            BackColor = Theme.Panel;
            ForeColor = Theme.Text;
            AutoScaleMode = AutoScaleMode.None;
            StartPosition = FormStartPosition.CenterParent;
            MinimizeBox = MaximizeBox = false;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            ShowInTaskbar = false;
            ClientSize = new Size(Theme.Px(680), Theme.Px(480));

            TableLayoutPanel t = new TableLayoutPanel();
            t.Dock = DockStyle.Fill;
            t.Padding = new Padding(Theme.Px(16));
            t.ColumnCount = 2;
            t.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, Theme.Px(240)));
            t.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            t.RowCount = 11;
            for (int i = 0; i < 11; i++) t.RowStyles.Add(i == 9 ? new RowStyle(SizeType.Percent, 100) : new RowStyle(SizeType.AutoSize));

            Style(list);
            list.IntegralHeight = false;
            list.AccessibleName = "Accounts";
            list.Margin = new Padding(0, 0, Theme.Px(16), 0);
            list.SelectedIndexChanged += delegate { if (!filling && list.SelectedIndex >= 0) Edit(names[list.SelectedIndex].Key); };
            t.Controls.Add(list, 0, 0);
            t.SetRowSpan(list, 10);

            Put(t, 0, MakeLabel("User name"), name);
            role.DropDownStyle = ComboBoxStyle.DropDownList;
            role.FlatStyle = FlatStyle.Flat;
            foreach (Role r in new Role[] { Role.Monitor, Role.System, Role.Administrator }) role.Items.Add(r);
            role.SelectedIndexChanged += delegate { About(); };
            Put(t, 2, MakeLabel("Role"), role);
            about.AutoSize = true;
            about.MaximumSize = new Size(Theme.Px(380), 0);
            about.ForeColor = Theme.Soft;
            about.Margin = new Padding(0, Theme.Px(6), 0, 0);
            t.Controls.Add(about, 1, 4);
            passLabel.AutoSize = true;
            passLabel.ForeColor = Theme.Soft;
            Put(t, 5, passLabel, pass);
            Put(t, 7, MakeLabel("Repeat the password"), again);
            pass.UseSystemPasswordChar = again.UseSystemPasswordChar = true;
            error.AutoSize = true;
            error.MaximumSize = new Size(Theme.Px(380), 0);
            error.Margin = new Padding(0, Theme.Px(12), 0, 0);
            t.Controls.Add(error, 1, 9);

            Button add = Theme.MakeButton("New account", Theme.Line);
            add.Margin = new Padding(0, Theme.Px(12), 0, 0);
            add.Click += delegate { list.ClearSelected(); Edit(null); name.Focus(); };
            t.Controls.Add(add, 0, 10);
            FlowLayoutPanel right = new FlowLayoutPanel();
            right.AutoSize = true;
            right.Dock = DockStyle.Fill;
            right.Margin = new Padding(0, Theme.Px(12), 0, 0);
            save = Theme.MakeButton("Save account", Theme.Blue);
            save.Margin = new Padding(0);
            save.Click += delegate { Save(); };
            delete = Theme.MakeButton("Delete account", Theme.Line);
            delete.Click += delegate { Delete(); };
            right.Controls.Add(save);
            right.Controls.Add(delete);
            t.Controls.Add(right, 1, 10);
            Controls.Add(t);
            Reload(me.Name);
        }

        static void Style(Control c)
        {
            c.Dock = DockStyle.Fill;
            c.BackColor = Theme.Back;
            c.ForeColor = Theme.Text;
            c.Margin = new Padding(0);
        }

        static Label MakeLabel(string text)
        {
            Label l = new Label();
            l.Text = text;
            l.AutoSize = true;
            l.ForeColor = Theme.Soft;
            return l;
        }

        static void Put(TableLayoutPanel t, int row, Label l, Control c)
        {
            l.Margin = new Padding(0, row == 0 ? 0 : Theme.Px(12), 0, Theme.Px(4));
            Style(c);
            c.AccessibleName = l.Text;
            TextBox b = c as TextBox;
            if (b != null) b.MaxLength = 128;
            t.Controls.Add(l, 1, row);
            t.Controls.Add(c, 1, row + 1);
        }

        void Reload(string select)
        {
            names = accounts.Names();
            filling = true;
            list.Items.Clear();
            foreach (KeyValuePair<string, Role> n in names) list.Items.Add(n.Key + "  (" + n.Value + ")");
            int at = Math.Max(0, names.FindIndex(n => n.Key == select));
            list.SelectedIndex = at;
            filling = false;
            Edit(names[at].Key);
        }

        void Edit(string who)
        {
            edit = who;
            name.Text = who ?? "";
            role.SelectedItem = who == null ? Role.Monitor : names.Find(n => n.Key == who).Value;
            pass.Clear();
            again.Clear();
            passLabel.Text = who == null ? "Password (at least " + Accounts.MinPassword + " characters)" : "New password (leave empty to keep the present one)";
            pass.AccessibleName = passLabel.Text;
            save.Text = who == null ? "Create account" : "Save account";
            delete.Visible = who != null && who != me.Name;
            Say("", false);
            About();
        }

        void About()
        {
            Role r = role.SelectedItem == null ? Role.Monitor : (Role)role.SelectedItem;
            about.Text = r == Role.Monitor ? "Watches screens and uses messages."
                : r == Role.System ? "Everything in Monitor, plus Windows and software updates, restarts, client setup and firewall."
                : "Everything in System, plus panel accounts, chat groups and the activity log.";
        }

        void Say(string text, bool bad)
        {
            error.ForeColor = bad ? Theme.Bad : Theme.Soft;
            error.Text = text;
        }

        void Save()
        {
            if (pass.Text != again.Text) { Say("The two passwords are not the same.", true); return; }
            try
            {
                Role r = (Role)role.SelectedItem;
                accounts.Put(me, edit, name.Text, r, pass.Text);
                Activity.Write(me.Name, (edit == null ? "Created account " : "Changed account ") + name.Text.Trim() + " (" + r + ")" +
                    (edit != null && pass.Text.Length > 0 ? ", new password" : ""));
                Reload(name.Text.Trim());
                Say("Saved.", false);
            }
            catch (Exception ex) { Say(ex.Message, true); }
        }

        void Delete()
        {
            if (MessageBox.Show(this, "Delete the account \"" + edit + "\"?", "Kesh Monitor",
                MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
            try
            {
                accounts.Delete(me, edit);
                Activity.Write(me.Name, "Deleted account " + edit);
                Reload(me.Name);
            }
            catch (Exception ex) { Say(ex.Message, true); }
        }
    }
}
