// Updates on the admin PC: the team PCs' update services, sending orders to them, and the Updates window.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading;
using System.Windows.Forms;

namespace Kesh
{
    // The update service of one team PC.
    sealed class ManagedPc
    {
        sealed class Item { public Job Job; public byte[] Sealed; public string Path, What, Who; }

        static readonly SemaphoreSlim Transfers = new SemaphoreSlim(3); // so sending files leaves room for the live screens
        public readonly string Machine;
        readonly object gate = new object();
        readonly Queue<Item> queue = new Queue<Item>();
        Item current;
        byte[] nonce;
        object link;                 // marks the present connection
        readonly AutoResetEvent wake = new AutoResetEvent(false);
        public volatile bool Online, RestartNeeded, Scanned;
        public volatile string Windows = "", Status = "";
        public volatile int Version;
        public List<SoftwareItem> Software = new List<SoftwareItem>();   // replaced as a whole, never changed
        public List<UpdateItem> Updates = new List<UpdateItem>();

        public ManagedPc(string machine) { Machine = machine; }
        public bool Busy { get { lock (gate) return current != null || queue.Count > 0; } }

        void Say(string s) { Status = s; Version++; }

        // The order is signed here, for the present connection only.
        public void Order(Job j, string path, string what, Session by)
        {
            lock (gate)
            {
                if (!Online) throw new InvalidOperationException(Machine + " is offline.");
                Item i = new Item();
                j.Target = Machine;
                j.Nonce = nonce;
                i.Job = j; i.Path = path; i.What = what; i.Who = by.Name;
                i.Sealed = j.Seal(by.Key);
                queue.Enqueue(i);
            }
            Activity.Write(by.Name, Machine + ": " + what);
            Say(what + ": waiting");
            wake.Set();
        }

        public void Serve(TcpClient tcp, SslStream ssl, byte[] helloNonce)
        {
            object me = new object(), send = new object();
            lock (gate)
            {
                link = me; nonce = helloNonce; Online = true;
                queue.Clear();
                if (current != null) { Status = current.What + ": connection was lost, waiting for the result"; current = null; }
            }
            Version++;
            Thread sender = new Thread(delegate()
            {
                try { SendLoop(ssl, send, me); }
                catch (Exception) { tcp.Close(); }
            });
            sender.IsBackground = true;
            sender.Start();
            try
            {
                while (true)
                {
                    byte[] body;
                    byte type = Net.Receive(ssl, 4 * 1024 * 1024, out body);
                    if (type == Net.MsgPing) Net.Send(ssl, send, Net.MsgPing, null);
                    else if (type == Net.MsgReport) TakeReport(new BinaryReader(new MemoryStream(body)));
                }
            }
            finally
            {
                lock (gate) if (link == me) { link = null; Online = false; }
                wake.Set();
                Version++;
            }
        }

        void SendLoop(SslStream ssl, object send, object me)
        {
            while (link == me)
            {
                Item i = null;
                lock (gate) if (link == me && current == null && queue.Count > 0) i = current = queue.Dequeue();
                if (i == null) { wake.WaitOne(1000); continue; }
                if (i.Path == null)
                {
                    Net.Send(ssl, send, Net.MsgJob, i.Sealed);
                    Say(i.What + ": started");
                    continue;
                }
                Transfers.Wait();
                try
                {
                    using (FileStream f = new FileStream(i.Path, FileMode.Open, FileAccess.Read, FileShare.Read))
                    {
                        Net.Send(ssl, send, Net.MsgJob, i.Sealed);
                        long left = i.Job.FileSize;
                        int shown = -1;
                        // Stops early when the PC has already answered, for example because its disk is full.
                        while (left > 0 && link == me && current == i)
                        {
                            byte[] b = new byte[(int)Math.Min(64 * 1024, left)];
                            int n = f.Read(b, 0, b.Length);
                            if (n < b.Length) Array.Resize(ref b, n);
                            Net.Send(ssl, send, Net.MsgJobChunk, b); // an empty piece means the file broke off
                            if (n == 0) break;
                            left -= n;
                            int pc = (int)((i.Job.FileSize - left) * 100 / i.Job.FileSize);
                            if (pc != shown && current == i) { shown = pc; Say(i.What + ": sending " + pc + "%"); }
                        }
                    }
                }
                catch (FileNotFoundException) { Finish(i.Job.Id, false, "the file is no longer on this PC", false); }
                finally { Transfers.Release(); }
            }
        }

