// Code shared by the client and the server: message format, LAN check, settings.
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;

[assembly: TargetFramework(".NETFramework,Version=v4.7.2", FrameworkDisplayName = ".NET Framework 4.7.2")]
[assembly: AssemblyCompany("Kesh Security")]
[assembly: AssemblyProduct("Kesh Monitor")]
[assembly: AssemblyVersion("1.6.0.0")]
[assembly: AssemblyFileVersion("1.6.0.0")]

namespace Kesh
{
    static class Net
    {
        public const int TcpPort = 47800;
        public const int UdpPort = 47801;
        public const string DiscoverAsk = "KESHMON1?";
        public const string DiscoverReply = "KESHMON1!";

        // Client -> server
        public const byte MsgHello = 1;
        public const byte MsgFrame = 2;
        public const byte MsgStatus = 3;
        public const byte MsgPing = 4;     // both ways
        // Server -> client
        public const byte MsgSettings = 11;
        public const byte MsgAck = 12;
        public const byte MsgChatReady = 13;
        public const byte MsgTeam = 14;
        // Both ways: messages and attachments
        public const byte MsgChat = 20;
        public const byte MsgChatChunk = 21;
        public const byte MsgChatDone = 22;
        // Update service
        public const byte MsgServiceHello = 30;  // PC -> admin
        public const byte MsgReport = 31;        // PC -> admin
        public const byte MsgJob = 32;           // admin -> PC
        public const byte MsgJobChunk = 33;      // admin -> PC

        public const int ClientVersion = 6;  // 2 = messages with the admin, 3 = also between team PCs, 4 = groups, 5 = updates, 6 = tells where its screens are

        public const int MaxFromClient = 48 * 1024 * 1024;
        public const int MaxFromServer = 128 * 1024;

        public static void Send(Stream s, object gate, byte type, byte[] body)
        {
            int len = body == null ? 0 : body.Length;
            byte[] msg = new byte[5 + len];
            msg[0] = type;
            BitConverter.GetBytes(len).CopyTo(msg, 1);
            if (len > 0) Buffer.BlockCopy(body, 0, msg, 5, len);
            lock (gate)
            {
                s.Write(msg, 0, msg.Length);
                s.Flush();
            }
        }

        public static byte Receive(Stream s, int maxLen, out byte[] body)
        {
            byte[] head = new byte[5];
            Fill(s, head);
            int len = BitConverter.ToInt32(head, 1);
            if (len < 0 || len > maxLen) throw new InvalidDataException("Bad message size");
            body = new byte[len];
            Fill(s, body);
            return head[0];
        }

        static void Fill(Stream s, byte[] buf)
        {
            int got = 0;
            while (got < buf.Length)
            {
                int n = s.Read(buf, got, buf.Length - got);
                if (n <= 0) throw new EndOfStreamException();
                got += n;
            }
        }

        // Only private / local network addresses are ever used. Internet addresses are refused.
        public static bool IsLan(IPAddress ip)
        {
            if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
            if (ip.AddressFamily != AddressFamily.InterNetwork) return false;
            byte[] b = ip.GetAddressBytes();
            return b[0] == 10 || b[0] == 127
                || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
                || (b[0] == 192 && b[1] == 168)
                || (b[0] == 169 && b[1] == 254);
        }

        public static string Sha256Hex(byte[] data)
        {
            using (SHA256 h = SHA256.Create())
                return BitConverter.ToString(h.ComputeHash(data)).Replace("-", "");
        }

        // The short code that stands for one PC and user.
        public static string KeyOf(string machine, string user)
        {
            return Sha256Hex(Encoding.UTF8.GetBytes((machine + "\\" + user).ToUpperInvariant())).Substring(0, 32);
        }

        public static bool IsKey(string s)
        {
            if (s == null || s.Length != 32) return false;
            foreach (char c in s) if (!Uri.IsHexDigit(c)) return false;
            return true;
        }

        public static bool SameSecret(string a, string b)
        {
            byte[] x = Encoding.UTF8.GetBytes(Sha256Hex(Encoding.UTF8.GetBytes(a ?? "")));
            byte[] y = Encoding.UTF8.GetBytes(Sha256Hex(Encoding.UTF8.GetBytes(b ?? "")));
            int diff = 0;
            for (int i = 0; i < x.Length; i++) diff |= x[i] ^ y[i];
            return diff == 0;
        }
    }

    // What the server asks a client to send.
    sealed class StreamSettings
    {
        public int Screen = -1;          // -1 = all screens
        public int MaxWidth = 480;
        public int MaxHeight = 300;
        public int IntervalMs = 1500;
        public int Quality = 55;

        public bool Same(StreamSettings o)
        {
            return Screen == o.Screen && MaxWidth == o.MaxWidth && MaxHeight == o.MaxHeight
                && IntervalMs == o.IntervalMs && Quality == o.Quality;
        }

        public byte[] ToBytes()
        {
            MemoryStream ms = new MemoryStream();
            BinaryWriter w = new BinaryWriter(ms);
            w.Write(Screen); w.Write(MaxWidth); w.Write(MaxHeight); w.Write(IntervalMs); w.Write(Quality);
            return ms.ToArray();
        }

        public static StreamSettings Parse(byte[] data)
        {
            BinaryReader r = new BinaryReader(new MemoryStream(data));
            StreamSettings s = new StreamSettings();
            s.Screen = r.ReadInt32();
            s.MaxWidth = Clamp(r.ReadInt32(), 160, 3840);
            s.MaxHeight = Clamp(r.ReadInt32(), 100, 2160);
            s.IntervalMs = Clamp(r.ReadInt32(), 50, 10000);
            s.Quality = Clamp(r.ReadInt32(), 20, 95);
            return s;
        }

        static int Clamp(int v, int lo, int hi) { return Math.Max(lo, Math.Min(hi, v)); }
    }

    // Simple "name=value" text file.
    static class Cfg
    {
        public static Dictionary<string, string> Read(string path)
        {
            Dictionary<string, string> d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (string raw in File.ReadAllLines(path))
            {
                string line = raw.Trim();
                int eq = line.IndexOf('=');
                if (line.StartsWith("#") || eq < 1) continue;
                d[line.Substring(0, eq).Trim()] = line.Substring(eq + 1).Trim();
            }
            return d;
        }
    }
}
