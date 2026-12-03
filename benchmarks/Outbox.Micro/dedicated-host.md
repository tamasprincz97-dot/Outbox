# Running the micro benchmarks on a host with dedicated cores

The hosted CI runner shares its CPUs, so its report trusts no difference below 5%. Several items of the audit are worth
less than that (the layout and packing items, for one). This guide runs the same measurement on a Linux machine whose
cores are yours alone, where the report can trust 3%, or 1% after tuning.

Nothing here was run on such a host yet. The commands are the ones CI runs (`ci/micro-measure.sh`); the tuning steps come
from `benchmarks/Outbox.Gates/host.sh` and the kernel's documentation.

## Which host class you may claim

The class is the least difference the report trusts. Claim the one whose conditions the host meets:

| `--host-class` | Threshold | Conditions |
| --- | --- | --- |
| `shared` | 5% | Any virtual machine with shared vCPUs |
| `dedicated` | 3% | Dedicated cores (a cloud VM sold as dedicated vCPU, or an idle physical machine); steal at 0; nothing else running |
| `bare-metal` | 1% | A physical machine, tuned with `host.sh tune`, measured on isolated cores |

A too generous class does not make the numbers better; it makes the report call noise a result. When in doubt take the
class above.

## What the machine needs

- Linux on x86-64 with at least 4 cores. The host check and tuning use `vmstat` and `/proc`, so Windows and macOS do not work here; Windows has its own guide, [windows-host.md](windows-host.md).
- The .NET 10 SDK, `git`, `python3` (standard library only), `util-linux` and `procps`. `sysstat` adds `mpstat` to the host check.
- No Docker, database or broker: every benchmark here runs in memory.

## Step 1: get the code and build it

```bash
git clone <repository url> outbox && cd outbox && git checkout samples/minimal-app
```

```bash
git fetch origin 6c89de58addd0efd2371798043db7cecc3b31193
```

The second command fetches the commit before the audit, which the dispatcher session uses as its base. The measure
script builds before it measures, so there is no separate build step.

Remove any git worktree inside the repository folder (`git worktree list`), or run from a worktree outside it and pass
the project explicitly. A nested one, such as `artifacts/leased-baseline` (which `benchmarks/LeasedBaseline.props`
creates), gives BenchmarkDotNet two projects with one name.

## Step 2: quiet the machine

Do this for every class above `shared`.

1. **Stop what you do not need.** Other users, containers, databases, package updates and scheduled jobs. On Ubuntu, for
   example: `sudo systemctl stop docker cron unattended-upgrades apt-daily.timer apt-daily-upgrade.timer`.
2. **Run inside `tmux` or `screen`**, so a dropped SSH connection does not end a run of an hour or more.
3. **Leave the machine alone while it measures.** A second login that runs `htop` is a neighbour too.

## Step 3 (bare metal only): tune and isolate

Skip this step for `dedicated`.

**Frequency and SMT.** As root; `host.sh restore` undoes it, and so does a reboot:

```bash
sudo bash benchmarks/Outbox.Gates/host.sh tune
```

It sets the performance governor, switches turbo off and switches SMT off, then prints the host check. Turbo is off
because its frequency depends on temperature and on what the other cores do, which is noise between two arms.

**Isolated cores.** This is a boot setting. Pick two cores other than core 0 (2 and 3 here), add this to
`GRUB_CMDLINE_LINUX` in `/etc/default/grub`, run `sudo update-grub` (Debian and Ubuntu) and reboot:

```text
isolcpus=2,3 nohz_full=2,3 rcu_nocbs=2,3 irqaffinity=0,1
```

- `isolcpus` keeps the scheduler from placing other tasks on those cores.
- `nohz_full` stops the timer tick on a core that runs one task; `rcu_nocbs` moves kernel callbacks off it.
- `irqaffinity` sends device interrupts to cores 0 and 1.

After the reboot run `host.sh tune` again (its settings do not survive a reboot) and read the host check in step 4.

**The mask.** The measured processes are pinned with a processor mask: the sum of `2^core` over the cores. Cores 2 and 3
give 4 + 8 = 12:

```bash
echo $(( (1 << 2) | (1 << 3) ))
```

Two things to know about pinning:

- **Only the measured processes are pinned.** BenchmarkDotNet's own process, the build and the report stay on the
  other cores, which is what you want.
- **The kernel does not spread threads over isolated cores.** All threads of a pinned process start on the lowest core
  of the mask. That is fine here, because a case has one busy thread. The second core stays in the mask so the runtime
  does not configure itself for a single-processor machine (`Environment.ProcessorCount` would be 1).

