// Look and message view shared by the client and the admin panel.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Windows.Forms;

namespace Kesh
{
    static partial class Theme
    {
        public static readonly Color Back = Color.FromArgb(9, 12, 18);
        public static readonly Color Panel = Color.FromArgb(18, 24, 35);
        public static readonly Color Line = Color.FromArgb(40, 50, 68);
        public static readonly Color Text = Color.FromArgb(238, 242, 248);
        public static readonly Color Soft = Color.FromArgb(150, 163, 184);
        public static readonly Color Live = Color.FromArgb(220, 38, 38);
        public static readonly Color Bad = Color.FromArgb(252, 129, 129);
        public static readonly Color Blue = Color.FromArgb(37, 99, 235);
        static readonly float scale = ReadScale();
        public static readonly Icon AppIcon = MakeIcon();

        static float ReadScale() { using (Graphics g = Graphics.FromHwnd(IntPtr.Zero)) return g.DpiX / 96f; }
        public static int Px(int v) { return (int)Math.Round(v * scale); }

        static Icon MakeIcon() { using (Bitmap b = Mark(32)) return Icon.FromHandle(b.GetHicon()); }

        // The Kesh mark: a shield with a K.
        public static Bitmap Mark(int size)
        {
            Bitmap b = new Bitmap(size, size);
            float s = size;
            using (Graphics g = Graphics.FromImage(b))
            using (GraphicsPath p = new GraphicsPath())
            using (Brush fill = new SolidBrush(Blue))
            using (Pen k = new Pen(Color.White, s * 0.1f))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                p.AddLine(s * .5f, s * .03f, s * .9f, s * .17f);
                p.AddBezier(s * .9f, s * .17f, s * .92f, s * .6f, s * .8f, s * .83f, s * .5f, s * .98f);
                p.AddBezier(s * .5f, s * .98f, s * .2f, s * .83f, s * .08f, s * .6f, s * .1f, s * .17f);
                p.CloseFigure();
                g.FillPath(fill, p);
                g.DrawLine(k, s * .37f, s * .28f, s * .37f, s * .72f);
                g.DrawLines(k, new PointF[] { new PointF(s * .66f, s * .28f), new PointF(s * .41f, s * .5f), new PointF(s * .66f, s * .72f) });
            }
            return b;
        }

