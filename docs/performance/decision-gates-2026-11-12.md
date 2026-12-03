# Decision gates: first runs on PR #10 (2026-11-12)

Status (2026-12-02): a dated record; the runs below are unchanged. CI runs on GitHub Actions again since `b5c11e0` (tests, `benchmarks-dry`, package publish). The Decision gates workflow with the stall comparison is `.latchkey/workflows/gates.yml`, started by the commit marker `[benchmark-experiments]` rather than a label, and Latchkey cannot run jobs since `8c232e9`, so that comparison has still not run; it is measurement plan A3. On 2026-11-27 the dispatcher session (Windows workstation, ten paired rounds, BenchmarkDotNet, both sides after B1) allocated about 15.4 KB per batch of 100 on the asynchronous path, base and head within 49 B ([unmeasured-items-results-2026-11-27.md](unmeasured-items-results-2026-11-27.md), section 4.4). That is other code on another host, so the 1.5x question is not settled. The stall-duplicate figures of run #6 are now cited by `OutboxOptions.BatchPublish` and options.md.

What the "Decision gates" workflow measured for the items B1, C1, C2, E1, A1 and A2
that wait for a decision, what else the work turned up, and what is still open. How the workflow works is in
`benchmarks/Outbox.Gates/README.md`.

Status: decided, see "Decisions". C1 and C2 missed their gates in all five runs. E1 and A1 met theirs in all five. B1
met its gate in runs #4 and #9 and missed it in #5, #7 and #10, under the rule that now allows its process lane one round in ten behind (see "Runs
#7 and #9, and B1's rule"). A2 missed its gate on GitHub too, and the stall rule turned out to be wrong (see "Run
#6"); the owner's quiet-host measurement of A2 is in [experiments-2026-11-12-pr10.md](experiments-2026-11-12-pr10.md).

## Decisions (owner, 2026-11-12)

| Item | Decision |
|---|---|
| B1 in-flight window | Keep |
| C1 batch publish | Keep as an option, off by default: `OutboxOptions.BatchPublish` |
| C2 save and next claim | Keep as an option, off by default: `OutboxOptions.ClaimWithSave` |
| E1 inbox duplicate | Keep |
| A1 delete and split rows | Keep |
| A2 fillfactor | Keep as it was, an opt-in statement |

With C1 off by default, the end-to-end rows changed names. In everything below, `PrinczDispatcher-p16` and `-p64` ran
the batch path and the `-permessage` rows were the per-message control. Now the plain rows are per message and the batch
path is `-p16-batch` and `-p64-batch`.

Further decisions of the same day:

- The checks of these items left `gates.py`: its `STEPS`, `ITEMS` and `CHECKS` are empty, and the gates job is skipped
  until an undecided change adds to them. The E12 sweep left the experiments job with A2. (Noted 2026-12-02: this is
  no longer the state of `gates.py`. Commit `9408659` of 2026-11-14 added the items O3, O1 and R3 with their steps
  and checks, and they are there today.)
- The stall test stays, judged against the base commit in the same job (see "Run #6").
- Two allocations found by the scan were removed after these runs, at the owner's request (see "Other measurements"); neither removal is measured in a lane.
- What stayed unmeasured is in [not-measured-2026-11-12.md](not-measured-2026-11-12.md).

Commit names: the branch was rewritten after these runs. Run #9's head `46fa161` was the commit that added
`.claude/skills`; it is now on the branch `chore/claude-skills`, and the library it measured is that of `61d3dc2`. Run
#10's head `7c14bc2` and its parent `737f023` are one commit now, `3c2c439`. `bf46e2f` is `7cc8112`.

## Runs

Both runs: GitHub-hosted `ubuntu-24.04`, 2 logical CPUs on one core, PostgreSQL 17.11 and RabbitMQ 4.4 as service
containers on the same machine, 10 interleaved rounds, BenchmarkDotNet with 5 launches. Steal was 0.00% in every step;
CPU pressure (`/proc/pressure/cpu`, some avg10) reached 22 to 62, so the harness, the database and the broker competed
for the two CPUs.

