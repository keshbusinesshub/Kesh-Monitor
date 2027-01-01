// The client's conversations: one with the admin, one with each team PC, and one for each group.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Windows.Forms;

namespace Kesh
{
    sealed class Contact
    {
        public string Key = "", Machine = "", User = "";   // Key "" = the admin
        public volatile bool Online, CanChat = true;
        public ChatStore Store;
        public bool IsGroup;                               // Machine is then the group's name
        public volatile int Members, MembersOnline;
        public volatile string MemberNames = "";
        public bool IsAdmin { get { return Key.Length == 0; } }
        public string Name { get { return IsAdmin ? "Kesh Security admin" : IsGroup ? Machine : Machine + "  " + User; } }
    }

    sealed class TeamBook : IChatSource
    {
        readonly string dir, filesDir;
        readonly object gate = new object();
        readonly List<Contact> contacts = new List<Contact>();
        public readonly Contact Admin = new Contact();
        public event Action Queued;

        public TeamBook(string dataDir, string files)
        {
            dir = Path.Combine(dataDir, "team");
            filesDir = files;
            Admin.Store = new ChatStore(Path.Combine(dataDir, "messages.dat"), files);
            Admin.Store.Queued += Raise;
            Directory.CreateDirectory(dir);
            // People already talked to stay in the list, also before the admin PC sends the team list.
            foreach (string f in Directory.GetFiles(dir, "*.dat"))
            {
                string key = Path.GetFileNameWithoutExtension(f);
                if (!Net.IsKey(key)) continue;
                string[] n = new ChatStore(f, filesDir).Title.Split('|');
                if (n.Length == 2) Get(key, n[0], n[1], false);
                else if (n.Length == 3) Get(key, n[0], "", true).CanChat = false; // until the admin PC lists the group
            }
        }

        void Raise() { Action q = Queued; if (q != null) q(); }

        Contact Get(string key, string machine, string user, bool group)
        {
            lock (gate)
            {
                Contact c = contacts.Find(x => x.Key == key);
                if (c != null)
                {
                    if (group && c.Machine != machine) { c.Machine = machine; c.Store.Title = machine + "||group"; }
                    return c;
                }
                c = new Contact();
                c.Key = key; c.Machine = machine; c.User = user; c.IsGroup = group;
                c.Store = new ChatStore(Path.Combine(dir, key + ".dat"),
                    Path.Combine(filesDir, ChatStore.SafeName((group ? "Group " + machine : machine + " - " + user).Replace('\\', '_').Replace('/', '_'))));
                c.Store.Title = group ? machine + "||group" : machine + "|" + user;
                c.Store.Queued += Raise;
                contacts.Add(c);
                return c;
            }
        }

