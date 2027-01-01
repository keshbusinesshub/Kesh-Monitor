// Update service on a team PC. Runs as a Windows service and installs only what the admin panel has signed.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.ServiceProcess;
using System.Threading;
using Microsoft.Win32;

namespace Kesh
{
    sealed class UpdateService : ServiceBase
    {
        public const string Name = "KeshMonitorUpdate";
        public UpdateService() { ServiceName = Name; }

        protected override void OnStart(string[] args)
        {
            Thread t = new Thread(delegate()
            {
                Installer.Sc("failure " + Name + " reset= 86400 actions= restart/60000/restart/60000/restart/60000");
                // After a silent install or update, people who are signed in get the client at once.
                // At start-up nobody is signed in yet, and Windows starts it at sign-in.
                try { Sessions.StartClient(System.Windows.Forms.Application.ExecutablePath); } catch (Exception) { }
                ClientConfig cfg = ClientConfig.Load();
                if (cfg.UpdateKey != null) new Updater(cfg, Path.GetDirectoryName(System.Windows.Forms.Application.ExecutablePath)).Loop();
            });
            t.IsBackground = true;
            t.Start();
        }
    }

    // Starts the client as the person who is signed in, never with the service's own rights.
    // A second copy in the same session closes by itself.
    static class Sessions
    {
        public static void StartClient(string exe)
        {
            IntPtr list;
            int n;
            if (!WTSEnumerateSessions(IntPtr.Zero, 0, 1, out list, out n)) return;
            try
            {
                int size = Marshal.SizeOf(typeof(SessionInfo));
                for (int i = 0; i < n; i++)
                {
                    SessionInfo s = (SessionInfo)Marshal.PtrToStructure(new IntPtr(list.ToInt64() + i * size), typeof(SessionInfo));
                    IntPtr token;
                    if (s.Id == 0 || !WTSQueryUserToken(s.Id, out token)) continue; // nobody signed in there
                    IntPtr env = IntPtr.Zero;
                    try
                    {
                        if (!CreateEnvironmentBlock(out env, token, false)) env = IntPtr.Zero;
                        StartupInfo si = new StartupInfo();
                        si.Size = Marshal.SizeOf(typeof(StartupInfo));
                        si.Desktop = @"winsta0\default";
                        ProcessInfo pi;
                        if (!CreateProcessAsUser(token, exe, "\"" + exe + "\"", IntPtr.Zero, IntPtr.Zero, false, 0x400, env, Path.GetDirectoryName(exe), ref si, out pi)) continue;
                        CloseHandle(pi.Process);
                        CloseHandle(pi.Thread);
                    }
                    finally
                    {
                        if (env != IntPtr.Zero) DestroyEnvironmentBlock(env);
                        CloseHandle(token);
                    }
                }
            }
            finally { WTSFreeMemory(list); }
        }

        [StructLayout(LayoutKind.Sequential)]
        struct SessionInfo { public int Id; public IntPtr Station; public int State; }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct StartupInfo
        {
            public int Size;
            public string Reserved, Desktop, Title;
            public int X, Y, XSize, YSize, XChars, YChars, Fill, Flags;
            public short Show, Reserved2;
            public IntPtr Reserved3, Input, Output, Error;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct ProcessInfo { public IntPtr Process, Thread; public int ProcessId, ThreadId; }

        [DllImport("wtsapi32.dll", SetLastError = true)] static extern bool WTSEnumerateSessions(IntPtr server, int reserved, int version, out IntPtr list, out int count);
        [DllImport("wtsapi32.dll")] static extern void WTSFreeMemory(IntPtr p);
        [DllImport("wtsapi32.dll", SetLastError = true)] static extern bool WTSQueryUserToken(int session, out IntPtr token);
        [DllImport("userenv.dll", SetLastError = true)] static extern bool CreateEnvironmentBlock(out IntPtr env, IntPtr token, bool inherit);
        [DllImport("userenv.dll")] static extern bool DestroyEnvironmentBlock(IntPtr env);
        [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool CreateProcessAsUser(IntPtr token, string app, string line, IntPtr pa, IntPtr ta, bool inherit, int flags, IntPtr env, string dir, ref StartupInfo si, out ProcessInfo pi);
    }

