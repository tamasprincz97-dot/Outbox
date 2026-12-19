# End-to-end allocation measurement on Linux, 2026-12-18: report

> **Superseded in part on 2026-12-19.** This is the original measurement report, kept as evidence. Its per-site and per-stage bytes are sampled estimates, not exact costs. In particular, the JetStream per-stage figures and the AMQP 1.0 symbol cost are withdrawn, the EF inbox commit belongs to the inbox and not to the write path, and the writer growth also occurs with JSON. Use the corrected report, `docs/performance/allocation-trace-2026-12-18.md`, and the review, `docs/performance/allocation-trace-2026-12-18-review.md`.

This report covers every end-to-end arm. Old arms: rabbit, rabbit-pilot, amqp10, kafka, dekaf and jetstream. New arms: amqp10-rerun, rabbit-ef, rabbit-copy, rabbit-msgpack and rabbit-b512. Only allocated bytes count as results. Other work used the machine, so timing numbers are not speed results.

## 1. Setup
- Host: WSL2 Ubuntu 24.04. Runtime: .NET 10.0.15. Clone: ~/wt/alloc-trace-e2e-22891ae, detached at 22891ae, Release build.
- PostgreSQL container: postgres:17.11-alpine with a 64 MB /dev/shm. The other containers were RabbitMQ 4.4, Kafka 4.4.0 and NATS 2.15.3.
- Connection string: OUTBOX_COMPARISON_CONNECTION='Host=127.0.0.1;Port=55432;Username=postgres;Password=outbox_compare;Options=-c max_parallel_workers_per_gather=0'.
- Common harness command: `dotnet benchmarks/Outbox.EndToEnd/bin/Release/net10.0/Outbox.EndToEnd.dll --offered-rate 2000 --messages 200000 --warmup 2000 --consumers 8 --run-timeout-seconds 400 --drain-timeout-seconds 120 <arm options> --output <label>.json`
- Defaults not overridden: batch size 100, publish parallelism 16, array writer, Npgsql inbox, inbox batch 1, in-process wake. The payload is JSON at 8,192 B; on the Kafka arms the harness default is MessagePack at 4,096 B.
- Trace: `dotnet-trace collect -p <pid> --profile gc-verbose --providers System.Runtime:0:5:EventCounterIntervalSec=1 --duration 00:00:01:00`, started 35 s after the harness.
- Arm options:
  - rabbit: `--broker rabbitmq`
  - amqp10 and amqp10-rerun: `--broker rabbitmq-amqp10`
  - kafka: `--broker kafka`
  - dekaf: `--broker kafka-dekaf`
  - jetstream: `--broker jetstream`
  - rabbit-ef: `--broker rabbitmq --inbox ef`
  - rabbit-copy: `--broker rabbitmq --outbox-writer copy`
  - rabbit-msgpack: `--broker rabbitmq --codec messagepack`
  - rabbit-b512: `--broker rabbitmq --bytes 512`
- The new arms ran with scripts/arm2.sh. It adds the fixed counts2.sh, a window count exactly 60 s after the trace start, and a monitor of the PostgreSQL /dev/shm and parallel workers every 2 s.
- Analysis was the same as before. The analyzer turned each .nettrace into stacks/<label>.stacks.tsv. Then `analyze.py <tsv> <produced> <dispatched> <consumed>` wrote <label>.analysis.md. The counts are the database count differences over the trace window.

## 2. Window counts and whole-process bytes per message

Window counts are produced / dispatched / consumed messages. "Trace window" is bytes per produced / per consumed message. "Harness" is the whole-process `cpu.allocatedBytesPerMessage` from the JSON.

| Arm | Window counts | Trace window B/msg | Harness B/msg | Exit |
|---|---|---|---|---|
| rabbit-pilot | not counted | not counted | 21,042 | 0 |
| rabbit | 117,600 / 117,500 / 95,761 | 17,091 / 20,989 | not written | 134 |
| amqp10 | 95,600 / 95,500 / 70,662 | 25,716 / 34,792 | not written | 134 |
| amqp10-rerun | 120,300 / 120,200 / 106,724 | 28,797 / 32,460 | 31,255 | 0 |
| kafka | 117,800 / 117,800 / 90,472 | 14,312 / 18,635 | 18,487 | 0 |
| dekaf | 119,700 / 119,600 / 108,233 | 16,230 / 17,950 | 18,017 | 0 |
| jetstream | 67,400 / 67,300 / 40,219 | 21,458 / 35,961 | 34,858 | 0 |
| rabbit-ef | 74,800 / 73,900 / 53,150 | 53,088 / 74,713 | 74,895 | 0 |
| rabbit-copy | 67,700 / 63,600 / 44,154 | 13,781 / 21,129 | 21,066 | 0 |
| rabbit-msgpack | 83,500 / 82,600 / 64,084 | 16,116 / 20,999 | 20,972 | 0 |
| rabbit-b512 | 120,300 / 120,300 / 120,230 | 5,398 / 5,401 | 5,434 | 0 |