## Step 4: check the host

```bash
bash benchmarks/Outbox.Gates/host.sh check
```

| Line | `dedicated` | `bare-metal` |
| --- | --- | --- |
| Steal (`st`, the last column of `vmstat`) | 0 in every sample | 0 in every sample |
| CPU pressure, `some avg10` | 0.00 | 0.00 |
| governor | whatever the host exposes | `performance` |
| intel no_turbo, or cpufreq boost | whatever the host exposes | `1`, or `0` for boost |
| SMT | whatever the host exposes | `off` |
| isolated cores, nohz_full cores | empty | the cores of step 3 |

A virtual machine prints "not exposed" for most of the frequency lines. That is expected, and it is one reason a VM is
never `bare-metal`. If steal is above 0 the cores are not dedicated: use `shared`.

## Step 5: measure

Ten rounds, so one round in ten may fall behind without losing the verdict. Add `MICRO_AFFINITY=12` (your mask) in front
on a host with isolated cores:

```bash
BENCHMARK_LOCK=/tmp/outbox-benchmarks.lock OUTBOX_MICRO_ROUNDS=10 MICRO_MAX_ROUNDS=10 MICRO_BASE_COMMIT=6c89de58addd0efd2371798043db7cecc3b31193 bash ci/micro-measure.sh
```

- It builds, prints the host check, writes the inherited `DOTNET_` and `COMPlus_` variables to
  `results/micro/environment.txt`, runs every case for every round into `results/micro`, then runs the dispatcher as it
  was before the audit and as it is now into `results/session`, in the same number of rounds, base and head next to each
  other in each round.
- Five rounds took 2 h 29 min on the hosted runner, about 27 minutes per round with the fixed part, so plan about
  4.5 hours for ten on a similar host. `ci/micro-measure.sh` refuses more than 6 rounds (what CI's 180 minutes fit)
  unless `MICRO_MAX_ROUNDS` allows them, hence `MICRO_MAX_ROUNDS=10` above.
- Leave `MICRO_BASE_COMMIT` out to skip the dispatcher session.
- The logs are `results/micro.log` and `results/session.log`.

Before a second run, remove the base worktree and set the old results aside, or the script stops at the worktree:

```bash
git worktree remove --force ~/outbox-micro-base && mv results results-$(date +%H%M)
```

## Step 6: report

With the class you may claim:

```bash
python3 benchmarks/Outbox.Micro/micro.py report results/micro results/micro-report.md --host-class dedicated --session results/session
```

The report is `results/micro-report.md`. Exit code 2 means a case has no result or fewer than five rounds; the report
names it. `benchmarks/Outbox.Micro/README.md` explains the verdicts and the Recommendation column.

## Step 7: check that the host was as quiet as you claimed

The report's Calibration section lists the A/A arms (`ControlAgain`): a second copy of the control, so its per-round
ratio to the control shows what the host does to two identical arms.

- **Spread of an A/A arm** is the range of its per-round ratios, printed beside it. Its verdict must be "no difference
  shown".
- **Below the threshold of your class** on every A/A arm, with no verdict other than "no difference shown": the class
  holds.
- **Above it on any**: the host was noisier than the class. Report again with the class above, or find what ran
  (`journalctl --since`, the steal column) and measure again.

The Control column of "Every arm" shows the median over the rounds and its lowest and highest round, for example
`12.4 µs (12.3 to 12.6, n=10)`. Its spread, `(highest - lowest) / median`, no longer decides the class: it mostly
measures whole processes landing in different speed modes (launch modes), which the report flags per arm. Read it as
the diagnostic for those modes.

## Afterwards

- `sudo bash benchmarks/Outbox.Gates/host.sh restore`, and take the boot parameters out again if the machine has other work.
- Keep `results/micro-report.md` with the host's CPU model, the class and the round count: a write-up states all three.
- Decide the items as `docs/handover-2026-11-16-micro-benchmarks.md` lists under "Next steps".

## When something goes wrong

| What you see | Cause | What to do |
| --- | --- | --- |
| `fatal: '.../outbox-micro-base' already exists` | A worktree from an earlier run | The `git worktree remove` command of step 5 |
| `fatal: invalid reference: 6c89de5...` | The base commit was not fetched | The `git fetch` command of step 1 |
| The report says "not measured" for every item | Fewer than five rounds | `OUTBOX_MICRO_ROUNDS` of 5 or more |
| One item is "not measured" | That benchmark failed | Search `results/micro.log` for its class name |
| Steal above 0 on a "dedicated" VM | The provider oversells, or a burstable instance type | Another instance type, or report as `shared` |
