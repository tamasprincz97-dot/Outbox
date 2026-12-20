# Allocation trace of the hot paths, 2026-12-18

This report lists the heap allocations on the often executed paths of Princz.Outbox, says which of them the measurements
confirmed, and ranks what could be reduced. It joins a static trace of the source with end-to-end allocation traces on
Linux and in-process micro measurements. The raw data, the scripts and the machine-readable inventory are in
`docs/performance/data/alloc-trace-2026-12-18/`. The history of the work is in `allocation-trace-2026-12-18-status.md`.

Only allocated bytes are results here. Timing numbers from the same session are not valid speed measurements, because
other work shared the machine.

**Revised on 2026-12-19.** [A review](allocation-trace-2026-12-18-review.md) replayed the evidence, calibrated the largest
items directly and ran ten more harness runs. This version applies its corrections. The main ones: per-site figures from the
end-to-end traces are sampled estimates (one was 16 times too high and another three times too low), the AMQP 1.0 symbol saving
of 1.1 to 1.3 KB is withdrawn (the two symbols cost 80 B), the pooled EF inbox context is now measured (58.4% less
allocation for the whole process), and the JetStream window is not valid for per-stage figures.

**Corrected on 2026-12-20.** The first rabbit and amqp10 runs ended with exit 134 and are diagnostics, but their windows were
still in some ranges, medians and ranks. They are now listed separately and used in none of them. The list of changed
figures is at the end of section 6. The 78% share of the payload check is now stated as what it is, a model with one check
per admitted message.

## 1. Scope and method

### 1.1 Code and paths covered

The source traced and measured is commit `22891ae` (`main` on 2026-12-18), .NET 10. The worktree
`C:/Users/tamas/source/repos/Outbox-wt/alloc-trace` is at `ba84dd2`, a documentation commit on top of `22891ae`, so the
library source is unchanged. The measurements ran on detached clones of `22891ae` in WSL2.

The static trace covered sixteen areas: write through EF Core, write through the Npgsql writers, serializers, worker loop
and wake, per-batch dispatcher with telemetry, Npgsql store, interop wire formats, RabbitMQ 0.9.1, AMQP 1.0, Kafka
(Confluent and Dekaf), NATS with MassTransit and Wolverine, inbox, periodic services, and three gap areas that a scope
review found no area covered: backlog sampling on the poll timer (gap-1), partition maintenance and the inbox purge in the
cleanup run (gap-2), and observable gauge callbacks (gap-3).

### 1.2 Static trace and its review

For each area the trace followed the call chain from the entry points and listed every heap allocation with file, line,
allocated type, estimated size, frequency, condition, owner (library code, runtime, or a third-party package), the test
that pins it, and a fix idea with effort. It also listed the sites it checked and found allocation-free, and what it
could not cover. The performance guidance used covered async state-machine internals, .NET memory management, the .NET 10
performance notes, and the database, serializer, concurrency, telemetry and broker client behaviour of each area.

Each area was then checked by an independent reviewer who received only that area's file list, call chain and findings.
The reviewer checked every finding at its line, gave a verdict, and looked for missed allocations. A separate scope review
checked the area split and found the three gaps above.

The result is `inventory.json`: 474 entries. 471 come from 478 static findings, after merging seven that two areas reported
at the same file, line and type. Three entries (M-01 to M-03) were found only in the measurements.

The entries are findings, not distinct allocation sites. Areas that share code reported the same allocation under their
own ids, and only exact duplicates were merged. The 474 entries sit at 329 distinct file and line positions, and 66 of
those positions hold entries from more than one area (162 entries). For example, `OutboxInstrumentation.cs:67` has seven
entries (G3-01, G3-02, DB-R03, DL-13, DL-R02, G1-15, PE-11) for one list and its enumerator, `TraceParentUtf8.cs:35` has
three (DB-06, IW-01, TO-24), and `NpgsqlOutboxStore.cs:472` has two (PE-14, G2-32). Such duplicates can disagree on size
or owner: WN-14 (272 B) and SE-06 (136 B) are the same line, DB-10 (library code, about 500 B) and DL-06 (runtime, about
650 B) are the same wake span, and PE-20 (about 1,280 B) and G2-24 (104 B of strings plus Npgsql objects) are the same
guard check. One position can also hold several different objects, so the number of distinct allocations lies between
329 and 474; it was not counted. The counts below are counts of findings.

| Verdict | Entries |
|---|---|
| confirmed | 348 |
| corrected (the corrected values are applied) | 45 |
| uncertain | 29 |
| added by the reviewer | 49 |
| found by measurement | 3 |

No finding was refuted. By owner, 265 entries are library code, 146 third-party and 63 runtime. By frequency: 169 per
message, 6 per row, 37 per save, 37 per batch, 16 per wake, 22 per poll, 12 per connection, 73 per period, 68 on error
paths and 34 at startup. The static byte sizes are estimates from field layouts and IL unless a measurement is given; the
static trace did not build or run anything.

### 1.3 End-to-end measurements

Host: WSL2 Ubuntu 24.04, .NET 10.0.15, Release build. PostgreSQL 17.11 (64 MB `/dev/shm`), RabbitMQ 4.4, Kafka 4.4.0 and
NATS 2.15.3 in containers. Every arm ran `Outbox.EndToEnd` with `--offered-rate 2000 --messages 200000 --warmup 2000
--consumers 8`, the default batch size 100, publish parallelism 16, the array writer, the Npgsql inbox with batch 1 and the
in-process wake. The payload was JSON at 8,192 B, except MessagePack at 4,096 B on the Kafka arms (the harness default),
MessagePack at 8,192 B on rabbit-msgpack and JSON at 512 B on rabbit-b512.

`dotnet-trace` with the `gc-verbose` profile (AllocationTick events with call stacks, about one sample per 100 KB) and the
`System.Runtime` counters ran for 60 s, starting 35 s after the harness started, which was after about 68,000 messages. An
analyzer turned each trace into stacks, and `analyze.py` scaled the samples to the exact allocated bytes from the runtime
counter, split them by owner (library, third-party called by the library, third-party with no caller, payload decode,
harness) and by path (write, dispatch, inbox), and divided each path by its own message count from the database: produced
messages for write, dispatched for dispatch, consumed for inbox.

| Arm | Options | Window counts produced / dispatched / consumed | Effective rate per second (produced / consumed) | Payload decode per consumed message (sampled estimate) | State |
|---|---|---|---|---|---|
| rabbit | `--broker rabbitmq` | 117,600 / 117,500 / 95,761 | 1,960 / 1,596 | 17,525 | consumer lag; harness exited 134, diagnostic only |
| amqp10 | `--broker rabbitmq-amqp10` | 95,600 / 95,500 / 70,662 | 1,593 / 1,178 | 17,914 | lagging; exited 134, diagnostic only |
| amqp10-rerun | same | 120,300 / 120,200 / 106,724 | 2,005 / 1,779 | 17,805 | clean denominators |
| kafka | `--broker kafka` | 117,800 / 117,800 / 90,472 | 1,963 / 1,508 | 8,151 (4 KB) | consumer lag |
| dekaf | `--broker kafka-dekaf` | 119,700 / 119,600 / 108,233 | 1,995 / 1,804 | 8,067 (4 KB) | clean denominators |
| jetstream | `--broker jetstream` | 67,400 / 67,300 / 40,219 | 966 / 576 (counts over about 69.8 s) | not normalized | lagging; late after-count, invalid for per-stage figures |
| rabbit-ef | `--broker rabbitmq --inbox ef` | 74,800 / 73,900 / 53,150 | 1,247 / 886 | 19,065 | lagging; stalled at the window edge |
| rabbit-copy | `--broker rabbitmq --outbox-writer copy` | 67,700 / 63,600 / 44,154 | 1,128 / 736 | 17,893 | lagging; stalled at the window edge |
| rabbit-msgpack | `--broker rabbitmq --codec messagepack` | 83,500 / 82,600 / 64,084 | 1,392 / 1,068 | 17,747 | consumer lag |
| rabbit-b512 | `--broker rabbitmq --bytes 512` | 120,300 / 120,300 / 120,230 | 2,005 / 2,004 | 1,013 (512 B) | clean denominators |

The rates are the window counts divided by 60 s, or by 69.8 s for jetstream. The arms did not run at the same effective
rate, although the offered rate was the same. In rabbit-copy and rabbit-ef the produced and dispatched counts at 60 s and
0.2 s later are identical, and the consumed count moved by 6 in rabbit-ef, so processing was stalled or nearly stalled at
the window edge.

The test consumer's payload decode is a fixed quantity per delivery. A direct probe of `Workload.Validate` measured it: 16,400
B for 8,192 B of JSON, 1,040 B for 512 B of JSON, 8,128 B for 4,096 B of MessagePack and 16,320 B for 8,192 B of MessagePack
(`review/calibration.txt`). The sampled estimates in the table are 9 to 16% above that on the usable 8 KB arms and within 3% on the
others, and in a follow-up RabbitMQ run the same method was estimated at 4,597 B against the true 8,128 B. The decode column
therefore does not validate the window counts, because its numerator is itself a biased sample.

The pilot of the RabbitMQ arm (rabbit-pilot) gave the harness total (21,042 B per message). It also had a 60 s trace, but no
window counts, so it has no per-stage figures. Every dispatch batch in every arm was full (100 rows).

The exit code 134 of the first rabbit and amqp10 runs came from the harness's final database check after the trace window:
a parallel verification query needed a 16 MB shared memory segment that did not fit in the 64 MB `/dev/shm`. The later arms
ran with `max_parallel_workers_per_gather=0` and exited 0. The windows of the two failed runs are
kept as diagnostic evidence only. A repeat of the RabbitMQ arm (rabbit-check) completed with 200,000 admitted messages and
21,027.56 B per message, and amqp10-rerun matches the first amqp10 run within 1% on the dispatch path. The two diagnostic
windows are in no range, median or rank of this report; where a figure of theirs is shown, it is marked.

### 1.4 In-process measurements

- **Probe** (`micro/scripts/probe/Program.cs`): each operation repeats in rounds 200 ms apart for at least 30 s (about 150
  rounds), then `GC.GetAllocatedBytesForCurrentThread` is read per call. The last five rounds were identical in every item.
  Results are in `micro/probe.txt`; `micro/probe2.txt` is a second run for the Zstd and LZ4 codecs after this line was
  added to the `ItemGroup` of `Probe.csproj`, which the committed file does not have yet:
  `<PackageReference Include="ZstdSharp.Port" Version="0.8.8" />` (the version in `Directory.Packages.props`).
  Workstation GC.
- **BenchmarkDotNet** 0.15.8, ShortRun (one launch, three iterations), with the memory diagnoser. The Allocated column is
  per benchmark operation; many `Micro.*` classes process a whole batch per operation. A "-" means less than 1 B per
  operation averaged over the run, not that nothing ever allocates: pool growth and one-time caches disappear in the
  average. Tables are in `micro/bdn/`.
- **Allocation tests**: 138 of 138 filtered tests passed (`micro/tests.log`). A test proves its asserted bound, not an
  exact figure.

None of the micro measurements gives per-call-site attribution.

### 1.5 Limits that apply to every number

- **Sampling.** AllocationTick fires about once per 100 KB allocated and reports only the object that crossed that budget. The
  weight of a tick covers everything allocated since the previous one, not just the reported object. A per-site figure is the
  site's share of the tick weights, scaled to the exact counter. It shows which stacks are worth a look. It is not the number
  of bytes that a change at that site would save.
- **The bias has no fixed sign or size.** The number of samples does not bound it. In amqp10-rerun all 1,588 samples under
  the symbol encoder are 40 B arrays, and their weight gives 1,304 B per message, while the two symbols cost 80 B by direct
  measurement. In the same arm the 8,456 B encode array is estimated at 7,496 B, and the library's message objects, 432 B by
  direct measurement, at about 130 B. Use the probe and BenchmarkDotNet values where they exist (`micro/`,
  `review/calibration.txt`), and treat every other per-item end-to-end value, including the "Library code only" column of
  section 2.1, as an indication of the order of magnitude at best.
- **Scaling.** Sampled bytes exceed the counter bytes by 1 to 8.5% (rabbit-copy 7.0%, amqp10-rerun 8.5%, jetstream 8.5%), and the
  count window (60.2 to 60.9 s, starting before `dotnet-trace` attached) differs from the counter window by up to about 1.5%
  in the first-session arms. These are errors on top of the attribution bias, not a bound on it.
- **Single runs.** Each arm ran once, except two, whose first window is diagnostic. The AMQP 1.0 runs agree within 1% on
  dispatch and differ by 6% on the inbox. The RabbitMQ arm and its repeat were sampled at 219 and 251 B on dispatch, 14% apart. Because rate and consumer lag differ between arms, differences between arms below about 300 B per message, or
  30% of the library figure, are not established.
- **Timing-dependent bytes.** Async state-machine boxes are allocated only when an operation does not complete
  synchronously or when a pooled box cache misses. Their count depends on timing, consumer lag and other load on the
  machine. These bytes moved by 0.3 to 0.5 KB per message between arms.
- **Attribution rules.** The owner and path rules match frame names. Async continuations lose their callers, so Npgsql
  work the library started can appear as "third-party, no caller". Together with the sampling bias this means that the
  library-attributable figures are neither lower nor upper bounds (section 2.1).
- **Warm-up.** The trace began after 35 s and about 68,000 messages. The stored stacks contain no startup frames and no
  frames of a known cold-code helper (no `IndexOfAnyExcept` frames), so Tier0 code is not a concern. This is inferred; the
  trace has no JIT events.
- **One control run.** For one RabbitMQ arm with 4,096 B of MessagePack, the traced and the untraced run allocated 12,683.72
  and 12,680.47 B per admitted message. Tracing does not visibly change the whole-process total in that case. This says
  nothing about the attribution to stacks.
- **No sustainable rate.** All nine original runs that completed failed the harness's durable latency screen, and five of
  them dropped offers before commit. Nothing here supports a statement about capacity or speed.

## 2. Summary

### 2.1 Bytes per message by transport arm

Most of what the end-to-end harness allocates is the harness, not the library. The test consumer decodes and checks every
payload (`Outbox.EndToEnd.Program+Workload.Validate`). A model puts that check at about 78% of the managed process allocation in
the 8 KB RabbitMQ runs with the Npgsql inbox, 52% on AMQP 1.0, 47% on JetStream, 44 to 45% on the Kafka runs at 4 KB and 19% on
rabbit-b512. With the EF inbox at 8 KB the share is 21.9% with the ordinary factory (ef-plain, and the same on rabbit-ef) and
52.7% with the pooled one (ef-pool), because the rest of the process allocates more (`review/process.csv`). The model
multiplies the probe's bytes per call by the admitted messages, so it assumes one warm check per admitted message. Repeated
deliveries (92 on JetStream) and the dearer first calls are not in it. These runs predate the harness's own
`payloadValidation` counter. The earlier figure of about 31,900 B per message
for AMQP 1.0 (an earlier note, recorded in the status document and not measured in this session) and the totals below should
not be read as library cost.

