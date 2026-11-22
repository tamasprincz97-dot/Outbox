# Background concurrency and DB connections: synthesis

Scope: three research topics (hosting, outbox libraries, job libraries), each fact-checked. I dropped or fixed every claim the checks marked wrong. Items still marked **unconfirmed** stay marked. Nothing was built or run. I read only two local docs: `docs/handover-2026-11-22-review-fixes-round2.md` (Q1) and the docs that the inputs cite.

---

## Short answers

1. **N background services.** `AddHostedService<T>()` called N times registers **one** service. The factory overload does the same. To get N, use `AddSingleton<IHostedService>(factory)` N times, or one type per instance. Most libraries register one hosted service and run N loops inside it.
2. **The owner's point is right.** In this library each in-flight batch keeps its transaction and row locks open while it publishes, so it holds one connection the whole time. N batches in flight means N connections, whether they run in 1 hosted service or N. **What costs connections and locks is the number of batches in flight, not the number of hosted services.** Only a design that commits the claim before publishing (a lease, E11) frees the connection during the publish.
3. **End-of-drain fix.** The established pattern is one hosted service with a fixed cap of independent loops: Hangfire `WorkerCount`, Quartz `SemaphoreSlim(MaxConcurrency)`, N readers on one Channel. That is the "several workers sharing one cap" option, built **inside the one existing hosted service**. It needs no second registration. Several workers without a cap is the one shape no library examined uses.

---

## 1. Registering N background services in .NET 10

### What the host does
- The host starts whatever `GetRequiredService<IEnumerable<IHostedService>>()` returns (Host.cs line 94).
- `AddHostedService<T>()` calls `TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, T>())`. The factory overload `AddHostedService<T>(Func<IServiceProvider,T>)` also calls `TryAddEnumerable` (ServiceCollectionHostedServiceExtensions.cs lines 25 and 40 at release/10.0 `6ee61ac`; unchanged on main).
- `TryAddEnumerable` skips a descriptor when the service type, `GetImplementationType()` and the key all match an existing one (ServiceCollectionDescriptorExtensions.cs, about lines 452-485). For a factory, `GetImplementationType()` returns the delegate's second generic argument (ServiceDescriptor.cs line 307). So N factory calls with the same `T` keep only the first. `AddHostedService<IHostedService>(factory)` throws.

### The options

| Option | One-liner | Trade-off |
|---|---|---|
| Same type, N times | `services.AddHostedService<Worker>();` x N | Registers **one** instance. Does not work. |
| Plain singleton factory | `services.AddSingleton<IHostedService>(sp => new Worker(...));` x N | Works: `Add` does not deduplicate. Every instance gets the same logger category, and a type-keyed health check cannot tell them apart. |
| Marker generic | `services.AddHostedService<Worker<A>>(); services.AddHostedService<Worker<B>>();` | Works: each closed type is a distinct implementation type. One type per instance, fixed at compile time. |
| Keyed | `services.AddKeyedSingleton<IHostedService>(key, ...)` | **Never started.** A non-keyed enumerable takes only descriptors with a null key (CallSiteFactory.cs lines 323, 340, `KeysMatch` 422-430). Confirmed in source. |
| One service, N loops (usual) | `ExecuteAsync => Task.WhenAll(Enumerable.Range(0, n).Select(_ => LoopAsync(ct)))` | The pattern most libraries use. The service has to handle a faulted loop itself. |
| One service, Channel with N readers | `Channel.CreateBounded<T>(new BoundedChannelOptions(cap){ FullMode = Wait, SingleReader = false })`, then N `ReadAllAsync` loops | Microsoft's documented pattern for several consumers. The docs' queued sample uses a single reader and runs items one at a time. |
| One service, semaphore cap | `await gate.WaitAsync(ct); _ = RunAsync().ContinueWith(_ => gate.Release());` | Quartz's shape. Independent units, no barrier between them. |

### Pitfalls with N hosted services
- All instances share the same singletons (pipeline, dispatcher, publisher, options). Per-instance state must not live in a shared singleton.
- A hosted service is a singleton. It must create its own scope for scoped services such as a DbContext (MS Learn hosted-services page).
- `OutboxBackgroundService` is `internal`, so a user cannot register it a second time anyway (Q1).
- One legitimate case for N hosted services: N outboxes on N databases (multi-tenant). That case would also need named options or keyed services.