    sealed class Updater
    {
        // What people on this PC are told, written for the client program to show.
        public const string NoticeFile = "update-notice.txt";
        readonly ClientConfig cfg;
        readonly string dir, work;
        readonly RSA key;
        readonly ConcurrentQueue<byte[]> reports = new ConcurrentQueue<byte[]>();
        readonly AutoResetEvent wake = new AutoResetEvent(false);
        volatile bool dead, busy;
        volatile bool restartAsked;   // an installer asked for a restart; Windows itself may not know. Ends with the restart.

        // File arriving now (reader thread only)
        Job job;
        FileStream file;
        string filePath;
        long got;

        public Updater(ClientConfig c, string folder)
        {
            cfg = c;
            dir = folder;
            work = Path.Combine(folder, "updates");
            key = Job.FromPublicText(c.UpdateKey);
        }

        public void Loop()
        {
            try { if (Directory.Exists(work)) Directory.Delete(work, true); } catch (Exception) { }
            Tell("");
            while (true)
            {
                foreach (IPEndPoint ep in Link.Candidates(cfg))
                {
                    try { Session(ep); }
                    catch (Exception ex) { Debug.WriteLine(ex.Message); }
                }
                Thread.Sleep(5000);
            }
        }

        void Session(IPEndPoint ep)
        {
            if (!Net.IsLan(ep.Address)) return;
            using (TcpClient tcp = new TcpClient(AddressFamily.InterNetwork))
            {
                IAsyncResult ar = tcp.BeginConnect(ep.Address, ep.Port, null, null);
                if (!ar.AsyncWaitHandle.WaitOne(3000)) return;
                tcp.EndConnect(ar);
                tcp.ReceiveTimeout = 60000;
                tcp.SendTimeout = 30000;
                using (SslStream ssl = new SslStream(tcp.GetStream(), false,
                    (s, cert, chain, err) => cert != null && Net.Sha256Hex(cert.GetRawCertData()) == cfg.ServerId))
                {
                    ssl.AuthenticateAsClient("KeshMonitor", null, SslProtocols.Tls12, false);
                    byte[] nonce = Job.NewNonce();
                    object gate = new object();
                    MemoryStream ms = new MemoryStream();
                    BinaryWriter w = new BinaryWriter(ms);
                    w.Write(cfg.Key); w.Write(Environment.MachineName); w.Write(Net.ClientVersion); w.Write(nonce);
                    Net.Send(ssl, gate, Net.MsgServiceHello, ms.ToArray());
                    dead = false;
                    SendInfo();
                    Thread reader = new Thread(() => ReadLoop(ssl, nonce));
                    reader.IsBackground = true;
                    reader.Start();
                    try
                    {
                        Stopwatch quiet = Stopwatch.StartNew();
                        while (!dead)
                        {
                            byte[] r;
                            while (reports.TryPeek(out r))
                            {
                                Net.Send(ssl, gate, Net.MsgReport, r);
                                reports.TryDequeue(out r); // kept for the next connection if sending failed
                                quiet.Restart();
                            }
                            if (quiet.ElapsedMilliseconds > 10000) { Net.Send(ssl, gate, Net.MsgPing, null); quiet.Restart(); }
                            wake.WaitOne(1000);
                        }
                    }
                    finally
                    {
                        dead = true;
                        tcp.Close();
                        reader.Join();
                        if (file != null) { DropFile(); busy = false; Tell(""); }
                    }
                }
            }
        }

        void ReadLoop(Stream s, byte[] nonce)
        {
            HashSet<string> used = new HashSet<string>();
            try
            {
                while (!dead)
                {
                    byte[] body;
                    byte type = Net.Receive(s, Net.MaxFromServer, out body);
                    if (type == Net.MsgJob) TakeJob(body, nonce, used);
                    else if (type == Net.MsgJobChunk) TakeChunk(body);
                }
            }
            catch (Exception) { }
            dead = true;
            wake.Set();
        }

