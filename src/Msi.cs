// Makes the client .msi for Windows Server (Group Policy) and other deployment tools.
// Uses only Windows itself: msi.dll for the package and makecab.exe for the files in it.
using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;

namespace Kesh
{
    static class Msi
    {
        public const string UpgradeCode = "{5B0B6E0B-6D0A-4C57-9F0B-7C5A0E0B3C11}";  // never changes: a new package replaces the old one

        // folder holds KeshClient.exe and client.cfg
        public static void Build(string folder, string target)
        {
            string work = Path.Combine(Path.GetTempPath(), "kesh-msi-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(work);
            try
            {
                string exe = Path.Combine(work, "KeshClient.exe"), cfg = Path.Combine(work, "client.cfg"), msi = Path.Combine(work, "out.msi");
                File.Copy(Path.Combine(folder, "KeshClient.exe"), exe);
                File.Copy(Path.Combine(folder, "client.cfg"), cfg);
                MakeCab(work);
                string icon = Path.Combine(work, "kesh.ico");
                using (Stream s = Assembly.GetExecutingAssembly().GetManifestResourceStream("kesh.ico"))
                using (FileStream f = File.Create(icon)) s.CopyTo(f);
                using (Db db = new Db(msi, true))
                {
                    Fill(db, new FileInfo(exe).Length, new FileInfo(cfg).Length, FileVersionInfo.GetVersionInfo(exe).FileVersion);
                    db.Run("CREATE TABLE `Icon` (`Name` CHAR(72) NOT NULL, `Data` OBJECT NOT NULL PRIMARY KEY `Name`)");
                    db.Stream("INSERT INTO `Icon` (`Name`, `Data`) VALUES (?, ?)", "kesh.ico", icon);
                    db.Stream("INSERT INTO `_Streams` (`Name`, `Data`) VALUES (?, ?)", "kesh.cab", Path.Combine(work, "kesh.cab"));
                    db.Summary();
                    db.Commit();
                }
                File.Copy(msi, target, true);
            }
            finally { try { Directory.Delete(work, true); } catch (Exception) { } }
        }

        static void MakeCab(string work)
        {
            File.WriteAllText(Path.Combine(work, "kesh.ddf"),
                ".Set CabinetNameTemplate=kesh.cab\r\n.Set DiskDirectoryTemplate=.\r\n.Set MaxDiskSize=0\r\n.Set Cabinet=on\r\n.Set Compress=on\r\n" +
                "KeshClient.exe client_exe\r\nclient.cfg client_cfg\r\n", Encoding.ASCII);
            ProcessStartInfo p = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "makecab.exe"), "/F kesh.ddf");
            p.WorkingDirectory = work;
            p.UseShellExecute = false;
            p.CreateNoWindow = true;
            using (Process c = Process.Start(p))
            {
                if (!c.WaitForExit(60000)) { c.Kill(); throw new IOException("Windows could not pack the client files in time."); }
                if (c.ExitCode != 0 || !File.Exists(Path.Combine(work, "kesh.cab"))) throw new IOException("Windows could not pack the client files (code " + c.ExitCode + ").");
            }
        }

