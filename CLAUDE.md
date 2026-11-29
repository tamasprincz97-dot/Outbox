# Princz.Outbox

A transactional outbox and inbox library for .NET 10 on PostgreSQL (Npgsql, EF Core) that publishes through RabbitMQ (AMQP 0.9.1 or 1.0), MassTransit, Kafka (Confluent.Kafka or Dekaf) or NATS JetStream. The repository holds the library, its tests, benchmark harnesses and the write-ups of every measurement. One owner works on it and decides performance questions from measurements.

## How it works

A producer writes its messages as rows inside its own business transaction (`IOutboxUnitOfWork`, or the EF interceptor). `OutboxBackgroundService` drains them through `OutboxPipeline` (one lane per concurrent batch) and `OutboxDispatcher`. One batch is one transaction: it claims rows with `FOR NO KEY UPDATE SKIP LOCKED`, publishes them while it holds the locks, then saves the outcomes and commits in one round trip. Failed messages wait in a separate retry lane (`OutboxRetryService`). The inbox deduplicates with `INSERT ... ON CONFLICT DO NOTHING` inside the handler's transaction. Delivery is at least once.

## Packages

The library is fourteen projects, one package each, named by category and then technology. A namespace is its package's name; `Princz.Outbox.Abstractions` and `Princz.Outbox` share the namespace `Princz.Outbox`.

- `Princz.Outbox.Abstractions`: the event interfaces, the ids and the seam interfaces (store, publisher, serializer, unit of work, notifier, retention, inbox repository). It references only the ULID package and grants no internals.
- `Princz.Outbox`: the dispatcher, hosted services, options, telemetry, type registry, JSON serializer and the transport-neutral inbox processor (`InboxProcessor`). It references no database and no broker client.
- `Princz.Outbox.Persistence.Npgsql`: the Npgsql stores, writers, layout SQL, schema, partitioning, notifiers and inbox repository.
- `Princz.Outbox.Persistence.EFCore`: `OutboxDbContext`, mappings, migrations, the interceptor, the EF unit of work and inbox repository. It references the Npgsql persistence project.
- `Princz.Outbox.Transport.RabbitMq` (AMQP 0.9.1), `Princz.Outbox.Transport.RabbitMqAmqp10` (AMQP 1.0), `Princz.Outbox.Transport.MassTransit`, `Princz.Outbox.Transport.Kafka` (Confluent.Kafka), `Princz.Outbox.Transport.KafkaDekaf` (Dekaf, opt-in) and `Princz.Outbox.Transport.Nats` provide publishers. MassTransit also holds `InboxConsumer<T>`, a wrapper over the core's `InboxProcessor`.
- `Princz.Outbox.Transport.Wolverine` publishes through configured Wolverine RabbitMQ endpoints.
- `Princz.Outbox.Serialization.MemoryPack`, `Princz.Outbox.Serialization.MessagePack`, `Princz.Outbox.Compression.Zstd`: the codecs.

Put new code in the project whose dependency it needs, and a new contract in the Abstractions. `PackageBoundaryTests` holds the dependency rules and the namespace rule.

## Commands

- Build: `dotnet build Princz.Outbox.sln -c Release -nologo -v q`. Hundreds of analyzer warnings are normal; an error is not.
- Test: `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release`. It needs Docker for PostgreSQL, RabbitMQ, Kafka and NATS Testcontainers. CI runs it on both PostgreSQL layouts.
- One class: add `--filter "FullyQualifiedName~OutboxDispatcherContractTests"`.
- The second table layout: set `OUTBOX_TEST_LAYOUT=Split`. CI runs both.
- Harnesses outside the solution: `dotnet build benchmarks/Outbox.Comparisons -c Release`, and the same for `benchmarks/Outbox.Tuning`, `benchmarks/Outbox.Gates`, `benchmarks/Outbox.ProducerComparison`, `benchmarks/Experiments/e12-split-layout` and `benchmarks/Experiments/e17-kafka-clients`. Build them after you change a member they use.

## Scope of a change

The owner owns this code. Make the smallest change that completes the task, and finish it: callers, tests, harnesses and docs that the change touches. When you notice a problem next to your task, report it and leave it, unless the task covers it. Breaking API changes are allowed; record each in the release notes.

