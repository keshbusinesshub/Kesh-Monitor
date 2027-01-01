// Group chat on the admin PC: which PCs belong to which group, passing messages on, and the Groups window.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;

namespace Kesh
{
    // A PC that has connected at some time. Remembered on disk, so it can be written to while it is off.
    sealed class KnownPc
    {
        public string Key, Machine = "", User = "";
        public int Version;
        public DateTime LastSeen;
        public bool Groups { get { return Version >= 4; } }
    }

    sealed class ChatGroup
    {
        public string Key, Name;
        public HashSet<string> Members = new HashSet<string>();
        public bool Everyone { get { return Key == EveryoneKey; } }
        public static readonly string EveryoneKey = Net.KeyOf("|all", "team|");   // no PC name can contain |
    }

    // Takes a message for a group and hands it to each member's waiting list.
    sealed class GroupInbox : IChatInbox
    {
        public readonly List<KnownPc> To = new List<KnownPc>();
        public readonly List<ChatStore> Stores = new List<ChatStore>();
        public Action<KnownPc, string> NotDelivered;
        readonly string dir;

        public GroupInbox(string uploadDir) { dir = uploadDir; }

        public bool Relay { get { return true; } }
        public string FilesDir { get { return dir; } }
        public bool Has(string id) { return false; }   // a repeat is recognised by each member's own PC
        public bool HasRoom(long size) { return Stores.Exists(s => s.HasRoom(size)); }

        public bool AddReceived(string id, string text, string name, long size, string path, string who)
        {
            string what = name.Length > 0 ? name : text.Length > 60 ? text.Substring(0, 60) + "..." : text;
            int ok = 0;
            for (int i = 0; i < Stores.Count; i++)
            {
                ChatStore s = Stores[i];
                string own = "";
                bool added = false, repeat = false;
                try
                {
                    if (s.Has(id)) repeat = true;
                    else if (s.HasRoom(size))
                    {
                        if (name.Length > 0)
                        {
                            // Every member gets a link to the same file, so a large file takes space only once.
                            Directory.CreateDirectory(s.FilesDir);
                            string link = Path.Combine(s.FilesDir, Guid.NewGuid().ToString("N"));
                            if (!CreateHardLink(link, path, IntPtr.Zero)) File.Copy(path, link);
                            own = link;
                        }
                        added = s.AddReceived(id, text, name, size, own, who);
                    }
                }
                catch (Exception) { }
                if (added || repeat) ok++;
                else NotDelivered(To[i], what);
                if (!added && own.Length > 0) try { File.Delete(own); } catch (Exception) { }
            }
            if (path.Length > 0) File.Delete(path);
            if (ok == 0) throw new IOException("No member could take the message");
            return true;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool CreateHardLink(string link, string existing, IntPtr security);
    }

    sealed partial class Hub
    {
        const int EveryoneDays = 30;     // PCs not seen for longer are left out of "All team PCs"
        readonly Dictionary<string, KnownPc> known = new Dictionary<string, KnownPc>();
        readonly List<ChatGroup> groups = new List<ChatGroup>();

        string GroupFile { get { return Path.Combine(chatDir, "groups.txt"); } }
        string UploadDir { get { return Path.Combine(relayDir, "group"); } }

        void LoadKnown()
        {
            foreach (string f in Directory.GetFiles(relayDir, "*.pc"))
            {
                KnownPc k = new KnownPc();
                k.Key = Path.GetFileNameWithoutExtension(f);
                if (!Net.IsKey(k.Key)) continue;
                k.LastSeen = File.GetLastWriteTimeUtc(f);
                string[] p = File.ReadAllText(f).Split('|');
                if (p.Length == 3 && int.TryParse(p[2], out k.Version)) { k.Machine = p[0]; k.User = p[1]; }
                known[k.Key] = k;
            }
            if (Directory.Exists(UploadDir))
                foreach (string f in Directory.GetFiles(UploadDir)) try { File.Delete(f); } catch (Exception) { }

            ChatGroup all = new ChatGroup();
            all.Key = ChatGroup.EveryoneKey;
            all.Name = "All team PCs";
            groups.Add(all);
            if (!File.Exists(GroupFile)) return;
            foreach (string line in File.ReadAllLines(GroupFile))
            {
                string[] p = line.Split('|');
                if (p.Length != 3 || !Net.IsKey(p[0]) || p[1].Length == 0) continue;
                ChatGroup g = new ChatGroup();
                g.Key = p[0]; g.Name = p[1];
                foreach (string m in p[2].Split(',')) if (Net.IsKey(m)) g.Members.Add(m);
                groups.Add(g);
            }
        }