Every dispatch batch in every arm was full (100 rows).

## 3. Library-attributable bytes per message

This counts library code plus third-party code that the library calls. Each path is divided by its own message count: write by produced, dispatch by dispatched, inbox by consumed. Values are write / dispatch / inbox.

| Arm | Library code only | Library plus third-party it calls | Total |
|---|---|---|---|
| rabbit | 0 / 70 / 140 | 18 / 220 / 956 | 1,194 |
| rabbit-copy | 0 / 69 / 94 | 19 / 176 / 808 | 1,003 |
| rabbit-msgpack | 0 / 62 / 158 | 73 / 188 / 806 | 1,067 |
| rabbit-b512 | 0 / 107 / 182 | 8 / 183 / 1,292 | 1,483 |
| rabbit-ef | 0 / 86 / 206 | 7,248 / 204 / 41,968 | 49,420 |
| amqp10 | 0 / 189 / 154 | 0 / 9,953 / 974 | 10,927 |
| amqp10-rerun | 0 / 162 / 169 | 0 / 9,943 / 1,032 | 10,975 |
| kafka | 0 / 18 / 794 | 42 / 342 / 1,732 | 2,116 |
| dekaf | 0 / 0 / 806 | 22 / 144 / 1,757 | 1,923 |
| jetstream | 0 / 86 / 227 | 0 / 1,452 / 1,165 | 2,617 |

For rabbit-ef, the 7,248 B in the write column is really the inbox commit. The script's "write" marker matches EF's `SaveChanges` frames. The jetstream total could be up to about 3,050 B (see the caveats).

### Findings
1. **RabbitMQ 0.9.1 with the Npgsql inbox: about 1.0 to 1.5 KB per message is library-attributable.** The library's own code is 160 to 290 B of that. The rest is Npgsql work the library starts:
   - the inbox claim in `NpgsqlInboxInsert.TryInsertAsync`: the `ExecuteReader`, `NextResult` and `ReadMessageLong` boxes, about 350 to 620 B;
   - opening the connection in `BeginProcessingAsync`: about 90 to 180 B;
   - the commit: about 200 to 240 B.

   The write path is under 100 B per message and the dispatch path about 180 to 220 B.
2. **The COPY writer and the MessagePack codec make no measurable difference** (1,003 and 1,067 B against 1,194 B). MessagePack adds `DotNext PoolingArrayBufferWriter.Resize`, called from `MessagePackOutboxSerializer.Serialize`, at about 57 B per message.
3. **The EF Core inbox costs about 49 KB per message, roughly 40 times the Npgsql inbox.** Almost all of it is EF building a new DbContext for every message:
   - `ResolveService` in EF's internal service provider, reached from `EFCoreInboxRepository.ExecuteProcessingAsync`: about 24 KB, as `Entry[ServiceCacheKey,Object][]` and `int[]`;
   - `CoreOptionsExtension.ShouldUseSameServiceProvider` and `WarningsConfiguration.WithExplicit`: about 6 KB;
   - translator providers, `RelationalConnection` and `ChangeTracker`;
   - the commit through `SaveChangesAsync`: about 7 KB. It also saves the harness's own business row, which the trace cannot separate.

   The cause is the registration. The harness registers a non-pooled `AddDbContextFactory`, and the library's `AddInboxServices<TDbContext>` calls `factory.CreateDbContext()` once per scope, which is once per message. The `--inbox ef-pooled` arm was not run.
4. **AMQP 1.0: the client the library calls allocates about 9.9 KB per message on the dispatch path.** Both runs agree:
   - `AmqpPublisher.PublishAsync`: 7.8 to 7.9 KB;
   - `Encoder.WriteSymbol`: 1.1 to 1.3 KB;
   - `Properties.WriteField`: about 0.4 KB.

   The library's own dispatch code is 160 to 190 B.
5. **JetStream: NATS.Client calls made by the library allocate about 1.45 KB per message on the dispatch path.** Each publish waits for its acknowledgement through a request/reply: `RequestAsync` 546 B, `ReplyTask.GetResultAsync` 245 B, `CreateReplyTask` 243 B and `PublishStateMachineAsync` 143 B. The library's own code adds 86 B (`FillHeaders`).
6. **Kafka (both clients): the inbox shows about 800 B per message in library code, against 140 B on RabbitMQ.** These are pooled async state-machine boxes being allocated instead of reused: `AttemptAsync` 365 to 403 B, `BeginProcessingAsync` about 285 B and `TryInsertAsync` 121 to 143 B. The likely cause is the harness. Without `--kafka-ordered` it starts every message of a poll at once with `Task.WhenAll`, so more attempts are in flight than the box caches hold. This is inferred and was not tested. Confluent's `marshalHeaders`, called from `TryProduce`, adds 130 B per message.

