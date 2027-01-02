# Faults: what the audit claims, checked on main 7da34c95 (2027-01-02)

READ = seen in code or at the URL. MEASURED = run here (functional result, not a time). REASONED = concluded.

## 1. The EF Core 11 probe (MEASURED)

Setup: a copy of main. Library assemblies built for net10.0 against EF Core 10.0.8 and Npgsql 10.0.3, as the packages are. Test project
net11.0 with EF Core 11.0.1, provider 11.0.0, Npgsql 11.0.0, SDK 11.0.101, postgres:17.11-alpine. So: an application on .NET 11.
In the test project one line of `BringYourOwnDbContextTests.cs` needed a cast to compile.

| Run | Result |
|---|---|
| `EntityFrameworkHandlerTests`, library unchanged | 21 of 34 pass, 13 fail; the log shows "The instance of DbConnection is currently in use" |
| the same plus `HandlerWithAContextOfEfCore...`, after the one-line fix | 36 of 36 |
| the same 36 with the fix on EF Core 10.0.8 / net10.0 | 36 of 36 |
| 773 tests around EF, unit of work and schema, library unchanged | 30 fail |
| 323 tests, chosen around those failures, with the two EF packages and Inbox.Wolverine compiled for net11.0 against EF 11, one constructor argument added, and the fix | 4 fail |

Causes of the 30:

- the pooled handler (1 test, its events do not arrive within 30 s);
- `MissingMethodException` for `GetTableColumnMappings(IProperty)`, called in `OutboxSaveChangesInterceptor.IsBlockingRowRefused` (line 744);
- `MissingMethodException` for the constructor of `NpgsqlMigrationsSqlGenerator` (`OutboxSchemaOptions.cs:108`);
- WolverineFx 6.59.1 reads `Multiplexing`, which Npgsql 11 removed (known, in the release notes).

The 4 that stay: 2 compare generated SQL text and differ at the start (`OutboxSchemaScriptTests`), 2 expect `InvalidOperationException` and
get `DbUpdateException` on a lost connection (`ConnectionLostWhileTheBatchWaitsForALock...`). I did not look for their cause.

What a user of EF 11 sees with the interceptor attached: failed saves, also an ordinary concurrency conflict, throw

    Expected: Microsoft.EntityFrameworkCore.DbUpdateConcurrencyException
    Actual:   System.MissingMethodException

so `catch (DbUpdateConcurrencyException)` no longer catches. Version 0.2.0 has the same call
(`v0.2.0:Princz.Outbox.Persistence.EFCore/EFCore/OutboxSaveChangesInterceptor.cs:492`, READ; 0.2.0 itself was not run on EF 11). Our
dependency has no upper bound.

### The fix of the pooled context

`UseTransaction` adds one to EF's count of opens. EF 11.0.0 and 11.0.1 no longer clear that count for an external connection.

```csharp
internal override void End()
{
    TakeStoredEvents();
    var database = context.Database;
    database.UseTransaction(null);
    // UseTransaction counted one open. EF Core 11.0.0 and 11.0.1 keep the count when the connection is taken away (dotnet/efcore#39327),
    // and the next message on a pooled context then fails. The connection is not EF's, so this closes nothing.
    database.CloseConnection();
    database.SetDbConnection(null, contextOwnsConnection: true);
```

Limit (REASONED): a handler that calls `Database.OpenConnectionAsync()` and does not close leaves one more count, and on EF 11.0.0/11.0.1
the next message then still fails.

### The net11.0 target (a sketch; the probe set the versions in the project files)

```xml
<!-- Princz.Outbox.Persistence.EFCore, Princz.Messaging.EntityFrameworkCore, Princz.Outbox.Inbox.Wolverine -->
<TargetFrameworks>net10.0;net11.0</TargetFrameworks>
```

```xml
<!-- Directory.Packages.props: EF 11 needs net11.0, so the version follows the target. -->
<PackageVersion Include="Microsoft.EntityFrameworkCore" Version="[10.0.8,11.0.0)" Condition="'$(TargetFramework)' != 'net11.0'" />
<PackageVersion Include="Microsoft.EntityFrameworkCore" Version="[11.0.1,12.0.0)" Condition="'$(TargetFramework)' == 'net11.0'" />
```