        void TakeJob(byte[] body, byte[] nonce, HashSet<string> used)
        {
            Job j;
            try { j = Job.Open(body, key, Environment.MachineName, nonce); }
            catch (Exception ex) { Done("", false, "Refused: " + ex.Message, false); return; }
            if (!used.Add(j.Id)) { Done(j.Id, false, "Refused: this order was already used", false); return; }
            if (busy) { Done(j.Id, false, "Another update is still running on this PC", false); return; }
            busy = true;
            if (j.Action != JobAction.InstallFile) { Run(j, null); return; }
            try
            {
                if (Array.IndexOf(Job.FileTypes, Path.GetExtension(j.FileName).ToLowerInvariant()) < 0) throw new IOException("This file type cannot be installed");
                if (j.FileSize < 1 || j.FileSize > Job.MaxFile) throw new IOException("Bad file size");
                string d = Path.Combine(work, j.Id);
                Directory.CreateDirectory(d);
                filePath = Path.Combine(d, ChatStore.SafeName(j.FileName));
                file = new FileStream(filePath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read);
                file.SetLength(j.FileSize); // fails now, not halfway, when the disk is full
                file.Position = 0;
                job = j;
                got = 0;
                Tell("Receiving an update: " + j.FileName);
            }
            catch (Exception ex) { DropFile(); busy = false; Done(j.Id, false, ex.Message, false); }
        }

        void TakeChunk(byte[] body)
        {
            if (file == null) return;
            Job j = job;
            try
            {
                if (body.Length == 0 || got + body.Length > j.FileSize) throw new IOException("The file broke off");
                file.Write(body, 0, body.Length);
                got += body.Length;
                if (got < j.FileSize) return;
                file.Flush(true);
                file.Position = 0;
                byte[] hash;
                using (SHA256 h = SHA256.Create()) hash = h.ComputeHash(file);
                if (!Job.Same(hash, j.Hash)) throw new IOException("The file was damaged on the way");
                string path = filePath;
                file.Dispose();
                file = null;
                Run(j, path);
            }
            catch (Exception ex) { DropFile(); busy = false; Tell(""); Done(j.Id, false, ex.Message, false); }
        }

        void DropFile()
        {
            if (file != null) { file.Dispose(); file = null; }
            if (filePath != null) { try { Directory.Delete(Path.GetDirectoryName(filePath), true); } catch (Exception) { } filePath = null; }
        }

        // Installing goes on even when the connection to the admin PC is lost. The result is sent later.
        void Run(Job j, string path)
        {
            Thread t = new Thread(delegate()
            {
                bool ok = false, restart = false;
                string text;
                try
                {
                    if (j.Action == JobAction.ScanWindows) text = WindowsUpdate.Scan(this);
                    else if (j.Action == JobAction.InstallWindows) text = WindowsUpdate.Install(this, j, out restart);
                    else if (j.Action == JobAction.InstallFile) text = InstallFile(j, path, out restart);
                    else if (j.Action == JobAction.Restart)
                    {
                        int min = Math.Max(1, Math.Min(1440, j.Minutes));
                        Shutdown("/r /t " + min * 60 + " /c \"Kesh Security: this PC will restart in " + min + " minutes to finish updates. Please save your work.\"");
                        text = "Restarts in " + min + " minutes";
                    }
                    else if (j.Action == JobAction.CancelRestart) { Shutdown("/a"); text = "Restart cancelled"; }
                    else throw new NotSupportedException("Unknown order. Run the new client setup on this PC.");
                    ok = true;
                }
                catch (Exception ex) { text = ex.Message; }
                if (path != null) try { Directory.Delete(Path.GetDirectoryName(path), true); } catch (Exception) { }
                Tell("");
                if (restart) restartAsked = true;
                busy = false;
                Done(j.Id, ok, text, restart);
                if (j.Action != JobAction.ScanWindows) SendInfo();
            });
            t.IsBackground = true;
            t.Start();
        }

