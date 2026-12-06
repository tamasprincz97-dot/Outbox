# Review brief: the ProtoPromise internal-copy plan (2026-12-06)

This brief is for a reviewer who has not seen the session that wrote
[the plan](protopromise-vendoring-plan-2026-12-06.md). Review the plan, not this brief. Report findings as a list:
the plan's section, the problem, the evidence (file and line, or the results page), and a proposed fix.

## Context in five lines

- The library (`Princz.Outbox.*`) moves outbox messages from Postgres to a broker. The owner judges performance by
  messages per second from producer commit to inbox handler entry, not by micro benchmarks.
- ProtoPromise 3.5.2 was evaluated in micro items P01 to P06 on a Linux VM and the Windows desktop. The results and
  decisions D1 to D9 are in [protopromise-results-2026-12-02.md](protopromise-results-2026-12-02.md).
- The promise arms retire fewer instructions on both hosts, are faster on Linux and not on the desktop, and allocate
  nothing where the BCL builder allocates 86 to 147 B per message at 16 or more publishes in flight.
- Production is Linux. On 2026-12-06 the owner decided that WSL2 Ubuntu runs count as Linux.
- On 2026-12-06 the owner also decided to copy and optimize ProtoPromise code into the library instead of referencing
  the NuGet package.

## Decisions that are not up for review

- Copying the code instead of referencing the package. The review checks how the plan copies, not whether.
- WSL2 as the Linux host for time decisions.
- `Task` and `ValueTask` stay on the public API (D3). The RabbitMQ send lock stays `SemaphoreSlim` (D1).
- The owner starts every test and benchmark run; the plan must not depend on an agent running them.

## What the plan claims, and where to check it

| Claim | Check |
| --- | --- |
| About 70 library methods use `PoolingAsyncValueTaskMethodBuilder`; the per-message ones are listed in section 1 with line numbers | `grep -rn PoolingAsyncValueTaskMethodBuilder Princz.Outbox*` outside test and benchmark projects |
| The waits publishes await are already hand-written pooled `IValueTaskSource`s | `OutboxDispatcher.PublishWindow`, `OutboxWakeRelay`, `RabbitMqConfirmedChannel` (confirm waiter), `KafkaDelivery.cs`, `KafkaDekafDelivery.cs` |
| `Princz.Outbox` already exposes internals to every transport and persistence package | `Princz.Outbox/Global.cs` |
| An internal type in `Princz.Outbox` passes the namespace rule | `PackageBoundaryTests.EachPackage_DeclaresItsTypesInItsOwnNamespace` checks `GetExportedTypes()` only |
| A ProtoPromise adaptation with its MIT notice already exists | `Princz.Outbox.Benchmark/Benchmarks/Micro/PooledFifoAsyncLock.cs`, `Princz.Outbox.Benchmark/THIRD-PARTY-NOTICES.md` |
| P01, P03, P04's `Control` is the library's pooled `async ValueTask` | `Princz.Outbox.Benchmark/Benchmarks/Micro/ProtoPromiseBenchmarks.cs`, the remarks on `P01_PublishStateMachine` |
| The BCL builder's cache is one box per thread plus one per core, with no setting | the same remarks; .NET 10 source of `PoolingAsyncValueTaskMethodBuilder` |
| The end-to-end gain is below 0.1% of a 92 µs publish | results page, section 4.3 |

## Questions the review should answer

1. **Stage 1's premise.** Is a `ValueTask` builder with a bigger box pool expected to close the allocation gap at 16
   and 64 in flight? Is there a reason it could not, for example the box being tied to the BCL's
   `ManualResetValueTaskSourceCore` or execution-context capture?
2. **The pool.** Is a per-type stack behind a spin lock with a cap of 256 per type a sound starting point under
   contention from many threads? Does the cap need a better default, and what does a full pool do?
3. **Stage 2's trigger.** Is "less than half of `PromiseFlowingContext`'s instruction saving at 16 in flight" a
   reasonable condition, given that the CPU time gain end to end is under 0.1%?
4. **Gates.** Are the micro gates in section 3 measurable with the existing tools (`MicroBenchmark`, `CounterRunner`,
   `counters.py`) and the A/A arm `ControlAgain`? Are any missing, for example a test that `Activity.Current` and
   logger scopes survive an await under the new builder?
5. **Scope of use.** Is limiting the builder swap to per-message methods right? Is any listed method not
   per-message, or any per-message method missing?
6. **Licensing and packing.** Is a `THIRD-PARTY-NOTICES.md` packed with `Princz.Outbox` enough for MIT code in a
   package that is itself MIT?
7. **Anything simpler.** Is there a smaller way to remove the allocation, for example a different existing BCL
   option, that makes the copy unnecessary?

## Repository rules for any follow-up

- No AI or tool attribution in commits, pull requests or docs.
- Commit with explicit paths; never `git add -A`.
- Before any build, check for running `dotnet` processes whose command line contains `Outbox.EndToEnd`, `testhost` or
  `Outbox.Benchmark`.
- Do not start tests or benchmarks; the owner runs them.