```csharp
#if NET11_0_OR_GREATER
internal sealed class OutboxMigrationsSqlGenerator(MigrationsSqlGeneratorDependencies dependencies, INpgsqlSingletonOptions options,
    IQuerySqlGeneratorFactory queries) : NpgsqlMigrationsSqlGenerator(dependencies, options, queries)
#else
internal sealed class OutboxMigrationsSqlGenerator(MigrationsSqlGeneratorDependencies dependencies, INpgsqlSingletonOptions options)
    : NpgsqlMigrationsSqlGenerator(dependencies, options)
#endif
```

With an upper bound alone, an application that references EF 11 directly gets a warning at restore (NU1608), not an error (REASONED).

## 2. What an old dispatcher does (READ)

| Row written by the new version | 0.2.0 | main with metadata v2 |
|---|---|---|
| plain event | sends it | sends it |
| outside id or headers | sends it with the event id, without headers, marks it done | sends it |
| `OutboxPublishOptions.Queue` (v3) | sends it to the subscribers of the type, marks it done: the command is lost | leaves it waiting |

Sources: `docs/performance/release-notes.md:46-50`, `docs/guide.md:151-153`, `OutboxMetadata.cs`.

One guard would work with 0.2.0: it releases a row of an unknown `type_id` without a charge (`PublishState.UnknownType`), and `type_id` has
no foreign key in `outbox.sql`. A queue row stored under the complement (`~type_id`) would wait for a new dispatcher. Costs: two forms of a
type in the table, SQL of users and of the monitoring page that reads `type_id`, and waiting rows at the head of the old dispatcher's batch.
It can be chosen freely only until the first release with `Queue`. Not tried.

## 3. Deletions: who uses it, who would notice (READ)

| Item | Uses today | Who notices | Advice |
|---|---|---|---|
| CommandPool, DispatchComparison, StreamingComparison projects | none; gone since `03021df` | nobody | done |
| `DeleteState` | none in the library; experiment E12 only | nobody | done |
| PerBatchScope | no hit in the C#, project, script, workflow and SQL files | nobody | done |
| graphify-out, `*.log` | no tracked file; old history keeps graphify-out | nobody | done; do not rewrite history |
| 165 tracked CSV files | raw results beside the performance documents | a reader who checks a number | keep |
| `outbox.sql`, `outbox-split.sql` | packed, embedded, used by the samples; compared with the migrations by `OutboxSchemaScriptTests` | every user without EF | keep: not an unchecked copy |
| Split layout | `OutboxSplitDbContext`, 668 lines of migrations, `outbox-split.sql` (342 lines), a run of the test matrix, `samples/Billing.Service`; published in 0.2.0 | every database created with it: there is no conversion. The 32-36 % less WAL for 1-4 KiB with MarkProcessed (E12) goes too | owner; keep until a conversion script exists |
| Partitioning | `OutboxPartitioning.cs` 772 lines, tests 1,669, `Billing.Service`; documented as experimental and unmeasured | a partitioned database: producers run out of partitions when nobody creates them | owner; keep as experimental, decide after E12's -P arms |
| `OutboxWriterMode.Copy` | a branch and `WriteCopyAsync` in `NpgsqlOutboxUnitOfWork.cs`, `CopyTarget` in both layouts, a sample switch, benchmarks | whoever chose `Copy`: a compile error, fixed by choosing `Array` | owner; `[Obsolete]` in the next release, delete in the one after |

## 4. Recovery cases of section 7

| Case | State |
|---|---|
| kill at the last attempt and at the spare delivery | tests in [pull request 130](https://github.com/tamasprincz97-dot/Outbox/pull/130), not in the main that was read |
| connection lost at the last attempt and at the spare delivery | same pull request |
| 60 s without a database | main (`DatabaseAway_EverythingIsDoneAfterwards(60)`); with stopping hosts in the pull request |
| partitioned outbox with Send, schedule, Faulted | same pull request |
| a hanging named queue beside a healthy one | same pull request (3-node cluster) |
| old and new dispatcher together | open: task F3 |
| the plain dispatcher killed between confirm and save | no such test found: task F4 |
