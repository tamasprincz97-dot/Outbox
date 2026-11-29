# Session Log: 29-11-2026 18:01 - the not-measured items, run on the workstation and decided

The session ran from 27 to 29 November 2026: the guide for the not-measured items, its runs on the Windows
workstation, the analysis, the decisions, and the update of the release notes.

## Quick Reference (for AI scanning)
**Confidence keywords:** Princz.Outbox, unmeasured items, U1 to U16, R1 to R9, D1 to D11, Windows workstation, Ryzen 9
9900X, Docker Desktop, WSL2, Git Bash, WinNAT, excluded port range, 55432, run-ci.sh, compare_results.py, micro.py,
micro-measure.sh, A/A noise floor, launch modes, speed modes, Holm-Bonferroni, dispatcher session, process lane,
ZeroCopyBody, E16, bodyOwner, E17, Dekaf batch flush, Kafka broker timeout, NATS PubAck timeout, stall arm, OVERLOADED,
drain barrier, ReuseAlternatePayloadArray, N24, N23, WhenAny, AMQP 1.0 owned connection, OutboxPhaseDeadline, f7613c2,
6c89de5, df3522e, 8d50e90, InboxProcessor, interop wire formats I01 to I06, ProtoPromise P01 to P06, matplotlib charts
**Projects:** Princz.Outbox. This worktree: `C:\Users\tamas\source\repos\Outbox\.claude\worktrees\vps-benchmark-guide-773a20`,
branch `claude/vps-benchmark-guide-773a20`. Measured tree: `C:\Users\tamas\source\repos\Outbox-wt\review-round3`,
branch `feat/masstransit-wolverine-interop` at `8d50e90`.
**Outcome:** R1 to R9 ran in 10.5 hours with five failures; the results are analysed, charted, decided (D1 to D11) and
written into the release notes and `options.md`; U9, U12, U16, the U4 fix and all throughput on a quiet host remain
not measured; a follow-up plan of eight tasks exists and is not started.

## Where things stand

- **The documents.** Read them in this order:
  1. `docs/performance/unmeasured-items-results-2026-11-27.md`: what each run measures, every number, the reliability
     of each kind of number, the decisions, the failures, what is still open.
  2. `docs/superpowers/plans/2026-11-28-unmeasured-items-follow-up.md`: eight tasks (six harness fixes, one new N24
     stream, the reruns). Written, not reviewed by the owner, not started.
  3. `docs/performance/data/unmeasured-items-2026-11-27/appendix-lanes.md` and `appendix-micro.md`: every cell and arm.
  4. `docs/performance/unmeasured-items-benchmark-guide.md`: the guide itself, with its `compare_results.py` commands
     corrected.
- **The notes.** `docs/performance/release-notes.md` has a new top entry and 28 changed entries; `docs/performance/options.md`
  has 5 changed paragraphs. Each says what the run of 2026-11-27 showed and points at the results document.
- **Branches.** This branch is `8d50e90` plus `caf2efc` (the guide) plus the commit of this session. It is not pushed
  and has no pull request. `feat/masstransit-wolverine-interop` (pushed at `0c125f3`, local at `8d50e90`) does not have
  these documents: merging this branch into it is a next step.
- **No library change, no harness change.** The session changed documents and added data, charts and scripts only.
  No build and no test was run, because nothing that compiles changed.

## Commits this session

| Commit | Content |
|---|---|
| `caf2efc` | docs: the VPS guide for measuring the not-measured items (27 November) |
| the commit that adds this file | docs: the results of the workstation run, the data, charts and scripts, the follow-up plan, the updated release notes, `options.md`, guide and `CLAUDE.md`, and this log |

## Results

The results document has the full tables. This is the short form, so that this log stands on its own.

### What ran

| Run | What | Time | Outcome |
|---|---|---|---|
| R9 | Stall arm smoke check, by hand, before the others | 2 min | complete |
| R5 | `Amqp10MessageBenchmark`, `AmqpTypeNameBenchmark` | 27 min | complete |
| R8 | Inbox lane, 5 samples of 40 | 11 s | complete |
| R6 | E16 body owner, 10 rounds | 1 min 42 s | complete |
| R7 | E17 Kafka clients, two runs | 13 min | **no sample**: the broker did not answer within 20 s |
| R3 | Publishers lane, base `df3522e` / head, twice | 57 min | the first base run crashed (Kafka broker down) |
| R1 | A/A of all lanes | 59 min | run A crashed in publishers (NATS ack timeout) |
| R2 | All lanes, base `6c89de5` / head, twice | 175 min | the first head run crashed in publishers (NATS ack timeout) |
| R4 | Micro rounds (61 classes, 10 rounds) and the dispatcher session | 286 min | complete, 2,530 processes |
| R10 | E5 autovacuum | | not run |

