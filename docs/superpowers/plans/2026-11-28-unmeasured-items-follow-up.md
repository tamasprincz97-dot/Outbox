# Unmeasured Items Follow-up Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Make the harnesses survive the failures of the 2026-11-27 run, add the two missing measurements, and hand the owner the commands for the reruns that still decide something.

**Architecture:** Harness changes only (`benchmarks/`), no library change. Each task fixes one defect the run showed and proves it with a build and a smoke run of under a minute. The measuring runs at the end are the owner's: they need the quiet Linux host.

**Tech Stack:** bash, C# (.NET 10), Confluent.Kafka admin client, Python 3 (`compare_results.py` and its tests).

**Spec:** `docs/performance/unmeasured-items-results-2026-11-27.md` (sections 3, 5 and 6).

## Global Constraints

- No change under `Princz.Outbox*` (the library). A task that seems to need one stops and reports.
- Docker: only containers named `outbox-comparisons-*` (from `benchmarks/compose.yml`).
- A smoke run stays under one minute and points at the disposable database. Longer runs are the owner's (Task 8).
- Every harness change is recorded under "Harnesses" in `docs/performance/release-notes.md` as "not measured".
- A new comparison row needs four things: the row in its lane file, the lane's `Limitations` text, the row list in `benchmarks/Outbox.Comparisons/README.md`, and a passing `python benchmarks/Outbox.Comparisons/test_compare_results.py`.
- Commit when the owner asks; no AI attribution lines.

## Review Focus

- A lane fails in `run-ci.sh` and a later lane also fails: the script must still exit non-zero and name both lanes (Task 1).
- A lane fails before it writes `environment.json`: `compare_results.py` skips that lane silently today; the report must say the lane is missing (Task 1).
- `--stall every` with `--every 0` (no stalls): the new guard must not divide by zero and must accept any rate (Task 3).
- E17 is interrupted with Ctrl+C in the middle of a size: its topics must still be bounded on the broker (Task 4, retention, not only deletion).
- A 1 MiB payload row on RabbitMQ with the broker's default `max_message_size` (16 MiB in 4.x): the row must run without a broker setting; a payload above the limit must fail the cell, not hang it (Task 5).

---

### Task 1: `run-ci.sh` finishes the other lanes after one fails

One slow NATS acknowledgement in the publishers lane cost the endtoend and inbox lanes twice (failures a and b), and with them the A/A pair of those lanes.

**Files:**
- Modify: `benchmarks/Outbox.Comparisons/run-ci.sh:24-29`
- Modify: `benchmarks/Outbox.Comparisons/compare_results.py` (where a lane without `environment.json` is skipped)
- Test: `benchmarks/Outbox.Comparisons/test_compare_results.py`

**Interfaces:**
- Produces: `run-ci.sh` writes `$results/failed-lanes.txt` (one lane name per line, absent when all passed) and exits 1 when it is non-empty.

- [ ] **Step 1: Write the failing test**

In `test_compare_results.py`, a test `test_report_names_a_lane_without_environment`: build a current folder whose `publishers/` holds `samples.json` and no `environment.json`, run the report, assert the output contains the line `publishers: lane incomplete (no environment.json), not compared`.

- [ ] **Step 2: Run it**

Run: `python benchmarks/Outbox.Comparisons/test_compare_results.py`
Expected: FAIL in `test_report_names_a_lane_without_environment`.

- [ ] **Step 3: Make `compare_results.py` print that line** for each lane folder that has `samples.json` and no `environment.json`, in the report's warnings section. The lane stays out of the comparison, as today.

- [ ] **Step 4: Run the tests**

Run: `python benchmarks/Outbox.Comparisons/test_compare_results.py`
Expected: all pass.

- [ ] **Step 5: Change `run-ci.sh`**

Replace the six `dotnet "$comparison" ...` lines by calls through one function `lane <name> <arguments...>` that runs the command, and on a non-zero exit appends `<name>` to `$results/failed-lanes.txt` and prints `lane <name> failed, continuing` to stderr. Lane names: `producer`, `storage`, `process`, `publishers`, `endtoend`, `inbox`. After the last lane: `[ ! -s "$results/failed-lanes.txt" ]` as the script's last command, so the exit code is 1 when any lane failed. Keep `set -euo pipefail` for everything before the lanes.

