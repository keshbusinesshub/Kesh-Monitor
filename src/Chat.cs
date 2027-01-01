// Messages and attachments between the admin and one PC. Used by both programs.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace Kesh
{
    enum ChatState : byte { Waiting = 0, Delivered = 1, Failed = 2 }

    sealed class ChatMessage
    {
        public string Id;
        public bool Mine;            // written on this PC
        public DateTime Time;
        public string Text = "";
        public string FileName = ""; // empty = text only
        public long FileSize;
        public string FilePath = "";
        public string Who = "";      // relayed and group messages: the writer, key|machine|user[|group key|group name]
        public volatile ChatState State;
        public volatile int Progress;
        public bool IsFile { get { return FileName.Length > 0; } }
    }

    // A place where arriving messages are put.
    interface IChatInbox
    {
        bool Relay { get; }
        string FilesDir { get; }
        bool Has(string id);
        bool HasRoom(long size);
        bool AddReceived(string id, string text, string name, long size, string path, string who);
    }

    // Where a connection gets the messages to send, and where it puts the ones that arrive.
    interface IChatSource
    {
        ChatMessage Next(bool named, out ChatStore store, out string who);
        IChatInbox Route(string who);    // null = refuse
        string Author(string who);       // the writer to keep with a message that arrives
        byte[] Team();                   // the team list to send, or null
        event Action Queued;
    }

    // One conversation, kept on disk encrypted for this Windows user.
    // As a relay it holds messages between team PCs only until they are delivered, then forgets them.
    sealed class ChatStore : IChatInbox
    {
        public const int MaxText = 4000;
        public const long MaxFile = 200L * 1024 * 1024;
        readonly string file;
        public string FilesDir { get; private set; }
        readonly object gate = new object();
        readonly List<ChatMessage> list = new List<ChatMessage>();
        readonly Dictionary<string, ChatMessage> byId = new Dictionary<string, ChatMessage>();
        int unread, version;
        bool titleSaved;
        public bool Relay { get; private set; }
        string title = "";
        public string Title
        {
            get { return title; }
            set { if (title != value) { title = value; titleSaved = false; } }
        }
        public event Action Queued;
        public Action<ChatMessage> RelayFailed = null;

        public ChatStore(string path, string filesDir, bool relay = false)
        {
            Relay = relay;
            file = path;
            FilesDir = filesDir;
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            if (File.Exists(path)) foreach (string line in File.ReadAllLines(path))
            {
                // A damaged line (for example after a power cut) loses that line only.
                try { Load(ProtectedData.Unprotect(Convert.FromBase64String(line), null, DataProtectionScope.CurrentUser)); }
                catch (Exception) { }
            }
            if (!relay) return;
            foreach (ChatMessage m in list.FindAll(q => q.State != ChatState.Waiting)) { list.Remove(m); byId.Remove(m.Id); }
            CleanRelay();
        }

        // Removes relayed files that no waiting message needs any more, for example after a crash.
        void CleanRelay()
        {
            if (!Directory.Exists(FilesDir)) return;
            foreach (string f in Directory.GetFiles(FilesDir))
                if (!list.Exists(m => string.Equals(m.FilePath, f, StringComparison.OrdinalIgnoreCase)))
                    try { File.Delete(f); } catch (Exception) { }
        }

        // Keeps one PC from filling the admin PC's disk with messages for a PC that is off.
        public bool HasRoom(long size)
        {
            if (!Relay) return true;
            lock (gate)
            {
                foreach (ChatMessage m in list) size += m.FileSize;
                return list.Count < 1000 && size <= 2L * 1024 * 1024 * 1024;
            }
        }

        public int Version { get { return Volatile.Read(ref version); } }
        public int Unread { get { lock (gate) return unread; } }
        public bool Has(string id) { lock (gate) return byId.ContainsKey(id); }

        void Load(byte[] rec)
        {
            BinaryReader r = new BinaryReader(new MemoryStream(rec));
            byte kind = r.ReadByte();
            if (kind == 1)
            {
                ChatMessage m = new ChatMessage();
                m.Id = r.ReadString(); m.Mine = r.ReadBoolean(); m.Time = new DateTime(r.ReadInt64(), DateTimeKind.Utc);
                m.Text = r.ReadString(); m.FileName = r.ReadString(); m.FileSize = r.ReadInt64(); m.FilePath = r.ReadString();
                m.State = (ChatState)r.ReadByte();
                if (r.BaseStream.Position < r.BaseStream.Length) m.Who = r.ReadString();
                if (byId.ContainsKey(m.Id)) return;
                list.Add(m); byId[m.Id] = m;
                if (!m.Mine) unread++;
            }
            else if (kind == 2)
            {
                ChatMessage m;
                if (byId.TryGetValue(r.ReadString(), out m)) m.State = (ChatState)r.ReadByte();
            }
            else if (kind == 3) unread = 0;
            else if (kind == 4) { Title = r.ReadString(); titleSaved = true; }
        }

        void Append(Action<BinaryWriter> fill)
        {
            MemoryStream ms = new MemoryStream();
            fill(new BinaryWriter(ms));
            byte[] enc = ProtectedData.Protect(ms.ToArray(), null, DataProtectionScope.CurrentUser);
            File.AppendAllText(file, Convert.ToBase64String(enc) + "\n");
        }

        bool Add(ChatMessage m)
        {
            lock (gate)
            {
                if (byId.ContainsKey(m.Id)) return false;
                if (Title.Length > 0 && !titleSaved) { Append(w => { w.Write((byte)4); w.Write(Title); }); titleSaved = true; }
                Append(w =>
                {
                    w.Write((byte)1); w.Write(m.Id); w.Write(m.Mine); w.Write(m.Time.Ticks);
                    w.Write(m.Text); w.Write(m.FileName); w.Write(m.FileSize); w.Write(m.FilePath); w.Write((byte)m.State); w.Write(m.Who);
                });
                list.Add(m); byId[m.Id] = m;
                if (!m.Mine) unread++;
            }
            Interlocked.Increment(ref version);
            return true;
        }

        // Queues a message. It is sent now, or as soon as the other PC is connected.
        public void Send(string text, string path)
        {
            ChatMessage m = new ChatMessage();
            m.Id = Guid.NewGuid().ToString("N");
            m.Mine = true;
            m.Time = DateTime.UtcNow;
            m.Text = text ?? "";
            if (m.Text.Length > MaxText) m.Text = m.Text.Substring(0, MaxText);
            if (path != null)
            {
                m.FilePath = Path.GetFullPath(path);
                m.FileName = Path.GetFileName(m.FilePath);
                m.FileSize = new FileInfo(m.FilePath).Length;
                if (m.FileSize > MaxFile) throw new IOException(m.FileName + " is larger than " + SizeText(MaxFile) + ".");
            }
            Add(m);
            Wake();
        }

        public bool AddReceived(string id, string text, string name, long size, string path, string who)
        {
            ChatMessage m = new ChatMessage();
            m.Id = id; m.Time = DateTime.UtcNow; m.Text = text; m.FileName = name; m.FileSize = size; m.FilePath = path;
            m.State = ChatState.Delivered;
            if (Relay) { m.Mine = true; m.State = ChatState.Waiting; }
            m.Who = who;
            bool added = Add(m);
            if (Relay) Wake();
            return added;
        }

        public void SetState(ChatMessage m, ChatState s)
        {
            if (Relay && s != ChatState.Waiting) { Forget(m, s); return; }
            lock (gate)
            {
                m.State = s;
                m.Progress = 0;
                Append(w => { w.Write((byte)2); w.Write(m.Id); w.Write((byte)s); });
            }
            Interlocked.Increment(ref version);
            if (s == ChatState.Waiting) Wake();
        }

        void Forget(ChatMessage m, ChatState s)
        {
            lock (gate)
            {
                list.Remove(m);
                byId.Remove(m.Id);
                try
                {
                    if (list.Count == 0) File.Delete(file);
                    else Append(w => { w.Write((byte)2); w.Write(m.Id); w.Write((byte)s); });
                }
                catch (IOException) { } // at worst it is offered again after a restart, and refused as a repeat
            }
            try { if (m.IsFile) File.Delete(m.FilePath); } catch (Exception) { }
            if (s == ChatState.Failed && RelayFailed != null) RelayFailed(m);
        }

        public void SetProgress(ChatMessage m, int percent)
        {
            if (m.Progress == percent) return;
            m.Progress = percent;
            Interlocked.Increment(ref version);
        }

        public void MarkRead()
        {
            lock (gate)
            {
                if (unread == 0) return;
                unread = 0;
                try { Append(w => w.Write((byte)3)); } catch (IOException) { }
            }
            Interlocked.Increment(ref version);
        }

        public ChatMessage NextWaiting()
        {
            lock (gate) return list.Find(m => m.Mine && m.State == ChatState.Waiting);
        }

        public List<ChatMessage> Last(int n)
        {
            lock (gate) return list.GetRange(Math.Max(0, list.Count - n), Math.Min(n, list.Count));
        }

        void Wake() { Action q = Queued; if (q != null) q(); }

        public static string SizeText(long b)
        {
            return b < 1024 ? b + " bytes" : b < 1024 * 1024 ? (b / 1024.0).ToString("0") + " KB" : (b / 1048576.0).ToString("0.#") + " MB";
        }

        // Makes a file name from the other PC safe to use here: no folders, no hidden tricks.
        public static string SafeName(string name)
        {
            StringBuilder b = new StringBuilder();
            foreach (char c in (name ?? "").Substring((name ?? "").LastIndexOfAny(new char[] { '\\', '/' }) + 1))
            {
                if ((c >= 0x202A && c <= 0x202E) || (c >= 0x2066 && c <= 0x2069) || c == 0x200E || c == 0x200F) continue;
                b.Append(c < 32 || Array.IndexOf(Path.GetInvalidFileNameChars(), c) >= 0 ? '_' : c);
            }
            string s = b.ToString().Trim().TrimEnd('.', ' ');
            if (s.Length == 0) s = "file";
            string stem = s.Split('.')[0].Trim().ToUpperInvariant();
            if (Array.IndexOf(new string[] { "CON", "PRN", "AUX", "NUL" }, stem) >= 0
                || (stem.Length == 4 && (stem.StartsWith("COM") || stem.StartsWith("LPT")))) s = "_" + s;
            if (s.Length > 120)
            {
                string ext = Path.GetExtension(s);
                if (ext.Length > 20) ext = "";
                s = s.Substring(0, 120 - ext.Length) + ext;
            }
            return s;
        }
    }

    // Sends and receives messages over one connection. A message counts as delivered only when the other
    // side says it is saved, so a broken connection never loses or repeats one.
    sealed class ChatChannel
    {
        const int Chunk = 32 * 1024;
        readonly IChatSource source;
        readonly bool named;         // both sides know about messages between team PCs
        byte[] lastTeam;
        readonly Action<byte, byte[]> send;
        readonly Action abort;
        readonly ConcurrentQueue<byte[]> replies = new ConcurrentQueue<byte[]>();
        readonly AutoResetEvent wake = new AutoResetEvent(false);
        volatile bool closed;
        volatile string sending;
        volatile int result;         // 0 = no answer yet, 1 = saved, 2 = refused

        // File arriving now (reader thread only)
        FileStream part;
        IChatInbox store;
        string inId, inText, inName, inWho, partPath;
        long inSize, got;

        public ChatChannel(IChatSource s, bool withNames, Action<byte, byte[]> sender, Action onError)
        {
            source = s; named = withNames; send = sender; abort = onError;
        }

        public void Start()
        {
            source.Queued += OnQueued;
            Thread t = new Thread(Work);
            t.IsBackground = true;
            t.Start();
        }

        void OnQueued() { wake.Set(); }

        // Call after the reading thread has stopped.
        public void Close()
        {
            closed = true;
            source.Queued -= OnQueued;
            wake.Set();
            DropPart();
        }

        void Work()
        {
            try
            {
                while (!closed)
                {
                    Answer();
                    SendTeam();
                    ChatStore from;
                    string who;
                    ChatMessage m = source.Next(named, out from, out who);
                    if (m == null) wake.WaitOne(1000); else SendOne(from, m, who);
                }
            }
            catch (Exception) { if (!closed) abort(); }
        }

        void SendTeam()
        {
            byte[] t = named ? source.Team() : null;
            if (t == null || (lastTeam != null && Convert.ToBase64String(t) == Convert.ToBase64String(lastTeam))) return;
            send(Net.MsgTeam, t);
            lastTeam = t;
        }

        void Answer()
        {
            byte[] r;
            while (replies.TryDequeue(out r)) send(Net.MsgChatDone, r);
        }

        void SendOne(ChatStore store, ChatMessage m, string who)
        {
            FileStream f = null;
            try
            {
                long size = 0;
                if (m.IsFile)
                {
                    try
                    {
                        f = new FileStream(m.FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                        size = f.Length;
                        if (size > ChatStore.MaxFile) throw new IOException("Too large");
                    }
                    catch (Exception) { store.SetState(m, ChatState.Failed); return; }
                }
                result = 0;
                sending = m.Id;
                MemoryStream ms = new MemoryStream();
                BinaryWriter w = new BinaryWriter(ms);
                w.Write(m.Id); w.Write(m.Text); w.Write(m.FileName); w.Write(size);
                if (named) w.Write(who);
                send(Net.MsgChat, ms.ToArray());

                byte[] buf = new byte[32 + Chunk];
                Encoding.ASCII.GetBytes(m.Id).CopyTo(buf, 0);
                long left = size;
                while (left > 0 && result == 0 && !closed)
                {
                    Answer();
                    int n = 0;
                    try { n = f.Read(buf, 32, (int)Math.Min(Chunk, left)); }
                    catch (IOException) { }
                    byte[] piece = new byte[32 + n];
                    Buffer.BlockCopy(buf, 0, piece, 0, piece.Length);
                    send(Net.MsgChatChunk, piece); // an empty piece tells the other side the file broke off
                    if (n == 0) break;
                    left -= n;
                    store.SetProgress(m, (int)((size - left) * 100 / size));
                }
                while (result == 0 && !closed) { Answer(); wake.WaitOne(200); }
                if (f != null) f.Dispose(); // a relayed file is deleted once it is delivered
                if (result != 0) store.SetState(m, result == 1 ? ChatState.Delivered : ChatState.Failed);
            }
            finally
            {
                sending = null;
                if (f != null) f.Dispose();
            }
        }

        // Called by the connection's reading thread. Never sends by itself, so reading can never get stuck.
        public void Receive(byte type, byte[] body)
        {
            if (type == Net.MsgChatDone)
            {
                if (body.Length == 33 && Encoding.ASCII.GetString(body, 0, 32) == sending) { result = body[32] == 1 ? 1 : 2; wake.Set(); }
                return;
            }
            if (type == Net.MsgChat)
            {
                DropPart();
                BinaryReader r = new BinaryReader(new MemoryStream(body));
                string id = r.ReadString(), text = r.ReadString(), name = r.ReadString();
                long size = r.ReadInt64();
                string who = named ? r.ReadString() : "";
                if (!Net.IsKey(id) || text.Length > ChatStore.MaxText) throw new InvalidDataException("Bad message");
                store = source.Route(who);
                if (store == null) { Reply(id, false); return; }
                if (store.Has(id)) { Reply(id, true); return; }
                try
                {
                    if (!store.HasRoom(Math.Max(0, size))) { Reply(id, false); return; }
                    if (name.Length == 0) { store.AddReceived(id, text, "", 0, "", source.Author(who)); Reply(id, true); return; }
                    if (size < 0 || size > ChatStore.MaxFile) { Reply(id, false); return; }
                    Directory.CreateDirectory(store.FilesDir);
                    partPath = Path.Combine(store.FilesDir, Guid.NewGuid().ToString("N") + ".part");
                    part = new FileStream(partPath, FileMode.CreateNew, FileAccess.Write);
                    inId = id; inText = text; inWho = source.Author(who); inName = ChatStore.SafeName(name); inSize = size; got = 0;
                    if (size == 0) Finish();
                }
                catch (Exception) { DropPart(); Reply(id, false); }
                return;
            }
            if (type == Net.MsgChatChunk)
            {
                if (part == null || body.Length < 32 || Encoding.ASCII.GetString(body, 0, 32) != inId) return;
                string id = inId;
                int n = body.Length - 32;
                if (n == 0 || got + n > inSize) { DropPart(); Reply(id, false); return; }
                try
                {
                    part.Write(body, 32, n);
                    got += n;
                    if (got == inSize) Finish();
                }
                catch (Exception) { DropPart(); Reply(id, false); }
            }
        }

        void Finish()
        {
            part.Dispose();
            part = null;
            // Marks the file as coming from another PC, so Windows checks it before running it.
            try { MarkForeign(partPath); } catch (Exception) { }
            string stem = Path.GetFileNameWithoutExtension(inName), ext = Path.GetExtension(inName);
            string target = Path.Combine(store.FilesDir, store.Relay ? Guid.NewGuid().ToString("N") : inName);
            for (int i = 2; File.Exists(target) || Directory.Exists(target); i++)
                target = Path.Combine(store.FilesDir, stem + " (" + i + ")" + ext);
            File.Move(partPath, target);
            partPath = null;
            if (!store.AddReceived(inId, inText, store.Relay ? inName : Path.GetFileName(target), inSize, target, inWho)) File.Delete(target);
            Reply(inId, true);
        }

        static void MarkForeign(string path)
        {
            using (Microsoft.Win32.SafeHandles.SafeFileHandle h = CreateFile(path + ":Zone.Identifier", 0x40000000, 0, IntPtr.Zero, 2, 0x80, IntPtr.Zero))
            {
                if (h.IsInvalid) return;
                using (FileStream s = new FileStream(h, FileAccess.Write))
                {
                    byte[] b = Encoding.ASCII.GetBytes("[ZoneTransfer]\r\nZoneId=3\r\n");
                    s.Write(b, 0, b.Length);
                }
            }
        }

        [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
        static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr sec, uint mode, uint flags, IntPtr template);

        void DropPart()
        {
            if (part != null) { part.Dispose(); part = null; }
            if (partPath != null)
            {
                try { File.Delete(partPath); } catch (Exception) { }
                partPath = null;
            }
        }

        void Reply(string id, bool ok)
        {
            byte[] r = new byte[33];
            Encoding.ASCII.GetBytes(id).CopyTo(r, 0);
            r[32] = (byte)(ok ? 1 : 0);
            replies.Enqueue(r);
            wake.Set();
        }
    }
}