        static void Fill(Db db, long exeSize, long cfgSize, string fileVersion)
        {
            Version v = Assembly.GetExecutingAssembly().GetName().Version;
            db.Run("CREATE TABLE `Property` (`Property` CHAR(72) NOT NULL, `Value` LONGCHAR NOT NULL LOCALIZABLE PRIMARY KEY `Property`)");
            foreach (string[] p in new string[][] {
                new string[] { "ProductCode", "{" + Guid.NewGuid().ToString().ToUpperInvariant() + "}" },
                new string[] { "ProductName", "Kesh Monitor Client" },
                new string[] { "ProductVersion", v.Major + "." + v.Minor + "." + v.Build },
                new string[] { "ProductLanguage", "1033" },
                new string[] { "Manufacturer", "Kesh Security" },
                new string[] { "UpgradeCode", UpgradeCode },
                new string[] { "ALLUSERS", "1" },
                new string[] { "ARPNOMODIFY", "1" },
                new string[] { "ARPPRODUCTICON", "kesh.ico" },           // the logo under Installed apps
                new string[] { "ARPCOMMENTS", "Screen monitoring, messages and updates by Kesh Security. A notice stays on the screen." },
                new string[] { "REINSTALLMODE", "amus" },                // client.cfg must always be replaced
                new string[] { "MSIRESTARTMANAGERCONTROL", "Disable" },  // the client is stopped below
                new string[] { "SecureCustomProperties", "OLDVERSION" } })
                db.Run("INSERT INTO `Property` (`Property`, `Value`) VALUES (?, ?)", p[0], p[1]);

            db.Run("CREATE TABLE `Directory` (`Directory` CHAR(72) NOT NULL, `Directory_Parent` CHAR(72), `DefaultDir` CHAR(255) NOT NULL LOCALIZABLE PRIMARY KEY `Directory`)");
            foreach (string[] d in new string[][] {
                new string[] { "TARGETDIR", null, "SourceDir" },
                new string[] { "ProgramFiles64Folder", "TARGETDIR", "." },
                new string[] { "System64Folder", "TARGETDIR", "." },
                new string[] { "INSTALLDIR", "ProgramFiles64Folder", "KESHMO~1|Kesh Monitor Client" },
                new string[] { "UPDATESDIR", "INSTALLDIR", "updates" } })
                db.Run("INSERT INTO `Directory` (`Directory`, `Directory_Parent`, `DefaultDir`) VALUES (?, ?, ?)", d[0], d[1], d[2]);

            db.Run("CREATE TABLE `Component` (`Component` CHAR(72) NOT NULL, `ComponentId` CHAR(38), `Directory_` CHAR(72) NOT NULL, `Attributes` SHORT NOT NULL, `Condition` CHAR(255), `KeyPath` CHAR(72) PRIMARY KEY `Component`)");
            const string comp = "INSERT INTO `Component` (`Component`, `ComponentId`, `Directory_`, `Attributes`, `KeyPath`) VALUES (?, ?, 'INSTALLDIR', 256, ?)";
            db.Run(comp, "Client", "{C3E7C1D2-52C0-4B7B-8E55-0B6C2F4D9A01}", "client_exe");
            db.Run(comp, "Settings", "{C3E7C1D2-52C0-4B7B-8E55-0B6C2F4D9A02}", "client_cfg");

            db.Run("CREATE TABLE `Feature` (`Feature` CHAR(38) NOT NULL, `Feature_Parent` CHAR(38), `Title` CHAR(64) LOCALIZABLE, `Description` CHAR(255) LOCALIZABLE, `Display` SHORT, `Level` SHORT NOT NULL, `Directory_` CHAR(72), `Attributes` SHORT NOT NULL PRIMARY KEY `Feature`)");
            db.Run("INSERT INTO `Feature` (`Feature`, `Title`, `Display`, `Level`, `Attributes`) VALUES ('All', 'Kesh Monitor Client', 1, 1, 8)");
            db.Run("CREATE TABLE `FeatureComponents` (`Feature_` CHAR(38) NOT NULL, `Component_` CHAR(72) NOT NULL PRIMARY KEY `Feature_`, `Component_`)");
            db.Run("INSERT INTO `FeatureComponents` (`Feature_`, `Component_`) VALUES ('All', 'Client')");
            db.Run("INSERT INTO `FeatureComponents` (`Feature_`, `Component_`) VALUES ('All', 'Settings')");

            db.Run("CREATE TABLE `File` (`File` CHAR(72) NOT NULL, `Component_` CHAR(72) NOT NULL, `FileName` CHAR(255) NOT NULL LOCALIZABLE, `FileSize` LONG NOT NULL, `Version` CHAR(72), `Language` CHAR(20), `Attributes` SHORT, `Sequence` LONG NOT NULL PRIMARY KEY `File`)");
            db.Run("INSERT INTO `File` (`File`, `Component_`, `FileName`, `FileSize`, `Version`, `Language`, `Attributes`, `Sequence`) VALUES ('client_exe', 'Client', 'KESHCL~1.EXE|KeshClient.exe', " + exeSize + ", ?, '0', 512, 1)", fileVersion);
            db.Run("INSERT INTO `File` (`File`, `Component_`, `FileName`, `FileSize`, `Attributes`, `Sequence`) VALUES ('client_cfg', 'Settings', 'client.cfg', " + cfgSize + ", 512, 2)");
            db.Run("CREATE TABLE `Media` (`DiskId` SHORT NOT NULL, `LastSequence` LONG NOT NULL, `DiskPrompt` CHAR(64) LOCALIZABLE, `Cabinet` CHAR(255), `VolumeLabel` CHAR(32), `Source` CHAR(72) PRIMARY KEY `DiskId`)");
            db.Run("INSERT INTO `Media` (`DiskId`, `LastSequence`, `Cabinet`) VALUES (1, 2, '#kesh.cab')");

            db.Run("CREATE TABLE `Registry` (`Registry` CHAR(72) NOT NULL, `Root` SHORT NOT NULL, `Key` CHAR(255) NOT NULL LOCALIZABLE, `Name` CHAR(255) LOCALIZABLE, `Value` LONGCHAR LOCALIZABLE, `Component_` CHAR(72) NOT NULL PRIMARY KEY `Registry`)");
            const string reg = "INSERT INTO `Registry` (`Registry`, `Root`, `Key`, `Name`, `Value`, `Component_`) VALUES (?, 2, ?, ?, ?, 'Client')";
            db.Run(reg, "Start", @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run", "KeshMonitorClient", "\"[#client_exe]\"");
            db.Run(reg, "Marker", @"SOFTWARE\Kesh Monitor Client", "Msi", "1");
            // Takes over from a client that was installed with KeshClient.exe: only one entry stays under Installed apps.
            db.Run("CREATE TABLE `RemoveRegistry` (`RemoveRegistry` CHAR(72) NOT NULL, `Root` SHORT NOT NULL, `Key` CHAR(255) NOT NULL LOCALIZABLE, `Name` CHAR(255) LOCALIZABLE, `Component_` CHAR(72) NOT NULL PRIMARY KEY `RemoveRegistry`)");
            db.Run("INSERT INTO `RemoveRegistry` (`RemoveRegistry`, `Root`, `Key`, `Name`, `Component_`) VALUES ('OldEntry', 2, ?, '-', 'Client')",
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\KeshMonitorClient");
            db.Run("CREATE TABLE `RemoveFile` (`FileKey` CHAR(72) NOT NULL, `Component_` CHAR(72) NOT NULL, `FileName` CHAR(255) LOCALIZABLE, `DirProperty` CHAR(72) NOT NULL, `InstallMode` SHORT NOT NULL PRIMARY KEY `FileKey`)");
            db.Run("INSERT INTO `RemoveFile` (`FileKey`, `Component_`, `FileName`, `DirProperty`, `InstallMode`) VALUES ('Notice', 'Client', 'UPDATE~1.TXT|update-notice.txt', 'INSTALLDIR', 2)");
            db.Run("INSERT INTO `RemoveFile` (`FileKey`, `Component_`, `DirProperty`, `InstallMode`) VALUES ('Updates', 'Client', 'UPDATESDIR', 2)");

            db.Run("CREATE TABLE `ServiceInstall` (`ServiceInstall` CHAR(72) NOT NULL, `Name` CHAR(255) NOT NULL, `DisplayName` CHAR(255) LOCALIZABLE, `ServiceType` LONG NOT NULL, `StartType` LONG NOT NULL, `ErrorControl` LONG NOT NULL, `LoadOrderGroup` CHAR(255), `Dependencies` CHAR(255), `StartName` CHAR(255), `Password` CHAR(255), `Arguments` CHAR(255), `Component_` CHAR(72) NOT NULL, `Description` CHAR(255) LOCALIZABLE PRIMARY KEY `ServiceInstall`)");
            db.Run("INSERT INTO `ServiceInstall` (`ServiceInstall`, `Name`, `DisplayName`, `ServiceType`, `StartType`, `ErrorControl`, `Arguments`, `Component_`, `Description`) VALUES ('Update', 'KeshMonitorUpdate', 'Kesh Monitor Update Service', 16, 2, 1, '/service', 'Client', ?)",
                "Installs Windows and software updates sent by the Kesh Security admin over the office network.");
            db.Run("CREATE TABLE `ServiceControl` (`ServiceControl` CHAR(72) NOT NULL, `Name` CHAR(255) NOT NULL LOCALIZABLE, `Event` SHORT NOT NULL, `Arguments` CHAR(255), `Wait` SHORT, `Component_` CHAR(72) NOT NULL PRIMARY KEY `ServiceControl`)");
            // stop before every change, delete on uninstall; then start, without waiting
            db.Run("INSERT INTO `ServiceControl` (`ServiceControl`, `Name`, `Event`, `Wait`, `Component_`) VALUES ('Stop', 'KeshMonitorUpdate', 162, 1, 'Client')");
            db.Run("INSERT INTO `ServiceControl` (`ServiceControl`, `Name`, `Event`, `Wait`, `Component_`) VALUES ('Start', 'KeshMonitorUpdate', 1, 0, 'Client')");

            db.Run("CREATE TABLE `Upgrade` (`UpgradeCode` CHAR(38) NOT NULL, `VersionMin` CHAR(20), `VersionMax` CHAR(20), `Language` CHAR(255), `Attributes` LONG NOT NULL, `Remove` CHAR(255), `ActionProperty` CHAR(72) NOT NULL PRIMARY KEY `UpgradeCode`, `VersionMin`, `VersionMax`, `Language`, `Attributes`)");
            db.Run("INSERT INTO `Upgrade` (`UpgradeCode`, `VersionMin`, `Attributes`, `ActionProperty`) VALUES (?, '0.0.0', 256, 'OLDVERSION')", UpgradeCode);

            // The client has no window to close, so it is stopped first. The service starts it again.
            db.Run("CREATE TABLE `CustomAction` (`Action` CHAR(72) NOT NULL, `Type` SHORT NOT NULL, `Source` CHAR(72), `Target` CHAR(255) PRIMARY KEY `Action`)");
            const string stop = "\"[System64Folder]taskkill.exe\" /f /im KeshClient.exe";
            db.Run("INSERT INTO `CustomAction` (`Action`, `Type`, `Source`, `Target`) VALUES ('StopMine', 98, 'System64Folder', ?)", stop);
            db.Run("INSERT INTO `CustomAction` (`Action`, `Type`, `Source`, `Target`) VALUES ('StopAll', 3170, 'System64Folder', ?)", stop);

            Sequence(db, "InstallUISequence", "FindRelatedProducts", 200, "CostInitialize", 800, "FileCost", 900, "CostFinalize", 1000, "ExecuteAction", 1300);
            Sequence(db, "InstallExecuteSequence", "FindRelatedProducts", 200, "CostInitialize", 800, "FileCost", 900, "CostFinalize", 1000, "StopMine", 1350,
                "InstallValidate", 1400, "RemoveExistingProducts", 1450, "InstallInitialize", 1500, "ProcessComponents", 1600, "UnpublishFeatures", 1800,
                "StopServices", 1900, "DeleteServices", 2000, "StopAll", 2050, "RemoveRegistryValues", 2600, "RemoveFiles", 3500, "InstallFiles", 4000,
                "WriteRegistryValues", 5000, "InstallServices", 5800, "StartServices", 5900, "RegisterUser", 6000, "RegisterProduct", 6100,
                "PublishFeatures", 6300, "PublishProduct", 6400, "InstallFinalize", 6600);
            Sequence(db, "AdminUISequence", "CostInitialize", 800, "FileCost", 900, "CostFinalize", 1000, "ExecuteAction", 1300);
            Sequence(db, "AdminExecuteSequence", "CostInitialize", 800, "FileCost", 900, "CostFinalize", 1000, "InstallValidate", 1400,
                "InstallInitialize", 1500, "InstallAdminPackage", 3900, "InstallFiles", 4000, "InstallFinalize", 6600);
            // Group Policy uses this one to announce the program to a PC
            Sequence(db, "AdvtExecuteSequence", "CostInitialize", 800, "CostFinalize", 1000, "InstallValidate", 1400, "InstallInitialize", 1500,
                "PublishFeatures", 6300, "PublishProduct", 6400, "InstallFinalize", 6600);
        }

        static void Sequence(Db db, string table, params object[] steps)
        {
            db.Run("CREATE TABLE `" + table + "` (`Action` CHAR(72) NOT NULL, `Condition` CHAR(255), `Sequence` SHORT PRIMARY KEY `Action`)");
            for (int i = 0; i < steps.Length; i += 2)
                db.Run("INSERT INTO `" + table + "` (`Action`, `Sequence`) VALUES (?, " + steps[i + 1] + ")", (string)steps[i]);
        }

        // A Windows Installer database.
        public sealed class Db : IDisposable
        {
            uint h;

            public Db(string path, bool create) { Check(MsiOpenDatabase(path, new IntPtr(create ? 3 : 1), out h), "open"); }

            public void Run(string sql, params string[] values)
            {
                uint rec = MsiCreateRecord((uint)values.Length);
                try
                {
                    for (uint i = 0; i < values.Length; i++) if (values[i] != null) Check(MsiRecordSetString(rec, i + 1, values[i]), sql);
                    Execute(sql, rec);
                }
                finally { MsiCloseHandle(rec); }
            }

            public void Stream(string sql, string name, string file)
            {
                uint rec = MsiCreateRecord(2);
                try
                {
                    Check(MsiRecordSetString(rec, 1, name), sql);
                    Check(MsiRecordSetStream(rec, 2, file), sql);
                    Execute(sql, rec);
                }
                finally { MsiCloseHandle(rec); }
            }

            void Execute(string sql, uint rec)
            {
                uint view;
                Check(MsiDatabaseOpenView(h, sql, out view), sql);
                try { Check(MsiViewExecute(view, rec), sql); }
                finally { MsiViewClose(view); MsiCloseHandle(view); }
            }

            public void Summary()
            {
                uint s;
                Check(MsiGetSummaryInformation(h, null, 10, out s), "summary");
                try
                {
                    Text(s, 2, "Installation Database");
                    Text(s, 3, "Kesh Monitor Client");
                    Text(s, 4, "Kesh Security");
                    Text(s, 7, "x64;1033");
                    Text(s, 9, "{" + Guid.NewGuid().ToString().ToUpperInvariant() + "}");
                    long now = DateTime.Now.ToFileTime();
                    Check(MsiSummaryInfoSetProperty(s, 12, 64, 0, ref now, null), "summary");
                    Check(MsiSummaryInfoSetProperty(s, 13, 64, 0, ref now, null), "summary");
                    Check(MsiSummaryInfoSetProperty(s, 14, 3, 500, ref now, null), "summary"); // needs Windows Installer 5
                    Check(MsiSummaryInfoSetProperty(s, 15, 3, 2, ref now, null), "summary");   // files are packed inside
                    Text(s, 18, "Kesh Monitor");
                    Check(MsiSummaryInfoPersist(s), "summary");
                }
                finally { MsiCloseHandle(s); }
            }

            static void Text(uint s, uint id, string v) { long t = 0; Check(MsiSummaryInfoSetProperty(s, id, 30, 0, ref t, v), "summary"); }

            public void Commit() { Check(MsiDatabaseCommit(h), "save"); }

            public void Dispose() { if (h != 0) { MsiCloseHandle(h); h = 0; } }

            static void Check(uint code, string what)
            {
                if (code != 0) throw new InvalidOperationException("The .msi file could not be made (code " + code + "): " + what);
            }

            [DllImport("msi.dll", CharSet = CharSet.Unicode)] static extern uint MsiOpenDatabase(string path, IntPtr mode, out uint db);
            [DllImport("msi.dll", CharSet = CharSet.Unicode)] static extern uint MsiDatabaseOpenView(uint db, string sql, out uint view);
            [DllImport("msi.dll")] static extern uint MsiViewExecute(uint view, uint rec);
            [DllImport("msi.dll")] static extern uint MsiViewClose(uint view);
            [DllImport("msi.dll")] static extern uint MsiCreateRecord(uint n);
            [DllImport("msi.dll", CharSet = CharSet.Unicode)] static extern uint MsiRecordSetString(uint rec, uint i, string v);
            [DllImport("msi.dll", CharSet = CharSet.Unicode)] static extern uint MsiRecordSetStream(uint rec, uint i, string file);
            [DllImport("msi.dll")] static extern uint MsiDatabaseCommit(uint db);
            [DllImport("msi.dll")] static extern uint MsiCloseHandle(uint h);
            [DllImport("msi.dll", CharSet = CharSet.Unicode)] static extern uint MsiGetSummaryInformation(uint db, string path, uint count, out uint info);
            [DllImport("msi.dll", CharSet = CharSet.Unicode)] static extern uint MsiSummaryInfoSetProperty(uint info, uint id, uint type, int number, ref long time, string text);
            [DllImport("msi.dll")] static extern uint MsiSummaryInfoPersist(uint info);
        }
    }
}