        // Call with peers locked.
        void Remember(Peer p, int version)
        {
            KnownPc k = new KnownPc();
            k.Key = p.Key; k.Machine = p.Machine; k.User = p.User; k.Version = version; k.LastSeen = DateTime.UtcNow;
            known[k.Key] = k;
            File.WriteAllText(Path.Combine(relayDir, k.Key + ".pc"), k.Machine + "|" + k.User + "|" + version);
        }

        static int ByName(KnownPc a, KnownPc b)
        {
            return string.Compare(a.Machine + " " + a.User, b.Machine + " " + b.User, StringComparison.OrdinalIgnoreCase);
        }

        public List<KnownPc> KnownPcs()
        {
            List<KnownPc> list;
            lock (peers) list = new List<KnownPc>(known.Values);
            list.RemoveAll(k => k.Machine.Length == 0);
            list.Sort(ByName);
            return list;
        }

        // Call with peers locked.
        bool IsMember(ChatGroup g, KnownPc k)
        {
            if (!k.Groups) return false;
            if (!g.Everyone) return g.Members.Contains(k.Key);
            return IsOnline(k.Key) || (DateTime.UtcNow - k.LastSeen).TotalDays < EveryoneDays;
        }

        bool IsOnline(string key)
        {
            foreach (Peer p in peers.Values) if (p.Key == key) return p.Online;
            return false;
        }

        // Call with peers locked. null = there is no such group, or this PC is not in it.
        ChatGroup GroupOf(string key, Peer p)
        {
            KnownPc me;
            ChatGroup g = groups.Find(x => x.Key == key);
            return g != null && known.TryGetValue(p.Key, out me) && IsMember(g, me) ? g : null;
        }

        IChatInbox GroupFor(string key, Peer from)
        {
            lock (peers)
            {
                ChatGroup g = GroupOf(key, from);
                if (g == null) return null;
                GroupInbox box = new GroupInbox(UploadDir);
                string sender = from.Key;
                box.NotDelivered = (pc, what) => Tell(sender, pc, what);
                foreach (KnownPc k in known.Values)
                {
                    if (k.Key == from.Key || !IsMember(g, k)) continue;
                    box.To.Add(k);
                    box.Stores.Add(Relay(k.Key));
                }
                return box.Stores.Count > 0 ? box : null;
            }
        }

        // What members see as the writer: the PC, and for a group also which group.
        public string AuthorFor(string who, Peer from)
        {
            if (who.Length == 0) return "";
            string s = from.Key + "|" + from.Machine + "|" + from.User;
            lock (peers)
            {
                ChatGroup g = GroupOf(who, from);
                return g == null ? s : s + "|" + g.Key + "|" + g.Name;
            }
        }

        void WriteGroups(BinaryWriter w, Peer me)
        {
            lock (peers)
            {
                List<ChatGroup> mine = groups.FindAll(g => GroupOf(g.Key, me) != null);
                w.Write(mine.Count);
                foreach (ChatGroup g in mine)
                {
                    List<KnownPc> others = new List<KnownPc>(known.Values).FindAll(k => k.Key != me.Key && IsMember(g, k));
                    others.Sort(ByName);
                    string names = string.Join(", ", others.ConvertAll(k => k.Machine).ToArray());
                    if (names.Length > 160) names = names.Substring(0, 160) + "...";
                    w.Write(g.Key); w.Write(g.Name); w.Write(others.Count);
                    w.Write(others.FindAll(k => IsOnline(k.Key)).Count); w.Write(names);
                }
            }
        }

