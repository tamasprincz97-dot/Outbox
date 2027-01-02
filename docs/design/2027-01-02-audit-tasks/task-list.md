# What to build next to be ahead of MassTransit and Wolverine

2027-01-02. Code read at `7da34c95`. This page turns the comparative audit into tasks. The audit is a third party's text: each of its claims was checked first, and section 5 says which ones hold.

- **MEASURED**: a probe or a test run, with the figure. **READ**: seen in the code (file:line) or at a URL. **REASONED**: concluded, not run. **RECORDED**: a figure of an earlier run that is written down in the repository, not run again for this page.
- Bytes and counts hold on every machine. **No time was measured, so nothing here says "faster".**
- Long material (SQL, samples, probe output) is in the notes beside this file: `faults.md`, `allocation.md`, `database.md`, `api.md`, `core.md`, `rabbitmq.md`, `kafka-nats.md`.
- Sizes: **S** one small change, **M** one pull request with several classes and tests, **L** several pull requests.
- Files without a folder are found by their name in the repository.

## 1. The answer

**Ahead today**

- *Memory.* With EF Core, an inbox and an outbox on both sides, a handled message of 512 B costs the process 19 KB here, 44 KB in Wolverine 7.4.3 with a pooled context (one round only), 91 KB with the registration that Wolverine documents, and 385 KB in MassTransit 8.5.12 (MEASURED, `allocation.md` section 3). Without EF Core it is 2.2 KB in groups of 16 and 3.3 KB alone.
- *Round trips.* With `IHandle<T>` up to 16 messages share one round trip and one commit: markers, business rows and events together (READ, `NpgsqlRecordedBatch.cs`; those of the two others are counted from source, not traced). A handler with a transaction of its own takes 3 round trips for each message, besides those of its own statements. The two others work message by message unless a batch consumer is written.
- *RabbitMQ defaults.* Quorum queues, a delayed retry in the broker and at-least-once dead letters come without a setting (READ, `RabbitMqQueue.cs`).
- *Safety by default.* Inbox and outbox are always on. In the two others they are a choice.

**Behind today**

- *Functions.* No sagas, no request/response, no recurring messages, no way to look at or replay the dead letters of a handler, no headers in a handler.
- *Kafka and NATS.* We publish to both and receive from neither.
- *First use.* The tables must be created by hand. `context.Schedule` stores a message that nobody sends unless one more service is registered. Handler settings exist only in an attribute.
- *.NET 11.* On EF Core 11 a handler with a pooled context stops working, and a failed save throws the wrong exception (MEASURED).
- *SQL Server.* Not supported. Both others support it.

**The five tasks that change this most**

1. **T1**: run on .NET 11 and EF Core 11. Without it a new application with EF Core 11 breaks on us.
2. **T7**: `AddMessaging` is complete, with its tables. It removes the first three things a new user falls over.
3. **T8**: say what a failure means. A bad message ends at once, and a dependency that is away costs no dead letters.
4. **T16**: sagas, with one commit for 16 messages.
5. **T18**: receive from Kafka, then from NATS.

T3 (a comparison that anybody can repeat) changes no function, but without it no lead may be claimed in public.

## 2. Scoreboard

| Goal | Today against MassTransit 8/9 | Today against Wolverine 7 | Changed by |
|---|---|---|---|
| Performance (time) | **Unknown.** No session of the comparison with the whole messaging library on a quiet host is recorded | **Unknown** | T3 makes the harness fit for it. The session itself is the plan's item 5 and MEA-1, MEA-2 |
| Low allocation | **Ahead**: 19 KB against 385 KB with EF Core (MEASURED, 8.5.12). Version 9 not measured | **Ahead** of the documented registration: 19 KB against 91 KB. 44 KB with a pooled context is one round, so that lead is not proven yet (MEASURED, 7.4.3) | Running work on send, receive and claim; T3, T18 |
| Zero where possible | The dispatcher's core and the unused parts of a handler cost 0 B (MEASURED, gates in CI). The rest is mostly the clients: 722 to 761 B to receive and acknowledge one message with RabbitMQ.Client | the same | No task here: a receiver of our own stays closed (RMQ-4) |
| Easy to use | **Level in lines, behind in what the API can say**: 82 code lines for five programs on both sides, 32 library names against 34 (MEASURED by count) | **Behind**: 82 lines against 63 | T7 to T12 |
| Core functions | **Behind**: sagas, request/response, recurring messages, headers, pause | **Behind**: the same, and dead letters | T8, T10, T14 to T17 |
| Database work | **Ahead**: 1 round trip for a group of up to 16 with `IHandle<T>`. The only count for MassTransit is a saga message with its EF outbox, 18 (REASONED from its source). The figure to set beside it would be 2 for 16, and it is not built (T16). A plain consumer of MassTransit was not counted | **Ahead** in round trips (REASONED from its source). **Behind** on the size of the inbox: we keep markers 32 days, Wolverine 5 minutes | T20; T16 keeps the lead for sagas |
| Create and configure queues | **Ahead** on defaults. **Behind**: several broker nodes, deploy only, settings for one handler | **Behind**: several nodes, verify only, settings for one endpoint | T4, T6, T9, T13 |
| PostgreSQL, newest | Level: 17 and 18 in CI, 19.0 runs `outbox.sql` (MEASURED) but is not in CI | Level | T1 |
| RabbitMQ, newest | **Ahead**: needs 4.3 and uses its delayed retry; client 7.3.1 is the newest | **Ahead** | T4, T6 |
| Kafka, newest | **Behind**: no receiver. The publisher sends 18 requests where 2 are enough (MEASURED) | **Behind**: no receiver; the same client (Dekaf), eight minor versions old | T2, T18 |
| NATS, newest | Publishing only, and MassTransit has no package that we found | **Behind**: no receiver | T2, T18 |
| SQL Server | **Behind**: not there | **Behind**: not there | Owner decision 5 |

## 3. Waves

**Running now, not designed again here:** ordering by key (`IHandleByKey<T, TKey>`), the bytes of a claim (GC-3), allocations of send and schedule, allocations of the RabbitMQ receive path, the package rehearsal, and the recovery tests. Group handlers (`IHandleGroup<T>`) are designed and approved; they follow the keys.

| Wave | Runs in parallel | Waits for |
|---|---|---|
| **1, start now** | **T1** platform, **T2** Kafka and NATS publishers, **T3** comparison, **T4** RabbitMQ nodes, **T5** upgrade and crash proof | T5: the recovery tests are merged |
| **2, the core of messaging** | *Lane A:* ordering by key, then group handlers, then **T8** failures, then **T10** types and headers. *Lane B:* **T6** RabbitMQ limit, then **T7** complete setup, then **T9** settings | T6: the ordering work, which edits the same receiver. T8: group handlers **and T6** (both edit the receiver). T9: group handlers and T6. T10: the two allocation branches |
| **3, breadth** | *Lane A:* **T14** redelivery and dead letters, then **T16** sagas. *Lane B:* **T13** topology, then **T17** request/response. *Free:* **T11** harness, **T12** MassTransit consumer, **T15** recurring messages | All: T7. T12: T10. T13: T6 and T9. T14: T8 and T9. T16: T14, decision 3, and the tables of T15 are merged, so that two migrations do not cross. T17: T13 and decision 4 |
| **4, reach** | **T18** Kafka, then NATS; **T19** native AOT; **T20** inbox slices | T18: T2, T8, T11, the statement of T14 and decision 6. T19: T10. T20: T7 and T16 (the same schema files) |

**The first release of the messaging packages waits only for T1, T6 and T7** (and for the ordering work that runs now). What they change cannot be changed quietly later: the arguments of a queue, which services `AddMessaging` starts, and a package that breaks on EF Core 11. T8 to T20 only add calls, so they can follow in later versions. **This changes the plan**, which publishes only after milestone M2 (`2027-01-01-messaging-next-implementation-plan.md`, row "First release"): group handlers, the harness (T11, B4) and the MassTransit move (T12, B5) would then come after the first release. The owner has not decided this.

Files that two tasks share, so that nobody is surprised:

| File | Who edits it | Rule |
|---|---|---|
| `GroupProcessor*.cs` | keys, group handlers, T8, T14, T16 | Lane A only, one after the other |
| `RabbitMqReceiver.cs`, `RabbitMqReceivers.cs`, `RabbitMqSession.cs` | keys, T6, T8, T9, T10, T13, T14 | In this order. T8 and T9 are in different lanes: T9 edits only `RabbitMqReceivers.Create`. T13 edits the declaration in `OpenAsync`, T14 the headers in `Read`; whoever is second rebases |
| `RabbitMqMessagingBuilderExtensions.cs` | T4, then T10, T13 | T4 is done before wave 2 |
| `HandlerEndpoints.cs` | keys, group handlers, T9, T19 | One after the other |
| `MessagingBuilder.cs` | T7 to T10, T15 | It is one sealed class today. T8 or T7, whichever is first, makes it `partial`; each task then adds its calls in a file of its own |
| `Directory.Packages.props` | T1 (lines 83-86), T2 (lines 67-69) | No overlap |
| `.github/workflows/tests.yml` | T1, then T5 | The file has no weekly trigger today. T1 adds `schedule:` and keeps the usual jobs out of it; T5 adds one job |
| `outbox.sql`, `outbox-split.sql`, migrations | T15, T16, T20 | One after the other |

