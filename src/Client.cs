// Kesh Monitor client. Shows the monitoring notice and sends the screen to the admin PC on the LAN.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Authentication;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: AssemblyTitle("Kesh Monitor Client")]
[assembly: AssemblyDescription("Kesh Security screen monitoring client")]

namespace Kesh
{
    static class Program
    {
        public const string NoticeText = "Your screen is being monitored by Kesh Security";

        static string testData;

        [STAThread]
        static int Main(string[] args)
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            string cmd = args.Length > 0 ? args[0].ToLowerInvariant() : "";
            try
            {
                if (cmd == "/service") { System.ServiceProcess.ServiceBase.Run(new UpdateService()); return 0; }
                if (cmd == "/install") { Installer.Install(); return 0; }
                if (cmd == "/uninstall") { return Installer.Uninstall(); }
                int d = Array.IndexOf(args, "/data"); // for testing: keep messages in another folder
                if (d >= 0 && d + 1 < args.Length) testData = args[d + 1];
                d = Array.IndexOf(args, "/split"); // for testing: act as if the screen were several side by side
                if (testData != null && d >= 0) Displays.Split = int.Parse(args[d + 1]);
                if (cmd == "/updater" && testData != null) { Directory.CreateDirectory(testData); new Updater(ClientConfig.Load(), testData).Loop(); }
                if (cmd != "/run" && !Installer.IsInstalledCopy) return Installer.AskAndInstall();
            }
            catch (Exception ex)
            {
                MessageBox.Show(ex.Message, "Kesh Monitor", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return 1;
            }

            bool first;
            using (Mutex one = new Mutex(true, "Local\\KeshMonitorClient" + (testData == null ? "" : "Test"), out first))
            {
                if (!first) return 0;
                ClientConfig cfg;
                try { cfg = ClientConfig.Load(); }
                catch (Exception ex)
                {
                    MessageBox.Show("The settings file client.cfg is missing or damaged.\n\n" + ex.Message,
                        "Kesh Monitor", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    return 1;
                }
                TeamBook chat;
                try
                {
                    string dir = testData ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "KeshMonitorClient");
                    string files = testData != null ? Path.Combine(testData, "files")
                        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "Kesh Monitor");
                    chat = new TeamBook(dir, files);
                }
                catch (Exception ex)
                {
                    MessageBox.Show("Could not open the messages folder.\n\n" + ex.Message, "Kesh Monitor", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    return 1;
                }
                Notice notice = new Notice(new Messages(chat));
                Link link = new Link(cfg, chat);
                notice.Start();
                link.Start();
                Application.Run();
                GC.KeepAlive(notice);
            }
            return 0;
        }
    }

    sealed class ClientConfig
    {
        public List<IPAddress> Hosts = new List<IPAddress>();
        public int Port;
        public string ServerId;
        public string Key, UpdateKey;

        public static ClientConfig Load()
        {
            string dir = Path.GetDirectoryName(Application.ExecutablePath);
            Dictionary<string, string> d = Cfg.Read(Path.Combine(dir, "client.cfg"));
            ClientConfig c = new ClientConfig();
            c.Port = int.Parse(d["port"]);
            c.ServerId = d["server_id"];
            c.Key = d["key"];
            d.TryGetValue("update_key", out c.UpdateKey);
            foreach (string h in d["hosts"].Split(','))
            {
                IPAddress ip;
                if (IPAddress.TryParse(h.Trim(), out ip) && Net.IsLan(ip)) c.Hosts.Add(ip);
            }
            return c;
        }
    }

    // ---------------------------------------------------------------- notice

    // Keeps one notice on every screen, bottom left. Capturing only runs while it is showing.
    sealed class Notice
    {
        public static volatile bool Showing;
        readonly List<NoticeForm> forms = new List<NoticeForm>();
        readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
        readonly Messages messages;

        public Notice(Messages m) { messages = m; }

        public void Start()
        {
            timer.Interval = 1000;
            timer.Tick += delegate { Refresh(); };
            timer.Start();
            Refresh();
        }

        void Refresh()
        {
            Screen[] screens = Screen.AllScreens;
            while (forms.Count < screens.Length) forms.Add(new NoticeForm());
            while (forms.Count > screens.Length)
            {
                forms[forms.Count - 1].Dispose();
                forms.RemoveAt(forms.Count - 1);
            }
            bool all = forms.Count > 0;
            for (int i = 0; i < forms.Count; i++)
            {
                forms[i].Place(screens[i]);
                if (screens[i].Primary) messages.Place(forms[i]);
                all &= Native.IsWindowVisible(forms[i].Handle);
            }
            Showing = all;
        }
    }