| Run | Head | CPU | Rule the run applied |
|---|---|---|---|
| [#4](https://github.com/tamasprincz97-dot/Outbox/actions/runs/43130967158) | `6f1d1c2` | Intel Xeon Platinum 8573C | Ranges must not overlap. Re-judged below with the per-round rule, from its artifact |
| [#5](https://github.com/tamasprincz97-dot/Outbox/actions/runs/43182784123) | `6e237ce` | AMD EPYC 9V45 | Per-round ratios |

The range rule decided almost no lane check on this runner: lane noise floors (spread of an arm over its ten runs) were
21% to 217%. Since `6e237ce` a lane check is judged on the ratio of B to A per round: shown when B is ahead in every
round and the median ratio is at least 5% (the hosted runner's class), or the gate's own figure. The BenchmarkDotNet
launches and E12's arms are not measured in pairs and keep the range rule.

## Verdicts (per-round rule)

| Item | Run #4 | Run #5 | Deciding check |
|---|---|---|---|
| B1 window | gate met (6 of 6) | gate not met (5 of 6) | Process lane against the base commit: ahead in 10 of 10 rounds, median +35%; then 8 of 10, median +8.5% |
| C1 batch publish | gate not met | gate not met | Batch path at 16 against per message at 64: median 18% and 21% behind, ahead in 2 of 10 rounds both times |
| C2 chained claim | gate not met | gate not met | One lane, delayed database: median +5.4% (8 of 10 rounds), then +1.2% (6 of 10). The gate asks 10% |
| E1 inbox duplicate | gate met | gate met | Against Wolverine-store: median 42% and 41% better |
| A1 delete row | gate met | gate met | `Princz-delete` against Wolverine: median 20% and 12% better; against Erickson 41% and 44% |

A verdict needs every required check. "Gate not met" means no harm and no gain was shown on this host, not that the
change is worse. No required check came out "worse" in either run.

### B1: the dispatcher's own in-flight window

| Check | Run #4 | Run #5 |
|---|---|---|
| Process lane 512 B, head against base | 1,367k against 1,059k msg/s; 10 of 10 rounds | 2,686k against 2,486k msg/s; 8 of 10 rounds |
| Past the Wolverine row | ahead in 10 of 10, median +64% | ahead in 10 of 10, median +438% |
| Past the Slim row | ahead in 10 of 10, median +151% | ahead in 10 of 10, median +208% |
| Allocation per batch, synchronous publishes | 688 B against 1,168 B | 688 B against 1,168 B |
| End to end 512 B x 100, parallelism 64, `-permessage` against base | level (median +8.6%, 6 of 10) | level (median +0.2%, 5 of 10) |

BenchmarkDotNet, base and head in one session (`DispatchBenchmarks`, 100 messages of 512 B, a memory store):

| Case | Host | Base | Head | Ratio | Allocated, base to head |
|---|---|---:|---:|---:|---|
| Publishes complete at once | run #4 | 24.7 µs | 18.3 µs | 0.74 | 1,040 B to 688 B |
| | run #5 | 18.2 µs | 10.7 µs | 0.59 | 1,040 B to 688 B |
| Publishes complete later, on the thread pool | run #4 | 50.4 µs | 51.4 µs | 1.02 | 20.0 KB to 31.3 KB (1.57x) |
| | run #5 | 35.3 µs | 31.9 µs | 0.91 | 20.0 KB to 30.3 KB (1.51x) |

- The window is faster when publishes complete at once, which only a publisher without I/O does (the process lane).
- When publishes complete later the time is level or slightly better on two-CPU runners, and the window allocates about
  10 KB more per 100-message batch. No gate check covers that allocation: the plan's allocation clause is checked on
  the synchronous path only. Not profiled; the guess is pooled publish state machines that miss the pool with sixteen
  in flight.
- Lead, not a finding: on a 4-vCPU cloud VM the asynchronous case was 1.79x slower than base (152.8 µs against 85.6 µs,
  two launches). The CI runners did not show it, so it may depend on the core count.

### C1: batch publish path

| Check | Run #4 | Run #5 |
|---|---|---|
| Publisher lane 512 B x 100: `raw-batch-p16` against `raw-p64` (the gate) | 13,863 against 16,176 msg/s; 2 of 10 rounds | 14,486 against 20,470 msg/s; 2 of 10 rounds |
| Allocation: `raw-batch-p16` against `raw-p16` | 179.7 KB against 212.0 KB (-15%) | 180.4 KB against 212.7 KB (-15%) |
| `raw-batch-p16` against `raw-p16` (supporting) | median +25%, 8 of 10 | median +6%, 6 of 10 |
| End to end, `PrinczDispatcher-p16` against its `-permessage` twin | median +18%, 7 of 10 | median +29%, 8 of 10 |
| End to end, `PrinczDispatcher-p64` against its twin | median +11%, 8 of 10 | median +19%, 6 of 10 |

The batch path at 16 did not reach the per-message rate at 64 in either run, which is what the plan's gate asks. It
allocates less, and end to end it is level or ahead of its per-message twin. The stall clause (E3) is not measured yet.

### C2: save and next claim in one round trip

The chain stage ran behind `delay_proxy.py`. The empty round trip measured through it was 0.757 ms (run #4) and
0.774 ms (run #5), against 0.055 ms and 0.063 ms direct.

| Check | Run #4 | Run #5 |
|---|---|---|
| One lane: chained against unchained | 3,629 against 3,398 msg/s; median +5.4%, 8 of 10 | 4,231 against 4,109 msg/s; median +1.2%, 6 of 10 |
| Four lanes (supporting) | median -4.1%, 3 of 10 | median +3.5%, 8 of 10 |

A batch of 100 takes about 25 ms end to end here, so one saved round trip of 0.7 ms is about 3% of it. The 10% the
gate asks needs a round trip near 2.5 ms or a faster publish; the workflow's `delay_ms` input sets the delay.

### E1 and A1

- E1: the duplicate took 0.440 ms and 0.319 ms against Wolverine-store's 0.765 ms and 0.551 ms. Against the base commit
  no gain was shown (0.456 ms in run #4; ahead in 9 of 10 rounds in run #5, median +16.5%): the base was already below
  Wolverine-store on these runners, where a local round trip costs 0.06 ms.
- A1: complete at 512 B x 100, `Princz-delete` 0.837 ms and 0.556 ms; Wolverine 1.055 ms and 0.649 ms; Erickson
  1.538 ms and 0.996 ms. In run #5 `Princz-delete` was ahead of all three, `Princz` (mark processed) included, in 10 of
  10 rounds.

### D1: one-message read, split (medians, ms, run #5)

| Data source | Read | Empty round trip | Claim on the server | Pool rent | Client remainder | Rollback on dispose |
|---|---:|---:|---:|---:|---:|---:|
| plain, direct | 0.182 | 0.063 | 0.046 | 0.001 | 0.072 | 0.073 |
| `UseOutboxDispatchSettings`, direct | 0.136 | 0.067 | 0.045 | 0.001 | 0.023 | 0.073 |

## Runs #7 and #9, and B1's rule

Two more runs on the hosted runner, 10 rounds each, steal 0.00%.

| Run | Head | CPU | Complete |
|---|---|---|---|
| [#7](https://github.com/tamasprincz97-dot/Outbox/actions/runs/43189066091) | `86a1fad` | AMD EPYC 9V74 | Rounds only: a push cancelled it during the BenchmarkDotNet session. Judged from its artifact |
| [#9](https://github.com/tamasprincz97-dot/Outbox/actions/runs/43200019617) | `46fa161` | AMD EPYC 7763 | Yes, 5 BenchmarkDotNet launches |

Run #8 (`2437ebc`) was cancelled in its rounds by the next push and left nothing to judge.

| Check | Run #7 | Run #9 |
|---|---|---|
| B1 process lane against the base commit | +7.4%, ahead in 8 of 10 | +19.4%, ahead in 9 of 10 |
| B1 process lane past Wolverine | +290%, 10 of 10 | +30.4%, 9 of 10 |
| B1 process lane past Slim | +156%, 10 of 10 | +189%, 10 of 10 |
| B1 allocation per batch | 1,168 B to 688 B | 1,168 B to 688 B |
| B1 end to end at parallelism 64, per message | +8.9%, 9 of 10 | +1.5%, 7 of 10 (level) |
| B1 publishes complete later (BenchmarkDotNet) | not measured | 78.4 µs to 79.1 µs, ratio 1.01, "Same"; 20.1 KB to 30.1 KB (1.50x) |
| B1 publishes complete at once (BenchmarkDotNet) | not measured | 48.6 µs to 40.0 µs, ratio 0.83, "Faster"; 1,040 B to 688 B |
| C1 batch path at 16 against per message at 64 | -18.1%, 2 of 10 | -26.4%, 2 of 10 |
| C2 chained against unchained, one lane, delayed | +1.4%, 6 of 10 | +2.4%, 7 of 10 |
| E1 duplicate against Wolverine-store | +38.0%, 10 of 10 | +33.4%, 9 of 10 |
| A1 `Princz-delete` against Wolverine | +9.8%, 8 of 10 | +19.4%, 8 of 10 |
| A1 `Princz-delete` against Erickson | +48.6%, 10 of 10 | +50.1%, 10 of 10 |

Percentages are the median of the per-round gains of B over A.

**B1's rule.** Under "ahead in every round" B1 met its gate only in run #4. Its process lane lost one or two rounds in
each later run while the median gain was 7% to 19% and no check came out worse, and the owner's quiet-host verdict is
to keep B1. On the owner's instruction, B1's three process-lane speed checks now pass when B is ahead in at least nine
of ten rounds (`ahead_share` 0.9 in `gates.py`) with the median gain still at or above the host class's threshold.
Every other check keeps "every round". Re-judged from the four artifacts:

| Run | Process lane against the base commit | B1 under nine of ten |
|---|---|---|
| #4 | 10 of 10, +35.4% | gate met |
| #5 | 8 of 10, +8.5% | gate not met |
| #7 | 8 of 10, +7.4% | not measured (no BenchmarkDotNet); the lane check alone is not shown |
| #9 | 9 of 10, +19.4% | gate met |

So the relaxed rule changes one verdict, run #9. Runs #5 and #7 still miss it with eight rounds of ten.

### Run #10, after the decisions

[Run #10](https://github.com/tamasprincz97-dot/Outbox/actions/runs/43212616775) measured `7c14bc2`, where C1 and C2 are
options and the end-to-end rows have their new names (AMD EPYC 9V74, 10 rounds, 5 BenchmarkDotNet launches).

| Check | Run #10 |
|---|---|
| B1 process lane against the base commit | +8.7%, ahead in 8 of 10: not shown under nine of ten |
| B1 process lane past Wolverine, past Slim | +266% and +158%, 10 of 10 each |
| B1 allocation per batch | 1,168 B to 688 B |
| B1 end to end at parallelism 64, default rows of both builds | +5.8%, 6 of 10 (not below) |
| B1 publishes complete later (BenchmarkDotNet) | level, 4.8% better by medians inside a 4.7% noise floor |
| B1 publishes complete at once (BenchmarkDotNet) | 33.6% faster, ranges apart |
| C1 batch path at 16 against per message at 64 | -18.0%, 1 of 10 |
| C1 `-p16-batch` against `-p16`, `-p64-batch` against `-p64` | +12.6% (7 of 10), +12.2% (8 of 10) |
| C2 chained against unchained, one lane, delayed | -1.3%, 5 of 10 |
| E1 duplicate against Wolverine-store | +35.4%, 10 of 10 |
| A1 `Princz-delete` against Wolverine, against Erickson | +15.3% (9 of 10), +46.6% (10 of 10) |

Verdicts as in runs #5 and #7: B1, C1 and C2 not met, E1 and A1 met. Over the five runs B1's process lane was ahead of
the base commit in 10, 8, 8, 9 and 8 rounds of ten, with a median gain of 7% to 35%.

## Run #6: A2 and the stall test

[Run #6](https://github.com/tamasprincz97-dot/Outbox/actions/runs/43185039435), job `experiments`, on `6e237ce`: hosted
runner, 2 logical CPUs (Intel Xeon 6975P-C for E3), about two hours. It was the first run of that job on GitHub.

**A2 (E12, 5 repetitions per arm, `checkpoint_timeout=30s`): gate not met.** It agrees with the quiet-host run.

| Arm | WAL per message against `L1-U`, 256 B | 1 KiB | Size at end, 1 KiB | Claim p99, 1 KiB | Heap UPDATE record, 1 KiB |
|---|---|---|---|---|---|
| `L1-U` (100) | 1,149 B | 2,692 B | 265 MB | 0.91 ms | 881 B |
| `L1-UF70` | -5.4% | -3.2% | 1.21x | 0.98x | 366 B |
| `L1-UF60` | -3.6% | -2.1% | 1.46x | 1.11x | 205 B |
| `L1-UF` (50) | -5.9% | -4.8% | 1.92x | 1.10x | 86 B |

The gate asks 25% less WAL at both sizes with the size at most 1.25x. At 256 B the control's own samples spread 21%
(915 to 1,155 B), so nothing was shown there; at 1 KiB the ranges are apart and the gain is 2% to 5%.

**C1's stall clause (E3, 5 repetitions per arm): the rule in `gates.py` is wrong, so its "worse" says nothing about C1.**
The run predates `OutboxOptions.BatchPublish`, so the batch path was the path measured.

| Parallelism | Duplicates after the stall | Retries charged |
|---|---|---|
| 16 | 32, 32, 32, 32, 16 | 16, 16, 16, 16, 0 |
| 64 | 128, 121, 128, 100, 128 | 64, 57, 64, 36, 64 |

In every run the duplicates are the parallelism plus the retries charged. A stall after the batch had a confirmed
publish charges a retry to each message in flight (documented on `OutboxOptions.PublishParallelism`), and then the count
is twice the parallelism. The rule coded from the plan's clause was "no more duplicates than `PublishParallelism`".

Leads from the shared 4-vCPU VM, two repetitions each at parallelism 16: `main` gave 16 duplicates with 0 charged and
32 with 16 charged; the default path of `7c14bc2` gave 32 with 16 charged twice. So `main` has the doubled case too.
Whether this branch reaches it more often is not shown: E3 of 2026-11-08 had 16 as its median at parallelism 16 and
called the charged retries "usually 0", on another machine.

Decided: the stall is judged against the base commit in the same job. The experiments job now runs E3 on the base
commit, on this build and on this build with `--batch-publish`, five repetitions each, and `gates.py experiments`
compares the highest counts: met when not above the base commit's, unclear when above it but within twice the
parallelism (the base commit's five runs can miss the charged case), worse beyond that. That job has not run on GitHub
yet.

The 1.79x slowdown of the fixed window when publishes complete later (a local lead, above) is not there in run #9
either: ratio 1.01. Its allocation on that path is 1.50x the base's, as in runs #4 and #5, and no check covers it.

## Defects found on the way

- **`PublishWindow` could end the process (B1).** It registered a callback on every suspended publish and also polled
  `IsCompleted` in `Reap`. Once a callback is registered, a pooled `ValueTask` reads as completed a moment before the
  completing thread has invoked the callback; reading the result then recycled the state under that thread, which threw
  `ArgumentOutOfRangeException` on a pool thread. Only publishers without a batch path go through the window. Found by
  the gate benchmark, fixed in `ea2feda` (each place is a reused entry whose own callback marks it done), with
  `OutboxDispatcherWindowTests.PublishesFinishingOnOtherThreads_AreTakenOnlyAfterTheirCallbackRan`. That test is a
  number of tries, not a certainty. The comparison harness died in the broker lane on the commit before the fix and
  has not since, which fits; its exception was not read.
- **`RabbitMqBatchPublishTests.MessageThatClosesTheChannel_...` asserted too much.** It failed twice in four CI runs
  (36 and 38 published, 39 queued): a message sent before the one that closed the channel can be delivered without its
  confirmation being read. The assertion is a range since `6e237ce`.
- **BenchmarkDotNet's two-minute build timeout** ran out once on a slow runner in `benchmarks-dry`. Both workflows pass
  `--buildTimeout 600` since `6f1d1c2`.
- **The gate benchmark wrapped `DispatchAsync` in an async method**, which cost the base commit about 500 B per batch
  (1,542 B against 1,040 B) and the head 72 B (760 B against 688 B). It returns the dispatcher's own `ValueTask` since `2d18047`.

## The allocation gate of the comparison workflow gave false alarms

`compare` failed twice on `6e237ce`, which changed no library code and whose predecessor passed. It flagged
`read/Princz-asynccommit/8192B/batch100` (8,993 to 23,020 B/op, then 8,707 to 16,810) and
`read/Princz/8192B/batch100` (14,884 to 17,328). Those cells allocate between about 5 KB and 40 KB per operation on
both commits, and the gate compares each side's lowest sample, so one low base sample decides it.

It failed a third time on `86a1fad` (a document only), and its own second measurement reproduced it: `read/Princz`
16,046 to 29,380 B/op and `read/Princz-asynccommit` 7,317 to 20,682. Over the two artifacts, each side's four
measurements of three samples:

| Row | Side | Median of 12 samples | Lowest sample per measurement |
| --- | --- | ---: | --- |
| `Princz` | base | 29,274 | 19,076 / 16,046 / 30,237 / 22,112 |
| `Princz` | pull request | 30,216 | 29,380 / 29,442 / 28,673 / 20,287 |
| `Princz-asynccommit` | base | 30,823 | 23,781 / 7,317 / 8,993 / 28,605 |
| `Princz-asynccommit` | pull request | 31,898 | 20,682 / 27,594 / 25,707 / 23,020 |

The base commit fails the gate against itself. The base had 4 of 24 samples below 20 KB and the pull request none;
at this count that can be chance.

An allocation trace names the objects (a lead: one run of `dotnet-trace` with allocation ticks on a shared 4-vCPU VM,
60 samples of the `Princz` row; ticks are sampled about every 100 KB). In the 8 KB half of the trace, 68 of 105
read-side ticks are three Npgsql state machines: `NpgsqlReadBuffer.ColumnStream.ReadAsync` (`ReadLong`),
`NpgsqlReadBuffer.ReadAsync` (`ReadAsyncLong`) and `NpgsqlReadBuffer.ReadWithTimeoutAsync`, all under the payload
read in `NpgsqlOutboxStore.ReadMessagesAsync`. Each is allocated only when a payload read has to wait for the socket,
so the count follows timing. Twenty untraced samples of the cell ranged from 7,753 to 27,826 B/op there. The pull
request changes one constructor argument in that file and not the read loop.

Changed: `compare_results.py` now warns and does not fail when the base commit's two lowest samples of a cell are
further apart than the limit, because then nothing confirms the lowest. A spike above two agreeing low samples leaves
the cell judged. Replayed on both artifacts, the three failures become warnings. The cost: a real rise in such a cell
also only warns, and the second measurement only runs when another cell fails.

## Other measurements

A throwaway BenchmarkDotNet probe on the 4-vCPU cloud VM (default job, `MemoryDiagnoser`; trust the bytes, read the
times as ratios). Not committed.

| What | Now | Alternative |
|---|---|---|
| The three time-limit sources a batch creates (`OutboxDispatcher`, read, publish, save) | 432 to 464 B, 0.25 to 0.35 µs | Reused with `TryReset`: 0 B, 0.15 to 0.23 µs |
| The AMQP type property, `TypeId.ToString` per message (`RabbitMqOutboxPublisher`, two sites) | Type id 9102: 32 B, 9.5 ns. Type id 1: 0 B | Cached per type id: 0 B, 2 ns |

The time-limit sources are about 63% of the 688 B a warm batch still allocates and about 2% of its time. Neither change
was made in these runs.

Both were removed afterwards, on 2026-11-12, at the owner's request (release notes). What that work found:

- The comment in `OutboxDispatcher` had rejected reuse because of a race between `TryReset` and the `CancelAfter` timer.
  The runtime closes that race: `TryReset` (.NET 10.0.0 source) stops the timer and succeeds only when the timer was never
  queued to fire, so a source it reset cannot be canceled by the old limit. A source that fired is replaced. A naive reset
  (stop the timer, then look at the token) does lose the race: `OutboxPhaseDeadlineTests` failed against it at round 1,122
  of 1,500, and passes with `TryReset`.
- What reuse does cost: the next phase or batch gets the same token, so a publisher or store that keeps a token after its
  call returned sees a later limit. The contracts now say not to keep one; the built-in publishers and stores keep none.
- Test-verified on the cloud VM: a warm dispatch of 100 messages with an allocation-free store and publisher allocates
  nothing (432 B before, 464 B with a host token).
- The type string never allocated for type ids 0 to 299: the runtime keeps those strings. The cache saves 32 B per
  message only for larger or negative ids, and the comparison harness sends type id 1.
- Not measured: either change in a lane. `BatchTimeLimitBenchmark` and `AmqpTypeNameBenchmark` in `Princz.Outbox.Benchmark`
  are the committed form of the probe above.

A scan of the thirteen library files the pull request touches for known .NET performance patterns found nothing else:
all fifteen classes sealed, no LINQ or sync-over-async on the dispatch path, per-batch buffers rented and returned.

## Not measured, not verified

The full list, per item, with what each would take: [not-measured-2026-11-12.md](not-measured-2026-11-12.md). About
these runs in particular:

- Nothing ran on a quiet or dedicated machine. Every verdict above is from a shared two-CPU runner.
- `host.sh tune` and `restore`, CPU pinning and the `perf stat` instruction counts were never exercised: no bare metal
  and no performance counters on the hosts used.
- ResultsComparer is not used. It reads BenchmarkDotNet files only; `gates.py` does that comparison for the lanes.
- The Split layout suite was not run locally for the window fix or for the two options. CI ran it (green on `6e237ce`
  and on `7c14bc2`).
- The reworked workflow (the gates job skipped while nothing is pending, the stall comparison against the base commit)
  has not run: GitHub stopped starting jobs for this repository on 2026-11-12 at about 12:34 UTC. Every job of every
  workflow failed within seconds, before a runner was assigned and with no log, the re-run included.

## Open

1. **CI does not start.** The reason is on the run page of the failed jobs; an Actions minutes or spending limit is
   the usual cause of a job that fails before a runner is assigned.
2. **The stall comparison** has to run once on GitHub (label `benchmark-experiments`, about 15 minutes).
3. **B1** is kept. Under nine of ten its gate was met in runs #4 and #9 and missed in #5, #7 and #10 with eight
   rounds of ten.
4. Everything unmeasured: [not-measured-2026-11-12.md](not-measured-2026-11-12.md).