        string InstallFile(Job j, string path, out bool restart)
        {
            string exe, args, ext = Path.GetExtension(path).ToLowerInvariant();
            if (ext == ".exe") { exe = path; args = j.Args; }
            else if (ext == ".msu") { exe = Sys("wusa.exe"); args = "\"" + path + "\" /quiet /norestart"; }
            else { exe = Sys("msiexec.exe"); args = (ext == ".msp" ? "/p \"" : "/i \"") + path + "\" /qn /norestart " + j.Args; }
            Tell("Installing an update: " + j.FileName);
            Progress(j.Id, "Installing " + j.FileName);
            int code = RunProgram(exe, args, 90);
            restart = code == 3010 || code == 1641;
            if (code == 0 || restart) return "Installed " + j.FileName;
            if (code == 0x240006) return j.FileName + " was already installed";
            if (code == unchecked((int)0x80240017)) throw new Exception(j.FileName + " is not for this PC's version of Windows");
            throw new Exception(j.FileName + " was not installed (code " + code + ")");
        }

        static string Sys(string name) { return Path.Combine(Environment.SystemDirectory, name); }

        static int RunProgram(string exe, string args, int minutes)
        {
            ProcessStartInfo p = new ProcessStartInfo(exe, args);
            p.UseShellExecute = false;
            p.CreateNoWindow = true;
            p.WorkingDirectory = Path.GetDirectoryName(exe);
            using (Process c = Process.Start(p))
            {
                if (c.WaitForExit(minutes * 60000)) return c.ExitCode;
                try { c.Kill(); } catch (Exception) { }
                throw new Exception("Stopped after " + minutes + " minutes. The installer may be waiting for an answer; check its silent switches.");
            }
        }

        static void Shutdown(string args)
        {
            int code = RunProgram(Sys("shutdown.exe"), args, 1);
            if (code == 1116) throw new Exception("No restart was planned");
            if (code == 1190) throw new Exception("A restart is already planned");
            if (code != 0) throw new Exception("Windows refused (code " + code + ")");
        }

        // ---- reports

        void Put(Action<BinaryWriter> fill)
        {
            MemoryStream ms = new MemoryStream();
            fill(new BinaryWriter(ms));
            reports.Enqueue(ms.ToArray());
            wake.Set();
        }

        public void Progress(string id, string text)
        {
            if (!dead) Put(w => { w.Write(Report.Progress); w.Write(id); w.Write(text); });
        }

        void Done(string id, bool ok, string text, bool restart)
        {
            Put(w => { w.Write(Report.Done); w.Write(id); w.Write(ok); w.Write(text); w.Write(restart); });
        }

        public void SendUpdates(List<UpdateItem> list)
        {
            Put(w =>
            {
                w.Write(Report.Updates); w.Write(list.Count);
                foreach (UpdateItem u in list) { w.Write(u.Id); w.Write(u.Title); w.Write(u.Size); }
            });
        }

        public void Tell(string text)
        {
            try { File.WriteAllText(Path.Combine(dir, NoticeFile), text); } catch (Exception) { }
        }

        void SendInfo()
        {
            List<SoftwareItem> soft = Software();
            string os = WindowsName();
            bool restart = restartAsked || RestartPending();
            Put(w =>
            {
                w.Write(Report.Info); w.Write(os); w.Write(restart); w.Write(soft.Count);
                foreach (SoftwareItem s in soft) { w.Write(s.Name); w.Write(s.Version); w.Write(s.Publisher); }
            });
        }