- [ ] **Step 6: Verify**

Run: `bash -n benchmarks/Outbox.Comparisons/run-ci.sh` (expected: no output), then with the containers stopped `COMPARISON_SAMPLES=1 bash benchmarks/Outbox.Comparisons/run-ci.sh "$TMP/ci-smoke"; echo $?`
Expected: six "failed, continuing" lines at most (the process lane needs no service and may pass), exit code 1, and `failed-lanes.txt` listing the lanes that need a service.

### Task 2: `KafkaEndpoint.DisposeAsync` does not hide the measurement's error

Failure c: the topic deletion threw `KafkaException` ("Failed while waiting for controller") out of an `await using`, and the real error of the cell was lost.

**Files:**
- Modify: `benchmarks/Outbox.Comparisons/TransportEndpoints.cs:91-93` (`KafkaEndpoint.DisposeAsync`)

- [ ] **Step 1: Widen the catch**

The `try { await admin.DeleteTopicsAsync([_topic]); }` block also catches `KafkaException` and writes `topic {_topic} not deleted: {message}` to stderr. `DeleteTopicsException` stays silent, as today.

- [ ] **Step 2: Build**

Run: `dotnet build benchmarks/Outbox.Comparisons -c Release -p:RunAnalyzers=false -v q`
Expected: 0 errors.

### Task 3: the stall arm's guard and the README's command

The guard admits `--rate 5000 --every 10000` (it computes 1.0 "busy lanes" of 4), and the run ends OVERLOADED, because a stall stops the whole worker's claims, not one lane (results, D9).

**Files:**
- Modify: `benchmarks/Outbox.Gates/StallArm.cs:171-178`
- Modify: `benchmarks/Outbox.Gates/README.md` (the stall section: the command at line 151 and the `--stall every` bullet)

- [ ] **Step 1: Change the guard**

`var stalledShare = every > 0 ? rate * stallSeconds / every : 0;` and refuse when `stalledShare > 0.5`. Message: `invalid settings: --rate {rate} with a {stallSeconds} s stall every {every} publishes keeps the worker stalled {stalledShare:P0} of the time; keep it at or below 50% (raise --every or lower --rate)`. Replace the comment above it: a stall stops new claims until the drain ends, so it costs the whole worker, not one lane.

- [ ] **Step 2: README**

The example command becomes `dotnet $dll stall --stall every --rate 2500 --every 10000 --out artifacts/stall/every.json`. In the `--stall every` bullet, replace "the run refuses settings that keep more than half of the lanes stalled, `--rate` x stall seconds / `--every` > `ConcurrentBatches` / 2" by "the run refuses settings that keep the worker stalled more than half of the time, `--rate` x stall seconds / `--every` > 0.5".

- [ ] **Step 3: Verify (smoke, about 40 s each, needs the benchmark database)**

Run: `dotnet build benchmarks/Outbox.Gates -c Release -v q`, then `dotnet <dll> stall --stall every --rate 5000 --every 10000 --out "$TMP/a.json"; echo $?`
Expected: `invalid settings: ... 100% of the time ...`, exit code 2, within a second.
Run: `dotnet <dll> stall --stall every --rate 2500 --every 10000 --out "$TMP/b.json"; echo $?`
Expected: a percentile table without `OVERLOADED`, exit code 0. If it is still overloaded on the workstation, report the numbers; do not lower the rate further without the owner.

### Task 4: E17 keeps its topics bounded

R7 gave no sample: the broker stopped answering within 20 s after E17 had written an estimated 28 GB into topics it deletes only at the end (results, section 4.7; the cause is inferred).

**Files:**
- Modify: `benchmarks/Experiments/e17-kafka-clients/Program.cs:387-393` (`AdminAsync`, topic creation) and the loop over sizes at line 109
- Modify: the header comment of `benchmarks/Experiments/e17-kafka-clients/Program.cs` (the experiment has no README)

- [ ] **Step 1: Bound each topic**

Both `TopicSpecification`s get `["retention.bytes"] = "1073741824"` and `["segment.bytes"] = "268435456"` in `Configs` (the slow topic keeps its `flush.messages`). A consumer of E17 reads from the end while publishing, so 1 GiB of retention loses nothing it measures; say so in a comment.

