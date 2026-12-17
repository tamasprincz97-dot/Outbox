# Stage 1 gates, revision b (2026-12-08)

This file replaces [protopromise-stage1-gates-2026-12-08.md](protopromise-stage1-gates-2026-12-08.md) for the time
runs only. It was written after the first gate session and before any run under it. Builds, rule values and the
totals verdicts are unchanged.

## Why a revision

The first session's time gate was inconclusive for all three transports: baseline runs failed the screen at every rate
down to the 1,500 messages/s floor. Baseline against baseline flipped between two states. Good runs dropped nothing
and committed within 5–7 ms of schedule (p50). Bad runs dropped 100 to 11,820 messages before commit, and their
schedule-to-commit time rose to 0.4–3 s (p50).

The cause is the load generator, not the publishers. `Outbox.EndToEnd` defaults to `--producers 1`: one connection
commits every group of 10 in turn, so at 3,000 messages/s each commit has 3.3 ms. When PostgreSQL's fsync latency in
WSL2 rises a little, the producer falls below the offered rate. Its queue of 256 groups then fills and it drops whole
groups. Commit to first handler stayed at 3–11 ms (p50) in the same runs. The repository's quiet-session script
(`run-quiet-session.ps1`) runs this harness with `--producers 4`.

Pilot, baseline build only, not gate runs, at 3,000 messages/s with `--producers 4`:

| Messages | AMQP 1.0 | Dekaf | NATS |
| --- | --- | --- | --- |
| 20,000 | 3 of 3 pass, 0 dropped | 3 of 3 pass, 0 dropped | 3 of 3 pass, 0 dropped |
| 60,000 | 1 of 3 pass | 2 of 3 pass | 2 of 3 pass |

At 20,000 messages, schedule-to-commit p99 was 10–12 ms in every run. The 60,000-message runs show stalls of up to
several seconds (schedule-to-commit p99 up to 6 s) that leave nothing in the PostgreSQL log or `dmesg`. Their cause is
not found. A longer window catches more of them, so the window stays at 20,000 messages. A stall can still fail a
run. The step-down and the 2-of-5 screen rule apply unchanged.

## Change

The time command gains `--producers 4`. Nothing else changes:

```bash
dotnet run -c Release --project benchmarks/Outbox.EndToEnd -- --broker <broker> --codec json --bytes 8192 \
  --messages 20000 --warmup 500 --consumers 8 --inbox-batch 16 --concurrent-batches 4 --producer-batch 10 \
  --producers 4 --offered-rate <rate> --p99-budget-ms 100 --publish-parallelism 16 --batch-publish 0 \
  --run-timeout-seconds 1800 --drain-timeout-seconds 1800 --output <fresh file>
```

## Kept from the first file

| Item | Value |
| --- | --- |
| Candidate | `perf/protopromise-stage1` at `b0388371fd02f1b4491582d8d2a7cf8d74d55158` |
| Baseline | `perf/protopromise-stage1-baseline` at `94a05c878242816cb439c6a5d8537601d509708f` |
| Rule 1 threshold | 50 B/message |
| p99 budget | 100 ms |
| Starting rate, step, floor | 3,000, 500 down, 1,500 messages/s |
| Attempts per step | 3 |
| NATS batch publishing in scope | no |

Totals verdicts from the first session stand, because the totals lane does not use the producer setting. All three
transports pass rule 1, with median savings of 291 B/message (AMQP 1.0), 169 (Dekaf) and 131 (NATS). The first
session's time runs are discarded.