        static string WindowsName()
        {
            using (RegistryKey k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion"))
            {
                int build;
                int.TryParse(k.GetValue("CurrentBuild") as string, out build);
                return (build >= 22000 ? "Windows 11 " : "Windows 10 ") + (k.GetValue("DisplayVersion") as string) + " (" + build + "." + k.GetValue("UBR") + ")";
            }
        }

        static bool RestartPending()
        {
            foreach (string p in new string[] { @"SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired",
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootPending" })
                using (RegistryKey k = Registry.LocalMachine.OpenSubKey(p)) if (k != null) return true;
            return false;
        }

        static List<SoftwareItem> Software()
        {
            SortedDictionary<string, SoftwareItem> all = new SortedDictionary<string, SoftwareItem>(StringComparer.OrdinalIgnoreCase);
            foreach (RegistryView v in new RegistryView[] { RegistryView.Registry64, RegistryView.Registry32 })
                using (RegistryKey root = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, v))
                using (RegistryKey list = root.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"))
                {
                    if (list == null) continue;
                    foreach (string n in list.GetSubKeyNames())
                        using (RegistryKey k = list.OpenSubKey(n))
                        {
                            SoftwareItem s = new SoftwareItem();
                            s.Name = (k.GetValue("DisplayName") as string ?? "").Trim();
                            if (s.Name.Length == 0 || Convert.ToString(k.GetValue("SystemComponent")) == "1" || k.GetValue("ParentKeyName") != null) continue;
                            s.Version = k.GetValue("DisplayVersion") as string ?? "";
                            s.Publisher = k.GetValue("Publisher") as string ?? "";
                            all[s.Name + "|" + s.Version] = s;
                        }
                }
            return new List<SoftwareItem>(all.Values);
        }
    }

    // Uses the Windows Update that is part of Windows. Windows itself fetches the updates, from wherever
    // this PC normally gets them. This program makes no internet connection.
    static class WindowsUpdate
    {
        static dynamic NewSession()
        {
            dynamic s = Activator.CreateInstance(Type.GetTypeFromProgID("Microsoft.Update.Session", true));
            s.ClientApplicationID = "Kesh Monitor";
            return s;
        }

        static dynamic Find(dynamic session)
        {
            try { return session.CreateUpdateSearcher().Search("IsInstalled=0 and IsHidden=0 and Type='Software'").Updates; }
            catch (System.Runtime.InteropServices.COMException ex)
            {
                throw new Exception("Windows Update could not check on this PC (0x" + ex.ErrorCode.ToString("X8") +
                    "). It needs internet or a local update server; you can also send an .msu file instead.");
            }
        }

        public static string Scan(Updater up)
        {
            up.Progress("", "Checking for Windows updates");
            List<UpdateItem> list = new List<UpdateItem>();
            foreach (dynamic u in Find(NewSession()))
            {
                UpdateItem i = new UpdateItem();
                i.Id = u.Identity.UpdateID; i.Title = u.Title; i.Size = (long)(decimal)u.MaxDownloadSize;
                list.Add(i);
            }
            up.SendUpdates(list);
            return list.Count == 0 ? "Windows is up to date" : list.Count + " Windows update(s) available";
        }

        public static string Install(Updater up, Job j, out bool restart)
        {
            restart = false;
            up.Progress(j.Id, "Preparing Windows updates");
            up.Tell("Installing Windows updates");
            dynamic session = NewSession();
            List<dynamic> todo = new List<dynamic>();
            foreach (dynamic u in Find(session)) if (j.Updates.Contains((string)u.Identity.UpdateID)) todo.Add(u);
            int ok = 0, n = 0;
            string failed = "";
            foreach (dynamic u in todo)
            {
                n++;
                string title = u.Title;
                try
                {
                    if (!(bool)u.EulaAccepted) u.AcceptEula();
                    dynamic one = Activator.CreateInstance(Type.GetTypeFromProgID("Microsoft.Update.UpdateColl", true));
                    one.Add(u);
                    up.Progress(j.Id, "Downloading " + n + " of " + todo.Count + ": " + title);
                    dynamic loader = session.CreateUpdateDownloader();
                    loader.Updates = one;
                    loader.Download();
                    up.Progress(j.Id, "Installing " + n + " of " + todo.Count + ": " + title);
                    dynamic installer = session.CreateUpdateInstaller();
                    installer.Updates = one;
                    dynamic result = installer.Install();
                    if ((bool)result.RebootRequired) restart = true;
                    if ((int)result.ResultCode == 2) ok++;
                    else failed += "\n" + title + " (0x" + ((int)result.HResult).ToString("X8") + ")";
                }
                catch (Exception ex) { failed += "\n" + title + " (0x" + ex.HResult.ToString("X8") + ")"; }
            }
            try { Scan(up); } catch (Exception) { }
            if (failed.Length > 0) throw new Exception(ok + " of " + todo.Count + " installed. Not installed:" + failed);
            return todo.Count == 0 ? "Nothing left to install" : ok + " Windows update(s) installed";
        }
    }
}
