# Package split: plan and decision record

**Status:** implemented on `perf/remaining-lanes`, on top of `f7613c2`. **Date:** 2026-11-12. **Decider:** the owner.

Source: section 3.1 of `docs/reviews/2026-11-09-full-library-review.md` and its verification (`3.1.1`, `3.1.3`, `3.1.5`, `Exec-2`), and the owner's decisions of 2026-11-12: name the packages by category and then technology, add an Abstractions package, rename the namespaces, no Interop package.

## Context

`Princz.Outbox` was one assembly. Whoever installed it got Npgsql, EF Core, the Npgsql EF provider, MassTransit, RabbitMQ.Client and MemoryPack, whichever of them the host used. The seams (`IOutboxStore`, `IOutboxPublisher`, `IOutboxSerializer`, `IInboxRepository`, `IOutboxUnitOfWorkProvider`) were interfaces inside that assembly, so nothing checked that the dispatcher builds without PostgreSQL or a broker client, and an assembly that only declares events had to reference all of it.

## Decision

The original split produced nine packages. The Kafka and NATS transports bring the total to eleven. The name is the category, then the technology. Each references only what its own code uses.

| Category | Package and folder | Holds | References |
|---|---|---|---|
| Abstractions | `Princz.Outbox.Abstractions` | `IOutboxEvent`, `OutboxEvent`, `IOutboxCorrelated`, `OutboxMessageIds`; the interfaces of the store, read batch, retention, publisher, notifier, serializer, unit of work and inbox repository, with their data types | `ByteAether.Ulid` |
| Runtime | `Princz.Outbox` | Dispatcher, pipeline, hosted services, cleanup service, options, telemetry, type registry, System.Text.Json serializer | Abstractions, `Microsoft.Extensions.Hosting.Abstractions`, `Microsoft.Extensions.Options`, `Microsoft.Extensions.ObjectPool`, `DotNext`, `CommunityToolkit.Diagnostics` |
| Persistence | `Princz.Outbox.Persistence.Npgsql` | Npgsql stores, read batch, writers, retention, layout SQL, schema, partitioning, schema check, LISTEN/NOTIFY and WAL notifiers, Npgsql inbox repository, `outbox.sql`, `outbox-split.sql` | runtime, `Npgsql` |
| Persistence | `Princz.Outbox.Persistence.EFCore` | `OutboxDbContext`, entity mappings, conventions, both migration sets, save-changes interceptor, EF unit of work, EF inbox repository. PostgreSQL only | `Persistence.Npgsql`, `Npgsql.EntityFrameworkCore.PostgreSQL`, EF Core |
| Transport | `Princz.Outbox.Transport.RabbitMq` | `RabbitMqOutboxPublisher`, `RabbitMqConfirmedChannel` | runtime, `RabbitMQ.Client`, `DotNext.Threading` |
| Transport | `Princz.Outbox.Transport.MassTransit` | `MassTransitOutboxPublisher`, `InboxConsumer<T>` | runtime, `MassTransit` |
| Transport | `Princz.Outbox.Transport.Kafka` | `KafkaOutboxPublisher`, options and wire headers | runtime, `Confluent.Kafka` |
| Transport | `Princz.Outbox.Transport.Nats` | `NatsOutboxPublisher`, options and wire headers | runtime, `NATS.Client.JetStream` |
| Serialization | `Princz.Outbox.Serialization.MemoryPack` | `MemoryPackOutboxSerializer` | Abstractions, `MemoryPack` |
| Serialization | `Princz.Outbox.Serialization.MessagePack` | `MessagePackOutboxSerializer` (reads legacy JSON through the runtime's JSON serializer) | runtime, `MessagePack` |
| Compression | `Princz.Outbox.Compression.Zstd` | `ZstdDictionaryOutboxSerializer` | Abstractions, `ZstdSharp.Port` |

### Rules

1. **A namespace is its package's name.** The two exceptions: `Princz.Outbox.Abstractions` and `Princz.Outbox` share the namespace `Princz.Outbox` (as `Microsoft.Extensions.*.Abstractions` do), and the EF migrations are in `Princz.Outbox.Persistence.EFCore.Migrations` and `.Migrations.Split`. Every old namespace is gone.
2. **Folders group files and add no namespace segment.** A moved file kept its relative path (`Outbox/Storage/...`), so `git log --follow` works.
3. **One Abstractions package, not one per category.** The seam types reference each other across categories: the publisher takes the stored message, the store uses the content-format enum, the unit of work takes the event. Per-category abstraction packages would depend on each other for about thirteen small files. Split one out when a category gains a dependency of its own.
4. **Internals.** The Abstractions grant none. The runtime lets the two persistence and four transport packages see its internals, and `Persistence.Npgsql` lets `Persistence.EFCore` see its own (`InternalsVisibleTo`). This follows the verified decision on 3.1.5: a public seam for third-party stores is built only when one is wanted. Consequence: the packages are versioned and upgraded together. The packed dependency is `>=` the same version, which NuGet does not hold to an exact match; a host that mixes versions can fail at run time with a missing member. Pin an exact version range in the project files when the packages are first published.
5. **One registration class per package**, in the package's namespace.
6. **No Interop package** until something needs one.

### Contract changes

1. **Namespaces and package names**, as above. Log categories are full type names, so they change too.
2. **No default publisher.** `AddOutboxDispatcher` no longer registers `MassTransitOutboxPublisher` when no publisher is registered. A MassTransit host calls the new `AddMassTransitOutboxPublisher()`. Without any publisher, the host fails at startup when it resolves `OutboxDispatcher`.
3. **`IInboxProcessingSession.DbContext` leaves the interface.** The contracts cannot name EF's `DbContext`. `Persistence.EFCore` adds `IEFCoreInboxProcessingSession : IInboxProcessingSession` with the property, and an extension property `DbContext` on `IInboxProcessingSession` that returns it, or null for an Npgsql session.
4. **`OutboxMessageIds.GetUnixMilliseconds` and `EnsureTimeOrdered` are public**, so the Abstractions need no friend assembly and an outside storage can hold the time-ordered rule.

## Options considered

| Option | Verdict |
|---|---|
| A. Split by technology only (`Princz.Outbox.Postgres`, `.RabbitMq`, ...), namespaces unchanged | the first pass of this work; replaced by B on the owner's decision |
| B. Category then technology, an Abstractions package, namespaces renamed | **chosen** |
| C. As B, with a public seam and no friend assemblies | deferred by the verified decision on 3.1.5; the table at the end lists what it would take |
| D. Abstractions per category (`Persistence.Abstractions`, `Transport.Abstractions`, ...) | rejected: see rule 3 |
| E. Keep one assembly, mark dependencies optional | rejected: NuGet has no optional dependency for a referenced assembly |

## Consequences

- A host on SQL Server or a broker without a transport package installs `Princz.Outbox` and implements the relevant seam. An assembly of event contracts installs `Princz.Outbox.Abstractions` alone.
- The runtime building without Npgsql, EF Core, MassTransit and RabbitMQ.Client is checked by every build, and `PackageBoundaryTests` holds each package's allowed references and its namespace.
- Every host changes its `using` lines once. Logging filters by category change.
- Inside `Princz.Outbox.Persistence.*` and `Princz.Outbox.Transport.*` the names `Npgsql` and `MassTransit` resolve to the library's own namespaces first; code there imports the driver at the top of the file or writes `global::`.
- Nine packages have to be published together at one version.
- `Persistence.EFCore` depends on `Persistence.Npgsql`: the EF path dispatches through the Npgsql store, and the migrations run `OutboxSchema.PostCreateSql`. Its name does not say that it is PostgreSQL-only.
- `benchmarks/Outbox.Gates` compiles against a base commit's library as well as the head's. It imports both the old and the new namespaces, and `BaseCommitNamespaces.cs` keeps the old imports valid; delete both once the base commit has the new names.
- Not done: `Princz.Outbox.Testing` (contract test suites, review item T4) is a new feature, not a move.

## What was done

1. **Projects.** Eight new project files, added to `Princz.Outbox.sln`; four `Microsoft.Extensions.*` entries in `Directory.Packages.props`; the `integrations/` folder dissolved into root-level package folders.
2. **Files moved** with `git mv`. `NpgsqlCommandPool.cs` was split (the `IPooledResettable` interface stays in the runtime), and the two registration classes were split by package.
3. **Three couplings cut.**
   - `NpgsqlOutboxStore(Func<DbContext>)` became `NpgsqlOutboxStore(Func<NpgsqlConnection>)`: the function returns the unopened connection each batch clones. `EFCoreOutboxStores.ConnectionTemplate` supplies it from the context factory.
   - `OutboxLayoutSql.LayoutOf(IModel)` moved to the EF package as `OutboxModelLayout.Of`.
   - `IInboxProcessingSession.DbContext`, as above.
4. **Namespaces renamed** by script in the library, the tests, `Princz.Outbox.Benchmark` and the 20 harness projects, including the entity names in both EF model snapshots.
5. **Callers.** Tests, benchmark project, harness project references, the workflow path filters, two PowerShell scripts.
6. **Tests.** `PackageBoundaryTests`: each package is its own assembly with the expected name, declares its types in its own namespace and references only what the table allows; a host without a publisher fails naming `IOutboxPublisher`; `AddMassTransitOutboxPublisher` registers the publisher and yields to an earlier one; a session that is not an EF one has no `DbContext`.
7. **Docs.** `README.md`, `docs/performance/release-notes.md`, `docs/performance/options.md`, `CLAUDE.md`, `.claude/rules/library.md`, the codec READMEs.

## Internals that cross a package boundary

Found by name after the move (a first pass, not a proof): the internal types of one project, and the internal members of its public types, that another project's source mentions.

| From | To | Internal types | Internal members of public types |
|---|---|---|---|
| runtime | `Persistence.Npgsql` | `IPooledResettable`, `OutboxCleanupMarker`, `OutboxErrorText`, `OutboxEventId`, `OutboxLogger` | `OutboxMessageBatch`: constructor, `ReservePayload`, `Add`, `Lease` |
| runtime | `Persistence.EFCore` | `OutboxEventId` | none |
| runtime | `Transport.RabbitMq` | `OutboxErrorText`, `OutboxThrowHelper` | none |
| runtime | `Transport.MassTransit` | `InboxConsumerId`, `OutboxEventId`, `OutboxLogger` | none |
| runtime | `Transport.Kafka`, `Transport.Nats` | `OutboxErrorText` | none |
| `Persistence.Npgsql` | `Persistence.EFCore` | `NpgsqlInboxInsert`, `OutboxWriterLifetime` | the `Func<NpgsqlConnection>` constructors of both stores; `Lanes`, `Configure`, `AddRetention` and `RegisteredLayout` of `NpgsqlOutboxServiceCollectionExtensions` |

What this says about a public seam (option C):

- A publisher outside the repository needs two small things made public or copied: the error text cap and one throw helper. `IOutboxPublisher` itself is implementable today; the tests' fake publishers do it.
- A store outside the repository needs `OutboxMessageBatch` to be fillable (the verified item 3.1.5) and a public home for the log messages and the id check.
- `InboxConsumer<T>` needs the log scope, the id check and the consumer-id hash. The review's item 3.11.1 (a transport-neutral inbox processor in the runtime) would remove all three.

## Verification

Run on 2026-11-12 on `perf/remaining-lanes`, after the split was put on top of `f7613c2`:

| Check | Result |
|---|---|
| `dotnet build Princz.Outbox.sln -c Release` | no error |
| The six built `.nupkg` files (Abstractions, runtime, two persistence, two transport) | each declares only the dependencies in the table above |
| Whole test suite, `SingleTable` | 801 of 801 passed |
| Whole test suite, `OUTBOX_TEST_LAYOUT=Split` | 801 of 801 passed |
| The 20 harness projects under `benchmarks/` and `Princz.Outbox.Benchmark` | all build |
| `benchmarks/Outbox.Gates` with `OutboxLibraryRoot` set to a checkout of `main` (`07a1aab`, before the split) | builds |
| `benchmarks/Outbox.Gates/test_gates.py` | passes |

Not run: any benchmark or experiment, the BenchmarkDotNet dry job, the three workflows, and the two PowerShell scripts whose paths changed (no PowerShell on the machine).