        void TakeReport(BinaryReader r)
        {
            byte kind = r.ReadByte();
            if (kind == Report.Info)
            {
                string os = Cut(r.ReadString(), 80);
                bool restart = r.ReadBoolean();
                int n = Math.Min(r.ReadInt32(), 5000);
                List<SoftwareItem> list = new List<SoftwareItem>();
                for (int i = 0; i < n; i++)
                {
                    SoftwareItem s = new SoftwareItem();
                    s.Name = Cut(r.ReadString(), 200); s.Version = Cut(r.ReadString(), 60); s.Publisher = Cut(r.ReadString(), 100);
                    list.Add(s);
                }
                Windows = os; RestartNeeded = restart; Software = list;
            }
            else if (kind == Report.Updates)
            {
                int n = Math.Min(r.ReadInt32(), 2000);
                List<UpdateItem> list = new List<UpdateItem>();
                for (int i = 0; i < n; i++)
                {
                    UpdateItem u = new UpdateItem();
                    u.Id = Cut(r.ReadString(), 64); u.Title = Cut(r.ReadString(), 300); u.Size = r.ReadInt64();
                    list.Add(u);
                }
                Updates = list; Scanned = true;
            }
            else if (kind == Report.Progress) { r.ReadString(); Status = Cut(r.ReadString(), 300); }
            else if (kind == Report.Done)
            {
                string id = r.ReadString();
                bool ok = r.ReadBoolean();
                string text = Cut(r.ReadString(), 2000);
                Finish(id, ok, text, r.ReadBoolean());
            }
            Version++;
        }

        void Finish(string id, bool ok, string text, bool restart)
        {
            Item i;
            lock (gate)
            {
                i = current;
                if (i != null && (id.Length == 0 || i.Job.Id == id)) current = null; else i = null;
            }
            if (restart) RestartNeeded = true;
            Say((ok ? "" : "Failed: ") + text + (restart ? ". Restart needed" : ""));
            Activity.Write(i == null ? "" : i.Who, Machine + ": " + (ok ? "done: " : "failed: ") + text);
            wake.Set();
        }

        static string Cut(string s, int n) { return s.Length > n ? s.Substring(0, n) : s; }
    }

    sealed partial class Hub
    {
        readonly SortedDictionary<string, ManagedPc> managed = new SortedDictionary<string, ManagedPc>(StringComparer.OrdinalIgnoreCase);

        public List<ManagedPc> Managed() { lock (managed) return new List<ManagedPc>(managed.Values); }

        void ServeUpdater(TcpClient tcp, SslStream ssl, byte[] hello)
        {
            BinaryReader r = new BinaryReader(new MemoryStream(hello));
            if (!Net.SameSecret(r.ReadString(), id.Key)) return;
            string machine = Clean(r.ReadString());
            r.ReadInt32(); // version
            byte[] nonce = r.ReadBytes(32);
            if (machine.Length == 0 || nonce.Length != 32) return;
            tcp.ReceiveTimeout = 60000;
            tcp.SendTimeout = 60000;
            ManagedPc pc;
            lock (managed) if (!managed.TryGetValue(machine, out pc)) managed[machine] = pc = new ManagedPc(machine);
            pc.Serve(tcp, ssl, nonce);
        }
    }

    sealed class UpdatesForm : Form
    {
        readonly Hub hub;
        readonly Session me;
        readonly ListView pcs = new ListView(), updates = new ListView(), software = new ListView();
        readonly Label detail = new Label(), note = new Label();
        readonly TextBox find = new TextBox();
        readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
        readonly Dictionary<string, HashSet<string>> skip = new Dictionary<string, HashSet<string>>(); // updates not ticked, by PC
        string shown = "";
        bool filling;

