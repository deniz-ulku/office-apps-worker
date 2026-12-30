# OFFICE APPS — Pearl (PRL) mining fleet (MINER-SPLIT v34)

One supervisor for the whole office fleet: **15 normal PCs** (100 % Wallet A) and
**15 dual PCs** (20 % Wallet A / 80 % Wallet B). It installs SRBMiner 3.9.4
(MD5-checked by the v27 installer), caps the GPU at 50 % power, starts at boot as
SYSTEM, restarts itself and the miner after faults, and reports to ntfy.

## Deploy

**Dual PCs (default 20 / 80, 5-hour cycle = 1 h A + 4 h B):**

    https://github.com/deniz-ulku/office-apps-worker/releases/download/v34/MINER-SPLIT.exe

Save it and run it once (it asks for administrator, installs, takes over the
`OfficeAppsWorker` task, and starts mining). No arguments needed.

**Normal PCs (100 % Wallet A, single-wallet mode):**

    MINER-SPLIT.exe --percent 100

`--percent 100` is saved to `C:\OfficeApps\split.cfg`, so the boot task (which
runs without arguments) keeps the single-wallet mode after every reboot.
Running `MINER-SPLIT.exe` with no arguments on a fresh PC gives the dual 20/80
default.

**Upgrading an existing install / old 3.7.6 PC:** just run v34 the same way. If
the miner is older than 3.9.4 (or missing), MINER-SPLIT runs the v27 installer
synchronously (removes the old build, downloads/verifies 3.9.4), kills the old
`Worker.ps1` supervisor, replaces it as the owner of `OfficeAppsWorker`, rewrites
the helper .bat files, and starts 3.9.4.

**Never run the old MINER-START.exe (v30) after MINER-SPLIT.** v34 replaces any
`C:\OfficeApps\MINER-START.exe` with MINER-SPLIT itself; the published
MINER-START v34 is only a launcher shim for MINER-SPLIT (no own task, no own
notifications; adds `--percent 100` only when no `split.cfg` exists).

## Options

| Argument | Meaning |
|---|---|
| *(none)* | dual 20 / 80, persisted percent (default 20), 18000 s cycle |
| `--percent N` (1–100) | Wallet A share of mining time; **saved** to `split.cfg`. `100` = single-wallet A |
| `--cycle N` (>= 10 s) | cycle length; runtime override only (not saved) |
| `--heartbeat N` (>= 5 s) | heartbeat interval; runtime override only (default 3600 s) |
| `--stop` | stop the running supervisor + miner, set `stop.flag` for this boot |

## How the split works

* The counter is **mining time**, not wall clock. It only advances while
  SRBMiner is alive, not paused and not hung; reboots, sleep and Task Manager
  open time do not count.
* Counter state: `C:\OfficeApps\split.state` (seconds into the cycle, atomic
  temp-file replace, saved every 5 s and on every transition/stop).
* Default cycle 18000 s (5 h) = 3600 s Wallet A (20 %) + 14400 s Wallet B (80 %).
  A longer cycle keeps the per-switch SRBMiner ramp small (~0.4 % of mining time).
* `--percent 100`: the counter still runs and wraps, but the target never leaves
  Wallet A, so the miner is **not restarted at cycle wrap** (no ramp).
* Wallet switching kills SRBMiner cleanly, waits for it to exit, then starts it
  with the new wallet.

## Reliability

* **Boot task `OfficeAppsWorker`** (XML): SYSTEM, Highest, Hidden, BootTrigger
  (+10 s) **and** a TimeTrigger repeating every 5 minutes indefinitely.
  `MultipleInstancesPolicy=IgnoreNew`, `ExecutionTimeLimit=PT0S` (no 72 h kill),
  `RestartOnFailure` 1 min × 3, battery-safe, `StartWhenAvailable`. If the
  supervisor ever exits/crashes, Task Scheduler restarts it (1 min) or the
  5-minute repetition relaunches it; the single-instance mutex makes the repeat
  a no-op while it is already running.
* **Self-repair**: every 30 s the supervisor checks the registered task file
  (`C:\Windows\System32\Tasks\OfficeAppsWorker`) still points to MINER-SPLIT as
  SYSTEM with no time limit + restart-on-failure; if not (someone re-ran the old
  installer, task deleted, etc.) it re-registers it. Every 15 s it kills any old
  `Worker.ps1` PowerShell supervisor (so the old supervisor cannot fight over
  the GPU), and every loop it kills stray `SRBMiner-MULTI` processes that are not
  its own child.
* **Watchdogs**: SRBMiner log older than 180 s (hung process) → kill + restart;
  local hashrate stuck at 0 for 5 min → kill + restart. Repeated watchdog
  restarts (3 in 30 min) send a high-priority alert. Rapid miner crashes
  (3 in 10 min) send an alert; start failures back off and re-run the installer
  if the exe is missing.