        // ---- used by the Groups window

        public List<ChatGroup> OwnGroups()
        {
            lock (peers)
            {
                List<ChatGroup> list = groups.FindAll(g => !g.Everyone);
                list.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
                return list;
            }
        }

        public ChatGroup SaveGroup(string key, string name, IEnumerable<string> members)
        {
            name = Clean(name).Trim();
            if (name.Length == 0) throw new ArgumentException("Enter a group name.");
            ChatGroup n = new ChatGroup();
            n.Key = key ?? Guid.NewGuid().ToString("N").ToUpperInvariant();
            n.Name = name;
            foreach (string m in members) n.Members.Add(m);
            if (n.Members.Count < 2) throw new ArgumentException("Tick at least two PCs.");
            lock (peers)
            {
                if (groups.Exists(g => g.Key != key && string.Equals(g.Name, name, StringComparison.OrdinalIgnoreCase)))
                    throw new ArgumentException("There is already a group with this name.");
                List<ChatGroup> next = groups.FindAll(g => g.Key != key);
                next.Add(n);
                Store(next);
            }
            return n;
        }

        public void DeleteGroup(string key)
        {
            lock (peers) Store(groups.FindAll(g => g.Key != key));
        }

        // Written to disk first, so what is shown is always what is saved.
        void Store(List<ChatGroup> next)
        {
            StringBuilder b = new StringBuilder();
            foreach (ChatGroup g in next)
                if (!g.Everyone) b.Append(g.Key + "|" + g.Name + "|" + string.Join(",", new List<string>(g.Members).ToArray()) + "\r\n");
            File.WriteAllText(GroupFile, b.ToString());
            groups.Clear();
            groups.AddRange(next);
        }
    }

    sealed class GroupsForm : Form
    {
        readonly Hub hub;
        readonly ListBox list = new ListBox();
        readonly TextBox name = new TextBox();
        readonly CheckedListBox pcs = new CheckedListBox();
        readonly Label error = new Label();
        readonly Button save, delete;
        List<ChatGroup> groups;
        readonly List<KnownPc> known;
        ChatGroup edit;              // null = a new group
        bool filling;

        public GroupsForm(Hub h)
        {
            hub = h;
            known = h.KnownPcs();
            Text = "Chat groups";
            Icon = Theme.AppIcon;
            Font = new Font("Segoe UI", 10f);
            BackColor = Theme.Panel;
            ForeColor = Theme.Text;
            AutoScaleMode = AutoScaleMode.None;
            StartPosition = FormStartPosition.CenterParent;
            MinimizeBox = false;
            ShowInTaskbar = false;
            ClientSize = new Size(Theme.Px(660), Theme.Px(500));
            MinimumSize = new Size(Theme.Px(560), Theme.Px(420));

            TableLayoutPanel t = new TableLayoutPanel();
            t.Dock = DockStyle.Fill;
            t.Padding = new Padding(Theme.Px(16));
            t.ColumnCount = 2;
            t.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, Theme.Px(220)));
            t.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            t.RowCount = 6;
            for (int i = 0; i < 6; i++) t.RowStyles.Add(i == 4 ? new RowStyle(SizeType.Percent, 100) : new RowStyle(SizeType.AutoSize));

