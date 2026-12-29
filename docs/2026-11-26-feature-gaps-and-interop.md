> **Archived 2026-12-02.** Copied from `docs/2026-11-26-feature-gaps-and-interop.md` at commit `9ee4f31`, branch origin/feat/health-checks (head b78c7f6), with `git show 9ee4f31:docs/2026-11-26-feature-gaps-and-interop.md`. Until this copy it existed only on unmerged branches. Apart from the notes dated 2026-12-01 and 2026-12-09 and four references to files that are no longer in the repository, the text below is unchanged: it is a historical record, not current guidance, and its relative links may not resolve here. The release notes link to it at this path. Since then G2 shipped in 0.2.0 as `Princz.Outbox.Diagnostics.HealthChecks`.

# Feature gaps against other libraries, streams, and interop (2026-11-26)

What Princz.Outbox lacks to be useful for many use cases, measured against the libraries a .NET team would otherwise
pick, plus where it stands on streams (RabbitMQ and Kafka) and on interop with MassTransit and Wolverine. This is an
analysis, not a plan: nothing here is built, measured or decided. Each gap ends with a design sketch that fits the
current architecture, so a plan can start from it once the owner picks an item.

## 1. Method and sources

- Compared with MassTransit 8/9 (transactional bus and consumer outbox), NServiceBus (outbox, transactional session),
  Wolverine 6 (durable inbox and outbox), DotNetCore.CAP and Brighter v10.
- Sources: the CAP README (github.com/dotnetcore/CAP), the NServiceBus outbox and transactional-session pages
  (docs.particular.net), the MassTransit outbox pages (masstransit.massient.com), Brighter's documentation and V10
  release notes, and the Wolverine 6 documentation as of 2026-11-09 (a local copy). Read on
  2026-11-26.
- The library side comes from `README.md`, `docs/performance/options.md`, `samples/README.md` and greps of the source
  at `aad4fe8` plus the three merges after it (inbox processor, Stryker, ProtoPromise).
- Not checked: competitor claims beyond their own documentation, and any estimate below. None of it is measured.

## 2. Where the library is already ahead

Worth keeping in view, because the gaps below should not cost these:

- **An inbox for any transport.** `InboxProcessor.ProcessAsync` deduplicates inside the handler's transaction for
  RabbitMQ.Client, Kafka, NATS or anything else; `InboxConsumer<T>` is its MassTransit wrapper. MassTransit's and
  NServiceBus's inboxes work only inside their own pipelines.
- **Outages do not spend retries of fresh messages.** `Outage`, `Unavailable`, `Interrupted` and `NotSent` are separate
  outcomes, and a fresh batch with no success pauses dispatch instead of charging its messages. A message that already
  waits for a retry is charged for `Unavailable`, never for `Outage`. The other libraries retry with their normal policy.
- **Separate lanes for fresh messages and retries**, so a retry backlog does not slow fresh dispatch (E1).
- **Wake-ups without producer cost**: the WAL watcher wakes the dispatcher from logical replication, with no NOTIFY
  lock in producer commits (E13).
- **Two table layouts and two completion modes** (SingleTable or Split; mark processed or delete), chosen by
  measurement.
- **Measured throughput and allocation**, with harnesses that compare it against MassTransit, Wolverine and CAP-style
  designs (`benchmarks/Outbox.Comparisons`).
- **Wire formats for MassTransit and Wolverine consumers** from stored JSON without a re-serialize (section 6).

## 3. Summary table

Ranked by how many use cases each gap blocks, then by cost. Effort is a guess in working days for one person,
including tests and docs, not including measurement runs.

| # | Gap | Who has it | Blocks | Effort | Risk |
|---|---|---|---|---|---|
| G1 | .NET 11 run and target next to .NET 10 | competitors ship per runtime | nothing today (a `net10.0` package runs on .NET 11) | 1-3 | low |
| G2 | Health checks | Wolverine, Brighter, CAP | Kubernetes readiness and liveness | 1-2 | low |
| G3 | Custom headers per message | all | tenant ids, schema versions, routing metadata | 3-5 | medium (schema) |
| G4 | Delayed or scheduled delivery | all five | timeouts, reminders, sagas | 3-5 | medium |
| G5 | Message expiry (time to live) | Wolverine, MassTransit, NServiceBus | time-sensitive events | 2-3 | low |
| G6 | Ordering per key | Wolverine (GroupId, partitioning), Kafka users expect it | aggregates whose events must stay in order | 10-15 | high |
| G7 | Azure Service Bus and Amazon SQS/SNS publishers | all | cloud deployments on Azure or AWS | 4-6 each | medium |
| G8 | Dead-letter administration endpoints | CAP dashboard, ServicePulse, Wolverine `IDeadLetters` | operators without database access | 3-5 | low |
| G9 | A handler-side outbox in one call | MassTransit consumer outbox, NServiceBus outbox | handlers that write data and send messages | 3-5 | medium |
| G10 | Claim check for large payloads | Brighter, Wolverine | payloads above the broker limit | 4-6 | medium |
| G11 | Multi-tenancy | Wolverine (database per tenant, conjoined) | SaaS hosts | 8-12 | high |
| G12 | SQL Server (then MySQL) | CAP, MassTransit, Wolverine, NServiceBus, Brighter | every team not on PostgreSQL | 20-30 | high |
| G13 | CloudEvents wire format | Brighter | Dapr, Knative, Event Grid consumers | 2-3 | low |
| G14 | Payload encryption | NServiceBus, Brighter (transforms) | regulated data on a shared broker | 2-4 | low |
| G15 | A public test harness | MassTransit `ITestHarness`, Wolverine tracked sessions | users' own tests | 2-3 | low |
| G16 | More brokers: Google Pub/Sub, Redis Streams, Pulsar | CAP (Redis Streams, Pulsar), Brighter | smaller audiences | 4-6 each | medium |

