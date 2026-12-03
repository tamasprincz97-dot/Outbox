> **Archived 2026-12-02.** Copied from `docs/performance/unmeasured-items-benchmark-guide.md` at commit `a8ae19d`, branch origin/bench/unmeasured-items-workstation-results (head b3797e5); origin/feat/health-checks has an earlier version (918e15f), with `git show a8ae19d:docs/performance/unmeasured-items-benchmark-guide.md`. Until this copy it existed only on unmerged branches. The text below is unchanged apart from wording: it is a historical record, not current guidance, and its relative links may not resolve here. The runs it describes were made on 2026-11-27; their results are in [unmeasured-items-results-2026-11-27.md](unmeasured-items-results-2026-11-27.md). Its host rule is superseded by [benchmark-rules.md](benchmark-rules.md).

# Measuring the "not measured" items on a VPS

A guide for a run on a Linux VPS. It measures what `docs/performance/release-notes.md` calls "not measured" for
branch `feat/masstransit-wolverine-interop` (at `8d50e90` or later), and brings the results back. The run measures
and reports. It changes no library code, it decides nothing, and it does not edit the release notes: the owner reads the
results and decides.

Written on 2026-11-27 from the release notes, the harness READMEs and `ci/`. None of the commands below has been run
on a VPS yet. The time figures are estimates, not measurements.

R1 to R9 ran on a Windows workstation on 2026-11-27: [unmeasured-items-results-2026-11-27.md](unmeasured-items-results-2026-11-27.md)
has the numbers, the decisions and what is still open (U9, U12, U16, and every throughput on a quiet host). That run
corrected the `compare_results.py` commands below, which had the arguments in the wrong order.

## 0. Rules for the run

- **Disposable infrastructure only.** The harnesses truncate the outbox schemas. Use the containers from
  `benchmarks/compose.yml` (all named `outbox-comparisons-*`) and nothing else. Touch no other container on the host.
- **Leave the source alone while a run is going.** BenchmarkDotNet rebuilds from the source, so an edit breaks the run.
  Remove any git worktree inside the repository folder before a BenchmarkDotNet run (`git worktree list`). Put base-commit
  worktrees *beside* the repository, never inside it.
- **One run at a time.** Two harnesses at once measure each other.
- **Run everything inside `tmux` or `screen`.** Several runs take hours, and a dropped SSH session must not end them.
- **Call each result a lead, not a finding,** unless it meets the rule of section 4.
- **Report failures as they are.** A row that throws, a lane that does not finish, or an A/A pair outside its range
  goes into the report. Do not rerun until it passes and keep only the pass.

## 1. The host

- Linux x86-64, **8 or more cores** (N25's contended cases need 8 threads; with fewer, `micro.py` reports
  "oversubscribed: not judged"), 16 GB RAM, 40 GB free disk, no swap pressure.
- .NET 10 SDK, `git`, `python3`, Docker with compose, `tmux`, `sysstat`, `util-linux`, `procps`.
- Prefer dedicated vCPUs. Before measuring, run `benchmarks/Outbox.Gates/host.sh check` and record its output. Steal
  above 0 means the host class is `shared` (section 4), whatever the provider calls it.
- Optional tuning (bare metal or dedicated only): `benchmarks/Outbox.Micro/dedicated-host.md`, steps 2 to 4
  (isolated cores, `host.sh tune`). Pin the containers off the measured cores with `docker update --cpuset-cpus`.

```bash
git clone https://github.com/tamasprincz97-dot/Outbox.git outbox
cd outbox
git checkout feat/masstransit-wolverine-interop
git log -1 --format='%H %s' > ../run-commit.txt
dotnet build Princz.Outbox.sln -c Release -nologo -v q
for h in Outbox.Comparisons Outbox.Gates Experiments/e16-body-owner Experiments/e17-kafka-clients; do
  dotnet build benchmarks/$h -c Release -nologo -v q -p:RunAnalyzers=false || echo "BUILD FAILED: $h"
done
docker compose -f benchmarks/compose.yml up -d
docker ps --filter name=outbox-comparisons --format '{{.Names}} {{.Status}}'
```

Hundreds of analyzer warnings are normal; an error is not. Expect four containers: pg, rabbit, kafka, nats.

Base-commit worktrees, created beside the repository and used in the runs below:

```bash
git worktree add ../outbox-base-micro 6c89de58addd0efd2371798043db7cecc3b31193   # before the micro audit (micro.yml's MICRO_BASE_COMMIT)
git worktree add ../outbox-base-item5 aad4fe8~1                                  # before the AMQP 1.0 owned connection (item 5)
```

Check that both exist (`git cat-file -e <commit>`). If a commit is missing, report it and skip the runs that need it.

## 2. What is not measured, and which run covers it

| # | Item (release-notes entry) | Covered by | Run |
|---|---|---|---|
| U1 | Comparisons warm-up by time instead of 50 operations (harness) | A/A of the comparison lanes | R1 |
| U2 | Micro "apply" items in the library (M01 to M21, N01, N24), plus the four items chosen from the four-host runs | Comparison lanes, HEAD against `6c89de58`; micro dispatcher session | R2, R4 |
| U3 | Commit `8c20985` and its review (Kafka second array, Wolverine `WaitAsync`, error-text repair) | `publishers` lane (Kafka rows), micro N23 and N24 | R2, R3, R4 |
| U4 | Kafka `ReuseAlternatePayloadArray` fix (small alternate survives a large array) | micro N24 (`Alternate`, `AlternateOff`, `Control`) | R4 |
| U5 | AMQP 1.0 publisher owns its connection, link recovery, `max_message_size` handling (item 5) | `RabbitMQ.AMQP.Client-confirmed-raw-p16`, `-p64`, HEAD against `aad4fe8~1` | R3 |
| U6 | AMQP 1.0 shared header, annotations and content-type symbol | same rows; `Amqp10MessageBenchmark.Build` | R3, R5 |
| U7 | `ZeroCopyBody` and the slab kept at its handed-over size | E16; `-zerocopy` rows of the publishers lane | R3, R6 |
| U8 | `Princz.Outbox.Transport.RabbitMqAmqp10`, `.KafkaDekaf`, `.Kafka`, `.Nats` "not measured for acceptance" | `publishers` and `endtoend` rows of each | R2, R3 |
| U9 | Dekaf batch-path flush (a batch waits for other lanes' sends) | E17 `--paths batch,window --lanes 1,4`, with and without `--slow-neighbour` | R7 |
| U10 | Micro items still `new`: N02 to N23, N25, N26 | micro rounds | R4 |
| U11 | Interop wire formats I01 to I06 (MassTransit envelope, Wolverine native, Kafka and NATS headers, AMQP 1.0) | micro rounds | R4 |
| U12 | Phase deadline reuse (`OutboxPhaseDeadline`) | `process` lane against `6c89de58` (only if the deadline change is newer than it; see R2) | R2 |
| U13 | AMQP `type` string per type id | `AmqpTypeNameBenchmark` (ids 1 and 9102) | R5 |
| U14 | Inbox processor and `InboxConsumer<T>` allocations | `--inbox` lane, `Princz-consumer-inmemory` (first and duplicate) | R8 |
| U15 | Gates stall arm changes (`--stall every` lateness rule, `--stall first` idle wait) | the stall arm itself, as a smoke check | R9 |
| U16 | E5 autovacuum, three arms (owner decision of round 2) | `benchmarks/Experiments/e5-autovacuum` | R10 (optional, long) |

**No harness exists for these**, so nothing here measures them. List them in the report as "no harness":

- `OutboxOptions.ChargeUnavailableAfter` (off by default; a behaviour, not a cost).
- The pooled batch's 1 MiB slab fix (no lane sends payloads above 1 MiB; `e8-large-payload-alloc` may come close; check
  its arguments before you count it).
- The Wolverine publisher's closure per send (no `WolverineOutboxPublisher` row in `Outbox.Comparisons`).
- R-4 nested saves and EF's `retry_count` read-back (no EF producer row; `Outbox.ProducerComparison` measures the Npgsql
  writers only).

## 3. The runs

Write every result under `~/results/<run>/` outside the repository, plus the exact command and `host.sh check` output
before and after.

### R1. A/A of the comparison lanes (U1), about 1.5 to 2 h

The warm-up rule changed, so the noise floor is unknown. Run the CI lane script twice on the same build:

```bash
bash benchmarks/Outbox.Comparisons/run-ci.sh ~/results/r1-a
bash benchmarks/Outbox.Comparisons/run-ci.sh ~/results/r1-b
python3 benchmarks/Outbox.Comparisons/compare_results.py --baseline ~/results/r1-a ~/results/r1-b ~/results/r1-report.md
```

Grep the logs for the warm-up cap line ("cap reached"): every cell that hit the 10 s cap is listed in the report. The
A/A spread per lane is the noise floor for R2 and R3. If `compare_results.py` takes its arguments differently, read its
`--help` or the top of the file and adapt; do not change the script.

### R2. Comparison lanes, HEAD against the pre-audit base (U2, U3, U8, U12), about 3 to 4 h

```bash
(cd ../outbox-base-micro && bash benchmarks/Outbox.Comparisons/run-ci.sh ~/results/r2-base)
bash benchmarks/Outbox.Comparisons/run-ci.sh ~/results/r2-head
python3 benchmarks/Outbox.Comparisons/compare_results.py --baseline ~/results/r2-base ~/results/r2-head ~/results/r2-report.md
```

- Measure base first, then head, then base and head once more, so drift lands on both: `r2-base2`, `r2-head2`. The
  report of all four: `compare_results.py --baseline ~/results/r2-base --baseline-recheck ~/results/r2-base2 --recheck ~/results/r2-head2 ~/results/r2-head ~/results/r2-report.md`.
- Rows that are new since the base (AMQP 1.0, Dekaf, `-zerocopy`) have no base value. Report them as absolute values.
- U12: find the deadline commit with `git log --format='%h %ad' -S OutboxPhaseDeadline -- Princz.Outbox | tail -1`. If it
  is older than `6c89de58`, R2 says nothing about U12; mark U12 "needs its own base" and skip it.

### R3. Publishers lane, focused rows (U5 to U8), about 1 h

```bash
export OUTBOX_COMPARISON_PUBLISHERS='RabbitMQ.Client-confirmed-raw-p16,RabbitMQ.Client-confirmed-raw-p64,RabbitMQ.Client-confirmed-raw-zerocopy,RabbitMQ.Client-confirmed-raw-batch-p16,RabbitMQ.AMQP.Client,Confluent.Kafka,Dekaf,NATS.JetStream'
for side in base head base head; do
  dir=$([ $side = base ] && echo ../outbox-base-item5 || echo .)
  (cd $dir && dotnet run --project benchmarks/Outbox.Comparisons -c Release -p:RunAnalyzers=false -- \
     --publishers --samples 5 --iterations 20 --output ~/results/r3-$side-$(date +%H%M))
done
```

- The base build may not know every row name. A row the base lacks is an error there: run the base with only
  `RabbitMQ.Client` and `RabbitMQ.AMQP.Client` and record which rows it lacked.
- Compare `RabbitMQ.AMQP.Client-confirmed-raw-p16` and `-p64` head against base (U5, U6), each `-zerocopy` row against
  the row of the same name without it in the same run (U7), and `Dekaf-*` against `Confluent.Kafka-*-linger0-*` (U8).

### R4. Micro rounds with the dispatcher session (U2, U3, U4, U10, U11), about 4 to 6 h

```bash
MICRO_BASE_COMMIT=6c89de58addd0efd2371798043db7cecc3b31193 OUTBOX_MICRO_ROUNDS=10 bash ci/micro-measure.sh
python3 benchmarks/Outbox.Micro/micro.py report results/micro ~/results/r4-micro-report.md --host-class shared
```

- The script makes its own base worktree at `$HOME/outbox-micro-base`. That is outside the repository, so it is fine.
- Add `MICRO_AFFINITY=<mask>` only with isolated cores (dedicated-host.md). Never pin to one logical processor.
- Use the host class that `host.sh check` earned (section 4).
- Ten rounds, because `keep` and `reconsider` need ten. Five rounds only show a direction.
- Copy `results/micro`, `results/micro.log` and `results/micro/environment.txt` to `~/results/r4/`.
- To narrow a rerun to a few items: `MICRO_FILTER='Princz.Outbox.Benchmark.Micro.N2*'`.

### R5. Single BenchmarkDotNet classes (U6, U13), about 15 min

```bash
dotnet run -c Release --project Princz.Outbox.Benchmark -- --filter '*Amqp10MessageBenchmark*' '*AmqpTypeNameBenchmark*' \
  --launchCount 3 --memory --artifacts ~/results/r5
```