            Label intro = MakeLabel("Every team PC is already in \"All team PCs\". Add your own groups here.");
            t.Controls.Add(intro, 0, 0);
            t.SetColumnSpan(intro, 2);
            Style(list);
            list.IntegralHeight = false;
            list.AccessibleName = "Groups";
            list.Margin = new Padding(0, Theme.Px(12), Theme.Px(16), 0);
            list.SelectedIndexChanged += delegate { if (!filling && list.SelectedIndex >= 0) Edit(groups[list.SelectedIndex]); };
            t.Controls.Add(list, 0, 1);
            t.SetRowSpan(list, 4);
            Label a = MakeLabel("Group name"), b = MakeLabel("PCs in this group");
            a.Margin = b.Margin = new Padding(0, Theme.Px(12), 0, Theme.Px(4));
            t.Controls.Add(a, 1, 1);
            Style(name);
            name.MaxLength = 40;
            name.AccessibleName = "Group name";
            t.Controls.Add(name, 1, 2);
            t.Controls.Add(b, 1, 3);
            Style(pcs);
            pcs.CheckOnClick = true;
            pcs.IntegralHeight = false;
            pcs.AccessibleName = "PCs in this group";
            foreach (KnownPc k in known) pcs.Items.Add(k.Machine + "  " + k.User + (k.Groups ? "" : "  (needs new client setup)"));
            t.Controls.Add(pcs, 1, 4);

            Button add = Theme.MakeButton("New group", Theme.Line);
            add.Margin = new Padding(0, Theme.Px(12), 0, 0);
            add.Click += delegate { list.ClearSelected(); Edit(null); name.Focus(); };
            t.Controls.Add(add, 0, 5);
            FlowLayoutPanel right = new FlowLayoutPanel();
            right.AutoSize = true;
            right.Dock = DockStyle.Fill;
            right.Margin = new Padding(0, Theme.Px(12), 0, 0);
            save = Theme.MakeButton("Save group", Theme.Blue);
            save.Margin = new Padding(0);
            save.Click += delegate { Save(); };
            delete = Theme.MakeButton("Delete group", Theme.Line);
            delete.Click += delegate { Delete(); };
            error.AutoSize = true;
            error.Margin = new Padding(Theme.Px(10), Theme.Px(8), 0, 0);
            right.Controls.Add(save);
            right.Controls.Add(delete);
            right.Controls.Add(error);
            t.Controls.Add(right, 1, 5);
            Controls.Add(t);
            Reload(null);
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
            l.Margin = new Padding(0);
            return l;
        }

        void Reload(string select)
        {
            groups = hub.OwnGroups();
            filling = true;
            list.Items.Clear();
            foreach (ChatGroup g in groups) list.Items.Add(g.Name);
            int at = groups.FindIndex(g => g.Key == select);
            if (at < 0 && groups.Count > 0) at = 0;
            list.SelectedIndex = at;
            filling = false;
            Edit(at < 0 ? null : groups[at]);
        }

        void Edit(ChatGroup g)
        {
            edit = g;
            name.Text = g == null ? "" : g.Name;
            for (int i = 0; i < known.Count; i++) pcs.SetItemChecked(i, g != null && g.Members.Contains(known[i].Key));
            save.Text = g == null ? "Create group" : "Save group";
            delete.Visible = g != null;
            Say(known.Count == 0 ? "No team PCs have connected yet." : "", true);
        }

        void Say(string text, bool bad)
        {
            error.ForeColor = bad ? Theme.Bad : Theme.Soft;
            error.Text = text;
        }

        void Save()
        {
            List<string> ticked = new List<string>();
            foreach (int i in pcs.CheckedIndices) ticked.Add(known[i].Key);
            // Members this list cannot show stay in the group.
            if (edit != null) foreach (string m in edit.Members) if (!known.Exists(k => k.Key == m)) ticked.Add(m);
            try
            {
                ChatGroup g = hub.SaveGroup(edit == null ? null : edit.Key, name.Text, ticked);
                Reload(g.Key);
                Say("Saved.", false);
            }
            catch (Exception ex) { Say(ex.Message, true); }
        }

        void Delete()
        {
            if (MessageBox.Show(this, "Delete the group \"" + edit.Name + "\"?\n\nTeam PCs keep the messages they already have, but can no longer write in it.",
                "Kesh Monitor", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
            try { hub.DeleteGroup(edit.Key); Reload(null); }
            catch (Exception ex) { Say(ex.Message, true); }
        }
    }
}