Not worth chasing: sagas, handler routing, an HTTP endpoint model and a mediator. Those make a service bus. The
README positions the library under MassTransit or Wolverine, not instead of them, and the interop work (section 6)
is the better way to reach those users.

## 4. The gaps in detail

### G1. A .NET 11 target next to .NET 10

- **No older target.** Support for .NET 8 (LTS) and .NET 9 (STS) ended on 10 November 2026, so a `net8.0` target is
  not worth adding. Competitors that still list it (CAP lists .NET 8, 9 and 10) target a runtime without security
  fixes.
- **What is missing.** .NET 11 shipped in November 2026 (this machine has SDK 11.0.100 and runtime 11.0.0), and the
  supported runtimes are now .NET 10 (LTS) and .NET 11 (STS). Every project targets `net10.0` only. A `net10.0`
  package runs on .NET 11 as it is, so nothing is blocked; a second target only matters when a dependency ships
  .NET 11-only builds or the library wants a .NET 11 API.
- **Design sketch.** Run the suite on the .NET 11 runtime first (`DOTNET_ROLL_FORWARD=Major` or a test project that
  targets `net11.0`) to find breaks. Add `net11.0` to `<TargetFrameworks>` only when EF Core 11 and Npgsql 11 are
  wanted, since the EF and Npgsql packages then differ per target and the migrations must still compare equal to
  `outbox.sql`.
- **Risk.** The performance numbers were taken on .NET 10; .NET 11 numbers need their own baseline. Describe .NET 11 as
  supported, not as measured.

### G2. Health checks

- **What is missing.** No `IHealthCheck`. The metrics exist (`outbox.oldest_pending_age`, `PublisherOutages`,
  `outbox.transaction_duration`), but Kubernetes needs a health endpoint.
- **Design sketch.** A small package, or a type in `Princz.Outbox` behind `Microsoft.Extensions.Diagnostics.HealthChecks`
  (which is in the shared framework for ASP.NET Core but a separate package otherwise; check the core's
  "no hosting" rule in `PackageBoundaryTests` before choosing). `AddOutboxHealthChecks(o => { o.MaxPendingAge = ...; })`:
  - degraded when the oldest pending message is older than a threshold;
  - unhealthy when dispatch is in an outage longer than a threshold, or the dispatcher's last batch ended longer ago
    than `PollInterval` plus a margin while rows are pending;
  - one check per publisher for its connection state (the AMQP 1.0 publisher now owns its connection, so it can
    report it).
- **Tests.** Unit tests on the state machine; one container test per publisher for the connection state.

### G3. Custom headers per message

- **What is missing.** A message carries only the fixed headers (message id, type, content type and encoding,
  correlation id, traceparent). Users cannot add a tenant id, a schema version, a source or a routing hint.
- **Design sketch.**
  - An optional `IOutboxHeaders` on the event (`IReadOnlyList<KeyValuePair<string, string>> OutboxHeaders`), or a
    `headers` parameter on `AddOutboxMessage`. The interface keeps the enqueue API unchanged, like `IOutboxCorrelated`.
  - Storage: one nullable `jsonb` or `bytea` column (`headers`) in the immutable part (records table under Split).
    Null costs nothing for rows without headers, which keeps the current measurements valid for them.
  - Each publisher maps the pairs to its broker's headers (AMQP 0.9.1 headers table, AMQP 1.0 application properties,
    Kafka and NATS headers). The library's own names win on a clash, and a clash is rejected at enqueue.
- **Risk.** A schema change: both layouts, the migrations, `outbox.sql`, `outbox-split.sql`, the partitioning SQL and
  the column lists of every store. The repository's library rules file (deleted in `c685dd8`) listed everything a
  schema change touches.
- **Measure.** A producer-lane row with and without headers.

### G4. Delayed or scheduled delivery

- **What is missing.** "Send this in 30 minutes" or "at 09:00". All five competitors have it; it is what timeouts,
  reminders and saga deadlines use. Today only the AMQP 1.0 publisher can delay, per type (`DeliveryDelayForType`),
  and only on quorum queues.
