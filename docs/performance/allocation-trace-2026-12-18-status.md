# Allocation trace of the hot paths, 2026-12-18: status and handover

> **Superseded in part on 2026-12-19.** A review corrected several figures below, among them the JetStream client cost (withdrawn)
> and the AMQP 1.0 symbol cost (80 B). Use `allocation-trace-2026-12-18.md` for current figures and
> `allocation-trace-2026-12-18-review.md` for the reasons. The RabbitMQ and AMQP 1.0 rows of section 5.1, and the conclusions
> that use them, come from the two runs that ended with exit code 134. They are diagnostic only.

**The trace is finished.** The report is `docs/performance/allocation-trace-2026-12-18.md`. All sixteen areas were traced
and reviewed, the missing end-to-end arms (rabbit-ef, rabbit-copy, rabbit-msgpack, rabbit-b512 and an AMQP 1.0 rerun) ran,
the JetStream and Dekaf traces were analysed, the exit code 134 was explained, the static inventory was reconciled with the
measurements (`data/alloc-trace-2026-12-18/inventory.json` and `reconcile.md`), and both measurement reports were reviewed
and corrected in the report. Several figures below were corrected there: the EF inbox commit is about 10.2 KB per consumed
message (not 7,248 B on the write path), the RabbitMQ library figure is a 1.0 to 1.5 KB range with a timing-dependent part,
the JetStream client cost is about 1.7 to 2.4 KB per publish, the AMQP 1.0 client cost is mostly a payload-sized buffer, and
the traced dispatcher costs 856 B per batch plus about 208 B per traced row. What remains open is listed in section 7 of the
report. The new files are not committed yet. The rest of this document is kept as the history of the work.

This document records everything the allocation trace of 2026-12-18 produced, what is missing, and how to finish it. It is
written so that a reviewer or a later session can continue without the conversation that produced it.

## 1. The request

The owner asked to trace all allocations in all often executed hot paths, to use every relevant performance skill, to run
the work in parallel, and to have the important steps reviewed by a separate reviewer on another model that receives only
the context it needs. Mid-run the owner added: start from the latest `main`, and read the session "Session review and next
steps" for context. At the end the owner asked to commit the work for review and to write this summary.

## 2. Where the work is

| Item | Value |
|---|---|
| Worktree | `C:/Users/tamas/source/repos/Outbox-wt/alloc-trace` |
| Branch | `perf/alloc-trace-2026-12-18`, created from `origin/main` at `22891ae` (fetched on 2026-12-18, the newest `main`) |
| Library code changed | None. Only files under `docs/performance/` were added. |
| This document | `docs/performance/allocation-trace-2026-12-18-status.md` |
| Data folder | `docs/performance/data/alloc-trace-2026-12-18/` |
| Pushed | No. Push only when the owner asks. |

