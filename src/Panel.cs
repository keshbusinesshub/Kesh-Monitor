// Admin panel: CCTV wall with every desktop, and the single view.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Threading;
using System.Windows.Forms;

namespace Kesh
{
    static partial class Theme
    {
        // Draws the picture as large as fits, keeping its shape.
        public static void DrawFit(Graphics g, Peer p, int screen, Rectangle box, bool dim)
        {
            g.FillRectangle(Brushes.Black, box);
            if (box.Width < 1 || box.Height < 1) return;
            lock (p.CanvasLock)
            {
                if (p.Canvas == null) return;
                RectangleF src = p.Part(screen);
                if (src.Width < 1 || src.Height < 1) return;
                double k = Math.Min(box.Width / src.Width, box.Height / src.Height);
                int w = Math.Max(1, (int)(src.Width * k)), h = Math.Max(1, (int)(src.Height * k));
                g.InterpolationMode = InterpolationMode.Bilinear;
                g.PixelOffsetMode = PixelOffsetMode.Half;
                g.DrawImage(p.Canvas, new RectangleF(box.X + (box.Width - w) / 2, box.Y + (box.Height - h) / 2, w, h), src, GraphicsUnit.Pixel);
            }
            if (dim) using (Brush b = new SolidBrush(Color.FromArgb(205, 0, 0, 0))) g.FillRectangle(b, box);
        }

        // Empty when the picture is live, otherwise the reason there is none.
        public static string Overlay(Peer p)
        {
            if (p.Online) return p.Status;
            return "NO SIGNAL\nLast seen " + p.LastSeen.ToString("HH:mm");
        }

        public static void DrawOverlay(Graphics g, string text, Font font, Rectangle box)
        {
            if (text.Length == 0) return;
            Size s = TextRenderer.MeasureText(text, font);
            TextRenderer.DrawText(g, text, font, new Rectangle(box.X, box.Y + (box.Height - s.Height) / 2, box.Width, s.Height),
                Text, TextFormatFlags.HorizontalCenter);
        }
    }

    // One screen on the wall. A PC with several screens has a tile for each.
    sealed class PeerTile : Control
    {
        public readonly Peer Peer;
        public readonly int Screen;
        int seen = -1, seenChat = -1;
        bool hover;

        public PeerTile(Peer p, int screen)
        {
            Peer = p;
            Screen = screen;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint
                | ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
            Cursor = Cursors.Hand;
            AccessibleName = p.Machine + " " + p.User + (screen > 0 ? " screen " + (screen + 1) : "");
        }

        public void Check()
        {
            int v = Peer.Version, c = Peer.Chat.Version;
            if (seen == v && seenChat == c) return;
            seen = v; seenChat = c;
            Invalidate();
        }

        protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { hover = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
        protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }
        protected override bool IsInputKey(Keys k) { return k == Keys.Enter || base.IsInputKey(k); }
        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Enter) OnClick(EventArgs.Empty);
            base.OnKeyDown(e);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            string over = Theme.Overlay(Peer);
            bool live = over.Length == 0;
            int foot = Font.Height + Theme.Px(10), pad = Theme.Px(8);
            Rectangle box = new Rectangle(0, 0, Width, Height - foot);
            Theme.DrawFit(g, Peer, Screen, box, !live);
            Theme.DrawOverlay(g, over, Font, box);

            using (Brush b = new SolidBrush(Theme.Panel)) g.FillRectangle(b, 0, Height - foot, Width, foot);
            string tag = live ? "LIVE" : Peer.Online ? "WAIT" : "OFF";
            int y = Height - foot + (foot - Font.Height) / 2, tagW = TextRenderer.MeasureText(tag, Font).Width + Theme.Px(4);
            Rectangle tagBox = new Rectangle(Width - tagW - pad / 2, y - 1, tagW, Font.Height + 2);
            using (Brush b = new SolidBrush(live ? Theme.Live : Theme.Line)) g.FillRectangle(b, tagBox);
            TextRenderer.DrawText(g, tag, Font, tagBox, Color.White, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);