    sealed class NoticeForm : Form
    {
        uint dpi;
        bool connected;

        public NoticeForm()
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            AutoScaleMode = AutoScaleMode.None;
            BackColor = Color.FromArgb(16, 24, 40);
            Text = Program.NoticeText;
            DoubleBuffered = true;
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams p = base.CreateParams;
                // TOPMOST | TRANSPARENT (clicks pass through) | TOOLWINDOW | LAYERED | NOACTIVATE
                p.ExStyle |= 0x8 | 0x20 | 0x80 | 0x80000 | 0x8000000;
                return p;
            }
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            Native.SetLayeredWindowAttributes(Handle, 0, 235, 2);
        }

        public void Place(Screen screen)
        {
            uint d = Native.DpiFor(screen);
            if (d != dpi)
            {
                dpi = d;
                Font old = Font;
                Font = new Font("Segoe UI", 13f * dpi / 96f, FontStyle.Bold, GraphicsUnit.Pixel);
                Invalidate();
            }
            Size text = TextRenderer.MeasureText(Program.NoticeText, Font);
            int pad = (int)(10 * dpi / 96);
            int w = text.Width + pad * 4, h = text.Height + pad * 2;
            Rectangle a = screen.WorkingArea;
            if (!Visible) Show();
            // Goes back on top every second, in case another window covered it.
            Native.SetWindowPos(Handle, new IntPtr(-1), a.Left + pad, a.Bottom - h - pad, w, h, 0x10 | 0x40);
            if (connected != Link.Connected) { connected = Link.Connected; Invalidate(); }
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (e.CloseReason == CloseReason.UserClosing) e.Cancel = true;
            base.OnFormClosing(e);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            int pad = (int)(10 * dpi / 96), dot = (int)(9 * dpi / 96);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using (Brush b = new SolidBrush(connected ? Color.FromArgb(239, 68, 68) : Color.FromArgb(148, 163, 184)))
                e.Graphics.FillEllipse(b, pad, (Height - dot) / 2, dot, dot);
            TextRenderer.DrawText(e.Graphics, Program.NoticeText, Font,
                new Rectangle(pad * 2 + dot, 0, Width - pad * 2 - dot, Height), Color.White,
                TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.NoPrefix);
        }
    }

    // ---------------------------------------------------------------- messages

    // The Messages button beside the notice, the pop-up for new messages, and the message window.
    sealed class Messages
    {
        readonly TeamBook book;
        readonly ButtonForm button;
        readonly ChatWindow window;
        readonly NotifyIcon tray = new NotifyIcon();
        int told;
        string updateTold = "";
        readonly string noticeFile = Path.Combine(Path.GetDirectoryName(Application.ExecutablePath), Updater.NoticeFile);

        public Messages(TeamBook b)
        {
            book = b;
            told = 0;
            window = new ChatWindow(b);
            button = new ButtonForm();
            button.Click += delegate { Open(); };
            tray.Icon = Theme.AppIcon;
            tray.Text = "Kesh Monitor - Messages";
            tray.Click += delegate { Open(); };
            tray.BalloonTipClicked += delegate { Open(); };
            tray.Visible = true;
            Application.ApplicationExit += delegate { tray.Visible = false; };
        }

        void Open()
        {
            if (window.WindowState == FormWindowState.Minimized) window.WindowState = FormWindowState.Normal;
            window.PickUnread();
            window.Show();
            window.Activate();
        }

        // Once a second, with the notice.
        public void Place(Form notice)
        {
            int unread = 0;
            string from = "";
            foreach (Contact c in book.All())
            {
                int n = c.Store.Unread;
                unread += n;
                if (n > 0) from = from.Length == 0 ? c.Name : "several people";
            }
            if (unread > told)
                tray.ShowBalloonTip(8000, "New message from " + from, "Click to read it.", ToolTipIcon.Info);
            told = unread;
            // What the update service is doing on this PC
            string now = "";
            try { if (File.Exists(noticeFile)) now = File.ReadAllText(noticeFile); } catch (IOException) { now = updateTold; }
            if (now != updateTold && now.Length > 0)
                tray.ShowBalloonTip(8000, "Kesh Security updates", now + ". You can keep working.", ToolTipIcon.Info);
            updateTold = now;
            button.Place(notice, unread);
        }
    }

    sealed class ButtonForm : Form
    {
        int unread;

        public ButtonForm()
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            AutoScaleMode = AutoScaleMode.None;
            DoubleBuffered = true;
            Cursor = Cursors.Hand;
            Text = "Messages";
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams p = base.CreateParams;
                p.ExStyle |= 0x8 | 0x80 | 0x8000000; // TOPMOST | TOOLWINDOW | NOACTIVATE
                return p;
            }
        }

        public void Place(Form notice, int count)
        {
            unread = count;
            string t = count > 0 ? "Messages (" + count + ")" : "Messages";
            if (Text != t) { Text = t; Invalidate(); }
            Color back = count > 0 ? Theme.Blue : Color.FromArgb(40, 50, 68);
            if (BackColor != back) BackColor = back;
            if (!Font.Equals(notice.Font)) { Font = (Font)notice.Font.Clone(); Invalidate(); }
            int w = TextRenderer.MeasureText(t, Font).Width + notice.Height / 2;
            if (!Visible) Show();
            Native.SetWindowPos(Handle, new IntPtr(-1), notice.Right + notice.Height / 8, notice.Top, w, notice.Height, 0x10 | 0x40);
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (e.CloseReason == CloseReason.UserClosing) e.Cancel = true;
            base.OnFormClosing(e);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            TextRenderer.DrawText(e.Graphics, Text, Font, ClientRectangle, Color.White,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
        }
    }

    // ---------------------------------------------------------------- connection

    sealed class Link
    {
        public static volatile bool Connected, ChatReady, TeamReady;
        readonly ClientConfig cfg;
        readonly TeamBook book;
        volatile ChatChannel chat;
        volatile StreamSettings settings;
        volatile bool dead;
        volatile bool locked;
        readonly AutoResetEvent wake = new AutoResetEvent(false);
        readonly AutoResetEvent ack = new AutoResetEvent(false);

        public Link(ClientConfig c, TeamBook b) { cfg = c; book = b; }

        public void Start()
        {
            SystemEvents.SessionSwitch += delegate(object s, SessionSwitchEventArgs e)
            {
                if (e.Reason == SessionSwitchReason.SessionLock || e.Reason == SessionSwitchReason.ConsoleDisconnect
                    || e.Reason == SessionSwitchReason.RemoteDisconnect) locked = true;
                if (e.Reason == SessionSwitchReason.SessionUnlock || e.Reason == SessionSwitchReason.ConsoleConnect
                    || e.Reason == SessionSwitchReason.RemoteConnect) locked = false;
            };
            Thread t = new Thread(Loop);
            t.IsBackground = true;
            t.Priority = ThreadPriority.BelowNormal;
            t.Start();
        }

        void Loop()
        {
            while (true)
            {
                foreach (IPEndPoint ep in Candidates(cfg))
                {
                    try { Session(ep); }
                    catch (Exception ex) { Debug.WriteLine(ex.Message); }
                    Connected = false;
                }
                Thread.Sleep(3000);
            }
        }

        // The addresses saved at setup, then whichever PC on the LAN answers the search.
        public static IEnumerable<IPEndPoint> Candidates(ClientConfig cfg)
        {
            IPEndPoint found = null;
            try { found = Discover(cfg); }
            catch (Exception) { }
            if (found != null) yield return found;
            foreach (IPAddress ip in cfg.Hosts)
                if (found == null || !found.Address.Equals(ip)) yield return new IPEndPoint(ip, cfg.Port);
        }

        static IPEndPoint Discover(ClientConfig cfg)
        {
            using (UdpClient u = new UdpClient(AddressFamily.InterNetwork))
            {
                u.EnableBroadcast = true;
                u.Client.ReceiveTimeout = 1000;
                byte[] q = Encoding.ASCII.GetBytes(Net.DiscoverAsk + cfg.ServerId);
                u.Send(q, q.Length, new IPEndPoint(IPAddress.Broadcast, Net.UdpPort));
                for (int i = 0; i < 5; i++)
                {
                    IPEndPoint from = new IPEndPoint(IPAddress.Any, 0);
                    string a = Encoding.ASCII.GetString(u.Receive(ref from));
                    if (a == Net.DiscoverReply + cfg.ServerId && Net.IsLan(from.Address))
                        return new IPEndPoint(from.Address, cfg.Port);
                }
            }
            return null;
        }

        void Session(IPEndPoint ep)
        {
            if (!Net.IsLan(ep.Address)) return;
            using (TcpClient tcp = new TcpClient(AddressFamily.InterNetwork))
            {
                IAsyncResult ar = tcp.BeginConnect(ep.Address, ep.Port, null, null);
                if (!ar.AsyncWaitHandle.WaitOne(3000)) return;
                tcp.EndConnect(ar);
                tcp.NoDelay = true;
                tcp.ReceiveTimeout = 30000;
                tcp.SendTimeout = 30000;
                // Encrypted, and only the real admin PC is accepted: its certificate must match server_id.
                using (SslStream ssl = new SslStream(tcp.GetStream(), false,
                    (s, cert, chain, err) => cert != null && Net.Sha256Hex(cert.GetRawCertData()) == cfg.ServerId))
                {
                    ssl.AuthenticateAsClient("KeshMonitor", null, SslProtocols.Tls12, false);
                    object gate = new object();
                    MemoryStream ms = new MemoryStream();
                    BinaryWriter w = new BinaryWriter(ms);
                    w.Write(cfg.Key);
                    w.Write(Environment.MachineName);
                    w.Write(Environment.UserName);
                    w.Write(Net.ClientVersion);
                    Net.Send(ssl, gate, Net.MsgHello, ms.ToArray());

                    settings = null;
                    dead = false;
                    ack.Reset();
                    Thread reader = new Thread(() => ReadLoop(ssl, gate, tcp));
                    reader.IsBackground = true;
                    reader.Start();
                    try { SendLoop(ssl, gate); }
                    finally
                    {
                        dead = true;
                        ChatReady = TeamReady = false;
                        tcp.Close();
                        reader.Join();
                        if (chat != null) { chat.Close(); chat = null; }
                        book.SetOffline();
                    }
                }
            }
        }

        void ReadLoop(Stream s, object gate, TcpClient tcp)
        {
            try
            {
                while (!dead)
                {
                    byte[] body;
                    byte type = Net.Receive(s, Net.MaxFromServer, out body);
                    if (type == Net.MsgSettings) { settings = StreamSettings.Parse(body); wake.Set(); }
                    else if (type == Net.MsgAck) ack.Set();
                    else if (type == Net.MsgChatReady && chat == null)
                    {
                        ChatChannel c = new ChatChannel(book, body.Length >= 4, (t, b) => Net.Send(s, gate, t, b), tcp.Close);
                        chat = c;
                        c.Start();
                        ChatReady = true;
                        TeamReady = body.Length >= 4;
                    }
                    else if (type == Net.MsgTeam) book.SetTeam(body);
                    else if (chat != null && type >= Net.MsgChat && type <= Net.MsgChatDone) chat.Receive(type, body);
                }
            }
            catch (Exception) { }
            dead = true;
            wake.Set();
            ack.Set();
        }

        void SendLoop(Stream s, object gate)
        {
            StreamSettings used = null;
            string lastStatus = null;
            Stopwatch quiet = Stopwatch.StartNew();
            using (Grabber grab = new Grabber())
            {
                while (!dead)
                {
                    StreamSettings now = settings;
                    if (now == null) { wake.WaitOne(1000); continue; }
                    Connected = true;
                    if (!ReferenceEquals(now, used)) { grab.Reset(); used = now; }
                    Stopwatch took = Stopwatch.StartNew();

                    string status = null;
                    byte[] frame = null;
                    if (!Notice.Showing) status = "Starting";
                    else if (locked) status = "Screen locked";
                    else if (!grab.Grab(now, out frame)) status = "Screen not available";

                    if (status != null)
                    {
                        grab.Reset();
                        if (status != lastStatus)
                        {
                            Net.Send(s, gate, Net.MsgStatus, Encoding.UTF8.GetBytes(status));
                            quiet.Restart();
                        }
                    }
                    else if (frame != null)
                    {
                        Net.Send(s, gate, Net.MsgFrame, frame);
                        // One picture at a time: a slow network lowers the rate instead of adding delay.
                        if (!ack.WaitOne(30000)) return;
                        quiet.Restart();
                    }
                    lastStatus = status;

                    if (quiet.ElapsedMilliseconds > 4000)
                    {
                        Net.Send(s, gate, Net.MsgPing, null);
                        quiet.Restart();
                    }
                    int wait = (status != null ? 1000 : now.IntervalMs) - (int)took.ElapsedMilliseconds;
                    if (wait < 10) wait = 10;
                    wake.WaitOne(wait);
                }
            }
        }
    }

    // ---------------------------------------------------------------- screen capture

    static class Displays
    {
        public static int Split;

        public static Rectangle[] All()
        {
            List<Rectangle> list = new List<Rectangle>();
            foreach (Screen s in Screen.AllScreens) list.Add(s.Bounds);
            if (Split > 1)
            {
                Rectangle b = list[0];
                list.Clear();
                for (int i = 0; i < Split; i++) list.Add(new Rectangle(b.X + b.Width / Split * i, b.Y, b.Width / Split, b.Height));
            }
            return list.ToArray();
        }

        public static Rectangle Around(Rectangle[] list)
        {
            Rectangle r = list.Length == 0 ? Rectangle.Empty : list[0];
            foreach (Rectangle x in list) r = Rectangle.Union(r, x);
            return r;
        }
    }

    // Takes the screen, compares it with the last picture and packs only the parts that changed.
    sealed class Grabber : IDisposable
    {
        const int Tile = 128;
        static readonly ImageCodecInfo Jpeg = FindJpeg();
        Bitmap cur, prev;
        bool havePrev;
        Rectangle[] screens = new Rectangle[0];

        static ImageCodecInfo FindJpeg()
        {
            foreach (ImageCodecInfo c in ImageCodecInfo.GetImageEncoders())
                if (c.FormatID == ImageFormat.Jpeg.Guid) return c;
            throw new NotSupportedException("JPEG encoder missing");
        }

        public void Reset() { havePrev = false; }

        public void Dispose()
        {
            if (cur != null) cur.Dispose();
            if (prev != null) prev.Dispose();
        }

        // false = the screen cannot be read now. true with frame null = nothing changed.
        public bool Grab(StreamSettings st, out byte[] frame)
        {
            frame = null;
            Rectangle[] now = Displays.All();
            bool same = now.Length == screens.Length;
            for (int i = 0; same && i < now.Length; i++) same = now[i] == screens[i];
            if (!same) { screens = now; havePrev = false; } // a screen was added, removed or moved
            int one = st.Screen >= 0 && st.Screen < screens.Length ? st.Screen : -1;
            Rectangle src = one >= 0 ? screens[one] : Displays.Around(screens);
            if (src.Width < 1 || src.Height < 1) return false;
            double scale = Math.Min(1.0, Math.Min((double)st.MaxWidth / src.Width, (double)st.MaxHeight / src.Height));
            int w = Math.Max(1, (int)(src.Width * scale)), h = Math.Max(1, (int)(src.Height * scale));
            if (cur == null || cur.Width != w || cur.Height != h)
            {
                Dispose();
                cur = new Bitmap(w, h, PixelFormat.Format32bppRgb);
                prev = new Bitmap(w, h, PixelFormat.Format32bppRgb);
                havePrev = false;
            }
            if (!Copy(src, w, h, scale)) return false;

            List<Rectangle> parts;
            bool key = !havePrev;
            if (key)
            {
                parts = new List<Rectangle>();
                parts.Add(new Rectangle(0, 0, w, h));
            }
            else parts = Changed(w, h);
            if (parts.Count > 0) frame = Pack(parts, w, h, key, one, st.Quality);

            Bitmap t = cur; cur = prev; prev = t;
            havePrev = true;
            return true;
        }

        bool Copy(Rectangle src, int w, int h, double scale)
        {
            IntPtr screen = Native.GetDC(IntPtr.Zero);
            if (screen == IntPtr.Zero) return false;
            try
            {
                using (Graphics g = Graphics.FromImage(cur))
                {
                    IntPtr dc = g.GetHdc();
                    try
                    {
                        const int SrcCopy = 0x00CC0020;
                        bool ok;
                        if (scale == 1.0) ok = Native.BitBlt(dc, 0, 0, w, h, screen, src.X, src.Y, SrcCopy);
                        else
                        {
                            Native.SetStretchBltMode(dc, 4); // HALFTONE: smooth
                            Native.SetBrushOrgEx(dc, 0, 0, IntPtr.Zero);
                            ok = Native.StretchBlt(dc, 0, 0, w, h, screen, src.X, src.Y, src.Width, src.Height, SrcCopy);
                        }
                        if (ok && scale > 0.4) Pointer(dc, src, scale);
                        return ok;
                    }
                    finally { g.ReleaseHdc(dc); }
                }
            }
            finally { Native.ReleaseDC(IntPtr.Zero, screen); }
        }

        static void Pointer(IntPtr dc, Rectangle src, double scale)
        {
            Native.CURSORINFO ci = new Native.CURSORINFO();
            ci.cbSize = Marshal.SizeOf(typeof(Native.CURSORINFO));
            if (!Native.GetCursorInfo(ref ci) || ci.flags != 1 || ci.hCursor == IntPtr.Zero) return;
            Native.ICONINFO ii;
            if (!Native.GetIconInfo(ci.hCursor, out ii)) return;
            if (ii.hbmMask != IntPtr.Zero) Native.DeleteObject(ii.hbmMask);
            if (ii.hbmColor != IntPtr.Zero) Native.DeleteObject(ii.hbmColor);
            int x = (int)((ci.x - ii.xHotspot - src.X) * scale), y = (int)((ci.y - ii.yHotspot - src.Y) * scale);
            Native.DrawIconEx(dc, x, y, ci.hCursor, 0, 0, 0, IntPtr.Zero, 3);
        }

        unsafe List<Rectangle> Changed(int w, int h)
        {
            List<Rectangle> list = new List<Rectangle>();
            Rectangle all = new Rectangle(0, 0, w, h);
            long area = 0;
            BitmapData a = cur.LockBits(all, ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
            BitmapData b = prev.LockBits(all, ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
            try
            {
                for (int y = 0; y < h; y += Tile)
                {
                    int th = Math.Min(Tile, h - y), run = -1;
                    for (int x = 0; x < w + Tile; x += Tile)
                    {
                        bool diff = x < w && Differs(a, b, x, y, Math.Min(Tile, w - x), th);
                        if (diff && run < 0) run = x;
                        if (!diff && run >= 0)
                        {
                            Rectangle r = new Rectangle(run, y, Math.Min(x, w) - run, th);
                            list.Add(r);
                            area += (long)r.Width * r.Height;
                            run = -1;
                        }
                    }
                }
            }
            finally { cur.UnlockBits(a); prev.UnlockBits(b); }
            if (area > (long)w * h * 6 / 10) { list.Clear(); list.Add(all); }
            return list;
        }

        static unsafe bool Differs(BitmapData a, BitmapData b, int x, int y, int tw, int th)
        {
            for (int row = 0; row < th; row++)
            {
                uint* p = (uint*)((byte*)a.Scan0 + (long)(y + row) * a.Stride) + x;
                uint* q = (uint*)((byte*)b.Scan0 + (long)(y + row) * b.Stride) + x;
                int i = 0;
                for (; i + 1 < tw; i += 2) if (*(ulong*)(p + i) != *(ulong*)(q + i)) return true;
                if (i < tw && p[i] != q[i]) return true;
            }
            return false;
        }

        byte[] Pack(List<Rectangle> parts, int w, int h, bool key, int one, int quality)
        {
            MemoryStream ms = new MemoryStream();
            BinaryWriter bw = new BinaryWriter(ms);
            bw.Write(w); bw.Write(h); bw.Write(key); bw.Write(screens.Length); bw.Write(parts.Count);
            using (EncoderParameters ep = new EncoderParameters(1))
            {
                ep.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, (long)quality);
                foreach (Rectangle r in parts)
                {
                    using (Bitmap piece = cur.Clone(r, PixelFormat.Format32bppRgb))
                    using (MemoryStream jpg = new MemoryStream())
                    {
                        piece.Save(jpg, Jpeg, ep);
                        bw.Write(r.X); bw.Write(r.Y);
                        bw.Write((int)jpg.Length);
                        bw.Write(jpg.GetBuffer(), 0, (int)jpg.Length);
                    }
                }
            }
            // Which screen this is (-1 = all together), and where every screen is in the whole desktop.
            Rectangle around = Displays.Around(screens);
            bw.Write(one);
            bw.Write(screens.Length);
            foreach (Rectangle s in screens) { bw.Write(s.X - around.X); bw.Write(s.Y - around.Y); bw.Write(s.Width); bw.Write(s.Height); }
            return ms.ToArray();
        }
    }

    // ---------------------------------------------------------------- install / uninstall

    static class Installer
    {
        const string RunKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";
        const string AppKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\KeshMonitorClient";
        static readonly string Dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Kesh Monitor Client");
        static readonly string Exe = Path.Combine(Dir, "KeshClient.exe");

        public static bool IsInstalledCopy
        {
            get { return string.Equals(Application.ExecutablePath, Exe, StringComparison.OrdinalIgnoreCase); }
        }

        public static int AskAndInstall()
        {
            ClientConfig.Load(); // stop early if client.cfg is not next to the program
            DialogResult r = MessageBox.Show(
                "Install Kesh Security screen monitoring on this PC?\n\n" +
                "- The Kesh Security admin will be able to see this screen live over the office network.\n" +
                "- A notice stays on the screen, at the bottom left, the whole time.\n" +
                "- It starts by itself when anyone signs in to this PC.\n" +
                "- The Messages button beside the notice sends messages and files to the admin and team PCs.\n" +
                "- Kesh Security can install Windows and software updates on this PC, see which software is installed, and restart it after a warning.\n\n" +
                "Windows will ask for administrator permission.",
                "Kesh Monitor", MessageBoxButtons.OKCancel, MessageBoxIcon.Information);
            if (r != DialogResult.OK) return 0;
            if (Elevate("/install") != 0) return 1;
            Process.Start(Exe);
            MessageBox.Show("Installed. This PC will now appear on the admin's screen.", "Kesh Monitor",
                MessageBoxButtons.OK, MessageBoxIcon.Information);
            return 0;
        }

        static int Elevate(string arg)
        {
            ProcessStartInfo p = new ProcessStartInfo(Application.ExecutablePath, arg);
            p.UseShellExecute = true;
            p.Verb = "runas";
            using (Process c = Process.Start(p)) { c.WaitForExit(); return c.ExitCode; }
        }

        // Runs with administrator permission.
        public static void Install()
        {
            string from = Path.GetDirectoryName(Application.ExecutablePath);
            using (RegistryKey k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Kesh Monitor Client"))
                if (k != null && k.GetValue("Msi") != null)
                    throw new InvalidOperationException("This PC's client was installed with KeshMonitorClient.msi. Use the new .msi to update it.");
            StopService();
            StopInstalled();
            Directory.CreateDirectory(Dir);
            File.Copy(Application.ExecutablePath, Exe, true);
            File.Copy(Path.Combine(from, "client.cfg"), Path.Combine(Dir, "client.cfg"), true);
            using (RegistryKey k = Registry.LocalMachine.CreateSubKey(RunKey))
                k.SetValue("KeshMonitorClient", "\"" + Exe + "\"");
            using (RegistryKey k = Registry.LocalMachine.CreateSubKey(AppKey))
            {
                k.SetValue("DisplayName", "Kesh Monitor Client");
                k.SetValue("Publisher", "Kesh Security");
                k.SetValue("DisplayVersion", Assembly.GetExecutingAssembly().GetName().Version.ToString(3));
                k.SetValue("DisplayIcon", Exe);
                k.SetValue("InstallLocation", Dir);
                k.SetValue("UninstallString", "\"" + Exe + "\" /uninstall");
                k.SetValue("NoModify", 1);
                k.SetValue("NoRepair", 1);
            }
            StartService();
        }

        public static int Uninstall()
        {
            if (!IsAdmin()) return Elevate("/uninstall");
            if (MessageBox.Show("Remove Kesh Monitor Client from this PC?", "Kesh Monitor",
                MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return 0;
            StopService();
            Sc("delete " + UpdateService.Name);
            StopInstalled();
            string upd = Path.Combine(Dir, "updates"), told = Path.Combine(Dir, Updater.NoticeFile);
            if (Directory.Exists(upd)) Directory.Delete(upd, true);
            if (File.Exists(told)) File.Delete(told);
            using (RegistryKey k = Registry.LocalMachine.CreateSubKey(RunKey)) k.DeleteValue("KeshMonitorClient", false);
            Registry.LocalMachine.DeleteSubKeyTree(AppKey, false);
            string cfg = Path.Combine(Dir, "client.cfg");
            if (File.Exists(cfg)) File.Delete(cfg);
            // This program cannot delete itself while running, so a short command does it just after it ends.
            ProcessStartInfo p = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"),
                "/c ping -n 3 127.0.0.1 >nul & del /q \"" + Exe + "\" & rmdir \"" + Dir + "\"");
            p.CreateNoWindow = true;
            p.UseShellExecute = false;
            p.WorkingDirectory = Environment.SystemDirectory;
            Process.Start(p);
            return 0;
        }

        public static int Sc(string args)
        {
            ProcessStartInfo p = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "sc.exe"), args);
            p.UseShellExecute = false;
            p.CreateNoWindow = true;
            using (Process c = Process.Start(p)) { c.WaitForExit(); return c.ExitCode; }
        }

        static void StopService()
        {
            try
            {
                using (System.ServiceProcess.ServiceController s = new System.ServiceProcess.ServiceController(UpdateService.Name))
                {
                    if (s.Status == System.ServiceProcess.ServiceControllerStatus.Stopped) return;
                    s.Stop();
                    s.WaitForStatus(System.ServiceProcess.ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(20));
                }
            }
            catch (InvalidOperationException) { } // not installed yet
        }

        static void StartService()
        {
            string run = "binPath= \"\\\"" + Exe + "\\\" /service\" start= auto DisplayName= \"Kesh Monitor Update Service\"";
            int code = Sc("create " + UpdateService.Name + " " + run);
            if (code == 1073) code = Sc("config " + UpdateService.Name + " " + run); // already there
            if (code != 0) throw new InvalidOperationException("The update service could not be installed (code " + code + ").");
            Sc("description " + UpdateService.Name + " \"Installs Windows and software updates sent by the Kesh Security admin over the office network.\"");
            Sc("start " + UpdateService.Name);
        }

        static bool IsAdmin()
        {
            using (var id = System.Security.Principal.WindowsIdentity.GetCurrent())
                return new System.Security.Principal.WindowsPrincipal(id)
                    .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
        }

        static void StopInstalled()
        {
            int me = Process.GetCurrentProcess().Id;
            foreach (Process p in Process.GetProcessesByName("KeshClient"))
            {
                using (p)
                {
                    try
                    {
                        if (p.Id == me || !string.Equals(p.MainModule.FileName, Exe, StringComparison.OrdinalIgnoreCase)) continue;
                        p.Kill();
                        p.WaitForExit(5000);
                    }
                    catch (Exception) { }
                }
            }
        }
    }

    static class Native
    {
        [StructLayout(LayoutKind.Sequential)]
        public struct CURSORINFO { public int cbSize; public int flags; public IntPtr hCursor; public int x; public int y; }
        [StructLayout(LayoutKind.Sequential)]
        public struct ICONINFO { public bool fIcon; public int xHotspot; public int yHotspot; public IntPtr hbmMask; public IntPtr hbmColor; }
        [StructLayout(LayoutKind.Sequential)]
        struct POINT { public int X; public int Y; }

        [DllImport("user32.dll")] public static extern IntPtr GetDC(IntPtr h);
        [DllImport("user32.dll")] public static extern int ReleaseDC(IntPtr h, IntPtr dc);
        [DllImport("gdi32.dll")] public static extern bool BitBlt(IntPtr d, int x, int y, int w, int h, IntPtr s, int sx, int sy, int op);
        [DllImport("gdi32.dll")] public static extern bool StretchBlt(IntPtr d, int x, int y, int w, int h, IntPtr s, int sx, int sy, int sw, int sh, int op);
        [DllImport("gdi32.dll")] public static extern int SetStretchBltMode(IntPtr dc, int mode);
        [DllImport("gdi32.dll")] public static extern bool SetBrushOrgEx(IntPtr dc, int x, int y, IntPtr old);
        [DllImport("gdi32.dll")] public static extern bool DeleteObject(IntPtr o);
        [DllImport("user32.dll")] public static extern bool GetCursorInfo(ref CURSORINFO ci);
        [DllImport("user32.dll")] public static extern bool GetIconInfo(IntPtr icon, out ICONINFO ii);
        [DllImport("user32.dll")] public static extern bool DrawIconEx(IntPtr dc, int x, int y, IntPtr icon, int w, int h, int step, IntPtr brush, int flags);
        [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
        [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int w, int hh, uint flags);
        [DllImport("user32.dll")] public static extern bool SetLayeredWindowAttributes(IntPtr h, uint key, byte alpha, uint flags);
        [DllImport("user32.dll")] static extern IntPtr MonitorFromPoint(POINT p, uint flags);
        [DllImport("shcore.dll")] static extern int GetDpiForMonitor(IntPtr m, int type, out uint x, out uint y);

        public static uint DpiFor(Screen s)
        {
            POINT p; p.X = s.Bounds.X + 1; p.Y = s.Bounds.Y + 1;
            uint x, y;
            if (GetDpiForMonitor(MonitorFromPoint(p, 2), 0, out x, out y) == 0 && x > 0) return x;
            return 96;
        }
    }
}