### Host behaviour on .NET 10 that matters here
- `HostOptions` defaults: `ShutdownTimeout` 30 s (line 24), `StartupTimeout` infinite (line 34), `ServicesStartConcurrently` and `ServicesStopConcurrently` false, `BackgroundServiceExceptionBehavior = StopHost` (**lines 59-60**). A faulted service calls `StopApplication` (Host.cs lines 196-202).
- Stop runs in reverse registration order (`_hostedServices.Reverse()`, line 243), bounded by `ShutdownTimeout`. `ApplicationStopping` fires after `StoppingAsync` and before `StopAsync` (line 256).
- With the concurrent options, the synchronous parts still run one at a time in registration order (ForeachService comment, lines 317-319).
- .NET 10 breaking change: `BackgroundService.StartAsync` runs all of `ExecuteAsync` through `Task.Run` (BackgroundService.cs line 46), so no synchronous prefix blocks startup.
- On .NET, `BackgroundService.StopAsync` cancels the stopping token and then calls `_executeTask.WaitAsync(token)` with `SuppressThrowing` (line 73). `Task.WhenAny` is only the netstandard branch. A service with N loops must await all of them in `ExecuteAsync`, or stop returns before they finish.
- One service with N loops and N services use the same number of connections. They differ in fault isolation (the host watches each service's task), in stop order and in observability.
- Version drift: .NET 11.0.0 is GA. There, `RunAsync` and `StopAsync` throw when a BackgroundService faults. `BackgroundService.StartAsync` on main is now a conditional, and what its other branch does is **unconfirmed**.

---

## 2. Does 1 service with N batches need N connections?

### For this library: yes
- One batch is one transaction. It claims rows with `FOR NO KEY UPDATE SKIP LOCKED`, publishes while it holds the locks, then saves outcomes and commits. The connection is busy until the commit.
- A PostgreSQL session runs one transaction at a time; savepoints stay inside the same transaction. So N open transactions need N backends. (Standard PostgreSQL behaviour; **no doc page cited in this research**.)
- `options.md`, "Bounded overlapping dispatch batches", already says the dispatch pool needs at least `ConcurrentBatches` connections.
- Neither pooling layer helps:
  - **Npgsql 10.x:** a multiplexed connection binds one physical connector for the whole transaction (v10.0.4 NpgsqlConnection.cs: line 50 `Connector`, line 634 `BeginTransaction` calls `StartBindingScope(Transaction)`). Multiplexing also throws on `Wait`/`WaitAsync` (lines 1458, 1501), so LISTEN does not work with it. **Npgsql 11 removed multiplexing.** A connection string that still sets `Multiplexing` has to change when the library moves to Npgsql 11.
  - **PgBouncer, transaction mode:** it assigns a server connection only during a transaction, so each open batch pins one. LISTEN and session advisory locks are not supported there. A LISTEN notifier needs a direct or session-mode connection.

### The full budget per instance (corrected)
- `ConcurrentBatches` dispatch connections,
- \+ 1 for the retry lane (`OutboxRetryService`, `options.md` line 122),
- \+ 1 LISTEN connection when the Npgsql notifier is used,
- \+ cleanup (`OutboxCleanupService`) while it runs,
- \+ the producers' business transactions if they share the data source.

Multiply by the number of instances. Compare with Npgsql's `Maximum Pool Size` (default 100) and with PostgreSQL `max_connections`, which bounds every pool on every instance.

The same shape also holds the xmin horizon while a batch waits on the broker (E2: up to `PublishBatchTimeout`). MassTransit's RepeatableRead transaction has the same cost.

### How other libraries do it

**Transaction held during the publish (same family as this library):**
- **MassTransit EF Core bus outbox** (v8.5.12, the latest open-source tag):
  - One `BackgroundService` per DbContext (`EntityFrameworkBusOutboxConfigurator` line 52). `DisableDeliveryService()` turns it off.
  - Concurrency comes from `RequestRateAlgorithm`: between 1 and `ceil(QueryMessageLimit/10)` concurrent `DeliverOutbox` calls, so 10 at the default `QueryMessageLimit` of 100. The count starts at 1 and adapts. Each pass ends at `Task.WhenAll` (RequestRateAlgorithm.cs lines 64, 67, 129-149).
  - Each call creates a new scope and DbContext (lines 103-105), so it has its own connection. It runs `BeginTransactionAsync` (line 117) and then `... LIMIT 1 FOR UPDATE SKIP LOCKED` on **one OutboxState row**, which covers one producer transaction, not a set of message rows. It sends sequentially and commits after the send loop (line 149).
  - One request repeats lock, deliver up to `MessageDeliveryLimit` (100) and commit until it has delivered at least 10 messages or makes no progress. So one transaction can stay open across 100 sequential sends.
  - Effective EF defaults: `MessageDeliveryTimeout` 10 s, `QueryDelay` 10 s, isolation level RepeatableRead. The 5 s values are only the option initialisers, which the EF configurators overwrite.
  - NuGet's current release is **9.3.0** (commercial licence). Its behaviour is **unconfirmed**.
- **Rebus.PostgreSql** (9.1.1): one forwarder loop and one connection. It runs `DELETE ... FOR UPDATE SKIP LOCKED LIMIT 100 ... RETURNING` in a transaction that stays open. The broker sends go out as one batch at the scope commit (`AbstractRebusTransport.Send` enqueues to `OnCommit`; read on master, **exact tag unconfirmed**), and only then does the DB commit. A failed broker commit rolls back the whole batch, so there is no per-message outcome.
- **Hangfire.SqlServer, old mode:** `DequeueUsingTransaction` keeps the connection and transaction open for the whole job. **Hangfire 1.8.0 made the lease (sliding invisibility, 5 min) the default.** The commit message says long-running transactions are no longer needed by default.

**Connection freed during the publish:**
- **Wolverine** (V6.64.2):
  - The row is inserted in the business transaction. After commit, `EnqueueOutgoingAsync` posts the envelope to a per-endpoint in-memory sending agent, which sends with no transaction and deletes the row on success. A slow endpoint does not block other endpoints.
  - Recovery runs in one `DurabilityAgent` per database, which executes its commands one at a time. Its owner_id claim is a plain SELECT followed by an unguarded `UPDATE ... SET owner_id = @node WHERE id = ANY(@rids)`. **It is not a race-safe lease.** It is safe only because one agent owns the database (assigned by a leader in Balanced mode; single assignment is **unconfirmed line by line**).
  - Stale-lease expiry: `owner_id = 0 WHERE timestamp <= now - OutboxStaleTime`.
- **DotNetCore.CAP** (v10.0.2):
  - After commit, CAP sends from memory. By default the committing caller sends inline. With `EnablePublishParallelSend`, CAP uses a bounded single-reader Channel and `Task.WhenAll` batches of `ProcessorCount*10` messages.
  - Each message's status update is its own short write.
  - The retry SELECT takes no row lock. The only cluster coordination is an optional TTL lock row (`UseStorageLock`). Messages that were actually retried go sequentially. Scheduled rows that were never sent can still use the parallel channel.
- **Brighter** (10.8.1):
  - The primary path is inline: the producer calls `ClearOutbox` after commit, with no row lock.
  - `TimedOutboxSweeper` is only the fallback. It is one hosted service on its own thread, a cluster singleton through a Postgres advisory lock that keeps one connection for the whole sweep. It reads without a row lock and sends sequentially, **newest first**.
- **NServiceBus:** no relay. It dispatches inline after the handler's transaction commits, marks the record as dispatched, then acks (docs). Concurrency equals message-processing concurrency.
- **Hangfire.PostgreSql:** a short `UPDATE ... SET fetchedat = NOW()` whose subquery uses `FOR UPDATE SKIP LOCKED LIMIT 1`. It commits right away and releases the connection. Completion and requeue are guarded `WHERE id AND fetchedat` still match. Optional sliding heartbeat every `InvisibilityTimeout/5`. 20 workers do not hold 20 connections.
- **Quartz.NET:** a `SemaphoreSlim(MaxConcurrency = 10)` caps the jobs. The claim (fired-trigger rows) commits before the job runs, and crash recovery uses an instance heartbeat. Versions: v3.22.11 and v4.8.1 are current. 4.x merges acquire and fire into one commit.

### What the lease designs give up and gain
- **Cost:**
  - Two write round trips per batch, plus WAL and dead tuples for the claim UPDATE on a hot table.
  - A lease timeout to choose. A lease that expires mid-publish causes a duplicate, which at-least-once delivery allows.
  - A guarded completion that can find its lease already lost.
  - A crash leaves stale leases until the timeout. A crashed transaction releases its locks at once.
- **Gain:**
  - Connections scale with claim and save time, not with publish time.
  - No xmin pin during a broker stall.
  - PgBouncer transaction mode becomes efficient.
- The repository removed persisted leases before (`b1c94aa`) and keeps E11 as the measured candidate. A lease claim here would need a guarded `UPDATE ... WHERE owner = 0 OR lease expired ... RETURNING`, not Wolverine's unguarded update.
- Note on naming: E10's "Lanes" is a connection-store mode (opt-in; Pooled is the default). It is not the pipeline lanes. Both modes hold one connection per in-flight batch.

---

## 3. What this means for the end-of-drain wait fix

**The rule:** connections and row locks scale with the number of batches in flight. The number of hosted services or worker loops does not matter. One worker with 4 batches and two workers with 2 batches each both hold 4 connections and 4 sets of locks.

| Option | Connections and locks | Peer precedent |
|---|---|---|
| E2: a caught-up lane keeps listening on the notifier inside one drain | Unchanged (`ConcurrentBatches`) | None found directly. It keeps the drain structure and removes its end barrier. |
| Several workers sharing one cap of `ConcurrentBatches` | Unchanged | **Yes, this is the established pattern:** Hangfire `WorkerCount` loops, Quartz `SemaphoreSlim`, N Channel readers, all inside one hosted service. |
| Several workers without a cap | Up to workers x `ConcurrentBatches` (2 workers: 8 connections and 8 open transactions), twice the retries during an outage, twice the empty polls when idle | None. No library examined does this. |

Points that bear on the choice:
- **Today's wait is the same barrier MassTransit has.** `DrainAsync` lanes are independent inside a drain, but the drain waits for all lanes before it listens again. `RequestRateAlgorithm.Run` ends each pass at `Task.WhenAll` in the same way. CAP's parallel mode does the same per batch. The one-wave `OutboxPipeline.DispatchAsync` (lines 34-69) also has a per-wave barrier. So copying MassTransit would not remove the wait.
- **The shared-cap option needs no second hosted service.** Q1 assumes a library change because `OutboxBackgroundService` is `internal` and `AddHostedService` registers a type once. Both are true. But the peer pattern puts the N loops inside the one registered service, gated by one cap of `ConcurrentBatches`, so the registration question does not arise. The ownership of the round object, the counters and the outage log change as Q1 describes.
- **Fault handling moves into the service.** With one service, a faulted loop does not trip `BackgroundServiceExceptionBehavior.StopHost`. The service must restart or propagate the fault itself, and await every loop in `ExecuteAsync` so that shutdown waits for them.
- **E2 and the shared cap cost the same in connections.** Choose on code complexity, allocations and the M8 stall-arm result, not on connections. Neither is measured. The pass test for both is `ARowCommittedWhileOneLaneHangs_IsNotClaimedUntilTheHangEnds`.
- **Only E11 (lease claim) lowers the connection count.** It is a different decision from the end-of-drain fix.

---

## Unconfirmed or not checked
- MassTransit v9.3.0 delivery behaviour (source not public).
- Wolverine's leader assigns each agent to one node: inferred from the agent model, not read line by line.
- Rebus send-on-commit: read on master, not at the 9.1.1 tag.
- What the other branch of `BackgroundService.StartAsync` does on main (.NET 11).
- A PostgreSQL docs citation for "one transaction per session".
- The `learn.microsoft.com/dotnet/core/extensions/queue-service` page was not re-read. The Parallel.ForEachAsync and TPL Dataflow docs were not fetched (not needed for the conclusions).
- NServiceBus TransactionalSession was not covered.

---

## Sources

**.NET hosting and DI** (dotnet/runtime at release/10.0 `6ee61ac938ae2c9731e5b95bfa8a4c125fda4feb` unless noted)
- https://github.com/dotnet/runtime/blob/6ee61ac938ae2c9731e5b95bfa8a4c125fda4feb/src/libraries/Microsoft.Extensions.Hosting.Abstractions/src/ServiceCollectionHostedServiceExtensions.cs#L22-L43
- https://github.com/dotnet/runtime/blob/6ee61ac938ae2c9731e5b95bfa8a4c125fda4feb/src/libraries/Microsoft.Extensions.DependencyInjection.Abstractions/src/Extensions/ServiceCollectionDescriptorExtensions.cs (TryAddEnumerable, about lines 452-485)
- https://github.com/dotnet/runtime/blob/6ee61ac938ae2c9731e5b95bfa8a4c125fda4feb/src/libraries/Microsoft.Extensions.DependencyInjection.Abstractions/src/ServiceDescriptor.cs (GetImplementationType, line 307)
- https://github.com/dotnet/runtime/blob/6ee61ac938ae2c9731e5b95bfa8a4c125fda4feb/src/libraries/Microsoft.Extensions.DependencyInjection/src/ServiceLookup/CallSiteFactory.cs (lines 323, 340, KeysMatch 422-430)
- https://github.com/dotnet/runtime/blob/6ee61ac938ae2c9731e5b95bfa8a4c125fda4feb/src/libraries/Microsoft.Extensions.Hosting/src/Internal/Host.cs (line 94; 196-202; 243; 256; 317-319)
- https://github.com/dotnet/runtime/blob/6ee61ac938ae2c9731e5b95bfa8a4c125fda4feb/src/libraries/Microsoft.Extensions.Hosting/src/HostOptions.cs (lines 24, 34, 59-60)
- https://github.com/dotnet/runtime/blob/6ee61ac938ae2c9731e5b95bfa8a4c125fda4feb/src/libraries/Microsoft.Extensions.Hosting.Abstractions/src/BackgroundService.cs (StartAsync line 46, StopAsync line 73)
- https://learn.microsoft.com/aspnet/core/fundamentals/host/hosted-services?view=aspnetcore-10.0
- https://learn.microsoft.com/dotnet/api/microsoft.extensions.hosting.hostoptions.servicesstartconcurrently?view=net-10.0
- https://learn.microsoft.com/dotnet/core/compatibility/extensions/10.0/backgroundservice-executeasync-task
- https://learn.microsoft.com/dotnet/core/compatibility/extensions/11/ihost-runasync-stopasync-throw-backgroundservice-failure
- https://learn.microsoft.com/dotnet/core/extensions/channels
- https://api.nuget.org/v3-flatcontainer/microsoft.extensions.hosting.abstractions/index.json (10.0.15 latest 10.x; 11.0.0 GA)

**Npgsql and PgBouncer**
- https://github.com/npgsql/npgsql/blob/v10.0.4/src/Npgsql/NpgsqlConnection.cs (lines 50, 634, 703, 1458, 1501, 1897)
- https://www.npgsql.org/doc/release-notes/11.0.html ("Removed multiplexing")
- https://www.npgsql.org/doc/connection-string-parameters.html (Maximum Pool Size 100)
- https://www.npgsql.org/doc/compatibility.html
- https://www.pgbouncer.org/features.html

**MassTransit** (v8.5.12 unless noted)
- https://github.com/MassTransit/MassTransit/blob/v8.5.12/src/Persistence/MassTransit.EntityFrameworkCoreIntegration/EntityFrameworkCoreIntegration/BusOutboxDeliveryService.cs
- https://github.com/MassTransit/MassTransit/blob/v8.5.12/src/MassTransit.Abstractions/Util/RequestRateAlgorithm.cs
- https://github.com/MassTransit/MassTransit/blob/v8.5.12/src/MassTransit/Configuration/DependencyInjection/OutboxDeliveryServiceOptions.cs
- https://github.com/MassTransit/MassTransit/blob/v8.5.12/src/Persistence/MassTransit.EntityFrameworkCoreIntegration/Configuration/Configuration/EntityFrameworkBusOutboxConfigurator.cs
- https://github.com/MassTransit/MassTransit/blob/v8.5.12/src/Persistence/MassTransit.EntityFrameworkCoreIntegration/Configuration/Configuration/EntityFrameworkOutboxConfigurator.cs
- https://github.com/MassTransit/MassTransit/blob/v8.5.12/src/Persistence/MassTransit.EntityFrameworkCoreIntegration/EntityFrameworkCoreIntegration/PostgresLockStatementFormatter.cs
- https://api.nuget.org/v3-flatcontainer/masstransit/index.json (9.3.0)

**Wolverine** (V6.64.2)
- https://github.com/JasperFx/wolverine/blob/V6.64.2/src/Wolverine/Persistence/Durability/DurableSendingAgent.cs
- https://github.com/JasperFx/wolverine/blob/V6.64.2/src/Wolverine/Transports/Sending/SendingAgent.cs
- https://github.com/JasperFx/wolverine/blob/V6.64.2/src/Persistence/Wolverine.RDBMS/DurabilityAgent.cs
- https://github.com/JasperFx/wolverine/blob/V6.64.2/src/Persistence/Wolverine.RDBMS/Durability/CheckRecoverableOutgoingMessagesOperation.cs
- https://github.com/JasperFx/wolverine/blob/V6.64.2/src/Persistence/Wolverine.RDBMS/Durability/BumpStaleOutgoingEnvelopesOperation.cs
- https://github.com/JasperFx/wolverine/blob/V6.64.2/src/Wolverine/Persistence/Durability/RecoverOutgoingMessagesCommand.cs
- https://github.com/JasperFx/wolverine/blob/V6.64.2/src/Persistence/Wolverine.Postgresql/PostgresqlMessageStore.cs (lines 176, 678)
- https://github.com/JasperFx/wolverine/blob/V6.64.2/src/Wolverine/Runtime/Agents/NodeAgentController.cs
- https://wolverinefx.net/guide/durability/

**CAP, Brighter, NServiceBus, Rebus**
- https://github.com/dotnetcore/CAP/blob/v10.0.2/src/DotNetCore.CAP/Processor/IDispatcher.Default.cs
- https://github.com/dotnetcore/CAP/blob/v10.0.2/src/DotNetCore.CAP/CAP.Options.cs
- https://github.com/dotnetcore/CAP/blob/v10.0.2/src/DotNetCore.CAP/ICapTransaction.Base.cs
- https://github.com/dotnetcore/CAP/blob/v10.0.2/src/DotNetCore.CAP/Processor/IProcessor.NeedRetry.cs
- https://github.com/dotnetcore/CAP/blob/v10.0.2/src/DotNetCore.CAP.PostgreSql/IDataStorage.PostgreSql.cs
- https://github.com/BrighterCommand/Brighter/blob/10.8.1/src/Paramore.Brighter.Outbox.Hosting/TimedOutboxSweeper.cs
- https://github.com/BrighterCommand/Brighter/blob/10.8.1/src/Paramore.Brighter.Outbox.Hosting/TimedOutboxSweeperOptions.cs
- https://github.com/BrighterCommand/Brighter/blob/10.8.1/src/Paramore.Brighter/OutboxProducerMediator.cs
- https://github.com/BrighterCommand/Brighter/blob/10.8.1/src/Paramore.Brighter.Outbox.PostgreSql/PostgreSqlQueries.cs
- https://github.com/BrighterCommand/Brighter/blob/10.8.1/src/Paramore.Brighter.Locking.PostgresSql/PostgresLockingProvider.cs
- https://docs.particular.net/nservicebus/outbox/
- https://github.com/rebus-org/Rebus.PostgreSql/blob/9.1.1/Rebus.PostgreSql/PostgreSql/Outbox/OutboxForwarder.cs
- https://github.com/rebus-org/Rebus.PostgreSql/blob/9.1.1/Rebus.PostgreSql/PostgreSql/Outbox/PostgreSqlOutboxStorage.cs

**Hangfire and Quartz**
- https://github.com/HangfireIO/Hangfire/blob/main/src/Hangfire.Core/BackgroundJobServerOptions.cs
- https://github.com/HangfireIO/Hangfire/blob/main/src/Hangfire.SqlServer/SqlServerJobQueue.cs
- https://github.com/HangfireIO/Hangfire/blob/main/src/Hangfire.SqlServer/SqlServerStorageOptions.cs (default changed in v1.8.0)
- https://github.com/hangfire-postgres/Hangfire.PostgreSql/blob/master/src/Hangfire.PostgreSql/PostgreSqlJobQueue.cs
- https://github.com/hangfire-postgres/Hangfire.PostgreSql/blob/master/src/Hangfire.PostgreSql/PostgreSqlFetchedJob.cs
- https://github.com/hangfire-postgres/Hangfire.PostgreSql/blob/master/src/Hangfire.PostgreSql/PostgreSqlStorageOptions.cs
- https://github.com/quartznet/quartznet/blob/v3.13.1/src/Quartz/Simpl/TaskSchedulingThreadPool.cs (constants unchanged in v3.22.11)
- https://github.com/quartznet/quartznet/blob/v3.13.1/src/Quartz/Impl/AdoJobStore/JobStoreSupport.cs

**Local (read only)**
- C:/Users/tamas/source/repos/Outbox/Princz.Outbox/Outbox/BackgroundService/OutboxServiceCollectionExtensions.cs (lines 20-21)
- C:/Users/tamas/source/repos/Outbox/Princz.Outbox/Outbox/BackgroundService/OutboxPipeline.cs (DispatchAsync 34-69, DrainAsync 77-85)
- C:/Users/tamas/source/repos/Outbox/docs/performance/options.md ("Bounded overlapping dispatch batches"; line 29; line 122)
- C:/Users/tamas/source/repos/Outbox/docs/performance/experiments-2026-11-08.md (E2 row, line 195; E11 note, line 325)
- C:/Users/tamas/source/repos/Outbox/docs/handover-2026-11-22-review-fixes-round2.md (Q1, lines 340-364)
