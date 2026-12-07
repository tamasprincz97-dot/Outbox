# ProtoPromise internal copy: handover (2026-12-07)

## Where things are

Branch `docs/protopromise-vendoring-plan`, pushed, no pull request. Worktree on Windows:
`C:\Users\tamas\source\repos\Outbox-wt\protopromise-vendoring-plan`. Ubuntu (WSL2) clone: `/home/tamas/Outbox`.

| Commit | What |
| --- | --- |
| 86d820e, 1e8c53a, 33a3c27 | Internal-copy plan, its review and revision, guide's Step 0 procedure |
| 7d9d319 | [Step 0 results](protopromise-step0-results-2026-12-07.md); guide adds `--drain-timeout-seconds` |
| 64f4636 | [Stage 1 plan](protopromise-stage1-plan-2026-12-07.md) |
| aaec95e | [Stage 1 review brief](protopromise-stage1-plan-review-brief-2026-12-07.md) |
| 97c1bcd | [Stage 1 review](protopromise-stage1-plan-review-2026-12-07.md) (another agent) |
| a52f1cc, c655836 | Stage 1 plan revised for the review's seven findings, then two corrections |

## Decisions so far

- The owner chose to copy and optimize ProtoPromise ideas into the library, not reference the package. WSL2 Ubuntu counts
  as Linux.
- Step 0 (WSL2, `dotnet-trace gc-verbose`, 200,000 messages per broker): AMQP 1.0 `PublishCoreAsync` (~400 B/message),
  Dekaf `PublishAsync` (~335) and NATS `SendAsync` (~155) allocate a `PoolingAsyncValueTaskMethodBuilder` box about once
  per message. Classic RabbitMQ and Confluent Kafka allocate none: their `PublishAsync` returns a pooled waiter directly.
- Cause: the BCL cache holds one box per thread and one per core. Bursts of 16 in flight and returns on other threads
  overflow it. Dekaf's own `ProduceAsync` completion is pooled; the box is the library's.
- Stage 1: an internal `ValueTask<T>` builder adapted from .NET 10 on public APIs, with a 256-slot pool per box type
  shared by all threads, swapped onto the three methods by attribute only. Dekaf's hand-written waiter is the fallback
  if Dekaf alone fails the gates.
- Adoption per transport: total allocation drops in the publisher-lane `-raw` pairs, pool misses within tolerance, and
  no time regression at 3,000 messages/s; inconclusive if WSL2 cannot sustain that rate.

## Next

1. An implementation agent builds Stage 1 on a branch from `main` (builder, box, pool, diagnostics switch, notices,
   correctness tests, micro benchmark changes, three attribute swaps). No test or benchmark runs by agents.
2. The owner runs unit and transport tests, micro benchmarks, allocation runs, then time pairs on WSL2.
3. Verdict per transport into the Stage 1 plan and the internal-copy plan, then the cleanup in the latter's section 7.

## Loose ends

- WSL2 throughput under profiling was 218–279 messages/s (Docker Desktop round trip, one inbox consumer).
- Step 0 reports showed rollback, replay and redelivery probes as `False`; not investigated.
- Raw traces stay in Ubuntu under `artifacts/step0.yekThG`; the analyzer is in the session scratchpad and will not
  survive cleanup.
- `setup-wsl.sh` was not run (it needs sudo and Docker Desktop's WSL integration off). Agents never type the sudo password.
- The main checkout on `docs/handover-2026-12-06` still has the uncommitted `counters.py etw` subcommand and its tests,
  which need their own branch.