"Library-attributable" counts library code plus the third-party code the library calls, each path divided by its own count.
The values are sampled estimates (section 1.5). Async continuations of Npgsql work the library started appear without a caller
and are missing from them. The unattributed "third-party, no caller" rows are 81 to 145 B per produced message on the
Npgsql-inbox arms and about 0.5 KB on rabbit-ef (both shared with the harness's own business write). The RabbitMQ "no caller"
share on the inbox path, 382 to 585 B per consumed message, is the test consumer's delivery path and is harness work. The
three path columns have different divisors, so they are not added up. The earlier version of this table had a total and an
upper bound; both were removed.

Each cell gives the library-attributable value, then the part whose first frame outside the runtime is library code. Write is
per produced message, dispatch per dispatched message and inbox per consumed message, all in bytes.

| Arm | Write | Dispatch | Inbox |
|---|---|---|---|
| rabbit-copy | 47.8 / 0.0 | 176 / 69 | 808 / 94 |
| rabbit-msgpack | 73.9 / 1.2 | 188 / 62 | 806 / 158 |
| rabbit-b512 | 11.6 / 1.7 | 183 / 107 | 1,292 / 182 |
| rabbit-ef | 88.8 / 0.0 | 204 / 86 | 52,135 / 206 |
| amqp10-rerun | 53.7 / 0.8 | 9,942 / 162 | 1,032 / 169 |
| kafka | 45.3 / 3.6 | 342 / 18 | 1,732 / 794 |
| dekaf | 22.8 / 0.9 | 153 / 10 | 1,756 / 806 |
| jetstream (window invalid) | no value | no value | no value |

Diagnostic windows (exit 134), not used for any statement below:

| Arm | Write | Dispatch | Inbox |
|---|---|---|---|
| rabbit | 43.9 / 0.0 | 219 / 70 | 956 / 140 |
| amqp10 | 38.1 / 0.0 | 9,953 / 189 | 974 / 154 |

Kafka's dispatch figure excludes an estimated 359 B per message of Confluent's delivery reports on its poll thread, which have
no library caller (section 3.10). jetstream has no per-stage figures, because its counts cover 69.8 s and its trace 58.8 s.
On rabbit-ef the inbox figure includes the whole commit group, 10,524 B per consumed message, which the end-to-end report
put on the write path. That commit saves the harness's own business row (finding 3). The write figures include the growth of
the payload writer (WN-16), which the earlier version missed on the JSON arms (section 3.2).

What these numbers say, within the limits of section 1.5:

1. **RabbitMQ 0.9.1 with the Npgsql inbox: the sampled library-attributable work is in the order of 1 to 1.5 KB per message.**
   The fixed part is the inbox connection, command and parameters, the commit, the dispatch-side message id string and the
   store's read work. Part of the rest is Npgsql async boxes whose count depends on timing; that the cause is how often
   database reads complete asynchronously is an inference, not a measurement. The runs cannot attribute the spread between
   arms to payload size, the writer, the codec or timing: each arm ran once at its own rate and lag, and rabbit-b512 is both
   the only 512 B arm and the only arm whose consumer kept up.
2. **The library's own code is a small part of that**, an estimated 160 to 330 B per message on every arm except the two Kafka
   arms (about 810 B there, see finding 6). This is a rough sum of the three path columns, each with its own divisor. The rest is Npgsql or the broker client, called by the library. The estimate is
   unreliable for small objects: on AMQP 1.0 the library's message objects alone cost 432 B by direct measurement.
3. **The EF Core inbox with a non-pooled context factory is the largest avoidable cost.** Two matched runs measured the whole
   process at 74,907 B per admitted message with `AddDbContextFactory` and 31,146 B with `AddPooledDbContextFactory`: 43,762 B
   or 58.4% less. Both admitted all 140,000 messages with no drops and no duplicates, and both failed the latency screen. Each
   setting ran once, and the backlog differed. The commit's `SaveChangesAsync` remains with pooling, at an estimated 9 to 10.5
   KB per consumed message. It saves the business row that the harness handler adds to the context
   (`benchmarks/Outbox.EndToEnd/Persistence.cs:41-46`), so it is the cost of SaveChanges with one application entity tracked.
   An arm with `--inbox ef-raw` or an empty handler would give the library-only commit cost.
4. **AMQP 1.0: the client allocates a payload-sized encode buffer per publish.** A direct probe of the library's message
   construction and of the encode overload that the client's sender uses measured 432 B plus 8,584 B at an 8,192 B payload, and
   432 B plus 904 B at 512 B. The encode cost is the body plus 392 B in both cases: one array (8,456 B or 776 B) and 128 B of
   other objects, 80 B of which are the two default symbols. Link delivery state, callbacks and cancellation are outside the
   probe. The whole process allocated 31,255 B per message at 8 KB and 7,893 B at 512 B.
5. **JetStream: the NATS client makes one request and reply per publish.** The trace shows the objects involved (section 3.11),
   but the window does not support a figure per message. The whole process allocated 34,858 B per admitted message.
6. **Kafka: the library's pooled async boxes miss their caches more often when the host starts deliveries together.** Three box
   types (232, 256 and 192 B) explain about 95 to 98% of the difference in library code from the RabbitMQ arms in the sampled inbox figures. At 300 messages
   per second, a parallel run had 65 samples of these boxes and a `--kafka-ordered 1` run had none; the whole process allocated
   18,666 and 17,931 B per message. At 2,000 per second the ordered run did not drain within 120 s. The miss rate itself was
   not measured. One new box of each type is 680 B, so the sampled 737 to 752 B per message cannot be an exact cost. The
   figure describes this harness's consume pattern, not a fixed library cost.

### 2.2 Top opportunities

Ranked by bytes per message where the item applies: measured items on the default path of their component first, then
measured items on opt-in paths, then static estimates. "Default path" says whether the item happens at the default
options of the transport, writer or inbox it belongs to. "Measured" values come from a paired run, the probes or the micro
measurements. "Sampled" values are scaled allocation ticks: they locate an item but do not say how many bytes a change would
save (section 1.5). "Estimate" values come from the static trace only. Third-party items are listed when the library's
configuration or call pattern decides whether they happen. The numbers are kept from the first version; item 4 is withdrawn.

| # | Item | File:line | Frequency | Bytes per message | Default path | Basis | Fix idea | Effort |
|---|---|---|---|---|---|---|---|---|
| 1 | EF inbox context from a non-pooled factory (IN-38; EF Core allocates it, the library's registration creates one context per DI scope, and the host creates one scope per delivery) | `Princz.Outbox.Persistence.EFCore/Inbox/EFCoreInboxServiceCollectionExtensions.cs:44`; line 25 (IN-R01) has the same cause but was not exercised | per consumed message, EF inbox only | 43,762 less for the whole process with a pooled factory (74,907 to 31,146) | yes, with the EF inbox and a non-pooled factory | measured (paired run, one per setting) | `AddPooledDbContextFactory` for the dedicated inbox context, as an opt-in for hosts whose context can be reused safely; documented in `options.md`. `AddDbContextPool` alone does not register the factory that the registration needs | S, documented |
| 2 | AMQP 1.0 encode buffer (AM-18, AMQPNetLite) | `Princz.Outbox.Transport.RabbitMqAmqp10/Outbox/BackgroundService/RabbitMqAmqp10OutboxPublisher.cs:570` | per message, AMQP 1.0 | payload-sized: 8,584 at 8,192 B and 904 at 512 B, including item 4 | yes (AMQP 1.0) | measured (probe) | Upstream: let RabbitMQ.AMQP.Client set AMQPNetLite's `BufferManager` so the buffer is pooled; not reachable from the library without reflection. Buffer lifetime on send failure, link loss and cancellation must be proven first | L |
| 3 | Confluent payload copy when the length changes (KF-01, library code) | `Princz.Outbox.Transport.Kafka/Outbox/BackgroundService/KafkaDelivery.cs:201` | per message whose length matches neither kept array | 1,020 (lengths 900 to 1,100 B), 1,217 (rotating lengths), 8,396 (large varying lengths) in N24; 0 when every length is equal | yes (Confluent), with varying payload lengths | measured (micro) | An `[UnsafeAccessor]` to the producer's private `ProduceImpl` with offset and length (brittle across client versions), or moving hot traffic to the Dekaf publisher; Confluent 2.16.0 has no public span overload | L |
| 4 | AMQPNetLite `WriteSymbol` (AM-22) | `RabbitMqAmqp10OutboxPublisher.cs:570` | per message, AMQP 1.0 | 80 for the two default symbols | yes (AMQP 1.0) | measured (probe) | Withdrawn as an opportunity: the earlier 1,143 to 1,304 B was a sampling artefact, and the 80 B are part of item 2 | none |
| 5 | Npgsql insert boxes of the inbox claim (IN-20) | `Princz.Outbox.Persistence.Npgsql/Inbox/Repository/Npgsql/NpgsqlInboxInsert.cs:46` | per consumed message, Npgsql inbox at batch 1 | 368 to 627 | yes (Npgsql inbox) | sampled | Group inserts through `InboxBatchConsumer<T>` where the transport allows it, estimated at about 101 to 147 B per message in total for groups of 100 and 16; nothing at batch 1 | S (host configuration) |
| 6 | Inbox pooled-box misses (IN-18, runtime boxes on library methods) | `Princz.Outbox/Inbox/InboxProcessor.cs:99` and the other pooled inbox methods | per consumed message, depends on timing and the host's consume pattern | up to 680 for one new box of each of the three types; sampled 72 to 139 on RabbitMQ and AMQP 1.0, 737 to 752 on Kafka and Dekaf | yes | sampled | First count box creations and pool misses in an instrumented build. Only then consider `SharedPoolValueTaskMethodBuilder` for the internal-only methods where its read-once contract holds. Do not change ordering or settlement to save bytes | M |
| 7 | Npgsql read-buffer refill boxes on the claim (ST-01) | `Princz.Outbox.Persistence.Npgsql/Outbox/Storage/NpgsqlOutboxStore.cs:235` | per row, scales with refills that wait for the socket | 73 to 97 at 8 KB, about 1 at 512 B, full batches of 100 | yes | sampled | Try a larger `ReadBufferSize` for the dispatch connections and measure it. 64 KB holds a batch of 512 B rows but not one of 8 KB rows, sequential reads can bypass the buffer, and every connection keeps the memory | S |
| 8 | Traceparent parse and link node with a recording listener (DB-06, DB-07) | `Princz.Outbox/Telemetry/TraceParentUtf8.cs:35`, `Princz.Outbox/Outbox/BackgroundService/OutboxDispatcher.cs:356` | per traced row | about 208 per row plus 856 per batch | no: a listener on the outbox source | measured (micro) | Cache the last parsed traceparent. The links must stay in the creation call, because samplers inspect them | M |
| 9 | Payload writer growth beyond the shared pool (WN-16, section 3.2) | `Princz.Outbox.Persistence.Npgsql/Outbox/UnitOfWork/Npgsql/Pooling/NpgsqlArrayWriteBuffer.cs:16` | per save, large groups | 2 to 65 per produced message, 2 to 19 samples per arm | yes (array and COPY writers, JSON and MessagePack) | sampled | First record requested and returned capacities, concurrent rents and pool misses. Choose a pool size or a segmented writer only from those | M |
| 10 | Inbox lock-wait commands (IN-26, IN-27) | `Princz.Outbox.Persistence.Npgsql/Inbox/Repository/Npgsql/NpgsqlInboxInsert.cs:75` and `:97` | per claim | about 2.9 to 3.5 KB per claim | no: only with a lock-wait timeout configured | estimate | Pool and prepare the read and set commands, or read and set in one statement with `set_config`, two round trips instead of three | M |
| 11 | Npgsql batch writer drops its inserts above 1,024 messages (WN-12) | `Princz.Outbox.Persistence.Npgsql/Outbox/UnitOfWork/Npgsql/Pooling/NpgsqlBatchWriteBuffer.cs:102` | per message | about 1,500 to 1,700 | no: Batch writer units over 1,024 messages | estimate | Trim the list to 1,024 entries instead of dropping it | S |
| 12 | Publisher boxes of MassTransit and Wolverine (TO-20, TO-29) | `Princz.Outbox.Transport.MassTransit/Outbox/BackgroundService/MassTransitOutboxPublisher.cs:20`, `Princz.Outbox.Transport.Wolverine/Outbox/BackgroundService/WolverineOutboxPublisher.cs:22` | per message on a runtime box-cache miss, frequent at publish parallelism 16 | about 250 to 320 per miss | no: MassTransit or Wolverine publisher, not run end to end | estimate | Use `SharedPoolValueTaskMethodBuilder` (InternalsVisibleTo is already granted) | S |
| 13 | JSON writer switch between two serializer instances (WN-14, the same line as SE-06) | `Princz.Outbox/Serialization/SystemTextJsonOutboxSerializer.cs:134` | per switch between JSON serializer instances on a thread | 136 per switch (one `Utf8JsonWriter`); 272 per alternating pair of messages, as the earlier N09 run measured | no: two JSON serializer instances alternating on a thread | estimate | Park one writer per thread and reset it only when the options differ, or keep two slots | S |
| 14 | Backlog sampling token source and timer (G1-01, G1-02, G1-09) | `Princz.Outbox/Outbox/BackgroundService/OutboxBackgroundService.cs:181` | per backlog query, every 5 to 10 s | about 384 per query; not per message | yes | estimate | Reuse one linked source per poll run with `TryReset` | S |

Items that are large but have no practical fix in the library are in section 4: the NATS request and reply per publish, the
Confluent delivery report and boxed native message (an estimated 358 B), the inbox's Npgsql commit
boxes, and the per-message id strings that the client APIs require (96 B each). The EF inbox commit (IN-33, an
estimated 10.5 KB per consumed message) is not ranked, because most of it is the save of the harness's business row.

## 3. Hot paths

Each table lists the entries of the area that run in steady state (per message, row, save, batch, wake, poll, connection
or period), sorted by frequency and then by bytes, with the measured value when one exists. Startup items are left out, and
error paths are in section 5. "File" gives the file name only; `inventory.json` has the full path, the full text of every
cell, the evidence, the fix idea and the reviewer's reason. "Bytes (static)" is the static estimate. "Measured" gives the
range over the arms that exercise the item, in bytes per message of that item's path, or the micro result; end-to-end
values are sampled estimates that can be far too high or too low (section 1.5). Because the inventory holds findings, not distinct sites, some
allocations appear in two area tables under different ids (section 1.2).

### 3.1 Write through EF Core

| Id | File:line | What | Type | Bytes (static) | Frequency | Condition | Owner | Pinned by | Measured |
|---|---|---|---|---|---|---|---|---|---|
| WE-09 | OutboxSaveChangesInterceptor.cs:281 | One OutboxMessageEntity per message for EF to track and insert. | OutboxMessageEntity | 136 B (3 refs, Guid, Guid?, 3 DateTime?, 2 int, 2 short) | per-message | always (unit of work: EFCoreOutboxUnitOfWork.cs:45) | library-code | none | no |
| WE-01 | OutboxSaveChangesInterceptor.cs:294 | Each outbox row EF inserts is turned into a ModificationCommand with seven ColumnModifications, boxed column values ... | ModificationCommand + List<ColumnModification> + 7 ColumnModification ... | unknown; estimated 2-4 KB per row from the reflected layouts ... | per-row | always, on both the interceptor and the unit-of-work path (UoW: EFCoreOutboxUnitOfWork.cs:35 then :68) | third-party | none | no |
| WE-R01 | OutboxMessageEntity.cs:65 | Under the Split layout the entity is mapped to two tables ... | second ModificationCommand + ColumnModification (id) + boxed Guid ... | unknown; estimated 0.4-0.8 KB per row on top of WE-01 ... | per-row | only contexts using OutboxStorageLayout.Split ... | third-party | none | no |
| WE-04 | EFCoreOutboxUnitOfWork.cs:68 | SaveChangesAsync runs inside the unit's own transaction with AutoSavepointsEnabled left on ... | string (SAVEPOINT/RELEASE SQL) + Npgsql/EF async boxes + TransactionEventData x 4 | unknown; estimated 0.5-1 KB plus two round trips | per-save | always on the unit-of-work path (EF auto savepoints default on; the inbox measured one savepoint per terminal save before G2-5) | third-party | none (InboxProcessingTests.Commit_SavesTrackedChangesWithoutSavepoint covers the inbox only) | no |
| WE-13 | OutboxSaveChangesInterceptor.cs:74 | On a fresh context the bound-message list grows by doubling: the first add allocates a 4-entry PendingEntry array, the fifth an 8-entry one. | PendingEntry[] | 184 B at the first add; 344 B at the fifth; 664 B at the ninth | per-save | a context whose list has not grown yet: every request with non-pooled contexts ... | library-code | OutboxInterceptorLifecycleTests.ContextBoundMessage_Buffered_AllocatesNoObjectPerMessage ... | no |
| WE-21 | EFCoreOutboxUnitOfWork.cs:61 | CommitAsync always suspends on I/O and rents a PoolingAsyncValueTaskMethodBuilder box ... | PoolingAsyncValueTaskMethodBuilder.StateMachineBox<CommitAsync state machine> | about 150-200 B per cache miss | per-save | amortized near 0 while the box caches hit; CreateUnitOfWorkAsync (provider line 22) and DisposeAsync ... | runtime | none | no |
| WE-17/WN-20 | OutboxEventId.cs:65 | Reading Activity.Id on a recorded W3C activity builds and caches the 55-character traceparent string the first time it is read for that Activity. | string | 136 B | per-save | tracing on (Activity.Current recorded, W3C) and nothing read Activity.Id before ... | runtime | none | no |
| WE-20 | EFCoreOutboxUnitOfWorkProvider.cs:29 | Each unit of work is a new EFCoreOutboxUnitOfWork with a new OutboxWriterLifetime. | EFCoreOutboxUnitOfWork<T> + OutboxWriterLifetime | 104 B + 40 B | per-save | always on the unit-of-work path (lifetime at EFCoreOutboxUnitOfWork.cs:26) | library-code | none | no |
| WE-19 | OutboxSaveChangesInterceptor.cs:266 | Subscribing the attempt's handlers to DbContext.SaveChangesFailed and SavedChanges combines them with any handler the application already attached ... | EventHandler<...> (multicast) + object[] | about 100 B per event, about 200 B per save | per-save | only when the application has its own SaveChangesFailed or SavedChanges handler on the context ... | runtime | none | no |
| WE-25 | OutboxSaveChangesInterceptor.cs:133 | Reading context.Database.CurrentTransaction may be the first use of the facade's dependencies on this context instance ... | RelationalDatabaseFacadeDependencies (+ DatabaseFacade if EF did not create it) | unknown, about 100 B | per-save | notifier registered, the save wrote messages, first read on a non-pooled context ... | third-party | none | no |
| WE-05 | OutboxSaveChangesInterceptor.cs:25 | Because the interceptor implements IDbTransactionInterceptor ... | TransactionStartingEventData + TransactionEndEventData + TransactionEventData | ~96 B starting, ~104 B per TransactionEventData, ~112 B per TransactionEndEventData ... | per-save | the context's options include UseOutbox and the save runs in a transaction ... | third-party | none | no |
| WE-12 | OutboxSaveChangesInterceptor.cs:70 | The first outbox message on a DbContext instance creates its ContextPendingMessages state with an empty Pending list and a ConditionalWeakTable entry ... | ContextPendingMessages + List<PendingEntry> ... | 80 B + 32 B + about 40-60 B amortized CWT (Entry 16 B, Container 48 B per resize) | per-save | once per DbContext instance that gets an outbox message: ... | library-code | none | no |
| WE-03 | EFCoreOutboxUnitOfWorkProvider.cs:25 | Every unit of work asks the factory for a new DbContext; a non-pooled factory builds a whole context ... | DbContext subclass + EF internal IServiceScope and scoped services + Task<TContext> | Task<TContext> 72 B; the context itself unknown (several KB, unmeasured) | per-save | full cost with AddDbContextFactory (non-pooled); with AddPooledDbContextFactory only the Task<TContext> remains on a warm pool hit. Cold leases, an exhausted pool and the reset of a used context are not measured | third-party | none | no |
| WE-10 | OutboxSaveChangesInterceptor.cs:251 | Every save that carries outbox messages builds a SaveAttempt with a presized copy list of the message entries and a presized list of the created entities. | SaveAttempt + List<PendingEntry> + PendingEntry[n] ... | 72 B + 32 B + (24 + 40n) B + 32 B + (24 + 8n) B = 184 + 48n B (232 B at n = 1) | per-save | saves with at least one pending outbox message | library-code | none | no |

13 more hot-path entries of this area are in `inventory.json`.

No end-to-end arm used the EF writer or the save interceptor, and rabbit-ef used EF only for the inbox, so nothing on this
path is measured. The static estimate is about 208 B of library objects plus the payload copy per message, and an
estimated 2 to 4 KB of EF row-building objects per row (WE-01) that the library cannot avoid while EF writes the rows.
Writing the outbox rows through the array writer on the context's transaction would remove WE-01, but it changes behaviour
and is an owner decision.

### 3.2 Write through the Npgsql writers

| Id | File:line | What | Type | Bytes (static) | Frequency | Condition | Owner | Pinned by | Measured |
|---|---|---|---|---|---|---|---|---|---|
| WN-12 | NpgsqlBatchWriteBuffer.cs:102 | A Batch buffer holding more than 1024 Insert entries is dropped on return. | Insert (NpgsqlBatchCommand + 7 NpgsqlParameter<T>) per message, new NpgsqlBatchWriteBuffer | about 1.5-1.7 KB per message | per-message | Batch writer (v1, v1-onetrip), units with more than 1024 messages | library-code | none ... | no |
| WN-R02 | NpgsqlOutboxUnitOfWork.cs:104 | When Buffers is null the commit builds 'new NpgsqlBatchWriteBuffer(Sql)' and disposes it at :114. | NpgsqlBatchWriteBuffer, NpgsqlBatch, List<Insert>, NpgsqlBatchCommand ... | about 1 KB per save plus about 1.5-1.7 KB per message | per-message | Unit of work built with the public constructor instead of NpgsqlOutboxUnitOfWorkProvider, non-Copy mode, at least one message | library-code | none | no |
| WN-15 | SystemTextJsonOutboxSerializer.cs:98 | System.Text.Json's reflection/metadata serializer allocates a WriteStackFrame[] per Serialize call when the payload has a nested object or collection member ... | WriteStackFrame[] | about 312 B | per-message | Payload types with nested objects or collections, JSON serializer | runtime | SerializerAllocationTests ... | no |
| WN-10 | NpgsqlOutboxUnitOfWorkProvider.cs:35 | The write-buffer pools retain only Environment.ProcessorCount * 2 buffers. | NpgsqlArrayWriteBuffer / NpgsqlBatchWriteBuffer with lists, command, parameters | about 3-4 KB per overflow save (Array); Batch about 1 KB + about 1.5-1.7 KB per message | per-save | More than 2 x cores Array units open concurrently (for example 8 cores, 16 buffers, while the connection pool allows 100 open units) | library-code | none | no |
| WN-08 | NpgsqlOutboxUnitOfWork.cs:138 | Copy mode starts a new binary import per COPY target per save: ... | NpgsqlBinaryImporter, NpgsqlParameter[], 7 x NpgsqlParameter<T>, 3 async state machine boxes | about 2-2.5 KB per COPY target (importer ~80 B, array ~80 B, 7 parameters ~1.4 KB, boxes ~450-750 B) | per-save | OutboxWriterMode.Copy; doubled-ish for OutboxStorageLayout Split | third-party | none | no |
| WN-02 | NpgsqlArrayWriteBuffer.cs:84 | Array one-trip (CommitWithInsert) binds the two-statement command with named parameters ($"{InsertUnnest};\nCOMMIT") ... | string (placeholder names, rewritten SQL) plus Npgsql parse state | about 1,064 B per save (Single layout), about 1,528 B (Split layout) | per-save | Array writer with CommitWithInsert = true and the rented buffer last ran on another connector ... | library-code | none for the named shape ... | no |
| WN-18 | NpgsqlArrayOutboxUnitOfWork.cs:75 | When an ActivityListener samples the Npgsql activity source ... | System.Diagnostics.Activity + tag storage; log state | about 400-800 B per traced command | per-save | Npgsql tracing or debug logging enabled | third-party | none | no |
| WN-19 | NpgsqlOutboxUnitOfWorkProvider.cs:57 | When no idle connector is available, OpenConnectionAsync either opens a new physical connection ... | CancellationTokenSource + timer, channel AsyncOperation, async boxes ... | about 400-600 B per waiting open; tens of KB per new physical connection | per-save | Connection pool exhausted or growing | third-party | none | no |
| WN-16 | NpgsqlArrayWriteBuffer.cs:16 | Each unit's payload is one contiguous array grown by doubling from ArrayPool<byte>.Shared ... | byte[] (LOH) | 128 KB to 16 MB per miss | per-save | Units whose total payload exceeds about 85 KB, under concurrency or after a Gen2 trim | library-code | none | e2e 2-65 B/msg, JSON and MessagePack |
| WN-01 | NpgsqlArrayOutboxUnitOfWork.cs:75 | Npgsql's non-pooled async state machines box on every save whose round trip suspends: NpgsqlCommand.ExecuteReader ... | AsyncStateMachineBox<TStateMachine> ... | about 150-300 B per box; about 600-1,000 B per two-trip save, about 300-500 B per one-trip save | per-save | Every commit with at least one message; network read does not complete synchronously (normal case) ... | third-party | none directly; totals only: OutboxWriterPerformanceContractTests pin per-message growth ... | e2e 4-18 B/msg |
| WN-07 | NpgsqlArrayWriteBuffer.cs:94 | Npgsql's array converter creates a write-state object for each array parameter at bind time ... | Npgsql ArrayConverter write state object per array parameter | about 56-100 B each; about 200-600 B per save | per-save | Array writer (Array and array-onetrip), every commit | third-party | none | e2e 2-8 B/msg |
| WN-04 | NpgsqlOutboxUnitOfWorkProvider.cs:57 | NpgsqlDataSource.OpenConnectionAsync creates a new NpgsqlConnection object for every unit of work ... | Npgsql.NpgsqlConnection (finalizable type) | about 176 B | per-save | Every unit of work, all writer modes | third-party | none | e2e 1-5 B/msg |
| WN-23 | NpgsqlOutboxNotifier.cs:153 | Each NOTIFY round executes the reused NpgsqlDataSourceCommand. | AsyncStateMachineBox x2-3 | about 400-700 B per round | per-wake | One NOTIFY round per coalesced burst of commits | third-party | none | no |
| WN-17 | NpgsqlPreparation.cs:19 | The first time each statement shape runs on a physical connection ... | Npgsql PreparedStatement, name string, async boxes | about 0.5-1 KB per shape per connection | per-connection | New physical connection (pool growth, Connection Lifetime expiry, idle pruning, broken connection) | third-party | none | no |

12 more hot-path entries of this area are in `inventory.json`.

The sampled write path is under 100 B per produced message on every arm: the per-save Npgsql boxes (WN-01, WN-07, WN-04)
divided over 100 messages, plus the growth of the payload writer (WN-16). Each figure rests on a few dozen samples at most, so
the trace cannot rank the writers; the BenchmarkDotNet writer comparisons should.

The payload writer grows with JSON as well as with MessagePack. The earlier version reported growth only for MessagePack and
called the difference unexplained. It came from the classifier: for JSON, the harness's generated
`BenchmarkEventSerializeHandler` sits between the writer and the library on the stack, so those stacks were counted as
harness work. With the full stack, the growth appears in 6 samples on rabbit (diagnostic), 14 on its repeat, 8 on rabbit-copy and 13 on
amqp10-rerun, with arrays up to 1 MiB, against 19 on rabbit-msgpack. The stacks show that new arrays are allocated while the
writer grows. They do not show why the shared pool had none to give. The larger static items (WN-12, WN-R02, WN-11) apply only to units over 1,024 or 4,096 messages
or to a unit of work built without `NpgsqlOutbox`, which no arm exercised. Binding a batch to cached insert commands
allocated 0 B in M05, and the per-type serializer choice for the array writer 0 B per unit of 100 in N22.

### 3.3 Serializers

| Id | File:line | What | Type | Bytes (static) | Frequency | Condition | Owner | Pinned by | Measured |
|---|---|---|---|---|---|---|---|---|---|
| SE-07 | MassTransitOutboxPublisher.cs:24 | Every MassTransit publish deserializes the stored row back into the message object, with its strings ... | message object graph (plus a box when the message type is a struct) | Depends on the type, roughly 2x the payload; 16,448 B was measured for an 8 KiB decode | per-message | MassTransit publisher only, every format: JSON, MessagePack, MemoryPack and zstd. No other transport deserializes. | third-party | none | no |
| SE-01 | SystemTextJsonOutboxSerializer.cs:103 | System.Text.Json allocates its own array of write-stack frames on every call that serializes a nested object, collection or dictionary member of the message. | WriteStackFrame[] (4 frames) | 312 B (the array doubles beyond about 5 levels of nesting) | per-message | JSON codec, a message type with any member that an object ... | runtime | none (SerializerAllocationTests uses FlatEvent on purpose to avoid it) | micro: 312 B per call |
| SE-08 | SystemTextJsonOutboxSerializer.cs:90 | While it reads a JSON row, System.Text.Json allocates read-stack frames and per-object state for constructor binding. | ReadStackFrame[]; ArgumentState and Arguments<...> or boxed constructor arguments; BitArray | Unknown: several hundred bytes for the frame array, about 100-200 B per object built through a constructor ... | per-message | JSON rows on the MassTransit publisher, the only Deserialize caller in the repository ... | runtime | none | no |
| SE-06 | SystemTextJsonOutboxSerializer.cs:134 | A new Utf8JsonWriter is created when the thread's parked writer is missing or belongs to another serializer instance, and Return then drops the other instance's writer. | Utf8JsonWriter | 136 B | per-message | Happens once per thread on its first JSON serialize ... | library-code | none (benchmark NewIdeaBenchmarks N09 ThreadSlotAlternating measures it; no test) | no |
| SE-R02 | MassTransitOutboxPublisher.cs:41 | Every publish allocates a new MessageIdPipe. | MessageIdPipe; string; Activity | about 64 B for the pipe; about 136 B for a 55-character traceparent string ... | per-message | MassTransit publisher only. The pipe is allocated for every message ... | library-code | none | no |
| SE-R01 | SystemTextJsonOutboxSerializer.cs:103 | System.Text.Json calls GetEnumerator through the interface for a message member declared as IEnumerable<T> ... | boxed List<T>.Enumerator, array enumerator or Dictionary enumerator | about 32-56 B per interface-typed collection member (not measured) | per-message | JSON codec, a message type with a collection member declared by interface ... | runtime | none (SerializerAllocationTests uses a flat type) | no |
| SE-02 | SystemTextJsonOutboxSerializer.cs:95 | The array overloads return a new byte[] that holds the JSON row, and the EF writers store it in OutboxMessageEntity.Content. | byte[] | 24 B + row length rounded up to 8 (for example 608 B for a 579 B row) | per-message | EF writers with the JSON codec (EFCoreOutboxUnitOfWork.cs:44, OutboxSaveChangesInterceptor.cs:280) ... | runtime | SerializerAllocationTests.ArrayOverloads_AllocateOnlyTheRow("Json") | micro: 456 B = 24 + 425 B row; 0 B to a reused IBufferWriter |
| SE-03 | MemoryPackOutboxSerializer.cs:26 | The array overloads return a new byte[] that holds the MemoryPack row, built by MemoryPack's thread-static linked buffer. | byte[] | 24 B + row length rounded up to 8 | per-message | EF writers with the MemoryPack codec only. The Npgsql writers use the buffer overloads. | third-party | SerializerAllocationTests.ArrayOverloads_AllocateOnlyTheRow("MemoryPack") | micro: 512 B = 24 + 488 B row; 0 B to a buffer writer |
| SE-04 | MessagePackOutboxSerializer.cs:98 | The array overloads copy the row out of the per-thread output buffer into a new byte[]. | byte[] | 24 B + row length rounded up to 8 | per-message | EF writers with the MessagePack codec, with LZ4 on or off. | library-code | SerializerAllocationTests.ArrayOverloads_AllocateOnlyTheRow("MessagePack", "MessagePackNative", "MessagePack+Lz4" ... | micro: 424 / 400 / 400 B (24 + row); 0 B to a buffer writer |
| SE-05 | ZstdDictionaryOutboxSerializer.cs:188 | The array overloads compress into a rented buffer and copy the zstd frame into a new byte[]. | byte[] | 24 B + compressed length rounded up to 8 | per-message | EF writers with the zstd codec (called from :89 and :114) ... | library-code | SerializerAllocationTests.ArrayOverloads_AllocateOnlyTheRow("MemoryPack+Zstd", "MessagePack+Zstd", "MessagePackNative+Zstd" ... | micro: 160 / 168 / 152 B (24 + compressed row); 0 B to a buffer writer |
| SE-12 | MessagePackOutboxSerializer.cs:198 | The span overload copies the stored bytes into a new array before deserializing. | byte[] | 24 B + payload length rounded up to 8 | per-message | Only callers of the span overload reach this: ... | library-code | none | no |
| SE-13 | IOutboxSerializer.cs:35 | The default buffer overload serializes to a new array and then copies it into the writer. | byte[] (plus whatever the custom array overload allocates) | 24 B + row length rounded up to 8 | per-message | Only a custom IOutboxSerializer that does not override this overload ... | library-code | none | no |
| SE-09 | MassTransitOutboxPublisher.cs:41 | MassTransit serializes the deserialized object again into its own envelope and body for each send, so the codec runs twice per message. | MassTransit send context, envelope and body buffer (third-party) | unknown | per-message | MassTransit publisher only. This overlaps the MassTransit transport tracer, which owns the publish internals. | third-party | none | no |
| IW-25/SE-17 | RabbitMqConfirmedChannel.cs:433 | The MassTransit envelope buffer is grow-only per waiter, rounded to a power of two with a 256 B minimum. | byte[] | power of two of at least 256 (+24) | per-connection | Once per waiter per new maximum envelope size. LOH for envelopes over 64 KiB. | library-code | RabbitMqPublisherFastPathTests.WarmWindowDispatch_WithTheMassTransitEnvelope_AllocatesOnlyTheMessageIdPerMessag ... | no |

2 more hot-path entries of this area are in `inventory.json`.

The probe confirms the static trace. The array overloads allocate exactly the returned array, a 24 B header plus the row
padded to 8: JSON flat event 456 B (row 425 B), MemoryPack 512 B, MessagePack 424 B, MessagePack native 400 B,
MessagePack with LZ4 400 B (row 371 B), and with the Zstd dictionary 160, 168 and 152 B (rows 134, 140 and 128 B). Every
codec allocates 0 B when it writes to a reused `IBufferWriter`, which is what the Npgsql writers use. The Zstd and LZ4
zeros exclude pooled and thread-local compressor state and native memory, and are for one event shape and a pre-sized
64 KiB reused writer. System.Text.Json adds 312 B per call for the nested test event (`FormatOrderPlaced`, a type with a
dictionary, an array of records and a nested record) on both paths (1,136 = 824 + 312 to an array, 312 to a buffer
writer). This is inside System.Text.Json for that type shape with reflection metadata, not in the library wrapper, which
allocates 0 B for the flat event. Source-generated metadata was not measured.

### 3.4 Worker loop and wake

| Id | File:line | What | Type | Bytes (static) | Frequency | Condition | Owner | Pinned by | Measured |
|---|---|---|---|---|---|---|---|---|---|
| DL-18 | SharedPoolValueTaskMethodBuilder.cs:99 | The shared-pool builder can hand awaiters only a public Action, not its box. | QueueUserWorkItemCallbackDefaultContext<object> ... | ~32 B or ~40 B | per-message | Methods built with SharedPoolValueTaskMethodBuilder<>, which are the AMQP 1.0 ... | runtime | none (benchmark P07_ResumeCost measures it) | e2e 33 B/msg |
| DL-06 | OutboxDispatchTracing.cs:20 | When the outbox ActivitySource has a listener, every wake starts and stops an outbox.worker.wake span and adds one event to it. | Activity, ActivityTraceId/ActivitySpanId hex strings ... | ~500-800 B (Activity ~250-300 B, trace id 88 B, span id 56 B, event list ~90 B, context ~72 B), plus the listener's own work | per-wake | Only when OutboxInstrumentation.ActivitySource has listeners and the sampler records the span ... | runtime | none | no |
| DL-04 | OutboxPipeline.cs:395 | The first batch of each lane a fan-out starts rents the dispatcher's pooled DispatchAsync box on the same coordinator thread ... | PoolingAsyncValueTaskMethodBuilder<OutboxDispatchResult>.StateMachineBox<OutboxDispatcher.<DispatchAsync>d__N ... | ~400 B per miss (estimate: the state machine hoists about 20 locals and four awaiter types) | per-wake | Same fan-out as DL-03: about ConcurrentBatches - 3 misses per relayed fan-out (first at ConcurrentBatches = 4), count - 2 in RunWaveAsync. | runtime | none | no |
| DL-07 | OutboxBackgroundService.cs:92 | When Debug is enabled for the worker's category, the once-per-drain Debug line formats its message. | string (formatted message) plus logging provider buffers | ~200-400 B per line, provider-dependent | per-wake | Only with LogLevel.Debug enabled for Princz.Outbox.OutboxBackgroundService ... | third-party | none | no |
| DL-05 | OutboxBackgroundService.cs:59 | Each wake runs a chain of pooled async methods whose boxes are rented on the wake's thread and returned on the thread where the drain ends ... | PoolingAsyncValueTaskMethodBuilder StateMachineBox<...> for OutboxNotifier.WaitAsync ... | 128-400 B per miss ... | per-wake | Only on a cache miss, when both the renting thread's t_tlsCache and its core's slot are empty ... | runtime | none (with suspend: false in OutboxWorkerAllocationTests, the cross-thread case never arises) | no |
| DL-03 | OutboxPipeline.cs:359 | A fan-out starts every free lane on the coordinator's thread. | PoolingAsyncValueTaskMethodBuilder.StateMachineBox<Drain.<RunLaneAsync>d__N> | ~176 B per missed box (estimated from the state machine's fields) | per-wake | Relayed drain: a fan-out starts at most ConcurrentBatches - 1 lanes ... | runtime | none ... | no |
| DL-02 | OutboxWakeRelay.cs:36 | With more than one lane, the relay reads the notifier again right after every wake, even while a drain is attached ... | System.Threading.Channels AsyncOperation<byte> (via OutboxNotifier.WaitAsync) | ~96 B | per-wake | ConcurrentBatches > 1 only. After each read the notifier clears _pending ... | runtime | none ... | micro: 93-108 B per 1,024 signals (1 and 4 threads), under 0.1 B per signal |
| DL-01 | OutboxNotifier.cs:30 | When the channel is empty and the token can be canceled, the bounded channel queues a new reader operation instead of reusing its singleton reader. | System.Threading.Channels AsyncOperation<byte> (blocked reader) | ~96 B (P08 measured 97.7-101 B per warm wake; field layout not checked on .NET 10) | per-wake | Every worker wait that finds no wake pending ... | runtime | OutboxWorkerAllocationTests.WarmWakeAndDrain_StaysWithinTheCancelableWaitBudget ... | e2e 1-6 B/msg |
| DL-10 | OutboxBackgroundService.cs:185 | The backlog query opens a pooled connection and creates a command and a reader execution on every refresh. | NpgsqlConnection, NpgsqlCommand ... | ~1.5-3 KB (unknown, not measured) | per-period | Same as DL-08, when the Npgsql store is used ... | third-party | none | no |
| DL-11 | OutboxBackgroundService.cs:185 | The pooled refresh method suspends on the query and usually misses the box caches ... | PoolingAsyncValueTaskMethodBuilder.StateMachineBox<<RefreshOldestPendingAgeAsync>d__N> | ~170 B (estimate) | per-period | Each refresh that suspends, which is always the case against a database, and only on a cache miss. | runtime | none | no |
| DL-09/G1-02 | OutboxBackgroundService.cs:182 | CancelAfter on the fresh linked source lazily creates its timer. | TimerQueueTimer | ~96 B | per-period | Same as DL-08, once per refresh. | runtime | none | no |
| DL-08 | OutboxBackgroundService.cs:181 | Each backlog refresh creates a linked token source to bound the query. | Linked1CancellationTokenSource ... | 64 B, plus ~144 B when Npgsql registers on limit.Token | per-period | On each poll tick that comes at least 5 s after the last refresh: ... | runtime | none | no |
| DL-R02 | OutboxInstrumentation.cs:67 | The runtime enumerates an observable gauge's result through IEnumerable<Measurement<T>> ... | enumerator of the compiler-synthesized single-element list ... | ~32-40 B each (estimate) | per-period | Only with a MeterListener, once per gauge per collection interval ... | runtime | none | no |
| DL-12/G1-05 | OutboxInstrumentation.cs:116 | Each refresh that sees a pending row publishes a new record holding the timestamp and the clock. | OutboxInstrumentation.OldestPending (sealed record class) | 32 B | per-period | On each refresh (DL-08) whose store reports an oldest pending row, which is the busy case ... | library-code | none | no |

1 more hot-path entry of this area is in `inventory.json`.

With one concurrent batch the worker loop, the pipeline and the wake code allocate nothing per message. The allocation
tests bound a warm wake and drain to under 128 B per wake, and the default `SaveAndReadNext` to under 24 B per call when the
save suspends (200 B before pooling). The notifier's `SignalNewMessages` during a relayed drain (N27) measured 93, 108 and
1,456 B per operation of 1,024 signals on each of 1, 4 and 16 threads, which is under 0.1 B per signal. These are
occasional allocations on the relay's thread-pool loop, depend on scheduling, are an upper bound for back-to-back
signalling, and the 16-thread value is not reliable on a shared machine. In the end-to-end traces the per-wake items
(DL-01, DL-03, DL-04) appear at 1 to 6 B per message, because the arms were never idle.

### 3.5 Per-batch dispatcher

| Id | File:line | What | Type | Bytes (static) | Frequency | Condition | Owner | Pinned by | Measured |
|---|---|---|---|---|---|---|---|---|---|
| DB-13 | OutboxDispatcher.cs:746 | Per Rejected/Failed message one Error log. | boxed Guid, boxed OutboxPublishStatus, formatted string, provider records (third-party) | about 0.3-1 KB per log with Console or Serilog (estimate) | per-message | Each Rejected/Failed message, both at :746 and :754. | third-party | Allocation tests use NullLogger or a disabled logger. | no |
| DB-03 | OutboxDispatcher.cs:679 | Pooled box per sequential publish on a cache miss. | PoolingAsyncValueTaskMethodBuilder StateMachineBox<PublishAtAsync state machine> | about 150 B (estimate) | per-message | Sequential path: one-message batches (every batch under light load), PublishParallelism = 1 ... | library-code | Not pinned for asynchronous publishers ... | no |
| DB-06 | TraceParentUtf8.cs:35 | Each valid traceparent on a row is parsed into an ActivityContext. | string (trace id hex, 32 chars) + string (span id hex, 16 chars) | 144 B (88 + 56) | per-message | Any ActivityListener on Princz.Outbox (an all-sources APM listener counts) and the row has a 55-byte traceparent ... | library-code | OutboxDispatcherAllocationTests.WarmTracedDispatch_ReusesTheListOfLinks ... | micro: about 208 B per traced row (144 B ids + 64 B link node) |
| DB-07 | OutboxDispatcher.cs:356 | Activity.Create copies each link into a linked-list node. | DiagNode<ActivityLink> | 64 B | per-message | Any listener that returns PropagationData or higher for the batch span and the batch has linked rows ... | runtime | WarmTracedDispatch_ReusesTheListOfLinks (100 links: 21,512 B = 100 x 208 B + about 712 B fixed). | micro: included in the 208 B per traced row |
| DB-11 | OutboxDispatcher.cs:377 | Benchmark-only local timings: a Guid[] of the batch ids as a custom property ... | Guid[], Dictionary<string, object>, boxed Int64 | 1,624 B per 100 ids + about 200 B dictionary + 24 B per phase | per-batch | Only when the outbox.capture_local_timings tag is true, which only benchmarks/Outbox.EndToEnd/DispatchTrace.cs:56 sets. | library-code | none | no |
| DB-08 | OutboxDispatcher.cs:356 | Fixed objects of one recorded batch span: the Activity, its own trace id and span id strings ... | Activity, string x2, DiagLinkedList x2, TagsLinkedList ... | about 712 B per batch (measured remainder 21,512 - 100 x 208); itemised estimates add up to 700-980 B | per-batch | Recorded span (AllData): the full set, about 712 B measured ... | runtime | WarmTracedDispatch_ReusesTheListOfLinks (total bound only). | micro: 856 B per batch untraced; 21,688 B per traced batch of 100 |
| DB-R01 | OutboxDispatcher.cs:356 | A batch span that an OpenTelemetry sampler drops is still created ... | Activity, string x2, DiagLinkedList<ActivityLink> ... | about 450-550 B per batch plus 64 B per linked row (estimate) | per-batch | OpenTelemetry tracing subscribed to Princz.Outbox with a sampler that drops the batch ... | third-party | None ... | no |
| DB-02 | OutboxDispatcher.cs:420 | Pooled box of the window loop on a cache miss. | PoolingAsyncValueTaskMethodBuilder StateMachineBox<PublishInWindowAsync state machine> | about 150-250 B (estimate) | per-batch | Default path (batch count > 1, PublishParallelism > 1, BatchPublish off) when WaitAsync suspends ... | library-code | Same window test, < 512 B per batch in total. | micro: 0 B per batch |
| DB-04 | OutboxDispatcher.cs:454 | Pooled box of the batch-publish wrapper on a cache miss. | PoolingAsyncValueTaskMethodBuilder StateMachineBox<PublishBatchAsync state machine> | about 150-200 B (estimate) | per-batch | BatchPublish on, batch count > 1, the batch publisher completes asynchronously ... | library-code | OutboxDispatcherDetailTests.WarmBatchPathDispatch_AllocatesNothing ... | no |
| DB-24 | OutboxMessageBatch.cs:53 | Stores that copy messages into a batch (custom and test stores, not Npgsql, which leases a reusable pooled batch) create a new batch object per read ... | OutboxMessageBatch | 72 B | per-batch | A custom IOutboxStore that uses CopyFrom. | library-code | OutboxMessageBatchTests.CopyFrom_Warm_AllocatesOnlyTheBatchObject (<= 88 B). | micro: 72 B per copy |
| DB-23 | OutboxMessageBatch.cs:133 | When a batch ends while a send still holds its payload, EndPayload hands the slab to the hold. | OutboxPayloadHold (+ byte[] slab on a pool miss) | about 32-40 B (+ slab size on a miss) | per-batch | Zero-copy publishing (RabbitMQ classic) with a hold outstanding at batch end. Otherwise the hold and slab are reused. | library-code | ReusedBatch_EndedWithNoHold_ReusesItsSlabAndItsHold and ReusedBatch_EndedWithAHoldOutstanding_* ... | no |
| DB-01 | OutboxDispatcher.cs:72 | The pooled state-machine box of DispatchAsync is allocated when the pool's per-thread and per-core cache slots are both ... | PoolingAsyncValueTaskMethodBuilder StateMachineBox<DispatchAsync state machine> | about 400-500 B (estimated from the number of lifted locals and awaiters; not measured) | per-batch | Only when an await really suspends (store read, async publish path, save) and the cache misses ... | library-code | OutboxDispatcherWindowTests.WarmWindowDispatch_OfPublishesFinishingOnTheThreadPool_AllocatesNothingPerMessage bounds all box misses together at < 512 B per batch; WarmDispatch_OfAnEmptyBatch_AllocatesNothing covers only a synchronous store ... | e2e 1-2 B/msg; micro: 0 B per batch |
| DB-10 | OutboxDispatchTracing.cs:20 | A short outbox.worker.wake span per wake, with one phase event. | Activity + trace id and span id strings + events list + DiagNode<ActivityEvent> + ExecutionContext | about 450-550 B (estimate) | per-wake | A listener on Princz.Outbox. Recorded: Activity, two id strings, events list and node ... | library-code | none | no |
| DB-R02 | OutboxLogger.cs:28 | A Warning log for every batch that met an outage, enabled at the default log level ... | formatted string and provider records (third-party) | about 0.4-1 KB per log with Console or Serilog ... | per-poll | Each dispatch attempt whose result has PublisherUnavailable, for as long as the broker is down. | third-party | none | no |

8 more hot-path entries of this area are in `inventory.json`.

The dispatcher's own code allocates nothing per batch when the store and the publisher complete synchronously: the probe
measured 0 B per batch of 100 at publish parallelism 1 and 16, with and without a host token, and 0 B for an empty batch,
with a stub store that returns the same batch object and a publisher that completes synchronously. Asynchronous publishes
are covered only by a test bound (under 512 B per batch). Store and broker client allocations are excluded there and come
from the end-to-end traces. The current time-limit handling costs 0 B per batch against 464 B for the old fresh sources
(BatchTimeLimitBenchmark).

With an `ActivityListener` that records every span (`AllDataAndRecorded`, no exporter) the batch span costs 856 B per
batch, plus about 208 B per row that carries a traceparent: 21,688 B for a traced batch of 100, (21,688 - 856) / 100 = 208 B
per row. Per message this rises as the batch empties: about 1,064 B at a batch of 1, about 209 B at 1,000. Only the batch of
100 was measured, and the test bound of 23,500 B confirms only that total. These bytes are runtime `Activity` and link
objects; a sampler that drops the span or a real OpenTelemetry SDK was not measured, and because the link list is built
before `StartActivity`, a dropping sampler may still pay the 144 B parse per row (DB-06). That order is needed: samplers
decide on the links, so they cannot be added after sampling. `OutboxMessageBatch.CopyFrom`,
used by stores that copy rows, costs 72 B per copy for 10 or 100 rows.

### 3.6 Npgsql store

| Id | File:line | What | Type | Bytes (static) | Frequency | Condition | Owner | Pinned by | Measured |
|---|---|---|---|---|---|---|---|---|---|
| ST-01 | NpgsqlOutboxStore.cs:235 | Npgsql allocates three async boxes (ColumnStream ReadLong, ReadAsyncLong, ReadWithTimeoutAsync) each time a payload read at ReadExactlyAsync has to wait for the socket ... | AsyncStateMachineBox<int, NpgsqlReadBuffer.ColumnStream.<ReadAsync>g__ReadLong> ... | about 120-200 B per box, about 3 boxes per buffer refill; measured about 85-100 B per message in the e2e runs | per-row | only refills that suspend; scales with bytes read ... | third-party | none (OutboxDatabase benchmarks with MemoryDiagnoser measure ReadMessagesAsync but assert nothing) | e2e 1-103 B/msg |
| ST-06 | NpgsqlOutboxStore.cs:233 | Under SequentialAccess the synchronous GetStream ... | ManualResetEventSlim + SocketAsyncContext receive operation (+ lazily a Monitor lock object) | about 48 B + about 100 B | per-row | only rows whose column header (or a fixed-size column after the content) straddles a read-buffer boundary; a fraction of buffer refills | third-party | none | e2e 1 B/msg |
| ST-10 | NpgsqlOutboxReadBatch.cs:74 | The save batch's ExecuteNonQueryAsync allocates Npgsql's ExecuteNonQuery box, its inner ExecuteReader box ... | AsyncStateMachineBox<int, NpgsqlCommand.<ExecuteNonQuery>d__110> ... | about 150 + 250 + 150 B | per-batch | every non-chained save, all layouts and completion modes; partitioned tables and DeleteInline marks add one statement each | third-party | none | e2e 1-10 B/msg |
| ST-13 | NpgsqlOutboxStore.cs:162 | The store's PoolingAsyncValueTaskMethodBuilder methods ... | StateMachineBox<IOutboxReadBatch, <ReadBatchAsync>d__48> ... | about 150-300 B each, roughly 100-300 B per batch in total by the kafka and dekaf samples | per-batch | a miss whenever the box is rented on a thread or core whose one-slot cache is empty ... | runtime | none | e2e 4-7 B/msg |
| ST-07 | NpgsqlOutboxStore.cs:203 | Each non-empty read creates a new NpgsqlOutboxReadBatch; the chained save creates one more at NpgsqlOutboxReadBatch.cs:150. | Princz.Outbox.Persistence.Npgsql.NpgsqlOutboxReadBatch | 80 B (6 references, lane, state, 3 bools) | per-batch | every batch with at least one row; empty reads return EmptyOutboxReadBatch.Instance | library-code | none | e2e 1-3 B/msg |
| ST-11 | NpgsqlOutboxReadBatch.cs:74 | Npgsql's array converter allocates a WriteState while sizing an array parameter ... | Npgsql.Internal.Converters.PgArrayConverter+WriteState | about 40-56 B (plus a pooled ArrayPool rent of per-element sizes) | per-batch | every save with outcomes; sample rate is consistent with about one per save ... | third-party | none | e2e 1 B/msg |
| ST-05 | NpgsqlOutboxStore.cs:180 | Npgsql's NextResult and ReadMessageLong suspend and allocate boxes while ExecuteReader starts the read. All 67 samples in the ten arms have ExecuteReader on the stack; disposing the reader is a possible further source without a sample. | AsyncStateMachineBox<bool, NpgsqlDataReader.<NextResult>d__52> ... | about 150 B each | per-poll | when the first response has not arrived yet | third-party | none | e2e 3-13 B/msg |
| ST-08 | NpgsqlOutboxReadBatch.cs:249 | Ending an uncommitted transaction sends ROLLBACK ... | AsyncStateMachineBox<VoidTaskResult ... | about 150 B per box, object[] about 32 B, boxed Int32 24 B; about 500-550 B in total | per-poll | empty reads (both stores) and uncommitted batches; a committed save disposes the transaction synchronously | third-party | none | e2e 1-6 B/msg |
| ST-02 | NpgsqlOutboxStore.cs:41 | Every pooled-store read, empty or not, gets a new NpgsqlConnection object from the data source ... | Npgsql.NpgsqlConnection | about 150-200 B (unknown exactly; DbConnection/Component base plus about 15 reference fields) | per-poll | NpgsqlPooledOutboxStore (the default OutboxDispatchConnections.Pooled) and the EF Core registration ... | third-party | none | e2e 2-7 B/msg |
| ST-04 | NpgsqlOutboxStore.cs:180 | The claim's ExecuteReaderAsync always waits for the server, so Npgsql's ExecuteReader allocates its state-machine box, which is also the returned Task. | AsyncStateMachineBox<NpgsqlDataReader, NpgsqlCommand.<ExecuteReader>d__122> | about 200-300 B (large state machine) | per-poll | always, empty reads included | third-party | none | e2e 1-8 B/msg |
| ST-09 | NpgsqlOutboxReadBatch.cs:263 | The pooled store ends every empty read in an un-awaited async Task method, which suspends on the rollback and allocates its state-machine box. | AsyncStateMachineBox<VoidTaskResult, NpgsqlOutboxReadBatch.<EndInBackgroundAsync>d__40> | about 140 B | per-poll | NpgsqlPooledOutboxStore only (EndsEmptyReadsInBackground), empty reads only; called at NpgsqlOutboxStore.cs:207 | library-code | none | e2e 1-2 B/msg |
| ST-03 | NpgsqlOutboxStore.cs:174 | NpgsqlConnection.BeginTransaction allocates a compiler closure on every call, although it completes synchronously and reuses the connector's NpgsqlTransaction. | Npgsql.NpgsqlConnection+<>c__DisplayClass167_0 | unknown, about 24-40 B | per-poll | always, both stores; also every chained claim reuses the transaction object and does not call it | third-party | none | e2e 1 B/msg |
| ST-R03 | NpgsqlLaneOutboxStore.cs:53 | When no idle lane exists the store builds a new Lane with its own NpgsqlOutboxReadCommand and NpgsqlOutboxSaveCommand ... | NpgsqlLaneOutboxStore+Lane + NpgsqlOutboxReadCommand ... | unknown, about 2-4 KB plus the prepare round trips | per-connection | lane store only: first use of each lane, after a broken connection drops all idle lanes ... | library-code | none | no |
| ST-R04 | NpgsqlOutboxStore.cs:445 | Each retention run opens a connection and builds three new NpgsqlCommand objects with two to four new NpgsqlParameter<T> each ... | NpgsqlConnection + NpgsqlCommand x3 + NpgsqlParameterCollection x3 ... | unknown, about 3-5 KB per run plus about 400-600 B per delete round trip | per-period | OutboxCleanupService, every CleanupInterval (default 5 minutes, OutboxOptions.cs:18) ... | library-code | none | no |

11 more hot-path entries of this area are in `inventory.json`.

The store costs under 5 B per message from library-owned objects (ST-07, 80 B per batch, and pooled-box misses). Its
measured cost is Npgsql: the read-buffer refill boxes on the claim (ST-01) at 73 to 97 B per message at 8 KB rows, 89 to
103 B at 4 KB, and about 1 B at 512 B, because only refills that have to wait for the socket allocate. The per-batch and
per-poll Npgsql items (ST-02 to ST-13) were sampled at 1 to 13 B per message each at batch 100. These figures hold only for
full batches of 100 that all succeed: a save also binds a mark array and four retry arrays when there are such outcomes, and
each nonempty array parameter has its own `WriteState` (ST-11). An empty poll with the pooled
store is estimated at about 1.25 KB, almost all Npgsql; it was not measurable because no arm was idle.

### 3.7 Interop wire formats

| Id | File:line | What | Type | Bytes (static) | Frequency | Condition | Owner | Pinned by | Measured |
|---|---|---|---|---|---|---|---|---|---|
| IW-18 | MassTransitOutboxPublisher.cs:37 | Every traced message starts a source-less parent Activity. | Activity + ActivitySpanId hex string + 2 ExecutionContext/AsyncLocal value maps | about 400-500 (Activity ~250-300, span string 56, two contexts ~2 x 64) | per-message | Row has a valid traceparent, unconditionally. The code comment says the activity matters only when MassTransit's own source has a listener. | runtime | none | no |
| IW-09 | Amqp10Messages.cs:86 | A delayed message gets its own MessageAnnotations, with a Map and a boxed long delivery time, instead of the cached per-type annotations. | MessageAnnotations + Map + arrays + boxed long | about 260 | per-message | DeliveryDelayForType set for the type (deliverAt not null) | library-code | none | no |
| IW-03 | Amqp10Messages.cs:92 | Every traced AMQP 1.0 message gets a new ApplicationProperties section, which wraps an AMQPNetLite Map ... | AMQPNetLite ApplicationProperties + Map + int[3] + Entry[3] | about 230-260 | per-message | Line 92: row has a traceparent, with or without a wire format. Line 106: ... | library-code | No test. Amqp10MessageBenchmark.Build ... | no |
| IW-08 | Amqp10Messages.cs:106 | When a message carries four or more application properties, the Map's dictionary grows from 3 to 7 buckets for every message, because the section is new each time. | int[7] + Entry[7] (resize) | about 240 | per-message | Only a merged format (for example MassTransit RawJson plus Wolverine native) on a traced row: ... | third-party | none | no |
| IW-07 | Amqp10Messages.cs:79 | Per message: the AMQPNetLite Message, the Data body section with its ByteBuffer over the slab (line 139), and the RabbitMQ.AMQP.Client AmqpMessage wrapper (line 109). | Message + Data + ByteBuffer + AmqpMessage | about 180-200 (Message ~75, Data ~35, ByteBuffer ~48, AmqpMessage ~28) | per-message | Every message. Wire-independent. | library-code | Amqp10MessageBenchmark.Build (920 B total) | no |
| IW-01 | TraceParentUtf8.cs:35 | Every valid traceparent parse builds an ActivityContext through ActivityTraceId.CreateFromUtf8String and ActivitySpanId.CreateFromUtf8String ... | 2 x string (32-char trace id, 16-char span id) | 144 (88 + 56) | per-message | Row carries a valid version-00 traceparent. Call site 1: ... | runtime | OutboxDispatcherAllocationTests.WarmTracedDispatch_ReusesTheListOfLinks ... | no |
| IW-04/AM-11 | Amqp10Messages.cs:91 | The stored UTF-8 traceparent is turned into a 55-character string for the application property and the wire trace headers. | string (55 chars) | 136 | per-message | Row has a traceparent. Reused by the wire headers, so a format adds nothing. | library-code | Amqp10MessageBenchmark.Build (920 B total); I03 | no |
| IW-13 | NatsOutboxPublisher.cs:237 | The stored traceparent becomes a 55-character string for the traceparent header and any wire trace header. | string (55 chars) | 136 | per-message | Row has a traceparent | library-code | I06 (328 B, both arms) | no |
| IW-R03 | WolverineOutboxPublisher.cs:46 | When the token can be canceled and the send has not completed, pending.WaitAsync(ct) allocates one cancellation promise per message. | Task WaitAsync promise | 104 (the code comment's N23 figure) | per-message | ct.CanBeCanceled and the send is still pending, which is the normal dispatcher case. | library-code | none | micro: 104 B above the 88 B floor |
| IW-R04 | OutboxDispatcher.cs:356 | The batch Activity itself, with its new trace id and span id hex strings ... | Activity + 2 id strings (plus tags and events when IsAllDataRequested) | about 400-500 | per-batch | Outbox ActivitySource has a listener that samples the batch span. | runtime | OutboxDispatcherAllocationTests.WarmTracedDispatch_ReusesTheListOfLinks ... | no |
| IW-R05 | NatsOutboxPublisher.cs:205 | A new NatsHeaders is created whenever the reuse queue is empty ... | NatsHeaders + dictionary buckets and entries | about 300-600 per instance | per-connection | Once per concurrent-send high-water mark; not per message when warm. | library-code | I06 measures a warm instance only (per the tracer). | no |
| IW-23 | KafkaDekafDelivery.cs:23 | Headers is created with capacity 6. | Header[] growth (struct Header) | about 400 (Header[12]) | per-connection | Wire format with 3 headers on a row with both correlation id and traceparent ... | library-code | None. I05 measures 0 B for both arms on a warm instance. | no |
| IW-25/SE-17 | RabbitMqConfirmedChannel.cs:433 | The MassTransit envelope buffer is grow-only per waiter, rounded to a power of two with a 256 B minimum. | byte[] | power of two of at least 256 (+24) | per-connection | Once per waiter per new maximum envelope size. LOH for envelopes over 64 KiB. | library-code | RabbitMqPublisherFastPathTests.WarmWindowDispatch_WithTheMassTransitEnvelope_AllocatesOnlyTheMessageIdPerMessag ... | no |
| IW-24 | RabbitMqConfirmedChannel.cs:426 | Each confirm waiter lazily creates its header Dictionary, with capacity 1 at line 426 or 4 at line 449. | Dictionary<string, object?> + int[] + Entry[] | about 216 at creation; about 248 for the resize | per-connection | Once per waiter. Waiters are pooled in _free, bounded by the in-flight window. | library-code | RabbitMqPublisherFastPathTests.WarmWindowDispatch_WithAWolverineNativeFormat_AllocatesOnlyTheMessageIdPerMessage pins the reus ... | no |

17 more hot-path entries of this area are in `inventory.json`.

Wire selection itself allocates nothing. Header and property building per message is: RabbitMQ 0.9.1 96 B for the message
id plus 96 B with a correlation id; NATS 328 B for a row with a traceparent and a correlation id (I06, `NatsHeaders`
content, the same with the Wolverine format); Confluent and Dekaf 0 B in library code (I04, I05, MassTransit rider headers
included); AMQP 1.0 792 to 920 B (section 3.9, the same with the Wolverine format in I03). I02 measured 98,304 B per 1,024
messages, which is 96 B per message, the message-id string, and the Wolverine format adds nothing. MassTransit envelope
writing at 256 B and 4 KB allocated 0 B (I01).

### 3.8 RabbitMQ 0.9.1

| Id | File:line | What | Type | Bytes (static) | Frequency | Condition | Owner | Pinned by | Measured |
|---|---|---|---|---|---|---|---|---|---|
| RQ-08 | RabbitMqConfirmedChannel.cs:148 | Under write backpressure each publish allocates several objects in the client: ... | AsyncStateMachineBox (non-pooled, x2-3) + BoundedChannel VoidAsyncOperationWithData | ~600-900 combined (estimate) | per-message | Only while the 128-frame BoundedChannel<OutgoingFrame> is full or the socket send does not complete synchronously ... | third-party | none | no |
| RQ-16 | RabbitMqConfirmedChannel.cs:88 | Each publish rents a frame buffer of method, header and body bytes from ArrayPool<byte>.Shared on the publishing thread ... | byte[] (pool miss only) | ~1048 for a 512 B body (1 KB bucket) | per-message | Only when the shared pool has no array of that bucket in the per-core partitions: ... | third-party | none | no |
| RQ-11 | RabbitMqConfirmedChannel.cs:88 | With an ActivityListener on the client's publisher source, every publish starts an Activity with tags and injects context into the headers. | Activity + tag storage (+ header strings) | ~400-600 (estimate) | per-message | Only when RabbitMQ.Client's ActivitySource has listeners ... | third-party | none | no |
| RQ-06 | RabbitMqConfirmedChannel.cs:101 | A contended SemaphoreSlim.WaitAsync(ct) on the per-channel send lock allocates a TaskNode, an async box and a Task.WaitAsync cancellation promise. | SemaphoreSlim.TaskNode + AsyncStateMachineBox + CancellationPromise | ~376 (measured, N26) | per-message | Window path: only when TrySend's Wait(0) fails because another thread is inside the lock on the same channel ... | runtime | none | no |
| RQ-07 | RabbitMqConfirmedChannel.cs:96 | These methods use the BCL PoolingAsyncValueTaskMethodBuilder. | PoolingAsyncValueTaskMethodBuilder StateMachineBox | ~150-350 per miss (estimate, depends on the state machine) | per-message | Window slow path: the channel SendAsync or FinishSendAsync box plus the EndSendAsync box stay rented for the whole confirm wait ... | runtime | none (no allocation test covers the batch path) | no |
| RQ-02 | RabbitMqConfirmedChannel.cs:415 | Rows with a correlation id get a second 36-character Guid string for BasicProperties.CorrelationId. | string | 96 | per-message | Only when OutboxStoredMessage.CorrelationId is set. The string escapes into BasicProperties. | library-code | none (the fast-path allocation tests set no correlation id) | no |
| RQ-01 | RabbitMqConfirmedChannel.cs:409 | Every armed send formats the message id into a new 36-character string for BasicProperties.MessageId. | string | 96 | per-message | Always, on both the window path and the batch path ... | library-code | RabbitMqPublisherFastPathTests.WarmWindowDispatch_AllocatesOnlyTheMessageIdPerMessage ... | e2e 54-98 B/msg; micro: under 96 B per message |
| RQ-04 | RabbitMqConfirmedChannel.cs:52 | Each basic.ack frame from the broker allocates a BasicAckEventArgs, because our BasicAcksAsync handler is subscribed. | object (BasicAckEventArgs: CancellationToken + ulong + bool) | 40 | per-message | One per ack frame, so at most one per message. Fewer when the broker acks with multiple=true ... | third-party | none | e2e 23-30 B/msg |
| IW-16/RQ-09 | RabbitMqConfirmedChannel.cs:424 | A traceparent of any length other than 55 bytes gets a new exact-length byte[] per message. | byte[] | 24 + length (rounded to 8) | per-message | Row traceparent not 55 bytes (non-version-00 or with a trailer), which is rare | library-code | None. The WolverineNative fast-path test pins only the 55-byte reuse. | no |
| RQ-12 | OutboxMessageBatch.cs:285 | File is Princz.Outbox/Outbox/Storage/OutboxMessageBatch.cs (StrictLease.Retain). | object (Owner) | 24 | per-message | Only with the zero-copy option (off by default) and strict leases ... | library-code | none | no |
| RQ-03 | RabbitMqConfirmedChannel.cs:88 | RabbitMQ.Client 7.3.0-beta.0 allocates a PublisherConfirmationInfo on every BasicPublishAsync when confirms are on, even with tracking off, where it is never awaited. | object (Channel.PublisherConfirmationInfo: TaskCompletionSource ref + ulong) | 32 | per-message | Whenever publisherConfirmationsEnabled is true, which Options (:66) always sets ... | third-party | none (the allocation tests use a fake channel and exclude the client) | e2e 16-37 B/msg |
| RQ-R05 | RabbitMqOutboxPublisher.cs:623 | For a custom format (1000 and above) with no fixed ContentType and no wire format ... | string (depends on the serializer) | unknown | per-message | Only custom formats; known formats return constants from OutboxContentTypes.ContentType before the serializer is asked ... | library-code | none | no |
| RQ-05 | RabbitMqConfirmedChannel.cs:66 | When the client's receive loop runs out of buffered frames, it awaits InboundFrame.ReadFromPipeAsync ... | AsyncStateMachineBox<ReadFromPipeAsync> (non-pooled async ValueTask) | ~200-260 (estimate) | per-wake | On each idle-to-data transition of the receive socket ... | third-party | none | no |
| RQ-13 | RabbitMqConfirmedChannel.cs:66 | Each channel creation allocates a CreateChannelOptions and four event-handler delegates (:52-55). | objects, delegates | ~300 B ours + several KB client (estimate) | per-connection | Startup and every channel replacement after a close. | library-code | none | no |

1 more hot-path entry of this area is in `inventory.json`.

The library's own per-message cost is the 36-character message id string (RQ-01, 96 B by code), which the client API
requires as a string; the fast-path tests pin it under 100 x 96 + 1,024 B per window batch of 100. The measurement put it at
54 to 98 B per message, below 96 B in three of four usable arms. The code allocates it unconditionally, and a shortfall of up to
44% over about 60 samples per arm shows the bias of the sampled figures (section 1.5). The only arm near 96 B is rabbit-b512, whose payload is 512 B. The client adds its `PublisherConfirmationInfo` (RQ-03, 16 to
37 B measured) and one `BasicAckEventArgs` per ack frame (RQ-04, 23 to 30 B measured). RQ-01 is the allocation that the traces
show under `RabbitMqConfirmedChannel+ConfirmWaiter.Arm`; it is not an additional cost. The waiter array, channel slot and capped
free list allocate 0 B (M03, M13, M12). Back-pressure, contention and pool-miss items (RQ-06 to RQ-08, RQ-16) did not show in
the traces.

### 3.9 AMQP 1.0

| Id | File:line | What | Type | Bytes (static) | Frequency | Condition | Owner | Pinned by | Measured |
|---|---|---|---|---|---|---|---|---|---|
| AM-18 | RabbitMqAmqp10OutboxPublisher.cs:570 | The encode buffer. | Amqp.ByteBuffer + byte[] | 48 B + (body + 256) B; about 824 B at a 512 B body with Header, MessageAnnotations and Properties; +64 B per extra section | per-message | Always. It scales with the payload. | third-party | Amqp10MessageBenchmark.BuildAndEncode approximates it ... | probe, as the sender encodes: 8,584 B at 8,192 B and 904 B at 512 B, including AM-22; micro, with the growing public `Encode()`: 1,376 B (Text) and 1,456 B (Uuid) at 512 B, 66,400 B at 64 KB |
| AM-22 | RabbitMqAmqp10OutboxPublisher.cs:570 | Each Symbol encoded calls Encoding.UTF8.GetBytes(value) into a new array: the x-basic-type annotation key ... | byte[] per symbol encode | 80 B default; +48 B per extra symbol | per-message | Always (two symbols at minimum). | third-party | none | probe: 80 B for both default symbols (2 x 40 B) |
| AM-08 | Amqp10Messages.cs:86 | Own MessageAnnotations map with boxed long delivery time; the '+64 B of encode buffer' part is wrong. | MessageAnnotations + Map internals + boxed long + KeyCollection + symbol byte[] | about 352 B (280 B map graph incl. boxed long + 24 B KeyCollection at encode + 48 B symbol bytes); no extra encode buffer | per-message | Only for types with DeliveryDelayForType configured (DeliverAt non-null) ... | library-code | Amqp10MessagesTests.Create_WithADeliveryTime_GivesTheMessageItsOwnAnnotations... | no |
| AM-24 | RabbitMqAmqp10OutboxPublisher.cs:419 | Per disposition frame: frame ByteBuffer + byte[], Dispose, Accepted, List<Delivery> ... | ByteBuffer + byte[] + Dispose + Accepted + List + object[] + Task<int> | about 350 B per frame as listed, plus AM-R01 | per-message | Per frame. One frame can settle a range of deliveries ... | third-party | none | no |
| AM-19 | RabbitMqAmqp10OutboxPublisher.cs:570 | new Delivery { Message, Buffer, OnOutcome, UserToken, Settled, Tag, ... } per send, and a 4-byte delivery tag array from GetDeliveryTag. | Amqp.Delivery + byte[4] | about 144 B (112 + 32) | per-message | Always. | third-party | none | e2e 215 B/msg |
| AM-20 | RabbitMqAmqp10OutboxPublisher.cs:570 | Each transfer frame creates new Transfer(), a command buffer ... | Amqp.Framing.Transfer + ByteBuffer + byte[128] + WrappedByteBuffer | about 328 B per frame (72 + 200 + 56) | per-message | Once per message when it fits in one frame (normal case). Messages larger than the max frame size pay this per frame. | third-party | none | e2e 58 B/msg |
| AM-23 | RabbitMqAmqp10OutboxPublisher.cs:570 | When the transport writer is idle, a send starts a write burst: new List<ByteBuffer>() 32 ... | List + arrays + SocketTaskCompletionSource<int> + Task<int> | about 240 B per write burst | per-message | Per burst. Worst case once per message at low concurrency; amortized over many messages under load ... | third-party | none | e2e 51 B/msg |
| AM-03 | Amqp10Messages.cs:59 | new Properties { ContentType, Subject, CreationTime, ContentEncoding, MessageId... } for every message ... | Amqp.Framing.Properties | 136 B | per-message | Always. | library-code | Amqp10MessagesTests.Create_ForMessagesOfOneType_SharesTheHeaderTheAnnotationsAndTheContentType asserts NotSame(Properties). Amqp10MessageBenchmark.Build reports 920 B text / 792 B uuid ... | probe: 432 B for the whole message construction, untraced, text id; micro, with traceparent and correlation id: 920 / 792 B per message for the whole Amqp10Messages.Create set |
| AM-15 | RabbitMqAmqp10OutboxPublisher.cs:570 | The local function OutcomeCallback captures this, message, stopwatch and publishResultTcs ... | closure display class + delegate | about 112 B (48 + 64) | per-message | Always. | third-party | none | e2e 37 B/msg |
| AM-01 | RabbitMqAmqp10OutboxPublisher.cs:419 | pending.WaitAsync(ct) creates a Task.CancellationPromise<PublishResult> for every send ... | CancellationPromise<PublishResult> ... | 104 B | per-message | Every send that reaches the await. WaitAsync returns the same task without allocating only when the token cannot be canceled or the task has already completed ... | runtime | No byte-level pin ... | e2e 24 B/msg |
| AM-09 | Amqp10Messages.cs:139 | new Data { Buffer = new ByteBuffer(segment.Array, offset, count, count) } wraps the row's bytes without copying them. | Amqp.Framing.Data + Amqp.ByteBuffer | 88 B (40 + 48) | per-message | Always (array-backed content, the normal case). | library-code | Amqp10MessageBenchmark.Build | e2e 33 B/msg |
| AM-07 | Amqp10Messages.cs:79 | new Message { Header = DurableHeader (shared), Properties, MessageAnnotations, BodySection } per row. | Amqp.Message | 88 B | per-message | Always. | library-code | Amqp10MessagesTests (shared Header and annotations asserted Same) | e2e 22 B/msg |
| AM-16 | RabbitMqAmqp10OutboxPublisher.cs:570 | Each publish creates a TaskCompletionSource<PublishResult> (RunContinuationsAsynchronously) and its Task. | TaskCompletionSource<PublishResult> + Task<PublishResult> | 96 B (24 + 72) | per-message | Always. | third-party | none | e2e 26 B/msg |
| AM-04 | Amqp10Messages.cs:76 | properties.MessageId = message.Id.ToString("D") creates a 36-char string per message. | string (36 chars) | 96 B | per-message | IdFormat = Text, or any row with a registered wire format (line 69 forces text ids when wire is not null). | library-code | Amqp10MessageBenchmark (Text vs Uuid: Build 920 B vs 792 B) | e2e 16 B/msg |
| AM-21 | RabbitMqAmqp10OutboxPublisher.cs:570 | An unguarded Trace.WriteLine(TraceLevel.Frame, "SEND (ch={0}) {1} payload {2}", channel, transfer, payloadSize) boxes the ushort channel and the int payload size at the call site ... | boxed ushort + boxed int (params object[] avoided by fixed-arity overload, if present) | 48 B (2 x 24), more if a params array is used | per-message | Every transfer frame. | third-party | none | e2e 12 B/msg |
| AM-14 | Amqp10Messages.cs:109 | new AmqpMessage(native) wraps the native message for the RabbitMQ.AMQP.Client IPublisher API. | RabbitMQ.AMQP.Client.Impl.AmqpMessage | 24 B | per-message | Always. | library-code | Amqp10MessageBenchmark.Build | e2e 5 B/msg |

13 more hot-path entries of this area are in `inventory.json`.

The client side is the largest per-message cost on any default transport path, and nearly all of it is one array that holds
the encoded message. A probe called the library's `Amqp10Messages.Create` and the encode overload that the client's sender
uses, `Message.Encode(null, 40)`, with the harness's default options (text id, JSON, no traceparent or correlation id). The
last five rounds agreed exactly (`review/calibration.txt`):

| Body | Build the message | Encode it | Together | Encoded array object | Two default symbols |
|---|---|---|---|---|---|
| 512 B | 432 | 904 | 1,336 | 776 | 80 |
| 8,192 B | 432 | 8,584 | 9,016 | 8,456 | 80 |

Encoding costs the body plus 392 B in both cases. At 8,192 B the array leaves 128 B for everything else in the call,
including both symbols. The trace had put 1.1 to 1.3 KB under `Encoder.WriteSymbol` (AM-22) and about 0.4 KB under
`Properties.WriteField`. Every sampled object there is 40 B, so those figures came from the weight of the ticks and not from
the objects, and the earlier statement of 1.4 to 2.4 KB of fixed client overhead is withdrawn. The probe does not cover link
delivery state (AM-19), callbacks, cancellation, frames or acknowledgements, and the 512 B arm (7,893 B per message for the
whole process) cannot isolate them by subtraction. The analysis files also list `Amqp.Session.OnDispose` at about 80 B per
message as third-party with no caller; that it is publisher-side outcome handling is an inference from the frame names and
was not verified.

The library's message objects (AM-03, AM-04, AM-07, AM-09, AM-14) are the 432 B of the build column. `Amqp10MessageBenchmark.Build` measured 792 B (UUID id) to 920 B (text id) for a row with a traceparent and a
correlation id, the same at 512 B and 64 KiB. `BuildAndEncode` measured
2,296 and 2,248 B at 512 B and 67,320 and 67,272 B at 64 KiB, but it calls the public `Message.Encode()`, which starts
with a 128 B buffer and grows it, so it overstates the client's own encode (the probe above measured 904 B
where this benchmark gives 1,376 B for a message with a traceparent and a correlation id). The cached type property
(AmqpTypeNameBenchmark) costs 0 B; the uncached form cost 0 or 32 B depending on the type id.

### 3.10 Kafka (Confluent and Dekaf)

| Id | File:line | What | Type | Bytes (static) | Frequency | Condition | Owner | Pinned by | Measured |
|---|---|---|---|---|---|---|---|---|---|
| KF-02 | KafkaDelivery.cs:70 | For every delivery report, Confluent builds six managed objects on the poll thread before our handler runs: ... | DeliveryReport<Null,Null>, Error, Message<Null,Null> ... | About 310-400 B per report, as six objects of 32-72 B each. Sizes are estimated from field lists and not measured. | per-message | Every delivery report (success or failure) ... | third-party | none | e2e 271 B/msg |
| KF-03 | KafkaOutboxPublisher.cs:396 | Confluent's marshalHeaders encodes every header key to a new UTF-8 byte[] on every Produce call. | byte[] per header (Encoding.UTF8.GetBytes(header.Key)) | 32-40 B per header. The three base headers (message-id, type, content-type) cost 112 B ... | per-message | Every Produce call, including each retry after queue-full ... | third-party | none | e2e 130 B/msg |
| KF-R02 | KafkaDekafOutboxPublisher.cs:349 | When Dekaf's FireAsync does not complete synchronously ... | PoolingAsyncValueTaskMethodBuilder StateMachineBox<AppendedAsync> on a cache miss ... | About 100-150 B per miss (estimated), Dekaf part not sized | per-message | BatchPublish on or isolated retry, and the client's hand-over is pending (back-pressure or first send to a topic). | runtime | none | no |
| KF-05 | KafkaDelivery.cs:70 | Confluent reads each native rd_kafka_message with Marshal.PtrToStructure<T>, which on CoreCLR goes through the object-returning overload and boxes the struct. | boxed Confluent.Kafka.Impl.rd_kafka_message | About 88 B (a 72 B struct plus the object header) | per-message | Every delivery report on the poll thread. Whether .NET 10 removes the box for a blittable struct was not verified. | runtime | none | e2e 87 B/msg |
| KF-04 | KafkaOutboxPublisher.cs:396 | Producer.Produce(TopicPartition, Message, Action) wraps our cached handler in a new TypedDeliveryHandlerShim_Action on every call. | Confluent.Kafka.Producer`2+TypedDeliveryHandlerShim_Action (fields Topic, Key, Value, Handler) | 48 B | per-message | Every Produce call, including queue-full retries ... | third-party | none | e2e 62 B/msg |
| KF-06 | KafkaDelivery.cs:22 | On the default window path ... | QueueUserWorkItemCallbackDefaultContext<object?> | 32 B | per-message | Applies with BatchPublish false, count > 1 and PublishParallelism > 1 ... | runtime | none | no |
| KF-07 | KafkaDekafOutboxPublisher.cs:256 | Awaiting Dekaf's ProduceAsync from a SharedPoolValueTaskMethodBuilder method registers box.MoveNextAction as a plain Action ... | QueueUserWorkItemCallbackDefaultContext<object?> | 32 B | per-message | Every single-message publish that suspends at `await pending` ... | runtime | none | no |
| KF-01 | KafkaDelivery.cs:201 | The Confluent publisher copies each payload into a new exact-length byte[] whenever the length differs from both arrays the publishing thread keeps. | byte[] (GC.AllocateUninitializedArray<byte>) | 24 B plus the payload length rounded up to 8 (536 B at 512 B). Payloads of about 84,976 B or more go to the LOH. | per-message | Allocates when the length matches neither the thread's last array ... | library-code | KafkaMessageScratchTests ... | micro: 1,020 / 1,217 / 8,396 B per message; 0 B for identical lengths |
| IW-26/KF-R01 | KafkaDelivery.cs:181 | The per-thread traceparent array is replaced whenever the traceparent length differs from the last one on that thread. | byte[] | 24 + length | per-message | Rows alternate traceparent lengths (rare; version-00 is always 55) | library-code | None. I04 measures 0 B with a constant length. | no |
| KF-16 | KafkaOutboxPublisher.cs:396 | Confluent's produceva marshals the topic name to a native ANSI string on every Produce call and frees it afterwards. This is native memory, not GC heap. | native heap (Marshal.StringToHGlobalAnsi / FreeHGlobal) | Topic length + 1 B of native memory, plus a malloc/free pair | per-message | Every Produce call. It does not count toward GC allocation and is listed for completeness ... | third-party | none | no |
| KF-17 | KafkaDekafOutboxPublisher.cs:253 | With Dekaf's ActivitySource listened to, or its operation-scoped metrics enabled, every awaited produce leaves the allocation-free fast path. | ProducerMessage + Activity and tags (diagnostics listener) ... | Several hundred B per message (not sized) | per-message | Only when a listener subscribes to Dekaf's ActivitySource ... | third-party | none | no |
| KF-08 | KafkaDekafOutboxPublisher.cs:354 | The Dekaf batch path calls Producer.FlushAsync each time the in-flight window is full or all records are sent, and each flush runs Dekaf's async flush machinery. | Dekaf FlushAtCheckpointAsync/WaitForFlushCheckpointAsync AsyncValueTaskMethodBuilder boxes ... | Estimated 0.5-1 KB per flush | per-batch | Only with BatchPublish true. A batch of 100 at PublishParallelism 16 has about 7 flushes when acks of a flushed group arrive together ... | third-party | none | no |
| KF-09 | KafkaOutboxPublisher.cs:305 | A cache miss allocates one StateMachineBox only; the MoveNextAction delegate is never materialised on these paths. | PoolingAsyncValueTaskMethodBuilder StateMachineBox<TStateMachine> ... | About 250-350 B per miss (box only) | per-batch | BatchPublish true. A miss happens when the thread that suspends has no cached box and the per-core slot is empty ... | runtime | none | no |

On the dispatch path the library-attributable figure was 342 B per message for Confluent and 153 B for Dekaf. The
Confluent 342 B are the header key arrays (KF-03, 130 B, from `marshalHeaders` called by `TryProduce`), the delivery
handler shim (KF-04, 62 B) and the store items. Another 359 B per message came from Confluent's poll thread with no
library caller: the delivery report objects (KF-02, 271 B) and the boxed native message (KF-05, 87 B). The reports exist
only because the library passes a delivery handler, so the Confluent dispatch cost is about 700 B per message against
Dekaf's 153 B. The Dekaf hand-over result allocates 0 B (M24).

The payload copy (KF-01) did not show in the traces, because the harness's payloads have one length. N24 measured it per
1,024 messages with the shipped arm (Alternate): 0 for fixed lengths and for two alternating lengths, 110,048 B for bursts
(107 B per message), 194,480 B for a skewed mix (190 B), 1,044,888 B for jitter between 900 and 1,100 B (1,020 B per message),
1,246,696 B for rotating lengths (1,217 B) and 8,597,504 B for large varying lengths (8,396 B). That is one new payload array
(payload plus 24 B) for nearly every message whenever consecutive lengths differ and match neither kept array. For real
variable-length payloads this is the largest in-process per-message cost the library itself causes, and it grows with
payload size. `KafkaClientMessageBenchmark` measured 0 B because it repeats the same length every message. The inbox
difference on the Kafka arms is in section 3.12.

### 3.11 NATS JetStream, MassTransit and Wolverine

NATS JetStream:

| Id | File:line | What | Type | Bytes (static) | Frequency | Condition | Owner | Pinned by | Measured |
|---|---|---|---|---|---|---|---|---|---|
| TO-18 | NatsOutboxPublisher.cs:210 | With an ActivityListener on the NATS.Net source the client starts request and send activities, adds tags and writes its own traceparent header per request. | Activity (x2-3), tag storage, strings | about 1-2 KB (estimate) | per-message | only with tracing on for the NATS.Net source | third-party | none | no |
| TO-11 | NatsOutboxPublisher.cs:210 | The client's RequestAsync state machine suspends until the PubAck arrives and allocates its box. | AsyncStateMachineBox<<RequestAsync>d__146> (or a pooled StateMachineBox on a cache miss) | about 900 B per message, sampled (docs/performance/protopromise-step0-results-2026-12-07.md:80) | per-message | always (Direct reply mode, the default) | third-party | none | sampled, no valid value |
| TO-13 | NatsOutboxPublisher.cs:210 | Each request creates a reply task with a TaskCompletionSource ... | ReplyTask<PubAckResponse> + TaskCompletionSource + Task + string (reply subject) + dictionary node | about 300-400 B (estimate: ~100-150 ReplyTask, 24 TCS, 64 Task, ~96 subject, ~48 node) | per-message | always (Direct reply mode) | third-party | none | sampled, no valid value |
| TO-14 | NatsOutboxPublisher.cs:210 | The reply timeout (AckTimeout or RequestTimeout) is a Task.WaitAsync with a finite timeout and the cancelable publish token ... | Task.CancellationPromise<VoidTaskResult> + TimerQueueTimer ... | 104 B + about 96 B | per-message | always; the timer exists because _replyOpts always sets a finite Timeout | third-party | none | sampled, no valid value |
| TO-03 | NatsOutboxPublisher.cs:237 | The stored UTF-8 traceparent is decoded into a 55-character string for the traceparent header (also used by TraceParent wire headers). | string | 136 B | per-message | only for rows enqueued under a recorded Activity (non-empty TraceParent) ... | library-code | none for bytes (NatsOutboxPublisherTests.cs:163 asserts the value) | no |
| M-03 | (third-party) NATS.Client.Core ReplyTask<T>.SetResult -> ... | For some replies NATS builds the message through NatsRawSerializer -> NatsUtf8PrimitivesSerializer ... | NATS.Client.Core.NatsDeserializeException + NatsException ... | not measured per message | per-message | consumer acknowledgements with DoubleAck (reproduced, section 3.11) | third-party | none | broker probe: one caught exception per double acknowledgement |
| TO-10 | NatsPubAckReader.cs:28 | A successful PubAck that the fast check rejects ... | PubAckResponse + stream string (+ domain string) | about 100-150 B (estimate) | per-message | rare: only when the stream value has HasValueSequence or ValueIsEscaped, or the name is non-ASCII ... | library-code | NatsOutboxPublisherTests.PubAckReader_SharesOnlyAStoredAck ... | no |
| TO-12 | NatsOutboxPublisher.cs:210 | The client's reply wait is a second async method that suspends per request and allocates its box. | AsyncStateMachineBox<<GetResultAsync>d__18> | about 310 B per message, sampled (protopromise-step0-results-2026-12-07.md:80) | per-message | always (Direct reply mode) | third-party | none | sampled, no valid value |
| TO-16 | NatsOutboxPublisher.cs:210 | The read loop probably decodes the subject of each inbound MSG (here the PubAck's reply inbox subject) into a string before routing it to the reply task. | string | about 96-104 B (35-40 characters) | per-message | each PubAck received, if 3.3.2 still decodes subjects with Encoding.GetString ... | third-party | none | no |
| TO-02 | NatsOutboxPublisher.cs:236 | A stored correlation id is formatted as a 36-character string for the correlation-id header. | string | 96 B | per-message | only for rows that stored a CorrelationId | library-code | none for bytes (NatsOutboxPublisherTests.cs:164 asserts the value) | no |
| TO-17 | NatsOutboxPublisher.cs:210 | When the client's write lock is held or a flush is pending ... | async box + SemaphoreSlim.TaskNode (+ CancellationPromise/timer or linked CTS) | about 300-600 B (estimate) | per-message | only under write contention or back-pressure (other batches or threads writing, slow socket) ... | third-party | none | sampled, no valid value |
| TO-01 | NatsOutboxPublisher.cs:235 | The row id is formatted as a 36-character string for the Nats-Msg-Id header (it is also the value of a RowId wire header). | string | 96 B | per-message | always; it escapes into NatsHeaders, so .NET 10 escape analysis cannot remove it | library-code | none for bytes ... | sampled, no valid value |
| TO-15 | NatsOutboxPublisher.cs:210 | Completing the reply TCS, which runs continuations asynchronously, queues its WaitAsync promise to the thread pool through a small work-item wrapper. | Task.CompletionActionInvoker | 32 B | per-message | always, if the 3.3.2 reply path is the TCS plus WaitAsync described in the protopromise review | third-party | none | no |
| TO-06 | NatsOutboxPublisher.cs:130 | The batch method suspends at its first await on a send and rents a box from the runtime's pooling builder, which keeps one box per thread and one per core. | StateMachineBox<<PublishBatchAsync>d__N> (PoolingAsyncValueTaskMethodBuilder) | about 150-250 B (estimate) | per-batch | only with OutboxOptions.BatchPublish on (OutboxDispatcher.cs:34) ... | library-code | none | no |

The trace shows the header strings of the library (TO-01, 96 B by code) and, for each publish, the NATS client's request and
reply: `RequestAsync` (TO-11), `ReplyTask.GetResultAsync` (TO-12), `CreateReplyTask` (TO-13) and `PublishStateMachineAsync`
(TO-17). The acknowledgement reply of each publish is parsed in the NATS read loop with no library frame on the stack, so it
lands in "third-party, no caller", partly mixed with the test consumer's own work.

No figure per message is given for these items. The database counts were taken 69.8 s apart, while the trace covered 58.8 s
and the counter 60 s, so the numerator and the denominator do not describe the same messages. The earlier version derived 1.7
to 2.4 KB per publish from a partial correction, and used the payload decode estimate to check the counts. Both steps are
withdrawn, because the decode estimate is biased too (section 1.3).

The same stacks show `NatsDeserializeException` and `NatsException` objects (M-03). The source was reproduced with a separate
broker probe: with `DoubleAck` off, 32 deliveries raised no such exception; with it on, 32 deliveries raised 32, all while
receiving and acknowledging and none while publishing (`review/nats.txt`). NATS.Net 3.3.2 reads the reply to a double
acknowledgement as `object`, its serializer throws for that type, and the client catches the exception. The library's
publisher is not involved, because it passes `NatsPubAckReader.Default` (`NatsOutboxPublisher.cs:211`). A fix belongs in the
client. Confirmed acknowledgements should stay on. How many of the traced exceptions came from this request, and their bytes
per message, are not known.

MassTransit:

| Id | File:line | What | Type | Bytes (static) | Frequency | Condition | Owner | Pinned by | Measured |
|---|---|---|---|---|---|---|---|---|---|
| TO-21 | MassTransitOutboxPublisher.cs:24 | The stored payload is deserialized into a new message object graph, because MassTransit publishes objects and serializes them again into its envelope. | the message type's object graph ... | depends on the message type (for example 100-500 B for a small record) | per-message | always | library-code | none | no |
| TO-20 | MassTransitOutboxPublisher.cs:20 | The publish always suspends on MassTransit's confirm and rents its box from the runtime's pooling builder ... | StateMachineBox<<PublishAsync>d__N> (PoolingAsyncValueTaskMethodBuilder<OutboxPublishResult>) | about 250-300 B (estimate; holds the 88-96 B OutboxStoredMessage copy and a 72 B ManualResetValueTaskSourceCore) | per-message | on a runtime cache miss; with PublishParallelism 16 a large share of publishes (NATS averaged 155 B/msg on the same builder before #35) | library-code | none | no |
| TO-25 | MassTransitOutboxPublisher.cs:37 | A parent Activity is created and started for the stored trace; Start generates a W3C span id string. | Activity + string (span id) | about 200 B + 56 B | per-message | only rows with a stored, valid traceparent; escapes into AsyncLocal, so not stack-allocatable | library-code | MassTransitOutboxPublisherTests.TheConsumer_SeesTheStoredTraceAsItsParent ... | no |
| TO-23 | MassTransitOutboxPublisher.cs:34 | A valid stored traceparent is decoded into a 55-character string for the MT-Activity-Id header. | string | 136 B | per-message | only rows with a stored, valid traceparent | library-code | MassTransitOutboxPublisherTests.TheConsumer_SeesTheStoredTraceAsItsParent ... | no |
| TO-24 | TraceParentUtf8.cs:35 | ActivityTraceId.CreateFromUtf8String and ActivitySpanId.CreateFromUtf8String each store their id as a lowercase hex string ... | string (32 chars) + string (16 chars) | 88 B + 56 B | per-message | only rows with a stored, valid traceparent (the same helper is also reached from the dispatcher's batch span, outside this area) | runtime | TraceParentUtf8Tests (Princz.Outbox.Test) pin parsing results, not bytes | no |
| TO-26 | MassTransitOutboxPublisher.cs:40 | Activity.Start sets Activity.Current and Dispose sets it back ... | ExecutionContext + AsyncLocalValueMap (x2) (+ IAsyncLocal[]) | about 72 B for Start (40 B context + 32 B one-element map, larger maps when other AsyncLocals flow) and 0 to about 72 B for Stop ... | per-message | only when TO-25 creates the Activity | runtime | none | no |
| TO-22 | MassTransitOutboxPublisher.cs:41 | A pipe object carrying the row id, correlation id and traceparent is created for each publish. | MassTransitOutboxPublisher.MessageIdPipe | 64 B | per-message | always; escapes into MassTransit, so not stack-allocatable | library-code | none for bytes (MassTransitOutboxPublisherTests check the message id and trace) | no |
| TO-27 | MassTransitOutboxPublisher.cs:41 | MassTransit's publish pipeline builds a send context with a header dictionary, ids ... | PublishPipeAdapter, send context, DictionarySendHeaders ... | unknown; several KB per publish (estimate) | per-message | always | third-party | none | no |

Wolverine:

| Id | File:line | What | Type | Bytes (static) | Frequency | Condition | Owner | Pinned by | Measured |
|---|---|---|---|---|---|---|---|---|---|
| TO-29 | WolverineOutboxPublisher.cs:22 | The publish suspends on the confirmed inline send and rents its box from the runtime's pooling builder, which misses for most of a 16-message window. | StateMachineBox<<PublishAsync>d__N> (PoolingAsyncValueTaskMethodBuilder<OutboxPublishResult>) | about 280-320 B (estimate) | per-message | on a runtime cache miss; frequent at PublishParallelism 16 | library-code | none | no |
| TO-33 | WolverineOutboxPublisher.cs:71 | A stored traceparent is decoded into a string that RestoreStoredParent puts on the envelope as ParentId. | string | 136 B | per-message | only rows with a stored traceparent | library-code | none for bytes (WolverineOutboxPublisherTests.cs:107 area checks the parent header) | no |
| TO-34 | WolverineOutboxPublisher.cs:46 | A pending send is awaited through Task.WaitAsync(ct), which creates a cancellation promise ... | Task.CancellationPromise<VoidTaskResult> | 104 B | per-message | when ct can be canceled (always under the dispatcher's publish token) and the send has not completed synchronously ... | library-code | none for bytes (N23_WolverineSendWait benchmark measures it) ... | micro: 192 B vs 88 B floor = 104 B library |
| TO-32 | WolverineOutboxPublisher.cs:67 | A stored correlation id is formatted as a string for Envelope.CorrelationId. | string | 96 B | per-message | only rows with a CorrelationId | library-code | none for bytes ... | no |
| TO-31 | WolverineOutboxPublisher.cs:74 | The envelope callback captures the row id and correlation string, so each send allocates a closure and an Action<Envelope>. | closure (<>c__DisplayClass) + Action<Envelope> | 40 B + 64 B | per-message | always; escapes into Wolverine, so not stack-allocatable | library-code | WolverineSendMetadataTests.ACallbackInvokedAfterTheNextSendStarted_StillStampsItsOwnId ... | no |
| TO-30 | WolverineOutboxPublisher.cs:74 | The stored payload is copied into a new array because Wolverine's raw send takes a byte[] and keeps it after a canceled wait. | byte[] | 24 B + payload length (536 B at 512 B) | per-message | always; arrays of 85,000 B or more go to the LOH | library-code | none | no |
| TO-38 | WolverineOutboxPublisher.cs:74 | Wolverine builds an Envelope with its header dictionary, header strings ... | Envelope + Dictionary<string,string?> + strings + BasicProperties ... | unknown; several KB per send (estimate) | per-message | always | third-party | none | no |

Neither publisher ran end to end. The only measurement is N23: the shipped wait for a Wolverine send costs 104 B per pending
send on top of an 88 B floor that the benchmark's own `TaskCompletionSource` allocates (192 B against 88 B); the rejected
`WhenAny` design costs 312 B (400 B against 88 B). The Wolverine payload copy (TO-30, payload plus 24 B) and the MassTransit
deserialized message (SE-07, TO-21, about twice the payload; 16,448 B for an 8 KiB decode is an earlier estimate in
`inventory.json`, not measured in this session) are required by
those APIs (section 4).

### 3.12 Inbox

| Id | File:line | What | Type | Bytes (static) | Frequency | Condition | Owner | Pinned by | Measured |
|---|---|---|---|---|---|---|---|---|---|
| IN-R01 | EFCoreInboxServiceCollectionExtensions.cs:25 | The shared-context registration resolves the scoped OutboxDbContext whenever IInboxRepository is resolved ... | OutboxDbContext and its EF internals ... | unknown (KBs without context pooling) | per-message | AddInboxServices() with a DI scope per delivery ... | third-party | none | not exercised; the sampled 41,097 B/msg belongs to IN-38 (line 44) |
| IN-36 | EFCoreInboxRepository.cs:30 | An EF duplicate disposes its transaction inline (line 30, groups at line 53). | EF + Npgsql rollback boxes | unknown (~400-700 B) | per-message | only for duplicates on the EF repository | third-party | none | no |
| IN-34 | EFCoreInboxRepository.cs:118 | EF's RelationalTransaction.CommitAsync logs through diagnostics, awaits Npgsql's commit (IN-21's boxes) and clears the transaction, with its own async boxes. | EF async boxes + Npgsql Commit boxes | unknown (~500 B+) | per-message | EF repository, every committed delivery or group | third-party | none | no |
| IN-50 | NpgsqlInboxInsert.cs:46 | With an ActivityListener sampling Npgsql's ActivitySource, Npgsql starts an Activity per command, with tags ... | Activity + tag nodes + 2 x (ExecutionContext + AsyncLocalValueMap) | unknown (~500 B-1 KB) | per-message | only with tracing on for Npgsql (for example OpenTelemetry AddNpgsql); also the lock-wait commands | third-party | none | no |
| IN-20 | NpgsqlInboxInsert.cs:46 | ExecuteReaderAsync suspends on the round trip. | Npgsql async state-machine boxes ... | ~400-550 B | per-message | every insert (per group at line 156) | third-party | InboxProcessingTests.NpgsqlRepository_WarmDelivery_StaysUnderItsAllocationBound (total only) | e2e 368-627 B/msg; 204 on rabbit-ef |
| IN-45 | NpgsqlInboxRepository.cs:21 | When every pooled connection is busy, OpenConnectionAsync waits on Npgsql's idle-connector channel. | Npgsql open boxes + channel AsyncOperation + CancellationTokenSource/TimerQueueTimer | unknown (~300-600 B) | per-message | More concurrent deliveries than Maximum Pool Size. Background duplicate rollbacks (IN-17) keep connections busy a little longer. | third-party | none | no |
| IN-31 | EFCoreInboxRepository.cs:71 | EF's ExecuteAsync<TState> extension wraps the operation in its own async lambda ... | EF closure + Func + async lambda box + ExecuteImplementationAsync box | unknown (~300-500 B) | per-message | only with EnableRetryOnFailure | third-party | none | no |
| IN-22 | NpgsqlInboxRepository.cs:93 | Disposing a duplicate's open transaction rolls it back. | Npgsql Rollback and ExecuteInternalCommand state-machine boxes (Task) | ~300-400 B | per-message | only for duplicates (and on the failure path at lines 39 and 71) | third-party | none | no |
| IN-26 | NpgsqlInboxInsert.cs:75 | With a lock-wait timeout, each claim builds an unpooled, unprepared NpgsqlCommand to read lock_timeout. | NpgsqlCommand (+ parameter collection, batch-command list) ... | ~350 B command + 24 B box + ~400-600 B Npgsql execution | per-message | Only when a lock-wait timeout is configured ... | library-code | none | no |
| IN-14 | InboxProcessor.cs:101 | Each attempt opens the OutboxMessageId logging scope. | boxed LogValues<Guid> + LoggerFactoryScopeProvider.Scope ... | ~160-500 B (40 box + 48 node + 48 aggregate (+32 array) + 2 x (40 + 32..128 map)); ~300 B typical | per-message | Per attempt (more than one with an EF retrying strategy) ... | third-party | none for bytes ... | no |
| IN-21 | NpgsqlInboxRepository.cs:117 | NpgsqlTransaction.CommitAsync is an async Task that awaits Npgsql's internal command execution. | Npgsql Commit and ExecuteInternalCommand state-machine boxes (Task) | ~300-400 B | per-message | every committed delivery or group | third-party | InboxProcessingTests.NpgsqlRepository_WarmDelivery_StaysUnderItsAllocationBound (total only) | e2e 164-271 B/msg |
| IN-18 | InboxProcessor.cs:99 | The pooled async methods rent their box from a cache holding one box per thread and one per core. | PoolingAsyncValueTaskMethodBuilder(<T>).StateMachineBox<TStateMachine> | ~130-240 B per miss (DisposeAsync ~130, TryInsertAsync ~210, BeginProcessingAsync ~230, AttemptAsync ~240) | per-message | Probabilistic: only on a cache miss, that is when more deliveries are in flight than cached boxes or continuations hop threads ... | runtime | InboxProcessingTests.NpgsqlRepository_WarmDelivery_StaysUnderItsAllocationBound would catch a lost attribute on two of the repository methods, but maybe not one (300 B headroom). Nothing pins AttemptAsync ... | e2e 32-752 B/msg |
| IN-19 | NpgsqlInboxRepository.cs:21 | NpgsqlDataSource.OpenConnectionAsync creates a new NpgsqlConnection object per call (also line 53 for groups). | NpgsqlConnection | ~180 B | per-message | always (first delivery and duplicate) | third-party | InboxProcessingTests.NpgsqlRepository_WarmDelivery_StaysUnderItsAllocationBound (total only) | e2e 75-178 B/msg |
| IN-15 | NpgsqlInboxRepository.cs:27 | A claimed delivery (line 27) or group (line 60) gets a new ProcessingSession that holds the connection, the transaction and the new ids. | NpgsqlInboxRepository.ProcessingSession | 48 B (3 references + 2 bools) | per-message | first delivery or a group with at least one new id; not for duplicates | library-code | InboxProcessingTests.NpgsqlRepository_WarmDelivery_StaysUnderItsAllocationBound ... | e2e 22-57 B/msg |
| M-01 | NpgsqlInboxRepository.cs:25 | connection.BeginTransactionAsync allocates Npgsql's BeginTransaction closure on every delivery ... | Npgsql.NpgsqlConnection+<>c__DisplayClass167_0 | about 24-40 B; sampled 20-55 B per consumed message | per-message | Npgsql inbox repository, every first delivery and every duplicate | third-party | none | e2e 20-55 B/msg |
| IN-33 | EFCoreInboxRepository.cs:112 | The terminal SaveChangesAsync runs even when nothing is tracked: change detection, the save pipeline and interceptors ... | EF SaveChanges internals (entry lists, command batches, async boxes) | unknown (small with nothing tracked; tens of KB with tracked entities) | per-save | EF repository, every committed delivery or group | third-party | none | e2e 10,524 B per consumed message with one harness entity tracked (section 2.1) |
| IN-02 | NpgsqlInboxInsert.cs:155 | Each group claim builds a HashSet<Guid> sized for the whole group to collect the claimed ids. | HashSet<Guid> + int[] buckets + HashSet<Guid>.Entry[] (24 B per entry) | 64 + align8(24 + 4p) + (24 + 24p) B, where p = HashHelpers.GetPrime(n): 592 B for n=16 (p=17), 3,112 B for n=100 (p=107) | per-batch | Every group claim, including a group where every id is a duplicate (that set is then dropped). No resize: rows <= n distinct ids. | library-code | none | no |
| IN-03 | InboxBatchConsumer.cs:40 | The handler copies NewMessageIds into a new HashSet<Guid> so it can remove each id once. | HashSet<Guid> + int[] + HashSet<Guid>.Entry[] (clones) | As IN-02 when every id is new: 592 B for 16, 3,112 B for 100 ... | per-batch | Each attempt in which at least one id is new (the handler runs) | library-code | none | no |
| IN-07 | InboxBatchConsumer.cs:29 | Builds the Guid[] of message ids that ProcessBatchAsync and the uuid[] parameter take. | Guid[] | 24 + 16n B (280 B for 16, 1,624 B for 100) | per-batch | always | library-code | none | no |
| IN-23 | NpgsqlInboxInsert.cs:156 | Binding the uuid[] parameter (set at line 151) may make Npgsql's array converter allocate a write state per execution. With fixed-size uuid elements it may need none. | Npgsql array converter write state | unknown (0-500 B) | per-batch | every group claim | third-party | none | no |

27 more hot-path entries of this area are in `inventory.json`.

The Npgsql inbox at batch 1 was sampled at 806 to 1,292 B per consumed message on the RabbitMQ and AMQP 1.0 arms and at
1,732 to 1,757 B on Kafka and Dekaf. Every predicted per-message item appears in each of the nine Npgsql-inbox arms; the
ranges here are from the six usable ones: the
insert's Npgsql boxes (IN-20, 368 to 627 B), the commit boxes (IN-21, 164 to 271 B), the per-delivery `NpgsqlConnection`
(IN-19, 75 to 178 B), the `ProcessingSession` (IN-15, 22 to 57 B) and Npgsql's `BeginTransaction` closure (M-01, 20 to
55 B), which the static trace had missed. On rabbit-ef the insert was sampled at 205 B (IN-20); the other
Npgsql work there is counted in the EF groups (IN-32, IN-33 and IN-38). The session and the connection object are kept per delivery on purpose, because pooling an object the caller
holds turns a use after dispose into a write on another delivery's transaction. The Kafka excess is the pooled boxes of
`AttemptAsync` (232 B), `BeginProcessingAsync` (256 B) and `TryInsertAsync` (192 B) missing their caches (IN-18): 737 B against
72 to 139 B on the RabbitMQ arms, which is about 95 to 98% of the difference in library code. One new box of each type is 680 B, so the sampled value
cannot be an exact cost per delivery. The harness starts the deliveries of a Kafka poll together with `Task.WhenAll`
(`Broker.Kafka.cs:211`), and more attempts are then in flight than the one-slot caches hold. Follow-up runs support this. With
the same 4 KB MessagePack payload at 2,000 messages per second the three types were sampled at 746 B on Kafka and 109 B on
RabbitMQ, so neither the codec nor the payload size is the cause. At 300 per second the parallel run had 65 samples of them and the
`--kafka-ordered 1` run had none. The whole process allocated 18,666 B per message in parallel and 17,931 B in order, one run
each. Ordered consumption is not a fix: at 2,000 per second it left 54,350 committed messages waiting for settlement when the
120 s drain limit ended the run. The miss rate was not measured.

The EF inbox with a non-pooled factory builds a DbContext per delivery. On rabbit-ef the trace puts about 41 KB per consumed
message under it, mostly `ResolveService` in EF's internal service provider, `ShouldUseSameServiceProvider`, `WithExplicit` and
`NpgsqlMethodCallTranslatorProvider`. The harness registers `AddDbContextFactory`, the library's `AddInboxServices<TDbContext>`
(`EFCoreInboxServiceCollectionExtensions.cs:44`, IN-38) creates one context per scope, and the host, here the harness
(`Program.cs:615`), creates one scope per delivery.

Two matched runs compared the factories (RabbitMQ, 8 KB JSON, 2,000 offers per second, 140,000 messages, eight consumers):

| Factory | Whole process, B per admitted message | Backlog at the end of the window |
|---|---|---|
| `AddDbContextFactory` | 74,907.33 | 40,658 |
| `AddPooledDbContextFactory` | 31,145.53 | 1,789 |

Pooling saved 43,761.80 B per message, 58.4%. Both runs admitted every offer, with no drops and no duplicate deliveries, and
both failed the 100 ms latency screen. It is one run per setting on a shared host. A pooled context keeps its instance between
deliveries, so it suits only contexts without state that outlives a lease; `options.md` lists the conditions.

The commit through `SaveChangesAsync` (IN-33) was sampled at 10,524 B per consumed message on rabbit-ef, and at 10,470 and
9,255 B in the non-pooled and pooled follow-ups. The end-to-end report had put most of it on the write path per produced
message. The save writes the business row that the harness handler adds to the context (`Persistence.cs:41-46`), so it is the
cost of SaveChanges with one application entity tracked, not of the library's commit alone; on the Npgsql arms the same
business write is classed as harness. An arm with `--inbox ef-raw`, whose business write is plain SQL on the session's
transaction, or with an empty handler would give the library-only commit cost.

The MassTransit consumer and the inbox filter allocate their async state machines per delivery (IN-09 about 136 B, IN-10
about 200 B, estimates); the interfaces return `Task`, so they stay. With a lock-wait timeout each claim builds unpooled
commands to read and restore `lock_timeout` (IN-26, IN-27, about 2.9 to 3.5 KB per claim, estimate). Group inserts
(`InboxBatchConsumer<T>`) were estimated at about 147 B per message for a group of 16 and 101 B for a group of 100; no arm
ran an inbox batch above 1. The inbox consumer id lookup costs 0 B for a repeated type (test and N28); the first lookup per
consumer type cost 0, 200 or 1,392 B in N28's three cases (Control) against 0, 32 and 112 B for the Direct design, once per
consumer type, not per message.

### 3.13 Periodic services

| Id | File:line | What | Type | Bytes (static) | Frequency | Condition | Owner | Pinned by | Measured |
|---|---|---|---|---|---|---|---|---|---|
| PE-27 | OutboxErrorText.cs:67 | A failed retry-lane message keeps its publisher error text. | string | 4,120 B for a truncated 2,048-char text (22 + 2 x 2,048, rounded); Describe ~100-300 B | per-message | per failed message whose text exceeds 2,048 chars or contains NUL/lone surrogates; per publisher exception for Describe | library-code | OutboxDispatcherAllocationTests.WarmDispatch_OfRecurringOutcomesWithoutText_AllocatesNothing ... | no |
| PE-14 | NpgsqlOutboxStore.cs:472 | Each DELETE batch of up to 1,000 rows re-executes the prepared command: ExecuteNonQueryAsync ... | Npgsql internal async state-machine boxes | ~0.3-1 KB per DELETE batch estimated | per-batch | scales with expired rows: at 3,000 msg/s steady state a 5 min run purges ~900,000 processed rows ... | third-party | none | no |
| PE-30 | NpgsqlWalOutboxNotifier.cs:111 | Each replication (re)connect runs EnsurePublicationAsync ... | connections, commands, strings (slot name 112 B), CTS, Task box, PeriodicTimer, options | tens of KB per reconnect (two physical connections, each with about 16 KB of buffers plus connector state) ... | per-connection | startup and after each lost replication connection | library-code | none | no |
| PE-29 | NpgsqlOutboxNotifier.cs:111 | Each (re)connect opens a new NpgsqlConnection, formats `$"LISTEN \"{Channel}\""`, creates the LISTEN and ping commands; a failure adds LogListenFailed and Task.Delay. | NpgsqlConnection, string, NpgsqlCommand x2, DelayPromise + timer | ~1-2 KB per reconnect estimated | per-connection | startup and after each lost LISTEN connection | library-code | none | no |
| PE-17 | OutboxPartitioning.cs:359 | Partition catalog per cleanup run: a closure, delegate and async-lambda box for CatalogAsync ... | closure + Func + async box, SortedDictionary ... | ~2-5 KB per run estimated for ~2 tables x ~10-48 partitions (per partition ~56 B suffix + ~72 B Pair + ~48 B node) | per-period | partitioned mode only, every cleanup run | library-code | none | no |
| PE-07 | OutboxHealthChecksBuilderExtensions.cs:31 | Host-side cost per probe: Task.Run closure, delegate and Task per check; the RunCheckAsync state-machine box ... | framework objects (closures, Task, scope, context, Dictionary, HealthReport) | ~2-4 KB per probe estimated for three checks | per-period | every probe that selects the outbox checks | third-party | none | no |
| PE-22 | OutboxPartitioning.cs:576 | Retiring a partition builds interpolated DDL (DETACH ... CONCURRENTLY, FINALIZE), a partition name string ... | string (DDL, names), closure + Func + async box, NpgsqlCommand + 5 parameters | ~2-3 KB per retired partition estimated | per-period | partitioned mode, only when a partition expires and passes its guard (about once per partition interval) | library-code | none | no |
| PE-19 | OutboxPartitioning.cs:501 | Partition creation check per run: a closure capturing `created` and an async lambda ... | closure + Func + async Task box, NpgsqlCommand + 4 NpgsqlParameter, string, boxed Int32 | ~1.5-2.5 KB per run estimated (2 tables) | per-period | partitioned mode, every cleanup run | library-code | none | no |
| PE-20 | OutboxPartitioning.cs:407 | Each expired partition is guard-checked every run: ... | string x2, NpgsqlCommand + 3 NpgsqlParameter, boxed Boolean | ~1-1.5 KB per candidate per run estimated | per-period | partitioned mode, per expired candidate partition per run | library-code | none | no |
| PE-13 | NpgsqlOutboxStore.cs:445 | Each of the three purge statements per cleanup run builds a new NpgsqlCommand with a new parameter collection and new typed parameters: ... | NpgsqlCommand + NpgsqlParameterCollection + List/array ... | ~0.9-1.4 KB per statement estimated; ~3 KB per run ... | per-period | every cleanup run, independent of how many rows expire | library-code | none | no |
| PE-09 | NpgsqlOutboxStore.cs:304 | Each backlog query opens a connection (new NpgsqlConnection object) ... | NpgsqlConnection, NpgsqlCommand ... | ~0.6-1 KB estimated (connection 150-250 B, command and collection ~300-400 B, execution internals unmeasured) | per-period | each oldest-pending refresh (at most every 5 s) | third-party | none | no |
| PE-21 | OutboxPartitioning.cs:520 | The headroom report per run allocates a closure and Func for CatalogAsync ... | closure + Func, NpgsqlCommand + NpgsqlParameter<string>, string, boxed Guid | ~0.6-0.9 KB per run estimated | per-period | partitioned mode, every cleanup run | library-code | none | no |

17 more hot-path entries of this area are in `inventory.json`.

The retry lane allocates 0 B per message in library code; an idle retry tick costs about 144 B of library objects (the
`EndInBackgroundAsync` box) plus the Npgsql connection and rollback, once per second, which is about 12.4 MB per day of
library objects. A health probe with three checks is estimated at about 616 B of library objects plus 2 to 4 KB in the health
check service. The cleanup purge costs under 1 B per purged row. None of this was measured: the cleanup runs every 5
minutes, the traces lasted 60 s, and no arm was idle.

### 3.14 Gap areas

Backlog sampling on the poll timer (gap-1):

| Id | File:line | What | Type | Bytes (static) | Frequency | Condition | Owner | Pinned by | Measured |
|---|---|---|---|---|---|---|---|---|---|
| G1-R01 | NpgsqlOutboxStore.cs:307 | When the data source has a logger factory and the Npgsql.Command category is at Information ... | formatted log string (about 1.5 KB for 750 UTF-16 chars) ... | unknown, at least 1.5 KB per query when enabled | per-poll | Only when the dispatch data source was built with a logger factory ... | third-party | none | no |
| G1-12 | NpgsqlOutboxStore.cs:307 | With Npgsql tracing on, every backlog query becomes a client span with tags and sets and resets Activity.Current. | Activity + tag nodes + boxed int tags + ExecutionContext/AsyncLocal maps (x2) | unknown, estimated 0.7-1.5 KB | per-poll | Only when an ActivityListener samples the 'Npgsql' ActivitySource ... | third-party | none | no |
| G1-10 | NpgsqlOutboxStore.cs:307 | Npgsql's async methods that wait for the first response suspend and allocate their state-machine boxes; the ExecuteReader box doubles as the returned Task. | AsyncStateMachineBox<...> for NpgsqlCommand.ExecuteReader ... | unknown, estimated 0.4-1 KB in total | per-poll | Every query: the reply is never buffered when the reader starts ... | third-party | none | no |
| G1-R02 | NpgsqlOutboxStore.cs:41 | When no idle connector is free but the pool is at its maximum, the open waits for a returned connector ... | PoolingAsyncValueTaskMethodBuilder<NpgsqlConnection>.StateMachineBox<OpenAsync> ... | unknown, estimated 300-600 B | per-poll | Only when all Maximum Pool Size connectors are in use at the tick ... | library-code | none | no |
| G1-07 | NpgsqlOutboxStore.cs:304 | CreateCommand builds a new NpgsqlCommand with its parameter collection and batch-command list on every query. | NpgsqlCommand + NpgsqlParameterCollection (+ List<NpgsqlParameter>) + List<NpgsqlBatchCommand> | about 350 B (estimate) | per-poll | Every query. Npgsql caches a disposed command on its NpgsqlConnection ... | third-party | none | no |
| G1-04 | NpgsqlOutboxStore.cs:307 | GetBacklogAsync suspends at ExecuteReaderAsync on every query and rents a pooled box, and it allocates one when its caches are empty. | PoolingAsyncValueTaskMethodBuilder<OutboxBacklog>.StateMachineBox<GetBacklogAsync state machine> | about 300 B ... | per-poll | Same cache-miss pattern as G1-03 ... | library-code | none | no |
| G1-06 | NpgsqlOutboxStore.cs:41 | Every backlog query gets a new NpgsqlConnection object over a pooled physical connector. | NpgsqlConnection | about 180 B (sampled profile, Npgsql 10.0.3) | per-poll | Every query. Data-source stores get it from NpgsqlDataSource.OpenConnectionAsync ... | third-party | none | no |
| G1-03 | OutboxBackgroundService.cs:185 | The refresh suspends on every query, so the pooling builder rents a state-machine box, and it allocates a new one whenever its caches are empty. | PoolingAsyncValueTaskMethodBuilder.StateMachineBox<RefreshOldestPendingAgeAsync state machine> | about 168 B (state machine of about 88 B, including a 48 B ValueTaskAwaiter<OutboxBacklog>, plus box overhead) | per-poll | Per query, when the renting thread's [ThreadStatic] slot and its core's slot are both empty ... | library-code | none | no |
| G1-08 | NpgsqlOutboxStore.cs:307 | On the first execution of the new command, Npgsql's SQL parser creates the NpgsqlBatchCommand that holds the statement. | NpgsqlBatchCommand | about 120 B (estimate) | per-poll | Every query, because the command is new ... | third-party | none | no |
| G1-01 | OutboxBackgroundService.cs:181 | Each backlog query creates a new linked CancellationTokenSource for its 5-second limit. | Linked1CancellationTokenSource (CancellationTokenSource subclass) | 64 B | per-poll | Every tick that passes the 5-second throttle, busy or idle ... | library-code | none ... | no |
| G1-09 | NpgsqlOutboxStore.cs:307 | Npgsql registers the caller's token for each user action, and because the limit source is new ... | CancellationTokenSource.Registrations + CallbackNode ... | 64 B + 80 B per registration active at the same time, so about 224 B | per-poll | Every query. The node count depends on how many registrations are active at the same time ... | third-party | none | no |
| G1-13 | NpgsqlOutboxStore.cs:41 | When the pool has pruned the gauge's idle connector, the next query opens a new physical connection. | NpgsqlConnector, 8 KB read and write buffers, Socket/NetworkStream ... | unknown, estimated 20-40 KB (more with TLS) | per-connection | Applies when the dispatch data source keeps Minimum Pool Size 0 and nothing else keeps a pooled connector busy: ... | third-party | none | no |
| DL-09/G1-02 | OutboxBackgroundService.cs:182 | CancelAfter on the fresh linked source lazily creates its timer. | TimerQueueTimer | ~96 B | per-period | Same as DL-08, once per refresh. | runtime | none | no |
| G1-16 | OutboxInstrumentation.cs:135 | For a Func<double> gauge, the runtime wraps each observed value in a one-element Measurement array and enumerates it. | Measurement<double>[1] + SZGenericArrayEnumerator<Measurement<double>> | 40 B + 32 B (the enumerator may be stack-allocated on .NET 10) | per-period | Outside the poll: once per metrics collection with a listener on the Princz.Outbox meter. | runtime | none | no |

3 more hot-path entries of this area are in `inventory.json`.

Each refresh costs about 1.5 to 2.6 KB per query, most of it Npgsql (estimate). Reusing the linked token source with
`TryReset` would remove G1-01, G1-02 and G1-09, about 384 B per query. A tick that the throttle skips costs 0 B; expect one
query every 5 to 10 s, about 0.5 to 1.9 MB per hour on an idle host.

Partition maintenance and the inbox purge in the cleanup run (gap-2):

| Id | File:line | What | Type | Bytes (static) | Frequency | Condition | Owner | Pinned by | Measured |
|---|---|---|---|---|---|---|---|---|---|
| G2-32 | NpgsqlOutboxStore.cs:472 | Each DELETE batch of up to 1,000 rows re-executes the prepared command; ExecuteReaderAsync (outbox) or ExecuteNonQueryAsync (inbox) ... | Npgsql internal AsyncStateMachineBox / Task<bool> | ~0.3-1 KB per DELETE batch | per-batch | per 1,000-row DELETE batch until a short or empty batch; the inbox purge always covers every eligible row, also on partitioned outbox tables ... | third-party | none | no |
| G2-26 | OutboxPartitioning.cs:598 | Finishing a retired partition allocates a FinishAsync box, a display class ... | AsyncStateMachineBox x2 + display class ... | ~2-3 KB total per retired partition | per-period | partitioned tables; per retired partition (about once per Interval) | library-code | none | no |
| G2-16 | OutboxPartitioning.cs:501 | Per table, a new NpgsqlCommand with four typed parameters, a SchemaPrefix ... | NpgsqlCommand + 4 NpgsqlParameter<T> + string + boxed Int32 + Npgsql Task<object?> box | ~1-1.4 KB (command, params, Npgsql internals) + 72-80 B string + 24 B box | per-period | partitioned tables; 1 per table per run | library-code | none | no |
| G2-30 | NpgsqlOutboxStore.cs:445 | Each of the three purge calls per run builds a new NpgsqlCommand with typed parameters: four ... | NpgsqlCommand + NpgsqlParameterCollection + NpgsqlParameter<DateTime> ... | ~0.9-1.4 KB per call | per-period | always, 3 per run | library-code | none | no |
| G2-09 | OutboxPartitioning.cs:474 | A new NpgsqlCommand with one NpgsqlParameter<string> is created per table per run ... | NpgsqlCommand + NpgsqlParameterCollection + NpgsqlParameter<string> + Npgsql internal objects | ~0.6-1 KB | per-period | partitioned tables; 1 per table per run | third-party | none | no |
| G2-22 | OutboxPartitioning.cs:524 | A new NpgsqlCommand with an NpgsqlParameter<string>, a SchemaPrefix + GuardTable string, and the uuid result boxed as Guid through ExecuteScalarAsync. | NpgsqlCommand + NpgsqlParameter<string> + string + boxed Guid + Npgsql Task<object?> box | ~0.6-1 KB + 72-80 B string + 32 B box | per-period | partitioned tables; once per run | library-code | none | no |
| G2-20 | OutboxPartitioning.cs:629 | Each step creates three unparameterised NpgsqlCommands ... | 3-4 NpgsqlCommand + NpgsqlParameterCollection + boxed Boolean + Npgsql Task boxes | ~0.5-0.8 KB per command, 24 B box | per-period | partitioned tables; per maintenance step | third-party | none | no |
| G2-01 | OutboxPartitioning.cs:351 | MaintainAsync is a plain async ValueTask<Maintained> without a pooling builder and always suspends on a database round trip ... | AsyncStateMachineBox<Maintained, <MaintainAsync>d__N> | ~350-450 B ... | per-period | partitioned tables only; once per cleanup run | library-code | none | no |
| G2-31 | NpgsqlOutboxStore.cs:460 | PrepareAsync per purge call: on a connector that already holds the statement ... | Npgsql PreparedStatement + string name + async box | ~0.2-0.5 KB on first prepare per connector; small otherwise | per-period | always, 3 per run; larger only the first time per physical connector | third-party | none | no |
| G2-33 | OutboxCleanupService.cs:52 | The Information-level source-generated LogCleanupCompleted passes struct state without allocating ... | string + boxed Int32 x5 (provider-dependent) | ~250-400 B | per-period | when Information is enabled for the category (default config) | third-party | none | no |

21 more hot-path entries of this area are in `inventory.json`.

A cleanup run costs about 4 to 5 KB on plain tables and about 18 to 22 KB on a partitioned table with about 15 partitions
(estimate), about 70 B per second at the default 5-minute interval.

Observable gauge callbacks (gap-3):

| Id | File:line | What | Type | Bytes (static) | Frequency | Condition | Owner | Pinned by | Measured |
|---|---|---|---|---|---|---|---|---|---|
| G3-02 | OutboxInstrumentation.cs:67 | The runtime enumerates the returned collection through IEnumerable<Measurement<long>>. | <>z__ReadOnlySingleElementList<Measurement<long>>.Enumerator | about 40 B (16 B header, 16 B item, 1 B moved-flag, padded) | per-period | Same as G3-01. .NET 10 conditional escape analysis could stack-allocate it only if the interface call devirtualizes through guarded devirtualization ... | runtime | none | probe: 32 B per pull for this gauge in total |
| G3-04 | OutboxInstrumentation.cs:100 | The runtime's interface foreach over the returned single-element list allocates the synthesized enumerator. | <>z__ReadOnlySingleElementList<Measurement<double>>.Enumerator | about 40 B | per-period | Same as G3-03. It might be stack-allocated only if GDV and inlining succeed at a megamorphic site, which is unlikely. | runtime | none | probe: 72 B per pull for this gauge in total |
| G3-05 | OutboxInstrumentation.cs:137 | For a value-only Func<T> gauge, System.Diagnostics.Metrics wraps each observed value in a new one-element Measurement<T> array before it enumerates. | Measurement<double>[] | 40 B (24 B array header and length plus one 16 B element) | per-period | On every collection while a listener is attached. Unlike the other two gauges, this one always reports a value (0 when nothing is pending). | runtime | none | probe: 72 B per pull for this gauge in total |
| G3-01 | OutboxInstrumentation.cs:67 | When the dead-letter count is known, the callback returns a single-element collection expression typed as IEnumerable<Measurement<long>> ... | <>z__ReadOnlySingleElementList<Measurement<long>> | 32 B (16 B header plus a 16 B Measurement<long>, which is a tags-array reference and the value) | per-period | Always while a listener has enabled the meter and the worker has recorded a dead-letter count ... | library-code | none | probe: 32 B per pull for this gauge in total |
| G3-03 | OutboxInstrumentation.cs:100 | When headroom is known, the callback returns a single-element collection expression typed as IEnumerable<Measurement<double>> ... | <>z__ReadOnlySingleElementList<Measurement<double>> | 32 B | per-period | Only in processes that have run partition maintenance ... | library-code | none | probe: 72 B per pull for this gauge in total |
| G3-06 | OutboxInstrumentation.cs:137 | The interface foreach over a non-empty array allocates an array enumerator. | SZGenericArrayEnumerator<Measurement<double>> | about 32 B | per-period | Same as G3-05. .NET 10 conditional escape analysis can remove array-backed IEnumerable enumerators on the GDV fast path ... | runtime | none | probe: 72 B per pull for this gauge in total |
| G3-R01 | OutboxInstrumentation.cs:116 | The push side of the oldest_pending_age gauge allocates a new OldestPending record each time the worker refreshes the backlog and a pending message exists ... | OutboxInstrumentation.OldestPending | 32 B (16 B header, 8 B DateTime, 8 B TimeProvider reference) | per-period | Each backlog refresh (OutboxBackgroundService.cs:186, at most every 5 seconds) when GetBacklogAsync returns a non-null oldest timestamp ... | library-code | none | no |

One collection costs 32 B for a known dead-letter count, 72 B for known partition headroom and 72 B for the oldest pending age
(probe, warm, one gauge at a time), so at most 176 B per collection and listener against the static estimate of 216 B. The probe
cannot say which of the enumerators (G3-02, G3-04, G3-06) was removed by the compiler. This is a cost per scrape, not per
message.

## 4. Third-party and required allocations

**Third-party allocations caused by library calls.** On the default paths most of the library-attributable bytes are
allocated by the packages the library calls, not by library code:

| Package | Items | Measured bytes per message | Lever in the library |
|---|---|---|---|
| EF Core | per-delivery DbContext (IN-38; IN-R01 at line 25 shares the cause) | 43,762 per message less for the whole process with a pooled factory; the commit's SaveChanges (IN-33) is sampled at about 10,500 with the harness's business row tracked | the context registration (pooled factory) |
| AMQPNetLite and RabbitMQ.AMQP.Client | encode buffer (AM-18), `WriteSymbol` (AM-22), `Properties.WriteField`, `Delivery` (AM-19), frames | 8,584 per encode at 8 KB (probe), of which 8,456 is the payload-sized array and 80 the two symbols; delivery state and frames not measured directly | none without an upstream buffer manager |
| NATS.Client.Core | `RequestAsync` (TO-11), reply task (TO-12, TO-13), `WaitAsync` timer (TO-14), write state machine (TO-17), reply parsing | no valid figure (section 3.11) | none found; the timeout cannot be dropped without losing the ack-timeout classification |
| Npgsql, inbox | insert boxes (IN-20), commit boxes (IN-21), connection (IN-19), `BeginTransaction` closure (M-01) | 368 to 627, 164 to 271, 75 to 178, 20 to 55 per consumed message (six usable Npgsql-inbox arms) | none at batch 1; group inserts amortise it |
| Npgsql, store | read-buffer refill boxes (ST-01), per-batch and per-poll boxes | 73 to 97 at 8 KB rows; 1 to 12 each for the rest | a larger read buffer (ST-01) |
| Confluent.Kafka | header keys (KF-03) and handler shim (KF-04); on the poll thread with no library caller, the delivery report (KF-02) and the boxed native message (KF-05) | 130 and 62; 271 and 87; about 700 per message on the dispatch path in total | none; the Dekaf publisher avoids the report |
| RabbitMQ.Client | `PublisherConfirmationInfo` (RQ-03), `BasicAckEventArgs` (RQ-04) | 16 to 37 and 23 to 30 | none |
| System.Text.Json | `WriteStackFrame[]` for nested types (SE-01, WN-15) | 312 per call, probe | recommend source-generated contexts |
| .NET runtime | pooled-box misses (IN-18, DB-01 to DB-04, ST-13), `Activity` and link objects with tracing (DB-07, DB-08) | up to 680 per delivery for IN-18 when all three boxes miss; 856 per recorded batch span | the builder choice for internal methods |

**Required allocations.** These cannot be removed without changing the third-party API in use or the library's safety rules:

- the payload `byte[]` returned by the array serializer overloads that the EF writers use (SE-02 to SE-05, WE-08), measured as
  24 B plus the row;
- the Wolverine payload copy (TO-30, IW-R01), because `SendRawMessageAsync` takes a `byte[]`;
- the MassTransit deserialized message (SE-07, TO-21), because `Publish` takes an object; the RabbitMQ publisher with the
  MassTransit wire format sends the stored JSON without this step;
- the per-message id, correlation id and traceparent strings on RabbitMQ 0.9.1, AMQP 1.0, NATS, MassTransit and Wolverine
  (96 B per id, 136 B per traceparent), because those client APIs take strings;
- the AMQP 1.0 message object graph (AM-03 to AM-14), because AMQPNetLite needs one message per send and keeps it until the
  outcome;
- the outbox entity per message on the EF writer (WE-09, 136 B);
- the inbox `ProcessingSession` (IN-15, 48 B) and the per-delivery `NpgsqlConnection` (IN-19), kept per delivery for
  use-after-dispose safety.

**Harness allocations.** The payload decode in `Workload.Validate` (a modelled 44 to 78% of all bytes at 4 to 8 KB payloads with
the Npgsql inbox, section 2.1), the test consumers' receive paths (RabbitMQ 382 to 585 B per consumed message, JetStream's `NatsRawSerializer` copy of the 8,192 B body,
Kafka's `Consumer.Consume` body copy about 4.1 KB), the business writes and the producer loop are not library cost. The path
rules also put 23 to 50 B per produced message of harness producer work (`WriteProducerBusinessAsync` and Npgsql under it)
on the dispatch path, because a nearer frame matched a dispatch marker. The all-owner dispatch figures of the end-to-end
report (`e2e/REPORT.md`, section 5) therefore include about 25 to 50 B of harness work, 10 to 20% on the RabbitMQ arms, and
its write figures are understated by the same amount; the library-attributable figures are unaffected.

## 5. Error and retry paths

The thirty largest error-path entries by static estimate:

| Id | Area | File:line | What | Bytes (static) | Owner | Condition |
|---|---|---|---|---|---|---|
| DB-17 | dispatch-batch | OutboxErrorText.cs:53 | For a Failed outcome, the publisher's error text is capped at 2,048 chars with a substring ... | 4,120 B for the cap; repair = size of the text | library-code | Per Failed, Rejected, or charged Unavailable message whose error text is longer than 2,048 chars or contains NUL or a lone surrogate. |
| PE-25 | periodic | OutboxRetryService.cs:48 | A failed tick logs LogProcessorTickFailed at Error with the exception ... | ~1.5-3 KB per error (exception and stack trace) + ~200-250 B delay | runtime | read, publish or save throws on the retry lane; backoff 2, 4 ... 30 s |
| RQ-14 | transport-rabbitmq | RabbitMqConfirmedChannel.cs:300 | Failure outcomes allocate one exception per affected message: ... | ~150-300 object; 1.5-3 KB with the throw | library-code | Nacks, unroutable returns, channel or connection close (one per in-flight waiter, for example 64 at p64), cancellation |
| G2-28 | gap-2 | OutboxPartitioning.cs:656 | Tolerated database failures (55P03 lock timeout, 55000, 42P01 concurrent drop, 40P01, 57014, client timeout) allocate a PostgresException or NpgsqlException with its stack trace and fields ... | ~1-3 KB per exception | third-party | only when another instance holds locks or drops a partition concurrently, or a detach times out |
| ST-22 | store-npgsql | NpgsqlOutboxStore.cs:192 | While the database is unreachable or a statement fails, each poll throws an Npgsql exception ... | about 1-3 KB per exception | third-party | database outage, BatchReadTimeout, failed save; per poll interval, not per message |
| DL-16 | dispatch-loop | OutboxBackgroundService.cs:95 | A drain that recorded an error rethrows it. | unknown (~1-3 KB) | library-code | Only when a drain fails, for example on a database error or a phase timeout. Backoff is 2-30 s, so at most once per 2 s. |
| IN-43 | inbox | NpgsqlInboxRepository.cs:45 | When the open, claim, handler or commit fails, the repository disposes the transaction and connection and rethrows ... | unknown (~1-3 KB) | third-party | Database outage, handler exception, cancellation (OperationCanceledException). Repeats per delivery while the database or handler fails. |
| IN-28 | inbox | NpgsqlInboxInsert.cs:87 | A claim that hits the lock-wait limit gets a PostgresException from Npgsql ... | unknown (~1-2 KB with stack traces) | library-code | Lock-wait configured and the marker is held by another transaction longer than the limit. Repeats per redelivery under contention. |
| KF-13 | transport-kafka | KafkaOutboxPublisher.cs:402 | When librdkafka's queue is full, each Produce attempt throws twice inside Confluent, and the retry waits with a cancelable Task.Delay. | About 1-2 KB per failed attempt (including stack-trace capture) plus about 200 B per 5 ms delay | third-party | Queue full (queue.buffering.max.messages/kbytes reached) while nothing of this publisher is in flight to wait on ... |
| WN-24 | write-npgsql | NpgsqlOutboxNotifier.cs:162 | On a NOTIFY failure: the exception, a source-generated LogNotifyFailed call ... | about 1-2 KB per failure | library-code | NOTIFY round fails (database unavailable) |
| TO-R04 | transport-other | NatsPubAckReader.cs:76 | A reply that is not valid JSON makes Utf8JsonReader throw a JsonException, which is caught here, and the client's serializer then reads the same bytes and throws again. | about 0.5-1.5 KB (estimate) | library-code | only an unreadable reply (a responder that is not JetStream) |
| TO-R01 | transport-other | OutboxWireFormats.cs:104 | With WireFormats configured, a row of a wire-format type that is not plain JSON is rejected with a long interpolated text before any send. | about 0.7-0.9 KB (roughly 350-420 characters) | library-code | NATS publisher with options.WireFormats set; once per such row (it is rejected) |
| SE-14 | serializers | OutboxSerializers.cs:98 | When the type's own serializer refuses a row's encoding, it throws an InvalidDataException with a formatted message ... | unknown, about 0.5-1 KB | library-code | Rows written before a type moved to another serializer of the same format that is still registered: ... |
| AM-26 | transport-amqp10 | Amqp10Outcomes.cs:52 | Rejected outcomes: interpolated strings for queue full (line 52) and unavailable ... | about 0.5-1 KB per rejected message | library-code | Only for rejected or failed outcomes. |
| AM-28 | transport-amqp10 | RabbitMqAmqp10OutboxPublisher.cs:427 | A send abandoned at the deadline: the canceled promise throws TaskCanceledException at the await ... | about 0.5-1 KB per abandoned send | library-code | Only when the publish batch deadline fires before the outcome arrives. |
| RQ-R04 | transport-rabbitmq | RabbitMqConfirmedChannel.cs:305 | For each returned mandatory message the client builds a BasicReturnEventArgs with decoded properties ... | ~0.5-1 KB plus the body per return; ~40 per nack (estimate) | third-party | Unroutable mandatory publishes (every message while a binding is missing) and broker nacks; added to the exceptions in RQ-14. |
| KF-10 | transport-kafka | KafkaDekafDelivery.cs:129 | After a failed, canceled or abandoned Dekaf send, the header set is not reused, so a full new KafkaDekafRecordHeaders is allocated for the next send. | About 0.68 KB, plus about 80 B when a traceparent is set | library-code | Batch and isolated paths: the waiter renews on its next Arm after any delivery error ... |
| WE-28 | write-efcore | OutboxSaveChangesInterceptor.cs:84 | An invalid message throws an exception with an interpolated message: not an IOutboxEvent (line 84), type mismatch ... | about 0.3-1 KB per throw | library-code | only for invalid events (application bug), per offending message |
| IW-29 | interop-wire | OutboxWireFormats.cs:105 | A row whose format or encoding does not fit its wire format, or whose envelope payload is not a JSON object, gets an interpolated rejection string. | about 620 (line 105-107); smaller at line 109 | library-code | Error path, per rejected row. Valid rows allocate nothing. |
| IN-42 | inbox | InboxProcessor.cs:89 | A message whose id is Guid.Empty fails with an ArgumentException before any database work. | unknown (~500 B-1 KB) | library-code | Producer left the id unset. Repeats on every redelivery of that message. |
| DL-15 | dispatch-loop | OutboxBackgroundService.cs:130 | Each drain that met an outage writes a Warning line; the drain that ends the outage writes an Information line (line 136). | ~300-600 B per line, provider-dependent | third-party | Once per outage pause (see DL-14) at the default Warning level, plus one recovery line per outage. |
| IW-28 | interop-wire | RabbitMqOutboxPublisher.cs:675 | A message returned from a format's queue builds an OutboxErrorText.Describe string per message with no mark. | about 300-600 per returned message; about 48 per mark | library-code | Error path: unroutable format messages (per message) or a missing exchange (per 404) |
| G2-14 | gap-2 | OutboxPartitioning.cs:370 | When more partitions are attached than MaxPartitions, the warning builds its list eagerly: two capturing delegates ... | ~400 B + ~90 B per listed partition | library-code | only when attached > MaxPartitions (default 48), i.e. retention or dead letters keep too many partitions alive |
| G2-34 | gap-2 | OutboxPartitioning.cs:539 | When headroom is below one Interval, the Error-level log formats two TimeSpans and a DateTime with the O format in enabled providers. | ~300-500 B | third-party | only when partitions are about to run out |
| KF-18 | transport-kafka | KafkaDekafOutboxPublisher.cs:281 | The isolated Dekaf publisher serializes sends with a SemaphoreSlim and flushes after every record. | About 350-450 B per contended wait (TaskNode + async Task<bool> box + cancellation promise) ... | third-party | Only for messages republished alone after an interruption (PublishAloneAsync), or a publisher built isolated. |
| IW-30 | interop-wire | KafkaDekafDelivery.cs:129 | After a failed delivery the waiter renews its header struct: ... | about 380, plus 80 for the trace array, plus the growth of IW-23 when it applies | library-code | Error path, once per failed record |
| IW-27 | interop-wire | RabbitMqOutboxPublisher.cs:603 | While a format's exchange is marked missing, every message of that format builds a new interpolated error string, including the remaining TimeSpan formatted with 'g'. | about 250-300 | library-code | Error path, but per message for the whole MissingExchangeRetryDelay window (default 5 s), so it can repeat thousands of times |
| RQ-15 | transport-rabbitmq | RabbitMqOutboxPublisher.cs:602 | Error outcomes allocate strings and tasks in the publisher: ... | ~100-400 each | library-code | Failures and cancellation. StillMissing runs for every message routed to an exchange that is still marked missing ... |
| PE-24 | periodic | OutboxRetryService.cs:39 | While the publisher is unavailable, each outage batch logs LogPublisherUnavailable ... | ~200-250 B for the delay; ~0.3 KB for the log in providers | runtime | publisher outage on the retry lane; delays of 1, 2, 4, 8, 16 then 30 s |
| KF-11 | transport-kafka | KafkaOutboxPublisher.cs:558 | Each failed Confluent delivery report builds an error string, after reading Error.Reason, which itself allocates a string from librdkafka's err2str. | About 200-250 B per failed report | library-code | Each failed delivery report (:554, :522), each Produce refused with a non-queue-full KafkaException ... |

38 more error-path entries are in `inventory.json`.

No error path was measured. Each failed message costs from about 0.3 KB (a log line at the default level) to a few KB (an
exception with its stack trace, or a 4,120 B error text when a publisher's message exceeds 2,048 characters, DB-17 and
PE-27). These costs scale with the failure rate, not with throughput, and none of them runs in a healthy steady state. The
retry lane itself allocates nothing per message in library code. During a database outage each poll throws an Npgsql
exception of about 1 to 3 KB (ST-22) and logs it; the retry service backs off from 2 to 30 s (PE-25), which bounds the rate.

## 6. Contradictions and how they were settled

Between the static trace and the measurements:

| Item | Static claim | Measured | Settled |
|---|---|---|---|
| ST-01, Npgsql read-buffer boxes | about 55 B per KB of payload (440 B at 8 KB) in the store totals | 73 to 97 B at 8 KB, 89 to 103 B at 4 KB, about 1 B at 512 B | Measurement. Only refills that wait for the socket allocate; this agrees with the area's corrected per-message figure of 85 to 100 B. |
| IN-18, inbox pooled-box misses | 12.7 B (RabbitMQ) and 19.2 B (JetStream) per message | sampled 72 to 139 B on RabbitMQ and AMQP 1.0, 737 to 752 B on Kafka and Dekaf | Open. The misses rise with concurrent starts, which the follow-up runs confirm, but a tick weight cannot give a miss rate. Box creations have to be counted directly. |
| IN-38, EF context per delivery | "KBs" | 43,762 B per message less for the whole process with a pooled factory | Measurement; the cause was right and the size an order of magnitude low. IN-R01 (line 25) is the shared-context registration and was not exercised. |
| IN-33, EF SaveChanges in the commit | small with nothing tracked, tens of KB with tracked entities | sampled at 10,524 B per consumed message | Both partly: the static owner was right. The end-to-end report booked most of the bytes as write path, divided by produced messages. The figure includes the save of the harness's business row, so it is not a library cost (section 2.1). |
| SE-10, serializer buffer growth | once per thread | 2 to 65 B per message of recurring `byte[]` growth, with JSON and MessagePack | The growth belongs to the unit of work's payload writer (WN-16), not to SE-10. Why the shared pool had no array to give was not established. |
| AM-22, AMQPNetLite `WriteSymbol` | 80 B for the two default symbols | 80 B by direct probe; the sampled 1,143 to 1,304 B is withdrawn | Static claim, confirmed by the probe. All samples under the encoder are 40 B arrays; their tick weight stood for other allocations. |
| TO-11, NATS `RequestAsync` box | about 900 B (an older sampled run) | no valid figure | Open. The JetStream window does not support a figure per message (section 3.11). |
| RQ-01, RabbitMQ message id string | 96 B per message | 54 to 98 B | Static claim; the code allocates it unconditionally. The spread shows the bias of the sampled figures (section 1.5). |

Between earlier statements in the measurement reports and the corrected results:

| Earlier statement | Correction |
|---|---|
| AMQP 1.0 costs about 31,900 B per message end to end (earlier note) | Most of it is the harness's payload decode; the decode is 16,400 B, and building and encoding the message is 9,016 B, of which 8,456 B is the client's payload-sized encode array. |
| The library figure barely depends on payload size (512 B arm 1,483 B against 1,194 B at 8 KB) | Both totals are withdrawn, because the paths have different divisors. The inbox part was sampled higher on the 512 B arm (1,292 B) than on the usable 8 KB arms with the Npgsql inbox (806 to 1,032 B). The difference is Npgsql `NextResult` and `ExecuteReader` boxes under `TryInsertAsync` (271 and 227 B in rabbit-b512, 125 to 192 B in the other usable arms), which depend on timing. The runs cannot attribute the difference to payload size or timing, because the 512 B arm is also the only arm whose consumer kept up. |
| The COPY writer and MessagePack make no difference (1,003 and 1,067 against 1,194 B) | The totals are withdrawn, and the runs neither establish nor exclude an effect of the writer or the codec. The write column gives 48 B for COPY and 74 B for MessagePack from 21 and 33 samples, against 44 B from 27 samples in the diagnostic rabbit window, too few to rank the writers (section 3.2). |
| AMQP 1.0's client allocates about 9.9 KB per message, with a fixed part of 1.4 to 2.4 KB | Encoding costs the body plus 392 B by direct probe. The rest of the sampled figure is not confirmed. |
| JetStream's NATS calls cost about 1.45 KB, later 1.7 to 2.4 KB, per message | Withdrawn; the window is not valid for per-stage figures (section 3.11). |
| The Kafka inbox costs about 800 B per message in library code | These are runtime pooled boxes missing their caches under this harness's consume pattern, at most 680 B for one new box of each type. A parallel and an ordered run at 300 per second support the cause; the miss rate is not measured (section 3.12). |
| The largest in-process per-message cost is the AMQP 1.0 message (792 to 920 B) | AMQP 1.0 has the largest fixed library cost, but for variable-length payloads the Confluent payload copy (about 1,020 B per message at 900 to 1,100 B payloads) is larger and grows with the payload. |
| Traced dispatch costs about 217 B per message (21,688 / 100) | 856 B per batch plus about 208 B per traced row; the per-message figure depends on batch fill. |
| I02 property setup costs 96 KB | Per 1,024 messages; 96 B per message. |
| N23 Wolverine wait costs 192 B | 104 B per pending send on top of an 88 B benchmark floor. |
| Notifier signal costs 93 to 1,456 B | Per 1,024 x Threads signals; under 0.1 B per signal. |

Figures changed on 2026-12-20, because they used the two diagnostic windows (rabbit and amqp10, exit 134):

| Figure | Before | Now |
|---|---|---|
| AM-19, `Amqp.Delivery`, value used for the ranking | 241.60 B (median with 268.24 B) | 214.96 B, below IN-21 |
| IN-20, IN-21, IN-18, medians used for the ranking | 446, 221 and 122 B | 466, 239 and 131 B; IN-18 moves above KF-03 |
| IN-19, median used for the ranking | 112 B | 91 B, below RQ-01 (96 B by code) |
| ST-01, upper end at 8 KB rows | 109.85 B | 97.14 B; the 103.15 B of Dekaf are at 4 KB rows |
| The other sampled AMQP 1.0 items (section 3.9) | ranges over two windows | the one usable window, amqp10-rerun |
| Library code on the arms without Kafka | 160 to 345 B | 160 to 330 B |
| RabbitMQ dispatch, library-attributable, at 8 KB | 176 to 219 B | 176 to 204 B |
| Test consumer's receive path on RabbitMQ | 374 to 585 B | 382 to 585 B |
| Inventory prediction for the EF inbox arm | 1,278 B, taken from the Npgsql inbox model | not modelled |

The probe values, the process totals and the order of the opportunities in section 2.2 do not depend on these windows.

Several BenchmarkDotNet classes in `Micro.*` do not call library code. They model a design choice with private stand-in
types inside the benchmark, so their numbers are sizes of the model, not of the library. They are kept apart here and not
used in any statement about what the library allocates; which of their arms matches the code at `22891ae` was not verified.

| Benchmark | What it models | Result, with its unit |
|---|---|---|
| M11_HeaderStateEmbedding | Dekaf waiter with header state as a separate object or embedded; 64 waiters per operation | 64 B against 40 B per waiter (4 KB against 2.5 KB per operation); paid only when the pool grows |
| M14_PendingEventEntries | events queued by one SaveChanges, node objects against value entries; 16 events per operation | 56 B per queued event for the old shape (896 B), 0 for value entries |
| M15_DeadLetterRows | one page of 1,024 dead letters with a 14-character error | 128.21 KB (Control), 136.09 KB (ValueRows), 126.1 KB (Presized) per page, about 0.12 KB per row, mostly the benchmark's own error string and list |
| M16_PartitionPairs | a `SortedDictionary` of 8 partition pairs built inside the operation | 816 B against 808 B per pass |
| M05, M01, M04, M10, M20, M21, M23, N02, N03, M03, M12, M13, M06, M07 | insert holders, id reads, outcomes, retry rows, waiter arrays, channel slots, enumeration and layout | 0 B; this shows only that the modelled pattern does not allocate |

## 7. What was not covered, and how to reproduce

### 7.1 Not covered or not measured

The stated per-stage results are restricted to full 100-row batches, inbox batch 1, the non-pooled EF factory, and 8 KB
JSON (4 KB MessagePack on Kafka and Dekaf, 8 KB MessagePack on rabbit-msgpack, 512 B JSON on rabbit-b512). Not measured:

- a repeat of the pooled and the non-pooled EF factory in alternating order on a quiet host (one run each so far);
- Kafka at 512 B, and the AMQP 1.0 client's link, delivery and acknowledgement objects in isolation;
- the creation rate and the pool misses of the inbox boxes, and the rent sizes and pool misses of the payload writer;
- a JetStream run whose counts and trace cover the same window;
- an allocation-sampling run with .NET 10's `AllocationSampled` event, which picks objects at random by size;
- a repeat of rabbit and rabbit-b512 at equal consumer lag, which would separate payload size from timing;
- `--inbox ef-raw` or an empty handler, which would give the EF inbox commit without the harness's business row;
- inbox batches above 1 and partly filled dispatch batches;
- the EF Core writer and save interceptor path (WE-*), and the Split layout;
- the MassTransit and Wolverine publishers end to end (only N23's wait was measured);
- every opt-in path: tracing listeners on Princz.Outbox, Npgsql, RabbitMQ.Client and NATS (only the dispatcher's batch span
  was measured, with one listener), strict content leases, claim-with-save, batch publish, RabbitMQ zero copy, the lane
  store, the LISTEN/NOTIFY and WAL notifiers, and the COPY and Batch writers beyond the one COPY arm;
- idle cost per poll and per wake, the periodic paths (cleanup, partition maintenance, backlog sampling), and all
  error paths;
- in-process: the Npgsql and EF Core read and save, the enqueue path beyond N22 (JSON, unit of 100), the MassTransit
  transport, inbox handling beyond the consumer id, and health checks.

The rabbit and first amqp10 arms have no harness JSON, and rabbit-pilot has no window counts. The 29 uncertain static
verdicts stay uncertain (for example ST-17, the Npgsql `Activity`; G2-31, `PrepareAsync` on a prepared connector; G3-02,
G3-04, G3-05 and G3-06, the parts of a gauge pull, of which only the total is measured). Not yet identified: why the
shared pool has no array for the growing payload writer, and which share of the traced NATS exceptions came from double
acknowledgements.

The static trace could not read the source of Npgsql 10.0.3, EF Core 10.0.8, AMQPNetLite 2.5.4, NATS.Client.Core 3.3.2,
Confluent.Kafka 2.16.0, Dekaf 1.29.0, MassTransit or Wolverine; its sizes for those packages are estimates from public
behaviour, field layouts and IL.

### 7.2 How to reproduce

All scripts are in `docs/performance/data/alloc-trace-2026-12-18/`. The paths inside them point to the WSL clones and the
scratch folder of the original run and must be adjusted.

1. **Clones.** Clone the repository in WSL and check out `22891ae` detached (`micro/scripts/clone.sh`). Build
   `benchmarks/Outbox.EndToEnd` in Release (`e2e/scripts/build.sh`) and start the `outbox-comparisons-*` containers
   (`e2e/scripts/setup.sh`).
2. **End-to-end arms.** Run `e2e/scripts/arm2.sh <label> trace <harness options>` for each arm in section 1.3
   (`e2e/scripts/all2.sh` runs the later arms). It starts the harness with the common options, starts
   `dotnet-trace collect --profile gc-verbose --providers System.Runtime:0:5:EventCounterIntervalSec=1 --duration
   00:00:01:00` after 35 s, records the window counts with `counts2.sh` and monitors `/dev/shm`. Set
   `OUTBOX_COMPARISON_CONNECTION` with `Options=-c max_parallel_workers_per_gather=0`, or give the PostgreSQL container
   more than 64 MB of shared memory. Do not edit a script while a run uses it; bash reads scripts as it runs them.
3. **Analysis.** Build `e2e/scripts/analyzer` and run it on each `.nettrace` to get `stacks/<label>.stacks.tsv`, then
   `python3 e2e/scripts/analyze.py <tsv> <produced> <dispatched> <consumed>` with the window counts from `runs/<label>.cmd`
   to get `<label>.analysis.md`.
4. **Reconciliation.** Run `reconcile-scripts/merge.py`, `sites.py`, `match.py` and `reconcile.py` in that order, from any
   folder, with the data folder as the first argument. This rebuilds `inventory.json` and the tables of `reconcile.md`:
   `reconcile.py` writes all tables to `tables.md` and then copies each one between its `<!-- table NAME -->` and
   `<!-- end NAME -->` comments in `reconcile.md`. The text around them is written by hand and has to be checked when a table
   changes. The intermediate files, `tables.md` among them, land beside the scripts or in the folder given as the second
   argument, and are not committed. `test_ledger.py` in the same folder checks the stage and owner rules, the file order and
   the diagnostic windows, and that a rebuild gives the committed `inventory.json` and `reconcile.md`. `review/audit.py` replays the original rules and the follow-up runs.
5. **Micro.** `micro/scripts/tests.sh` runs the allocation tests, `micro/scripts/probe.sh` and `probe2.sh` run the probe (for
   the Zstd items add the `ZstdSharp.Port` package reference of section 1.4 to `Probe.csproj` first), and `micro/scripts/bdn.sh` and `bdn2.sh` run the
   BenchmarkDotNet classes with `--job Short --memory`.

The raw `.nettrace` files and the harness JSON files (about 710 MB) were kept out of git, in WSL under
`~/wt/alloc-trace-data-2026-12-18/e2e/`.