These have a control in the same class. Report the allocated bytes column first; time on a VPS is a lead.

### R6. E16 body owner (U7), about 30 to 45 min

```bash
dotnet run -c Release --project benchmarks/Experiments/e16-body-owner -- --amqp amqp://compare:compare@localhost:55672/ --rounds 10 > ~/results/r6-e16.txt
```

The defaults are sizes 512, 8192, 65536 and 1048576, 4000 messages, 16 in flight. E16 measures the client alone; the
`-zerocopy` rows of R3 measure the library.

### R7. E17 Kafka clients, Dekaf batch flush (U9), about 1 to 1.5 h

```bash
dotnet run -c Release --project benchmarks/Experiments/e17-kafka-clients -- --paths batch,window --lanes 1,4 --rounds 10 > ~/results/r7-plain.txt
dotnet run -c Release --project benchmarks/Experiments/e17-kafka-clients -- --paths batch,window --lanes 1,4 --rounds 10 --slow-neighbour > ~/results/r7-slow.txt
```

The earlier lead (shared VM, two to four rounds) was 34,600 against 47,500 msg/s without the neighbour and 11,200
against 21,800 with it. Report whether ten rounds keep that direction.

### R8. Inbox lane (U14), about 20 min

```bash
OUTBOX_COMPARISON_LIBRARIES='Princz-repository,Princz-consumer-inmemory,MassTransit-consumer-inmemory' \
  dotnet run --project benchmarks/Outbox.Comparisons -c Release -p:RunAnalyzers=false -- --inbox --samples 5 --iterations 40 --output ~/results/r8-inbox
```

Run the same command in `../outbox-base-micro` for the before value, if that build has the `--inbox` lane.

### R9. Gates stall arm smoke check (U15), about 2 min

From `benchmarks/Outbox.Gates/README.md`:

```bash
dll=$(find benchmarks/Outbox.Gates/bin/Release -name 'Outbox.Gates.dll' | head -1)
dotnet $dll stall --stall every --out ~/results/r9/capacity.json
dotnet $dll stall --stall every --rate 5000 --every 10000 --out ~/results/r9/every.json
dotnet $dll stall --stall first --out ~/results/r9/first.json
```

This checks that the changed harness runs and judges overload by lateness (`lateInWindow` in the JSON). It decides
nothing; exit code 2 means overloaded or invalid, which is a valid result to report.

### R10. E5 autovacuum (U16), optional, several hours

Only if time is left. Follow `benchmarks/Experiments/e5-autovacuum/README.md` exactly, with its three arms. It
reconfigures the benchmark database, so run it last and recreate the database afterwards
(`docker compose -f benchmarks/compose.yml down -v && docker compose -f benchmarks/compose.yml up -d`).

## 4. How to read and judge

- **Host class**: `shared` (5%) on any VM with steal above 0 or shared vCPUs; `dedicated` (3%) with steal at 0 and
  nothing else running; `bare-metal` (1%) only on a tuned physical host. When in doubt, take the larger threshold.
- **A difference is a result** only when B is ahead of A in every interleaved round (nine of ten where the tool
  allows it) and the median gain is above the host's threshold and above the A/A spread from R1. Otherwise write
  "no difference shown on this host".
- **Allocation** is exact and can be trusted from one clean run. Time from a VPS is a lead unless it meets the rule above.
- **Throughput in the comparison lanes is never a gate** (`compare_results.py` reports it beside the base value but
  never fails on it). Report it with the min to max range of samples.

## 5. The report to bring back

One file, `~/results/REPORT.md`, plus the raw folders (tar them: `tar czf results.tgz -C ~ results`). The report holds:

1. The host: provider, CPU model (`lscpu`), cores, RAM, kernel, `dotnet --info` runtime line, `host.sh check` before and
   after each run, and the host class claimed.
2. The commit measured (`run-commit.txt`) and the base commits.
3. A table with one line per U-item: status (measured / lead / no difference shown / not run / no harness / failed),
   the numbers (allocation first, then time with its range), the run that produced it, and one line of comment.
4. Every failure, cap hit and skipped run, with the reason.
5. What was not measured, and why.

Do not edit `docs/performance/release-notes.md` or `options.md`. The owner moves an item from "not measured" to measured.