- [ ] **Step 2: Delete a size's topics when that size ends**

At the end of the `foreach (var size in sizes)` body, in a `finally`, delete that size's topics (the names `Topic(client)` and `Topic(client, slow: true)` builds for it), with the same admin call the `delete` verb uses. The delete at the end of the run stays for an interrupted size.

- [ ] **Step 3: Verify (smoke)**

Run: `dotnet run -c Release --project benchmarks/Experiments/e17-kafka-clients -- --sizes 512 --paths batch --lanes 1 --rounds 1`
Expected: a result table with a Confluent and a Dekaf line, exit code 0, under a minute.
Run: `docker exec outbox-comparisons-kafka /opt/kafka/bin/kafka-topics.sh --bootstrap-server localhost:39092 --list | grep -c outbox-e17`
Expected: `0`.

### Task 5: a large-payload zero-copy row

`ZeroCopyBody` shows a gain only at 1 MiB, at client level (E16: 1.167x), and no lane sends more than 51,200 B. This row decides whether the option stays (results, D4), and is the first measurement of the 1 MiB slab fix.

**Files:**
- Modify: `benchmarks/Outbox.Comparisons/PublisherComparison.cs:167` (the payload list `new[] { 512, 8192, 51200 }`) and `:119-122` (the boundary and `limitations` texts)
- Modify: `benchmarks/Outbox.Comparisons/README.md` (row list)
- Modify: `benchmarks/Outbox.Comparisons/compare_results.py` only if it lists payload sizes
- Test: `benchmarks/Outbox.Comparisons/test_compare_results.py`

**Interfaces:**
- Produces: environment variable `OUTBOX_COMPARISON_PAYLOADS` (comma-separated byte counts, default `512,8192,51200`), read by the publishers lane only.

- [ ] **Step 1: Read the payload sizes from `OUTBOX_COMPARISON_PAYLOADS`** in the publishers lane, default unchanged, each value between 1 and 4,194,304. Record the list in `environment.json`. No new row names: the existing `RabbitMQ.Client-confirmed-raw-p16`, `-zerocopy-p16`, `-batch-p16` and `-zerocopy-batch-p16` rows are the control and the candidate.

- [ ] **Step 2: Fix the stale text** in the same file (line 119): the boundary says "50 warm-up operations per cell"; head warms up by time (at least 2 s, at most 10 s).

- [ ] **Step 3: `Limitations` and README**: one sentence each: payloads above 51,200 B are opt-in through `OUTBOX_COMPARISON_PAYLOADS`, are meant for the RabbitMQ rows, and are not part of the CI allocation gate.

- [ ] **Step 4: Verify**

Run: `python benchmarks/Outbox.Comparisons/test_compare_results.py` (expected: all pass) and `dotnet build benchmarks/Outbox.Comparisons -c Release -p:RunAnalyzers=false -v q` (expected: 0 errors).
Smoke: `OUTBOX_COMPARISON_PUBLISHERS='RabbitMQ.Client-confirmed-raw-p16,RabbitMQ.Client-confirmed-raw-zerocopy-p16' OUTBOX_COMPARISON_PAYLOADS=1048576 dotnet run --project benchmarks/Outbox.Comparisons -c Release -p:RunAnalyzers=false -- --publishers --samples 1 --iterations 3 --output "$TMP/zc"`
Expected: four lines (two rows, batch 1 and 100) at `1048576B`, exit code 0.

### Task 6: `micro.py` does not call an item faster than its own A/A arm allows

P01 is printed as "faster" although its `ControlAgain` arm moves from 0.57x to 1.44x in the same cases (results, D11).

**Files:**
- Modify: `benchmarks/Outbox.Micro/micro.py` (the item verdict)
- Test: the test file beside it (`benchmarks/Outbox.Micro/test_micro.py`; if the tests have another name, use the existing file)

- [ ] **Step 1: Write the failing test**

`test_an_item_whose_control_again_moves_more_than_its_arm_is_not_judged`: a case with `Control`, `ControlAgain` and one candidate over ten rounds, where the candidate's per-round ratios have median 0.91 and `ControlAgain`'s ratios span 0.57 to 1.44. Assert the arm's verdict is `not judged: the A/A arm moves more than the candidate` and the item verdict is not `faster`.

- [ ] **Step 2: Run it**

