# Quiet-host run, 2026-12-09: one script for every pending benchmark

`benchmarks/run-quiet-host.sh` runs every benchmark that waits for a quiet Linux host, in one go, and packs the results
into one archive. Production runs Linux with server GC (owner decisions D6 and C8), and the owner accepts the tuned WSL2
Ubuntu distro on the workstation as that host (benchmark-rules.md). The cloud VM cannot decide time. The script only
calls the existing harnesses: `matrix.py`, `hostprobe.py`, `analyze.py`, `reanalyze.py`, `verify_arms.py`,
`micro.py`, `host.sh`, BenchmarkDotNet on `Princz.Outbox.Benchmark`, and `benchmarks/compose.yml`.

## The command

From the repository root, in WSL2 Ubuntu (the clone under `$HOME`, for example `~/Outbox`, never under `/mnt/c`):

```bash
cd ~/Outbox && git pull                       # the branch with this script
bash benchmarks/run-quiet-host.sh --dry-run   # read every command first; nothing runs
bash benchmarks/run-quiet-host.sh --smoke     # about 40 minutes: proves Docker, the SDKs and every stage
bash benchmarks/run-quiet-host.sh             # the real run, about 17 hours
```

Results go to `~/quiet-host-runs/<time>` on the Linux file system. The script refuses an `--out` under `/mnt` (the
Windows drives are slow through 9P, and the fsync probes would measure that instead of the disk Postgres uses) or
inside the repository.

Keep the WSL window open all night. Closing it stops the run the same way a Ctrl-C does, and closing the last WSL window
can shut the distro down; `--resume` continues either way.

