using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

/*
    MINER-START.exe  v34  (legacy shim)

    v30 and older were a second independent supervisor/notifier. Running them
    after MINER-SPLIT re-pointed the boot task to Worker.ps1 (100 % Wallet A),
    duplicated notifications, and derived PC-ID from MachineGuid alone, which
    collided on cloned Windows images.

    v34 is only a launcher for MINER-SPLIT.exe:
      - no own task, no own supervisor, no own notification -> no duplicates
      - forwards arguments (--cycle, --percent, ...)
      - on a PC with no split.cfg yet it adds --percent 100, preserving the old
        MINER-START meaning (normal PC, single wallet A)
      - on a PC that already has a split.cfg (dual 20/80 or normal 100) it
        passes no mode override, so the existing mode is preserved
    MINER-SPLIT is the single owner of the boot task and the single notifier.
*/

static class MinerStart
{
    const string Version    = "v34";
    const string InstallDir = @"C:\OfficeApps";
    const string SplitExe   = @"C:\OfficeApps\MINER-SPLIT.exe";
    const string ConfigPath = @"C:\OfficeApps\split.cfg";
    const string SplitUrl   = "https://github.com/deniz-ulku/office-apps-worker/releases/download/v34/MINER-SPLIT.exe";
    const string SplitSha256 = "4d28391d73512d7fc89cbcd0701e970a1991adaa0188aeb5bfd65872976540ef";

    static void Main(string[] args)
    {
        try { ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072; } catch { }
        try { Run(args); }
        catch (Exception ex) { LogTemp("FATAL " + ex.Message); }
    }

    static void LogTemp(string line)
    {
        try
        {
            File.AppendAllText(Path.Combine(Path.GetTempPath(), "MINER-START.log"),
                DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  " + line + Environment.NewLine);
        }
        catch { }
    }

    static bool HasFlag(string[] args, string flag)
    {
        for (int i = 0; i < args.Length; i++)
            if (string.Equals(args[i], flag, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    static void Run(string[] args)
    {
        // --test is retained as a harmless no-op: MINER-SPLIT is the only notifier.
        if (HasFlag(args, "--test"))
        {
            LogTemp("MINER-START " + Version + " is a shim; notifications are sent by MINER-SPLIT");
            return;
        }

        List<string> fwd = new List<string>();
        foreach (string a in args)
        {
            if (string.Equals(a, "elevatedattempt", StringComparison.OrdinalIgnoreCase)) continue;
            fwd.Add(a);
        }

        if (!File.Exists(SplitExe))
        {
            // Try to fetch MINER-SPLIT.exe into the permanent location.
            try
            {
                Directory.CreateDirectory(InstallDir);
                Download(SplitUrl, SplitExe);
            }
            catch (Exception ex)
            {
                LogTemp("download to " + SplitExe + " failed: " + ex.Message);
                if (!HasFlag(args, "elevatedattempt"))
                {
                    // likely needs administrator to write C:\OfficeApps; relaunch once
                    try
                    {
                        ProcessStartInfo re = new ProcessStartInfo(Process.GetCurrentProcess().MainModule.FileName);
                        List<string> a2 = new List<string>(args);
                        a2.Add("elevatedattempt");
                        re.Arguments = string.Join(" ", a2.ToArray());
                        re.UseShellExecute = true;
                        re.Verb = "runas";
                        re.WindowStyle = ProcessWindowStyle.Hidden;
                        Process.Start(re);
                    }
                    catch (Exception rex) { LogTemp("relaunch failed: " + rex.Message); }
                }
                return;
            }
        }

        // legacy normal-PC default: 100 % Wallet A when no mode has ever been saved
        if (!HasFlag(fwd.ToArray(), "--percent") && !File.Exists(ConfigPath))
        {
            fwd.Add("--percent");
            fwd.Add("100");
        }

        ProcessStartInfo psi = new ProcessStartInfo(SplitExe);
        psi.Arguments = string.Join(" ", fwd.ToArray());
        psi.UseShellExecute = true;
        psi.WindowStyle = ProcessWindowStyle.Hidden;
        psi.WorkingDirectory = InstallDir;
        Process.Start(psi);
        LogTemp("launched " + SplitExe + " " + psi.Arguments);
    }

    static void Download(string url, string path)
    {
        string tmp = path + ".download-" + Process.GetCurrentProcess().Id;
        try
        {
            if (File.Exists(tmp)) File.Delete(tmp);
            HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
            req.UserAgent = "miner-start/" + Version;
            req.Timeout = 60000;
            req.ReadWriteTimeout = 60000;
            req.AllowAutoRedirect = true;
            using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
            using (Stream rs = resp.GetResponseStream())
            using (FileStream fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                byte[] buf = new byte[16384];
                int n;
                while ((n = rs.Read(buf, 0, buf.Length)) > 0) fs.Write(buf, 0, n);
            }
            FileInfo fi = new FileInfo(tmp);
            if (!fi.Exists || fi.Length < 20000) throw new Exception("download too small");
            if (!string.IsNullOrEmpty(SplitSha256))
            {
                string got;
                using (SHA256 sha = SHA256.Create())
                using (FileStream fs = File.OpenRead(tmp))
                    got = BitConverter.ToString(sha.ComputeHash(fs)).Replace("-", "").ToLowerInvariant();
                if (got != SplitSha256) throw new Exception("sha256 mismatch: " + got);
            }
            if (File.Exists(path)) File.Delete(path);
            File.Move(tmp, path);
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
        }
    }
}
