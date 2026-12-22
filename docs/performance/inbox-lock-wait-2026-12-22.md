# Inbox claims with a lock-wait limit, 2026-12-22

With `lockWaitTimeout` set, a claim made up to four round trips: read `lock_timeout` from the `pg_settings` view, lower it,
insert the marker, restore it. It now makes one, and reads the setting with `current_setting` instead of the view.

| Claim | p50 µs before → after | p99 µs before → after | B per claim before → after |
|---|---:|---:|---:|
| One message, no limit | 337 → 336 | 530 → 536 | 1,161 → 1,145 |
| **One message, limit** | **1,754 → 497** | 2,127 → 770 | **5,524 → 1,236** |
| Group of 100, no limit | 1,690 → 1,699 | 2,256 → 2,111 | 4,558 → 4,556 |
| **Group of 100, limit** | **3,029 → 1,804** | 3,477 → 2,283 | **8,944 → 4,669** |

Medians of four run-level values; p99 is not a percentile over pooled observations. In both limit rows every "after" run beat
every "before" run in all three columns. The rows without a limit run unchanged code and show the noise.

## Design

The limit, the insert and the restore are one batch. The previous value stays on the server in a transaction-local custom
setting, so the client does not need it before the insert.

**The batch is not prepared, on purpose.** A prepared version was faster still, with a p50 of about 363 µs for one message
against about 505 µs unprepared in the same runs. But preparing parses the insert in a round trip before the limit is set, and
parsing takes the table's lock. On a new connection such a claim waited behind a `CREATE INDEX` until the command timeout
instead of the configured limit. `ClaimBehindATableLock_TimesOut_AlsoOnAFreshConnection` covers this.

The rules did not change: a stricter `lock_timeout` of the caller wins, the previous value is back after a new message and
after a duplicate, and a timeout throws `InboxClaimTimeoutException`. The statements gave the expected values on PostgreSQL
13, 14, 15, 16 and 18 as an ordinary role; the tests run on 17.

## How it was measured

[Experiment](../../benchmarks/Experiments/e19-inbox-lock-wait/Program.cs) ·
[Runner](../../benchmarks/Experiments/e19-inbox-lock-wait/compare.sh) ·
[Runs](data/inbox-lock-wait-2026-12-22/claims.jsonl) ·
[Prepared against unprepared](data/inbox-lock-wait-2026-12-22/prepared.jsonl)

The prepared build is this change with a `PrepareAsync` call before the send; `compare.sh` does not build it.

Two builds that differ only in the claim's source files: `0567450` and this change. Four rounds in alternating order, a new
process and database each, 500 claims of warm-up and 500 measured per row. The clock covers the pooled connection, `BEGIN`
and the claim. Allocation covers the commit too. One claim at a time, every message new, a limit of 5 s that was never reached,
and every committed marker was counted afterwards.

Shared AMD Ryzen 9 9900X, Ubuntu 24.04 under WSL2, .NET 10, Release, PostgreSQL 17.11 in a local container with its default
settings. This was not a quiet host, so by the [benchmark rules](benchmark-rules.md) the times are a local screen. A slower
network, blocked claims, concurrent consumers and the end-to-end effect were not measured.
