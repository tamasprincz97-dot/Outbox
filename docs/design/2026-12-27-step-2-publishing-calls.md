# Step 2: the publishing calls

> **Newer version:** [the design, version 2](2026-12-29-design-v2.md) counts where the two differ.
> This document stays for the code samples, the signatures and the table of mistakes.

State on 2026-12-29: **names decided by the owner, all four parts are built.** An outside review was checked and its valid
points are included ([section 7](#7-the-outside-review-of-2026-12-28)). This document turns the decisions of the
[adoption design](2026-12-26-adoption-questions-q5-q30.md) (Q5 to Q11, Q13) into calls that can be read and judged. The
behaviour is decided there. The owner's decisions on the names are in [section 6](#6-decided-by-the-owner).

The signatures and the examples of section 2 were compiled against the library, with empty bodies. That shows which overload the
compiler takes and which mistakes it stops. It shows nothing about the behaviour. Two things were not compiled against the
library: `AddType<OrderPlaced>(1)` needs the change to `AddType`, which accepts only `IOutboxEvent` today, and the return type
`OutboxPublishReceipt` was added later. It was compiled with stand-ins only.

## 1. The calls on one page

| Situation | Call | Who commits |
|---|---|---|
| EF Core | `outbox.For(db).Stage(message)` | your `SaveChangesAsync`, or the owner of an outer transaction |
| Npgsql or Dapper | `await outbox.For(connection, transaction).InsertAsync(message, ct)` | you, with `outbox.CommitAsync(connection, transaction, ct)` |
| Npgsql, your statements and the event in one round trip | `await outbox.For(batch).ExecuteAndInsertAsync(message, ct)` | you, with `outbox.CommitAsync(connection, transaction, ct)` |
| EF Core inbox handler | `outbox.For(session.GetDbContext<ShopDbContext>()).Stage(message)` | the inbox |
| Npgsql inbox handler | `await outbox.For(session).InsertAsync(message, ct)` | the inbox |
| One message, no business data | `await standalone.PublishInNewTransactionAsync(message, ct)` | the call itself |

`outbox` is an injected `IOutbox`. The adoption design calls it "the factory". `standalone` is an injected `IStandaloneOutbox`.
`message` is any object whose type is registered. It needs no base class and no interface of this library. Two limits come from
elsewhere: the serializer can demand something, as MemoryPack does, and the MassTransit bus publisher cannot send a struct.

The session of a group of deliveries (`IInboxBatchProcessingSession`) is an `IInboxProcessingSession` too, so the same calls
take it.

## 2. The calls in real code

### EF Core

```csharp
using Princz.Outbox.Persistence.Npgsql;   // IOutbox
using Princz.Outbox.Persistence.EFCore;   // For(db). Without it the compiler reports a wrong argument (CS1503).

public sealed class PlaceOrder(ShopDbContext db, IOutbox outbox)
{
    public async Task HandleAsync(Order order, CancellationToken ct)
    {
        db.Orders.Add(order);
        outbox.For(db).Stage(new OrderPlaced(order.Id, order.Total));
        await db.SaveChangesAsync(ct);   // the order and the event, or neither
    }
}
```

One `SaveChangesAsync` repeats by itself under `EnableRetryOnFailure()`. A transaction of your own runs inside the strategy, and
there the first line matters:

```csharp
var strategy = db.Database.CreateExecutionStrategy();
await strategy.ExecuteAsync(async ct =>
{
    db.ChangeTracker.Clear();   // otherwise the event of a failed attempt is stored too, beside the new one
    // Load, change and stage everything after this line.
    await using var transaction = await db.Database.BeginTransactionAsync(ct);
    db.Orders.Add(order);
    outbox.For(db).Stage(new OrderPlaced(order.Id, order.Total));
    await db.SaveChangesAsync(ct);
    await transaction.CommitAsync(ct);
}, ct);   // with the token here, a cancellation also ends the wait between two attempts
```

**Load, change and stage everything inside the delegate.** `Clear()` runs in the first attempt too. A change to an entity that was
loaded before it is not saved, but its event is. An event that was staged before it is lost. Neither gives an error (run).

The order brings its own key. If the answer to the `COMMIT` is lost and the first attempt was stored, the second one fails on that
key, and nothing is stored twice (Q10). The caller then gets a `DbUpdateException` with `23505` for an order that **is** stored,
together with its event (run). The same can happen to a single `SaveChangesAsync` that the strategy repeats. So such an error on
the key of the order means: look whether it is stored. It does not mean: try again with a new key.

### Npgsql or Dapper

```csharp
await using var connection = await dataSource.OpenConnectionAsync(ct);
await using var transaction = await connection.BeginTransactionAsync(ct);
// ... your own statements on this transaction ...
await outbox.For(connection, transaction).InsertAsync(new OrderPlaced(id, total), ct);
await outbox.CommitAsync(connection, transaction, ct);   // commits, then wakes the dispatcher
```

Several messages go in one statement: `InsertManyAsync(messages, ct)`.

Your own statements and the event can share one round trip:

```csharp
await using var batch = new NpgsqlBatch(connection, transaction);
batch.BatchCommands.Add(takeStock);   // UPDATE stock SET quantity = quantity - $1 WHERE id = $2 AND quantity >= $1
await outbox.For(batch).ExecuteAndInsertAsync(new StockTaken(id, pieces), ct);
if (takeStock.RecordsAffected == 0) return Rejected();   // no commit: the event is rolled back too
await outbox.CommitAsync(connection, transaction, ct);
```

### Inbox handlers

```csharp
// EF Core. The context of the session, never an injected one.
var db = session.GetDbContext<ShopDbContext>();
db.Invoices.Add(invoice);
outbox.For(db).Stage(new InvoiceIssued(invoice.Id));

// Npgsql
await outbox.For(session).InsertAsync(new InvoiceIssued(id), ct);

// Npgsql, with your statements in the same round trip. batch is a new NpgsqlBatch() that holds takeStock.
// The call sets the connection and the transaction of the session.
await outbox.For(session, batch).ExecuteAndInsertAsync(new StockTaken(id, pieces), ct);
if (takeStock.RecordsAffected == 0)
    throw new InvalidOperationException("The stock changed.");   // returning would commit the event; throwing rolls it back
```

In a handler, returning means commit. When a refusal is an expected result, run your statement first, look at its result, and
then insert the event that fits.

### One message without business data

```csharp
await standalone.PublishInNewTransactionAsync(new RefreshSearchIndex(shopId), ct);
```

When a lost answer must not lead to a second message, make the event id first and repeat the call with it:

```csharp
// using System.Data.Common; using System.Runtime.ExceptionServices;
var eventId = OutboxMessageIds.New();              // once, before the first attempt
OutboxCommitUnknownException? unknown = null;
for (var attempt = 1; ; attempt++)
{
    try
    {
        if (attempt > 1) await Task.Delay(TimeSpan.FromSeconds(attempt - 1 + Random.Shared.NextDouble()), ct);   // not all at once
        await standalone.PublishInNewTransactionAsync(message, eventId, ct);
        return;
    }
    catch (OutboxCommitUnknownException ex) when (attempt < 3) { unknown = ex; }
    catch (DbException ex) when (ex.IsTransient && attempt < 3) { }   // for example: the server is still restarting
    // A later cancellation or error must not hide that an earlier attempt may have stored the message.
    catch (Exception ex) when (unknown is not null && ex is not OutboxCommitUnknownException)
    {
        // ex is not part of what is thrown, so log it here.
        ExceptionDispatchInfo.Throw(unknown);   // keeps its stack trace
    }
}
```

Once an attempt had an unknown outcome, the caller sees only success or `OutboxCommitUnknownException`.

### A scheduled job that can run twice

```csharp
// In the model: HasKey(r => new { r.Job, r.Day }).HasName("pk_job_runs"). The filter below compares this name.
// The default name of EF Core would be PK_JobRuns.
db.JobRuns.Add(new JobRun { Job = "daily-report", Day = day });
outbox.For(db).Stage(new GenerateDailyReport(day));
try
{
    await db.SaveChangesAsync(ct);
}
catch (DbUpdateException ex) when (ex.InnerException is PostgresException
    { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: "pk_job_runs" })
{
    // Already done. Without this line every later save on this context fails in the same way and looks "already done" too.
    db.ChangeTracker.Clear();
}
```

**One run for each save, on a context that holds nothing else.** The failed save stores none of the pending work, and `Clear()`
forgets all of it. A second run or another change in the same save would be lost without an error (run).

After a lost answer to the `COMMIT`, a retrying strategy repeats the save. The error can then name the key of the outbox table
instead, and the filter does not match (run). Let that error leave the job. The next run uses a new context and finds the run row.

### Layered applications

```csharp
public interface IIntegrationEvents { void Add<T>(T message) where T : notnull; }         // application layer

public sealed class IntegrationEvents(ShopDbContext db, IOutbox outbox) : IIntegrationEvents   // infrastructure
{
    public void Add<T>(T message) where T : notnull => outbox.For(db).Stage(message);
}
```

### Tests of application code

- **EF Core:** use a real context with `UseOutbox`. Right after `Stage` the event is a tracked `OutboxMessageEntity` with its type
  and content. No database is needed.
- **Npgsql or Dapper:** the code needs PostgreSQL for its own SQL anyway. Call it with the real `IOutbox`, read
  `outbox.outbox_messages` in the same transaction, then roll back. With `Split` the table is `outbox.outbox_message_records`.
- **Layered code:** replace the application's own interface, `IIntegrationEvents` above.

`IOutbox` is not meant to be replaced by a fake: the handles are concrete, and a fake would hide the mistakes that matter, such as
a type that is not registered or a wrong transaction. `IStandaloneOutbox` can be replaced.

### Registration

```csharp
// EF Core: as today. AddOutboxWriter also registers IOutbox.
services.AddOutboxWriter(o => o.AddType<OrderPlaced>(1));      // now for any type, not only IOutboxEvent
services.AddDbContext<ShopDbContext>((sp, o) => o.UseNpgsql(connectionString).UseOutbox(sp));

// Npgsql: as today. AddNpgsqlOutboxServices also registers IOutbox.
services.AddNpgsqlOutboxServices(dataSource);

// Only for the one-line call. It names its database.
services.AddStandaloneOutbox<ShopDbContext>();                 // or AddStandaloneOutbox(dataSource)

// Only when the inbox must share the context of the scope. Takes a lockWaitTimeout like the other two.
services.AddInboxServicesOnSharedContext<ShopDbContext>();
```

## 3. The signatures

```csharp
// Princz.Outbox.Abstractions
public interface IStandaloneOutbox
{
    Task<OutboxPublishReceipt> PublishInNewTransactionAsync<T>(T message, CancellationToken ct = default) where T : notnull;
    Task<OutboxPublishReceipt> PublishInNewTransactionAsync<T>(T message, Guid eventId, CancellationToken ct = default)
        where T : notnull;
}
public readonly record struct OutboxPublishReceipt(Guid EventId, OutboxStoreResult Result);
public enum OutboxStoreResult { Stored = 1, AlreadyStored = 2 }
public sealed class OutboxCommitUnknownException : Exception
{
    public OutboxCommitUnknownException(IReadOnlyList<Guid> eventIds, Exception? innerException);
    public IReadOnlyList<Guid> EventIds { get; }
}

// Princz.Outbox.Persistence.Npgsql
public interface IOutbox
{
    TransactionOutbox For(NpgsqlConnection connection, NpgsqlTransaction transaction);
    TransactionOutbox For(IInboxProcessingSession session);
    BatchOutbox For(NpgsqlBatch batch);
    BatchOutbox For(IInboxProcessingSession session, NpgsqlBatch batch);
    ValueTask CommitAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken ct = default);
    void NotifyCommitted();   // after a commit that the library does not see
}
public readonly struct TransactionOutbox
{
    public ValueTask<Guid> InsertAsync<T>(T message, CancellationToken ct = default) where T : notnull;
    public ValueTask<Guid> InsertAsync<T>(T message, Guid eventId, CancellationToken ct = default) where T : notnull;
    public ValueTask<Guid[]> InsertManyAsync(IReadOnlyCollection<object> messages, CancellationToken ct = default);
}
public readonly struct BatchOutbox
{
    public ValueTask<Guid> ExecuteAndInsertAsync<T>(T message, CancellationToken ct = default) where T : notnull;
    public ValueTask<Guid> ExecuteAndInsertAsync<T>(T message, Guid eventId, CancellationToken ct = default) where T : notnull;
    public ValueTask<Guid[]> ExecuteAndInsertManyAsync(IReadOnlyCollection<object> messages, CancellationToken ct = default);
}

public static IServiceCollection AddStandaloneOutbox(this IServiceCollection services, NpgsqlDataSource dataSource);

// Princz.Outbox.Persistence.EFCore
public OutboxWriterOptions AddType<T>(int id) where T : notnull;   // on OutboxWriterOptions, today: where T : IOutboxEvent
public static IServiceCollection AddStandaloneOutbox<TContext>(this IServiceCollection services)
    where TContext : DbContext, IOutboxDbContext;
public static DbContextOutbox For(this IOutbox outbox, DbContext db);
public static TContext GetDbContext<TContext>(this IInboxProcessingSession session) where TContext : DbContext;
public static IServiceCollection AddInboxServicesOnSharedContext<TContext>(this IServiceCollection services,
    TimeSpan? lockWaitTimeout = null) where TContext : DbContext, IOutboxDbContext;
public readonly struct DbContextOutbox
{
    public Guid Stage<T>(T message) where T : notnull;
    public Guid Stage<T>(T message, Guid eventId) where T : notnull;
}
```

- **Where the types live.** The EF Core package already references the Npgsql package. So `IOutbox` stands in the Npgsql package,
  and the EF Core package adds `For(db)` as an extension method. An application without EF Core gets no reference to it.
- **No new registration for `IOutbox`.** The two registrations that applications already have add it. Both add the same
  implementation with `TryAdd`, so their order does not matter.
- **The runtime type of the message counts, in every call.** It must be registered. So a loop over `IDomainEvent` can call `Stage`,
  and no overload with a `Type` is needed: its only valid value would be `message.GetType()`. The old rule, that the declared type
  must be the real one, exists because a derived event was once stored as its base type and lost fields. That cannot happen when
  the runtime type decides about both the type id and the serializer. `AddPendingMessage` and the units of work keep the old rule.
- **What is read at the call:** the content, the trace (`Activity.Current`) and the correlation id (`IOutboxCorrelated`, also on
  an ordinary message). `AddPendingMessage` reads the content and the correlation id at the save.
- **`IOutboxPublisher` is not free.** The adoption design calls the service of the one-line call `publisher`. That interface
  name belongs to the transports, which send stored rows to the broker. Hence `IStandaloneOutbox`.
- **A handle of its own for a batch.** The call runs the caller's statements too, and `InsertAsync` would not say so. It behaves
  like today's `NpgsqlOutboxWriter.InsertAsync(batch, ...)`: the insert runs last, nothing is committed, and the first call on a
  connection costs more round trips, because the statements are prepared there. **Every call runs the caller's statements again.**
  For several events use `ExecuteAndInsertManyAsync`, or add the others with `For(connection, transaction).InsertAsync`. A batch may
  be used again in a new transaction, so a second use is not refused.
- **The returned id** of a handle means "this event has this id if the transaction commits". Nothing is committed yet, so the
  handles return only the id.
- **Both one-line calls return `OutboxPublishReceipt`,** with the event id and `Stored` or `AlreadyStored`, because the
  transaction has committed when they return. The overload of step 3 returns the same type. A return type cannot be changed after
  the release.
- **The event id of a message with `IOutboxEvent`** is the one in the message. Another `eventId` is refused. In the one-line call
  without an `eventId` such a message behaves as if its id had been passed: an existing row is compared, a different message is an
  error, and the receipt says which of the two good cases it was.
- **Several ordinary messages get new ids.** A retry that depends on event ids uses `InsertAsync` with an id for each message, or a
  unique business key, which is the standard advice (Q10). Ids for several messages come with the options of step 3. If that is
  an overload with a list of entries, each with its id, the entry is a class. With a struct, a call with an empty list `[]` would
  become ambiguous (compiled).
- **`InsertManyAsync` takes `IReadOnlyCollection<object>`** and is not generic, so `[a, b]` works with messages of different
  types. A list of structs, an `IList<T>` or a LINQ query is passed as `[.. items]`.
- **`OutboxCommitUnknownException.EventIds`** holds the id of the one-line call, also when the library made it. The caller can then
  repeat the call with that id. After `outbox.CommitAsync` the list is empty, because that call does not know what was inserted.
  The constructor is public, so an application can test its own retry loop.
- **`outbox.CommitAsync`** looks at the token only before it sends the `COMMIT`. It wakes the dispatcher after every successful
  commit, also without an event, which costs one needless look at the table. After a failure or a lost answer it wakes nobody.
- **`outbox.NotifyCommitted()`** is for an event whose commit the library does not see. That is an event from `InsertAsync` that EF
  Core or `transaction.CommitAsync` commits, and an event from `Stage` on a context that uses a transaction of the application,
  which the application commits itself. The same holds when a context without the interceptor of the outbox commits the transaction
  (Q5). Without the call the event waits for the next poll.
- **`ValueTask` and `Task`.** The handles and `CommitAsync` return `ValueTask` and use the pooled method builder, as
  `NpgsqlOutboxWriter` and the inbox sessions do. Await each result once. `IStandaloneOutbox` returns `Task`: it opens a
  connection of its own, tests may replace it, and callers may combine several with `Task.WhenAll`.
- **Structs as handles.** `For(...)` then allocates nothing. An empty handle (`default`) refuses every call.
- **Room for step 3.** Step 3 adds one overload with an options object (event id, outside message id, headers, destination) to each
  handle. Every call of step 2 that works keeps its meaning (compiled). Only a bare `default` or `new()` in the place of the event
  id no longer compiles. It means the empty id, and every call refuses that. Options that are `null` are refused too. The handles
  are concrete, so this breaks nobody. A new member of `IOutbox` or `IStandaloneOutbox` gets a default body for the same reason. In
  a call, write the name of the options type or the name of the argument, `options: new() { ... }`. A bare `new() { ... }` does not
  work there, because the compiler cannot choose between the options and `Guid`, or takes it for the token (compiled).

## 4. Mistakes, and who notices them

| Mistake | Noticed by |
|---|---|
| `CommitAsync` on the handle of a context | the compiler |
| `DbConnection` and `DbTransaction` instead of the Npgsql types | the compiler. Dapper code that holds the base types casts them. |
| A list passed to a call for one message | the call, after it has not found the type among the registered ones. It compiles as one message of type `List<...>`. The error names `InsertManyAsync` or `ExecuteAndInsertManyAsync`. For `Stage` it says: call `Stage` once for each message. |
| A batch without a connection or a transaction, passed to `For(batch)` | the call. `For(session, batch)` sets both itself. |
| A type that is not registered, also a derived type of a registered one | the call |
| An event id that this context already holds | `Stage`, before it adds the row. The context stays usable. |
| A context without `UseOutbox` | `For(db)` |
| A handle kept after its pooled context went back | the next call on the handle |
| An EF Core session passed to `For(session)` | `For(session)`. The error names `GetDbContext`. |
| A transaction that PostgreSQL has aborted | `outbox.CommitAsync` throws |
| A database error that is caught inside a `TransactionScope` or an enlisted transaction, which then completes | **nobody.** Nothing is stored, also not the earlier saves, and there is no error (run). Let the error leave the scope. |
| `outbox.CommitAsync` inside a `TransactionScope` | `outbox.CommitAsync` refuses |
| `outbox.CommitAsync` on a transaction that EF Core uses | **nobody.** The commit works, and the next save on that context fails. Documented. |
| `outbox.CommitAsync` on the transaction of an inbox session | **nobody.** The marker commits early. If the handler then fails, the rest of its work is lost, because the redelivery counts as a duplicate. Documented. |
| An event from `InsertAsync` or `Stage` whose commit the library does not see, without `NotifyCommitted()` | **nobody.** It is stored, and sent only at the next poll. |
| Work done again on the same context after a failed save, without `ChangeTracker.Clear()` | **nobody.** Both events are stored, or an event without its row. Clear the tracker and do everything again. Repeat only the save when it had no outer transaction and surely stored nothing (Q10). |
| An outer transaction that is committed, or used again, after a failed or canceled save | **nobody.** A part of the save can be stored, for example the event without its change after a conflict (Q7). Roll that transaction back, clear the tracker and do everything again. |
| Only the save repeated after a failed **commit** or a rollback, also to a savepoint | **nobody.** Neither the row nor the event is stored, and there is no error, because EF Core counts both as saved. Clear the tracker and do everything again, loading included. |
| Two job runs, or a run and other work, in one save | **nobody.** When one run is already done, the rest is lost with it (section 2). |
| A handler that returns after a batch that changed no row | **nobody.** The event is committed. Throw instead. |
| `ExecuteAndInsertAsync` called twice for one batch | **nobody.** The statements run twice. |
| `Stage` while another thread works on the same context | **nobody.** An event can be lost (run: 26 of 31,795 beside `Orders.Add`). Use one context from one thread at a time. `Stage` is no exception. The lock inside it only protects code that moves from `AddPendingMessage`: parallel calls of `Stage` alone are safe with each other. |
| An injected context in an inbox handler, where the inbox has its own | **nobody.** The event is lost, or commits apart from the marker. Documented. |
| A handle for a transaction kept until the next transaction on that connection | **nobody.** Documented. |
| No save after `Stage`, or no commit after `InsertAsync` | **nobody.** Nothing is stored. |

A mistake that the call notices is thrown by the call itself, before there is a task. So it is seen even when the `await` is
forgotten. Cancellation and database errors arrive through the task.

## 5. How it would be built

Four parts, each a change of its own with failing tests first, on both table layouts:

| Part | Content | Depends on |
|---|---|---|
| 1 | `IOutbox`, `For(db)`, `Stage`, `GetDbContext`, ordinary message types, the wake for tracked rows, the refusal of a save that could commit in pieces | step 1, merged |
| 2 | `For(connection, transaction)`, `For(session)`, `InsertAsync`, `InsertManyAsync`, both forms of `For(batch)`, `CommitAsync`, `NotifyCommitted`, `OutboxCommitUnknownException`, and the two retry loops of the guide with their release note | part 1 for `IOutbox` |
| 3 | `IStandaloneOutbox` with its two registrations | part 2 for the exception |
| 4 | The inbox on the shared context, the job sample, the layered sample, the rest of the guide and the release notes | parts 1 to 3 |

Each part can be merged alone. **No release between part 1 and part 2,** because part 2 adds members to `IOutbox`.
The owner approved all four parts on 2026-12-28, and the next version is released after all eight steps (W22, W24 in the
[adoption design](2026-12-26-adoption-questions-q5-q30.md#decided-by-the-owner-on-2026-12-28)).

**What the new calls cannot use as it is,** because it demands `IOutboxEvent` or the declared type: `AddType<T>`,
`ValidateMessage` in the interceptor, `OutboxEventId.Of` and `ForEnqueue`, `MessageTypeHelper.EnsureExactType<T>`, and
`WriteAsync` and `Serialize` in `NpgsqlOutboxWriter`. The wire formats, the serializers and `MessageTypeHelper.Add` accept any
type today.

**Which serializer call.** `Serialize<T>` is used only when `typeof(T) == message.GetType()`, and `Serialize(object, Type)`
otherwise. So a message held as an interface keeps all its fields. For a struct the comparison allocates nothing (run).

**Tests that each part must bring, beside the normal ones:**

| Part | Tests |
|---|---|
| 1 | **First, before the other code:** the 251 cases of the wake rule in [Q5](2026-12-26-adoption-questions-q5-q30.md#q5-what-a-successful-publish-call-means), on both layouts. Each checks the number of signals and the stored rows separately. The twelve cases that Q5 names under "What the rule does not see" are pinned with the result named there. An older event that is detached and staged again with its id, with and without a transaction, and with `SaveChanges(false)`. A `TransactionScope` and an enlisted transaction, committed and aborted, with several saves: one signal after the commit, none before it or after a rollback. The same with an inner `RequiresNew` scope, which has a signal of its own after its own commit. With `Enlist=false` the signal comes at each save, also when the scope is not completed. Two contexts on one transaction: an event of the context that joined gives one signal. Both contexts can save again, the one that joined after `Database.UseTransaction(null)`. A save that fails with a conflict, and one that fails between two batches, each in a `TransactionScope`, with an enlisted transaction and without savepoints: after a rollback nothing is stored. A loop that saves and clears inside one transaction, an interceptor that saves again, and one that throws after the commit. Work repeated under a retrying strategy. The same event id twice. Many threads that call `For(db).Stage` on a context that was never used. A message held as an interface. A group session. |
| 2 | A lost `COMMIT` answer and a silent server, with the proxies that the test project has. A late `57014`, and a `40001` at the `COMMIT`. A batch used twice. A commit through EF Core with and without `NotifyCommitted()`. A group session. |
| 3 | The retry loop of section 2, over all sequences of outcomes. The same event id beside constant deletes ends with `Stored` or `AlreadyStored`, never without a comparison. A context that comes only from a hand-written factory. |
| 4 | Two run rows on one context, each with a save of its own, the first one already done. |

**Nothing is removed.** `AddPendingMessage(dbContext, ...)`, the units of work and `NpgsqlOutboxWriter` stay as they are.

**One change can break present loops.** Where the library itself commits a unit of work through Npgsql, a lost answer would
arrive as `OutboxCommitUnknownException` and no longer as `NpgsqlException`. This is decided (A6). The guide's loops and the
release notes change with it. The EF Core unit of work and the inbox sessions keep their errors (B5).

**To settle while building:**

- An application with only EF Core can call `For(connection, transaction)` too. The table layout then comes from the registration
  and not from the model of the context. Without `AddOutboxStorageLayout` this call uses `SingleTable`, so with `Split` tables the
  insert should fail with `42P01`, an unknown table (inferred). Such an application must register the layout. A test pins this.
- `AddStandaloneOutbox<TContext>()` takes the context from a new scope. That works with every registration method of EF Core, the
  pooled factory included, and disposing the scope returns a pooled context (run, EF Core 10.0.8). When the scope has no
  `TContext`, it asks for `IDbContextFactory<TContext>`, for applications that register only a factory of their own.
- Values that the application sets on the context of a request, such as a tenant, are missing in that new scope. With a pooled
  context they can still hold the value of an earlier request (run). A context that chooses its database or schema from such a
  value must not be used here.
- Both registrations of the one-line call must throw the same types of error, so that the loop in section 2 works with both. EF
  Core wraps them: when the server is away, `Database.OpenConnectionAsync` throws `InvalidOperationException`, or
  `RetryLimitExceededException` with a retrying strategy, and the loop catches neither (run). So the registration for a context
  opens the `NpgsqlConnection` of that context itself, or unwraps the error.
- The time limit of the library's own `COMMIT` (Q10): the command timeout of the connection string, and a fixed value, for example
  30 s, when that is 0.

**A limit until step 3.** The library can send ordinary messages after step 2, but its MassTransit inbox classes accept only
messages with `IOutboxEvent` until step 3. A plain MassTransit consumer can receive them. A Wolverine handler that uses
`InboxProcessor` passes `envelope.Id` for an ordinary message, because the message itself holds no id.

## 6. Decided by the owner

On 2026-12-27:

| # | Question | Decision | Alternatives not taken |
|---|---|---|---|
| 1 | Name of the injected service | `IOutbox` | `IOutboxFactory`: longer, and the application does not see that it creates anything |
| 2 | Name of the EF Core call | `Stage` | `Add`: says less. `Publish`: promises too much. |
| 3 | Service of the one-line call | A service of its own, `IStandaloneOutbox` | On `IOutbox`: the call would be at hand in business code, where it is a mistake |
| 4 | Business statements and ordinary messages in one round trip | In step 2, with `For(batch)` | **Later** (recommended): a smaller step 2, but one round trip more per commit |

The names `ExecuteAndInsertAsync` and `BatchOutbox` follow from decision 4 and are a proposal. So are all other names in section 3
that the table does not list, among them `NotifyCommitted`, which was added on 2026-12-28.

## 7. The outside review of 2026-12-28

An outside review of all documents was checked point by point against the code, with programs where a run could decide. Part of
it describes older versions of the texts. The points about the calls of this document:

| Point of the review | Result | What follows |
|---|---|---|
| The retry loop hides the last error, loses the stack trace and has no pause | **Right** (run over all sequences) | Corrected. The check found one more fault: the loop gave up at the first transient error. |
| No call takes a message held as `object` or as an interface | **Right** (run). The proposed overload with a `Type` is not needed. | The runtime type counts |
| `InsertManyAsync` takes no event ids | **Partly right.** The standard protection is a business key. | One sentence now, ids with the options of step 3 |
| `IOutbox` looks replaceable in tests, but its handles are not | **Right** | The part on tests in section 2 |
| `AddStandaloneOutbox<TContext>()` fails with a pooled context factory | **Wrong** (run) | The result is written down in section 5 |
| The group session is missing in the signatures | **Wrong.** It is an `IInboxProcessingSession`. | One sentence in section 1 |
| `lockWaitTimeout` is missing, the exception has no public constructor, and the error for `Stage(list)` names a call that does not exist | **Right** | Corrected |
| Empty `EventIds`, the needless wake, the order of registrations, the trace, and `IOutboxEvent` in the one-line call are not explained | **Right** | Section 3 |
| Errors should be thrown before there is a task | **Right,** for a forgotten `await` | Section 4 |
| `ValueTask` brings nothing without a pooled builder | **Right as a rule.** The calls behind it use one already. | One bullet in section 3 |
| The raw `COMMIT` breaks the `NpgsqlTransaction` | **Wrong,** as before (run) | Nothing |
| The wake list should use `Local.Contains`, and saved rows can be detached | **Rejected before,** in Q5. The proposed condition for detaching lost an event in two more cases (run). | Nothing |
| Leave out `For(batch)` for now | **Decided** by the owner in section 6 | Nothing |

A second check ignored the review and tried to break the design itself, with a small copy of `Stage` on PostgreSQL 17 and with the
real writer. A third check then did the same with the corrected text. They found these faults, all **run**, and all corrected
above or in the adoption design:

- Work repeated on the same context stored two events for one order. Ordinary messages have no id of their own that would stop
  the second one.
- "Repeat only the save" is wrong advice after a failed commit: nothing was stored, and there was no error.
- The retry sample dropped a change that was made before the strategy started, and stored its event.
- The job sample would have reported "already done" for other runs whose reports were never stored.
- The handler sample with a batch committed an event for stock that was never taken.
- The wake rule missed a signal: with `Clear()` between saves in one transaction, with an interceptor that saves again, and with one
  that throws after the commit. The first corrected rule still missed it when a transaction was disposed without a rollback. The
  rule was then made simpler and run again in 251 cases. 239 gave exactly the expected signals, and Q5 names the other twelve.
- An event from `InsertAsync` that was committed through EF Core woke nobody, and `IOutbox` had no call for it.
- Eight threads that called `Stage` on one context at the same time lost 19 of 3,625 events.

Two more outside reviews then read all design documents together
([results](2026-12-26-adoption-questions-q5-q30.md#two-reviews-of-all-design-documents)). For this document they led to the simpler
wake rule, the row on an outer transaction after a failed save, the pause with a random part in the retry sample, and the sentence
on `default` as an event id.
