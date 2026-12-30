# Chapter 10: Durable Messaging Model (Inbox, Outbox, Durability Agent)

## Core Idea
Wolverine gets reliable "store and forward" without 2-phase commit: outgoing messages are persisted in your application database in the same transaction as your business writes (transactional **outbox**), and incoming messages are persisted on receipt and tracked until handled (transactional **inbox**). A background **DurabilityAgent** (hosted service registered by `UseWolverine()`) relays outbox rows, recovers orphaned rows from dead nodes, replays dead letters and expires old rows. MassTransit equivalent: the EF Core outbox (`AddEntityFrameworkOutbox<T>()`, bus outbox) and inbox tables; Wolverine also covers local queues and applies the inbox to every transport.

## Frameworks Introduced
- **Three enabling steps**: (1) configure message storage (`PersistMessagesWithPostgresql(conn)`), (2) enroll endpoints as durable, (3) enable transactional middleware or an outbox publishing service (ch11).
- **Durable outbox enrollment**: per endpoint `.UseDurableOutbox()`; globally `opts.Policies.UseDurableOutboxOnAllSendingEndpoints()`.
- **Durable inbox enrollment**: per endpoint `.UseDurableInbox()`; globally `opts.Policies.UseDurableInboxOnAllListeners()`.
- **Durable local queues**: `opts.Policies.UseDurableLocalQueues()`, `opts.LocalQueue("x").UseDurableInbox()`, or conventional routing with `.CustomizeQueues(...)`.
- **Dead letter storage** (`wolverine_dead_letters`), queryable/replayable through `IDeadLetters`.

## Key Concepts
- **Envelope** - the persisted unit (`wolverine_incoming_envelopes`, `wolverine_outgoing_envelopes`); `owner_id` says which node owns the row, `0` = unowned, any node may claim.
- **Message relay** - after commit, outgoing envelopes flow through in-memory channels to the broker; the persisted row is deleted on successful send.
- **Handled retention** - successful inbox rows are marked handled, not deleted, for `Durability.KeepAfterMessageHandling` (default 5 min) so redeliveries are discarded as duplicates.
- **Leader election / agents** - one leader node (`wolverine://leader`) assigns agents (one durability agent per database) to nodes; dead-node recovery depends on it. State: `wolverine_nodes`, `wolverine_node_assignments`, `wolverine_node_records` (a log, safe to delete).
- **`DurabilityMode.Solo`** - dev setting: assume one node, start recovery immediately (good when killing the app in a debugger).
- **Stale thresholds** - opt-in `Durability.InboxStaleTime` / `OutboxStaleTime` bump stuck rows to `owner_id = 0` (needs a schema change). InboxStaleTime must exceed longest handler time plus retries; Wolverine heartbeats rows it still holds.
- **`MessageIdentity`** - `IdOnly` (default) or `IdAndDestination` (modular monolith: same message delivered to two handlers in one process).
- **Listener scope** - `CompetingConsumers` inbox rows are recovered by the database's durability agent; `Exclusive` / `PinnedToLeader` listeners recover their own rows.

## Mental Models
- Use durable outbox/inbox for state-changing or money-moving messages; leave ephemeral ones (`DeliverWithin`, notifications) buffered or inline to skip the DB cost.
- At-least-once delivery + dedup table = effectively-once handling. The inbox is both safety net and dedup store.
- Recovery slow? Suspect leader election (check `wolverine_node_records`), not the outbox logic.

## Anti-patterns
- `InboxStaleTime` shorter than your slowest handler (replays under a still-running handler).
- PostgreSQL through PgBouncer/RDS Proxy in **transaction** pooling mode: leader election uses session advisory locks (use session pooling or connect directly).
- No `Keepalive` on the Npgsql string: idle connections get reaped and leadership flaps ("Lost advisory-lock connection", "stepping down from leadership").
- Leaving `AutoBuildMessageStorageOnStartup = CreateOrUpdate` with a restricted DB role; build schema in a deploy step.

## Code Examples
```csharp
builder.UseWolverine(opts =>
{
    opts.PersistMessagesWithPostgresql(conn, "wolverine");   // WolverineFx.Postgresql
    opts.Policies.UseDurableInboxOnAllListeners();
    opts.Policies.UseDurableOutboxOnAllSendingEndpoints();
    opts.Policies.UseDurableLocalQueues();

    opts.Durability.KeepAfterMessageHandling = 10.Minutes();  // dedup window
    opts.Durability.InboxStaleTime  = 10.Minutes();
    opts.Durability.OutboxStaleTime = 5.Minutes();
    opts.Durability.DeadLetterQueueExpiration = 3.Days();     // default 10 days, opt-in cleanup
    opts.Durability.MaximumBrokerRedeliveries = 5;            // default 0 = off
});
```
Npgsql string for leader-election stability: `...;Keepalive=30;Tcp Keepalive=true`; keep managed-PG idle eviction longer than `Durability.HealthCheckPollingTime` (10 s default).