- **Design sketch.** The rows already have the column it needs: `next_retry_at` is a "not before" time, and the retry
  lane already claims rows whose time has come, earliest first (`IX_outbox_messages_due`).
  - API: `AddOutboxMessage(message, deliverAt: DateTimeOffset)` or an `IOutboxScheduled` interface on the event.
  - A scheduled row is written with `next_retry_at = deliverAt` and a retry count of zero, so the fresh lane skips it
    and the retry lane publishes it when due. The retry accounting must not count that first wait as an attempt.
  - A replay of a dead-lettered scheduled message sends it at once, as a replay does today.
- **Risk.** The retry lane polls every `RetryPollInterval` (1 s), so a scheduled message is late by up to that. Many
  scheduled rows due at once compete with real retries in one lane; measure with a burst of due rows.
- **Not this.** A broker-side delay (RabbitMQ's delayed-message plugin, Azure Service Bus scheduled messages) is an
  alternative per publisher, but it makes the broker hold the message, so a later cancellation is impossible. The
  database version can offer `CancelScheduledAsync(messageId)` cheaply.

### G5. Message expiry

- **What is missing.** "Drop this if it is not sent within 10 minutes" (Wolverine `DeliverWithin`). Today a message is
  sent however late it is.
- **Design sketch.** An optional `expires_at` (nullable `timestamptz`, mutable part not needed). The dispatcher
  checks it on claim: an expired row is completed as `Expired` (a new outcome, counted in a new counter) instead of
  published. Publishers that support a broker TTL (AMQP `expiration`, AMQP 1.0 `absolute-expiry-time`, Azure Service
  Bus `TimeToLive`) also send it, so the broker drops it if a consumer is slow.
- **Combine with G3.** If headers land first, expiry can be a reserved header instead of a column, at the cost of a
  parse on claim. A column is simpler and cheaper.

### G6. Ordering per key

- **What is missing.** The README says there is no ordering per entity: batches publish concurrently and retries go to
  another lane. Wolverine orders by `GroupId` with partitioned processing, and Kafka users expect order within a key.
  This is the most requested guarantee in event-driven systems (an order's or an account's events in sequence).
- **Design sketch.** Opt-in per message: an ordering key (`IOutboxOrdered.OrderingKey`, a string or a 64-bit hash).
  - Storage: a nullable `ordering_key` column with an index on (`ordering_key`, id) for unfinished rows.
  - Claim: a keyed row is claimable only if no earlier unfinished row with the same key exists. One way: claim
    `DISTINCT ON (ordering_key)` the earliest unfinished row per key, under the same `SKIP LOCKED`, so two lanes never
    take two rows of one key. Rows without a key keep the current claim.
  - Retries: a failed keyed row blocks its key's later rows until it is published or dead-lettered (head-of-line
    blocking per key, as Kafka consumers have). A dead-lettered keyed row must not unblock silently: make the owner
    choose between "skip and continue" and "stop the key".
  - Publishing: messages of one key go in claim order on one channel (RabbitMQ) or with the key as the Kafka key, so
    the broker keeps the order.
- **Risk.** High. It changes the claim query, the retry lane and the batch publishing order, which are the most
  measured parts of the library. It needs its own design document, a TLA+-style argument or a model test for "no two
  rows of a key in flight", and a measurement of the claim cost with many keys and with one hot key.
- **Cheaper interim.** Document the version-and-discard consumer pattern (already in the README) with a sample, and
  let Kafka users key by a chosen field (today only `KeyByCorrelationId`). A `KeyForMessage` delegate gives per-key
  partition placement without the dispatch-order guarantee, and says so.

### G7. Azure Service Bus and Amazon SQS/SNS publishers

- **What is missing.** Every competitor publishes to both; they are the default brokers on Azure and AWS.
- **Design sketch.** One package each, behind `IOutboxPublisher` and `IOutboxBatchPublisher`, following the Kafka and
  NATS publishers:
  - `Princz.Outbox.Transport.AzureServiceBus` (Azure.Messaging.ServiceBus): `ServiceBusSender` per entity,
    `CreateMessageBatchAsync` for the batch path, `MessageId` = row id (which lets Service Bus duplicate detection
    drop a republish inside its window, a broker-side inbox for free), `CorrelationId`, `ApplicationProperties` for
    the headers. Map `ServiceBusException.Reason` to outcomes: `ServiceTimeout` and `ServiceBusy` to `Unavailable`,
    `MessagingEntityNotFound` to `Failed`, `MessageSizeExceeded` to `Rejected`, `QuotaExceeded` to `Failed` with a
    `RetryAfter`.
  - `Princz.Outbox.Transport.AmazonSqs` (AWSSDK.SQS, optionally SNS): `SendMessageBatch` of up to 10, the row id as
    `MessageDeduplicationId` on FIFO queues, message attributes for the headers, 256 KB limit (claim check, G10).