        public UpdatesForm(Hub h, Session s)
        {
            hub = h; me = s;
            Text = "Updates - Kesh Security";
            Icon = Theme.AppIcon;
            Font = new Font("Segoe UI", 10f);
            BackColor = Theme.Panel;
            ForeColor = Theme.Text;
            AutoScaleMode = AutoScaleMode.None;
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(Theme.Px(1060), Theme.Px(680));
            MinimumSize = new Size(Theme.Px(820), Theme.Px(520));

            FlowLayoutPanel bar = new FlowLayoutPanel();
            bar.Dock = DockStyle.Top;
            bar.AutoSize = true;
            bar.Padding = new Padding(Theme.Px(10), Theme.Px(10), Theme.Px(10), Theme.Px(6));
            AddButton(bar, "Check for Windows updates", Theme.Line, Scan);
            AddButton(bar, "Install Windows updates", Theme.Blue, InstallWindows);
            AddButton(bar, "Install a file...", Theme.Blue, InstallFile);
            AddButton(bar, "Restart...", Theme.Line, Restart);
            AddButton(bar, "Cancel restart", Theme.Line, CancelRestart);
            note.Dock = DockStyle.Top;
            note.AutoSize = true;
            note.ForeColor = Theme.Soft;
            note.Padding = new Padding(Theme.Px(14), 0, Theme.Px(10), Theme.Px(8));

            Style(pcs, "Team PCs");
            pcs.CheckBoxes = true;
            pcs.MultiSelect = false;
            pcs.HideSelection = false;
            pcs.Columns.Add("PC", Theme.Px(170));
            pcs.Columns.Add("Windows", Theme.Px(210));
            pcs.Columns.Add("Updates", Theme.Px(110));
            pcs.Columns.Add("Restart", Theme.Px(80));
            pcs.Columns.Add("Status", Theme.Px(440));
            pcs.SelectedIndexChanged += delegate { ShowDetail(); };
            Style(updates, "Windows updates for this PC");
            updates.CheckBoxes = true;
            updates.Columns.Add("Windows update", Theme.Px(820));
            updates.Columns.Add("Size", Theme.Px(100));
            updates.ItemChecked += delegate(object o, ItemCheckedEventArgs e)
            {
                if (filling) return;
                if (e.Item.Checked) Skip(shown).Remove((string)e.Item.Tag); else Skip(shown).Add((string)e.Item.Tag);
            };
            Style(software, "Installed software on this PC");
            software.Columns.Add("Installed software", Theme.Px(480));
            software.Columns.Add("Version", Theme.Px(180));
            software.Columns.Add("Publisher", Theme.Px(260));

            TabControl tabs = new TabControl();
            tabs.Dock = DockStyle.Fill;
            TabPage a = new TabPage("Windows updates"), b = new TabPage("Installed software");
            a.BackColor = b.BackColor = Theme.Panel;
            a.Controls.Add(updates);
            find.Dock = DockStyle.Top;
            find.BackColor = Theme.Back;
            find.ForeColor = Theme.Text;
            find.AccessibleName = "Find software";
            find.TextChanged += delegate { FillSoftware(); };
            Label hint = new Label();
            hint.Text = "Find by name:";
            hint.Dock = DockStyle.Top;
            hint.AutoSize = true;
            hint.ForeColor = Theme.Soft;
            hint.Padding = new Padding(0, Theme.Px(4), 0, Theme.Px(2));
            b.Controls.Add(software);
            b.Controls.Add(find);
            b.Controls.Add(hint);
            tabs.TabPages.Add(a);
            tabs.TabPages.Add(b);
            detail.Dock = DockStyle.Top;
            detail.AutoSize = true;
            detail.UseMnemonic = false;
            detail.Padding = new Padding(Theme.Px(4), Theme.Px(8), 0, Theme.Px(6));

            SplitContainer split = new SplitContainer();
            split.Dock = DockStyle.Fill;
            split.Orientation = Orientation.Horizontal;
            split.Size = new Size(Theme.Px(1060), Theme.Px(580));
            split.SplitterDistance = Theme.Px(270);
            split.Panel1.Controls.Add(pcs);
            split.Panel2.Controls.Add(tabs);
            split.Panel2.Controls.Add(detail);
            Controls.Add(split);
            Controls.Add(note);
            Controls.Add(bar);

            timer.Interval = 400;
            timer.Tick += delegate { FillPcs(); };
            timer.Start();
            FillPcs();
        }

