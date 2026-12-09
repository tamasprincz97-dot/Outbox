# Stage 1 gates, revision c (2026-12-08)

This file replaces rule 2 of [revision b](protopromise-stage1-gates-2026-12-08b.md) for one rerun: the AMQP 1.0 time
gate. It was written after revision b's results and before any run under it. Everything else in revision b stands.

## Revision b results

| Transport | Rate | Rule 2 | Rule 3 | Verdict under b |
| --- | --- | --- | --- | --- |
| AMQP 1.0 | 2,000 | fails: one run rented 19,999 boxes for 20,000 admitted messages | passes | fall back (rule 2 only) |
| Dekaf | 1,500 | passes | passes | adopt |
| NATS | 3,000 | fails: one run rented 19,998 for 20,000 | fails the screen: 2 of 5 candidate runs (p99 265 ms and 1,117 ms) | fall back |

## Why rule 2 changes

Rule 2 required `rented` ≥ `report.admittedMessages`. That bound is wrong. A publish that completes synchronously rents
no box, which the plan's own tests check ("synchronous success ... rent no box"). So a healthy pool can fall 1 or 2
short. In all 23 candidate runs of revision b, `missed` and `dropped` were 0, except for one NATS run with a stall
(`missed` 2). `rented` equalled `admitted` except for those two shortfalls of 1 and 2. This rule is meant to catch a
pool that is not used or that overflows, not a handful of synchronous completions.

## Rule 2, revision c

In every candidate time run, the transport's record in `report.boxPools.delta.pools[]` exists with `rented` at least
99% of `report.admittedMessages`, `missed` at most 1% of `rented`, and `dropped` 0.

## Scope

The owner decided on 2026-12-08:

- **AMQP 1.0:** a fresh time gate under revision c, starting again at 3,000 messages/s, with its own A/A pair and five
  pairs. Revision b's AMQP time runs are discarded.
- **Dekaf:** adopts under revision b. Its runs pass revision c's rule 2 as well.
- **NATS:** falls back as revision b decided. It is not rerun, because it failed rule 3 (the regression guard) as well
  as rule 2.
