# Chapter 13: Event Sourcing Integrations (Marten/Polecat/Fisher) and Claim Checks

## Core Idea
Two things the payment app does not currently need but should know: (1) the "Critter Stack" sibling stores (Marten on PostgreSQL, Polecat on SQL Server, Fisher on SQLite) that give Wolverine document/event persistence, an outbox, sagas and an event-sourcing "Decider" workflow; (2) **claim checks**, which move large payloads out of the broker. The app uses EF Core + Npgsql, so Marten/Polecat/Fisher are reference-only; read this for decisions, not for the migration path. MassTransit has no event-sourcing equivalent; its `MessageData` claim check is directly consumable by Wolverine.

## Frameworks Introduced
- **Marten integration** (`WolverineFx.Marten`): `services.AddMarten(...).IntegrateWithWolverine()`; gives transactional middleware for `IDocumentSession`, Marten-backed inbox/outbox (Wolverine tables in the Marten schema, or a separate schema via `.IntegrateWithWolverine("wolverine_messages")`), saga storage, aggregate handler workflow, event forwarding, event subscriptions, ancillary stores, per-tenant database support. `IMartenOutbox` for long-hand outbox use.
- **Polecat** (`WolverineFx.Polecat`): same feature set against SQL Server. **Fisher** (`WolverineFx.Fisher`, 6.27): SQLite file store; `DurabilityMode.Solo` only (one writer per file; durability tables commit on Fisher's own connection). Fine for embedded/edge/tests.
- **Aggregate handler workflow** (Decider): `[AggregateHandler]` / `[WriteAggregate]` / `[ReadAggregate]` (agnostic spellings `[DeciderFunction]`, `[WriteModel]`, `[ReadModel]`, 6.26+). Wolverine loads the aggregate, passes it to your pure function, appends the returned events, enforces optimistic concurrency, cascades outgoing messages through the outbox. Also multi-stream operations, consistency-without-new-events (`[ConsistentAggregateHandler]`), natural keys, Dynamic Consistency Boundary (`[BoundaryModel]`).
- **Event forwarding** vs **event subscriptions**: forwarding pushes committed events through the outbox to known subscribers right after commit (no ordering guarantee); subscriptions are ordered, async-daemon driven, and replayable.
- **Claim check** (`opts.UseClaimCheck(...)`): `[Blob]` properties (`byte[]`, `ReadOnlyMemory<byte>`, `Stream`, `string`) are uploaded to an `IClaimCheckStore`, replaced on the wire by a token header, and rehydrated before the handler runs.

## Key Concepts
- **`ClaimCheckToken(Id, ContentType, Length)`** - wire-encoded into an envelope header; receiver fetches from the same backend (store key recorded in `claim-check.$store`).
- **Size-threshold auto-offload** (6.22): `claimCheck.AutoOffloadPayloadsLargerThan(200 * 1024)` off-loads the whole body when serialized size exceeds it (safety net for forgotten `[Blob]` and broker size limits).
- **Per-message store selection**: `StoreForMessage<T>(store, autoOffloadThreshold)`, `StoreForMessages(predicate, store)`, `StoreWhen(env => ..., store)`; first match wins; sender and receiver must register identical routes.
- **Backends**: Azure Blob (`WolverineFx.AzureBlobStorage`), Amazon S3 (`WolverineFx.AmazonS3`), GCS and NATS (`WolverineFx.ClaimCheck.*`), PostgreSQL bytea (`WolverineFx.ClaimCheck.Postgresql`, `UsePostgresqlClaimCheck(conn | NpgsqlDataSource)`, table `wolverine_claim_check`), SQL Server LOB, Marten LOB, built-in file system (dev default under temp).
- **Expiry**: Wolverine never deletes payloads by default (a message may be retrying or dead-lettered). Object stores: use native lifecycle rules. DB/file/NATS: `cc.DeletePayloadsOlderThan(7.Days())`.
- **MassTransit interop**: `.UseMassTransitInterop(mt => mt.ReadMessageDataFrom(new AmazonS3ClaimCheckStore(...)))` hydrates `[Blob]` properties from MT `MessageData<T>` references (`{ "data-ref": ..., "text"/"data": ... }` in the body) while migrating.

## Mental Models
- Use Marten/Polecat only if you are choosing event sourcing as the system of record; otherwise EF Core + Postgres message storage (ch11) is the supported, simpler path. EF Core and Marten can coexist; EF Core is consulted first for entity/saga persistence.
- Use claim checks when payloads are multi-MB (documents, XML batch files); store in blob/object storage in prod, Postgres bytea if you want zero new infrastructure.
- Prefer native object-store lifecycle rules over Wolverine sweeping.

## Anti-patterns
- Registering the same `claim check` routes differently on sender and receiver (positional keys break).
- Leaving the default temp-dir file store in production.
- Keeping both `WolverineFx.ClaimCheck.AzureBlobStorage`/`ClaimCheck.AmazonS3` and the moved packages (ambiguous types; swap packages as of 6.32).
- Combining Marten event forwarding with returning raw events as cascaded messages (confusing).
- Publishing Marten `IInitialData` messages without a hosted service registered after Wolverine.
- Fisher in multi-node deployments.

## Code Examples
```csharp
builder.Services.AddMarten(o => { o.Connection(cs); o.DatabaseSchemaName = "orders"; })
    .IntegrateWithWolverine();
builder.Host.UseWolverine(opts => opts.Policies.AutoApplyTransactions());
```
```csharp
// claim check
opts.UseClaimCheck(cc =>
{
    cc.UsePostgresqlClaimCheck(connectionString, "public", "wolverine_claim_check");
    cc.AutoOffloadPayloadsLargerThan(256 * 1024);
    cc.DeletePayloadsOlderThan(7.Days());
});
public record ImportBatch([property: Blob("application/xml")] byte[] Payload, string Reference);
```

## Reference Tables
| Store | DB | Package | Notes |
|---|---|---|---|
| Marten | PostgreSQL | `WolverineFx.Marten` | full feature set, multi-node, tenants |
| Polecat | SQL Server | `WolverineFx.Polecat` | same shape as Marten |
| Fisher | SQLite file | `WolverineFx.Fisher` | Solo mode only |

Shared durability extras: `Solo` vs `Balanced` mode; capacity-aware agent assignment (`CapacityAwareAssignment`, `NodeLoadMonitor`, 6.40) for many tenant databases; per-database durability agents (`wolverinedb://`); connection budgets page for capping pool use; ancillary stores (`MessageStoreRole.Ancillary`, `.Enroll<TDbContext>()`) for modular monoliths; `[Storage(typeof(...))]` to route a handler to a store.

## Worked Example
Migrating MassTransit consumers that pass a `MessageData<byte[]>` for large settlement files: keep the message contract (property marked `[Blob]`), point `UseMassTransitInterop(...ReadMessageDataFrom(store))` at the MT bucket, and let new Wolverine producers use `UsePostgresqlClaimCheck` or S3 with `DeletePayloadsOlderThan`/lifecycle rules. Old and new services interoperate during the rollout.

## Key Takeaways
- Marten/Polecat/Fisher are optional siblings; EF Core + PG is first-class for this app.
- Claim checks are one `UseClaimCheck` call plus `[Blob]` or a size threshold; the handler sees a fully populated message.
- Expiry of off-loaded payloads is your responsibility (lifecycle rules or `DeletePayloadsOlderThan`).
- Wolverine can read MassTransit `MessageData` references, easing migration.
- Fisher is single-node only.

## Connects To
ch10 (inbox/outbox, leadership, connection budgets), ch11 (EF Core, multi-tenancy), ch12 (Marten saga storage), transport/interop chapters (MassTransit interop).

## Source pages
guide/durability/claim-checks.md, marten/index.md, marten/outbox.md, marten/inbox.md, marten/sagas.md, marten/event-sourcing.md, marten/event-forwarding.md, marten/subscriptions.md, marten/ancillary-stores.md, polecat/index.md, fisher/index.md, leadership-and-troubleshooting.md, connection-budgets.md, unit-testing-aggregate-handlers.md
