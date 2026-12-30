# Chapter 11: PostgreSQL + EF Core Integration

## Core Idea
`WolverineFx.Postgresql` stores the inbox/outbox/nodes/dead letters; `WolverineFx.EntityFrameworkCore` makes your `DbContext` the unit of work: Wolverine wraps handlers in transactional middleware that calls `SaveChangesAsync()` and flushes outgoing messages in the same transaction. Both packages are independent: PostgreSQL can serve messaging while EF Core serves application data. MassTransit equivalent: `AddEntityFrameworkOutbox<TDbContext>(o => o.UsePostgres().UseBusOutbox())` + `UseEntityFrameworkOutbox`; MT's inbox/outbox entities are mapped via `AddInboxStateEntity()` etc. In Wolverine, the envelope mapping is optional.

## Frameworks Introduced
- **Registration**: `opts.PersistMessagesWithPostgresql(conn)` + `opts.UseEntityFrameworkCoreTransactions()`, or one step: `opts.Services.AddDbContextWithWolverineIntegration<T>(x => x.UseNpgsql(conn))` (sets `DbContextOptions` lifetime to Singleton, a perf win, and maps envelope storage).
- **Transactional middleware**: `[Transactional]` per handler, or `opts.Policies.AutoApplyTransactions()` to wrap any handler that depends on a `DbContext` (method arg, or dependency of an injected service/ctor arg). Opt out with `[NonTransactional]` (method or class).
- **Outbox outside handlers**: `IDbContextOutbox<TDbContext>` (exposes `.DbContext`, `PublishAsync`, `SaveChangesAndFlushMessagesAsync()`), or `IDbContextOutbox` with `outbox.Enroll(dbContext)` first.
- **Domain events**: `opts.PublishDomainEventsFromEntityFrameworkCore<Entity>(x => x.Events)` scrapes the ChangeTracker and cascades events as outbox messages.
- **Storage operations**: handlers return `Insert<T>` / `Store<T>` / `Update<T>` / `Delete<T>` (`Storage.Insert(...)`) with `[Entity]` loading; `EfCoreOps.*` (6.41) for set-based writes (`ExecuteSql`, `InsertMany`, update/delete setters).
- **Weasel migrations**: `opts.UseEntityFrameworkCoreWolverineManagedMigrations()` diffs model vs DB at startup (dev/tests) instead of EF migration chain; `IInitialData<T>` seeders; `host.ResetAllDataAsync<T>()` per-test reset.

## Key Concepts
- **Eager vs Lightweight** (`TransactionMiddlewareMode`): Eager (default) calls `BeginTransactionAsync()` before the handler (needed for set-based ops and real rollback); Lightweight relies on `SaveChangesAsync()`'s implicit transaction. Both enroll the DbContext in the outbox, so entity rows and message rows commit together (6.41+). Lightweight has no handler-wide undo if you call `SaveChangesAsync()` yourself then throw.
- **`MapWolverineEnvelopeStorage()`** in `OnModelCreating` (done automatically by `AddDbContextWithWolverineIntegration`): lets EF batch outbox inserts into the same round trip; otherwise Wolverine issues separate commands on the same connection/transaction.
- **`MultiFlushMode`**: `IDbContextOutbox` default `OnlyOnce`; pass `MultiFlushMode.AllowMultiples` to `SaveChangesAndFlushMessagesAsync` when flushing in a batch loop.
- **Transactional DbContext selection**: with multiple DbContexts in one handler Wolverine fails at startup; pick with `[Transactional(typeof(TDbContext))]` or `[Storage(typeof(TDbContext))]`. `WithDbContextAbstraction<IAppStore, AppDbContext>()` lets handlers depend on an interface.
- **Isolation level**: `UseEntityFrameworkCoreTransactions().WithIsolationLevel(IsolationLevel.RepeatableRead)` or `[Transactional(IsolationLevel = ...)]` (Eager only).
- **Multi-DbContext + ancillary stores**: each DbContext may have its own inbox/outbox via an ancillary message store (modular monolith).

## Mental Models
- Use `AutoApplyTransactions()` + `AddDbContextWithWolverineIntegration` for the 90% case; handler code then never mentions `SaveChangesAsync` or the outbox.
- Use Eager when you do set-based SQL or want rollback on throw; Lightweight when `SaveChangesAsync` is the whole story or you use `EnableRetryOnFailure()`.
- Use `IDbContextOutbox<T>` only where a handler/endpoint is impossible (legacy controller); Wolverine's docs themselves say handlers are easier.

## Anti-patterns
- `EnableRetryOnFailure()` on the DbContext with Eager mode: EF's execution strategy forbids the explicit transaction; Wolverine throws at startup with guidance (switch to Lightweight or drop retry).
- Transaction-pooling PgBouncer in front of Wolverine's storage connection (advisory-lock leadership, ch10).
- Several DbContext types in one auto-transaction handler with no designation.
- Registering the DbContext's `DbContextOptions` as Scoped (works, but loses Wolverine's singleton optimization).

