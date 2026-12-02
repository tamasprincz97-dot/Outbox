# Running the micro benchmarks on a Windows workstation

The Windows counterpart of [dedicated-host.md](dedicated-host.md). It runs the same script CI runs
(`ci/micro-measure.sh`) on a Windows machine, and quiets the machine as far as Windows allows. A Windows desktop cannot
stop the timer tick on a core or move every interrupt away from it, so the best class it can earn is `dedicated` (3%),
and only when step 7 shows the host held it. Without the steps below it is `shared` (5%).

Status (2026-11-16): one run of ten rounds, untuned, with the usual applications open, on a Ryzen 9 9900X. It earned
`shared`: the median control moved 2.5% between its fastest and slowest round, but 14 of 47 moved 5% or more. The
tuned steps (3 and 4) have not been run yet; `windows-host.ps1 tune` and `restore` have not been run either. That
class was read from the control spread, before the A/A arms, the interleaved dispatcher session and the recorded
environment existed; no run on this machine has used them yet.

## What the machine needs

- Windows 10 or 11 on x86-64, the .NET 10 SDK, Git for Windows (its Git Bash runs the script), and Python 3.
- No Docker, database or broker: every benchmark here runs in memory.
- An administrator PowerShell for steps 3 and 4, and for `restore` afterwards.

## Step 1: get the code

```powershell
git checkout samples/minimal-app
git pull --ff-only
git fetch origin 6c89de58addd0efd2371798043db7cecc3b31193
```

Remove any git worktree inside the repository folder (`git worktree list`). A nested one, such as
`artifacts/leased-baseline`, gives BenchmarkDotNet two projects with one name. `benchmarks/LeasedBaseline.props`
recreates it when you need it again.

## Step 2: quiet the machine

What ran during the untuned run of 2026-11-16, and what each costs:

| Source | Seen in that run | What to do |
| --- | --- | --- |
| Chat and coding-assistant desktop apps, browsers | Three such apps with more than 30 processes, 37 Node processes; Edge started mid-run | Quit them, including the tray icons. Start the run from a plain terminal, not from an agent session. |
| Windows Update | Seven scans and six downloads during the run | Settings, Windows Update, **Pause updates** for one week. |
| Microsoft Defender | Two signature updates and one scan | Run a quick scan before you start, so the idle trigger finds nothing to do. Optionally exclude the repository folder and `%USERPROFILE%\.nuget\packages` while you measure, and remove the exclusions afterwards. |
| Vendor software (AMD Software, ASUS Armoury Crate and its lighting and fan services) | AMD Install Manager started seven minutes in and used 23 CPU seconds | Quit AMD Software and Armoury Crate; stop the lighting service if you can do without it. |
| File sharing and sync (qBittorrent, OneDrive, Dropbox) | qBittorrent was running | Quit them. |
| Wi-Fi driver (`mtkwlex` on this board) | 25 driver events, Hyper-V virtual switch events with them | Use a cable, or switch Wi-Fi off once the build has restored its packages: the benchmarks need no network. |
| Docker Desktop, WSL | Not running then | `wsl --shutdown` and quit Docker Desktop: their virtual machine takes cores at will. |
| Windows' idle maintenance | | It starts when the machine has been idle a while, which is exactly when an unattended run is going. Run it before you start (Control Panel, Security and Maintenance, Maintenance, **Start maintenance**) and let it finish. |
| Sleep and screen saver | | Set sleep to **Never** on mains power. BenchmarkDotNet switches to the High performance plan per process, but the plan's own sleep timeout still applies. |

Then leave the machine alone: no mouse, no remote desktop session. Moving windows makes `dwm` work, and it is one of
the busiest processes on an idle desktop.

`windows-host.ps1 check` lists the busiest processes over two seconds. Before you start, the total should be below 2%
with nothing but `dwm`, `System` and `MsMpEng` near the top:

```powershell
powershell -File benchmarks/Outbox.Micro/windows-host.ps1 check
```

## Step 3: fix the frequency (administrator)

