# Building the sample app: how easy or hard the library was to use (2026-11-13)

The four apps under `samples/` use every public way the library offers to write, dispatch, publish, store and consume a
message. Each item below is something that came up while building them. Several came from the first, minimal version,
which was written by separate agents earlier on 2026-11-13. The verdicts come from building the samples, not from
measurements.

## Summary

The core idea is easy to adopt. Write the event in your transaction, run a dispatcher, derive the consumer from
`InboxConsumer<T>`, and the at-least-once loop works: the first end-to-end run passed with the inbox skipping a forced
redelivery. Swapping options is cheap. All six stored formats and all three Npgsql writer modes passed the same smoke
run with no change to any consumer, and the WAL watcher, partitioning, Split and DeleteMessage worked on the first try
once the database was set up for them.

The friction is at the edges. You have to own a context, a transaction, a data source or a SQL script yourself, and
the library offers no helper or does not say who owns it. The worst cases are the EF unit of work (no way to join
business writes through the provider) and the deployment SQL that the package does not ship.

| Area | Verdict |
|---|---|
| Registration helpers, options | Easy. One call per concern, named by package, and options validation catches bad combinations at startup. |
| EF interceptor | Easy. `AddPendingMessage(db, evt)` before `SaveChanges` is all a producer needs. |
| EF explicit unit of work | Hard. The provider cannot include business writes. |
| Npgsql unit of work | Easy, once you cast to `INpgsqlOutboxUnitOfWork`. |
| Dispatcher, retries, dead letters, replay | Easy. Retry accounting, dead-lettering and replay behaved exactly as the README says. |
| RabbitMQ publisher with MassTransit consumers | Medium. Raw JSON, topology off and a manual binding, all per endpoint. |
| MassTransit publisher | Easy. Consumers need nothing, and every stored format works through it. |
| Inbox (EF and Npgsql) | Easy. The same base class works for both. |
| Serializers, zstd dictionary | Easy to switch, but the contracts must carry codec attributes. |
| Split, partitioning, DeleteMessage | Easy to turn on. The schema is your job, and the scripts are not in the package. |
| LISTEN/NOTIFY, WAL watcher | Easy. A notifier you forget to pass costs latency silently. |
| Telemetry | Medium. The instruments are good, but traceparent needs a recording listener, which the README does not say. |
| Documentation | Complete but dense. Every guarantee is there, mixed with measurement detail, and there is no quick start. |

## What was easy

- **The at-least-once story is explained before you need it.** The README says what is guaranteed and what is not:
  no exactly-once, no per-entity order, duplicates on a crash between publish and save. The samples just followed it.
  The version field on the order events and the stale-event check in the shipping consumer come straight from the
  "No per-entity ordering" bullet.
- **`InboxConsumer<T>` is the best part of the API.** Write `ConsumeMessage`, add rows to `session.DbContext` (EF) or
  enlist commands on `session.Transaction` (Npgsql), and the marker and the business write commit together. The same
  base class serves both persistence paths and every message format, because the key is `OutboxMessageId` in the body
  or MassTransit's `MessageId`. The forced redelivery was skipped by both consumers on the first run.
- **Publish results map cleanly to behaviour.** The fault-injecting publisher returns `Failed(error, retryAfter)` twice
  and then lets the message through, or returns `Rejected`. The dispatcher retried the first exactly twice
  (`retry_count = 2`, 1 s apart, as `RetryAfter` asked), and dead-lettered the second at once. `ReplayAsync` resent the
  dead letter with its id and content. `GetDeadLettersAsync` and `GetBacklogAsync` turned into admin endpoints in a few
  lines.
- **Options are cheap to change and safe.** `Billing:Serializer` (json, messagepack, messagepack-lz4,
  messagepack-native, memorypack, zstd-memorypack) and `Billing:WriterMode` (Array, Batch, Copy) are one line each. Five
  combinations passed the full smoke run, one of them with the WAL watcher off. `AddOutboxPartitioning` validation
  rejects a partition count that would grow too large before anything runs.