- **Tests.** Azure has an emulator image for Service Bus; SQS has LocalStack. Both run as Testcontainers.
- **Measure.** A publisher-lane row each, against the emulators (not comparable to the cloud; say so).

### G8. Dead-letter administration

- **What is missing.** `GetDeadLettersAsync` and `ReplayAsync` exist as APIs only. CAP ships a web dashboard,
  NServiceBus has ServicePulse, Wolverine has `IDeadLetters` plus a console.
- **Design sketch.** Not a UI. A package with minimal-API endpoints that the host maps behind its own authorization:
  `MapOutboxAdmin("/outbox")` with list (paged, filter by type and error), get one, replay one or many, delete one or
  many, and counts per state. JSON only; a UI can come later or from the community. Deletion needs a store method
  that does not exist yet.
- **Risk.** Replaying a large dead-letter set at once floods the fresh lane; cap a request and report the rest.

### G9. A handler-side outbox in one call

- **What is missing.** MassTransit's consumer outbox and NServiceBus's outbox make "consume, write data, send messages,
  deduplicate" one setting. Here the user combines `InboxProcessor` (or `InboxConsumer<T>`) with a unit of work by
  hand; the session's transaction and the outbox writer must be the same one.
- **Design sketch.** `InboxProcessor.ProcessAsync` overloads whose handler receives an outbox unit of work bound to
  the session's transaction (Npgsql: the session's connection and transaction; EF: the session's `DbContext`, where
  `AddPendingMessage(db, message)` already works). Commit writes the marker, the business rows and the outgoing rows
  together. `InboxConsumer<T>` gets the same through its `ConsumeMessage` session.
- **Check first.** Whether the EF inbox session's `DbContext` with the interceptor already does this; if so, the gap
  is a README example and a sample, not code.

### G10. Claim check for large payloads

- **What is missing.** A payload above `MaxMessageBytes` is dead-lettered. Brighter (Azure Blob, S3, MongoDB) and
  Wolverine store large payloads aside and send a reference.
- **Design sketch.** An `IOutboxPayloadStore` seam in the Abstractions. On enqueue, a payload above a threshold is
  written to the store and the row keeps a reference (a header from G3, or a small JSON body). Consumers resolve it
  through a helper next to `InboxProcessor`. Packages for Azure Blob and S3.
- **Risk.** The blob write is outside the database transaction: a rolled-back transaction leaves an orphan blob (needs
  cleanup by age), and a blob must outlive every redelivery (lifetime at least the inbox retention).

### G11. Multi-tenancy

- **What is missing.** No tenant concept. Wolverine supports a database per tenant and a tenant column.
- **Design sketch.** A tenant id as a header (G3) covers the "conjoined" case. A database per tenant needs one
  dispatcher that loops over several data sources: a registry of data sources, one lane set per tenant or a shared
  pool with fairness, metrics tagged by tenant. That is a large change to hosting and connection budgeting.
- **Advice.** Do G3 first and document running one dispatcher deployment per tenant database; build the multi-source
  dispatcher only if a user asks.

### G12. SQL Server, then MySQL

- **What is missing.** PostgreSQL only. CAP, MassTransit, Wolverine, NServiceBus and Brighter all support SQL Server;
  most support MySQL.
- **Why it is the biggest item.** The backlog of 2026-11-08 already defers it
  because `Guid.CreateVersion7` sorts badly in SQL Server's `uniqueidentifier` order. Beyond the ids:
  - the claim (`FOR NO KEY UPDATE SKIP LOCKED` becomes `WITH (UPDLOCK, READPAST, ROWLOCK)`, with different lock
    escalation behavior);
  - the save-and-claim round trip, `UNNEST` writers (table-valued parameters or `OPENJSON` instead), partitioning,
    retention, both layouts, the inbox's `ON CONFLICT DO NOTHING` (`MERGE` or a caught 2627);
  - the WAL watcher and LISTEN/NOTIFY have no direct equivalent (Change Tracking or polling only);
  - every measurement that justifies a default was taken on PostgreSQL.