```powershell
powershell -File benchmarks/Outbox.Micro/windows-host.ps1 tune
```

It changes three settings of the **High performance** plan and makes it active:

- **Boost off** (`PERFBOOSTMODE` 0). A boosted core's clock depends on temperature and on how many other cores are
  busy, which differs between two arms measured a minute apart. This is the Windows form of the turbo switch in
  `host.sh tune`. The absolute times get longer (a 9900X runs at its 4.4 GHz base clock instead of up to 5.6 GHz); the
  ratios the report judges do not need the boost.
- **Minimum processor state 100%** (`PROCTHROTTLEMIN`), so a core does not ramp up from a low clock at the start of an
  iteration.
- **Core parking off** (`CPMINCORES` 100), so a parked core is not woken in the middle of a run.

It changes the High performance plan and not the active one because BenchmarkDotNet switches every benchmark process
to High performance and back. The old values (AC and DC) and the plan that was active go to
`%LOCALAPPDATA%\outbox-windows-host-backup.json`, which `restore` reads to put both back. If a value cannot be read,
`tune` stops before it changes anything. SMT can only be switched off in the firmware; step 4 makes it irrelevant instead.

## Step 4: reserve two cores (administrator, needs a reboot)

Windows has no `isolcpus`. The `ReservedCpuSets` registry value below asks the scheduler to leave a set of logical
processors alone unless a process asks for them by affinity. It is undocumented on client Windows (Microsoft documents
core reservation only through the IoT Enterprise configuration), so the Task Manager check below is required, not
optional. Pick two physical cores away from processor 0, which takes most interrupts, and
reserve both logical processors of each, so the SMT sibling stays idle too.

Find the topology first. On Windows each physical core is two adjacent logical processors (0 and 1, 2 and 3, ...);
check it with Sysinternals `coreinfo -c` if you are unsure. On a 9900X logical processors 0 to 11 are the first CCD and
12 to 23 the second. Reserve 14 to 17 (physical cores 7 and 8 on the second CCD):

```powershell
reg add "HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\kernel" /v ReservedCpuSets /t REG_BINARY /d 00C0030000000000 /f
```

The value is the 64-bit mask, least significant byte first: bits 14 to 17 are `0x3C000`, which is the bytes
`00 C0 03 00 00 00 00 00`. Reboot, then `windows-host.ps1 check` prints the reserved cores.

Give the measured processes one logical processor on each reserved core, 14 and 16: `(1 << 14) | (1 << 16)` is
`81920`. That is the `MICRO_AFFINITY` of step 5. BenchmarkDotNet's own process, the build and everything else stay on
the other cores, because they ask for no affinity.

Required: while the first round runs, Task Manager's Performance tab (Logical processors view) should show load on 14 and 16 only, with
15 and 17 idle. If 14 and 16 stay idle and the run goes on, the reservation keeps the pinned process out too: delete the
value, reboot, and measure with `MICRO_AFFINITY` alone.

Without this step `MICRO_AFFINITY=81920` still pins the measured processes, but other threads may run on those cores.

## Step 5: measure

From Git Bash, in the repository folder. The script takes a lock with `flock` where it exists; Git Bash has none, so
there it runs without a lock. The host check of `host.sh` prints "not exposed" on Windows; that is expected.

In a second window, record the machine's load for the whole run:

```powershell
powershell -File benchmarks/Outbox.Micro/windows-host.ps1 record results-host.csv
```

Then, in Git Bash:

```bash
OUTBOX_MICRO_ROUNDS=10 MICRO_MAX_ROUNDS=10 MICRO_AFFINITY=81920 MICRO_BASE_COMMIT=6c89de58addd0efd2371798043db7cecc3b31193 bash ci/micro-measure.sh
```

- Leave `MICRO_AFFINITY` out if you skipped steps 3 and 4.
- Before measuring, the script writes the inherited `DOTNET_` and `COMPlus_` variables to
  `results/micro/environment.txt`; the report prints them. A variable set in your user environment reaches every
  measured process, so check that file is what you expect.