            TextFormatFlags f = TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix;
            int unread = Screen == 0 ? Peer.Chat.Unread : 0, right = tagBox.Left;
            if (unread > 0)
            {
                string mail = unread + " new";
                int mailW = TextRenderer.MeasureText(mail, Font).Width + Theme.Px(4);
                Rectangle mailBox = new Rectangle(right - mailW - pad / 2, tagBox.Y, mailW, tagBox.Height);
                using (Brush b = new SolidBrush(Theme.Blue)) g.FillRectangle(b, mailBox);
                TextRenderer.DrawText(g, mail, Font, mailBox, Color.White, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
                right = mailBox.Left;
            }
            int room = right - pad * 2;
            using (Font bold = new Font(Font, FontStyle.Bold))
            {
                string title = Peer.Machine + (Peer.Layout.Length > 1 ? "  \u00b7  Screen " + (Screen + 1) : "");
                int nameW = Math.Min(room, TextRenderer.MeasureText(title, bold).Width);
                TextRenderer.DrawText(g, title, bold, new Rectangle(pad, y, nameW, Font.Height + 2), Theme.Text, f);
                if (room - nameW > Theme.Px(30))
                    TextRenderer.DrawText(g, Peer.User, Font, new Rectangle(pad + nameW, y, room - nameW, Font.Height + 2), Theme.Soft, f);
            }
            bool on = hover || Focused;
            using (Pen p = new Pen(on ? Theme.Blue : Theme.Line, on ? Theme.Px(2) : 1))
            {
                p.Alignment = PenAlignment.Inset;
                g.DrawRectangle(p, 0, 0, Width - 1, Height - 1);
            }
        }
    }

    // Fits every tile in the window at once, as large as possible, with no scrolling.
    sealed class Wall : Panel
    {
        public Wall() { DoubleBuffered = true; BackColor = Theme.Back; }

        public void Arrange(List<PeerTile> tiles)
        {
            int n = tiles.Count, gap = Theme.Px(6);
            int w = ClientSize.Width - gap, h = ClientSize.Height - gap;
            if (n == 0 || w < 50 || h < 50) return;
            int cols = 1;
            double best = 0;
            for (int c = 1; c <= n; c++)
            {
                double fit = Math.Min((double)w / c, (double)h / ((n + c - 1) / c) * 16 / 9);
                if (fit > best + 0.5) { best = fit; cols = c; }
            }
            int rows = (n + cols - 1) / cols;
            SuspendLayout();
            for (int i = 0; i < n; i++)
            {
                int cx = i % cols, cy = i / cols;
                int x = gap + w * cx / cols, y = gap + h * cy / rows;
                tiles[i].Bounds = new Rectangle(x, y, gap + w * (cx + 1) / cols - x - gap, gap + h * (cy + 1) / rows - y - gap);
                tiles[i].TabIndex = i;
            }
            ResumeLayout();
        }
    }

    // The large picture in the single view.
    sealed class ScreenView : Control
    {
        public Peer Peer;
        public int Screen = -1;      // -1 = all screens of the PC
        public ScreenView()
        {
            BackColor = Color.Black;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint
                | ControlStyles.ResizeRedraw, true);
        }
        protected override void OnPaint(PaintEventArgs e)
        {
            if (Peer == null) { e.Graphics.Clear(Color.Black); return; }
            string over = Theme.Overlay(Peer);
            Theme.DrawFit(e.Graphics, Peer, Screen, ClientRectangle, over.Length > 0);
            Theme.DrawOverlay(e.Graphics, over, Font, ClientRectangle);
        }
    }

    // Messages beside the wall or the single view: one PC, or all PCs at once.
    sealed class ChatSide : Panel
    {
        sealed class Target { public Peer P; public string Name; public override string ToString() { return Name; } }
        readonly Hub hub;
        readonly ComboBox to = new ComboBox();
        readonly ChatView view = new ChatView();
        string listed = "";
        bool filling;
        Peer peer;                   // null = all PCs
        public Action OnClose;

        public ChatSide(Hub h)
        {
            hub = h;
            Dock = DockStyle.Right;
            Width = Theme.Px(360);
            BackColor = Theme.Line;
            Padding = new Padding(1, 0, 0, 0);
            TableLayoutPanel head = new TableLayoutPanel();
            head.Dock = DockStyle.Top;
            head.BackColor = Theme.Panel;
            head.AutoSize = true;
            head.Padding = new Padding(Theme.Px(10));
            head.ColumnCount = 2;
            head.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            head.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            to.DropDownStyle = ComboBoxStyle.DropDownList;
            to.FlatStyle = FlatStyle.Flat;
            to.BackColor = Theme.Line;
            to.ForeColor = Theme.Text;
            to.Anchor = AnchorStyles.Left | AnchorStyles.Right;
            to.AccessibleName = "Send messages to";
            to.SelectedIndexChanged += delegate { if (!filling && to.SelectedItem != null) Pick(((Target)to.SelectedItem).P); };
            Button close = Theme.MakeButton("Close", Theme.Line);
            close.Click += delegate { OnClose(); };
            head.Controls.Add(to, 0, 0);
            head.Controls.Add(close, 1, 0);
            view.Dock = DockStyle.Fill;
            view.OnSend = Send;
            Controls.Add(view);
            Controls.Add(head);
            Pick(null);
        }

        void Send(string text, List<string> files)
        {
            if (peer != null) { ChatView.SendTo(peer.Chat, text, files); return; }
            foreach (Peer p in Reachable()) ChatView.SendTo(p.Chat, text, files);
        }

        List<Peer> Reachable() { return hub.Peers().FindAll(p => !p.OldClient); }

        public void Pick(Peer p)
        {
            if (p != peer) view.ClearDraft();
            peer = p;
            view.List.EmptyText = p == null
                ? "Write one message to every PC in the list.\n\nReplies appear under each PC."
                : "No messages with " + p.Machine + " yet.";
            view.List.Store = p == null ? null : p.Chat;
            view.List.Invalidate();
            listed = "";
            Check(false);
        }

        public void PickUnread()
        {
            Peer p = hub.Peers().Find(q => q.Chat.Unread > 0);
            if (p != null) Pick(p);
        }

        public void FocusBox() { view.FocusBox(); }

        public void Check(bool looking)
        {
            List<Peer> peers = hub.Peers();
            peers.Sort((a, b) => string.Compare(a.Machine + a.User, b.Machine + b.User, StringComparison.OrdinalIgnoreCase));
            List<Target> list = new List<Target>();
            Target all = new Target();
            all.Name = "All PCs";
            list.Add(all);
            foreach (Peer p in peers)
            {
                Target t = new Target();
                t.P = p;
                int n = p.Chat.Unread;
                t.Name = p.Machine + "  " + p.User + (n > 0 && p != peer ? "  (" + n + " new)" : "") + (p.Online ? "" : "  (offline)");
                list.Add(t);
            }
            string sig = string.Join("\n", list.ConvertAll(t => t.Name).ToArray());
            if (sig != listed && !to.DroppedDown)
            {
                listed = sig;
                filling = true;
                to.Items.Clear();
                to.Items.AddRange(list.ToArray());
                to.SelectedIndex = Math.Max(0, list.FindIndex(t => t.P == peer));
                filling = false;
            }
            view.List.Check();
            if (peer == null)
            {
                int n = Reachable().Count;
                view.SetState(n < peers.Count ? (peers.Count - n) + " PC(s) have an older client and will not get this." : "",
                    "Send to all (" + n + ")", n > 0);
            }
            else if (peer.OldClient)
                view.SetState("This PC has an older client. Run the new client setup on it to use messages.", "Send", false);
            else view.SetState(peer.Online ? "" : "This PC is offline. Messages are sent when it is back.", "Send", true);
            if (looking && peer != null) peer.Chat.MarkRead();
        }
    }

    sealed class MainForm : Form
    {
        readonly Hub hub;
        readonly Identity id;
        readonly Accounts accounts;
        Session me;
        UpdatesForm updates;
        readonly bool local;

        readonly TableLayoutPanel wallBar = new TableLayoutPanel(), viewBar = new TableLayoutPanel();
        readonly Wall wall = new Wall();
        readonly ScreenView view = new ScreenView();
        readonly Label empty = new Label(), count = new Label(), clock = new Label(), name = new Label(), info = new Label();
        readonly ComboBox pick = new ComboBox();
        readonly Button offline, wallMail, viewMail, setup, update;
        readonly ToolStripItem accountsItem, groupsItem, logItem, firewallItem;
        readonly ChatSide side;
        int mail;
        readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();

        readonly Dictionary<Peer, List<PeerTile>> tiles = new Dictionary<Peer, List<PeerTile>>();
        List<PeerTile> shown = new List<PeerTile>();
        Peer single;                 // null = the wall
        int seen = -1, pickScreens;
        bool onlineOnly, locked, full, filling;
        bool together;               // single view shows all screens of a PC in one picture
        long lastFrames, lastBytes;
        readonly Stopwatch rate = Stopwatch.StartNew();
        FormWindowState before;

        public MainForm(Hub h, Identity i, Accounts a, Session s, bool localOnly)
        {
            hub = h; id = i; accounts = a; me = s; local = localOnly;
            Text = "Kesh Security - Live Monitor";
            Icon = Theme.AppIcon;
            Font = new Font("Segoe UI", 9.5f);
            BackColor = Theme.Back;
            ForeColor = Theme.Text;
            StartPosition = FormStartPosition.CenterScreen;
            Rectangle area = Screen.PrimaryScreen.WorkingArea;
            Size = new Size(area.Width * 4 / 5, area.Height * 4 / 5);
            MinimumSize = new Size(Theme.Px(860), Theme.Px(480));
            WindowState = FormWindowState.Maximized;

            // Bar over the wall
            PictureBox mark = new PictureBox();
            mark.Image = Theme.Mark(Theme.Px(28));
            mark.SizeMode = PictureBoxSizeMode.AutoSize;
            mark.Anchor = AnchorStyles.Left;
            Label title = new Label();
            title.Text = "Kesh Security";
            title.Font = new Font("Segoe UI Semibold", 13f);
            BarLabel(title, Theme.Text);
            BarLabel(count, Theme.Soft);
            BarLabel(clock, Theme.Text);
            offline = Theme.MakeButton("Hide offline", Theme.Line);
            offline.Click += delegate
            {
                onlineOnly = !onlineOnly;
                offline.Text = onlineOnly ? "Show offline" : "Hide offline";
                RefreshWall();
            };
            Button fullWall = Theme.MakeButton("Full screen", Theme.Line);
            fullWall.Click += delegate { ToggleFull(); };
            setup = Theme.MakeButton("Create client setup", Theme.Line);
            setup.Click += delegate { MakeSetup(); };
            update = Theme.MakeButton("Updates", Theme.Line);
            update.Click += delegate { OpenUpdates(); };
            Button more = Theme.MakeButton("Settings", Theme.Line);
            ContextMenuStrip menu = new ContextMenuStrip();
            accountsItem = menu.Items.Add("Panel accounts...", null, delegate
            {
                using (AccountsForm x = new AccountsForm(accounts, me)) x.ShowDialog(this);
                ApplyRole();
            });
            logItem = menu.Items.Add("Activity log...", null, delegate { Activity.Show(this); });
            groupsItem = menu.Items.Add("Chat groups...", null, delegate { using (GroupsForm g = new GroupsForm(hub)) g.ShowDialog(this); });
            menu.Items.Add("Change password...", null, delegate { ChangePassword(); });
            firewallItem = menu.Items.Add("Allow through firewall...", null, delegate
            {
                if (Firewall.Ask()) MessageBox.Show(this, "Firewall rule added.", "Kesh Monitor");
            });
            more.Click += delegate { menu.Show(more, 0, more.Height); };
            Button lockIt = Theme.MakeButton("Lock", Theme.Blue);
            lockIt.Click += delegate { LockPanel(); };
            side = new ChatSide(h);
            side.Visible = false;
            side.OnClose = ToggleMail;
            wallMail = Theme.MakeButton("Messages", Theme.Line);
            wallMail.Click += delegate { ToggleMail(); };
            viewMail = Theme.MakeButton("Messages", Theme.Line);
            viewMail.Click += delegate { ToggleMail(); };
            FillBar(wallBar, 2, mark, title, count, clock, wallMail, update, offline, fullWall, setup, more, lockIt);

            // Bar over the single view
            Button back = Theme.MakeButton("Back to all screens", Theme.Blue);
            back.Margin = new Padding(0);
            back.Click += delegate { ShowWall(); };
            name.Font = new Font("Segoe UI Semibold", 11f);
            BarLabel(name, Theme.Text);
            BarLabel(info, Theme.Soft);
            pick.DropDownStyle = ComboBoxStyle.DropDownList;
            pick.FlatStyle = FlatStyle.Flat;
            pick.BackColor = Theme.Line;
            pick.ForeColor = Theme.Text;
            pick.Anchor = AnchorStyles.Left;
            pick.AccessibleName = "Screen to show";
            pick.SelectedIndexChanged += delegate
            {
                if (filling) return;
                together = pick.SelectedIndex == 0;
                view.Screen = pick.SelectedIndex - 1;
                view.Invalidate();
                SetStreams();
            };
            Button prev = Theme.MakeButton("Previous", Theme.Line), next = Theme.MakeButton("Next", Theme.Line);
            prev.Click += delegate { Step(-1); };
            next.Click += delegate { Step(1); };
            Button fullView = Theme.MakeButton("Full screen", Theme.Line);
            fullView.Click += delegate { ToggleFull(); };
            FillBar(viewBar, 2, back, name, info, pick, viewMail, prev, next, fullView);

            wall.Dock = DockStyle.Fill;
            wall.Resize += delegate { wall.Arrange(shown); };
            view.Dock = DockStyle.Fill;
            view.DoubleClick += delegate { ToggleFull(); };
            empty.Dock = DockStyle.Fill;
            empty.TextAlign = ContentAlignment.MiddleCenter;
            empty.ForeColor = Theme.Soft;
            empty.Font = new Font("Segoe UI", 11f);
            Controls.Add(wall);
            Controls.Add(view);
            Controls.Add(empty);
            Controls.Add(side);
            Controls.Add(wallBar);
            Controls.Add(viewBar);

            timer.Tick += delegate { Tick(); };
            ApplyRole();
            ShowWall();
            timer.Start();
        }

        static void BarLabel(Label l, Color c)
        {
            l.AutoSize = true;
            l.ForeColor = c;
            l.UseMnemonic = false;
            l.Anchor = AnchorStyles.Left;
            l.Margin = new Padding(Theme.Px(8), 0, Theme.Px(4), 0);
        }

        static void FillBar(TableLayoutPanel bar, int wide, params Control[] items)
        {
            bar.Dock = DockStyle.Top;
            bar.BackColor = Theme.Panel;
            bar.AutoSize = true;
            bar.Padding = new Padding(Theme.Px(12), Theme.Px(8), Theme.Px(12), Theme.Px(8));
            bar.RowCount = 1;
            bar.ColumnCount = items.Length;
            for (int i = 0; i < items.Length; i++)
            {
                bar.ColumnStyles.Add(i == wide ? new ColumnStyle(SizeType.Percent, 100) : new ColumnStyle(SizeType.AutoSize));
                bar.Controls.Add(items[i], i, 0);
            }
        }

        // ---- wall and single view

        void ShowWall()
        {
            single = null;
            view.Peer = null;
            timer.Interval = 100;
            Arrange();
            RefreshWall();
            if (shown.Count > 0) shown[0].Focus();
        }

        // screen -1 = all screens of this PC together
        void ShowSingle(Peer p, int screen)
        {
            single = p;
            view.Screen = screen;
            view.Peer = p;
            side.Pick(p);
            seen = -1;
            name.Text = p.Machine + "   " + p.User;
            info.Text = p.Address;
            lastFrames = Interlocked.Read(ref p.Frames);
            lastBytes = Interlocked.Read(ref p.Bytes);
            rate.Restart();
            FillScreens();
            timer.Interval = 40;
            Arrange();
            view.Invalidate();
            SetStreams();
        }

        void Arrange()
        {
            view.Visible = single != null;
            viewBar.Visible = single != null && !full;
            wallBar.Visible = single == null && !full;
            wall.Visible = single == null && shown.Count > 0;
            empty.Visible = single == null && shown.Count == 0;
        }

        void ToggleMail()
        {
            side.Visible = !side.Visible;
            if (!side.Visible) return;
            if (single == null) side.PickUnread();
            side.FocusBox();
        }

        void CheckMail()
        {
            int n = 0;
            foreach (Peer p in hub.Peers()) n += p.Chat.Unread;
            string t = n > 0 ? "Messages (" + n + ")" : "Messages";
            if (wallMail.Text != t)
            {
                wallMail.Text = viewMail.Text = t;
                wallMail.BackColor = viewMail.BackColor = n > 0 ? Theme.Blue : Theme.Line;
            }
            if (n > mail && !locked) System.Media.SystemSounds.Asterisk.Play();
            mail = n;
            if (side.Visible) side.Check(!locked && ActiveForm == this);
        }

        void Step(int by)
        {
            if (single == null || shown.Count == 0) return;
            int n = shown.Count, at = shown.FindIndex(t => t.Peer == single && t.Screen == Math.Max(0, view.Screen));
            PeerTile next = shown[((at + by) % n + n) % n];
            // With all screens together, go on to the next PC, not to the next screen of this one.
            for (int i = 1; together && i < n && next.Peer == single; i++) next = shown[((at + by * (i + 1)) % n + n) % n];
            ShowSingle(next.Peer, together || next.Peer.Layout.Length < 2 ? -1 : next.Screen);
        }

        void FillScreens()
        {
            pickScreens = single.Screens;
            if (view.Screen >= pickScreens || pickScreens < 2) view.Screen = -1;
            filling = true;
            pick.Items.Clear();
            pick.Items.Add("All its screens");
            for (int i = 1; pickScreens > 1 && i <= pickScreens; i++) pick.Items.Add("Screen " + i);
            pick.SelectedIndex = view.Screen + 1;
            pick.Visible = pickScreens > 1;
            filling = false;
        }

        void Tick()
        {
            RefreshWall();
            CheckMail();
            string now = DateTime.Now.ToString("ddd d MMM   HH:mm:ss");
            if (clock.Text != now) clock.Text = now;
            if (single == null) return;
            if (seen != single.Version) { seen = single.Version; view.Invalidate(); }
            if (pickScreens != single.Screens) FillScreens();
            if (rate.ElapsedMilliseconds < 1000) return;
            long f = Interlocked.Read(ref single.Frames), b = Interlocked.Read(ref single.Bytes);
            double sec = rate.Elapsed.TotalSeconds;
            info.Text = single.Online
                ? string.Format("{0}   {1:0} updates/s   {2:0} KB/s", single.Address, (f - lastFrames) / sec, (b - lastBytes) / sec / 1024)
                : "Offline, waiting for this PC";
            lastFrames = f; lastBytes = b;
            rate.Restart();
        }

        void RefreshWall()
        {
            List<Peer> peers = hub.Peers();
            peers.Sort((a, b) =>
            {
                int c = string.Compare(a.Machine, b.Machine, StringComparison.OrdinalIgnoreCase);
                return c != 0 ? c : string.Compare(a.User, b.User, StringComparison.OrdinalIgnoreCase);
            });
            int online = 0;
            List<PeerTile> want = new List<PeerTile>();
            foreach (Peer p in peers)
            {
                bool on = p.Online;
                if (on) online++;
                List<PeerTile> own;
                if (!tiles.TryGetValue(p, out own)) tiles[p] = own = new List<PeerTile>();
                int screens = Math.Max(1, p.Layout.Length);
                while (own.Count < screens)
                {
                    PeerTile tile = new PeerTile(p, own.Count);
                    tile.Click += delegate
                    {
                        together = false;
                        ShowSingle(tile.Peer, tile.Peer.Layout.Length > 1 ? tile.Screen : -1);
                    };
                    own.Add(tile);
                    wall.Controls.Add(tile);
                }
                foreach (PeerTile tile in own)
                {
                    bool show = tile.Screen < screens && (on || !onlineOnly);
                    if (tile.Visible != show && (show || wall.Visible)) tile.Visible = show;
                    if (show) want.Add(tile);
                }
            }
            bool changed = want.Count != shown.Count;
            for (int i = 0; !changed && i < want.Count; i++) changed = want[i] != shown[i];
            if (changed)
            {
                shown = want;
                Arrange();
                wall.Arrange(shown);
            }
            if (single == null) foreach (PeerTile t in shown) t.Check();

            string s = online + " online   " + (peers.Count - online) + " offline";
            if (count.Text != s) count.Text = s;
            string e = peers.Count > 0 ? "No PCs are online right now."
                : "No team PCs connected yet.\n\n1. Click \"Create client setup\" and save the folder to a USB drive or shared folder.\n" +
                  "2. On each team PC, open the folder and run KeshClient.exe, or deploy KeshMonitorClient.msi with Windows Server.\n3. The PC appears here by itself.";
            if (empty.Text != e) empty.Text = e;
            SetStreams();
        }

        // Asks each PC only for what is on show: tile-size pictures on the wall, sharp and fast in the
        // single view, and almost nothing for PCs that are out of sight.
        void SetStreams()
        {
            bool hidden = locked || WindowState == FormWindowState.Minimized;
            foreach (Peer p in hub.Peers())
            {
                StreamSettings s = new StreamSettings();
                if (hidden || (single != null && p != single)) s.IntervalMs = 10000;
                else if (p == single)
                {
                    s.Screen = view.Screen;
                    bool wide = s.Screen < 0 && p.Screens > 1;
                    s.MaxWidth = wide ? 3840 : 2560; s.MaxHeight = wide ? 2160 : 1600; s.IntervalMs = 100; s.Quality = 70;
                }
                else
                {
                    List<PeerTile> t;
                    int w = tiles.TryGetValue(p, out t) ? t[0].Width : 0;
                    s.MaxWidth = w <= 480 ? 480 : w <= 720 ? 720 : w <= 1100 ? 1100 : 1600;
                    s.MaxHeight = s.MaxWidth * 10 / 16;
                    Rectangle[] l = p.Layout;
                    if (l.Length > 1)
                    {
                        // All screens come in one picture, so it must be large enough for each tile to be sharp.
                        double k = 0;
                        foreach (Rectangle r in l) k = Math.Max(k, Math.Min((double)s.MaxWidth / r.Width, (double)s.MaxHeight / r.Height));
                        Size d = Peer.Desktop(l);
                        s.MaxWidth = Math.Max(160, Math.Min(3840, (int)Math.Ceiling(d.Width * k)));
                        s.MaxHeight = Math.Max(100, Math.Min(2160, (int)Math.Ceiling(d.Height * k)));
                    }
                    s.IntervalMs = shown.Count <= 16 ? 500 : 1000;
                    s.Quality = 60;
                }
                if (!s.Same(p.Wanted)) p.Want(s);
            }
        }

        // ---- window

        void ToggleFull()
        {
            full = !full;
            if (full)
            {
                before = WindowState;
                WindowState = FormWindowState.Normal;
                FormBorderStyle = FormBorderStyle.None;
                WindowState = FormWindowState.Maximized;
            }
            else
            {
                FormBorderStyle = FormBorderStyle.Sizable;
                WindowState = before;
            }
            Arrange();
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys key)
        {
            if (key == Keys.F11) { ToggleFull(); return true; }
            if (key == Keys.Escape && side.ContainsFocus) { ToggleMail(); return true; }
            if (key == Keys.Escape && single != null) { ShowWall(); return true; }
            if (key == Keys.Escape && full) { ToggleFull(); return true; }
            if (single != null && !pick.Focused && !side.ContainsFocus && (key == Keys.Left || key == Keys.Right))
            {
                Step(key == Keys.Left ? -1 : 1);
                return true;
            }
            return base.ProcessCmdKey(ref msg, key);
        }

        // Shows only what the signed-in account may use.
        void ApplyRole()
        {
            update.Visible = setup.Visible = firewallItem.Visible = me.MayUpdate;
            accountsItem.Visible = groupsItem.Visible = logItem.Visible = me.IsAdmin;
            Text = "Kesh Security - Live Monitor - " + me.Name + " (" + me.Role + ")";
            if (!me.MayUpdate && updates != null) updates.Close();
        }

        void OpenUpdates()
        {
            if (updates != null) { updates.Activate(); return; }
            updates = new UpdatesForm(hub, me);
            updates.FormClosed += delegate { updates = null; };
            updates.Show(this);
        }

        void LockPanel()
        {
            locked = true;
            SetStreams();
            if (updates != null) updates.Close();
            Activity.Write(me.Name, "Locked the panel");
            if (me.Key != null) me.Key.Dispose();
            Hide();
            bool ok;
            using (LoginForm f = new LoginForm(accounts, LoginMode.SignIn))
            {
                ok = f.ShowDialog() == DialogResult.OK;
                me = f.Session;
            }
            if (!ok) { Close(); return; }
            ApplyRole();
            locked = false;
            Show();
            Activate();
        }

        void ChangePassword()
        {
            using (LoginForm f = new LoginForm(accounts, LoginMode.Change, me))
                if (f.ShowDialog(this) == DialogResult.OK) MessageBox.Show(this, "Password changed.", "Kesh Monitor");
        }

        void MakeSetup()
        {
            using (FolderBrowserDialog d = new FolderBrowserDialog())
            {
                d.Description = "Choose where to save the client setup folder (for example a USB drive).";
                if (d.ShowDialog(this) != DialogResult.OK) return;
                string dir = Path.Combine(d.SelectedPath, "Kesh Client Setup");
                try
                {
                    ClientSetup.Write(id, dir, local);
                    Activity.Write(me.Name, "Created client setup in " + dir);
                    using (Process.Start("explorer.exe", "\"" + dir + "\"")) { }
                }
                catch (Exception ex)
                {
                    MessageBox.Show(this, ex.Message, "Kesh Monitor", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    return;
                }
                MessageBox.Show(this, "For one PC: copy this folder there and run KeshClient.exe.\n\n" +
                    "For many PCs: deploy KeshMonitorClient.msi with Windows Server Group Policy. It installs by itself, with no questions.\n\n" +
                    "Keep the folder private. It holds the key that lets a PC join your monitor.",
                    "Kesh Monitor", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
        }
    }
}