        void AddButton(FlowLayoutPanel bar, string text, Color c, Action<List<ManagedPc>> act)
        {
            Button b = Theme.MakeButton(text, c);
            b.Click += delegate
            {
                if (me.Key == null) { Tell("Your account has no update key. Ask an Administrator to set your password again."); return; }
                List<ManagedPc> on = Ticked();
                if (on.Count == 0) { Tell("Tick at least one PC that is online."); return; }
                try { act(on); } catch (Exception ex) { Tell(ex.Message); }
                FillPcs();
            };
            bar.Controls.Add(b);
        }

        static void Style(ListView v, string name)
        {
            v.Dock = DockStyle.Fill;
            v.View = View.Details;
            v.FullRowSelect = true;
            v.BorderStyle = BorderStyle.None;
            v.BackColor = Theme.Back;
            v.ForeColor = Theme.Text;
            v.AccessibleName = name;
            typeof(Control).GetProperty("DoubleBuffered", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance).SetValue(v, true, null);
        }

        protected override void OnFormClosed(FormClosedEventArgs e) { timer.Dispose(); base.OnFormClosed(e); }

        void Tell(string text) { MessageBox.Show(this, text, "Kesh Monitor", MessageBoxButtons.OK, MessageBoxIcon.Information); }

        bool Sure(string text) { return MessageBox.Show(this, text, "Kesh Monitor", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) == DialogResult.OK; }

        HashSet<string> Skip(string pc)
        {
            HashSet<string> s;
            if (!skip.TryGetValue(pc, out s)) skip[pc] = s = new HashSet<string>();
            return s;
        }

        List<ManagedPc> Ticked()
        {
            List<ManagedPc> list = new List<ManagedPc>();
            foreach (ListViewItem i in pcs.CheckedItems)
            {
                ManagedPc p = i.Tag as ManagedPc;
                if (p != null && p.Online) list.Add(p);
            }
            return list;
        }

        void FillPcs()
        {
            List<ManagedPc> all = hub.Managed();
            foreach (ManagedPc p in all)
            {
                ListViewItem i = pcs.Items[p.Machine] ?? AddRow(p.Machine);
                if (i.Tag == null) { i.Tag = p; i.ForeColor = Theme.Text; }
                int n = p.Updates.Count;
                Set(i, 1, p.Windows);
                Set(i, 2, !p.Scanned ? "Not checked" : n == 0 ? "Up to date" : n + " to install");
                Set(i, 3, p.RestartNeeded ? "Needed" : "");
                Set(i, 4, p.Online ? p.Status.Replace('\n', ' ') : "Offline" + (p.Status.Length > 0 ? ". Last: " + p.Status.Replace('\n', ' ') : ""));
            }
            int without = 0;
            foreach (Peer p in hub.Peers())
            {
                if (all.Exists(m => string.Equals(m.Machine, p.Machine, StringComparison.OrdinalIgnoreCase))) continue;
                without++;
                ListViewItem i = pcs.Items[p.Machine] ?? AddRow(p.Machine);
                Set(i, 4, "Needs the new client setup for updates");
            }
            string t = pcs.Items.Count == 0 ? "No team PCs have connected yet." : "Tick the PCs, then choose what to do. Click a PC to see its details.";
            if (note.Text != t) note.Text = t;
            if (pcs.SelectedItems.Count == 0 && pcs.Items.Count > 0) pcs.Items[0].Selected = true;
            ShowDetail();
        }

