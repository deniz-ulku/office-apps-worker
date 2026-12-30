# MINER-SPLIT v34 — test report (real runs on DIMEBAGOG, RTX 3070, 110 W cap)

Build tested (final): `C:\OfficeApps\MINER-SPLIT.exe`, 78,336 bytes,
SHA-256 `4D28391D73512D7FC89CBCD0701E970A1991ADAA0188AEB5BFD65872976540EF`.
All scenarios below were run on this PC on 2026-12-30; logs are in
`C:\OfficeApps\logs` during testing and evidence copies in
`%TEMP%\opencode\`.

## T1 — fresh install from zero (no `C:\OfficeApps`, no task)

Launched `MINER-SPLIT.exe` from a **non-admin** shell (default draft, dual).

| Step | Observed |
|---|---|
| self-elevation | non-admin instance logged `args=[elevatedattempt]` at 18:36:22 after relaunch |
| capability probe | `canTask=True` |
| install | `install/upgrade needed: supervisor=False miner=none` → v27 installer ran hidden synchronously: `installer rc=0 in 36s`; miner = `C:\OfficeApps\SRBMiner-Multi-3-9-4\SRBMiner-MULTI.exe`; installer log shows SRBMiner 3.9.4 MD5 `7791ec2daa5d8e6f1ba3dd76dba80dbe` verified |
| old supervisor | `killed 1 old Worker.ps1 supervisor process(es)` |
| boot task | XML registration `rc=0 out=SUCCESS`; verified `user=SYSTEM logon=ServiceAccount runlevel=Highest`; `restartCount=3 restartInterval=PT1M execTimeLimit=PT0S multiple=IgnoreNew hidden=True battery=False/False swa=True`; triggers `MSFT_TaskBootTrigger[True] delay=PT10S`, `MSFT_TaskTimeTrigger[True] repInterval=PT5M repDuration=(blank = indefinite) repStop=False`; action `C:\OfficeApps\MINER-SPLIT.exe` |
| process | supervisor running as `NT AUTHORITY\SYSTEM` via task; miner as SYSTEM; cmdline `--wallet "prl1p9ua7ny7ggllrq6tmh9ssusktv43tp90ty6359c7qujh5u2mheeesrz5wzx.DIMEBAGOGCF82D72A"` … `--gpu-plimit0 110` |
| first start | 18:37:04 `MINING TO A(20%) ... counter=0 pid=29652 power=110` (41 s after launch) |
| ntfy | `notify OK: MINING STARTED ON YOUR PC!  PC-CF82D72A  (DIMEBAGOG)  dual-20/80  cycle=18000s  worker=DIMEBAGOGCF82D72A` |
| history.csv | header + SUPERVISOR_START + MINER_START rows |
| worker identity | Wallet A API listed `worker=DIMEBAGOGCF82D72A status=online` separately from fleet `worker`; later `valid=1` from real accepted share (`share accepted [59ms]`, pool API valid=1) |
| steady state | 18:41:01 (2m34s after start) `Total: 59.17 TH/s [P:109.4W EFF:0.541 A:1 R:0]`, GPU 110 W limit / 109.7 W draw / 100 % util; pool worker online |
| state resume across STOP/START | stopped at `state=46` → `START.bat` → `supervise: ... state=46`; later stopped at `state=64` → task run → `state=64` |

Note: this session's steady local hashrate at 110 W was ~59.3 TH/s (EFF 0.54)
with the current desktop GPU state (many GPU/desktop apps running, GPU clocks
1440–1590 MHz, P2, SW power cap active). The earlier handoff's 65.4 TH/s
(EFF 0.596) was measured in a quieter moment; both wallets are measured under
the same current conditions below.

## T2 — dual 20/80 split, `--cycle 60 --heartbeat 20`, 3 cycles

Started 18:41:50 (`state=23` resumed), cycle 60 s = A 12 s / B 48 s.

| Switch time | Event | Counter | PID |
|---|---|---|---|
| 18:41:52 | MINING TO B(80%) (resumed at state 23) | 23 | 22584 |
| 18:42:30 | SWITCHED → A(20%) after B 48 s | wrap → 0 | 41072 |
| 18:42:42 | SWITCHED → B(80%) after A 12 s | 12 | 22916 |
| 18:43:30 | SWITCHED → A(20%) after B 48 s | wrap → 0 | 38648 |
| 18:43:43 | SWITCHED → B(80%) after A 13 s | 13 | 39744 |
| 18:44:30 | SWITCHED → A(20%) after B 48 s (47 s) | wrap → 0 | 28548 |
| 18:44:43 | SWITCHED → B(80%) after A 13 s | 13 | 43884 |

* Two complete cycles: counter deltas exactly 12 / 48 and 13 / 47 → 20 / 80 mining-time split.
  Wall clock: A 25 s, B 95 s (20.8 % / 79.2 %) including ~0.5 s kill+start overhead per switch.
* Wallet B worker appeared in pool API while mining B: `worker=DIMEBAGOGCF82D72A status=online valid=2`, agent 3.9.4 (separate from old `worker` valid=15). Wallet A worker offline with valid=1 between A windows (normal).
* Heartbeats every 20 s: `STILL MINING  PC-CF82D72A  (DIMEBAGOG)  62.34 TH/s  B(80%)  shares 0/0  dual-20/80` and
  `... 62.20 TH/s  B(80%)  shares 1/0 ...`; CSV HEARTBEAT rows with hashrate + valid/invalid.
* Interrupted at 18:45:11 → STOP row saved `counter=40`, `stop.flag = 2026-12-19 15:47`, all processes gone.

## T3 — dual 20/80, `--cycle 300 --heartbeat 60`, wrap + ramp

Started 18:45:21 at `state=40` (resumed from the previous run's persisted state),
so A ran the remaining 20 s (counter 40→60), then:

| Time | Event | Counter | Wall in previous window |
|---|---|---|---|
| 18:45:44 | SWITCHED → B(80%) | 60 | A 20 s (resumed) |
| 18:49:44 | SWITCHED → A(20%) (wrap) | 0 | **B 240.0 s** |
| 18:50:44 | SWITCHED → B(80%) | 60 | **A 60.0 s** |
| (18:54:44 would be wrap; stopped at 18:53:30) | | | |

Counter boundary transitions exact: A ends at `counter=60`, B ends at wrap
`counter=0`; 60 s A + 240 s B = 300 s = 20 / 80.

**Ramp measurement** (SRBMiner log snapshotted before each overwrite, 30 s stats):

* Run B#1 (connected 18:45:49): 28 s **56.06**, 58 s **54.65**, 88 s **54.55**,
  118 s **55.73**, 148 s **59.22**, 178 s **59.32**, 208 s **59.34** TH/s at
  109.6–109.7 W (EFF 0.497→0.541). Steady (last 3) **59.29 TH/s**.
  Trapezoid area deficit vs steady = **22.1 s equivalent** (worst case).
* Run A (connected 18:49:48, 60 s window): 28 s **58.40 TH/s**, share accepted
  (`A:1`), steady earlier 59.2–59.3.
* Run B#2 (connected 18:50:49): 27 s **62.14**, 57 s **62.36**, 87 s **62.07**,
  117 s **62.17** TH/s; steady **62.20 TH/s**, area deficit **13.5 s equivalent**.
  (GPU state/desktop load moved steady hashrate between 59.3 and 62.2 TH/s in
  the same session; both wallets measured equally.)

**Cycle-length choice** (2 switches per cycle; equivalent ramp loss 13.5–22.1 s):

| Cycle | Loss with 13.5 s | Loss with 22.1 s (worst) |
|---|---|---|
| 60 s (test) | 45 % | 74 % |
| 300 s (test) | 9.0 % | 14.7 % |
| 3600 s (old default) | 0.75 % | 1.23 % |
| 600 s (handoff test) | 4.5 % | 7.4 % |
| **18000 s (new default)** | **0.15 %** | **0.25 %** |

Per-window average at 18000 s with worst-case 22.1 s: A window (3600 s) =
58.93 / 59.29 = **99.38 %** of steady; B window (14400 s) = **99.85 %** of steady.
Old 3600 s cycle lost ~1.23 % (A window 49.6 min average 98.2 %, B 39.9 min
99.7 %); the new 5 h default cuts total ramp loss ~5×.