Context taken from the session "Session review and next steps" (`session_017NGgKCAxKNZPJknjVZHEsF`): an earlier note put the
AMQP 1.0 transport at about 31,900 B allocated per message end to end; draft PRs #45 (about 96 B per notifier wake) and
#46 (about 104 B per AMQP 1.0 send) were judged too small to merge; `IndexOfAnyExceptInRange` allocates 96 B per call until
the JIT optimizes it, so allocation measurements must warm up first (fixed for the tests in #55).

## 3. How the trace was run

One workflow (run `wf_a1f801c0-d8f`) ran three kinds of work at the same time:

1. **Static trace.** Thirteen agents, one per hot path, each loaded the relevant performance skills (async internals,
   memory management, the .NET 10 performance notes, the .NET performance anti-pattern scan, and the database, serializer,
   concurrency, telemetry or broker skill for its area) and listed every heap allocation on its path with file, line,
   type, estimated size, frequency, condition, owner, the test that pins it, and a fix idea. The areas: write through EF
   Core, write through the Npgsql writers, serializers, worker loop and wake, per-batch dispatcher with telemetry, Npgsql
   store, interop wire formats, RabbitMQ 0.9.1, AMQP 1.0, Kafka (Confluent and Dekaf), NATS with MassTransit and Wolverine,
   inbox, periodic services.
2. **Independent review.** A reviewer on Fable 5.2 received only one area's file list, call chain and findings, checked
   every finding at its line, and looked for missed allocations. A second Fable 5.2 reviewer checked the area split for
   often-run code that no area covered; it found three gaps, and each gap got its own tracer.
3. **Measurements in WSL (Linux).** One agent ran the end-to-end harness against real brokers with `dotnet-trace`
   (`gc-verbose`, AllocationTick with call stacks) and runtime allocation counters; another ran the allocation tests,
   BenchmarkDotNet memory benchmarks and a small probe for exact bytes per operation.

Planned after those: reconcile the static list with the measurements, write the report, a final Fable 5.2 review of the
report, and a fix pass.

**The run stopped part-way because the account's usage limit was reached** (it resets at 14:30 Budapest time). 19 of 35
agents finished. The measurement agents had already produced most of their data before they stopped; that data was
collected by hand into this branch.

| Step | Finished | Not finished |
|---|---|---|
| Static trace | write-efcore, write-npgsql, serializers, dispatch-loop, dispatch-batch, interop-wire, transport-rabbitmq, transport-amqp10, transport-kafka, transport-other, inbox, periodic, gap-1 (backlog sampling) | store-npgsql, gap-2 (partition maintenance and inbox purge in cleanup), gap-3 (observable gauge callbacks) |
| Fable 5.2 area review | interop-wire, periodic, serializers, transport-other, transport-rabbitmq | write-efcore, write-npgsql, dispatch-loop, dispatch-batch, transport-amqp10, transport-kafka, inbox, gap-1 |
| Fable 5.2 scope review | done (3 gaps) | |
| Measurements | most arms ran (section 5) | the agents' own reports; rabbit-ef, rabbit-copy and rabbit-msgpack arms; analysis of the JetStream and Dekaf traces |
| Reconcile, report, final review, fixes | | all |

## 4. Static trace results

All findings are in `data/alloc-trace-2026-12-18/static/`:

- `trace_<area>.json`: the tracer's call chain, findings, per-path totals, sites checked as allocation-free, and what it
  could not cover.
- `fable-verify_<area>.json`: the reviewer's verdict per finding, missed allocations and gaps in the chain.
- `fable-scope.json`: the scope review and its three gaps.
- `INDEX.md`: every finding in one table per area with the reviewer's verdict applied, and at the end a table of the 85
  library-owned per-message and per-row findings that were not refuted.

Counts: 366 findings from tracers and 22 more added by reviewers. In the five reviewed areas the reviewer refuted none,
corrected 12 (frequency, size or line), left 10 uncertain and confirmed the rest. The other areas are unreviewed and should
be treated as estimates.

What the static trace shows, before reconciliation:

- **Dispatch core.** In steady state the dispatcher, the worker loop and the pooled async machinery allocate nothing per
  message when tracing is off. Remaining sites are a pooled box on a cache miss (DB-03), traceparent parsing when a row
  carries one (DB-06, 144 B), strict-lease owners (DB-22, 24 B) and a first suspension that finds its shared pool empty
  (DL-19).
- **Per-message strings on every transport.** Each transport formats the message id and correlation id as 36-character
  strings (96 B each) and the stored traceparent as a 55-character string (136 B), because the client APIs take strings
  (IW-04 to IW-20, TO-01 to TO-03, AM-04, AM-05, AM-11). These are required by the client APIs as used today.
- **AMQP 1.0 message building.** The library builds an AMQP.Net Lite object graph per message: Properties, Message, Data,
  ApplicationProperties map and annotations, about 700 to 1,000 B per message (AM-03 to AM-14, IW-03 to IW-10).
- **Payload copies.** Wolverine needs a `byte[]`, so the payload is copied per send (TO-30, IW-R01). Kafka (Confluent)
  copies the payload whenever its length differs from the previous one on that thread (KF-01). MassTransit deserializes
  each stored payload back into an object before publishing it again (TO-21, IW-R02).
- **Serializers.** The array overloads allocate the row (about the row length plus 24 to 32 B); the buffer-writer overloads
  allocate nothing for flat events (SE-04, SE-05, SE-13); nested System.Text.Json events allocate more (section 5).
- **Inbox.** With a lock-wait timeout, each claim builds an unpooled command to read and restore `lock_timeout` (IN-26,
  IN-27, about 1 KB per claim). MassTransit consumers and the inbox filter allocate their async state machines and a
  `StrongBox<bool>` per delivery (IN-09 to IN-11).
- **Periodic and idle.** The backlog sampling on each poll tick (gap-1, every 5 s) creates a linked token source, a command
  and a reader. Cleanup, retry and health checks allocate per run, not per message (see `trace_periodic.json`).

## 5. Measurement results

### 5.1 End to end (WSL2, Ubuntu 24.04, .NET 10, real PostgreSQL and brokers)

Settings for every arm: `--offered-rate 2000 --messages 200000 --warmup 2000 --consumers 8`, default batch size 100 (every
batch was full), default writer and inbox. The harness reports whole-process allocated bytes; this includes the producer
load, the test consumers and the payload validation, not only the library.

| Arm | Harness: whole-process bytes per message | First-handler messages per second | Notes |
|---|---|---|---|
| RabbitMQ 0.9.1 (untraced pilot) | 21,042 | 1,383 | complete |
| RabbitMQ 0.9.1 (traced) | not reported | | harness exited with code 134 after the trace window |
| AMQP 1.0 (traced) | not reported | | harness exited with code 134 after the trace window |
| Kafka, Confluent (traced) | 18,487 | 1,558 | complete |
| Kafka, Dekaf (traced) | 18,017 | 1,739 | complete; trace not analyzed yet |
| NATS JetStream (traced) | 34,858 | 1,064 | complete; trace not analyzed yet |
| RabbitMQ with EF Core inbox | | | not finished |

Attribution from the 60-second AllocationTick traces, scaled to the exact allocated bytes from the runtime counter
(`e2e/<arm>.analysis.md`; sampling is about one event per 100 KB, so small items are approximate):

| Arm | Whole process per produced message | Harness payload decode (Validate) | Library code | Third-party called by the library | Dispatch path per message | Write path per message |
|---|---|---|---|---|---|---|
| RabbitMQ 0.9.1 | 17,091 B | 83.5% | 209 B | 984 B | 276 B | 56 B |
| Kafka, Confluent | 14,312 B | 43.7% | 816 B | 1,303 B | 751 B | 71 B |
| AMQP 1.0 | 25,716 B | 51.5% | 344 B | 10,600 B | 9,996 B | 58 B |

The main conclusions so far:

1. **Most of the end-to-end allocation belongs to the harness, not the library.** The test consumer decodes and checks
   the 8 KB JSON payload of every message (`Outbox.EndToEnd.Program+Workload.Validate`), which is 44 to 84% of all bytes.
   The earlier figure of about 31,900 B per message for AMQP 1.0, and the 18 to 35 KB per message above, should not be
   read as library cost.
2. **The library's own allocation is hundreds of bytes per message.** On RabbitMQ 0.9.1 the dispatch path allocates
   about 276 B per message in total, 70 B of it in library code.
3. **The one large cost the library reaches is the AMQP 1.0 client.** On the dispatch path,
   `RabbitMQ.AMQP.Client.Impl.AmqpPublisher.PublishAsync` allocates about 7,938 B per message, AMQP.Net Lite's
   `Encoder.WriteSymbol` about 1,143 B and `Properties.WriteField` about 395 B. The library's own share there is 189 B.
4. **Kafka: about 359 B per message on the dispatch path comes from Confluent's own threads** (no library caller on the
   stack), 324 B from Confluent calls made by the library, 18 B from library code. The inbox path shows 794 B per message
   in library code on this arm, more than on RabbitMQ (140 B); this has not been explained yet.