        // The admin first, then groups, then the team by name.
        public List<Contact> All()
        {
            List<Contact> list;
            lock (gate) list = new List<Contact>(contacts);
            list.Sort((a, b) => a.IsGroup != b.IsGroup ? (a.IsGroup ? -1 : 1) : string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
            list.Insert(0, Admin);
            return list;
        }

        public void SetTeam(byte[] body)
        {
            BinaryReader r = new BinaryReader(new MemoryStream(body));
            int n = r.ReadInt32();
            HashSet<string> here = new HashSet<string>();
            for (int i = 0; i < n; i++)
            {
                string key = r.ReadString(), machine = r.ReadString(), user = r.ReadString();
                bool online = r.ReadBoolean(), can = r.ReadBoolean();
                if (!Net.IsKey(key)) throw new InvalidDataException("Bad team list");
                Contact c = Get(key, machine, user, false);
                c.Online = online; c.CanChat = can;
                here.Add(key);
            }
            int g = r.BaseStream.Position < r.BaseStream.Length ? r.ReadInt32() : 0;
            for (int i = 0; i < g; i++)
            {
                string key = r.ReadString(), name = r.ReadString();
                int members = r.ReadInt32(), online = r.ReadInt32();
                string names = r.ReadString();
                if (!Net.IsKey(key)) throw new InvalidDataException("Bad group list");
                Contact c = Get(key, name, "", true);
                c.Members = members; c.MembersOnline = online; c.MemberNames = names;
                c.Online = online > 0; c.CanChat = true;
                here.Add(key);
            }
            foreach (Contact c in All())
            {
                if (c.IsAdmin || here.Contains(c.Key)) continue;
                c.Online = false;
                if (c.IsGroup) { c.CanChat = false; c.MembersOnline = 0; } // deleted, or this PC was taken out
            }
        }

        public void SetOffline() { foreach (Contact c in All()) { c.Online = false; c.MembersOnline = 0; } }

        // ---- IChatSource

        public ChatMessage Next(bool named, out ChatStore store, out string who)
        {
            foreach (Contact c in All())
            {
                if (!named && !c.IsAdmin) break; // an older admin panel cannot pass messages on
                ChatMessage m = c.Store.NextWaiting();
                if (m == null) continue;
                store = c.Store; who = c.Key;
                return m;
            }
            store = null; who = "";
            return null;
        }

        public IChatInbox Route(string who)
        {
            if (who.Length == 0) return Admin.Store;
            string[] p = who.Split('|');
            if (p.Length == 5 && Net.IsKey(p[3])) return Get(p[3], p[4], "", true).Store;
            return p.Length == 3 && Net.IsKey(p[0]) ? Get(p[0], p[1], p[2], false).Store : null;
        }

        // Only groups need the writer beside each message.
        public string Author(string who) { return who.Split('|').Length == 5 ? who : ""; }
        public byte[] Team() { return null; }
    }

    // List of people on the left, conversation on the right.
    sealed class ChatWindow : Form
    {
        readonly TeamBook book;
        readonly ListBox people = new ListBox();
        readonly ChatView view = new ChatView();
        readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
        List<Contact> listed = new List<Contact>();
        string signature = "";
        Contact with;
        bool filling;

        public ChatWindow(TeamBook b)
        {
            book = b;
            Text = "Messages - Kesh Monitor";
            Icon = Theme.AppIcon;
            Font = new Font("Segoe UI", 10f);
            BackColor = Theme.Line;
            ForeColor = Theme.Text;
            AutoScaleMode = AutoScaleMode.None;
            Size = new Size(Theme.Px(700), Theme.Px(560));
            MinimumSize = new Size(Theme.Px(520), Theme.Px(360));
            StartPosition = FormStartPosition.CenterScreen;

            people.Dock = DockStyle.Left;
            people.Width = Theme.Px(220);
            people.BorderStyle = BorderStyle.None;
            people.BackColor = Theme.Panel;
            people.ForeColor = Theme.Text;
            people.IntegralHeight = false;
            people.DrawMode = DrawMode.OwnerDrawFixed;
            people.ItemHeight = Font.Height * 2 + Theme.Px(14);
            people.AccessibleName = "People";
            people.DrawItem += DrawPerson;
            people.SelectedIndexChanged += delegate { if (!filling && people.SelectedIndex >= 0) Pick(listed[people.SelectedIndex]); };
            view.Dock = DockStyle.Fill;
            view.OnSend = (text, files) => ChatView.SendTo(with.Store, text, files);
            Controls.Add(view);
            Controls.Add(people);
            Pick(book.Admin);
            timer.Interval = 200;
            timer.Tick += delegate { Tick(); };
        }

        void Pick(Contact c)
        {
            if (c == with) return;
            with = c;
            view.ClearDraft();
            view.List.SentText = c.IsAdmin ? "Delivered" : "Sent";
            view.List.EmptyText = c.IsAdmin ? "No messages yet.\n\nWrite to the Kesh Security admin below."
                : c.IsGroup ? "No messages in " + c.Machine + " yet.\n\nEveryone in the group sees what you write. Messages pass through the admin PC."
                : "No messages with " + c.Machine + " yet.\n\nMessages between team PCs pass through the admin PC.";
            view.List.Store = c.Store;
            view.List.Invalidate();
            Tick();
        }

        // Opens on the first person with something unread.
        public void PickUnread()
        {
            if (with.Store.Unread > 0) return;
            Contact c = book.All().Find(x => x.Store.Unread > 0);
            if (c != null) { Pick(c); signature = ""; Tick(); }
        }