        public static Button MakeButton(string text, Color back)
        {
            Button b = new Button();
            b.Text = text;
            b.AutoSize = true;
            b.FlatStyle = FlatStyle.Flat;
            b.FlatAppearance.BorderSize = 0;
            b.FlatAppearance.MouseOverBackColor = ControlPaint.Light(back, 0.25f);
            b.BackColor = back;
            b.ForeColor = Color.White;
            b.UseMnemonic = false;
            b.Padding = new Padding(Px(8), Px(3), Px(8), Px(3));
            b.Margin = new Padding(Px(6), 0, 0, 0);
            b.Anchor = AnchorStyles.Left;
            b.Cursor = Cursors.Hand;
            return b;
        }
    }

    // The conversation as bubbles: own messages on the right, the other side's on the left.
    sealed class MessageList : ScrollableControl
    {
        sealed class Bubble { public ChatMessage M; public Rectangle Box, NameBox, TextBox, FileBox, FootBox; public string Foot, Name; }
        const TextFormatFlags Wrap = TextFormatFlags.WordBreak | TextFormatFlags.TextBoxControl | TextFormatFlags.NoPrefix;
        readonly List<Bubble> bubbles = new List<Bubble>();
        readonly ToolTip tip = new ToolTip();
        readonly ContextMenuStrip menu = new ContextMenuStrip();
        Bubble menuFor, tipFor;
        ChatStore store;
        int seen = -1, count, laidWidth;
        bool laying;
        public string EmptyText = "", SentText = "Delivered";

        public MessageList()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint
                | ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
            AutoScroll = true;
            BackColor = Theme.Back;
            menu.Items.Add("Copy text", null, delegate
            {
                string s = menuFor.M.IsFile ? menuFor.M.FileName : menuFor.M.Text;
                try { if (s.Length > 0) Clipboard.SetText(s); } catch (System.Runtime.InteropServices.ExternalException) { }
            });
        }

        public ChatStore Store
        {
            get { return store; }
            set { if (store == value) return; store = value; seen = -1; count = -1; Check(); }
        }

        public void Check()
        {
            int v = store == null ? 0 : store.Version;
            if (v == seen && laidWidth == ClientSize.Width) return;
            seen = v;
            Lay();
        }

        // Stays at the newest message, also when the scroll bar appears and makes the bubbles narrower.
        void Lay()
        {
            if (laying) return;
            laying = true;
            bool stick = -AutoScrollPosition.Y + ClientSize.Height >= AutoScrollMinSize.Height - Theme.Px(20);
            int before = count;
            Fill();
            if (laidWidth != ClientSize.Width) Fill();
            if (stick || count != before) AutoScrollPosition = new Point(0, AutoScrollMinSize.Height);
            laying = false;
            Invalidate();
        }

        void Fill()
        {
            List<ChatMessage> list = store == null ? new List<ChatMessage>() : store.Last(300);
            laidWidth = ClientSize.Width;
            bubbles.Clear();
            int pad = Theme.Px(10), gap = Theme.Px(8), max = Math.Max(Theme.Px(120), laidWidth * 82 / 100) - pad * 2, y = gap;
            foreach (ChatMessage m in list)
            {
                Bubble b = new Bubble();
                b.M = m;
                b.Foot = Foot(m);
                string[] by = m.Who.Split('|');
                b.Name = !m.Mine && by.Length >= 3 ? by[1] + "  " + by[2] : "";   // who wrote it, in a group
                Size name = b.Name.Length > 0 ? TextRenderer.MeasureText(b.Name, Font) : Size.Empty;
                Size text = m.Text.Length > 0 ? TextRenderer.MeasureText(m.Text, Font, new Size(max, int.MaxValue), Wrap) : Size.Empty;
                string fileText = m.IsFile ? m.FileName + "\n" + ChatStore.SizeText(m.FileSize) : "";
                Size file = m.IsFile ? TextRenderer.MeasureText(fileText, Font, new Size(max, int.MaxValue), Wrap) : Size.Empty;
                Size foot = TextRenderer.MeasureText(b.Foot, Font);
                int w = Math.Min(max, Math.Max(Math.Max(name.Width, foot.Width), Math.Max(text.Width, file.Width))) + pad * 2;
                int x = m.Mine ? laidWidth - w - gap : gap, h = pad;
                b.NameBox = new Rectangle(x + pad, y + h, w - pad * 2, name.Height); h += name.Height;
                b.TextBox = new Rectangle(x + pad, y + h, w - pad * 2, text.Height); h += text.Height;
                b.FileBox = new Rectangle(x + pad, y + h, w - pad * 2, file.Height); h += file.Height;
                b.FootBox = new Rectangle(x + pad, y + h + 2, w - pad * 2, foot.Height); h += foot.Height + 2 + pad / 2;
                b.Box = new Rectangle(x, y, w, h);
                y += h + gap;
                bubbles.Add(b);
            }
            AutoScrollMinSize = new Size(0, y);
            count = list.Count;
        }

        string Foot(ChatMessage m)
        {
            DateTime t = m.Time.ToLocalTime();
            string s = t.Date == DateTime.Today ? t.ToString("HH:mm") : t.ToString("d MMM HH:mm");
            if (!m.Mine) return m.IsFile ? s + "   Click to show in folder" : s;
            if (m.State == ChatState.Delivered) return s + "   " + SentText;
            if (m.State == ChatState.Failed) return s + "   Not sent. Click to try again";
            return m.Progress > 0 ? s + "   Sending " + m.Progress + "%" : s + "   Waiting to send";
        }

        protected override void OnResize(EventArgs e) { base.OnResize(e); if (laidWidth != ClientSize.Width) Lay(); }
        protected override void OnScroll(ScrollEventArgs e) { base.OnScroll(e); Invalidate(); }
        protected override void OnMouseWheel(MouseEventArgs e) { base.OnMouseWheel(e); Invalidate(); }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.Clear(BackColor);
            if (bubbles.Count == 0)
            {
                TextRenderer.DrawText(g, EmptyText, Font, Rectangle.Inflate(ClientRectangle, -Theme.Px(20), 0), Theme.Soft,
                    TextFormatFlags.WordBreak | TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
                return;
            }
            int dy = AutoScrollPosition.Y;
            foreach (Bubble b in bubbles)
            {
                Rectangle box = Shift(b.Box, dy);
                if (box.Bottom < 0 || box.Top > Height) continue;
                using (Brush fill = new SolidBrush(b.M.Mine ? Color.FromArgb(29, 78, 216) : Theme.Line)) g.FillRectangle(fill, box);
                if (b.Name.Length > 0)
                    TextRenderer.DrawText(g, b.Name, Font, Shift(b.NameBox, dy), Color.FromArgb(147, 197, 253), TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis);
                if (b.M.Text.Length > 0) TextRenderer.DrawText(g, b.M.Text, Font, Shift(b.TextBox, dy), Color.White, Wrap);
                if (b.M.IsFile)
                    using (Font u = new Font(Font, FontStyle.Underline))
                        TextRenderer.DrawText(g, b.M.FileName + "\n" + ChatStore.SizeText(b.M.FileSize), u, Shift(b.FileBox, dy), Color.White, Wrap);
                Color foot = b.M.Mine && b.M.State == ChatState.Failed ? Color.FromArgb(254, 202, 202) : Color.FromArgb(203, 213, 225);
                TextRenderer.DrawText(g, b.Foot, Font, Shift(b.FootBox, dy), foot, TextFormatFlags.NoPrefix);
            }
        }

        static Rectangle Shift(Rectangle r, int dy) { r.Offset(0, dy); return r; }

        Bubble At(Point p)
        {
            p.Offset(0, -AutoScrollPosition.Y);
            return bubbles.Find(b => b.Box.Contains(p));
        }

        static bool CanRetry(ChatMessage m) { return m.Mine && m.State == ChatState.Failed; }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            Bubble b = At(e.Location);
            Cursor = b != null && (b.M.IsFile || CanRetry(b.M)) ? Cursors.Hand : Cursors.Default;
            if (b != tipFor) { tipFor = b; tip.SetToolTip(this, b != null && b.M.IsFile ? b.M.FilePath : null); }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            Bubble b = At(e.Location);
            if (b == null) return;
            if (e.Button == MouseButtons.Right) { menuFor = b; menu.Show(this, e.Location); return; }
            if (e.Button != MouseButtons.Left) return;
            if (CanRetry(b.M)) { store.SetState(b.M, ChatState.Waiting); return; }
            if (!b.M.IsFile) return;
            // Files are only shown in their folder, never opened from here.
            if (File.Exists(b.M.FilePath)) using (Process.Start("explorer.exe", "/select,\"" + b.M.FilePath + "\"")) { }
            else MessageBox.Show(FindForm(), "This file has been moved or deleted.\n\n" + b.M.FilePath, "Kesh Monitor");
        }
    }

    // Conversation plus the box for writing, attaching and sending.
    sealed class ChatView : Panel
    {
        public readonly MessageList List = new MessageList();
        public Action<string, List<string>> OnSend;
        readonly TextBox box = new TextBox();
        readonly Label note = new Label();
        readonly LinkLabel files = new LinkLabel();
        readonly Button attach, send;
        readonly TableLayoutPanel bottom = new TableLayoutPanel();
        readonly List<string> pending = new List<string>();

        public ChatView()
        {
            BackColor = Theme.Back;
            List.Dock = DockStyle.Fill;
            bottom.Dock = DockStyle.Bottom;
            bottom.BackColor = Theme.Panel;
            bottom.AutoSize = true;
            bottom.Padding = new Padding(Theme.Px(10));
            bottom.ColumnCount = 2;
            bottom.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            bottom.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

            note.AutoSize = true;
            note.ForeColor = Theme.Soft;
            note.Margin = new Padding(0, 0, 0, Theme.Px(6));
            note.Visible = false;
            files.AutoSize = true;
            files.ForeColor = Theme.Text;
            files.LinkColor = Color.FromArgb(147, 197, 253);
            files.UseMnemonic = false;
            files.Margin = new Padding(0, 0, 0, Theme.Px(6));
            files.Visible = false;
            files.LinkClicked += delegate { pending.Clear(); ShowPending(); };
            box.Multiline = true;
            box.AcceptsReturn = true;
            box.ScrollBars = ScrollBars.Vertical;
            box.MaxLength = ChatStore.MaxText;
            box.BorderStyle = BorderStyle.FixedSingle;
            box.BackColor = Theme.Back;
            box.ForeColor = Theme.Text;
            box.Dock = DockStyle.Fill;
            box.Height = Theme.Px(64);
            box.Margin = new Padding(0);
            box.AccessibleName = "Message";
            box.KeyDown += delegate(object s, KeyEventArgs e)
            {
                if (e.KeyCode != Keys.Enter || e.Shift) return; // Shift+Enter = new line
                e.SuppressKeyPress = true;
                Submit();
            };
            attach = Theme.MakeButton("Attach files", Theme.Line);
            attach.Margin = new Padding(0, Theme.Px(8), 0, 0);
            attach.Click += delegate { Pick(); };
            send = Theme.MakeButton("Send", Theme.Blue);
            send.Margin = new Padding(Theme.Px(6), Theme.Px(8), 0, 0);
            send.Click += delegate { Submit(); };

            bottom.Controls.Add(note, 0, 0); bottom.SetColumnSpan(note, 2);
            bottom.Controls.Add(files, 0, 1); bottom.SetColumnSpan(files, 2);
            bottom.Controls.Add(box, 0, 2); bottom.SetColumnSpan(box, 2);
            bottom.Controls.Add(attach, 0, 3);
            bottom.Controls.Add(send, 1, 3);
            Controls.Add(List);
            Controls.Add(bottom);

            AllowDrop = true;
            DragEnter += delegate(object s, DragEventArgs e)
            {
                if (send.Enabled && e.Data.GetDataPresent(DataFormats.FileDrop)) e.Effect = DragDropEffects.Copy;
            };
            DragDrop += delegate(object s, DragEventArgs e) { AddFiles((string[])e.Data.GetData(DataFormats.FileDrop)); };
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            Size max = new Size(Math.Max(50, Width - Theme.Px(20)), 0);
            note.MaximumSize = max;
            files.MaximumSize = max;
        }

        public void FocusBox() { if (box.Enabled) box.Focus(); }

        // Clears what was being written, so it cannot go to a different PC by mistake.
        public void ClearDraft() { box.Clear(); pending.Clear(); ShowPending(); }

        public void SetState(string noteText, string sendText, bool enabled)
        {
            if (note.Text != noteText) note.Text = noteText;
            note.Visible = noteText.Length > 0;
            if (send.Text != sendText) send.Text = sendText;
            if (send.Enabled != enabled) send.Enabled = attach.Enabled = box.Enabled = enabled;
        }

        void Pick()
        {
            using (OpenFileDialog d = new OpenFileDialog())
            {
                d.Title = "Attach files";
                d.Multiselect = true;
                if (d.ShowDialog(FindForm()) == DialogResult.OK) AddFiles(d.FileNames);
            }
            box.Focus();
        }

        void AddFiles(string[] paths)
        {
            string skipped = "";
            foreach (string p in paths)
            {
                FileInfo f = new FileInfo(p);
                if (!f.Exists) skipped += "\n" + f.Name + " (folders cannot be sent; zip it first)";
                else if (f.Length > ChatStore.MaxFile) skipped += "\n" + f.Name + " (larger than " + ChatStore.SizeText(ChatStore.MaxFile) + ")";
                else if (!pending.Contains(p)) pending.Add(p);
            }
            ShowPending();
            if (skipped.Length > 0) MessageBox.Show(FindForm(), "Not attached:" + skipped, "Kesh Monitor");
        }

        void ShowPending()
        {
            files.Visible = pending.Count > 0;
            if (pending.Count == 0) return;
            string names = string.Join(", ", pending.ConvertAll(p => Path.GetFileName(p)).ToArray());
            files.Text = "Attached: " + names + "   Remove";
            files.LinkArea = new LinkArea(files.Text.Length - 6, 6);
        }

        void Submit()
        {
            string text = box.Text.Trim();
            if (!send.Enabled || (text.Length == 0 && pending.Count == 0)) return;
            try { OnSend(text, new List<string>(pending)); }
            catch (Exception ex)
            {
                MessageBox.Show(FindForm(), "Could not send. " + ex.Message, "Kesh Monitor", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            ClearDraft();
            List.Check();
            box.Focus();
        }

        // The text goes first, then each file as its own message.
        public static void SendTo(ChatStore s, string text, List<string> paths)
        {
            if (text.Length > 0) s.Send(text, null);
            foreach (string p in paths) s.Send("", p);
        }
    }
}