## 4. Tasks

### T1. .NET 11, EF Core 11 and PostgreSQL 19 — size M

**Why.** Our EF packages have no upper bound, so an application on EF Core 11 takes them and breaks:
- A handler with a pooled context fails on its second message. 13 of 34 handler tests fail on EF Core 11.0.1; with one added line 36 of 36 pass, on 11.0.1 and on 10.0.8 (MEASURED). Cause (READ): `EnlistedContext.End()` in `DbContextEnlistment.cs` never closes the open that `UseTransaction` counted, and EF 11.0.1 no longer sets that count to 0 ([10.0.8](https://raw.githubusercontent.com/dotnet/efcore/v10.0.8/src/EFCore.Relational/Storage/RelationalConnection.cs), line 1043, against [11.0.1](https://raw.githubusercontent.com/dotnet/efcore/v11.0.1/src/EFCore.Relational/Storage/RelationalConnection.cs), line 1027).
- A failed save throws `MissingMethodException` in place of `DbUpdateConcurrencyException` (MEASURED), because `GetTableColumnMappings` takes another type in EF 11 (READ, `OutboxSaveChangesInterceptor.cs:744`). Version 0.2.0 has the same call.
- Both others already ship for net11.0: [Wolverine 7.4.4](https://api.nuget.org/v3-flatcontainer/wolverinefx.entityframeworkcore/7.4.4/wolverinefx.entityframeworkcore.nuspec), [MassTransit 9.3.2](https://api.nuget.org/v3-flatcontainer/masstransit.entityframeworkcore/9.3.2/masstransit.entityframeworkcore.nuspec). PostgreSQL 19.0 is out since [2026-11-19](https://www.postgresql.org/support/versioning/).

**What the user writes.** Nothing. The package follows the target of the application.

**Steps.**
1. Its own small pull request: `database.CloseConnection();` between `UseTransaction(null)` and `SetDbConnection(null, …)` in `EnlistedContext.End()`, with a test that handles three messages on one pooled context.
2. `net10.0;net11.0` in `Princz.Outbox.Persistence.EFCore`, `Princz.Messaging.EntityFrameworkCore`, `Princz.Outbox.Inbox.Wolverine`. All other packages stay on net10.0 only.
3. `Directory.Packages.props`: EF Core `[10.0.8,11.0.0)` for net10.0 and `[11.0.1,12.0.0)` for net11.0, the provider likewise.
4. `OutboxSchemaOptions.cs`: the constructor of `OutboxMigrationsSqlGenerator` takes one argument more under `#if NET11_0_OR_GREATER`.
5. CI: the EF tests also on net11.0; weekly, the net10.0 tests on the .NET 11 runtime (`DOTNET_ROLL_FORWARD=Major`); the job `postgres-18` becomes a matrix of 18 and 19.
6. `docs/monitoring.md`: `REPACK (CONCURRENTLY)` and parallel index vacuum of [PostgreSQL 19](https://www.postgresql.org/docs/19/release-19.html). `release-notes.md:144` no longer tells EF users to stay on 10.

**Tests.** The suite on both targets. A new console project outside the solution that takes the packed packages and provokes a concurrency conflict. The 4 of 323 tests that still failed on EF 11 get an explanation or a fix.
**Pass rule.** No `MissingMethodException`; the console project catches `DbUpdateConcurrencyException`; net10.0 results unchanged; the PostgreSQL 19 job green three times in a row.
**Depends on** nothing. **Risk:** an application that targets net11.0 and stays on EF Core 10 gets the net11.0 package, which needs EF Core 11, so it must update EF Core together with us (NuGet reports a downgrade). One that targets net10.0 is not affected, also when it runs on .NET 11. Say it in the release notes. Two targets double the run of the EF tests. Wolverine 6 does not run with Npgsql 11, so `Inbox.Wolverine` may have to wait for Wolverine 7 on net11.0.

### T2. Kafka and NATS publishers on the newest clients, with fewer requests — size S to M

**Why.**
- For events without a key the Kafka publisher spreads each batch over all partitions. A batch of 100 on 12 partitions takes 17.9 produce requests; with one setting it takes 2.3, and a batch of 16 takes 1.95 in place of 9.89 (MEASURED, 100 batches each). Cause (READ): the publisher sets `linger.ms=0` (`KafkaOutboxPublisher.cs:205`), and [librdkafka](https://raw.githubusercontent.com/confluentinc/librdkafka/v2.16.0/src/rdkafka_conf.c) (lines 4656-4658) makes the sticky time twice the linger, which is 0, and 0 turns it off.
- Dekaf is at 1.29.0 here and 1.37.0 on nuget.org (2027-01-02), NATS.Client.JetStream at 3.3.2 and 3.4.1. Confluent.Kafka 2.16.0 is the newest stable one; the 4.x line is only a preview.
- The guide tells NATS users only "nak it" (`docs/guide.md:2435`). At `MaxDeliver` NATS stops delivering, and the message stays in the stream without a dead letter.

**What the user writes.** Nothing new. `options.MaxRequestBytes = 4 * 1024 * 1024;` for larger bodies with Dekaf.

**Steps.**
1. `KafkaOutboxPublisher.cs`: `settings.TryAdd("sticky.partitioning.linger.ms", "10")` beside the linger line, only when the user set neither that nor a linger.
2. `Directory.Packages.props`: Confluent.Kafka `[2.16.0,3.0.0)`, Dekaf 1.37.0, NATS.Client.JetStream 3.4.1. The upper bound keeps the other API of 4.x away.
3. `KafkaDekafOutboxPublisherOptions.cs`: `MaxRequestBytes`, default 1 MiB; `MaxMessageBytes` follows it less 16 KiB. Correct the remark that the builder cannot raise it.
4. `docs/guide.md`, NATS: nak with a delay, set `MaxDeliver`, publish to a dead-letter subject and then terminate, send progress for a long handler. One working sample.

**Tests.** A count of produce requests from the client's statistics in `KafkaOutboxPublisherTests`; a body of 2 MiB with Dekaf; the NATS sample as a test.
**Pass rule.** At most 4 produce requests for a batch of 100 over 100 batches on 12 partitions, nothing lost, bytes per message not above today; events with a key land on the same partitions as before; all tests green; a failing NATS message is on the dead-letter subject exactly once.
**Depends on** nothing. **Risk:** one partition receives a whole batch, so consumers see a less even load within 10 ms. Say it in the release notes.

### T3. A comparison with MassTransit and Wolverine that anybody can repeat — size M

**Why.** The figures of section 1 come from a probe that is not in the repository. The harness that is there is not fit to publish (READ): its roles set no Server GC, `serverGc` is written down (`RoleSettings.cs:60`) but never checked, a failed control returns exit code 0 (`framework_comparison.py:917`, `:1062-1064`), and Wolverine compiles its code while it runs (`Wolverine/Program.cs:114`). The ratios of the audit (9.19 and 19.79 times) divide figures that do not belong together.

**What the user writes.**
```bash
python3 framework_comparison.py allocation --arms messaging-16,messaging-1,messaging-ef,masstransit8-ef,wolverine7-ef
```

**Steps.** In `benchmarks/Outbox.FrameworkComparison` only.
1. A command `allocation`: bytes of the consuming process for a message, warm, 512 B and 8 KiB, with a count of handled, lost and doubled messages.
2. Arms: groups of 16, groups of 1, scoped handler, EF Core; MassTransit 8 with its EF outbox; Wolverine 7 with its EF outbox, once as documented and once with a pooled context.
3. `DOTNET_gcServer=1` for every role. A role that reports `serverGc: false` makes the run void.
4. A failed control ends `session` with an exit code other than 0.
5. Wolverine with code written before the start (`TypeLoadMode.Static`), as in production.
6. Three tables that are never mixed: EF Core against EF Core; our handlers without EF Core; the others without any persistence.

**Tests.** `test_framework_comparison.py`: a planted Workstation GC and a planted failed control.
**Pass rule.** Three rounds with a spread of at most 3%, nothing lost or doubled. "Ahead" is written only when our highest round is below their lowest.
**Depends on** nothing. Replaces the allocation part of MEA-2, and carries out MEA-1 and MEA-9. **Risk:** the settings of the other two are ours. Publish them, so that their authors can object.

### T4. RabbitMQ: several broker nodes — size S

**Why.** `UseRabbitMq` takes one address (READ, `RabbitMqMessagingBuilderExtensions.cs`, `Factory`). When that node is down, a host cannot connect although the cluster works. There is a way out today that nobody finds: set `EndpointResolverFactory` of the client in `ConfigureConnection`. So this task is about ease and a test, and it stays small. MassTransit has `UseCluster`, Wolverine `AddClusterNode`.

**What the user writes.**
```csharp
.UseRabbitMq(new Uri("amqps://app:secret@rabbit1/prod"), o => o.Nodes = ["rabbit1", "rabbit2", "rabbit3:5671"])
```

**Steps.**
1. `RabbitMqMessagingOptions.Nodes`: a list of `host` or `host:port`. User, vhost and TLS come from the address. An empty or bad entry fails at the start and is named.
2. `Factory(...)`: when nodes are set, `EndpointResolverFactory` returns a `DefaultEndpointResolver` over them, each with its own TLS server name. It is set before `ConfigureConnection` runs, so a resolver of the user wins. Publisher and receivers use this one method, so both are covered.
3. The start log names the node that was chosen.

**Tests.** On the existing three-node fixture (`RabbitMqClusterFixture`): start with the first node down; stop the node in use while messages flow. A unit test for the parsing and the TLS name.
**Pass rule.** One of three nodes stopped while 1,000 messages are sent and handled: 1,000 of 1,000 handled exactly once, in 5 of 5 runs. Without `Nodes` nothing changes.
**Depends on** nothing; the running ordering work does not touch these two files. **Risk:** hosts may gather on one node after a restart. The resolver picks at random, which is enough for now.

### T5. Prove the upgrade and the crash of the dispatcher — size M

**Why.** Two promises have no test (READ: none found). The dispatcher of 0.2.0 running beside the new one; and the plain dispatcher killed between the broker's confirm and the saved outcome. A hazard is documented and not pinned: 0.2.0 sends a row for a named queue to the subscribers of its type and marks it done, so the command is lost (`docs/guide.md:151-153`).

**What the user writes.** Nothing. The upgrade page gets a table of which mix is safe.

**Steps.**
1. `interop/upgrade`: two console programs, one with the packages 0.2.0 (packed from the tag `v0.2.0` when the feed is not at hand) and one with the current code, on one database and one broker. The pattern exists in `interop/masstransit`.
2. Three cases: 2,000 plain events with both running; queue rows while only dispatchers with metadata version 2 run (they must wait); queue rows with 0.2.0 running (pins the documented loss, so that a change is noticed).
3. Kill tests in the style of `RecoveryHost.cs`: end the process after the publish, after the confirm, and after the saved outcome is sent but before its answer.
4. A control: a changed copy that marks rows done before the confirm must fail the kill test.
5. `ci/test-upgrade.sh`, and one weekly job in `tests.yml` after T1.

**Tests.** They are the task.
**Pass rule.** Three runs of the mixed case without a missing event; 20 rounds for each kill point without a missing event, repeats only with the same id; the control fails in every run.
**Depends on** the recovery tests being merged (they change `RecoveryHost.cs`), and on T1 for the CI file. **Risk:** kill tests are slow. Keep 3 rounds in the normal run and 20 in the weekly one.

### T6. RabbitMQ: a limit that can change, a consumer timeout of our own, clear refusals — size M

**Why.** Three things become fixed with the first release, or stay a trap after it.
- `x-delivery-limit` is an argument of the queue (READ, `RabbitMqQueue.cs`: limit + 1). To change 5 into 8 a user needs a new queue: the broker refuses with 406. A policy can only lower it (MEASURED on 4.3.9 and 4.4.2).
- The broker ends a consumer that holds a message longer than [30 minutes](https://www.rabbitmq.com/docs/consumers). Our guide says there is none by default (`messaging-performance-guide-2026-12-31.md:242`). The [source of 4.4.2](https://raw.githubusercontent.com/rabbitmq/rabbitmq-server/v4.4.2/deps/rabbit/src/rabbit_fifo.erl) has 1,800,000 ms as the default of a quorum queue, and 4.3.9 has the same (READ). With groups of 16, more than 56 s for each message can reach it (REASONED).
- The 406 text of the broker does not say what to do.

**What the user writes.** `o.DeliveryLimit = 8;` and restarts. No new queue.

**Steps.**
1. `RabbitMqQueue.cs`: `x-delivery-limit` is always 100. The library counts by itself, as it does today at `IsLast`. Refuse a `DeliveryLimit` above 98.
2. `RabbitMqReceiver.ReadCount`: `IsSpare` becomes `delivered > limit`, because the limit can have been lowered. Such a message did not lose its process, so its fault must not say `ConnectionLost`.
   **The messages that no handler sees:** while an event is younger than `UnknownNameWait` (one day by default), `ForUnknownName` and `ForUnknownContent` give it back uncounted. That stays. After that they answer `Reject` and rely on the broker to end it (READ, `RabbitMqReceiver.cs`). With 100 at the broker this second part would take about 100 deliveries, with up to 30 s between. So once the message counts, they must compare the count with the limit themselves and answer `DeadLetter`.
3. The same method, replayed messages: today only the broker ends a replayed message that kills its process, at limit + 1. With 100 it would kill about 100 times. So a replayed message is a spare one when `counted > limit + 1`. A count that the message brought along after one replay under the same limit is never above that. After a second replay, or after a lowered limit, a message can go back to the dead letters without a run, but is never lost (REASONED; needs the test below).
4. `RabbitMqSession.ConsumeAsync`: send `x-consumer-timeout` when the longest healthy hold is above 30 minutes: (ceil(Prefetch / (Concurrency x GroupSize)) + 1) x GroupSize x timeout of the handler, plus one minute; for a handler with a key use Prefetch x timeout, because one key can hold them all. A handler without a limit gets the largest value. The argument of the consumer wins over queue and policy (MEASURED).
5. Wrap a 406 in a text that names queue, argument, both values, the option and the way out. Correct the guide.

**Tests.** Limits 5, 8, 3 on one queue; an old message with an unknown name, and one with an unknown compression; a process that dies with a message, fresh and after a replay; a handler of 10 s under a broker policy of 3 s; a queue with another retry delay.
**Pass rule.** Every change of the limit starts, and a failing message becomes a dead letter at the right attempt in 20 of 20 runs on 4.3 and on 4.4; the process-killing message ends after at most limit + 2 crashes, also after a replay; an unknown name that is older than `UnknownNameWait` ends after limit + 1 counted deliveries (today limit + 2, because the broker gives one more than its argument), and a younger one still goes back uncounted; the 10 s handler runs once in 20 of 20; the allocation gates stay.
**Depends on** the ordering work. **Must be in before the first release.** **Risk:** owner decision 2.

### T7. `AddMessaging` is complete, and its tables are created and checked — size M

**Why.** What a new user falls over first:
- `context.Schedule` stores the message, and nobody sends it or warns, unless the application also calls `AddOutboxScheduleService` (MEASURED: the row was still there after its time; READ, `MessagingBuilder.cs:121-131`).
- To publish from an endpoint there is no service: `IStandaloneOutbox` is null in an `AddMessaging` host (MEASURED).
- No call creates the tables. When three hosts run `outbox.sql` at once on an empty database, two fail; with a lock in front all three succeed (MEASURED).
- The start check does not see a missing or invalid index, autovacuum turned off, or a missing inbox table (READ, `NpgsqlOutboxStore.cs:615-740`, `InboxSchemaCheck.cs`).

**What the user writes.**
```csharp
builder.Services.AddMessaging(m => m.ForService("shop").UseNpgsql(shop).CreateTables().UseRabbitMq(rabbit).AddHandlers(typeof(Program).Assembly));
app.MapPost("/orders", (Order order, IStandaloneOutbox outbox, CancellationToken ct) => outbox.PublishInNewTransactionAsync(new OrderPlaced(order.Id), ct));
```

**Steps.**
1. `MessagingBuilder.AddStorage()` calls `AddOutboxScheduleService()` and registers `IStandaloneOutbox` over its own data source. An application that registered either before keeps its own. `AddStandaloneOutbox` **after** `AddMessaging` would now throw "already registered" (READ, `NpgsqlOutboxServiceCollectionExtensions.cs:157`), so it must replace ours: the order of the calls may not matter.
2. `UseEntityFramework<TContext>()` also calls `AddOutboxWriter()`, which exists and registers the interceptor. The application must still attach it, or the save throws: `AddDbContextPool<ShopDb>((sp, o) => o.UseNpgsql(shop).UseOutbox(sp))`. Show this line in the guide and in the error text.
3. `CreateTables()`, and `AddOutboxTableCreation()` for the outbox alone: the start check runs `OutboxSchema.CreateSql(layout, schema)` first, under a session advisory lock. **Not as a hosted service of its own:** `RabbitMqReceivers.StartingAsync` asks the storage before any service has started, `ServicesStartConcurrently` removes the order, and when the database is away at the start the tables must be made later, by the same loop that repeats the check (READ, `OutboxSchemaCheck.cs`, `MessagingStorage.cs`). Nothing missing: no DDL. Error 42501: a text that names the script. Refused when the application's own EF migrations map the tables.
4. One statement in the start check (`database.md`, section 4.1): a missing or invalid index is Critical with the exact SQL to repair it; autovacuum off or lost table settings is a Warning; a missing inbox table stops the start. It must accept the sliced inbox of T20 too.

**Tests.** Three hosts at once on an empty database, both layouts, another schema, a role without `CREATE`; a host with `ServicesStartConcurrently`; a database that answers only after the start; `AddStandaloneOutbox` before and after; each fault planted once.
**Pass rule.** 100 of 100 scheduled messages handled once without a further call; 20 of 20 rounds of three hosts, and the schema equals that of `outbox.sql`; no DDL on a complete database; each planted fault gives one log entry and a healthy database none.
**Depends on** nothing in code; lane B after T6. **Risk:** DDL from an application is not wanted everywhere, so it is opt-in.

### T8. Say what a failure means: `DeadLetterOn` and `PauseOn` — size M

**Why.** A message that fails validation uses all its attempts, because only an unreadable message ends at once (READ, `GroupProcessor.cs:466`). And when a payment service is away, every message fails, counts and becomes a dead letter: only an outage of PostgreSQL goes back uncounted, with a fixed pause of 1 s (READ, `GroupProcessor.cs:22`, `:304`, `:528`). MassTransit has `Ignore<T>` and a kill switch, Wolverine `AndPauseProcessing`.

**What the user writes.**
```csharp
.DeadLetterOn<ValidationException>()
.PauseOn<HttpRequestException>(e => e.StatusCode is null or >= HttpStatusCode.InternalServerError)
.PauseOn<TaskCanceledException>(e => e.InnerException is TimeoutException)      // HttpClient reports its own timeout like this
```

**Steps.**
1. Both calls add to one list of rules, asked in order after a handler failed. First PostgreSQL's outage as today, then `PauseOn`, then `DeadLetterOn`. A rule never sees a healthy message.
2. `GroupProcessor.cs`, where `Settlement` is chosen: a match of `DeadLetterOn` acts like the last attempt, with `Faulted<T>` as there.
3. A match of `PauseOn` rolls the group back, returns its messages and pauses the queue: 1, 2, 4 … 30 s. One small object for each queue, shared by its workers, which ask it in `RabbitMqReceiver.TakeAsync` before they take a message. After the pause one worker tries **one message alone**; success opens the queue.
   **What counts.** One bad order can make a healthy service answer 500 every time. If nothing counted, it would pause the queue again and again and never end; and if the trial were a whole group, this one message could keep the queue closed for ever. So the message whose failure **closes an open queue** counts one attempt. The others of its group, and every trial while the queue is closed, do not.
   **Still open:** a bad message that is alone in its queue closes it with one count, and after that it is the only trial there is. It is then tried every 30 s without end, because nothing else can open the queue. From one message alone the library cannot tell a bad order from a service that is away.
4. The fixed pause for PostgreSQL uses the same object.
5. State in `RabbitMqReceivers.Health()`, which `AddMessagingChecks` of `Princz.Messaging.RabbitMq` reads (Degraded), one gauge, one log line at each change.
6. The hold that T6 calculates for the consumer timeout must contain the pauses: (Prefetch / GroupSize) x 30 s. With the defaults that is minutes; with a large prefetch and groups of one it can pass 30 minutes.

**Tests.** A bad message among 15 good ones, in `IHandle<T>`, `IHandleInTransaction<T>` and group handlers; a dependency away for minutes; **one message that always gets a 500 among healthy ones, and alone in the queue**; a dependency that answers too late; PostgreSQL stopped while `DeadLetterOn<Exception>` is set; a rule that throws (counts as no match, logged).
**Pass rule.** The bad message runs once, gives one dead letter and one fault, and 15 of 15 others commit. Dependency away 3 minutes with 500 waiting: 0 dead letters, at most one counted attempt for each worker, all handled once afterwards. One message that always gets a 500 among 500 healthy ones: it is a dead letter after limit + 1 counted attempts, and all 500 are handled. The same message alone in the queue: at most one trial every 30 s, the health check says Degraded, and it becomes a dead letter only after other messages succeeded between its failures (or as the open point of step 3 is decided). PostgreSQL stopped 30 s: 0 dead letters. 0 B more for a healthy message.
**Depends on** group handlers (`GroupProcessor.cs`) and T6 (`RabbitMqReceiver.cs`). **Risk:** a rule that is too wide, such as `PauseOn<Exception>`, slows a queue to one message for each pause. The health check must show it, and the log names the exception type. The rule about what counts is REASONED; its test comes first.

### T9. Handler settings in code and in `appsettings.json` — size M

**Why.** Concurrency, prefetch, group size and timeout can be set only in `[Handler]`, so operations cannot change them without a build (READ, `HandlerAttribute.cs`, `HandlerEndpoints.cs`). Retry and delivery limit exist only for the whole host (READ, `RabbitMqReceivers.Create`).

**What the user writes.**
```csharp
.ConfigureHandlers(h => h.Concurrency = 4)
.Configure<TakePaymentHandler>(h => { h.TimeoutSeconds = 120; h.DeliveryLimit = 10; h.RetryMaximum = TimeSpan.FromMinutes(5); })
.ReadSettings(builder.Configuration.GetSection("Messaging"))
```
```json
{ "Messaging": { "HandlerDefaults": { "Concurrency": 4 }, "Handlers": { "TakePaymentHandler": { "Concurrency": 32 } } } }
```

**Steps.**
1. New class `HandlerSettings` with nullable `Concurrency`, `Prefetch`, `GroupSize`, `TimeoutSeconds`, `DeliveryLimit`, `RetryMinimum`, `RetryMaximum`. Not the attribute itself: binding onto it writes its defaults back as if the user had set them (MEASURED).
2. Later wins: library, the options of `UseRabbitMq` (`DeliveryLimit`, `RetryMinimum`, `RetryMaximum`, `HandlerTimeout`, which exist and stay), `ConfigureHandlers`, `HandlerDefaults`, `[Handler]`, `Configure<T>`, `Handlers:<class>`. `HandlerAttribute.Concurrency` cannot say today whether it was set, because its default is 8; it gets an own-value field like the others. The full name is needed when two classes share a name.
3. Validate the merged result. Today `MessagingBuilder.AddHandler` checks the attribute at the call, when later calls are not known, so the check moves to `Register()`. It includes the rules for keys: a handler with a key may not get `TimeoutSeconds = -1` from a file. Read the section by hand (`GetChildren`), not with the binder: that gives the error for an unknown setting, and no warning in T19. Errors name the key: an unknown handler with the list of known ones, an unknown setting, a value out of range.
4. Queue, consumer id and isolation level stay in the attribute: a different value for one environment loses or doubles messages.
5. The start log of an endpoint shows each value and where it came from, with attempts, retry delays and the dead-letter queue.

**Tests.** The order of the sources, each error, two handlers with one class name, a handler with a retry of its own on a real broker.
**Pass rule.** Every error text names the handler, the key and the allowed values; a host without the new calls gives the same endpoints as before; a changed retry delay on an existing queue gives the text of T6.
**Depends on** T6 (the limit can change) and group handlers (`HandlerEndpoints.cs`). **Risk:** two places for one setting. The start log is the answer.

### T10. Message types once, and headers in the handler — size M

**Why.** The queue name is written at every `Send` and again in `SendsTo` (READ, `MessageContext.cs`, `RabbitMqMessagingBuilderExtensions.cs`). A class of another package cannot get `[Message]`, so it cannot be used. The error for an unknown type names a call that does not fit here (`NpgsqlOutboxWriter.cs:573`, `OutboxSaveChangesInterceptor.Stage.cs:48`). A handler sees only `MessageId`: no correlation id, no header, no attempt.

**What the user writes.**
```csharp
.AddMessage<OrderPlaced>("orders.placed.v1").SendsTo<TakePayment>("payment.take-payment").ForwardHeaders("tenant")
…
public ValueTask HandleAsync(OrderPlaced message, MessageContext context, CancellationToken ct)
{
    string? tenant = context.Header("tenant");
    context.Send(new TakePayment(message.OrderId, 12.5m));
    return ValueTask.CompletedTask;
}
```

**Steps.**
1. `AddMessage<T>(string name)` and `SendsTo<T>(string queue)`, which also calls `OutboxQueues.Add`. One `OutboxPublishOptions` object for each type, made at the start, so that a send costs nothing more. `MessageContext` and `TransactionContext` get `Send<T>(T message, OutboxPublishOptions? options = null)`; the form with a queue name stays. A type without a queue throws at the call and names `SendsTo<T>`. `HandlerTest` has no host and so no map: it records such a send without a queue.
2. `MessageContext`, `TransactionContext` and `FilterContext`: `CorrelationId`, `Attempt`, `Header(name)`. The text is decoded at the call.
3. `Delivery` keeps the header dictionary that the client made anyway, and lets it go with the message.
4. `ForwardHeaders(names)` copies the named headers to recorded events.
5. Both error texts name `AddMessage<T>()` when messaging is registered.

**Tests.** Same bytes and rows as with the long form; two queues for one type refused; headers of a message never seen by the next one in a reused `Delivery`.
**Pass rule.** 0 B more when no header is read (allocation gates); 10,000 mixed messages without a foreign header.
**Depends on** the two allocation branches (same files). **Risk:** a header is text from outside. Say in the guide that a tenant header is no proof of identity.

### T11. A test harness with the real group processor — size M (changes plan item B4)

**Why.** `HandlerTest` refuses a handler with a transaction (READ, `Testing/HandlerTest.cs`), and it covers no EF Core, no filter, no retry and no two handlers in a row. MassTransit has a harness for all consumers.

**What the user writes.**
```csharp
await using var test = await MessagingTest.StartAsync(services => services.AddMessaging(m => m
    .ForService("shop").UseNpgsql(postgres).CreateTables().UseTestBroker().UseEntityFramework<ShopDb>().AddHandlers(typeof(InvoiceOrder).Assembly)));
var result = await test.RunAsync(new OrderPlaced(id));
Assert.Single(result.Published<OrderInvoiced>());
Assert.Empty(result.Faulted);            // at once: nothing can still come
```

**Steps.**
1. `UseTestBroker()`: a transport in the process. `RunAsync` loops: take the waiting outbox rows, give each to the handlers of its name or queue, run the real `GroupProcessor`, apply the settlement, until nothing is left. Retries run without their delay.
2. `RunScheduledAsync()` treats scheduled messages as due. The result has `Published<T>()`, `Sent<T>()`, `Faulted`, `DeadLettered`.
3. Put the settlement tests into one suite that runs against the real broker and the test broker, so that they cannot drift apart.
4. PostgreSQL stays real. No database in memory.
5. Each harness makes an outbox schema of its own and drops it at the end. The tables of the user are shared, so tests use ids of their own. An EF model that maps the outbox tables fixes the schema; such a test needs its own database, and the guide shows one made from a template. Type names and `OutboxQueues` are static in the process, so two harnesses may not give one name to two types.

**Tests.** The shared suite; the five sample programs of `api.md`.
**Pass rule.** The shared suite gives the same result on both; "was not published" needs no waiting time; 200 tests in parallel on one PostgreSQL do not disturb each other.
**Depends on** T7. **Risk:** users take it for a broker test. The guide says what it does not prove.

### T12. Keep a MassTransit consumer as it is — size M (changes plan item B5)

**Why.** Today each consumer must be rewritten. A prototype with the same method shape ran without a change to the library: 10 messages, 10 rows, 10 events (MEASURED).

**What the user writes.** The old class, with another `using`:
```csharp
public sealed class InvoiceOrderConsumer(ShopDb db) : IConsumer<OrderPlaced>
{
    public async Task Consume(ConsumeContext<OrderPlaced> context)
    {
        db.Add(new Invoice { Id = context.Message.OrderId });
        await context.Publish(new OrderInvoiced(context.Message.OrderId));
        await db.SaveChangesAsync(context.CancellationToken);
    }
}
```

**Steps.**
1. Namespace `Princz.Messaging.Shims.MassTransit`: `IConsumer<T> : IHandleInTransaction<T>` with a default interface method, and the interface `ConsumeContext<T>` with `Message`, `MessageId`, `CorrelationId`, `Headers`, `CancellationToken`, `Publish`, `Send(Uri, T)`. No reference to MassTransit.
2. `docs/move-consumers-from-masstransit.md`: a table of what maps to what, what is missing (`RespondAsync` until T17, batch, jobs, routing slips, interface contracts), and how queue name and consumer id are kept. It begins with the order of the move: we write MassTransit's envelope but cannot read it (READ, `core.md` section 1), so a consumer can move only after its producers send our format. Reading the envelope is part of plan item B5 and stays there.
3. Say what it costs: one transaction for each message. Move the busy ones to `IHandle<T>`.

**Tests.** With filters, faults, a retry and EF Core; the sample of the page compiles in CI.
**Pass rule.** 1,000 messages with 10% repeats give exactly 1,000 rows and 1,000 events.
**Depends on** T7 and T10: headers, and `AddMessage<T>(name)`, because a contract shared with a service that stays on MassTransit cannot carry our attribute. **Risk:** users expect the whole of MassTransit. The page starts with what is not there.

### T13. Topology: verify, deploy, export, replace a queue — size M + M

**Why.** Each host creates its exchanges and queues, so it needs the right to configure (READ, `RabbitMqQueue.DeclareAsync`). Many companies do not give that right to an application. Changing an argument of a queue means a new queue, moved by hand. MassTransit has `DeployTopologyOnly`, Wolverine `ExternallyOwned` and `resources setup`.

**What the user writes.**
```csharp
o.Topology = RabbitMqTopologyMode.Verify;      // Create is the default
if (args is ["deploy-topology"]) { await app.Services.DeployRabbitMqTopologyAsync(); return; }
if (args is ["export-topology"]) { await app.Services.WriteRabbitMqDefinitionsAsync(Console.OpenStandardOutput()); return; }

[Handler(Queue = "shop.take-payment.v2", ReplacesQueue = "shop.take-payment")]
public sealed class TakePayment : IHandle<OrderPlaced> { … }
```

**Steps.**
1. First pull request: one list of exchanges, queues and bindings, made from the endpoints. Create, verify (passive declare), deploy and export all read it. Export also writes the policy for the queue leaders (plan item RMQ-3).
2. A missing object under `Verify` stops the start, and the text names it. `Verify` without the right to configure was measured on 4.3.9 and 4.4.2; find the oldest 4.3 that allows it and refuse an older one by name. Document the rights of each role (`rabbitmq.md`, section 2).
3. Second pull request, `ReplacesQueue`: declare and bind the new queue, unbind the old one, receive from both with the same consumer id, and log one line when the old one is empty and unused for an hour. The library deletes nothing: a quorum queue refuses delete-if-empty (MEASURED).

**Tests.** A user without the right to configure; an import of the exported file on a fresh broker; old and new hosts together during a replacement.
**Pass rule.** A `Verify` host runs without the right to configure. The imported broker passes `Verify`. 10,000 messages during a replacement with two old and two new hosts: each handled exactly once, in 5 of 5 runs.
**Depends on** T6 and T9. **Risk:** an import does not report a queue that exists with other arguments (MEASURED). Only the deploy job does.

### T14. After the last attempt: try again later, look at dead letters, replay them — size M + M

**Why.** After about a minute of retries a message is dead. Moving it back needs a shovel by hand. MassTransit has delayed redelivery, Wolverine scheduled retries and a dead-letter API.

**What the user writes.**
```csharp
.Configure<TakePaymentHandler>(h => h.RedeliverAfter = [TimeSpan.FromMinutes(5), TimeSpan.FromHours(1)])
…
IHandlerDeadLetters dead = …;
long waiting = await dead.CountAsync("shop.take-payment-handler");
await foreach (var letter in dead.PeekAsync("shop.take-payment-handler", 50)) { … }
int sent = await dead.ReplayAsync("shop.take-payment-handler", 100, letter => letter.Type == "orders.placed.v1");
```

**Steps.**
1. Redelivery is a row in `scheduled_messages` for the handler's own queue, with the same message id and a header for the round. One statement at the last attempt, then the acknowledgement. The id of the row comes from message, queue and round, and the insert ignores a row that is there, so a crash between commit and acknowledgement normally adds no second one. If the row has already moved, a second copy meets the inbox marker of the first (REASONED).
2. The round becomes part of `FaultId` only when it is above 0: the ids of today must not change.
3. The host registers the queues of its own handlers with `OutboxQueues.Add`, or the insert is refused; every process that dispatches this outbox needs them too. No redelivery for a message that `DeadLetterOn` ends, and no `Faulted<T>` before the last round.
   This runs on RabbitMQ 4.3, needs no plugin, and serves Kafka in T18. The broker's own delayed message of 4.4 is not used: it would need a second way for 4.3 and for Kafka.
4. `IHandlerDeadLetters`: count, peek and replay through the broker with manual acknowledgements. Replay publishes with a confirm, keeps `x-death`, then acknowledges.

**Tests.** Kill the process before the commit, after it, and after the acknowledgement; a message that kills its process (no redelivery); a replay that is stopped half way.
**Pass rule.** 20 rounds for each kill point: no message lost, one effect each; no statement and 0 B more for a healthy message; 1,000 dead letters replayed with one stop in between: 1,000 effects.
**Depends on** T7 (the schedule service always runs), T8 (`GroupProcessor.cs`), T9. **Risk:** during an outage of PostgreSQL the row cannot be stored. Then the message goes back uncounted, as a fault does today.

### T15. Recurring messages — size M (plan milestone C, ticket 11)

**Why.** Both others have them: MassTransit with Quartz or Hangfire, Wolverine built in. Here the table, the lock and the service that moves due messages exist already.

**What the user writes.**
```csharp
.AddRecurring("close-day", version: 1, every: TimeSpan.FromHours(1), due => new CloseDay(due))
```

**Steps.**
1. Table `recurring_messages` (name, version, interval, next time, paused), in both scripts and a migration. SQL in `core.md`, section 5.
2. At the start a host writes its schedule, but only with a higher version, so old and new hosts do not overwrite each other. `version` has no default: who changes the interval must raise it. The same version with another interval is a warning that names both, because otherwise the change would do nothing in silence.
3. `OutboxScheduleMover.cs`: in its transaction and under its lock, read the due rows, insert one outbox row for each and set the next time. The message id comes from name and due time and keeps the time bits.
4. Missed times give one message for the newest, then the next future one. Pause and remove by name. A name that no host knows is counted and logged.
5. Intervals only. Cron with time zones later, when somebody asks.

**Tests.** Two hosts; a crash before the commit; a database restored from a backup; a version change during a deployment; a clock that jumps.
**Pass rule.** 1,000 occurrences with two hosts and 20 kills: each due time handled exactly once. No further statement while the service is idle.
**Depends on** T7 and the branch that changes `OutboxScheduleMover.cs`. **Risk:** a schedule removed from the code stays in the table. The log line is what tells the user.

### T16. Sagas — size L (plan milestone D, ticket 12)

**Why.** The largest missing function. Here it can also be cheapest: 2 round trips and 1 commit for 16 messages, against 48 to 64 round trips and 16 commits in MassTransit 8 without its outbox, and 288 round trips with it (REASONED, counted from its source, `core.md` section 2).

**What the user writes.**
```csharp
public sealed class OrderSaga : IStartedBy<OrderPlaced, OrderState>, IContinuedBy<PaymentTaken, OrderState>, IContinuedBy<PaymentLate, OrderState>
{
    public static Guid KeyOf(OrderPlaced m) => m.OrderId;
    public static Guid KeyOf(PaymentTaken m) => m.OrderId;
    public static Guid KeyOf(PaymentLate m) => m.OrderId;
    public static void Handle(OrderPlaced m, OrderState s, SagaContext c)
    {
        c.Send(new TakePayment(m.OrderId, m.Total), "payment.take-payment");
        s.PaymentTimeout = c.Schedule(new PaymentLate(m.OrderId), c.Now.AddMinutes(30));
    }
    public static void Handle(PaymentTaken m, OrderState s, SagaContext c) { c.CancelScheduled(s.PaymentTimeout); c.Complete(); }
    public static void Handle(PaymentLate m, OrderState s, SagaContext c)
    {
        if (c.MessageId != s.PaymentTimeout) return;      // an older timeout that was already on its way
        c.Send(new CancelOrder(m.OrderId), "orders.cancel-order");
        c.Complete();
    }
}
```

**Steps.** Full design, SQL and failure table: `core.md`, section 3.
1. Contracts, discovery and one queue for each saga. Static handlers without I/O, because row locks are held while they run.
2. One table for each saga type (id, version, state as JSON, completion time), for the user's migrations and for `CreateTables()`.
3. First round trip: markers, sorted, then existing sagas, sorted, `FOR NO KEY UPDATE`. Second: new and changed sagas, events, schedules, commit. Two hosts that start one saga: 23505, roll back, run again.
4. A message without its saga loses its marker and counts as failed, so the broker brings it again. Completed sagas stay as long as inbox markers, then the cleanup removes them.
5. Guide with the MassTransit state machine beside it.

**Tests.** Each row of the failure table; four hosts on ten hot sagas; kills before and after the commit; an event that arrives before its starter.
**Pass rule.** 100,000 messages over 1,000 sagas with kills: the final state equals a run on one thread without faults; no deadlock in the PostgreSQL log; 2 round trips for a warm group, counted.
**Depends on** T7, T14 (same file) and owner decision 3. **Risk:** the lock order is argued and not proven. The test with four hosts comes first.

### T17. Request and response, for reads — size M (plan milestone E, ticket 13)

**Why.** Many MassTransit users have `IRequestClient<T>`. Here there is nothing, and the README says so.

**What the user writes.**
```csharp
public sealed class GetPriceHandler(NpgsqlDataSource db) : IAnswer<GetPrice, Price> { public async ValueTask<Price> AnswerAsync(GetPrice message, CancellationToken ct) => …; }

Price price = await requests.AskAsync<GetPrice, Price>(new(sku), "pricing.get-price", TimeSpan.FromSeconds(2), ct);
```

**Steps.** Design and failure table: `core.md`, section 4.
1. The asking host has one channel and one exclusive reply queue. Not direct reply-to: RabbitMQ [advises against it](https://www.rabbitmq.com/docs/direct-reply-to) for many replies to one client.
2. A bounded map of open requests, 1,024 by default, and one timer for all timeouts. Publish with `mandatory`, so a missing queue answers at once.
3. The answering side runs without marker and transaction, replies, then acknowledges. An exception is an answer, not a retry.
4. Four exceptions: no time left, nobody there, the handler failed, too many open requests.
5. The guide says when not to use it: a command that changes something belongs in the outbox.

**Tests.** The responder dies before the reply; a late reply; a lost connection with 100 open requests; a full map.
**Pass rule.** 10,000 requests with 10 kills: each ends with its own answer or an exception before its timeout plus 200 ms, never with the answer of another; no statement to PostgreSQL from the library; the map is empty at the end.
**Depends on** T13 (same package) and owner decision 4. **Risk:** users build chains of calls out of it. The limit of open requests stops the worst case.

### T18. Receive from Kafka, then from NATS — size L + L (plan items KFK-1 to KFK-3, NAT-1)

**Why.** Both others receive from Kafka, and Wolverine from NATS too. Our lead can hold here as well: a received record costs 594 B with Dekaf and 1,216 B with Confluent.Kafka (MEASURED, 512 B, five headers), and group, inbox and outbox are there already. By default a failed message is dropped in the MassTransit rider; an error topic can be turned on since 9.2 ([documentation](https://masstransit.massient.com/configuration/transports/kafka)).

**What the user writes.** The handlers do not change.
```csharp
.UseKafka("kafka:9092", kafka => { kafka.Topics.Partitions = 12; kafka.Topics.ReplicationFactor = 3; kafka.Provisioning = Provisioning.CreateMissing; })
```

**Steps.** Names, offsets, revoke and limits: `kafka-nats.md`, sections 3 to 7.
1. *Topics and streams.* `SendsToQueues` in the Kafka and NATS publishers (`IOutboxPublisher.cs:27`), and `Provisioning`: create what is missing, verify, or off. 12 partitions by default, dead-letter topics never expire, and the partitions of an existing topic are never raised.
2. *Kafka receiver* behind one internal interface. One reader, one queue for each partition, `Concurrency` workers that run the existing `GroupProcessor`. PostgreSQL commits first, then the finished part of the partition.
3. A failed message moves on with the statement of T14, **with its own id and without a marker**, and comes back on the handler's own topic. This replaces `kafka-nats.md` section 5 and KFK-1 of the plan, which store a marker and give the repeat a new id: `context.MessageId` is documented as the same at every delivery, and handlers pass it to other systems as the key against repeats. The price: after a crash before the offset is stored the handler can run once more; after the last attempt it goes to the dead-letter topic. An unreadable one goes there as its raw bytes.
4. Revoked partition: take no new group, wait for the running one, commit. Lost partition: commit nothing. The marker stops a second effect.
5. Ordering by key is built in `Princz.Messaging.RabbitMq` (`KeysInWork.cs`). Move it to `Princz.Messaging`, or refuse a handler with a key at the start. It must never be ignored in silence.
6. *NATS receiver* after that: durable pull consumer, no delivery limit at the server, nak with a delay, progress for long work, dead letter through the outbox and then terminate.

**Tests.** The shared settlement suite of T11; rebalance under load; PostgreSQL away for 60 s; broker restart; kill at each step.
**Pass rule.** 100,000 messages with 10 rebalances and 10 kills: nothing lost, one effect each; PostgreSQL away for 60 s: 0 dead letters, no rebalance; at most 1,000 B for a received record in groups of 16, without the decoded message.
**Depends on** T2, T8, T11 (the shared suite), T14 and owner decision 6. **Risk:** the newest client is young. The interface keeps the change small.

### T19. Native AOT for RabbitMQ with PostgreSQL, and one page about memory — size M (changes GC-4)

**Why.** Today a native build compiles with 18 warnings and fails at the start, because the constructor of a handler was removed (MEASURED). About ten lines made two handlers run; the process took 32 to 33 MiB against 76 with the JIT (MEASURED, a lead). Wolverine marks [most packages](https://wolverinefx.net/guide/aot.html) as compatible but lists no lane with RabbitMQ.

**What the user writes.**
```csharp
.UseJson(AppJson.Default).AddHandler<ShipOrder>()
```

**Steps.**
1. `AddHandler<THandler>` tells the trimmer to keep interfaces and constructors; the route types stay through `DynamicDependency` (`allocation.md`, section 2, shape A). No generator.
2. `UseJson(JsonSerializerContext)`. A message type that it does not know fails at the start and is named.
3. `AddHandlers(Assembly)` is marked as unsafe for trimming. A message type that is a struct is refused without dynamic code.
4. CI builds and runs a small native worker with two handlers, and fails on any new warning of our packages.
5. `docs/guide.md`: the memory table of GC-4, which is only in the performance guide today: GC mode for the number of CPUs, heap limit, prefetch, pool, body limits. Its sentence "native AOT is not supported" goes.

**Tests.** The native worker: publish, handle, schedule, fault, filter, `IHandleInTransaction<T>`.
**Pass rule.** 0 warnings from our packages for this set; the worker handles 1,000 messages exactly once; the allocation gates of the JIT build stay.
**Depends on** T10 (`AddMessage<T>`). **Risk:** the promise covers RabbitMQ with plain PostgreSQL only. EF Core, MessagePack and the other transports are named as not covered.

### T20. The inbox in weekly slices, opt-in — size L

**Why.** We keep markers for 32 days, because a dead letter can be replayed for 30. At high rates the inbox is the largest table: the guide counts 1.1 TB for one consumer at 3,000 messages/s. Deleting markers row by row writes more WAL than inserting them. With slices a marker costs about 176 B of WAL over its life in place of 480, and 101 B of disk in place of 123 (MEASURED, 3 million markers, PostgreSQL 17.11).

**What the user writes.** `OutboxSchema.InboxSlicesSql()` in a migration, and nothing in code. The cleanup sees the slices by itself.

**Steps.** SQL and upgrade: `database.md`, section 3.
1. The table is partitioned by `message_id` for weeks, ten years made once, and one slice at each end for random and foreign ids. So no host ever needs to create one.
2. The cleanup empties a slice whose week is older than the retention: look for a younger marker, lock with a limit of 2 s, look again, `TRUNCATE`. A slice with a younger marker is left, and after twice the retention its old rows go one by one.
3. An existing table becomes the lowest slice without being rewritten (MEASURED with 300,000 markers). A database with random message ids keeps the old table.
4. The start check of T7 accepts both shapes.

**Tests.** The search for stored markers (`message_id = ANY($1)`), prepared and used more than five times, locks only the slices of its ids and not all 522; the swap under running hosts with prepared statements; grants; PostgreSQL 17, 18, 19; a handler that runs while its slice is emptied.
**Pass rule, written before any run.** WAL for a marker at most 50% of today, disk at most 90%, at most 1 MB of WAL to empty a slice of 1 million markers, buffers of an insert at most 1.3 times today, and p99 of a handled message at most 5% worse in five interleaved pairs on a quiet host. One part missed: not adopted.
**Depends on** T7 and T16 (schema files), and a quiet host for the last part. **Risk:** more relations for each database. Nothing changes for a user who does not ask for it.

### Later, or already in the plan

| What | Where it stands |
|---|---|
| Allocation with a trace listener and a scoped handler; the 144 B for parsing the trace text | Plan: MEA-3, MSG-6, OUT-4 |
| Metadata version 4: record key for Kafka, expiry, priority | One version for all three, after T18 needs the key. Two versions would mean two double deployments |
| A pool of its own for the dispatcher, without the session reset | Needs a quiet host and a rule first |
| Analyzers: `SaveChanges` inside `IHandle<T>`; an event without a name | After the first release, when the API rests |
| `OutboxWriterMode.Copy` marked `[Obsolete]` | One line in the next release; remove it in the one after |
| SQL Server | Owner decision 5. The design is in `database.md`, section 5 |

## 5. What the audit claims, and what is true

Words of the verdicts: **holds**, **fixed** (true once, done before this page), **wrong**, **open** (could not be checked).

| Claim of the audit | Verdict | Evidence, and where it goes |
|---|---|---|
| EF Core 11 breaks the pooled context (EF issue 39327) | holds | MEASURED. The fix of EF is announced for 11.0.2, which is not on nuget.org yet. T1 |
| Both others already build for net11.0 | holds | READ, package files. T1 |
| No sagas, request client, recurring messages, second bus | holds | T15 to T17. A second bus is rejected |
| Failures always use all attempts; no pause for a dependency | holds | READ. T8 |
| The tables must be created by hand | holds | T7 |
| No `IConsumer<T>` for migration | holds | T12 |
| A harness beyond one handler is needed | holds | T11. The gain of 1.6 s to 60 ms is MassTransit's own figure |
| The comparison runs with Workstation GC | holds | READ, MEASURED. T3 |
| 937 B in groups of 16 and 2,114 B alone | holds | These gates leave out the decoded message and the event. Never divide them by the figures of section 1 |
| Partitioning of the outbox was never measured; the Split layout missed its goal | holds, partly | Split writes 32 to 36% less WAL for bodies of 1 to 4 KiB. Both stay, see section 7 |
| Kafka and NATS are only published to; the finished prefix, the atomic retry and the progress signal are needed | holds | T18 |
| A NATS message at `MaxDeliver` is not a dead letter | holds | It stays in the stream. T2 |
| Dekaf has no Event Hubs, and its own default hash is the Java one | holds | The publisher sets the other hash already, with a test |
| RabbitMQ 4.3: `nack` does not count, `reject` does | holds | The library depends on it, with tests |
| Npgsql: a commit after a swallowed error loses rows without an error (6775) | holds | MEASURED in the repository. The checked commit stays |
| zstd keeps up to 1 MiB for each thread | holds | See the next claim |
| RabbitMQ 4.4 has delayed messages without a plugin, and deferral tokens | holds | The tokens are for AMQP 1.0 only. Not used, see section 6 |
| `OUT-2`, several destinations for one row, is done; the faults of `Faulted<T>` are repaired | holds | In main since #128 |
| The recovery cases are missing | holds for main | The recovery tests add all but one, the mixed dispatchers: T5 |
| Fixed `Task.Delay` in tests | holds, partly | Most wait for the absence of something. T11 helps new tests |
| Wolverine 7 allocates 24 B for a call of a handler | holds | In its own process, without broker and database. Not our race |
| A study of outbox bugs (CAP fails 45 of 50) | holds | Its faults need broker frames that do not arrive. T5 covers ours |
| `RabbitMqConfirmedChannel` stays unusable after an error; `MessageTypeHelper.Add` overwrites; `OutboxPublishResult` is a success by default | fixed | READ: `RabbitMqConfirmedChannel.cs:102`, a conflict throws, 0 means failed |
| `DeleteState` leaves rows; an unused closure in zstd; a typo in `OUTBOX_TEST_LAYOUT` passes | fixed | READ |
| Retired projects, log files and generated graphs are in the repository | fixed | Gone. 165 CSV files with raw results stay on purpose |
| Prefetch can hold unbounded memory; recorded SQL grows without a bound | fixed | GC-1 and GC-2 |
| Statements are not prepared by default | fixed | 50 statements after 2 uses, for sources that we create |
| `InOrderOf<T>` in one process | replaced | `IHandleByKey` works over several hosts and is being built |
| 9.19 and 19.79 times fewer bytes than MassTransit | wrong | Unlike things were divided. Like for like with EF Core: 20 times for MassTransit 8, 2.3 and 4.8 times for Wolverine 7 |
| A limit of 64 KiB for the zstd buffer saves memory | wrong | Each larger body would then make a new large array (REASONED) |
| The publisher for MassTransit does not see an outage | wrong | Two tests prove that it does |
| `outbox.sql` is an unchecked copy | wrong | A test compares it with the migrations |
| An async helper allocates as in Wolverine 6178 | wrong | No such helper was found, and the allocation gates would show it |
| Native AOT needs only a job in CI | wrong | The start fails today (MEASURED). T19 |
| Runtime async of .NET 11 makes it lighter | wrong | 410 to 535 B more for each message in 7 of 7 pairs (RECORDED) |
| Our API needs more ceremony than MassTransit's | wrong in lines | 82 against 82 (MEASURED by count). Right for what cannot be said yet: T8 to T10 |
| MassTransit's outbox needs about 4.5 round trips | wrong | 18 for one saga message, counted from its source (REASONED) |
| MassTransit's Kafka rider cannot use its outbox | wrong since 9.1 | READ, its documentation |
| NATS needs a stream for its advisories; a second acknowledgement | wrong | With no delivery limit at the server nothing is given up. T18 |
| The dispatcher claims with a materialized CTE | wrong for the default tables | READ, `OutboxStorageLayout.cs`: a plain `SELECT … FOR NO KEY UPDATE SKIP LOCKED` over a partial index. Only the Split layout has the CTE |
| A `doctor` command line tool is needed | wrong | The start checks the same things and stops. T7 adds the missing checks |
| `basic.nack` leads to endless loops | wrong here | Failures use `reject`, and the library ends the message itself |
| Claim check for large bodies is missing | holds | Not built, see section 6 |
| Wolverine needs about 2.5 round trips; fillfactor 70 for sagas; 2,500 to 2,770 B with scope and traces; 284 B for filters; MassTransit has no AOT; the Copy writer is slower | open | No source that we could repeat. T16 decides the fillfactor by a probe |
| The order of the milestones M3 to M7 | opinion | Replaced by section 3 |

## 6. Ideas that were looked at and rejected

| Idea | Why not |
|---|---|
| Runtime async or net11.0 for all packages | More bytes, not fewer (RECORDED). Only the EF packages need net11.0 |
| One net10.0 build that serves EF Core 11 too | Method signatures changed. It fails at run time and not at build time |
| Wait for EF Core 11.0.2 | It repairs one of the two faults only, and users have 11.0.1 |
| A source generator for handlers | After the start there is no reflection to remove. The only thing left is the DI scope: 21 B in groups, 336 B alone |
| Pool DI scopes, or an AMQP receiver of our own | Closed: no reset of state; no proven gain on a quiet host (RMQ-4) |
| A limit for the zstd buffer, fixed heap count, `GC.Collect` | The first makes it worse, the others belong to the host |
| Race with Wolverine's call in one process | No broker, no database: another product |
| Rewrite all `Task.Delay` in tests; a task for the label of lz4; rewrite the git history | Work without a user who notices |
| Delete Split, partitioning or Copy now | Published databases use them, and there is no conversion |
| A BRIN index on today's inbox, lower autovacuum limits, a job that detaches partitions | Slices solve it at the root. `DETACH CONCURRENTLY` is refused with a default partition (MEASURED) |
| `uuidv7()`, `MERGE`, `RETURNING OLD`, `ON CONFLICT DO SELECT`, tuning asynchronous I/O | No statement of ours gets shorter |
| `SqlBulkCopy`, memory-optimised tables, Service Broker for SQL Server | Not needed for the first version, if there is one |
| `No Reset On Close` for handlers | State of one user would reach another (closed) |
| Implement MassTransit's own `IConsumer<T>`; remove the suffix "Consumer" from names | The first needs its package, the second changes queue names in silence |
| Handlers by convention, return values as events, lambda handlers, class names as wire names | They hide what is sent, or break when a class is renamed |
| Queue name or consumer id from `appsettings.json`; settings that change while running | Lost or doubled messages |
| A database or a transport in memory for production | Two behaviours for one promise. T11 is for tests |
| Claim check | Bodies up to some MiB work, with zstd. Wait for a user |
| Several buses in one host, tenant databases, routing slips, job consumers, a mediator, a state machine language, upcasters | Few users, much surface |
| A rate limit over several hosts; a breaker by failure rate | `PauseOn` covers the usual case. A filter with `System.Threading.RateLimiting` covers the rest |
| The broker's delayed message of RabbitMQ 4.4 | Cannot be canceled, does not commit with the business data, needs 4.4, and Kafka would need another way |
| AMQP 1.0 receiver, deferral tokens, streams, priorities by queue, a length limit that refuses | Another receiver for two functions; no dead letters; starvation; refused events |
| Retry delays by policy only | Without the policy there is no delay at all (MEASURED). Owner decision 2 |
| Direct reply-to | No buffer: the broker drops replies. T17 |
| The management API from an application; delete an old queue automatically | Another right and another port; a quorum queue cannot be deleted "if empty" |
| Linger, compression, transactions, share groups or raised partitions for Kafka; offsets in PostgreSQL; one retry topic for each interval | Closed, or they break order or the promise. T18 needs one topic |
| JetStream atomic batch; a second acknowledgement | One doubled id refuses the batch; the marker already covers a lost acknowledgement |
| Confluent.Kafka 2.x for the first receiver | Twice the bytes, and it would be written again for 4.x |
| Durable replies in the first version of T17 | Reads do not need them. They can be added without a change for users |

## 7. Decisions for the owner

In the order in which they are needed.

**1. Which applications on .NET 11 do we support?**
*Operation:* a service saves a row and an event with EF Core, or a handler uses a pooled context. *Assumptions:* tests on EF Core 10.0.8 and 11.0.1 with PostgreSQL 17, no time measured. Today's packages accept EF Core 11 and then fail.
- *Leave it.* For: no work. Against: an application that moves to EF Core 11 gets the wrong exception from a failed save, and handlers that stop.
- *Only an upper limit of 11.0 in the packages.* For: one line, and the user is warned at the restore. Against: it is a warning and not an error for an application that names EF Core 11 itself, and nobody on .NET 11 can use us with EF Core.
- *Both targets, net10.0 and net11.0, for three packages.* For: it works, as with both others. Against: two builds and two test runs for each change, 4 tests still to explain, and an application that targets net11.0 can no longer stay on EF Core 10.

Recommendation: both targets (T1). If a release comes before it is ready, put the upper limit into that release.

**2. What may still change on a RabbitMQ queue after it was created?**
*Operation:* a host creates the queue of a handler, and an operator later wants more attempts or longer delays. *Assumptions:* measured on RabbitMQ 4.3.9 and 4.4.2, one node each. An argument stays for the life of the queue. A policy can lower the limit and shorten a delay that an argument sets, never raise it. This can be chosen freely only until the first release.
- *As today: limit and delays are arguments.* For: nothing to do. Against: every change needs a new queue, and T13 to move the messages.
- *The broker's limit is always 100 and the library counts; delays stay arguments.* For: the limit changes with a restart, and a queue still has its delay without an operator. Against: a longer delay still needs a new queue, and a process that dies with a replayed message needs a rule of its own.
- *Everything in a broker policy.* For: all of it can change. Against: without the policy there is no delay at all, and five attempts are gone at once.

Recommendation: the limit of 100, with delays as arguments (T6), because a missing policy must not turn a short failure into dead letters.

**3. What may the code of a saga do?**
*Operation:* an order waits for its payment, and each message changes its state in PostgreSQL. *Assumptions:* groups of 16; round trips counted from the code, not measured; nothing is built.
- *Static methods without I/O.* For: 2 round trips for 16 messages, no lock is held while a service is called, and a test is one call. Against: reading something needs a command to another handler, and a MassTransit state machine is rewritten, not copied.
- *Asynchronous methods with services.* For: what MassTransit users know. Against: row locks are held during foreign calls, a repeat runs them again, and groups are of little use.
- *Both.* For: everybody is served. Against: two sets of rules to learn and to test.

A second point of the same decision: a message whose saga does not exist counts as a failed attempt (a late start heals itself, a wrong id becomes a dead letter), or is acknowledged (no noise, but a mistake disappears). Recommendation: static methods without I/O, and count a missing saga as failed, with an attribute to turn that off. The asynchronous form can be added later; the other way round is not possible.

**4. How does an answer come back?**
*Operation:* a web request asks another service for a price and waits. *Assumptions:* reads, or commands that may run twice; nothing measured.
- *Direct reply-to of RabbitMQ.* For: no queue to create. Against: replies are dropped when the client is slow, and RabbitMQ advises against it for many replies to one client.
- *One exclusive reply queue for each host.* For: a buffer, one declaration at the start. Against: open requests fail when the connection is lost.
- *Replies through the outbox.* For: a command runs once and its reply is kept. Against: a commit for each request, and the client may be gone when the reply arrives.
- *Nothing, as the README says today.* For: HTTP and gRPC exist. Against: MassTransit users must move these calls first.

Recommendation: the exclusive queue, for reads (T17). Stored replies can follow without changing the calls.

**5. Do we support SQL Server?**
*Operation:* the business transaction, inbox and outbox are in the user's database. *Assumptions:* tables, claim and a group in one round trip ran on SQL Server 2025 (MEASURED as a function, not a time). No user has asked that we know of.
- *Not now.* For: every task above serves today's users. Against: an application on SQL Server takes MassTransit or Wolverine, and this stays the one place where both are ahead.
- *Build it now.* For: the gap closes. Against: the largest item of this page, and later every change of the schema, every claim and every recovery test is done twice. The contracts expose `NpgsqlConnection`, so handlers would need a second form.
- *Prepare only: hide the Npgsql types now.* For: no break later. Against: a harder API today for something that may never come.

Recommendation: not now. Keep the design and decide again when a real application asks. `TransactionContext.Connection` stays an `NpgsqlConnection`.

**6. With which client do we receive from Kafka?**
*Operation:* a handler gets its events from a topic in place of a queue. *Assumptions:* one broker 4.4, 512 B, five headers; bytes measured, no time and no rebalance measured.
- *Dekaf.* For: 594 B a record, an asynchronous callback when a partition is taken away, all managed code. Against: young, a release nearly every week, brokers from 4.0 only, no Event Hubs.
- *Confluent.Kafka 2.16.* For: widely used, old brokers and Event Hubs. Against: 1,216 B a record, one blocking thread, and its 4.x line has another API, so the receiver is written twice.
- *Wait for Confluent.Kafka 4.x.* For: one client for publisher and receiver. Against: only a preview exists, without a date.

Recommendation: Dekaf behind one internal interface (T18), so that Confluent 4.x can follow. This changes item KFK-3 of the plan, which puts Confluent first.

**Taken as defaults, unless the owner objects:** creating tables is a call and not the default (T7); scheduled messages are moved without a further call (T7); a failed Kafka message moves on and does not block its partition, as the plan says (KFK-1), but with its own id and without a marker, which changes KFK-1 (T18); new topics get 12 partitions (T18); recurring messages have intervals and no cron (T15); the MassTransit shape is in the main package (T12); the native promise covers RabbitMQ with PostgreSQL only (T19); inbox slices are opt-in (T20); Split and partitioning stay, Copy is marked obsolete; two deployments stay the rule for a service on 0.2.0 that starts to send to queues.

## 8. What was not checked

- **Time.** No rate, no latency, on any host. "Ahead" above means bytes, round trips or functions.
- **The bytes of section 1** ran with Workstation GC and with our settings for the two others. The pooled Wolverine arm is one round. MassTransit 9 was not run: its source is closed and it needs a licence.
- **Round trips** of MassTransit and Wolverine are counted from their source, not from a trace.
- **EF Core 11:** the cause of the last 4 failing tests; version 0.2.0 itself on EF Core 11. The pages of the EF issue and its pull request could not be opened again for this page; the change was read in the source of both versions.
- **RabbitMQ:** its documentation pages refuse automated readers, so in this last review the statements that rest on them were not read again (direct reply-to in T17, delayed messages of 4.4). The default of 30 minutes was read in the source of the broker. Also open: a real wait of 30 minutes; the rule for replayed messages in T6 step 3; the exact right for the default exchange; the replacement of a queue from end to end.
- **Inbox slices:** running hosts during the swap, prepared statements, grants, PostgreSQL 18 and 19.
- **Pause (T8):** which failure counts is argued, not tried.
- **Redelivery (T14):** the statement ran nowhere. Its crash cases are argued.
- **Sagas:** the order of the locks is argued. No prototype exists.
- **Kafka and NATS:** Dekaf during a rebalance or with a lost partition; the bytes of the NATS client; other brokers such as Redpanda.
- **Native AOT:** handlers with a transaction, filters, faults, compression.
- **The MassTransit shape (T12):** with filters and faults.
- **SQL Server:** a statement that fails in the middle of a group; version 2022; Azure.
- For this page the code and the public sources behind T1 to T10 were read again. The probes were not run again; their output files were read.