### 5.2 Micro measurements (in-process, after at least 30 s of warm-up, `GC.GetAllocatedBytesForCurrentThread`)

From `micro/probe.txt` (workstation GC, runtime 10.0.15):

| Operation | Bytes |
|---|---|
| Dispatcher, batch of 100, PublishParallelism 1, 16, or 16 with a host token | 0 per batch |
| Dispatcher, empty batch | 0 |
| Dispatcher, batch of 100, an ActivityListener on, untraced rows | 856 per batch |
| Dispatcher, batch of 100, an ActivityListener on, traced rows | 21,688 per batch (about 217 per message) |
| `OutboxMessageBatch.CopyFrom`, 10 or 100 rows of 512 B, then Dispose | 72 per copy |
| JSON flat event, `Serialize` to array (row 425 B) | 456 |
| JSON nested event `FormatOrderPlaced`, to array (row 794 B) | 1,136 |
| JSON nested event, to a reused `IBufferWriter` | 312 |
| MemoryPack, MessagePack, MessagePack native: to array | 512, 424, 400 (row size plus about 24 to 32 B) |
| MemoryPack, MessagePack, MessagePack native: to a reused `IBufferWriter` | 0 |
| Zstd dictionary serializer | not measured: the probe failed to load `ZstdSharp` 0.8.8 |