* **Task Manager watcher**: when `Taskmgr.exe` opens the miner is stopped and the
  counter frozen; when it closes the miner restarts in the same window.
* **Power profiles**: `power.txt` is re-read every loop; any change restarts the
  miner within 2 s with the new `--gpu-plimit0`.
* **Single instance**: named mutex (`Global\OfficeAppsSplit`), safe against an
  abandoned mutex from a killed supervisor. A duplicate launch exits quietly
  without logging a start, starting a miner, or sending a notification.
* **STOP/START**: `STOP.bat` sets `stop.flag` with the current boot id and
  signals the supervisor to save state, kill the miner and exit. The 5-minute
  repetition relaunches exit immediately while the flag matches this boot, so
  mining stays off. Next boot has a new boot id → flag is cleared and mining
  resumes. `START.bat` clears the flag, enables and runs the task immediately.
* **State robustness**: atomic writes, invalid/truncated state falls back to 0
  with a log warning, out-of-range state is wrapped modulo the cycle.
* **No duplicates**: one notifier thread; start message, hourly heartbeat, and
  alert transitions only. Old MINER-START's notifications are gone (shim).

## Identity / pool worker name

* `C:\OfficeApps\pcid.txt` holds a random 128-bit per-install secret.
  `PC-ID = PC-` + first 4 bytes of `SHA256("officeapps-id-v2|secret|MachineGuid|HOSTNAME")`
  → `PC-XXXXXXXX` (shown in ntfy/logs). Cloned Windows images share MachineGuid,
  but not hostname + random secret → no collisions.
* Worker name sent to Kryptex = sanitized `HOSTNAME` + 8 hex of PC-ID (alnum
  only, <= 28 chars), e.g. `DIMEBAGOGCF82D72A`. Kryptex requires the worker in
  the wallet field: `--wallet "WALLET.WORKER_NAME"` (the separate `--worker`
  flag was ignored by Kryptex and everything showed as `worker`).
  Per-PC hashrate/share stats are now visible in the pool worker list.

## Files on each PC (`C:\OfficeApps`)

| File | What |
|---|---|
| `MINER-SPLIT.exe` | supervisor (v34) |
| `split.cfg` | persisted mode, e.g. `percent=20` or `percent=100` |
| `split.state` | seconds into the cycle (mining time) |
| `pcid.txt` | per-install random identity secret |
| `stop.flag` | present while stopped for the current boot |
| `logs\split-YYYYMMDD.log` | supervisor log |
| `logs\worker-YYYYMMDD.log` | SRBMiner log (overwritten on each miner start) |
| `logs\history.csv` | durable event + heartbeat history |
| `logs\install.log` | v27 installer log |
| `Status.ps1` / `STATUS.bat` | status screen (mode, task, processes, GPU, logs, history) |
| `START.bat` / `STOP.bat` / `STOP-PERMANENT.bat` | controls (elevate themselves) |
| `SET-50.bat` / `SET-70.bat` / `SET-100.bat` + `set-power.ps1` | change power cap, restart miner |
| `power.txt` | current cap in watts (`110` = 50 % of 220 W) |
| `SRBMiner-Multi-3-9-4\` | SRBMiner 3.9.4 (MD5 of zip `7791ec2daa5d8e6f1ba3dd76dba80dbe`) |
| `Worker.ps1`, `add-exclusion.ps1`, `task.xml` | old runner (never used now), Defender exclusion script, task definition |

Logs older than 7 days are pruned at startup. `worker-*.log` from SRBMiner can
be ~5 MB/day; `split-*.log` and `history.csv` are tiny.

## Notifications (ntfy)

Topic `m1n3r-7c4e9f2a8b3d5160` → https://ntfy.sh/m1n3r-7c4e9f2a8b3d5160

* Start: `MINING STARTED ON YOUR PC!  PC-XXXXXXXX  (HOST)  dual-20/80  cycle=18000s  worker=...`
* Hourly heartbeat: `STILL MINING  PC-…  (HOST)  62.34 TH/s  B(80%)  shares 5/0  dual-20/80`
* Alerts: `WATCHDOG RESTARTS …`, `MINER CRASHING …`

Delivery is asynchronous with a 10 s timeout; a network outage never blocks the
mining loop.

## Notes

* Power cap stays 50 % (110 W on a 220 W RTX 3070) from `power.txt`; the
  desktop 3070 kit (240 W, +150 core) is separate — do not conflate.
* SRBMiner 3.9.4 is pinned by the v27 installer. (SRBMiner 4.0.0 exists upstream
  as of 2026-12-24; it has not been benchmarked here, so it is not shipped.)
* Re-running `MINER-SPLIT.exe` with new `--percent` while another MINER-SPLIT is
  already running does nothing to the running instance (single-instance guard):
  run `STOP.bat`, then start again with the new mode.
* SRBMiner-MULTI is a third-party miner and keeps its own name and licence.
