// Kesh Monitor server (admin). Lists the team's PCs and shows their screens live over the LAN.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Windows.Forms;

[assembly: AssemblyTitle("Kesh Monitor Server")]
[assembly: AssemblyDescription("Kesh Security live screen monitor (admin)")]

namespace Kesh
{
    static class Program
    {
        // Options for testing: /local (this PC only), /port <n>, /data <folder>, /makesetup <folder> (write client setup and exit)
        [STAThread]
        static int Main(string[] args)
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            string data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "KeshMonitorServer");
            string first = args.Length > 0 ? args[0].ToLowerInvariant() : "";
            if (first == "/install" || first == "/remove" || first == "/uninstall")
            {
                try
                {
                    if (first == "/install") return AdminInstaller.Install(Array.IndexOf(args, "/desktop") > 0, Array.IndexOf(args, "/openfirewall") > 0);
                    return first == "/remove" ? AdminInstaller.Uninstall() : AdminInstaller.AskUninstall();
                }
                catch (Exception ex)
                {
                    MessageBox.Show(ex.Message, "Kesh Monitor", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    return 1;
                }
            }
            string makeSetup = null;
            string testFiles = null;
            bool local = false;
            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i].ToLowerInvariant();
                if (a == "/firewall") return Firewall.Apply(Application.ExecutablePath);
                if (a == "/local") local = true;
                if (a == "/data" && i + 1 < args.Length) { data = args[++i]; testFiles = Path.Combine(data, "files"); }
                else if (a == "/port" && i + 1 < args.Length) Hub.Port = int.Parse(args[++i]);
                else if (a == "/makesetup" && i + 1 < args.Length) makeSetup = args[++i];
            }
            try
            {
                Identity id = Identity.LoadOrCreate(data);
                Activity.FilePath = Path.Combine(data, "activity.log");
                if (makeSetup != null) { ClientSetup.Write(id, makeSetup, local); return 0; }
                Accounts accounts = new Accounts(data);
                if (AdminInstaller.IsSetup)
                {
                    using (SetupForm f = new SetupForm(accounts, data)) if (f.ShowDialog() != DialogResult.OK) return 0;
                    using (Process.Start(AdminInstaller.Exe)) { }
                    return 0;
                }
                Session session;
                using (LoginForm f = new LoginForm(accounts, accounts.Exists ? LoginMode.SignIn : LoginMode.Create))
                {
                    if (f.ShowDialog() != DialogResult.OK) return 0;
                    session = f.Session;
                }
                if (!local) Firewall.AskOnce(data);
                Hub hub = new Hub(id, local, Path.Combine(data, "messages"), testFiles ?? Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "Kesh Monitor"));
                hub.Start();
                Application.Run(new MainForm(hub, id, accounts, session, local));
                return 0;
            }
            catch (SocketException ex)
            {
                MessageBox.Show("Could not start listening on the network. Is Kesh Monitor Server already open?\n\n" + ex.Message,
                    "Kesh Monitor", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return 1;
            }
            catch (Exception ex)
            {
                MessageBox.Show(ex.Message, "Kesh Monitor", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return 1;
            }
        }
    }

    // ---------------------------------------------------------------- identity and setup

    // The server's own certificate and the team key. Stored encrypted for this Windows user.
    sealed class Identity
    {
        public X509Certificate2 Cert;
        public string ServerId;
        public string Key, Dir;

        public static Identity LoadOrCreate(string dir)
        {
            Directory.CreateDirectory(dir);
            string certFile = Path.Combine(dir, "server.dat"), keyFile = Path.Combine(dir, "team.dat");
            if (!File.Exists(certFile) || !File.Exists(keyFile))
            {
                if (File.Exists(certFile) || File.Exists(keyFile))
                    throw new InvalidOperationException("The server's identity files in " + dir +
                        " are incomplete. Restore both files, or delete both and set up every client again.");
                using (RSA rsa = RSA.Create())
                {
                    rsa.KeySize = 2048;
                    CertificateRequest q = new CertificateRequest("CN=KeshMonitor", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
                    using (X509Certificate2 c = q.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-2), DateTimeOffset.UtcNow.AddYears(20)))
                        Save(certFile, c.Export(X509ContentType.Pfx));
                }
                byte[] k = new byte[32];
                using (RandomNumberGenerator r = RandomNumberGenerator.Create()) r.GetBytes(k);
                Save(keyFile, Encoding.ASCII.GetBytes(BitConverter.ToString(k).Replace("-", "")));
            }
            Identity id = new Identity();
            id.Dir = dir;
            id.Cert = new X509Certificate2(Open(certFile), (string)null, X509KeyStorageFlags.UserKeySet);
            id.Key = Encoding.ASCII.GetString(Open(keyFile));
            id.ServerId = Net.Sha256Hex(id.Cert.RawData);
            return id;
        }

        public static void Save(string file, byte[] plain)
        {
            File.WriteAllBytes(file, ProtectedData.Protect(plain, null, DataProtectionScope.CurrentUser));
        }

        public static byte[] Open(string file)
        {
            return ProtectedData.Unprotect(File.ReadAllBytes(file), null, DataProtectionScope.CurrentUser);
        }
    }

    static class ClientSetup
    {
        public static List<string> LanAddresses()
        {
            List<string> list = new List<string>();
            foreach (NetworkInterface n in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (n.OperationalStatus != OperationalStatus.Up || n.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                foreach (UnicastIPAddressInformation a in n.GetIPProperties().UnicastAddresses)
                {
                    string s = a.Address.ToString();
                    if (a.Address.AddressFamily != AddressFamily.InterNetwork || !Net.IsLan(a.Address) || s.StartsWith("169.254.")) continue;
                    // The real office network has a gateway, so those addresses go first.
                    if (n.GetIPProperties().GatewayAddresses.Count > 0) list.Insert(0, s); else list.Add(s);
                }
            }
            return list;
        }

        public static void Write(Identity id, string dir, bool local)
        {
            Directory.CreateDirectory(dir);
            using (Stream s = Assembly.GetExecutingAssembly().GetManifestResourceStream("KeshClient.exe"))
            using (FileStream f = File.Create(Path.Combine(dir, "KeshClient.exe")))
                s.CopyTo(f);
            string pub = Path.Combine(id.Dir, "update.pub");
            string hosts = local ? "127.0.0.1" : string.Join(",", LanAddresses().ToArray());
            File.WriteAllText(Path.Combine(dir, "client.cfg"),
                "# Kesh Monitor client settings. Keep this file private: it lets a PC join your monitor.\r\n" +
                "hosts=" + hosts + "\r\nport=" + Hub.Port + "\r\nserver_id=" + id.ServerId + "\r\nkey=" + id.Key + "\r\n" +
                (File.Exists(pub) ? "update_key=" + File.ReadAllText(pub).Trim() + "\r\n" : ""));
            Msi.Build(dir, Path.Combine(dir, "KeshMonitorClient.msi"));
        }
    }

    // Opens Windows Firewall for this program, for PCs on the same local network only.
    static class Firewall
    {
        public static void AskOnce(string data)
        {
            string flag = Path.Combine(data, "firewall.done");
            if (File.Exists(flag)) return;
            if (Ask()) File.WriteAllText(flag, "1");
        }

        public static bool Ask()
        {
            if (MessageBox.Show("Allow team PCs on your local network to connect to this PC?\n\n" +
                "This adds a Windows Firewall rule for Kesh Monitor Server, for the local network only. " +
                "Internet addresses stay blocked. Windows will ask for administrator permission.",
                "Kesh Monitor", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return false;
            try
            {
                ProcessStartInfo p = new ProcessStartInfo(Application.ExecutablePath, "/firewall");
                p.UseShellExecute = true;
                p.Verb = "runas";
                using (Process c = Process.Start(p)) { c.WaitForExit(); if (c.ExitCode == 0) return true; }
            }
            catch (System.ComponentModel.Win32Exception) { }
            MessageBox.Show("The firewall rule was not added. Team PCs may not be able to connect.", "Kesh Monitor",
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return false;
        }

        // clears the rules for this program; fails harmlessly if there are none
        public static void Remove(string exe) { Netsh("delete rule name=all program=\"" + exe + "\""); }

        public static int Apply(string exe)
        {
            string prog = " program=\"" + exe + "\"";
            Remove(exe);
            const string add = "add rule name=\"Kesh Monitor Server (LAN only)\" dir=in action=allow profile=any remoteip=localsubnet";
            int a = Netsh(add + prog + " protocol=TCP localport=" + Net.TcpPort);
            int b = Netsh(add + prog + " protocol=UDP localport=" + Net.UdpPort);
            return a == 0 && b == 0 ? 0 : 1;
        }

        static int Netsh(string rule)
        {
            ProcessStartInfo p = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "netsh.exe"), "advfirewall firewall " + rule);
            p.UseShellExecute = false;
            p.CreateNoWindow = true;
            using (Process c = Process.Start(p)) { c.WaitForExit(); return c.ExitCode; }
        }
    }

    // ---------------------------------------------------------------- network

    // One team PC (one signed-in Windows user on it). Stays in the list after it goes offline.
    sealed class Peer
    {
        public readonly string Machine, User;
        public string Address = "";
        public DateTime LastSeen = DateTime.Now;
        public volatile bool Online;
        public volatile string Status = "";
        public volatile int Screens = 1;
        public volatile Rectangle[] Layout = new Rectangle[0];  // each screen's place in the whole desktop; empty = client does not tell
        public int Shown = -1;                  // screen in the picture, -1 = all together. Used with CanvasLock.
        public volatile int Version;            // goes up each time the picture or status changes
        public long Frames, Bytes;
        public readonly object CanvasLock = new object();
        public Bitmap Canvas;
        public Connection Conn;
        public readonly ChatStore Chat;
        public readonly string Key;
        public readonly ChatStore Relay;        // messages from other team PCs, waiting for this one
        public volatile bool TeamChat;          // client can chat with other team PCs
        public volatile bool OldClient;         // installed before messages existed
        StreamSettings wanted = new StreamSettings();

        public Peer(string machine, string user, string key, ChatStore chat, ChatStore relay)
        {
            Machine = machine; User = user; Key = key; Chat = chat; Relay = relay;
        }

        public StreamSettings Wanted { get { return wanted; } }

        public void Want(StreamSettings s)
        {
            wanted = s;
            Connection c = Conn;
            if (c != null) ThreadPool.QueueUserWorkItem(delegate { c.SendSettings(); });
        }

        public static Size Desktop(Rectangle[] layout)
        {
            Size s = Size.Empty;
            foreach (Rectangle r in layout) s = new Size(Math.Max(s.Width, r.Right), Math.Max(s.Height, r.Bottom));
            return s;
        }

        // The part of the picture that shows this screen (-1 = everything). Empty = not in the picture now.
        // Call with CanvasLock.
        public RectangleF Part(int screen)
        {
            RectangleF all = new RectangleF(0, 0, Canvas.Width, Canvas.Height);
            Rectangle[] l = Layout;
            if (screen < 0 || l.Length < 2 || Shown == screen) return all;
            if (Shown >= 0 || screen >= l.Length) return RectangleF.Empty;
            Size d = Desktop(l);
            float kx = (float)Canvas.Width / d.Width, ky = (float)Canvas.Height / d.Height;
            return new RectangleF(l[screen].X * kx, l[screen].Y * ky, l[screen].Width * kx, l[screen].Height * ky);
        }

        public void Apply(byte[] frame)
        {
            BinaryReader r = new BinaryReader(new MemoryStream(frame));
            int w = r.ReadInt32(), h = r.ReadInt32();
            bool key = r.ReadBoolean();
            int screens = r.ReadInt32(), count = r.ReadInt32();
            if (w < 1 || h < 1 || w > 3840 || h > 2160 || count < 0 || count > 4096) throw new InvalidDataException("Bad picture");
            lock (CanvasLock)
            {
                if (Canvas == null || Canvas.Width != w || Canvas.Height != h)
                {
                    if (!key) throw new InvalidDataException("Bad picture order");
                    if (Canvas != null) Canvas.Dispose();
                    Canvas = new Bitmap(w, h, PixelFormat.Format32bppPArgb);
                }
                using (Graphics g = Graphics.FromImage(Canvas))
                {
                    g.CompositingMode = CompositingMode.SourceCopy;
                    for (int i = 0; i < count; i++)
                    {
                        int x = r.ReadInt32(), y = r.ReadInt32(), len = r.ReadInt32();
                        if (len < 0 || len > frame.Length) throw new InvalidDataException("Bad picture part");
                        using (MemoryStream ms = new MemoryStream(r.ReadBytes(len)))
                        using (Image img = Image.FromStream(ms, false, false))
                            g.DrawImage(img, new Rectangle(x, y, img.Width, img.Height));
                    }
                }
                int one = -1;
                List<Rectangle> places = new List<Rectangle>();
                if (r.BaseStream.Length - r.BaseStream.Position >= 8)
                {
                    one = r.ReadInt32();
                    int n = r.ReadInt32();
                    if (n < 0 || n > 16 || one >= n) throw new InvalidDataException("Bad screen list");
                    for (int i = 0; i < n; i++)
                    {
                        Rectangle p = new Rectangle(r.ReadInt32(), r.ReadInt32(), r.ReadInt32(), r.ReadInt32());
                        if (p.X < 0 || p.Y < 0 || p.Width < 1 || p.Height < 1 || p.Right > 200000 || p.Bottom > 200000) throw new InvalidDataException("Bad screen list");
                        places.Add(p);
                    }
                }
                Shown = Math.Max(-1, one);
                Layout = places.ToArray();
            }
            Screens = Math.Max(1, Math.Min(16, screens));
            Status = "";
            Interlocked.Increment(ref Frames);
            Interlocked.Add(ref Bytes, frame.Length);
            Version++;
        }
    }

    // What one team PC can send and receive: its messages with the admin, and those with other team PCs.
    // The other PCs' messages pass through here; the admin panel does not show them.
    sealed class PeerSource : IChatSource
    {
        readonly Hub hub;
        readonly Peer peer;
        public PeerSource(Hub h, Peer p) { hub = h; peer = p; }

        public ChatMessage Next(bool named, out ChatStore store, out string who)
        {
            store = peer.Chat; who = "";
            ChatMessage m = store.NextWaiting();
            if (m != null || !named) return m;
            store = peer.Relay;
            m = store.NextWaiting();
            if (m != null) who = m.Who;
            return m;
        }

        public IChatInbox Route(string who)
        {
            if (who.Length == 0) return peer.Chat;
            return hub.RelayTo(who, peer);
        }
        public string Author(string who) { return hub.AuthorFor(who, peer); }
        public byte[] Team() { return hub.TeamFor(peer); }
        public event Action Queued
        {
            add { peer.Chat.Queued += value; peer.Relay.Queued += value; }
            remove { peer.Chat.Queued -= value; peer.Relay.Queued -= value; }
        }
    }

    sealed class Connection
    {
        readonly TcpClient tcp;
        readonly SslStream ssl;
        readonly object gate = new object();
        Peer peer;
        ChatChannel chat;

        readonly Hub hub;
        public Connection(Hub h, TcpClient t, SslStream s) { hub = h; tcp = t; ssl = s; }
        public void Attach(Peer p) { peer = p; }
        public void Close() { try { tcp.Close(); } catch (Exception) { } }

        public void SendSettings()
        {
            // Reads the newest settings inside the lock, so two quick changes can never arrive swapped.
            try { lock (gate) Net.Send(ssl, gate, Net.MsgSettings, peer.Wanted.ToBytes()); }
            catch (Exception) { Close(); }
        }

        public void Run()
        {
            SendSettings();
            if (!peer.OldClient)
            {
                chat = new ChatChannel(new PeerSource(hub, peer), peer.TeamChat, (t, b) => Net.Send(ssl, gate, t, b), Close);
                Net.Send(ssl, gate, Net.MsgChatReady, peer.TeamChat ? BitConverter.GetBytes(3) : null);
                chat.Start();
            }
            try { ReadLoop(); }
            finally { if (chat != null) chat.Close(); }
        }

        void ReadLoop()
        {
            while (true)
            {
                byte[] body;
                byte type = Net.Receive(ssl, Net.MaxFromClient, out body);
                if (type == Net.MsgFrame)
                {
                    peer.Apply(body);
                    Net.Send(ssl, gate, Net.MsgAck, null);
                }
                else if (type == Net.MsgStatus)
                {
                    string s = Encoding.UTF8.GetString(body);
                    peer.Status = s.Length > 60 ? s.Substring(0, 60) : s;
                    peer.Version++;
                }
                else if (type == Net.MsgPing) Net.Send(ssl, gate, Net.MsgPing, null);
                else if (chat != null && type >= Net.MsgChat && type <= Net.MsgChatDone) chat.Receive(type, body);
            }
        }
    }

    sealed partial class Hub
    {
        readonly Identity id;
        readonly bool local;
        readonly Dictionary<string, Peer> peers = new Dictionary<string, Peer>(StringComparer.OrdinalIgnoreCase);
        int open;

        readonly string chatDir, filesDir, relayDir;
        readonly Dictionary<string, ChatStore> relays = new Dictionary<string, ChatStore>();
        public static int Port = Net.TcpPort;   // the search port is always the next one

        public Hub(Identity i, bool localOnly, string messages, string files)
        {
            id = i; local = localOnly; chatDir = messages; filesDir = files;
            relayDir = Path.Combine(messages, "relay");
            Directory.CreateDirectory(relayDir);
            LoadKnown();
        }

        Peer NewPeer(string machine, string user)
        {
            string key = Net.KeyOf(machine, user);
            return new Peer(machine, user, key, new ChatStore(Path.Combine(chatDir, key + ".dat"),
                Path.Combine(filesDir, ChatStore.SafeName(machine + " - " + user.Replace('\\', '_').Replace('/', '_')))), Relay(key));
        }

        // Call with peers locked.
        ChatStore Relay(string key)
        {
            ChatStore s;
            if (relays.TryGetValue(key, out s)) return s;
            s = new ChatStore(Path.Combine(relayDir, key + ".dat"), Path.Combine(relayDir, key), true);
            s.RelayFailed = m => TellSender(key, m);
            return relays[key] = s;
        }

        public IChatInbox RelayTo(string key, Peer from)
        {
            if (!Net.IsKey(key) || key == from.Key) return null;
            lock (peers)
            {
                foreach (Peer p in peers.Values) if (p.Key == key) return p.TeamChat ? p.Relay : null;
                if (known.ContainsKey(key)) return Relay(key);
            }
            return GroupFor(key, from);
        }

        const string NoticeMark = "[Kesh Monitor] ";

        // The other PC refused a message (for example its disk is full): tell the one who wrote it.
        void TellSender(string to, ChatMessage m)
        {
            string sender = m.Who.Split('|')[0];
            if (!Net.IsKey(sender) || m.Text.StartsWith(NoticeMark)) return;
            KnownPc pc;
            lock (peers) if (!known.TryGetValue(to, out pc)) return;
            Tell(sender, pc, m.IsFile ? m.FileName : m.Text.Length > 60 ? m.Text.Substring(0, 60) + "..." : m.Text);
        }

        void Tell(string sender, KnownPc pc, string what)
        {
            ChatStore s;
            lock (peers) s = Relay(sender);
            s.AddReceived(Guid.NewGuid().ToString("N"), NoticeMark + "Not delivered: " + what, "", 0, "", pc.Key + "|" + pc.Machine + "|" + pc.User);
        }

        public byte[] TeamFor(Peer me)
        {
            List<Peer> list = Peers().FindAll(p => p != me);
            list.Sort((a, b) => string.CompareOrdinal(a.Key, b.Key));
            MemoryStream ms = new MemoryStream();
            BinaryWriter w = new BinaryWriter(ms);
            int n = Math.Min(list.Count, 300);
            w.Write(n);
            for (int i = 0; i < n; i++)
            {
                w.Write(list[i].Key); w.Write(list[i].Machine); w.Write(list[i].User);
                w.Write(list[i].Online); w.Write(list[i].TeamChat);
            }
            WriteGroups(w, me);
            return ms.ToArray();
        }

        public List<Peer> Peers() { lock (peers) return new List<Peer>(peers.Values); }

        public void Start()
        {
            IPAddress bind = local ? IPAddress.Loopback : IPAddress.Any;
            TcpListener listener = new TcpListener(bind, Port);
            listener.ExclusiveAddressUse = true;
            listener.Start();
            UdpClient udp = new UdpClient(new IPEndPoint(bind, Port + 1));
            Background(delegate { AcceptLoop(listener); });
            Background(delegate { DiscoveryLoop(udp); });
        }

        static void Background(ThreadStart work)
        {
            Thread t = new Thread(work);
            t.IsBackground = true;
            t.Start();
        }

        void AcceptLoop(TcpListener listener)
        {
            while (true)
            {
                TcpClient c;
                try { c = listener.AcceptTcpClient(); }
                catch (SocketException) { Thread.Sleep(200); continue; }
                TcpClient tcp = c;
                IPEndPoint from = null;
                try { from = tcp.Client.RemoteEndPoint as IPEndPoint; }
                catch (SocketException) { }
                if (from == null || !Net.IsLan(from.Address) || Volatile.Read(ref open) >= 300) { tcp.Close(); continue; }
                Interlocked.Increment(ref open);
                Background(delegate
                {
                    try { Serve(tcp, from); }
                    catch (Exception ex) { Debug.WriteLine(ex.Message); }
                    finally { tcp.Close(); Interlocked.Decrement(ref open); }
                });
            }
        }

        void Serve(TcpClient tcp, IPEndPoint from)
        {
            tcp.NoDelay = true;
            tcp.ReceiveTimeout = 30000;
            tcp.SendTimeout = 15000;
            using (SslStream ssl = new SslStream(tcp.GetStream(), false))
            {
                ssl.AuthenticateAsServer(id.Cert, false, SslProtocols.Tls12, false);
                byte[] body;
                byte first = Net.Receive(ssl, 4096, out body);
                if (first == Net.MsgServiceHello) { ServeUpdater(tcp, ssl, body); return; }
                if (first != Net.MsgHello) return;
                BinaryReader r = new BinaryReader(new MemoryStream(body));
                if (!Net.SameSecret(r.ReadString(), id.Key)) return;
                string machine = Clean(r.ReadString()), user = Clean(r.ReadString());
                int ver = r.BaseStream.Length - r.BaseStream.Position < 4 ? 1 : r.ReadInt32();

                Connection conn = new Connection(this, tcp, ssl);
                Connection old;
                Peer peer;
                lock (peers)
                {
                    string name = machine + "\\" + user;
                    if (!peers.TryGetValue(name, out peer)) peers[name] = peer = NewPeer(machine, user);
                    peer.OldClient = ver < 2;
                    peer.TeamChat = ver >= 3;
                    Remember(peer, ver);
                    conn.Attach(peer);
                    old = peer.Conn;
                    peer.Conn = conn;
                    peer.Address = from.Address.ToString();
                    peer.Status = "Connecting";
                    peer.Online = true;
                    peer.Version++;
                }
                if (old != null) old.Close();
                try { conn.Run(); }
                finally
                {
                    lock (peers)
                    {
                        if (peer.Conn == conn) { peer.Conn = null; peer.LastSeen = DateTime.Now; peer.Online = false; peer.Status = ""; peer.Version++; }
                    }
                }
            }
        }

        static string Clean(string s)
        {
            StringBuilder b = new StringBuilder();
            foreach (char c in s) if (!char.IsControl(c) && c != '|' && b.Length < 64) b.Append(c);
            return b.ToString();
        }

        // Answers clients that are looking for this server, so it still works if this PC's address changes.
        void DiscoveryLoop(UdpClient udp)
        {
            while (true)
            {
                try
                {
                    IPEndPoint from = new IPEndPoint(IPAddress.Any, 0);
                    string q = Encoding.ASCII.GetString(udp.Receive(ref from));
                    if (q != Net.DiscoverAsk + id.ServerId || !Net.IsLan(from.Address)) continue;
                    byte[] a = Encoding.ASCII.GetBytes(Net.DiscoverReply + id.ServerId);
                    udp.Send(a, a.Length, from);
                }
                catch (SocketException) { Thread.Sleep(50); }
            }
        }
    }
}