- **The WAL watcher, partitioning, Split and DeleteMessage needed no debugging.** Once `wal_level=logical` was set, the
  watcher created its publication and a temporary logical slot and streamed. The billing outbox was partitioned by
  day, and with `DeleteMessage` it was empty once dispatch caught up.
- **The MassTransit publisher hides the codec.** It decodes each row whatever its format and publishes the event
  object, so the shipping consumer of `PaymentCaptured` is ordinary MassTransit code.
- **Metric and span names are stable and documented** (`OutboxInstrumentation.MeterName`, `ActivitySourceName`). A
  `MeterListener` of a few lines was enough to show `messages_published`, `messages_retried`,
  `messages_failed_permanently`, `inbox.duplicates_detected` and `partition.headroom` moving as the scenarios ran.

## What was hard, with a suggestion for each

1. **The EF unit of work cannot include business writes.** `EFCoreOutboxUnitOfWorkProvider<T>.CreateUnitOfWorkAsync`
   creates a context from the factory and begins a transaction on it, and neither is exposed. An order update therefore
   cannot commit with its `OrderCancelled` through the provider. The workaround is the public constructor
   `new EFCoreOutboxUnitOfWork<T>(context, transaction, serializer, timeProvider, notifier)` around your own context. Its
   `DisposeAsync` then disposes your context, which is a surprise for a context you created and passed in. *Suggestion:*
   expose the context (`DbContext Context { get; }`, as `INpgsqlOutboxUnitOfWork` exposes `Connection`/`Transaction`), or
   add a provider overload that takes the caller's context and documents who disposes it.
2. **The deployment SQL is not in the package.** `outbox.sql` and `outbox-split.sql` are the documented way to create
   the schema on the Npgsql path, but `Princz.Outbox.Persistence.Npgsql.csproj` does not pack them. A NuGet user has to
   copy them from the repository; the sample links the repository's file into its output. *Suggestion:* embed them and
   expose `OutboxSchema.CreateSql(layout)`, next to `PostCreateSql` and `OutboxPartitioning.EnableSql`.
3. **Binary formats leak into the contracts assembly.** The README says an assembly that declares events references
   `Princz.Outbox.Abstractions` alone. With MemoryPack or MessagePack it also needs those packages, for
   `[MemoryPackable]` and `[MessagePackObject]`/`[Key]`. A MemoryPack contract also cannot simply derive from
   `OutboxEvent`. The id is a base-class member, so the sample implements `IOutboxEvent` directly, with
   `[MemoryPackIgnore, IgnoreMember]` on the explicit `CorrelationId`. *Suggestion:* say this in the README's
   rolling-deploy section, with a MemoryPack contract example.
4. **Traceparent needs a recording listener, and the README only implies it.** "A message enqueued under a recorded
   `Activity` stores its W3C traceparent" is accurate. But in an app without OpenTelemetry, ASP.NET Core creates no
   activity, and the rows silently store NULL. The sample adds an `ActivityListener` that samples everything.
   *Suggestion:* one sentence naming the cause (no `ActivityListener` or OpenTelemetry tracing configured, no traceparent).
5. **A notifier you forget costs latency, and nothing says so.** The interceptor and a hand-built unit of work take the
   notifier as a constructor argument. Leave it out and every message waits for the dispatcher's poll, with no warning.
   *Suggestion:* a debug log once per writer that has no notifier while a non-default notifier is registered, or a
   DI-resolving factory for the interceptor.
6. **`AddOutboxListenNotify` takes a data-source instance at registration time.** It cannot come from DI or from
   configuration bound later, and the caller has to dispose it. In a minimal-API `Program.cs` that means an
   `await using var` at the top level before `builder.Build()`. The same is true of the dispatch data source and of the
   RabbitMQ publisher, which has to be created asynchronously before the host. *Suggestion:* an overload taking
   `Func<IServiceProvider, NpgsqlDataSource>`.