## Code Examples
```csharp
builder.UseWolverine(opts =>
{
    opts.PersistMessagesWithPostgresql(connectionString, "wolverine");
    opts.Services.AddDbContextWithWolverineIntegration<PaymentsDbContext>(
        x => x.UseNpgsql(connectionString));
    opts.UseEntityFrameworkCoreTransactions()            // Eager by default
        .WithIsolationLevel(IsolationLevel.ReadCommitted);
    opts.Policies.AutoApplyTransactions(IdempotencyStyle.Eager);
    opts.Policies.UseDurableInboxOnAllListeners();
    opts.Policies.UseDurableOutboxOnAllSendingEndpoints();
    opts.UseEntityFrameworkCoreWolverineManagedMigrations(); // dev/tests
});

public static PaymentAccepted Handle(AcceptPayment cmd, PaymentsDbContext db)
{
    db.Payments.Add(new Payment(cmd.Id, cmd.Amount));    // no SaveChanges call
    return new PaymentAccepted(cmd.Id);                  // cascades via outbox, same txn
}

[Transactional(Mode = TransactionMiddlewareMode.Lightweight)]
public static void Handle(Audit msg, PaymentsDbContext db) { }   // per-handler override
```
Outside a handler:
```csharp
outbox.DbContext.Items.Add(item);
await outbox.PublishAsync(new ItemCreated(item.Id));
await outbox.SaveChangesAndFlushMessagesAsync();
```

## Reference Tables
| Need | API |
|---|---|
| Wrap handler | `[Transactional]`, `AutoApplyTransactions()` |
| Skip | `[NonTransactional]` |
| Mode | `UseEntityFrameworkCoreTransactions(TransactionMiddlewareMode.Lightweight)` / `[Transactional(Mode=...)]` |
| Idempotency | `[Transactional(IdempotencyStyle.Eager)]`, `AutoApplyTransactions(IdempotencyStyle.Eager)` |
| Pick DbContext | `[Transactional(typeof(Db))]`, `[Storage(typeof(Db))]` |
| Single saga/other tables | DbContext mapping (see ch12) |
| Reset in tests | `host.ResetAllDataAsync<T>()`, `host.ResetResourceState()` |

Postgres extras: `Durability.EnableInboxPartitioning`; PG transport (`UsePostgresqlPersistenceAndTransport`, queues in `wolverine_queues` schema, optional LISTEN/NOTIFY wakeups, `EnableDeterministicQueueOrdering()`); Aspire/named connection string overload (6.52); Postgres interop endpoints for MassTransit/NServiceBus envelopes (6.0).

## Multi-Tenancy with EF Core (PostgreSQL)
- **Database-per-tenant**: `PersistMessagesWithPostgresql(main).RegisterStaticTenants(t => t.Register("tenant1", cs1))` (or dynamic tenant sources) + `opts.Services.AddDbContextWithWolverineManagedMultiTenancy<DbCtx>((b, conn, tenantId) => b.UseNpgsql(conn.Value), AutoCreate.CreateOrUpdate)`; `...ByDbDataSource` overload for `NpgsqlDataSource`. Each tenant DB gets its own inbox/outbox; a "main" DB holds nodes/agents. Tenant id comes from message `TenantId`, HTTP detection, or `InvokeForTenantAsync`.
- **Conjoined (single DB, `tenant_id` column)** (6.21+): entities implement `ITenanted`; inserts auto-stamped; cross-tenant update/delete throws `CrossTenantWriteException`; `tenant_id` also a concurrency token; query filters apply (`IgnoreQueryFilters()` for admin). Tenants live in `wolverine_tenants`; manage with `host.AddWolverineManagedTenantsAsync<T>(...)`. Optional PG table partitioning per tenant, tenant bucketing, partitioned sagas (6.49).
- Operations when a tenant DB is down: `TenantedInboxWriteException`, `TenantDatabaseBrakedException`; brake cycle limits connection churn.

## Worked Example
Migrating an MT consumer `ConsumeAsync(ConsumeContext<AcceptPayment>)` that used the EF outbox: the Wolverine version is the `Handle` above. Registration swaps `AddMassTransit(x => x.AddEntityFrameworkOutbox...)` for the config block. Expect: one SQL transaction containing `payments` INSERT + `wolverine_outgoing_envelopes` INSERT(s) + inbox mark-as-handled; after commit the relay publishes to RabbitMQ and deletes the outgoing row.

## Key Takeaways
- `AddDbContextWithWolverineIntegration` + `AutoApplyTransactions()` is the standard setup.
- Eager = explicit transaction (rollback, set-based); Lightweight = `SaveChangesAsync` only; both keep outbox atomic.
- `EnableRetryOnFailure()` + Eager = fail at startup; choose Lightweight.
- Per-handler `[Transactional(typeof(Db))]` resolves multi-DbContext ambiguity.
- Conjoined multi-tenancy gives EF-enforced tenant isolation without per-tenant DBs.

## Connects To
ch10 (inbox/outbox/idempotency), ch12 (EF Core saga storage), ch13 (Marten comparison), handler/middleware chapters.

## Source pages
guide/durability/efcore/index.md, outbox-and-inbox.md, transactional-middleware.md, sagas.md, domain-events.md, operations.md, multi-tenancy.md, migrations.md, initial-data.md; guide/durability/postgresql.md; tutorials/idempotency.md
