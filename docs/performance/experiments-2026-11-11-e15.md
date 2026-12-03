# E15: allocations along the pipeline (2026-11-11)

How many managed bytes each stage of the pipeline allocates in steady state, where they come from, and what was removed.

Status (2026-11-15): a dated record. The numbers are for `45bf50f` and the local work on top of it, before the package
split. The library has since removed the same allocations in its own way (the 2026-11-14 overtake work), so the "after"
column is not this code. The harness was ported to the current packages and builds; nothing here is re-measured on
them, and the dispatch tables describe a dispatcher that still used `Parallel.ForAsync`.

Status (2026-12-02): two items of "Not removed, with the reason" changed since: `Parallel.ForAsync` was replaced by the B1 publish window, and a batch's three deadline sources are one reused `OutboxPhaseDeadline` (release notes, 2026-11-12 entries).

Harness: `benchmarks/Experiments/e15-pipeline-allocations`.

## Result

Bytes allocated per operation, process-wide (`GC.GetTotalAllocatedBytes`), after 6,000 warm-up operations, over 12,000
operations (600 batches for the dispatch stages). "Before" is commit `45bf50f`, measured with the same harness in the same
session. System.Text.Json, 200-character text payload.

| Stage | One operation | Before | After | Change |
|---|---|---:|---:|---:|
| write, Array writer (default) | a commit of 3 messages | 2,353 B | 2,032 B | -14% |
| write, Batch writer | a commit of 3 messages | 3,309 B | 3,144 B | -5% |
| write, Copy writer | a commit of 3 messages | 3,332 B | 3,183 B | -4% |
| dispatch, publisher that does nothing | a batch of 100 | 3,463 B | 3,426 B | none |
| dispatch, `RabbitMqOutboxPublisher`, confirms | one message (batch of 100) | 408 B | 347 B | -15% |
| inbox, Npgsql | one delivery | 1,898 B | 1,397 B | -26% |

**The write path costs nothing per message.** A commit with the Array writer allocates the same whether it carries 1 or
100 messages:

| Messages per commit | 1 | 5 | 20 | 100 |
|---|---:|---:|---:|---:|
| B per commit | 2,021 | 2,041 | 2,019 | 2,030 |

Throughput of the dispatch stages did not change (one dispatcher, sequential batches of 100: 10,125 before and 10,352
messages/s after with RabbitMQ; the difference is run-to-run noise).

## What was removed

| Change | Saves |
|---|---:|
| The Array writer's payload buffer is pooled with its command, not created per unit of work | 183 B per commit |
| `IOutboxUnitOfWork.CommitAsync` returns `ValueTask`; the Npgsql units pool its state machine | 127 B per commit |
| `IInboxRepository.BeginProcessingAsync` and `IInboxProcessingSession.CommitAsync` return `ValueTask`; the Npgsql inbox pools the three state machines of a delivery | about 470 B per delivery |
| `RabbitMqOutboxPublisher`: the AMQP `type` property is one cached string per type id, not one per message | 32 B per message |
| `RabbitMqOutboxPublisher.PublishAsync` has no state machine of its own on the usual path | about 26 B per message |

The first three change public signatures (see the release notes). `await` compiles unchanged.

## What is left, and why

Sampled allocation profiles (`asynkron-profiler --memory`), bytes per operation. They are estimates: a sample is taken
about every 100 kB.

**Write, Array writer: about 2.0 kB per commit.**

| Source | B per commit | Whose |
|---|---:|---|
| Array parameter state (`WriteState`) | 480 | Npgsql |
| State machines of `ExecuteReader`, `NextResult`, `ExecuteNonQuery`, `Commit`, the internal command | 920 | Npgsql |
| `NpgsqlConnection` object for each open | 180 | Npgsql |
| Message read state machine and a closure | 95 | Npgsql |
| The unit of work, its lifetime and its semaphore | 210 | the library |

**Dispatch to RabbitMQ: about 350 B per message.**

| Source | B per message | Whose |
|---|---:|---|
| Message id string (36 characters) | 96 | the library, on purpose |
| Frame read state machine, confirmation info, ack event args | 93 | RabbitMQ.Client |
| Pooled state machines that missed their pool (three async methods per message) | 86 | the library |
| `Parallel.ForAsync` workers (about 2.4 kB per batch at parallelism 16) | 24 | the library |
| Cancellation registrations on the batch's publish deadline | 18 | the library |
| The batch's read and save (Npgsql), three deadline sources | 30 | Npgsql and the library |

**Inbox: about 1.4 kB per delivery.** Npgsql's command, transaction and connection objects are about 1,320 B of it; the
session object is 48 B.

Not removed, with the reason:

- **The message id string.** A fresh string per message is deliberate: the client, a logger or a tracing listener may
  keep it after the confirm, so the reused properties object must not hand out a reused string.
- **The unit of work object.** Pooling an object the caller holds turns a use after dispose into a silent write on
  another transaction. The same goes for reusing `NpgsqlConnection` objects.
- **`Parallel.ForAsync`.** A first-in-first-out window of publishes allocates nothing but lets one hanging message hold
  back its whole batch; the allocation-free alternative is a completion-driven pump with pooled lanes, which is more code
  than 24 B per message has earned so far.
- **State machines that miss the pool.** The pooling builder keeps one per thread and one per core; a batch starts 16 at
  once from one thread. Fewer async layers per message would help; each layer is there for an error boundary.
- **The three deadline sources per batch** (about 450 B): pooling them races their timers.
- **Everything inside Npgsql and RabbitMQ.Client.**

The EF Core paths (`OutboxSaveChangesInterceptor`, the EF unit of work and inbox) were not measured: a `SaveChanges`
allocates tens of kilobytes in EF itself.

## Method

- One PostgreSQL 17.11 container and, for the RabbitMQ stage, one RabbitMQ 4.4 container (Testcontainers). The schema
  comes from `outbox.sql`, so EF is not loaded.
- Each stage runs its warm-up, reads the allocation counter, runs the measured operations in one `async` loop and reads the
  counter again. The harness reuses its event objects and creates no state machine per operation.
- The counter is process-wide: it includes what Npgsql and RabbitMQ.Client allocate on their own threads.
- The dispatch stages fill the table first, then dispatch full batches of 100 one after another through
  `OutboxDispatcher.DispatchAsync` with the default options (`PublishParallelism` 16, 4 channels). The RabbitMQ queue has
  no consumer and a length limit; confirms are on.
- "Before" was built from a detached worktree of `45bf50f` with the same harness source.

Environment: Windows 11 (10.0.26200), 24 logical cores, .NET 10.0.10, workstation GC, Release build, Docker Desktop on
WSL2, Npgsql 10.0.3, RabbitMQ.Client 7.2.2.

## Reproduce

```bash
dotnet run -c Release --project benchmarks/Experiments/e15-pipeline-allocations -- --warmup 6000 --iterations 12000
```

Options: `--stage write-array,write-batch,write-copy,dispatch-noop,dispatch-rabbit,inbox`, `--per-tx`, `--payload`,
`--batch`, `--serializer json|memorypack`, `--image`, `--rabbit-image`. To see the types behind a stage's bytes, run its
built binary under a profiler:

```bash
asynkron-profiler --memory -- dotnet benchmarks/Experiments/e15-pipeline-allocations/bin/Release/net10.0/E15.PipelineAllocations.dll --stage dispatch-rabbit --iterations 80000
```
