# Stage 1 gates, revision d (2026-12-09)

This file records one rerun: the NATS time gate under the rules of
[revision c](protopromise-stage1-gates-2026-12-08c.md). It changes no rule. Revision c's scope said NATS would not be
rerun; the owner reversed that on 2026-12-09, because revision b's NATS rule 2 failure (19,998 boxes rented for 20,000
admitted messages) is the flaw revision c fixed, and its screen failures may have come from the environment stalls
seen in the baseline-only pilot.

## Procedure

- Builds: candidate `b0388371` and baseline `94a05c87`, unchanged from the gates file.
- Rule 1 carries over from the 2026-12-08 totals: median saving 131 B/message, noise 76.6, all five savings positive.
- Time gate: revision b's command (`--producers 4`), revision c's rule 2, a fresh A/A pair and five pairs from
  3,000 messages/s. Revision b's NATS time runs are discarded.

## Result

All 12 runs completed on the first attempt at 3,000 messages/s, passed the screen and dropped no messages.

| Check | Result |
| --- | --- |
| Rule 2 | Passes: every candidate run rented 20,000 boxes for 20,000 admitted messages, `missed` 0, `dropped` 0 |
| p99 | Median effect +0.93 ms, noise 3.21: no regression |
| gen0 | Median effect 0, noise 1.0: no regression |
| GC pause | Median effect +0.92 ms, noise 4.88: no regression |
| Screen | 0 of 5 candidate runs fail |
| gen2 limit | Exercised: at least one candidate run had a gen1 collection |

**Verdict: NATS adopts.** Revision b had 2 of 5 candidate runs fail the screen with the same builds and command; this
session had none. That fits environment stalls rather than the builder, but two sessions cannot prove it.

Raw data: `~/stage1-runs/2026-12-09/` on the WSL2 host (`gates.log`, `runs.jsonl`, `verdicts.json`, `time/`).
