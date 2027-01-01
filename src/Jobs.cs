// Update orders sent from the admin panel to the update service on a team PC.
using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace Kesh
{
    enum JobAction : byte { ScanWindows = 1, InstallWindows = 2, InstallFile = 3, Restart = 4, CancelRestart = 5 }

    // One order. It is signed for one PC and one connection, so it cannot be changed, sent to another PC,
    // or recorded and used again.
    sealed class Job
    {
        const string Mark = "KESHJOB1";
        public string Id = Guid.NewGuid().ToString("N");
        public JobAction Action;
        public string Target = "";
        public byte[] Nonce = new byte[0];
        public string FileName = "", Args = "";
        public long FileSize;
        public byte[] Hash = new byte[0];
        public int Minutes;
        public List<string> Updates = new List<string>();

        public static readonly string[] FileTypes = { ".msi", ".msp", ".msu", ".exe" };
        public const long MaxFile = 8L * 1024 * 1024 * 1024;

        public byte[] Seal(RSA key)
        {
            MemoryStream ms = new MemoryStream();
            BinaryWriter w = new BinaryWriter(ms);
            w.Write(Mark); w.Write(Id); w.Write((byte)Action); w.Write(Target);
            w.Write(Nonce.Length); w.Write(Nonce);
            w.Write(FileName); w.Write(Args); w.Write(FileSize); w.Write(Hash.Length); w.Write(Hash); w.Write(Minutes);
            w.Write(Updates.Count);
            foreach (string u in Updates) w.Write(u);
            byte[] body = ms.ToArray(), sig = key.SignData(body, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            MemoryStream all = new MemoryStream();
            w = new BinaryWriter(all);
            w.Write(body.Length); w.Write(body); w.Write(sig.Length); w.Write(sig);
            return all.ToArray();
        }

        public static Job Open(byte[] data, RSA key, string machine, byte[] nonce)
        {
            BinaryReader r = new BinaryReader(new MemoryStream(data));
            byte[] body = r.ReadBytes(r.ReadInt32()), sig = r.ReadBytes(r.ReadInt32());
            if (!key.VerifyData(body, sig, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))
                throw new CryptographicException("The order is not signed by your admin panel. Run the new client setup on this PC.");
            r = new BinaryReader(new MemoryStream(body));
            if (r.ReadString() != Mark) throw new InvalidDataException("Unknown order");
            Job j = new Job();
            j.Id = r.ReadString(); j.Action = (JobAction)r.ReadByte(); j.Target = r.ReadString();
            j.Nonce = r.ReadBytes(r.ReadInt32());
            j.FileName = r.ReadString(); j.Args = r.ReadString(); j.FileSize = r.ReadInt64(); j.Hash = r.ReadBytes(r.ReadInt32());
            j.Minutes = r.ReadInt32();
            int n = r.ReadInt32();
            for (int i = 0; i < n; i++) j.Updates.Add(r.ReadString());
            if (!Net.IsKey(j.Id) || !string.Equals(j.Target, machine, StringComparison.OrdinalIgnoreCase) || !Same(j.Nonce, nonce))
                throw new CryptographicException("The order is for another PC or connection");
            return j;
        }

        public static bool Same(byte[] a, byte[] b)
        {
            if (a.Length != b.Length) return false;
            int d = 0;
            for (int i = 0; i < a.Length; i++) d |= a[i] ^ b[i];
            return d == 0;
        }

        public static byte[] NewNonce()
        {
            byte[] n = new byte[32];
            using (RandomNumberGenerator r = RandomNumberGenerator.Create()) r.GetBytes(n);
            return n;
        }

        public static string PublicText(RSA key) { return Convert.ToBase64String(Encoding.UTF8.GetBytes(key.ToXmlString(false))); }

        public static RSA FromPublicText(string text)
        {
            RSA k = RSA.Create();
            k.FromXmlString(Encoding.UTF8.GetString(Convert.FromBase64String(text)));
            return k;
        }
    }

    // What the update service tells the panel.
    static class Report
    {
        public const byte Info = 1, Updates = 2, Progress = 3, Done = 4;
    }

    sealed class SoftwareItem { public string Name = "", Version = "", Publisher = ""; }
    sealed class UpdateItem { public string Id = "", Title = ""; public long Size; }
}