## 4. Owner split (share of sampled bytes)

| Arm | Library | Third-party called by library | Third-party, no caller | Payload decode | Harness code | Third-party called by harness |
|---|---|---|---|---|---|---|
| rabbit | 1.1% | 4.9% | 2.4% | 83.5% | 5.1% | 3.0% |
| rabbit-ef | 0.4% | 69.8% | 1.4% | 25.5% | 0.7% | 2.2% |
| rabbit-copy | 0.9% | 4.2% | 2.5% | 84.7% | 4.1% | 3.2% |
| rabbit-msgpack | 1.1% | 4.3% | 2.8% | 84.5% | 4.4% | 2.7% |
| rabbit-b512 | 5.4% | 22.1% | 14.0% | 18.8% | 24.8% | 14.7% |
| amqp10 | 1.2% | 40.3% | 2.1% | 51.5% | 2.8% | 2.0% |
| amqp10-rerun | 1.1% | 36.6% | 2.0% | 54.9% | 3.3% | 2.0% |
| kafka | 4.4% | 7.6% | 3.1% | 43.7% | 10.6% | 30.4% |
| dekaf | 4.6% | 6.3% | 0.9% | 44.9% | 11.1% | 32.1% |
| jetstream | 1.0% | 9.0% | 31.5% | 49.7% | 2.8% | 6.0% |

Two columns are harness-side work, not library work:
- JetStream's "no caller" share is mostly the test consumer's NATS receive loop. `NatsRawSerializer` copies each body into a byte[] (about 7.5 KB per message).
- Kafka's "called by harness" share is mostly `Consumer.Consume` copying each body for the test consumer (about 4.1 KB per message).

## 5. Path split (all owners, B per message, with share)

| Arm | Write | Dispatch | Inbox |
|---|---|---|---|
| rabbit | 56 (0.3%) | 276 (1.6%) | 20,466 (97.5%) |
| rabbit-ef | 7,551 (14.2%, mostly the inbox commit) | 279 (0.5%) | 63,426 (84.9%) |
| rabbit-copy | 61 (0.4%) | 231 (1.6%) | 20,528 (97.2%) |
| rabbit-msgpack | 93 (0.6%) | 251 (1.5%) | 20,394 (97.1%) |
| rabbit-b512 | 39 (0.7%) | 251 (4.6%) | 4,955 (91.7%) |
| amqp10 | 58 (0.2%) | 9,996 (38.8%) | 21,066 (60.5%) |
| amqp10-rerun | 71 (0.2%) | 9,975 (34.6%) | 20,996 (64.7%) |
| kafka | 71 (0.5%) | 751 (5.3%) | 17,432 (93.5%) |
| dekaf | 46 (0.3%) | 261 (1.6%) | 17,496 (97.5%) |
| jetstream | 66 (0.3%) | 1,664 (7.7%) | 31,927 (88.8%) |

## 6. Top types and top library sites per arm

Each arm's full tables are in <label>.analysis.md.
- **RabbitMQ (all Npgsql-inbox arms):**
  - Types: String 74 to 76% (the payload decode), BenchmarkEvent 10 to 12%, then Npgsql `NextResult` and `ExecuteReader` boxes.
  - Sites: Npgsql `NextResult` and `ExecuteReader` from `TryInsertAsync` (125 to 271 B each), `OpenConnectionAsync` from `BeginProcessingAsync` (85 to 178 B), `ExecuteInternalCommand` and `Commit` from `ProcessingSession.CommitAsync` (90 to 138 B each). The library's own sites are `BeginProcessingAsync` (86 to 126 B) and `RabbitMqConfirmedChannel+ConfirmWaiter.Arm` (65 B).
- **rabbit-ef:**
  - Types: `Entry[ServiceCacheKey,Object][]` 17.8%, `int[]` 7.6%, then EF `WarningBehavior` dictionary nodes.
  - Sites: `ResolveService` 24,133 B, `ShouldUseSameServiceProvider` 2,889 B, `WithExplicit` 2,358 B, `NpgsqlMethodCallTranslatorProvider` 1,335 B.
- **AMQP 1.0:**
  - Types: String about 48%, byte[] about 33%.
  - Sites: `PublishAsync` about 7.9 KB, `WriteSymbol` 1.1 to 1.3 KB, `WriteField` about 0.4 KB.
