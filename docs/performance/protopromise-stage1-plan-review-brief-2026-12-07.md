# Review brief: the Stage 1 builder plan (2026-12-07)

This brief is for a reviewer who has not seen the session that wrote
[the Stage 1 plan](protopromise-stage1-plan-2026-12-07.md). Review the plan, not this brief. Report findings as a list:
the plan's section, the problem, the evidence (file and line, upstream source, or a results page), and a proposed fix.
Write the review to `docs/performance/protopromise-stage1-plan-review-2026-12-07.md` on this branch.

## Context in six lines

- The library (`Princz.Outbox.*`) moves outbox messages from Postgres to a broker. The owner judges performance by
  messages per second from producer commit to inbox handler entry.
- The owner decided to copy and optimize ProtoPromise ideas into the library instead of referencing the package. The
  [internal-copy plan](protopromise-vendoring-plan-2026-12-06.md) sets the stages; its earlier review and changes are in
  `protopromise-vendoring-plan-review-2026-12-06.md` and `protopromise-vendoring-plan-changes-2026-12-06.md`.
- [Step 0](protopromise-step0-results-2026-12-07.md) profiled the five shipped publishers on WSL2 with
  `dotnet-trace gc-verbose`. Three allocate a `PoolingAsyncValueTaskMethodBuilder` box about once per message: AMQP 1.0
  `PublishCoreAsync` (~400 B), Dekaf `PublishAsync` (~335 B), NATS `SendAsync` (~155 B). Classic RabbitMQ and Confluent
  Kafka allocate none, because their `PublishAsync` returns a pooled waiter's `ValueTask` without a state machine.
- The Stage 1 plan replaces the builder on those three methods with an internal builder whose box pool is shared by all
  threads, 256 boxes per state-machine type.
- Production is Linux; WSL2 Ubuntu runs count as Linux.
- The owner starts every test and benchmark run.

## Decisions that are not up for review

- Copying code instead of referencing the ProtoPromise package.
- WSL2 as the Linux host.
- `Task` and `ValueTask` stay on the public API.
- Step 0's numbers. Question how they are used, not the runs themselves, unless you find an error in the method.

## What the plan claims, and where to check it

| Claim | Check |
| --- | --- |
| The three methods use `PoolingAsyncValueTaskMethodBuilder<>` and return `ValueTask<OutboxPublishResult>` | `RabbitMqAmqp10OutboxPublisher.cs:356`, `KafkaDekafOutboxPublisher.cs:232`, `NatsOutboxPublisher.cs:190` |
| The BCL cache is one thread-static slot plus one per-core slot; rent on first yield, return in `GetResult`, else drop | dotnet/runtime release/10.0, `PoolingAsyncValueTaskMethodBuilderT.cs` (`RentFromCache`, `ReturnToCache`) |
| Rent and return run on different threads in these publishers | the dispatcher's `PublishInWindowAsync` in `Princz.Outbox/Outbox/BackgroundService/OutboxDispatcher.cs`; the clients' completion threads |
| Dekaf's `ProduceAsync` is pooled, completes only on the broker response with `acks=all`, and resumes on the thread pool | thomhurst/Dekaf at c03199d (the commit in the 1.29.0 nuspec): `KafkaProducer.cs` (`RentCompletion`, `TryProduceSyncForAsync`), `BrokerSender.cs` (`CompleteSend`), `RecordAccumulator.cs` |
| Confluent's publisher avoids the box by returning a waiter directly | `KafkaOutboxPublisher.cs:265-276` |
| The Dekaf waiter alternative is feasible with `UnsafeOnCompleted` on Dekaf's `ValueTask` | `KafkaDekafDelivery.cs` (`KafkaDekafDeliveryWaiter`), `KafkaDekafOutboxPublisher.TryFire` and `AppendedAsync` |
| The builder can be written on public APIs without per-call allocation | `ExecutionContext.Capture`/`Run`, `ThreadPool.UnsafeQueueUserWorkItem(IThreadPoolWorkItem, bool)`, `ManualResetValueTaskSourceCore<T>` |
| Transport packages can see `Princz.Outbox` internals | `Princz.Outbox/Global.cs` |

## Questions the review should answer

1. **Cause.** Does the explanation in section 1 account for about one box per message in all three publishers? For AMQP
   1.0 (`pending.WaitAsync(ct)` over a client `Task`) and NATS (`RequestAsync`), check where the caller resumes.
   Is there a cheaper explanation, such as the box never returning because the result is consumed in a way that skips
   `GetResult`?
2. **Will a shared pool fix it?** With 16 to 64 in flight and returns in bursts, does a 256-slot shared pool reach a
   near-zero miss rate after warm-up? Is anything in the plan likely to keep missing, for example boxes held by the
   dispatcher's window longer than expected?
3. **Builder on public APIs.** The BCL box uses runtime internals for execution-context restore and thread-pool
   dispatch. Does the plan's public-API substitute keep BCL semantics: flowing and suppressed context, `ConfigureAwait`,
   `ValueTaskSourceOnCompletedFlags`, a synchronization context, and exceptions? Does any substitute allocate per call?
4. **Pool design.** A fixed array under `System.Threading.Lock`, two lock holds per message. Is that a sound start
   under contention from many threads, or is striping or a lock-free stack needed from the start? Is the clearing order
   in `GetResult` safe against a box being reused before its consumer has read the result?
5. **Dekaf: builder or waiter.** The plan uses the builder for Dekaf and keeps the hand-written waiter as a fallback.
   Is that the right default, given the waiter also removes the state machine's own work? Are the waiter's listed risks
   complete?
6. **Gates.** Are the gates in section 3 measurable with the existing tools, and do they decide adoption? Is a Step 0
   rerun enough to prove the allocation drop, and are the controls right? Is any correctness test missing, for example
   a test that a faulted or canceled box is returned and reused correctly?
7. **Scope and licensing.** Is `ValueTask<T>` only the right scope? Are the notices right when the code is adapted from
   dotnet/runtime and only the pool design comes from ProtoPromise?
8. **Anything simpler.** Would hand-written waiters in all three publishers, as Confluent and classic RabbitMQ already
   do, be smaller or safer than a shared builder? Is there a BCL setting or pattern that removes the misses without new
   code?

## Repository rules for any follow-up

- No AI or tool attribution in commits, pull requests or docs.
- Commit with explicit paths; never `git add -A`. Commit as `git -c user.name="Tamas Princz" -c user.email=<owner's email> commit`;
  ask the owner for the address.
- Before any build, check for running `dotnet` processes whose command line contains `Outbox.EndToEnd`, `testhost` or
  `Outbox.Benchmark`.
- Do not start tests or benchmarks; the owner runs them.
- Touch only `outbox-*` Docker containers, and only if the owner asks.