## What needs the owner's go-ahead

- **Commit:** commit when the owner asks. Make one commit unless they ask for a split. Stage explicit paths, and create a branch first when you are on `main`. The owner wants no AI attribution lines in commits or pull requests.
- **Push, pull request, history rewrite:** do each when the owner asks for it.
- **Benchmark and experiment runs longer than about a minute:** the owner starts these on a quiet machine, because this is where the decisions come from.
- **Docker:** work only with containers whose name starts with `outbox-`. The others belong to other projects.

These need no go-ahead: builds, the tests, harness builds, a smoke run of under a minute against a disposable database, a retry of a command that failed, and reading anything in the repository.

## Done means

- The build has no error and the affected tests pass. For a library change, run the whole suite, or say which part you ran.
- Every new public member and every behaviour change is in `docs/performance/release-notes.md`, and in `docs/performance/options.md` or `README.md` where users would look for it.
- A performance change comes with a way to measure it (a comparison row, an experiment arm or a probe) and is described as not measured until the owner has measured it.
- The final report says what was not run and what was not checked.

## Where to look

- `README.md`: the guarantees as a user sees them. Read it before you change dispatch, retry, publisher or inbox behaviour.
- `docs/performance/release-notes.md`: what changed, and the entries that still wait for a measurement.
- `docs/performance/options.md`: each option and behaviour with the measurement behind it.
- `docs/storage-layouts.md`: the two table layouts, the schema and partitioning.
- `docs/superpowers/plans/`: the newest file is the current plan with its gates.
- `docs/performance/experiments-*.md` and `docs/performance/remaining-ideas.md`: read these before you propose an optimisation. Many ideas are already measured or rejected, with the reason.
- `docs/handover-2026-11-19-interop.md`: history. The MassTransit and Wolverine interop work after steps 0 to 2; `docs/handover-2026-11-19-interop-step3.md` replaces it.
- `docs/handover-2026-11-19-skills-research.md`: not library work. The agent skills installed and removed on this machine, the `rogov-postgresql-internals` skill built from "PostgreSQL 14 Internals", the ranked books and Microsoft Learn pages still to convert, and the next steps.
- `docs/handover-2026-11-16-micro-results.md`: the first CI run of the micro-optimization benchmarks (33 of 44 items faster, 3 slower), the action per item, the next steps. Start here to resume that work.
- `docs/handover-2026-11-16-micro-benchmarks.md`: the review of the micro-optimization audit, its A/B benchmarks and the CI workflow that decides them; what is not measured and the next steps.
- `docs/handover-2026-11-16.md`: the review of 2026-11-16 and the cleanup pass as applied, the Dekaf Kafka publisher and its benchmarks, the review of that commit (section 8), what is still open.
- `docs/handover-2026-11-15.md`: the RabbitMQ.Client 7.3 and AMQP 1.0 publisher plans as implemented, what is still open, and where to resume.
- `docs/handover-2026-11-13.md`: the PR #12 review fixes, the sample-app benchmark (`benchmarks/Outbox.SampleApps`) and the batch-sharing verdict.
- `docs/handover-2026-11-12.md`: where PR #10 stands after its measurements and decisions, and the next task.
- `docs/handover-2026-11-09.md`: history only. Its paths, commits and counts are stale.
- `docs/superpowers/plans/2026-11-12-package-split.md` describes the package boundaries and which internals cross them.
- `.claude/rules/`: rules for the library, the tests and the benchmarks. Each loads when you open a matching file.
- `docs/handover-2026-11-19-interop-step3.md`: the MassTransit and Wolverine interop after step 3 (RabbitMQ 0.9.1 done), its decisions and review; `docs/superpowers/plans/2026-11-19-interop-steps-4-to-6.md` is the plan for the rest. Its section 5a has the detail of the review fixes.
- `docs/handover-2026-11-19-interop-prework.md`: the interop work after the review of steps 0 to 3 and its fixes (`243994c`), the four owner decisions that blocked steps 4 to 6. History; the next file replaces its next steps.
- `docs/handover-2026-11-22-allocation-review.md`: the review of the allocation commit `8c20985` (what was reverted and why, N23 and N24), the EF interceptor concurrency-exception fix, and the six new perf ideas in `docs/performance/ideas-review-2026-11-22.md`. Start here to review or resume that work.
- `docs/handover-2026-11-22-perf-review.md`: the second review of `977238d` (four open findings, the Wolverine id hand-off first), the verdict on the six perf ideas, and the new ideas with their probes in `docs/performance/ideas-review-2026-11-22-second-pass.md` (the id bound on the fresh claim first). Start here to act on that review.
- `docs/handover-2026-11-22-review-fixes-round2.md`: everything done on the 2026-11-22 plan (rounds 1 and 2), results, owner decisions, what did not work, assumptions, the open questions Q1 to Q14 ready to ask, next steps. Read section 0 (latest state: the E10 latency sweep result, Q14 on deleting Lanes) first. Start here to resume.
- `docs/superpowers/plans/2026-11-22-review-fixes-and-perf-backlog.md`: the review fixes of `977238d` and the perf backlog in workstreams. A, B, C1, D1 to D3, E1, I1, K4 and the RabbitMQ line of K5 are done, and the owner's round-2 decisions (A-3 heal, C-1 as an option, E10 latency sweep instead of K1, three E5 arms) are in, and the E10 sweep has run (Lanes did not help; deleting it is Q14); E2 or several workers, E3, F, G, H and the K2, K3, K5 rest, K6, K8 cuts wait for the owner.
- `docs/performance/protopromise-evaluation-2026-11-22.md`: ProtoPromise against `Task` and `ValueTask` for the library's use cases, its hazards (the one-way, process-wide ExecutionContext switch), the micro items P01 to P06 that wait for the owner's run. The ProtoPromise repository is cloned at `C:\Users\tamas\source\repos\ProtoPromise`. `docs/performance/protopromise-benchmarks-guide.md` runs P01 to P06 on another machine.
- `docs/handover-2026-11-22-protopromise-runs.md`: three rounds of P01 to P06 on a cloud VM (a lead: allocation reads, time does not), the noise probes that showed why, the ways to reduce noise, the next steps.
- `docs/handover-2026-11-22-protopromise-quiet-run.md`: P01 to P06 on reserved cores of a PMU-capable VM, ten rounds plus interleaved hardware counters (a lead), the review of the evaluation's statements, what is not run.
- `docs/handover-2026-11-20-interop-task6.md`: the interop work after plan Task 6 (`MassTransitOutboxPublisher`) and the owner's answers to D1 to D4, what the owner still has to answer, the next tasks. Start here to resume the interop work.
- `docs/handover-2026-11-22-review-round3.md`: start here after review round 3: what `6aaa033` and its follow-up changed, the five-lens review and what was fixed or deferred, the perf ideas abandoned without a measurement, the audit of earlier goals, the owner decisions R-2 to R-4.
- `docs/superpowers/plans/2026-11-22-review-round3-ef-nested-saves.md`: the review of `c0173a3` and its fixes (EF interceptor evidence rule and nested saves, the Kafka alternate array, stall arm, E5 and micro.py), the limits that stay and owner decisions R-1 to R-3.
- `docs/performance/unmeasured-items-benchmark-guide.md`: hand-off for an agent on a Linux VPS. It maps every "not measured" release-note entry (U1 to U16) to a run (R1 to R10) with its commands and base commits, lists the items with no harness, and gives the report format. Nothing in it has been run.
- `docs/performance/unmeasured-items-results-2026-11-27.md`: R1 to R9 of that guide as run on the Windows workstation: what each run measures, every number, how far to trust it, the decisions (D1 to D11) and what is still not measured (U9, U12, U16, all throughput on a quiet host). `release-notes.md` and `options.md` carry its results since 2026-11-28. `docs/superpowers/plans/2026-11-28-unmeasured-items-follow-up.md` is the follow-up: harness fixes and the reruns.
- `docs/2026-11-26-feature-gaps-and-interop.md`: what the library lacks against MassTransit, NServiceBus, Wolverine, CAP and Brighter (G1 to G16, ranked), RabbitMQ streams and Kafka, how mature the MassTransit and Wolverine interop is and how to make it easier, MassTransit's v9 licence and v8's end of support with the OpenTransit fork, and a recommended order. Analysis only; nothing in it is built or measured.