7. **Expected publish failures log at Error.** The dispatcher logs `fail: Princz.Outbox.OutboxDispatcher` for every
   `Failed` publish, including ones that will be retried, and for `Rejected`. "No Error logs" can therefore not be an
   alert, and the smoke script has to filter the injected messages out. *Suggestion:* Warning for a failure that will be
   retried, and Error for dead-lettering.
8. **Dead letters carry no correlation id.** `OutboxDeadLetter` has the id, type, retry count, error and time. To find
   the dead letter of a given order, the smoke script queries `outbox_messages.correlation_id` directly. *Suggestion:* add
   `CorrelationId` to `OutboxDeadLetter`; the row already stores it.
9. **The RabbitMQ publisher and MassTransit consumers need careful per-endpoint setup.** The raw publisher sends no
   envelope, so each receiving endpoint needs `UseRawJsonDeserializer(..., isDefault: true)`,
   `ConfigureConsumeTopology = false` and a manual `Bind` to the exchange and routing key. The first version set raw JSON
   on the bus. That would have broken the `PaymentCaptured` endpoint, which receives MassTransit's envelope from the
   billing service, so the expanded sample sets raw JSON per endpoint. The README documents the pairing. A short code
   block there would save the trial and error.
10. **Small type mismatches.** `InboxConsumer<T>` wants `ILogger<InboxConsumer<T>>`, not the derived consumer's logger.
    `IInboxProcessingSession.Transaction` is a `DbTransaction`, so the Npgsql handler casts it to `NpgsqlTransaction`
    to build a command. `IOutboxUnitOfWorkProvider` returns `IOutboxUnitOfWork`, so the Npgsql producer casts to
    `INpgsqlOutboxUnitOfWork`. None of these is wrong, but each costs a look at the source.
11. **Wrapping a batch publisher is fiddly.** A decorator over `IOutboxBatchPublisher` has to split a batch, call the
    inner `PublishBatchAsync` on the part it passes and map the results back by index. That is fine for a sample, and
    worth a helper only if decorators become common (metrics, routing, test faults).
12. **The type registry is process-wide and static.** `MessageTypeHelper.Add` is idempotent for the same pairing and
    throws on a conflicting one, which is the right rule. But every process has to register every type it writes or
    dispatches, so the sample keeps the list in the contracts (`SampleEvents.All`) and registers it in each host.
13. **The README is long and mixes guarantees with measurements.** Everything needed is in it, but the minimal setup of
    each path is spread across sections such as "Durable processing", "Inbox transactions" and "Direct RabbitMQ
    publishing", next to experiment numbers. *Suggestion:* a quick-start section with one code block per path (EF
    producer, Npgsql producer, dispatcher with RabbitMQ, dispatcher with MassTransit, EF inbox, Npgsql inbox), linking to
    `samples/`.

## Not caused by the library

- On the first start, EF Core logs `fail:` lines for the missing `__EFMigrationsHistory` table and for the shipping
  database that does not exist yet. Both are expected (see `samples/README.md`).
- The repository-wide analyzers produce dozens of warnings in the sample projects (CA1515, MA0048 and others). They are
  not errors.
- `dotnet ef migrations add --project Shipping.Consumer` failed once with "Unable to retrieve project metadata" and worked
  with the `.csproj` path.
- A `PaymentCaptured` can reach shipping before its shipment exists. The consumer throws, and MassTransit's message
  retry delivers it again; the inbox rolls the marker back with the failed attempt.

## What was verified

- `dotnet build samples/Samples.sln -c Release`: no errors.
- `samples/smoke.sh`: all eight scenarios passed with 10 orders on the defaults (zstd-memorypack, Array, WAL watcher
  on), and with 3 orders for json/Batch, messagepack/Copy (WAL watcher off), messagepack-native/Array, memorypack/Batch
  and messagepack-lz4/Copy.
- The WAL watcher in a separate run: publication `outbox_wal`, a temporary logical slot, and one streaming WAL sender.
- `docker compose --profile apps up --build`: all six containers. One order became a pending payment, then a capture,
  then a paid shipment. The containers and images were removed afterwards.

Not run: the samples workflow in Latchkey CI and the library test suite. No library code changed.