- **Design sketch.** A `Princz.Outbox.Persistence.SqlServer` package behind the existing store and writer seams
  (the package-split plan of 2026-11-12 already provides for a host that implements the seam). Store ids
  in a byte order SQL Server sorts by time (the backlog's note). Start with SingleTable, mark processed, polling only.
- **Advice.** Only if a real user needs it; it doubles the test matrix.

### G13. CloudEvents wire format

- **What is missing.** CloudEvents is the format Dapr, Knative and Azure Event Grid read. Brighter supports it.
- **Design sketch.** One more `OutboxWireFormats` entry (`.CloudEvents<T>(c => c.Source("..."))`) in binary mode:
  the payload as stored, `ce-id` = row id, `ce-type` = type name, `ce-source` from the option, `ce-time` from the id,
  `ce-traceparent`. Binary mode needs no re-serialize, which keeps the stored-bytes design.

### G14. Payload encryption

- **What is missing.** NServiceBus encrypts message properties; Brighter has message transforms.
- **Design sketch.** A codec next to Zstd: `Princz.Outbox.Encryption.Aes` (AES-GCM with a key id in the encoding
  field, so keys can rotate). The serializer pipeline already supports an encoding step; check that the codec seam
  allows a keyed transform.

### G15. A public test harness

- **What is missing.** The test project has `MemoryOutboxStore` and in-memory publishers; users have nothing.
- **Design sketch.** `Princz.Outbox.Testing`: an in-memory store, a recording publisher with outcome injection
  (`Fail`, `Outage`, `Unavailable`), and a `DrainAsync()` that runs the dispatcher until the store is empty, so a
  user's test can assert "this request published these messages" without containers.

### G16. More brokers

Google Pub/Sub, Redis Streams and Apache Pulsar (CAP has the last two). Each is one publisher package, as in G7.
Lower priority because their audiences are smaller.

## 5. Streams: RabbitMQ and Kafka

### RabbitMQ streams

- **What works today.** A RabbitMQ stream is a queue type (`x-queue-type: stream`). The AMQP 0.9.1 publisher can
  publish to an exchange bound to a stream, and the AMQP 1.0 publisher can address a stream like any queue, with
  confirms and the normal outcome mapping. The AMQP 1.0 publisher already sends `subject` and application properties,
  which stream consumers can filter on the server (RabbitMQ 4.1 and 4.2, README "Publishing over AMQP 1.0"). No test
  covers a stream queue as the target; add one per publisher.
- **What is missing.**
  1. **The native stream protocol** (`RabbitMQ.Stream.Client`), which is much faster than AMQP for high-volume
     publishing, and **super streams** (partitioned streams, routed by a key, like Kafka partitions). A
     `Princz.Outbox.Transport.RabbitMqStream` package would follow the Kafka publisher's shape. Super streams need a
     routing key per message, which is the same question as G6 (a `KeyForMessage` delegate).
  2. **Broker-side deduplication.** The stream protocol drops a republish when the producer sends a publishing id
     not above the last one it confirmed for that producer name. That would make outbox republishes free of
     duplicates, but only if publishing ids rise strictly per producer. The dispatcher publishes batches concurrently
     and retries in another lane, so ids do not rise in publish order, and the broker would drop real messages.
     Usable only with a single ordered publisher per producer name (one lane, no concurrent batches), or with the
     ordering work of G6. Do not enable it without that: it loses messages silently.
- **Consumer side.** Stream consumers track offsets; the inbox still deduplicates by message id. A README example
  for a stream consumer with `InboxProcessor` (store the offset only after the task completes, as for Kafka) is enough.

### Kafka

- **What works today.** Two publishers (Confluent.Kafka and Dekaf), `acks=all` and idempotence on, topic per type,
  wire formats for MassTransit riders and Wolverine, `KeyByCorrelationId` for keyed partitioning.
- **What is missing.**
  1. **A key of the user's choice.** Only the correlation id can be the key. A `KeyForMessage` delegate (type id and
     row to key bytes) gives per-entity partition placement. It does not give per-entity order on its own, because
     concurrent batches can publish two events of one key out of order and a retry goes later; the docs must say so
     until G6 exists.
  2. **Order per key end to end** (G6).
  3. **Schema Registry formats** (Avro, Protobuf, JSON Schema with the registry's wire prefix). Many Kafka shops
     require them. It fits as a serializer that writes the registry's 5-byte prefix and schema id; the publisher still
     sends stored bytes.
  4. **Tombstones and compaction.** A compacted topic needs a key and a null value to delete. The outbox cannot store
     a null payload today. A `Tombstone` message kind (key only) would serve event-carried state transfer.
  5. **Custom headers** (G3).
- **Not needed.** Kafka transactions (exactly-once producer). The outbox already gives at-least-once with
  deduplication by message id, and Kafka transactions would not cover the database write anyway.
- **Alternative users will ask about.** Debezium's outbox event router reads an outbox table through CDC. The WAL
  watcher already uses logical replication; documenting "use Debezium on these columns" as a supported alternative
  would cost a page, not code.

## 6. Interop with MassTransit and Wolverine

### How mature it is

- **Publishing to MassTransit and Wolverine consumers: mostly done.** `OutboxWireFormats` sends the MassTransit
  envelope, MassTransit raw JSON, Wolverine native, Wolverine's MassTransit interop mode and Wolverine raw JSON, from
  stored JSON without a re-serialize, on the AMQP 0.9.1, AMQP 1.0, Kafka (both clients) and NATS publishers. Missing
  destinations are failures with their own retry window; start-up checks catch misconfiguration. Plus
  `MassTransitOutboxPublisher` (through `IBus`, slower: 2,811 against 7,408 msg/s in the publisher comparison) and
  `WolverineOutboxPublisher` (through configured Wolverine endpoints).
- **Consuming: done with EF Core.** `InboxConsumer<T>` covers MassTransit consumers, and `UseHandlerInbox<TContext>()` covers
  Wolverine handlers. Without EF Core a Wolverine handler calls `InboxProcessor` by hand.
- **Ease of use: the weak part.** The README section is correct but long, and a first-time user must get several
  things right at once: JSON settings the consumer reads (no string enums), JSON storage with no encoding for every
  formatted type, every type id registered in the dispatcher, the consumer's topology (MassTransit's interface
  exchanges, `UseRawJsonDeserializer()`, `UseMassTransitInterop()`, `DefaultIncomingMessage<T>()`), and a migration
  order for types that already have rows. Most mistakes show up as consumer faults while the outbox reports
  `Published`.