        ListViewItem AddRow(string machine)
        {
            ListViewItem i = new ListViewItem(machine);
            i.Name = machine;
            i.ForeColor = Theme.Soft;
            for (int c = 0; c < 4; c++) i.SubItems.Add("");
            pcs.Items.Add(i);
            return i;
        }

        static void Set(ListViewItem i, int col, string text) { if (i.SubItems[col].Text != text) i.SubItems[col].Text = text; }

        ManagedPc Selected() { return pcs.SelectedItems.Count == 0 ? null : pcs.SelectedItems[0].Tag as ManagedPc; }

        List<UpdateItem> shownUpdates;
        List<SoftwareItem> shownSoftware;

        void ShowDetail()
        {
            ManagedPc p = Selected();
            string d = p == null ? (pcs.SelectedItems.Count == 0 ? "" : pcs.SelectedItems[0].Text) : p.Machine + (p.Status.Length > 0 ? "\n" + p.Status : "");
            if (detail.Text != d) detail.Text = d;
            shown = p == null ? "" : p.Machine;
            List<UpdateItem> u = p == null ? null : p.Updates;
            if (u != shownUpdates)
            {
                shownUpdates = u;
                filling = true;
                updates.BeginUpdate();
                updates.Items.Clear();
                if (u != null) foreach (UpdateItem x in u)
                {
                    ListViewItem i = new ListViewItem(new string[] { x.Title, x.Size > 0 ? ChatStore.SizeText(x.Size) : "" });
                    i.Tag = x.Id;
                    i.Checked = !Skip(shown).Contains(x.Id);
                    updates.Items.Add(i);
                }
                updates.EndUpdate();
                filling = false;
            }
            List<SoftwareItem> s = p == null ? null : p.Software;
            if (s != shownSoftware) { shownSoftware = s; FillSoftware(); }
        }

        void FillSoftware()
        {
            software.BeginUpdate();
            software.Items.Clear();
            if (shownSoftware != null) foreach (SoftwareItem x in shownSoftware)
                if (x.Name.IndexOf(find.Text.Trim(), StringComparison.OrdinalIgnoreCase) >= 0)
                    software.Items.Add(new ListViewItem(new string[] { x.Name, x.Version, x.Publisher }));
            software.EndUpdate();
        }

        // ---- orders

        static string NamesOf(List<ManagedPc> list) { return string.Join(", ", list.ConvertAll(p => p.Machine).ToArray()); }

        static Job Make(JobAction a) { Job j = new Job(); j.Action = a; return j; }

        void Scan(List<ManagedPc> on) { foreach (ManagedPc p in on) p.Order(Make(JobAction.ScanWindows), null, "Check for Windows updates", me); }

        void InstallWindows(List<ManagedPc> on)
        {
            Dictionary<ManagedPc, List<string>> plan = new Dictionary<ManagedPc, List<string>>();
            int total = 0;
            foreach (ManagedPc p in on)
            {
                List<string> ids = p.Updates.FindAll(u => !Skip(p.Machine).Contains(u.Id)).ConvertAll(u => u.Id);
                if (ids.Count > 0) { plan[p] = ids; total += ids.Count; }
            }
            if (total == 0) { Tell("There is nothing ticked to install on these PCs. Use \"Check for Windows updates\" first."); return; }
            if (!Sure("Install " + total + " Windows update(s) on " + NamesOf(new List<ManagedPc>(plan.Keys)) + "?\n\n" +
                "This also accepts the licence terms of these updates. PCs do not restart by themselves.")) return;
            foreach (KeyValuePair<ManagedPc, List<string>> k in plan)
            {
                Job j = Make(JobAction.InstallWindows);
                j.Updates = k.Value;
                k.Key.Order(j, null, "Install " + k.Value.Count + " Windows update(s)", me);
            }
        }