- The dispatcher session now runs `OUTBOX_MICRO_ROUNDS` interleaved rounds: in each round base and head run next to each
  other, one launch each, and the report pairs them by round.
- Ten rounds took 1 hour 52 minutes for the micro cases and 7 minutes for the dispatcher session (untuned, 2026-11-16,
  when the session ran five launches per job). With boost off, and with ten session rounds, expect longer.
- The logs are `results/micro.log` and `results/session.log`.

When it ends, stop the recording with Ctrl+C.

Before a second run, remove the base worktree and set the old results aside:

```bash
git worktree remove --force ~/outbox-micro-base && mv results results-$(date +%H%M)
```

## Step 6: report

```bash
python benchmarks/Outbox.Micro/micro.py report results/micro results/micro-report.md --host-class shared --session results/session
```

Use `--host-class dedicated` only when step 7 allows it.

## Step 7: how much noise the machine had

**What the machine did.** The recording of step 5:

```powershell
powershell -File benchmarks/Outbox.Micro/windows-host.ps1 summary results-host.csv
```

The measurement itself keeps one or two logical processors busy, which is 4% to 8% of the total on 24. A median
much above that, a processor queue above 0 or a maximum near 100% means something else ran. The Windows event logs
name it; replace the times with your run's:

```powershell
$from = [datetime]'2026-11-16 17:37'; $to = [datetime]'2026-11-16 19:38'
'Microsoft-Windows-WindowsUpdateClient/Operational', 'Microsoft-Windows-Windows Defender/Operational', 'System' |
    ForEach-Object { Get-WinEvent -FilterHashtable @{ LogName = $_; StartTime = $from; EndTime = $to } -ErrorAction SilentlyContinue } |
    Group-Object ProviderName, Id | Sort-Object Count -Descending | Select-Object -First 15 Count, Name
```

About a thousand `UserModePowerService` events are BenchmarkDotNet switching the power plan once per benchmark
process; they are not noise.

**What the measurement saw.** As in step 7 of the Linux guide: the report's Calibration section lists the A/A arms
(`ControlAgain`, a second copy of the control) with the range of their per-round ratios and their verdict.

- Every A/A arm within 3% and "no difference shown": `dedicated` holds.
- Within 5%: `shared`.
- Wider, or any A/A verdict other than "no difference shown": the machine was noisier than `shared`; find what ran and
  measure again.

The spread of a control, `(highest round - lowest round) / median` from the Control column of "Every arm", no longer
decides the class. It mostly shows processes that landed in different speed modes (launch modes), which the report
flags per arm; read it as the diagnostic for those. The untuned run of 2026-11-16 had no A/A arms; its control spread,
for comparison: median 2.5%, three quarters below 8.1%, 14 of 47 at 5% or more, the worst 66%. Its slow rounds lay
further from the median (1.4%) than its fast ones (0.6%): stalls from other work, not a clock that drifted both ways.

## Afterwards

```powershell
powershell -File benchmarks/Outbox.Micro/windows-host.ps1 restore
reg delete "HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\kernel" /v ReservedCpuSets /f
```

Reboot after deleting `ReservedCpuSets`, or the two cores stay reserved. Resume Windows Update, and remove any Defender
exclusions you added.

Keep `results/micro-report.md` with the CPU model, the class, the round count and the summary of step 7.

## When something goes wrong

| What you see | Cause | What to do |
| --- | --- | --- |
| `fatal: '.../outbox-micro-base' already exists` | A worktree from an earlier run | The `git worktree remove` command of step 5 |
| Two projects with one name | A git worktree inside the repository folder | Step 1 |
| `tune needs an administrator prompt` | A normal PowerShell | Start PowerShell as administrator |
| Every benchmark times out after reserving cores | The reservation also keeps the pinned processes off those cores | Delete `ReservedCpuSets`, reboot, measure with `MICRO_AFFINITY` alone |
| The machine went to sleep | The plan's sleep timeout | Step 2 |