The order differs from the guide: the short runs went first so that results arrived early. R1 therefore ran after
R3 and R8, and its noise floor is applied to runs made earlier in the day.

### The decisions

| # | Decision | Evidence in one line |
|---|---|---|
| D1 | The micro items applied in the library stay (U2) | 9 items ahead in 10 of 10 rounds, 5 with no difference, none behind; one batch through the dispatcher 3,483 ns instead of 6,310 ns (0.556x); process lane 1.52x and 2.19x; producer 641 to 644 B less per unit of work |
| D2 | N23 and N24 stay, `WhenAny` stays removed (U3) | `NoToken` 0.275x and 192 B to 88 B; `WhenAny` 3.92x and 400 B; alternating payload lengths 1,335,296 B to 0 B per 1,024 messages |
| D3 | The AMQP 1.0 owned connection is accepted (U5) | 12 cells against `df3522e`, no difference shown, allocation -1.3% to +3.0% |
| D4 | `ZeroCopyBody` stays off by default; keep or delete waits for E16 on the quiet host (U7) | Its gate is processor time per message with the owner ahead and ranges apart; on the workstation it was not ahead at any size (4,334 against 3,906 µs at 1 MiB). Throughput 1.167x at 1 MiB only |
| D5 | N02 to N25 stay; N09 stays a lead (U10) | 26 of 30 arms ahead in 10 of 10 rounds; N09 0.964x with launch modes; N21 costs 4.4% (120 ns) for a unit of one message |
| D6 | Items not applied stay out | M12 1.257x, M16 1.700x, M13 1.031x behind; M03 gains only on Zen 5 |
| D7 | The interop wire formats cost what a format costs (U11) | 1.17x to 1.45x of the plain path; the MassTransit envelope write 3.02x at 256 B |
| D8 | The AMQP type string and the inbox processor stay (U13, U14) | 32 B to 0 B per message for type id 9102; inbox allocation against `6c89de5` within 280 B |
| D9 | The stall arm's guard and the README's command are wrong (U15) | `--rate 5000 --every 10000` passes the guard and ends OVERLOADED (4,310 of 5,000 msg/s, median age 4.0 s) on a build with a capacity of 12,839 msg/s |
| D10 | The lanes' throughput is not usable on this host (U1) | Same build twice: median cell 2% to 4%, 90th percentile 174% (producer), 66% (complete), 37% (publishers), 29% (read), 4.3% (process) |
| D11 | Not decided: the Dekaf batch flush (U9), the phase deadline (U12), ProtoPromise, several workers | No data, or not covered |

Two decisions changed while the release notes were being updated, and the results document has the corrected form:

- **U4 was first reported as measured. It is not.** The fix is about a message over 16 KiB, and the longest message of
  any `N24_KafkaPayloadReuse` stream is 2,048 B. N24 measures the option, and those numbers stand. The guide's mapping
  of U4 to N24 was wrong.
- **`ZeroCopyBody` was first reported as "decide after a large-payload row".** `options.md` already states a gate
  (processor time per message), and the run does not meet it. The decision now names that gate.

### Findings outside the U-items

- **One slow publish stops all four lanes.** With a 2 s hang, the first message of any other batch is confirmed
  2,008.6 ms after the wake (2,008.0 to 2,010.7 ms over five reps). A drain dispatches one batch alone before it
  starts further lanes, and the worker reads the notifier again only when the drain has ended. This is documented in
  `options.md` and pinned by `ARowCommittedWhileOneLaneHangs_IsNotClaimedUntilTheHangEnds`. It is the number behind
  the open item E2 (several workers) of the plan of 2026-11-22.
- **The AMQP 1.0 publisher allocates about 3.8 KB plus the payload per message**, the AMQP 0.9.1 publisher 1.1 to
  1.4 KB whatever the payload. The counter is process-wide and includes the consumer, so which side copies is not
  known. `options.md` had this as a lead; it is now measured.
- **Dekaf's throughput at batch 100 with 8,192 B or more was half of Confluent's in one of two head runs** (3,342
  against 6,857 msg/s at 8,192 B). A lead about variance as much as speed.
- **`micro.py` calls P01 faster** although its A/A arm moves from 0.57x to 1.44x in the same cases. Task 6 of the
  follow-up plan fixes the rule.
- **The "nine of ten rounds and 5%" rule is an effect-size rule.** Ten rounds give p = 0.002 at best; across 146 arms
  Holm-Bonferroni at 0.01 needs 0.00007, so no arm passes a family-wide test. Arms near 0.93x are leads.