        void InstallFile(List<ManagedPc> on)
        {
            string path;
            using (OpenFileDialog d = new OpenFileDialog())
            {
                d.Title = "Choose the update or installer";
                d.Filter = "Installers and updates|*.msi;*.msp;*.msu;*.exe";
                if (d.ShowDialog(this) != DialogResult.OK) return;
                path = d.FileName;
            }
            string name = Path.GetFileName(path), args = "";
            if (Path.GetExtension(path).ToLowerInvariant() == ".exe")
            {
                args = AskSwitches(name);
                if (args == null) return;
            }
            if (!Sure("Install " + name + (args.Length > 0 ? " with \"" + args + "\"" : "") + " on " + NamesOf(on) + "?\n\n" +
                "It runs with full rights on those PCs. Only send files from a maker you trust.")) return;
            foreach (ManagedPc p in on) p.Status = "Install " + name + ": preparing";
            ThreadPool.QueueUserWorkItem(delegate
            {
                string error = null;
                try { Send(on, path, name, args); } catch (Exception ex) { error = ex.Message; }
                if (error != null) foreach (ManagedPc p in on) p.Status = "Failed: " + error;
            });
        }

        void Send(List<ManagedPc> on, string path, string name, string args) { SendFile(on, path, args, me); }

        public static void SendFile(List<ManagedPc> on, string path, string args, Session by)
        {
            byte[] hash;
            long size;
            using (FileStream f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (SHA256 h = SHA256.Create()) { size = f.Length; hash = h.ComputeHash(f); }
            foreach (ManagedPc p in on)
            {
                Job j = Make(JobAction.InstallFile);
                j.FileName = Path.GetFileName(path); j.Args = args; j.FileSize = size; j.Hash = hash;
                try { p.Order(j, path, "Install " + j.FileName, by); }
                catch (InvalidOperationException ex) { p.Status = "Failed: " + ex.Message; }
            }
        }

        // null = cancelled
        string AskSwitches(string name)
        {
            using (Form f = new Form())
            {
                f.Text = "Silent install";
                f.Font = Font;
                f.BackColor = Theme.Panel;
                f.ForeColor = Theme.Text;
                f.AutoScaleMode = AutoScaleMode.None;
                f.FormBorderStyle = FormBorderStyle.FixedDialog;
                f.MinimizeBox = f.MaximizeBox = false;
                f.StartPosition = FormStartPosition.CenterParent;
                f.AutoSize = true;
                f.AutoSizeMode = AutoSizeMode.GrowAndShrink;
                FlowLayoutPanel t = new FlowLayoutPanel();
                t.FlowDirection = FlowDirection.TopDown;
                t.AutoSize = true;
                t.Padding = new Padding(Theme.Px(16));
                Label l = new Label();
                l.AutoSize = true;
                l.UseMnemonic = false;
                l.MaximumSize = new Size(Theme.Px(420), 0);
                l.Text = "Nobody can answer questions during the install, so " + name + " needs its silent switches. " +
                    "Look them up on the maker's website. Common ones are /S, /silent, /quiet and /VERYSILENT /NORESTART.";
                TextBox b = new TextBox();
                b.Width = Theme.Px(420);
                b.AccessibleName = "Silent switches";
                b.Margin = new Padding(3, Theme.Px(12), 3, Theme.Px(12));
                Button ok = Theme.MakeButton("Continue", Theme.Blue);
                ok.DialogResult = DialogResult.OK;
                t.Controls.Add(l);
                t.Controls.Add(b);
                t.Controls.Add(ok);
                f.Controls.Add(t);
                f.AcceptButton = ok;
                if (f.ShowDialog(this) != DialogResult.OK) return null;
                if (b.Text.Trim().Length > 0) return b.Text.Trim();
                Tell("Enter the silent switches first.");
                return null;
            }
        }

        void Restart(List<ManagedPc> on)
        {
            if (!Sure("Restart " + NamesOf(on) + " in 10 minutes?\n\nPeople on these PCs get a Windows message to save their work. Unsaved work is lost when the PC restarts.")) return;
            foreach (ManagedPc p in on)
            {
                Job j = Make(JobAction.Restart);
                j.Minutes = 10;
                p.Order(j, null, "Restart", me);
            }
        }

        void CancelRestart(List<ManagedPc> on) { foreach (ManagedPc p in on) p.Order(Make(JobAction.CancelRestart), null, "Cancel restart", me); }
    }
}
