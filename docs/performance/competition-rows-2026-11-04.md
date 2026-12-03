# One-trip commit and publish-after-commit rows: results, 2026-11-04

Status (2026-12-02): a dated record; the measurements below are unchanged. In the comparison of 2026-11-11 (one
shared workstation, OS and CPU not recorded) `PrinczArrayOneTrip` allocates 3,000 B at 512 B batch 1, not 5,640 B
([comparison-2026-11-11.md](comparison-2026-11-11.md)). The publish-after-commit rows were removed with the
committed-memory mode (`b1c94aa`). The note on crash behaviour of the one-trip path still stands.

**Note, 2026-11-05:** these figures predate commits `1c78870` to `66d16f7`, so re-run them on the current branch. The batch-1 after-commit rows are serial and call the dispatcher directly, so they are a best case: with 16 concurrent producers saving single messages, only 6% to 13% of messages used the queue.

These are the first two items in the build order of an internal competition research run, which is not in this repository. Results are from five separate runs on one Windows host, with PostgreSQL 17 and RabbitMQ 4 in Docker. They haven't been measured on GitHub's runners, which have disagreed with local runs before.

Each ratio is the median across runs of Princz's rate divided by the other row's rate. "Wins" counts runs where Princz was faster. A lead needs 5 of 5 wins and a ratio of at least 1.10.

## Saving a message

`OutboxOptions.CommitWithInsert` sends `COMMIT` in the insert's round trip. It's off by default, because the ambiguous window then covers the insert too: see [the options page](options.md).

| Cell | Before: best Princz writer against `Wolverine` | With one-trip commit | Result |
|---|---:|---:|---|
| 512 B, batch 1 | 1.02x (5/5) | **1.25x (5/5)**, `PrinczOneTrip` | New lead |
| 8 KB, batch 1 | 1.05x (5/5) | **1.30x (5/5)**, `PrinczOneTrip` | New lead |
| 512 B, batch 100 | 0.91x (1/5) | 1.00x (3/5), `PrinczArrayOneTrip` | Now level, not a lead |
| 8 KB, batch 100 | 1.44x (5/5) | 1.44x (5/5), `PrinczOneTrip` | Unchanged lead, and it comes from the compatibility writer |

- **Time saved:** 1.518 ms to 1.240 ms at 512 B batch 1, so 0.28 ms, which matches the estimated 0.25-0.30 ms. This comes from timing, not a packet capture.
- **Against `Wolverine-native-publish`:** 1.27x and 1.29x at batch 1, and over 6x at batch 100, where that row inserts one message per round trip.
- **Allocation:** `PrinczOneTrip` is unchanged. `PrinczArrayOneTrip` rises from 3,178 to 5,640 B at 512 B batch 1, because the array writer builds a batch per save. It's still about half of `Wolverine`'s 11,191 B.
- **Wolverine could do this too.** Its row commits with a separate `CommitAsync`, partly because the harness owns that transaction, so this lead isn't structural.

## Sending a message after the save

`PrinczDispatcher-p64-aftercommit` runs the real publish-after-commit queue and dispatcher. Its save holds the lease and payload copy, so read it with the `PrinczAfterCommit` rows below.

| Cell | Princz polling | Princz after commit | `Wolverine-native-confirmed` | After commit against it |
|---|---:|---:|---:|---:|
| 512 B, batch 1 | 3.30 ms | 1.78 ms | 1.69 ms | 0.96x (0/5) |
| 8 KB, batch 1 | 3.39 ms | 1.79 ms | 1.66 ms | 0.94x (0/5) |
| 512 B, batch 100 | 9.11 ms | 4.24 ms | 43.31 ms | 10.26x (5/5) |
| 8 KB, batch 100 | 19.73 ms | 11.95 ms | 47.84 ms | 4.13x (5/5) |

- **Batch 1 with confirms goes from 0.50x to about 0.95x.** It's close but still behind, losing every run.
- **Against `Wolverine-native`, which has no confirms:** 0.70x and 0.71x at batch 1. As the research expected, this can't be won without dropping confirms. Batch 100 leads by 28.69x and 11.66x.
- **Against `Wolverine-native-pass`, the nearest row in work:** 2.82x and 2.76x at batch 1, with polling Princz at 1.51x and 1.47x.
- **The queue is called directly**, as for the other `PrinczDispatcher-*` rows and `Wolverine-native-*` flushes, so no wake-up delay is included. Every 16th cycle polls the database first, and that is in the clock.

## The save and send together

The lease and copy make the after-commit save slower: 1.69 ms against 1.52 ms at 512 B batch 1, or 0.92x and 0.93x against `Wolverine` without one-trip commit. So the two rows need reading together. The totals below add medians from separate rows, so they're arithmetic, not a measured row.

| Batch 1 | Princz after commit | Princz after commit, one trip | `Wolverine` save + confirmed flush |
|---|---:|---:|---:|
| 512 B | 3.47 ms | **3.15 ms** | 3.24 ms |
| 8 KB | 3.53 ms | **3.21 ms** | 3.29 ms |

With both features on, Princz is about 1.03x and 1.02x: level on the full path with confirms, not a lead. `PrinczAfterCommitOneTrip` alone leads the save rows at batch 1, by 1.13x and 1.14x. At batch 100 it trails at 8 KB (0.91x, 1/5) and is level at 512 B (1.00x, 2/5).

## What changes in the research's estimates

| Row | Estimate | Measured |
|---|---|---|
| Save, batch 1 | About 1.2x | 1.25x and 1.30x |
| Save, 512 B batch 100 | 0.92x-1.03x | 1.00x, without dropping the foreign key |
| End to end, batch 1, confirmed | 0.85x-1.00x | 0.96x and 0.94x |
| End to end, batch 1, unconfirmed | 0.72x-0.74x | 0.70x and 0.71x |

## Not checked

- GitHub's runners. `run-ci.sh` selects no subset, so a pull request run measures these rows.
- Crash behaviour of the one-trip path beyond the failure tests. The tests cover a failed insert, a deferred constraint failing at `COMMIT`, an aborted transaction, cancelling a blocked insert and reuse of a pooled connection. They don't cover a failed cancel, the case that widens the ambiguous window.
- The publish-after-commit worker's real wake-up delay, because these rows call the dispatcher directly.