- **Between-process noise dominates on the workstation.** One process measures with a median CV of 0.36%; two
  processes of the same code land 15% to 78% apart. `micro.py` flags 46 arms for it.

### The failures

| # | Where | Cause | Library defect |
|---|---|---|---|
| a | R1 run A, `NATS.JetStream-confirmed-raw-p4` 51,200 B x 100, in warm-up | A PubAck slower than the 5 s request timeout; the harness sets no `AckTimeout` and treats an unconfirmed message as fatal | no |
| b | R2 first head run, same row, 51,200 B x 1 | the same | no |
| c | R3 first base run, `Confluent.Kafka-confirmed-raw-fsync-batch-p16` | The broker stalled or restarted; `KafkaEndpoint.DisposeAsync` threw while deleting the topic and hid the real error | no |
| d | R7, both runs | The broker did not answer within 20 s. Probable cause, not verified: E17 keeps every topic until its end (an estimated 28 GB) on a broker with a 512 MB heap and no volume | not shown |
| e | The R1 and R2 reports | The guide passed `compare_results.py` three positional arguments; it takes `--baseline <dir> <current> <output>` | no |

`run-ci.sh` stops at the first failing lane, so a and b each cost the endtoend and inbox lanes of their run, and R1
has no A/A pair for those lanes.

### What is still not measured