Run: `python benchmarks/Outbox.Micro/test_micro.py`
Expected: FAIL in the new test.

- [ ] **Step 3: Implement the rule** for cases that have a `ControlAgain` arm: when the A/A arm's largest `|ratio - 1|` over the rounds is at least the candidate's `|median ratio - 1|`, the arm is "not judged" with the wording above and does not count toward the item verdict. Cases without an A/A arm are judged as today.

- [ ] **Step 4: Run the tests, then the report on the kept data**

Run: `python benchmarks/Outbox.Micro/test_micro.py`
Expected: all pass.
The full JSON of the 2026-11-27 run is not in the repository; where `Outbox-wt/review-round3/results/micro` still exists, run `python benchmarks/Outbox.Micro/micro.py report <that folder> "$TMP/report.md" --host-class shared` and check that P01 is no longer "faster" and that no M or N item changed its verdict.

### Task 7: N24 gets a stream with a message over 16 KiB

The Kafka alternate-array fix (a small alternate survives a message over 16 KiB) has a test and no measurement: the longest message of any `N24_KafkaPayloadReuse` stream is 2,048 B (results, D2).

**Files:**
- Modify: `Princz.Outbox.Benchmark/Benchmarks/Micro/AllocationPassBenchmarks.cs:130` (the `[Params]` of `Stream`) and `:140-145` (the lengths per stream)
- Modify: `benchmarks/Outbox.Micro/micro.py` only if its `ITEMS` entry for N24 lists the streams

- [ ] **Step 1: Add the stream `LargeBetween`**

Lengths repeat `512, 32768, 1024, 512` over `Rows` (the sequence of the release note). Add it to the `[Params]` list and to the summary comment of the class: with the fix, `Alternate` keeps its 512 B array across the 32 KiB message.

- [ ] **Step 2: Verify**

Run: `dotnet run -c Release --project Princz.Outbox.Benchmark -- --filter '*N24_KafkaPayloadReuse*' --job Dry --memory`
Expected: 21 cases (7 streams x 3 arms), none failing, and for `LargeBetween` the `Alternate` row allocates fewer bytes than `Control`. If it does not, stop and report: the fix or the stream is wrong.

### Task 8: the reruns (the owner's, on the quiet Linux host)

No code. After Tasks 1 to 5 and 7, in this order, each in `tmux`, results under `~/results/`:

- [ ] **R1 again** (U1): the guide's R1 commands. It is the noise floor for everything below.
- [ ] **R7** (U9): the guide's two E17 commands, after `docker compose -f benchmarks/compose.yml down -v && docker compose -f benchmarks/compose.yml up -d`.
- [ ] **U12**: `git worktree add ../outbox-base-deadline f7613c2~1`, then the process lane in base and head, twice each, interleaved: `dotnet run --project benchmarks/Outbox.Comparisons -c Release -p:RunAnalyzers=false -- --process --samples 5 --iterations 40 --output ~/results/u12-<side>-<n>`. If `f7613c2~1` does not build the harness, report it and stop.
- [ ] **E16** (U7, the gate of `ZeroCopyBody`): the guide's R6 command with `--rounds 10`. The gate is processor time per message with the owner ahead and ranges apart at a payload size that matters; on the workstation it was not ahead at any size. This run decides whether the option and `IOutboxContentLease` stay.
- [ ] **N24 `LargeBetween`** (U4's fix): `MICRO_FILTER='Princz.Outbox.Benchmark.Micro.N24*' MICRO_BASE_COMMIT=6c89de58addd0efd2371798043db7cecc3b31193 OUTBOX_MICRO_ROUNDS=10 bash ci/micro-measure.sh`.
- [ ] **Zero-copy at size** (U7): the smoke command of Task 5 with `OUTBOX_COMPARISON_PAYLOADS=262144,1048576`, `--samples 5 --iterations 20`, the four RabbitMQ rows, twice.
- [ ] **R2 and R3 again** only if R1's floor on that host is below 10% in the lane in question; otherwise their throughput stays a lead there too.
- [ ] **The stall arm** with `--rate 2500 --every 10000`, base against head, five runs each, as `benchmarks/Outbox.Gates/README.md` describes.

Report format: section 5 of `docs/performance/unmeasured-items-benchmark-guide.md`.