Dead letter replay: `update wolverine_dead_letters set replayable = true where exception_type = '...'` or `dotnet run -- storage replay`.

## Reference Tables
| Setting | Default | Meaning |
|---|---|---|
| `KeepAfterMessageHandling` | 5 min | handled-row retention = duplicate window |
| `DeadLetterQueueExpiration` | 10 days (opt-in) | DLQ retention; uses `DeliverBy` if set |
| `ArchivedDeadLetterRetention` | off | delete archived DLQ rows N after archive |
| `MarkAsHandledBatchSize` | 100 | batched mark-as-handled UPDATE (6.30+) |
| `MaximumAckAttempts` | 3 | settle retries per delivery |
| `MaximumBrokerRedeliveries` | 0 (off) | dead-letter a duplicate that cannot be settled (ASB/SQS counts; RabbitMQ only after `x-death`) |
| `ScheduledJobPollingTime` | 5 s | scheduled-message / recovery poll |
| `HealthCheckPollingTime` | 10 s | node heartbeat |
| `EnableInboxPartitioning` (PG) | false | partitioned inbox; weakens PK uniqueness at the edges |
| `TenantWriteBrakeCycle` | 2 s | per-tenant DB: refuse writes to a failing tenant DB, one probe per cycle |

Dead letters: `DeadLetterStorageMode` = `Durable` / `Native` / `NativeWithRecovery` (RabbitMQ `EnableDeadLetterQueueRecovery()` bridges the native DLQ into the durable store). Failure groups (6.54) fingerprint = exception type + first app stack frame; `IDeadLetters.SummarizeAllAsync(..., Grouping = DeadLetterGrouping.FailureGroup)`, `ReplayMatchingAsync`, `DiscardMatchingAsync`, `ArchiveMatchingAsync`/`RestoreMatchingAsync`; optional REST API.

Schema management: default `AutoCreate.CreateOrUpdate` at startup; production: `dotnet run -- db-apply` or `resources setup`, `db-patch`/`db-dump` for DBA scripts, `db-assert` as pipeline gate; `storage rebuild|clear|replay`; tests: `host.ResetResourceState()`, `store.Admin.RebuildAsync()`. Failed DDL throws `WolverineSchemaException` (6.30+). Schema name must be a single identifier.

## Idempotency (three layers)
1. **Envelope id** (automatic with the durable inbox): duplicate `Envelope.Id` rejected during `KeepAfterMessageHandling`. Non-Wolverine producers get an id derived from broker identity (Kafka offset, SQS MessageId, RabbitMQ/ASB `message-id` if GUID).
2. **Handler-level check inside the transaction**: `[Transactional(IdempotencyStyle.Eager)]` or `opts.Policies.AutoApplyTransactions(IdempotencyStyle.Eager)` (`Optimistic` currently behaves as `Eager`). Non-transactional handlers: `opts.Policies.AutoApplyIdempotencyOnNonTransactionalHandlers()`.
3. **Logical deduplication** (6.31, opt-in, new table): `Durability.MessageDeduplicationMode = CompareByHash` (preferred, collation-free) or `CompareByString`; `DeduplicationWindow` default 24 h; id from `DeliveryOptions.DeduplicationId` or `[Deduplicated(ValueSource.InputMember, nameof(Msg.Sku))]`. Failed handlers do not poison the id. A `[Deduplicated]` handler with mode `None` throws on first message.

## Worked Example
Payment service on PostgreSQL + RabbitMQ: `PersistMessagesWithPostgresql`, `UseRabbitMq()`, durable inbox on all listeners, durable outbox on all senders, `MessageDeduplicationMode = CompareByHash` for "operator clicked twice" commands (`DeduplicationId = $"{paymentId}|{step}"`). Pod killed mid-handler: the inbox row keeps the dead node's `owner_id`; the leader reassigns the durability agent, which releases ownership; the row is replayed and the idempotency check makes the retry safe. Failed beyond retries: row lands in `wolverine_dead_letters`; ops groups by failure group, deploys a fix, runs `ReplayMatchingAsync`.

## Key Takeaways
- Durability is opt-in per endpoint; global policies are the usual choice for payments.
- Inbox rows double as the dedup store; size `KeepAfterMessageHandling` to your broker's redelivery horizon.
- The DLQ is a queryable, groupable, replayable table, unlike an opaque broker DLQ.
- PostgreSQL must be reachable without a transaction-pooling proxy; set Npgsql Keepalive.
- In prod, migrate schema in a deploy step and gate with `db-assert`.

## Connects To
ch11 (EF Core transactional middleware drives the outbox), ch12 (saga timeouts use durable scheduled messages), ch13 (claim checks, Marten outbox).

## Source pages
guide/durability/index.md, postgresql.md, idempotency.md, dead-letter-storage.md, managing.md, leadership-and-troubleshooting.md, connection-budgets.md; tutorials/idempotency.md