- **Kafka and Dekaf:**
  - Types: String about 48%, byte[] about 23%.
  - Sites: `AttemptAsync` box 365 to 403 B, `BeginProcessingAsync` box about 285 B, `ReadMessageLong` from `TryInsertAsync` about 237 B.
- **JetStream:**
  - Types: String 45%, byte[] 21%, then NATS closures.
  - Sites: NATS request/reply calls from `NatsOutboxPublisher.SendAsync` (546, 245, 243 and 143 B), `FillHeaders` 84 B.

## 7. Payload validation and the 512-byte arm
The harness has no option to skip `Workload.Validate`; it runs in all three broker loops. `--bytes 512` makes the payload, and so the decode, smaller:

| Measure | rabbit-b512 | rabbit (8 KB payload) |
|---|---|---|
| Harness whole-process B/msg | 5,434 | 21,042 |
| Decode share | 18.8% | 83.5% |
| Library-attributable B/msg | 1,483 | 1,194 |

The library figure barely depends on payload size. This arm gives the most reliable library figure: library work is 27.5% of the samples, and the consumer kept up (120,230 of 120,300 messages consumed).

## 8. Cause of exit code 134
The traced rabbit and amqp10 runs did not crash because of the trace.
- **What happened.** Both threw an unhandled `Npgsql.PostgresException 53100`: "could not resize shared memory segment … to 16777216 bytes: No space left on device". It came from the harness's final check, `Program.CheckDatabaseAsync` (Program.cs:482, called from `MeasureAsync`:270), after load and drain had finished. An unhandled exception in Main makes the runtime abort with SIGABRT, which the shell reports as exit 134. Only `*.json.incomplete.json` files with status and error were written.
- **Why the database failed.** The verification join over a 200,000-element id array ran as a parallel query. Its 16 MB dynamic shared memory segment did not fit in the container's 64 MB /dev/shm.
- **Why only these two arms.** The first session's arm.sh was edited while the runs were going, to add `max_parallel_workers_per_gather=0`. Rabbit and amqp10 started before the edit took effect; kafka, dekaf and jetstream ran with it and passed.
- **Evidence of the mid-run edit.** Bash reads a script as it runs, so the edit shifted its position in arm.sh. At 11:45:53 bash re-executed the tail of the old dotnet-trace line, which overwrote amqp10.trace.log with "00:00:01:00: command not found", and then repeated the trace-end, count and exit lines in amqp10.cmd.
- **The counts.sh error.** "database -At does not exist" came from that repeated count after the harness had dropped its database: the name lookup returned nothing, and the unquoted `-d $db` became `-d -At`. counts2.sh quotes the name and handles the empty case.
- **Confirmation.** All five new arms exited 0. Every 2-second monitor sample showed no parallel workers, and /dev/shm stayed at about 1 MB.
- **What stays valid.** The original amqp10 trace and its window counts are valid. amqp10-rerun matches its attribution within 1%.

## 9. Caveats
- **Sampling.** AllocationTick takes about one sample per 100 KB, so items under about 50 B per message are approximate. Shares are scaled to the exact alloc-rate counter bytes.
- **Harness work.** It is most of every whole-process number: the payload decode is 44 to 85% with 4 to 8 KB payloads.
- **Consumer lag.** Consumers lagged the producer by up to 40% in a window. Each path is divided by its own count, but the inbox figures of jetstream, rabbit-copy and rabbit-ef are the least reliable.
- **JetStream's late count.** Its after-count was taken about 10 s after the trace ended, so its per-message figures may be understated by up to about 14%. The library figure could be up to about 3,050 B.
- **Full batches.** All batches were full (100 rows). With partly filled batches, dispatch bytes per message would be higher.
- **Heuristic rules.** The path and owner rules match frame names. For example, EF's SaveChanges is labelled write in rabbit-ef. Async continuations lose their callers.
- **Untested inferences.** The Kafka inbox explanation was not tested, and ef-pooled was not measured.

## 10. Files written
- In C:/Users/tamas/source/repos/Outbox-wt/alloc-trace/docs/performance/data/alloc-trace-2026-12-18/e2e/:
  - analysis files: jetstream, dekaf, amqp10-rerun, rabbit-ef, rabbit-copy, rabbit-msgpack and rabbit-b512 `.analysis.md`;
  - their `stacks/*.stacks.tsv` files;
  - in runs/: the new arms' `.cmd`, `.log`, `.shm.log`, `.trace.log`, `.pg-io.csv` and `.statements.csv` files, plus all2.log;
  - in scripts/: arm2.sh, all2.sh, counts2.sh, summarize.py, splits.py, tops.py, pgcheck.sh and stop.sh.
- No .nettrace, .etlx or JSON file was copied there.