After a Ctrl-C, a crash or a reboot, run `bash benchmarks/run-quiet-host.sh --resume`. It continues the newest run under
`~/quiet-host-runs` with the sizes it started with (`--smoke`, `--micro-rounds` and the other options are kept in the
run's `options.env`). Finished measuring steps are skipped. An interrupted matrix step continues inside its session,
because `matrix.py` resumes from its own `runs.jsonl`. An interrupted micro step starts again. The preflight runs again
on every start, so each sitting gets its own quietness check (the earlier one is kept as `0-preflight-<time>`), and the
analysis and the archive are rebuilt from everything measured so far.

To split the run over two nights:

```bash
bash benchmarks/run-quiet-host.sh --skip matrix    # night 1, about 5 hours: preflight, micro, lane B, analysis, archive
bash benchmarks/run-quiet-host.sh --resume         # night 2, about 12 hours: the matrix stage, then analysis and archive again
```

Both nights must run from the same checkout. Every step records the commit and dirty-tree digest it ran from in
`sources.tsv`. Before measuring, `--resume` checks all completed measurements in the folder, even those excluded by
`--only`, `--skip` or the short profile. A source mismatch stops the run. Analysis and packaging alone can still inspect
older results. `MANIFEST.md` names each step's source.
If `verify_arms.py` fails on a session, the analysis writes no `analyze-exact.md` for it. It keeps the report as
`analyze-exact.UNVERIFIED.md`, headed "NOT A VALID VERDICT".

`--list` prints every step with its estimate and the items that have no harness yet. `--help` lists the options.

## Before you start

1. Windows: quit Docker Desktop (tray icon, Quit Docker Desktop) and every other heavy program. The preflight refuses
   while `Docker Desktop.exe` runs or while `docker` in WSL is Docker Desktop's. Set the power plan to High performance
   or Ultimate performance, keep the machine plugged in, turn sleep off, and pause Windows Update for the night (a
   restart for an update ends the run). Then run `wsl --shutdown` once, so the VM starts fresh with the `.wslconfig`
   you want (the 2026-12-06 one: 20 processors, 32 GB, no swap).
2. WSL2 Ubuntu: the clone must be under `$HOME`, not `/mnt/c`. `benchmarks/Outbox.EndToEnd/setup-wsl.sh --yes` sets up
   systemd, Docker Engine inside the distro and the SDK. Check that Docker runs with `docker info`; if not,
   `sudo systemctl start docker`.
3. .NET SDK 10 and SDK 11 (11.0.100), with both runtimes. If one is missing, the preflight prints the install command,
   or rerun with `--install-sdks`. This installs to `~/.dotnet` through `dotnet-install.sh`. Once `~/.dotnet` exists,
   both SDKs must be in it: its `dotnet` is the one the script and `matrix.py` use, and it does not see an SDK that apt
   put in `/usr/lib/dotnet`. `--install-sdks` checks `~/.dotnet` for that reason.
4. `python3`, about 40 GB free under `$HOME`, and at least 9 cores in the VM. A P09 case of N threads needs N + 1 cores,
   so fewer than 9 mark `Threads=8` oversubscribed (and fewer than 5 `Threads=4`), and `micro.py` does not judge them.
5. No git worktree inside the checkout, and no other `dotnet` process running. Exited ones that were not reaped yet
   (`[dotnet] <defunct>`) do not count, for the script or for `matrix.py`.
6. Leave the source tree alone while the run is going. BenchmarkDotNet and `matrix.py` build from it.

## What it runs

| Stage | Step | Estimate | What |
|---|---|---|---|
| 0 | `preflight` | 2 min | Checks WSL, the SDKs and runtimes, Docker and the compose images, disk, git state and host info. Runs the unit tests of the matrix harness and of `micro.py`, and a 60-second `hostprobe.py` quietness probe. It refuses (unless `--force`) when steal is above 1%, CPU pressure `some avg10` is above 1, another `dotnet` process runs, or a worktree is nested. Writes `preflight.txt`, which benchmark-rules.md requires next to the results |
| 1 | `micro-p08-wks`, `-srv` | 10 + 10 min | P08: `AsyncWakeEvent` against the old channel notifier, with the A/A arm. 10 rounds in the `ci/micro-measure.sh` schedule, under workstation GC and then server GC (`--envVars DOTNET_gcServer:1`) |
| 1 | `micro-p09-wks`, `-srv` | 20 + 20 min | P09: `LinkedPool` against `BoxPool` and `Lock`+`Stack`, at `Threads` 1, 2, 4 and 8, with the A/A arm. This is the LinkedPool decision (linkedpool-decision-brief-2026-12-09.md) |
| 1 | `micro-n26-wks`, `-srv` | 65 + 65 min | N26: the RabbitMQ 0.9.1 send lock, with DotNext, `SemaphoreSlim`, `Own` (arm C, D1), `PooledFifo`, and the two `MutexSlim` reference arms (`MutexSlim`, `MutexSlimDirect`), at `Tasks` 1, 4 and 8 and three hold modes |
| 1 | `micro-deadlinewait-wks`, `-srv` | 10 + 10 min | B12 `DeadlineWait` micro, class `N29_DeadlineWait`: `Task.WaitAsync` with the `ContinueWith` abandon counter (the code before bfc0bd0), its A/A copy, `DeadlineWait`, and a plain await as the floor, each with `RunContinuationsAsynchronously` false and true. The step looks the class up and marks itself `not-available` in a checkout without it |
| 1 | `micro-n30-wks`, `-srv` | 20 + 20 min | N30 compares the old channel notifier (`Control`), its A/A copy, the current `WakeEvent` and an informational DotNext control. Pending and suspended reads use a cancelable token in 1 or 4 independent notifier streams. B/op measures bytes per wake. The production multi-batch relay uses one notifier. Use N27 for relay signal cost. The reporter requires same-case A/A for a verdict and leaves speed versus allocation trade-offs to the owner. The smoke profile omits A/A and shows measurements without advice. |
| 2 | `matrix-main` | 4 h | Lanes A, B and C, all three transports, the seven arms plus `n10-shared#2` in every round (the review guide's design) |
| 2 | `matrix-null` | 1 h 45 min | A null session, lanes A and B. Every arm label runs the reference build, which measures the rule's false-positive rate |
| 2 | `matrix-f1-rollforward` | 1 h 15 min | F1, step 1 of N1: the n10 DLLs on .NET 11 (`n10-shared@11`, `n10-bcl@11`) beside the n10 and n11 builds, lanes A and B, NATS and Dekaf |
| 2 | `matrix-f1-tier-on`, `-pgo-off`, `-tier-off` | 3 x 1 h | F1, step 2 of N1: lane A, NATS and Dekaf, with a 10-second minimum warm-up. Tiering as shipped, then `DOTNET_TieredPGO=0`, then `DOTNET_TieredCompilation=0` |
| 2 | `matrix-servergc` | 1 h 45 min | Lanes A and B, all transports and arms, with server GC (`DOTNET_gcServer=1`) |
| 3 | `laneb-notifier` | 40 min | Lane B, `n10-shared` and its A/A copy, all transports. Checks `AsyncWakeEvent` wake latency, the AMQP 1.0 `DeadlineWait` saving (about 100 B per message expected), and `BoxPool` contention (`contended / rented`) for the LinkedPool brief |
| 4 | `analysis` | 5 min | For each session: `verify_arms.py`, `analyze.py --out` (exact rule) and `reanalyze.py --clean s2c`. Also `micro.py report` for each micro run, and a lane B table that sets this run's `n10-shared` beside the 2026-12-09 snapshot. `verify_arms.py` reads each session's shape from its `session.json` and `matrix.log` (the B13 schedules, arm subsets, `n10-shared#2`, the roll-forward arms, null and soak sessions) and is strict: any mismatch fails the step. `reanalyze.py` prints `not applicable: <reason>` for a section that does not fit a session (no lane B, one arm, a soak session); a section that raises is written as failed, and that fails the step too |
| 5 | `package` | 5 min | `MANIFEST.md` (commit, SDKs, host, step status and timings) and `<results>.tar.gz` next to the results folder. Arm builds are left out |

The total is about 17 hours, of which the matrix stage takes about 12. The 2026-12-09 matrix session alone took 3 h 40
min. Each matrix step starts fresh containers (`docker compose down -v`, then `up --wait`, with WAL timing on, as in the
2026-12-09 session) and stops them afterwards. Micro steps run with the containers stopped.

Not available yet, so listed and not run: B18 `RuntimeAsyncWindowBenchmarks`, the B23 task-like builder probe, and an
A/A arm for N26. The B12 `DeadlineWait` micro is available now (`N29_DeadlineWait`) and runs in stage 1, and so does
the review's three-arm notifier micro (`N30_NotifierArms`).
`benchmarks/remaining-runs.sh o1|capacity` also waits for a Linux host but is outside this programme.

## Stopping

- Ctrl-C (or a closed terminal) stops the current command, marks the step `interrupted`, stops the benchmark
  containers, shuts the build servers down and kills a leftover `hostprobe.py` sampler. Continue later with `--resume`.
- To stop a matrix step after its current run without losing that run, run `touch <results>/2-matrix/<session>/STOP`
  (for stage 3, `<results>/3-laneb/notifier/STOP`).

## What to send back

The script ends with `send back: ~/quiet-host-runs/<time>.tar.gz`. Copy that file and its `.sha256` to Windows with
`cp ~/quiet-host-runs/<time>.tar.gz* /mnt/c/Users/<you>/Downloads/`, then attach both. The archive holds:

- `MANIFEST.md`, `preflight.txt`, `status.tsv`, `timeline.txt`, and `logs/<step>.log`
- `0-preflight/`: host info, `host.sh check`, the probe CSV and its summary, the unit test output
- `1-micro/<item>-<wks|srv>/`: BenchmarkDotNet results
- `2-matrix/<session>/` and `3-laneb/notifier/`: full `matrix.py` sessions (`session.json`, `runs.jsonl`,
  `matrix.log`, lane A, B and C results, and arm checks)
- `4-analysis/`: the verifier, analysis and micro reports

If a step failed, send the archive anyway. `MANIFEST.md` and `logs/` show what happened. A smoke run is only a wiring
check: send it only if it fails.