- **Doc drift found (fixed 2026-12-01).** `README.md:532` said only the AMQP 0.9.1 publisher reads `WireFormats` and
  "the other publishers follow"; the AMQP 1.0 and Kafka publishers read it too, and the NATS publisher its
  Wolverine formats. The sentence now lives in `docs/guide.md` and names every reader; see
  [MassTransit and Wolverine consumers](guide.md#masstransit-and-wolverine-consumers) and
  [Wire formats on Kafka and NATS](guide.md#wire-formats-on-kafka-and-nats).

### What would make it easier

1. **Presets that apply both sides.** For example `formats.MassTransitDefaults(typeof(OrderPlaced).Assembly)`, which
   registers every event type of an assembly with the MassTransit envelope and `Publish()`, and an
   `AddOutboxJsonForMassTransit()` that sets the JSON options MassTransit reads. The same for Wolverine. Fewer choices
   per type, fewer ways to get them wrong.
2. **A start-up check against the consumer's expectations.** The start-up check already validates each type's
   serializer. Extend it: warn when the outbox's `JsonSerializerOptions` contain a string enum converter, when a
   formatted type is stored with an encoding, or when a type id is not registered, before the first message is sent.
3. **A Wolverine inbox middleware.** `opts.Policies.AddMiddleware<InboxMiddleware>()` (or a handler policy) that runs
   the handler through `InboxProcessor` keyed on the envelope id, so a Wolverine handler gets deduplication with one
   line, as `InboxConsumer<T>` gives a MassTransit consumer. Check how it composes with Wolverine's own transactional
   middleware (`AutoApplyTransactions`) and EF integration: the handler's `DbContext` must use the inbox session's
   transaction.
4. **A MassTransit inbox filter instead of a base class.** `cfg.UseConsumeFilter(typeof(InboxFilter<>), context)`
   lets existing consumers keep `IConsumer<T>` and gain deduplication without inheriting `InboxConsumer<T>`. The
   filter opens the inbox session on the scoped `DbContext`, so the consumer's `SaveChangesAsync` joins it. This is
   how MassTransit's own EF consumer outbox works.
5. **Interop samples.** `samples/` already has four apps (Orders.Api, Orders.Worker, Shipping.Consumer,
   Billing.Service) over RabbitMQ with MassTransit consumers. It does not show `WireFormats` to an unmodified
   MassTransit consumer, any Wolverine consumer, Kafka or NATS, or `InboxProcessor` outside MassTransit. Adding a
   `Wolverine.Consumer` (wire format plus the middleware from point 3) and a `Kafka.Consumer` (`InboxProcessor` with
   offset handling) to the same compose file would cover most first questions. A full new sample application is not
   needed; extend the one that exists and keep `Outbox.SampleApps` measuring it.
6. **A migration guide.** "From MassTransit's EF outbox to Princz.Outbox" and "next to Wolverine": which registration
   replaces which, what to do with rows still in the old outbox, how to run both during the switch (consumers first,
   producers last, as the Wolverine docs advise for its own migration).

**Status (2026-12-09).**

- **Idea 2: done.** `AddOutboxWireFormats` registers a start-up check (`OutboxWireFormatsCheck` in
  `Princz.Outbox/Interop/OutboxWireFormatsServiceCollectionExtensions.cs`). It fails the start when a formatted type has
  no type id registered with `MessageTypeHelper.Add`, when its serializer is not `SystemTextJsonOutboxSerializer` (JSON
  with no encoding), or when the registered built-in RabbitMQ, Kafka or NATS publisher does not carry the same
  `WireFormats` registry. It logs a warning when a type's JSON options hold a `JsonStringEnumConverter`. The warning
  holds for both consumers at their defaults: neither MassTransit 8's `SystemTextJsonMessageSerializer` (8.3.6 and
  8.5.12) nor Wolverine 6.59.1's `SystemTextJsonSerializer.DefaultOptions()` adds a string-enum converter, so both read
  enums as numbers only.
- **Idea 3: option B built** (2026-12-29) as `UseHandlerInbox<TContext>()` in the package `Princz.Outbox.Inbox.Wolverine`; see
  [Wolverine handlers](guide.md#wolverine-handlers). It sets the order itself and turns a missing RabbitMQ message id into an
  error. The findings before it was built: a spike (`WolverineInboxClaimTests`) shows that a Before middleware can
  claim the marker with `TryClaimInboxAsync` on the handler's `DbContext` inside the transaction of Wolverine's EF Core
  middleware, and return `HandlerContinuation.Stop` on a duplicate: the transaction is open when the middleware runs,
  a duplicate is acknowledged without an error, a failing handler rolls the marker back, and an empty envelope id fails
  the delivery. On RabbitMQ a message with no parsable message id gets a new envelope id on every delivery
  (`RabbitMqEnvelopeMapper`), so such a producer's redeliveries are not deduplicated. Conditions: the EF middleware's
  Eager mode, database-backed Wolverine message persistence (Eager mode needs it), and `AutoApplyTransactions()` called
  before `AddMiddleware`. Wolverine's own durable inbox (`UseDurableInbox`) needs
  the same database-backed persistence, so the choice between the two is not about that dependency: option B shares
  its markers with `InboxConsumer<T>` and the other consumers of this library, and the durable inbox keeps a second
  inbox table of its own.
- **Idea 4: done** as `InboxFilter<T>`, added per consumer with an explicit consumer id rather than through
  `UseConsumeFilter`, which closes the filter over the message type only. See
  [A MassTransit filter instead of the base class](guide.md#a-masstransit-filter-instead-of-the-base-class).
- **Idea 1, presets: deferred.** The start-up check covers most misconfiguration, and an assembly scan registers types
  no consumer reads. Revisit on a user request.
- **Idea 5, samples: deferred.** A Wolverine consumer sample can now use idea 3; a Kafka consumer adds a
  broker to the sample compose file and to `Outbox.SampleApps`.
- **Idea 6, migration guide: deferred** until someone migrates; `docs/integrations.md` covers consuming today.
- **G13, CloudEvents: deferred**; no user is asking for it.

### Replacing MassTransit's or Wolverine's outbox or inbox modules

- **MassTransit bus outbox: feasible as a drop-in for the common subset.** MassTransit's bus outbox replaces the
  scoped `IPublishEndpoint` and `ISendEndpointProvider` with versions that write to the `DbContext`. A
  `UsePrinczOutbox<TDbContext>()` could register a scoped `IPublishEndpoint` that calls
  `OutboxSaveChangesInterceptor.AddPendingMessage(db, message)` and a dispatcher that publishes with the MassTransit
  wire format. Application code keeps calling `publishEndpoint.Publish(new OrderPlaced(...))`. Limits: only
  `Publish<T>(T)` and `Send` to a queue address map cleanly; pipe configurators that set headers, a TTL or a schedule
  need G3, G4 and G5 first; the message must implement `IOutboxEvent` or get its id from MassTransit's `MessageId`.
  Value: users keep MassTransit for consuming and swap only the outbox, getting this library's throughput and outage
  handling. This is the most promising "replace" option.
- **MassTransit consumer outbox and inbox: feasible** with the consume filter of point 4 plus G9. MassTransit's
  dedup key is its `MessageId`, which equals the row id for messages this library sent and differs for messages
  MassTransit sent itself; the filter must key on the transport message id, as `InboxConsumer<T>` does.
- **Wolverine's durable outbox and inbox: not recommended.** Wolverine's durability is built into its runtime (the
  message store, the durability agent, leader election, envelope persistence, its EF and Marten transactional
  middleware). Replacing it means implementing Wolverine's message-store interfaces, which change between minor
  versions and include much that this library does not do (scheduled jobs, node assignment, dead-letter storage).
  Better: users who keep Wolverine publish through this library with wire formats (already done) and consume with
  the inbox middleware of point 3.
- **Licence angle.** MassTransit v9 is commercial; v8 is Apache-2.0. A team that stays on MassTransit 8 for
  consuming and replaces its outbox with this library avoids the v9 licence for that part. Worth one line in the
  README, without legal advice. Section 7 covers the licence, v8's end of support and the open-source fork.

## 7. MassTransit's licence, v8's end of support, and the open-source fork

### What the library depends on today

- `Princz.Outbox.Transport.MassTransit` references MassTransit 8.5.12 (`Directory.Packages.props`), which is
  Apache-2.0. Nothing in the library references the commercial v9.
- The integration has two layers, and only one of them depends on MassTransit's packages:
  - **Wire level** (`OutboxWireFormats` on the AMQP 0.9.1, AMQP 1.0, Kafka and NATS publishers). The publishers write
    the MassTransit envelope or raw JSON themselves and reference no MassTransit package. Any consumer that reads
    MassTransit's wire format reads it: v8, v9, or a fork. The licence question does not touch this layer. It is also
    the faster path: 7,408 msg/s against 2,811 msg/s for publishing through `IBus` in the publisher comparison
    (`benchmarks/Outbox.Comparisons/results/publishers-final`).
  - **Package level**: `MassTransitOutboxPublisher` (publishes through `IBus`) and `InboxConsumer<T>` (a MassTransit
    consumer base class). These compile against MassTransit 8.5.12.

### The licence and the end of v8 support

- MassTransit v9 needs a paid licence at run time (`MT_LICENSE`, `MT_LICENSE_PATH` or `cfg.SetLicense(...)`), also on
  CI agents that run integration tests.
- v8 stays Apache-2.0, and that grant on the published v8 packages cannot be withdrawn. 8.5.12 shipped on 21 October
  2026.
- When v9 was announced (April 2025), the vendor promised security patches and critical fixes for v8 "through at
  least the end of 2026". Its current documentation gives no end date. From January 2027, assume v8 may receive no
  more fixes. Then the package-level integration depends on a library that may go unpatched.
- If this library moved its MassTransit package to v9, every user of that package would need a MassTransit licence.

### The open-source fork: OpenTransit

- **Where.** github.com/OpenTransitLab/OpenTransit, "a free, open-source fork of MassTransit v8 for .NET 10+, built as
  a community alternative after MassTransit v9 went commercial". It is the only fork with activity found on
  2026-11-26.
- **State on 2026-11-26** (read through GitHub's and NuGet's APIs):
  - 137 stars, 6 forks, 0 open issues;
  - no GitHub releases, and no NuGet packages found under its own name or owner;
  - the recent commits (to 28 October 2026) are mostly merges of upstream MassTransit's v8 development branch, plus
    "Ported RabbitMQ reconnect fixes from version 9" and an update to 8.5.12;
  - the README, package names and namespaces are still MassTransit's.
- **What that means.** Today it is a v8 mirror kept patched by one maintainer, not a separate product. There is
  nothing different to integrate with: its API is v8's. If it starts publishing its own packages (new package ids,
  same namespaces), the existing code compiles against it unchanged; only a second package build is needed.
- **The signal to act on.** Published packages and patches that continue after upstream v8 support ends. Until both
  happen, integrating with the fork would mean depending on an unreleased repository.

### What to do

1. **Make the wire-level interop the primary MassTransit path,** and say so first in the README. It works with
   every MassTransit variant, needs no licence and is faster. Keep `MassTransitOutboxPublisher` for teams that need
   MassTransit's own send pipeline.
2. **Keep the package on v8 and cap it below 9.0.** Today `Directory.Packages.props` pins `8.5.12`, which NuGet reads
   as `>= 8.5.12` with no upper bound, so a user's own reference to v9 is accepted. Declare the range `[8.5.12,9.0)`
   in the package's dependency so NuGet never resolves v9 for it, and record the cap in the release notes.
3. **Keep the MassTransit-dependent code small and in one package.** Only `MassTransitOutboxPublisher` and
   `InboxConsumer<T>` (and later the bus-outbox drop-in and the inbox filter from section 6) depend on MassTransit's
   API. That keeps a second build against OpenTransit, or a later removal, cheap.
4. **Watch OpenTransit.** Check in January 2027, after upstream v8 support is due to end: if the fork ships packages
   and keeps patching, add a `Princz.Outbox.Transport.OpenTransit` build of the same source.
5. **Give Wolverine more weight.** It is MIT-licensed, so teams leaving MassTransit for licence reasons often go
   there. The Wolverine inbox middleware and the Wolverine sample (section 6, points 3 and 5) move up.
6. **The MassTransit bus-outbox drop-in (section 6) becomes more valuable.** Teams that stay on free v8 for consuming
   can swap only the outbox for this library. Build it against the v8 API so it also runs on OpenTransit.

## 8. Recommended order

1. G2 (health checks), and a run of the suite on .NET 11 (G1): lowest risk; a `net11.0` target only when needed.
2. The interop ease-of-use items 1, 2 and 5 (presets, stronger start-up checks, samples), the README fix at line 532,
   and section 7's items 1 and 2 (wire level first in the README, the `[8.5.12,9.0)` cap): they make what already
   exists usable and keep users off the paid version.
3. G3 (headers), then G4 (delayed delivery) and G5 (expiry), which reuse the header or column work.
4. The Wolverine inbox middleware, then the MassTransit bus-outbox drop-in and the inbox filter (section 6), built
   against the v8 API.
5. G7 (Azure Service Bus, then SQS).
6. G6 (ordering per key) with its own design document, then the stream and Kafka key items that depend on it.
7. G12 (SQL Server) only on a real user's request.
8. In January 2027: check OpenTransit (section 7, item 4).

Each item needs a plan with tests and, for anything on the dispatch path, a measurement before it is described as
measured.

## 9. Not checked

- No competitor feature was tried; the comparison relies on their documentation.
- No item here is prototyped, and the effort column is a guess.
- The suite was not run on .NET 11 (G1), and the EF inbox session question (G9) was not checked.
- Whether the AMQP 0.9.1 and AMQP 1.0 publishers behave correctly against a stream queue is not tested.
- The OpenTransit facts are from one day's reading of its repository; its maintainers were not asked about plans.