U9 (Dekaf batch flush), U12 (phase deadline; base `f7613c2~1`), U16 (E5), the U4 fix, every throughput on a quiet
host, U6 before its change, `ZeroCopyBody` above 51,200 B in the library, N09 with alternating serializer instances,
and the four items with no harness (`ChargeUnavailableAfter`, the 1 MiB slab fix, the Wolverine publisher's closure,
R-4 nested saves with EF's `retry_count`).

## How the analysis was done

- Two analysis subagents computed the statistics in parallel, one for the comparison lanes (R1, R2, R3, R8) and one
  for the micro rounds and the experiments (R4, R5, R6, R7, R9). They labelled results mechanically and made no
  decision. The decisions were taken in the main session.
- **Checked against the raw data:** the micro numbers (the subagent's recomputation from the full JSON agrees with
  `micro.py` in all 146 arms), and the R5, R6, R8 and R9 figures against the console log.
- **Not recomputed independently:** the 418 lane cells. Their cross-check is `compare_results.py`'s two reports,
  which agree with the subagent's medians.
- **Not verified:** the Kafka and NATS broker logs. Docker Desktop was stopped when the analysis ran, so failures a
  to d are explained from the harness code, the outcome classes and the timing, not from a broker log.
- **Not explained:** the second head run of R2 took 110 minutes; its endtoend lane took 87.2 minutes against 12.2
  for the same build an hour earlier, with about the same timed work (81 s against 95 s). The session was unlocked
  at 17:11 in the middle of it.
- The charts were drawn with matplotlib from the CSV files. The colours are a palette checked for colour-vision
  deficiency. `charts/make_micro_charts.py` and `charts/make_lane_charts.py` redraw them (`pip install matplotlib
  pandas` first; the virtual environment used in the session was temporary).
- `analysis/fill_summary_tables.py` filled the generated tables of the results document. It replaces markers that
  are gone now, so it is a record, not a tool to run again. The other scripts in `analysis/` write to the data folder
  beside them and read the raw results from `C:\Users\tamas\results` and `Outbox-wt\review-round3\results`.

## Next steps

1. **Review the follow-up plan** (`docs/superpowers/plans/2026-11-28-unmeasured-items-follow-up.md`) and say how to
   execute it. Its tasks:
   1. `run-ci.sh` finishes the other lanes after one fails, and `compare_results.py` names a lane without
      `environment.json`.
   2. `KafkaEndpoint.DisposeAsync` no longer hides the measurement's error.
   3. The stall arm's guard compares `--rate` x stall seconds / `--every` with 0.5; the README's command becomes
      `--rate 2500 --every 10000`.
   4. E17 bounds its topics (`retention.bytes`, `segment.bytes`) and deletes a size's topics when that size ends.
   5. The publishers lane reads its payload sizes from `OUTBOX_COMPARISON_PAYLOADS`, for a 256 KiB and 1 MiB
      zero-copy row; the stale "50 warm-up operations" text is corrected.
   6. `micro.py` does not judge an arm whose A/A arm moves more than it does.
   7. N24 gets a stream with a 32 KiB message (`512, 32768, 1024, 512`), which measures the U4 fix.
   8. The reruns on the quiet Linux host: R1, R7, U12 against `f7613c2~1`, E16 (the gate of `ZeroCopyBody`), N24
      with the new stream, the zero-copy row at size, the stall arm at `--rate 2500`.
2. **Merge this branch into `feat/masstransit-wolverine-interop`**, or cherry-pick its two commits. Nothing is pushed.
3. **Owner decisions this session left open:**
   - Whether `ZeroCopyBody` and `IOutboxContentLease` go if E16 on the quiet host does not show the owner arm ahead in
     processor time. The gate says yes; the decision is the owner's.
   - Whether the 2 s that one hanging publish costs every lane changes the priority of E2 (several workers).
   - What "not measured for acceptance" means for `Princz.Outbox.Transport.Kafka` and `.Nats`. Those two entries are
     unchanged because the criterion is not written down anywhere.
   - Whether N09 stays without a probe for a thread that alternates between serializer instances.
4. **Clean up on the workstation** (nothing here is needed again once the raw results are no longer wanted):
   - `git worktree remove ../outbox-base-micro` and `../outbox-base-item5` (in `Outbox-wt`), and
     `C:\Users\tamas\outbox-micro-base` (made by `ci/micro-measure.sh`).
   - `C:\Users\tamas\runs.sh`, `C:\Users\tamas\results` (6.3 MB; a copy without the console log is
     `raw-results.tgz`), and `Outbox-wt\review-round3\results` (69 MB: the micro rounds' full JSON and logs, which are
     not in the repository).
   - `docker compose -f benchmarks/compose.yml down -v` for the `outbox-comparisons-*` containers.
5. **Noticed and left alone:** `docs/performance/options.md` links to `../README.md`, which resolves to
   `docs/README.md` and does not exist. `Outbox-wt/review-round3` had uncommitted edits to `README.md` and
   `docs/2026-11-26-feature-gaps-and-interop.md` when it was measured (documents, no code).

## Lessons and workarounds

- **Windows reserves TCP 55334 to 55433 for WinNAT on this machine**, and the benchmark PostgreSQL maps to 55432.
  Docker starts `outbox-comparisons-pg` without the port and reports nothing; every harness then fails with
  `Failed to connect to 127.0.0.1:55432`. Check with `netsh interface ipv4 show excludedportrange protocol=tcp`.
  Fix in an administrator shell: `net stop winnat`, `docker compose -f benchmarks/compose.yml up -d --force-recreate pg`,
  `net start winnat`. It can come back after a reboot.
- **The bash harness scripts run in Git Bash** (`& "C:\Program Files\Git\bin\bash.exe" --login`), with `python` in
  place of `python3`. `benchmarks/Outbox.Gates/host.sh` is Linux only (`vmstat: command not found`), so the host
  class was not checked and `shared` was assumed.
- **Run BenchmarkDotNet from `Outbox-wt\review-round3`, not from the main checkout.** The main checkout has nested
  worktrees under `.claude\worktrees`, which give BenchmarkDotNet two projects with one name.
- **The whole run was one script**, `~/runs.sh`, started with `bash ~/runs.sh 2>&1 | tee ~/results/all.log`. A failed
  command does not stop the next one, which is what kept R3, R1, R2 and R4 alive after R7 failed. The console log has
  no timestamp per line, so failure times had to be rebuilt from file times and librdkafka's epoch stamps: a
  `date` line before each lane would have saved that work.
- **`git worktree add ../outbox-base-micro` from `Outbox-wt/review-round3` creates the worktree in `Outbox-wt`**, not
  beside the main repository. A check in the wrong folder reported the base worktrees missing when they existed.
- **A mapping from an item to a benchmark needs a look at the benchmark's inputs.** U4 was mapped to N24 by name; N24
  has no input that reaches the fix.
- **Read the option's stated gate before deciding from a result.** `options.md` had the gate for `ZeroCopyBody`; the
  first decision ignored it.
- **`compare_results.py` skips a lane that has no `environment.json` and says nothing.** A crashed lane therefore
  vanishes from the report instead of failing it.
- **A long inline script in the shell tool breaks on quotes.** Write the script to a file and run the file.

## Quick Resume Context

The not-measured items of the release notes were run on the Windows workstation on 2026-11-27, which makes allocation
a result and time a lead. Decisions D1 to D11 are in `docs/performance/unmeasured-items-results-2026-11-27.md`, and the
release notes and `options.md` carry them. To continue: have the owner review
`docs/superpowers/plans/2026-11-28-unmeasured-items-follow-up.md`, implement its tasks 1 to 7 (harness only), then the
owner runs task 8 on the quiet Linux host; E16 there decides `ZeroCopyBody`, and R1 there decides whether any lane
throughput can be read at all. This branch (`claude/vps-benchmark-guide-773a20`) is not pushed and not merged into
`feat/masstransit-wolverine-interop`.