        void Tick()
        {
            List<Contact> now = book.All();
            string sig = with.Key + Link.ChatReady;
            foreach (Contact c in now) sig += "\n" + c.Name + c.Online + c.Store.Unread + c.CanChat + c.Members + "/" + c.MembersOnline;
            if (sig != signature)
            {
                signature = sig;
                filling = true;
                bool same = now.Count == listed.Count;
                for (int i = 0; same && i < now.Count; i++) same = now[i] == listed[i];
                listed = now;
                if (!same)
                {
                    people.BeginUpdate();
                    people.Items.Clear();
                    foreach (Contact c in now) people.Items.Add(c.Name);
                    people.EndUpdate();
                }
                people.SelectedIndex = now.IndexOf(with);
                people.Invalidate();
                filling = false;
            }
            view.List.Check();
            string note = "";
            bool can = true;
            if (with.IsGroup && Link.TeamReady && !with.CanChat) { note = "You are no longer in this group, or it was deleted."; can = false; }
            else if (with.IsGroup && Link.TeamReady)
            {
                note = with.Members > 0 ? "To: " + with.MemberNames : "No other PC is in this group yet.";
                can = with.Members > 0;
            }
            else if (!with.IsAdmin && !with.IsGroup && !with.CanChat) { note = with.Machine + " needs the new client setup before it can chat."; can = false; }
            else if (!Link.ChatReady) note = "Not connected. Messages are sent when the admin PC is available.";
            else if (!with.IsAdmin && !Link.TeamReady) note = "The admin panel needs an update for chat between team PCs.";
            else if (!with.IsAdmin && !with.Online) note = with.Machine + " is offline and gets your message when it is back.";
            view.SetState(note, "Send", can);
            if (ActiveForm == this) with.Store.MarkRead();
        }

        void DrawPerson(object s, DrawItemEventArgs e)
        {
            if (e.Index < 0 || e.Index >= listed.Count) return;
            Contact c = listed[e.Index];
            bool on = c.IsAdmin ? Link.ChatReady : c.Online, picked = (e.State & DrawItemState.Selected) != 0;
            Rectangle r = e.Bounds;
            using (Brush b = new SolidBrush(picked ? Theme.Line : Theme.Panel)) e.Graphics.FillRectangle(b, r);
            int pad = Theme.Px(12), y = r.Y + Theme.Px(7), right = r.Right - pad;
            int unread = c.Store.Unread;
            if (unread > 0)
            {
                string n = unread.ToString();
                int w = TextRenderer.MeasureText(n, Font).Width + Theme.Px(4);
                Rectangle box = new Rectangle(right - w, y, w, Font.Height + 2);
                using (Brush b = new SolidBrush(Theme.Blue)) e.Graphics.FillRectangle(b, box);
                TextRenderer.DrawText(e.Graphics, n, Font, box, Color.White, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
                right = box.Left;
            }
            TextFormatFlags f = TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix;
            using (Font bold = new Font(Font, FontStyle.Bold))
                TextRenderer.DrawText(e.Graphics, c.IsAdmin ? "Admin" : c.Machine, bold, new Rectangle(r.X + pad, y, right - r.X - pad, Font.Height + 2), Theme.Text, f);
            string under = (c.IsAdmin ? "Kesh Security" : c.User) + (on ? "  ·  online" : "  ·  offline");
            if (c.IsGroup) under = !Link.TeamReady ? "Group" : !c.CanChat ? "Group  ·  closed" : "Group  ·  " + c.MembersOnline + " of " + c.Members + " online";
            TextRenderer.DrawText(e.Graphics, under, Font, new Rectangle(r.X + pad, y + Font.Height, r.Width - pad * 2, Font.Height + 2), Theme.Soft, f);
        }

        protected override void OnVisibleChanged(EventArgs e)
        {
            base.OnVisibleChanged(e);
            timer.Enabled = Visible;
            if (Visible) { Tick(); view.FocusBox(); }
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; Hide(); }
            base.OnFormClosing(e);
        }
    }
}