`micro/tests.log`: 138 of 138 filtered tests passed (allocation tests and related fast-path tests, no database or broker).
`micro/bdn-summary.txt` holds the BenchmarkDotNet tables that finished (the list of benchmarks chosen is in
`micro/bdn-list.txt`); the benchmark run was cut off, so some classes are missing.

## 6. What is left

1. **Finish the static review.** Run the Fable 5.2 review for write-efcore, write-npgsql, dispatch-loop, dispatch-batch,
   transport-amqp10, transport-kafka, inbox and gap-1, and trace store-npgsql, gap-2 and gap-3. The workflow script can be
   resumed: `Workflow({scriptPath: "C:/Users/tamas/.claude/projects/C--Users-tamas-source-repos-Outbox/05588594-bd07-4548-b57d-b5e9bc944d3e/workflows/scripts/outbox-allocation-trace-wf_a1f801c0-d8f.js", resumeFromRunId: "wf_a1f801c0-d8f"})`.
   Finished agents come back from the cache. Before resuming, change the two measurement prompts so they reuse the data
   already collected (section 7) instead of running every arm again; otherwise they repeat about 30 minutes of runs.
2. **Finish the measurements.** Analyze the JetStream and Dekaf traces (the `.nettrace` files exist; run the analyzer in
   `e2e/scripts/analyzer` and `e2e/scripts/analyze.py` with the window counts in `e2e/runs/all.log`). Find out why the
   traced RabbitMQ and AMQP 1.0 runs exited with code 134 (the trace windows themselves completed). Run the EF Core inbox,
   copy-writer and MessagePack arms. Fix the Zstd probe (copy `ZstdSharp.dll` next to the probe).
3. **Explain the Kafka inbox number** (794 B per message in library code, against 140 B on RabbitMQ).
4. **Reconcile and write the report.** Match the measured stacks to the static findings, add any measured allocation that
   has no finding, settle contradictions, rank by bytes per message, and write
   `docs/performance/allocation-trace-2026-12-18.md`. Then the final Fable 5.2 review and the fix pass.
5. **Consider a harness change** so end-to-end allocation numbers measure the library: report the payload validation
   separately, or offer a mode that skips the decode.

Candidate changes to evaluate after the report, not decided: the AMQP 1.0 client cost (largest by far, but third-party),
the AMQP 1.0 message graph, the Kafka payload copy (KF-01), the inbox `lock_timeout` round trips (IN-26, IN-27), the
backlog sampling command (gap-1), and the per-message traceparent string where a client accepts bytes.

## 7. Files and leftovers outside this branch

| Item | Where | Note |
|---|---|---|
| Workflow journal (every agent's full result) | `C:/Users/tamas/.claude/projects/C--Users-tamas-source-repos-Outbox/05588594-bd07-4548-b57d-b5e9bc944d3e/subagents/workflows/wf_a1f801c0-d8f/journal.jsonl` | the static JSON files in this branch are copies of its results |
| Raw end-to-end data | WSL `~/wt/alloc-trace-data-2026-12-18/e2e/` (710 MB) | `.nettrace` files and harness JSON files of 30 to 125 MB, kept out of git |
| WSL clones | `~/wt/alloc-trace-e2e-22891ae` (270 MB), `~/wt/alloc-trace-micro-22891ae` (695 MB) | detached at `22891ae`; nothing deleted |
| Scratch files | `C:/Users/tamas/AppData/Local/Temp/claude/s/626583497902/scratchpad/alloc-trace/` | temporary; scripts and analyzer sources are copied into `data/.../e2e/scripts` and `micro/scripts`; `.etlx` and `.nettrace` copies stay there |
| Containers | `outbox-comparisons-pg`, `-rabbit`, `-kafka`, `-nats` | started by the measurement run and stopped again afterwards; `outbox-comparisons-nats` was created during the run (11:35 UTC) |

## 8. Rules that still apply

No AI attribution in commits, pull requests or documents; commit with the owner's identity per command. Commit and push only
when the owner asks; explicit paths, never `git add -A`. No builds or implementation while an owner-started benchmark runs.
Touch only `outbox-*` containers. Delete no worktree, branch, clone or data folder without the owner's yes. Timing numbers
from this session are not valid speed measurements, because many agents shared the machine; only allocation bytes are.
