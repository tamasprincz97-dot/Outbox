# Wolverine performance options

Measured 2026-11-03 at commit `2252916`. Every number comes from one machine and one session, so ratios can be compared within this document, except in [GitHub runner results](#github-runner-results), which are separate runs on another machine. Don't compare them with the earlier VPS results or read the absolute rates as what production would see.

## Summary

**Princz.Outbox does not beat Wolverine in every scenario, and neither option changes that.** Locally it leads clearly when dispatching batches, and on saving and completing some large batches. It trails when reading rows, on saving 512 B batches, and when sending a single message on Wolverine's hot path, which skips the read.

**GitHub's runners confirm less than this table shows.** The batch 100 dispatch lead held at 512 B in both runner runs. At 8 KB it shrank to level or reversed in one of them, so don't claim it for large messages. The table below is local, and [GitHub runner results](#github-runner-results) has the rest.

| Scenario | Result against Wolverine's matching row |
|---|---|
| End to end, batch 100 | **Princz leads** every Wolverine row locally: 2.36x to 17.44x at parallelism 64. On runners that holds at 512 B only |
| End to end, batch 1, polling pass with confirms | **Princz leads**, 1.63x to 1.70x |
| End to end, batch 1, hot path with confirms | **Wolverine leads**, 0.55x to 0.57x. With async commit, Princz is level at 0.96x to 1.02x |
| End to end, batch 1, default unconfirmed hot path | **Wolverine leads**, 0.41x to 0.43x. This row does no read and waits for no confirm |
| Reading stored rows | **Wolverine leads** in all four cells, 0.36x to 0.82x. Async commit still leaves three of them behind |
| Completing | Level at batch 1. Wolverine leads at 512 B batch 100 (0.80x), and Princz at 8 KB batch 100 (1.63x) |
| Saving in a transaction, batch 1 | Level for the default writer, 1.02x |
| Saving in a transaction, batch 100 | 512 B: Wolverine leads, 0.85x. 8 KB: Princz leads, 1.27x |
| Inbox, repository against store | First delivery: Princz leads, 1.61x. Duplicate: Wolverine leads, 0.78x |
| Managed allocation | Princz allocates less in almost every cell, the exception being end-to-end batch 1 against Wolverine's hot path |

**Recommendations:**

1. **Offer parallelism 64 as an opt-in, with a default of 4,** because of the retry cost in [Open risks](#open-risks). Its gain is confirmed on runners at 512 B batch 100, and unconfirmed at 8 KB.
2. **Keep `dispatchDataSource` as an opt-in and leave it off by default.** It speeds dispatch by 1.18x to 1.83x, and a crash can forget completed dispatch work, which publishes those messages again. No acknowledged save was lost in 15 crash rounds.
3. **Don't publish a "beats Wolverine" claim.** Publish the per-row results and say which question each row answers.

## Method

**What ran:** the `Outbox.Comparisons` harness, against released libraries, with the same lanes and sizes as `run-ci.sh`:

- 5 complete runs back to back, of about 9 to 10 minutes each.
- Each run has 3 samples per cell. An end-to-end sample is 10 operations.
- The database and broker were reset before each run, and the host stayed up.
- Then 5 crash rounds, each with 3 configurations.

**How the numbers are built:**

- A cell's value for a run is the median of its 3 samples, and the reported rate is the median across runs.
- A ratio is computed within each run, and its median and range across the runs are reported. A ratio above 1 favours the first row.
- Wins count the runs, out of 5, in which the first row was faster.
- Allocation is the median across runs of each run's lowest sample.

**What counts as a lead:** the same side must win all 5 runs with a median ratio of at least 1.10 or at most 0.91. Anything else is reported as level, including small gaps that were consistent across runs.

**Environment:**

| Item | Value |
|---|---|
| CPU | AMD Ryzen 9 9900X, 24 logical processors |
| Memory | 47.2 GB, with 31.3 GiB and 20 CPUs visible to Docker |
| Client | .NET 10.0.10 on Windows 11 (10.0.26200), outside the Docker VM |
| Containers | Docker Desktop on WSL2 (kernel 6.18), default settings, sharing the CPUs with the client |
| Broker and database | PostgreSQL 17.11 with `fsync=on` and `synchronous_commit=on`, RabbitMQ 4.4.0 |
| Libraries | WolverineFx 6.59.1, MassTransit 8.5.7 |
| Also running | Two unrelated idle containers, at about 0% CPU when checked before the runs. The desktop was not otherwise isolated |

**Limits of this setup:**

- Everything shares one host, so there's no real network between client, database and broker.
- These are local results, not GitHub runner results, which have their own section. The earlier VPS was far slower and noisier, and CI's throughput comparison on identical code has moved too far to judge.
- Rows run in a fixed order within the end-to-end lane.
- Raw samples are in the git-ignored `artifacts/wolverine-options` on the measuring machine, and aren't committed.

## Which row answers which question

The harness README has the full list, and its statements about Wolverine were checked against the `V6.59.1` source.

| Question | Compare with | What still differs |
|---|---|---|
| Same steps with confirms: read, publish, complete | `Wolverine-native-pass` | Sends one at a time and runs the pass's other steps. It takes no per-row claim, where Princz commits an atomic lease, so behaviour between competing dispatchers differs |
| How fast a message leaves a live process, with confirms | `Wolverine-native-confirmed` | No read, under `ServerlessWithOutbox` |
| The same, as Wolverine ships by default | `Wolverine-native` | No read and no confirms, so a broker crash can lose a sent message. Part of any lead is guarantee given up. Runs in Solo mode |
| Saving through its real publish API | `Wolverine-native-publish`, `-publish-batched` | The batched one needs publishes to happen before enlisting |
| Its fastest write | `Wolverine-native-store-batch` | Not an outbox save, because it commits alone |

**The old `Wolverine` row is not Wolverine's sender.** It's the same adapter as the Erickson and Slim rows, over a shared MassTransit publisher. It stays only so comparisons with the base commit line up.

**Rows not measured:** Solo mode with confirms turned on, which the source supports, and the default Balanced mode.

**`Wolverine-native-recovery` was removed.** It measured Wolverine's background durability agent, and two things made it unusable:

- Each operation starts just after a poll, so its latency is the polling interval. Subtracting the interval leaves nothing to compare.
- Polling every 10, 50 and 100 ms sent duplicates and failed the harness's check. The source shows a race that can do this: rows load with no lock, and overlapping recovery commands can read the same rows. It doesn't prove that was the cause, and slower polling narrows the race without closing it.

## Option 1: dispatch on an async-commit data source

`AddNpgsqlOutboxServices(dataSource, dispatchDataSource: ...)` runs claims, completions, retries and releases on a source with `synchronous_commit=off`. Saves stay on the durable source.

### Speed

`PrinczDispatcher-p64-asynccommit` against `PrinczDispatcher-p64`, end to end:

| Payload | Batch | Median ratio | Range | Wins of 5 | Allocation ratio |
|---|---|---:|---:|---:|---:|
| 512 B | 1 | 1.83 | 1.74–1.94 | 5 | 1.00 |
| 512 B | 100 | 1.46 | 1.12–1.75 | 5 | 1.01 |
| 8 KB | 1 | 1.73 | 1.68–1.77 | 5 | 0.99 |
| 8 KB | 100 | 1.18 | 1.08–1.35 | 5 | 1.00 |

Per store operation, `Princz-asynccommit` against `Princz`:

| Payload | Batch | Read ratio | Read range | Complete ratio | Complete range |
|---|---|---:|---:|---:|---:|
| 512 B | 1 | 2.18 | 1.86–2.22 | 2.49 | 2.31–2.57 |
| 512 B | 100 | 1.54 | 1.39–1.59 | 1.88 | 1.74–1.90 |
| 8 KB | 1 | 1.74 | 1.68–1.85 | 2.54 | 2.41–2.69 |
| 8 KB | 100 | 1.19 | 1.06–1.30 | 2.02 | 1.89–2.03 |

Princz won all 5 runs in every one of these cells.

**Wolverine can use the same setting.** `Wolverine-native-asynccommit` gains 2.22x to 2.53x over `Wolverine-native`, more than Princz gains, because that row commits one delete per message. So a fair comparison gives both sides the setting:

| Payload | Batch | Princz async against Wolverine async, end to end | Princz async against Wolverine async, complete | Princz async against Wolverine, read |
|---|---|---:|---:|---:|
| 512 B | 1 | 0.33 (0 of 5) | 0.94 (2 of 5), level | 0.87 (0 of 5) |
| 512 B | 100 | 8.64 (5 of 5) | 0.65 (0 of 5) | 0.55 (0 of 5) |
| 8 KB | 1 | 0.32 (0 of 5) | 1.05 (3 of 5), level | 0.84 (0 of 5) |
| 8 KB | 100 | 3.24 (5 of 5) | 2.23 (5 of 5) | 1.01 (3 of 5), level |

Wolverine's read is a plain `SELECT`, so async commit doesn't change it, and the read column uses its durable row.

### What a crash costs

`--crash` runs a real dispatcher with a no-op publisher, kills PostgreSQL with `SIGKILL` after 10,000 acknowledged completions, restarts it and counts what's missing. These are the totals over 5 rounds per configuration:

| Dispatch setting | Saver running | Acknowledged saves lost | Rows handed to the publisher, then gone | Acknowledged completions forgotten | Rounds that forgot | Median completions/s |
|---|---|---:|---:|---:|---:|---:|
| `on` | Yes | 0 | 0 | 0 | 0 of 5 | 8,885 |
| `off` | Yes | 0 | 0 | 0 | 0 of 5 | 10,618 |
| `off` | No | 0 | 0 | 1,900 | 5 of 5 | 11,021 |

With no saver, the rounds forgot 500, 200, 300, 500 and 400 completions out of about 10,500 acknowledged, or 1.9% to 4.8%. At that rate those are the last 18 to 45 ms of work, in whole batches of 100. Each forgotten completion is a message published again, which at-least-once consumers already have to handle.

**Read these counts as a guide, not a bound:**

- The no-saver rounds are the honest cost. They model draining a backlog with no saves, while a saver's durable commits flush earlier async commits. "No loss" in the saver rows only means a saver hid it.
- Killing the database processes spares the operating system, so a power loss or failover can forget more. PostgreSQL's limit is about three `wal_writer_delay` periods of commits.
- A real broker dispatches more slowly than the no-op publisher, so it would have fewer completions in the same window.

### Verdict

Worth offering, for applications whose consumers handle duplicates well. Leave it off by default, because it trades a burst of duplicates after a crash for speed, and that's the application's call. Don't use it for saving.

Review fixed two problems with this option:

- `ReplayAsync` ran on the async source. A crash could forget a replay and silently dead-letter the message again, so replay now forces `synchronous_commit=on`.
- The parameter was silently ignored when an `IOutboxStore` was already registered. That now throws.

## Option 2: publish parallelism 64

`PrinczDispatcher-p64` against `PrinczDispatcher-p4`, end to end:

| Payload | Batch | Median ratio | Range | Wins of 5 | Allocation ratio |
|---|---|---:|---:|---:|---:|
| 512 B | 1 | 1.03 | 1.00–1.07 | 5 | 0.97 |
| 512 B | 100 | 2.10 | 1.74–2.80 | 5 | 1.12 |
| 8 KB | 1 | 0.99 | 0.99–1.01 | 1 | 1.00 |
| 8 KB | 100 | 1.43 | 1.26–1.55 | 5 | 1.02 |

Parallelism only helps when a batch has more messages than the old limit, so batch 1 is level. The publisher-only lane agrees, and shows the benefit fading as messages grow. These are `RabbitMQ.Client-confirmed-raw` rows at batch 100, compared by their median rates:

| Payload | p4 msg/s (range) | p64 msg/s (range) | Ratio |
|---|---:|---:|---:|
| 512 B | 7,412 (7,093–7,447) | 15,126 (14,182–19,278) | 2.04 |
| 8 KB | 5,867 (5,243–5,983) | 8,064 (6,922–10,402) | 1.37 |
| 50 KB | 3,512 (2,915–3,628) | 3,176 (3,052–3,693) | 0.90, ranges overlap |

**Verdict:** offer it as an opt-in, because of the retry risk below, and the default is back to 4. Locally the gain at batch 100 is large and consistent, and costs little allocation. On runners it held at 512 B (1.83x and 1.95x), while 8 KB gave 1.33x and 0.86x, so the 8 KB gain is unconfirmed.

## Princz against Wolverine, row by row

### End to end

Median msg/s, with the range across runs:

| Row | 512 B, batch 1 | 512 B, batch 100 | 8 KB, batch 1 | 8 KB, batch 100 |
|---|---:|---:|---:|---:|
| `PrinczDispatcher-p4` | 316 (308–323) | 5,583 (5,235–5,761) | 310 (305–322) | 3,660 (3,375–3,890) |
| `PrinczDispatcher-p64` | 328 (316–331) | 11,160 (10,030–15,841) | 309 (303–321) | 5,243 (4,262–6,027) |
| `PrinczDispatcher-p64-asynccommit` | 591 (573–621) | 17,872 (14,674–18,663) | 532 (522–558) | 6,344 (5,290–7,118) |
| `Wolverine-native-pass` | 193 (186–195) | 2,113 (2,042–2,161) | 189 (180–195) | 1,800 (1,777–1,806) |
| `Wolverine-native-confirmed` | 566 (563–585) | 2,296 (2,134–2,359) | 567 (535–576) | 2,067 (2,064–2,221) |
| `Wolverine-native` | 760 (737–801) | 831 (360–837) | 744 (735–766) | 808 (357–821) |
| `Wolverine-native-asynccommit` | 1,829 (1,798–1,910) | 2,069 (1,992–2,131) | 1,674 (1,541–1,775) | 1,934 (1,919–1,957) |
| `Wolverine` (old adapter) | 347 (290–363) | 892 (861–907) | 382 (368–389) | 1,029 (958–1,041) |
| `MassTransit` | 149 (139–149) | 731 (718–744) | 161 (159–165) | 856 (845–871) |

`Wolverine-native` had one much slower run at batch 100, about 360 msg/s at both payloads. It wasn't investigated.

`PrinczDispatcher-p64` against each row. Each cell gives the median ratio, its range and the wins out of 5:

| Against | 512 B, batch 1 | 512 B, batch 100 | 8 KB, batch 1 | 8 KB, batch 100 |
|---|---:|---:|---:|---:|
| `Wolverine-native-pass` | 1.70 (1.64–1.77), 5 | 5.28 (4.81–7.33), 5 | 1.63 (1.55–1.78), 5 | 2.90 (2.39–3.35), 5 |
| `Wolverine-native-confirmed` | 0.57 (0.56–0.58), 0 | 4.77 (4.29–7.42), 5 | 0.55 (0.54–0.57), 0 | 2.36 (2.02–2.92), 5 |
| `Wolverine-native` | 0.43 (0.41–0.43), 0 | 17.44 (12.10–29.72), 5 | 0.41 (0.40–0.43), 0 | 6.57 (5.89–11.93), 5 |

At batch 100 Wolverine's lower rates come from publishing one message at a time inside a flush or pass. On the default row it also commits one delete per message.

With async commit, `PrinczDispatcher-p64-asynccommit` against `Wolverine-native-confirmed` is 1.02x and 0.96x at batch 1, which counts as level, and 7.58x and 3.07x at batch 100. That comparison gives Princz a setting the Wolverine row doesn't have, and costs the duplicates measured above.

Allocation ratios for `PrinczDispatcher-p64`, where below 1 means Princz allocates less:

| Against | 512 B, batch 1 | 512 B, batch 100 | 8 KB, batch 1 | 8 KB, batch 100 |
|---|---:|---:|---:|---:|
| `Wolverine-native-pass` | 0.51 | 0.49 | 0.51 | 0.50 |
| `Wolverine-native-confirmed` | 2.10 | 0.75 | 1.48 | 0.95 |
| `Wolverine-native` | 2.55 | 0.49 | 1.60 | 0.83 |

### Reading and completing

`Princz` against `Wolverine`, both durable. These are direct storage calls, not whole dispatch cycles. Princz's read is an atomic leased `UPDATE`, and Wolverine's is an unclaimed `SELECT`. Princz's completion is an update, and Wolverine's is a delete. So neither column compares identical work:

| Payload | Batch | Read ratio (wins) | Read allocation ratio | Complete ratio (wins) | Complete allocation ratio |
|---|---|---:|---:|---:|---:|
| 512 B | 1 | 0.40 (0) | 0.32 | 1.00 (2), level | 0.71 |
| 512 B | 100 | 0.36 (0) | 0.03 | 0.80 (0) | 0.39 |
| 8 KB | 1 | 0.47 (0) | 0.11 | 0.99 (1), level | 0.74 |
| 8 KB | 100 | 0.82 (0) | 0.02 | 1.63 (5) | 0.39 |

**The read result is by design.** An atomic claim stops two dispatchers sending the same row, and a plain `SELECT` can't. A dispatcher still reads as part of its cycle, and that's what `Wolverine-native-pass` measures end to end.

### Saving

Each cell gives the median ratio and wins out of 5, for the first row against the row named in the column:

| Princz writer | Payload | Batch | `Wolverine` | `-publish` | `-publish-batched` | Allocation against `Wolverine` |
|---|---|---|---:|---:|---:|---:|
| `Princz` | 512 B | 1 | 1.02 (4), level | 1.02 (4), level | 1.01 (5), level | 0.38 |
| `Princz` | 512 B | 100 | 0.85 (0) | 10.48 (5) | 0.88 (0) | 0.18 |
| `Princz` | 8 KB | 1 | 1.02 (5), level | 1.04 (5), level | 1.04 (5), level | 0.12 |
| `Princz` | 8 KB | 100 | 1.27 (5) | 6.00 (5) | 1.33 (5) | 0.04 |
| `PrinczV2` | 512 B | 100 | 0.87 (0) | 10.65 (5) | 0.89 (0) | 0.06 |
| `PrinczV2` | 8 KB | 100 | 1.31 (5) | 6.16 (5) | 1.39 (5) | 0.01 |
| `PrinczArray` | 512 B | 100 | 0.89 (0) | 10.92 (5) | 0.92 (0), level | 0.02 |
| `PrinczArray` | 8 KB | 100 | 0.89 (0) | 4.12 (5) | 0.98 (0), level | 0.01 |

**Wolverine's save depends on how it's called.** Its real publish on an enlisted context does one insert per message, which is about 10x and 6x slower than Princz at batch 100. Publishing first and enlisting afterwards sends one command for the batch, and at 512 B that beats Princz.

`Wolverine-native-store-batch` commits alone and takes no caller transaction, so it isn't an outbox save. Against it, `PrinczCopy` is 0.61x at 512 B batch 100, and 1.22x at 8 KB batch 100.

### Inbox and per-message work

These ratios come from median rates. Where the run ranges don't overlap, the same side was faster in all 5 runs.

| Lane | Comparison | Princz msg/s | Other msg/s | Ratio |
|---|---|---:|---:|---:|
| Inbox, first delivery | `Princz-repository` against `Wolverine-store` | 665 (647–699) | 414 (392–419) | 1.61 |
| Inbox, duplicate | `Princz-repository` against `Wolverine-store` | 1,305 (1,275–1,408) | 1,674 (1,570–1,730) | 0.78 |
| Inbox, first delivery | `Princz-consumer-inmemory` against `MassTransit-consumer-inmemory` | 593 (575–628) | 65 (62–67) | 9.1 |
| Per-message work, 512 B | `Princz` against `Wolverine-envelope` | 2,506,517 (2,047,414–2,718,115) | 956,364 (811,973–1,052,505) | 2.62 |
| Per-message work, 8 KB | `Princz` against `Wolverine-envelope` | 1,647,769 (1,566,765–1,701,632) | 1,917,494 (1,891,643–1,967,965) | 0.86 |

Per-message work runs at millions per second with no I/O, so it's negligible beside any database or broker step.

## Ideas not built

None of these were measured, so what they'd gain is unknown:

| Idea | What it might change | What it costs |
|---|---|---|
| Single-dispatcher read mode: an advisory lock and a plain `SELECT` | The only idea likely to close the read gap | Only one active dispatcher, and a second code path |
| Hot-path send from memory after commit | Would compete with `Wolverine-native` at batch 1 | Large design change, with rows needing recovery when a process dies mid-send |
| Delete on complete | Removes the update and the retained row | Loses processed history, and the 8 KB batch 100 result suggests it might not help |
| Compression or storage changes for single 8 KB saves | Save size | Not needed for this result: 8 KB batch 1 saves are now level |

## GitHub runner results

Two attempts of [CI run 41700171681](https://github.com/tamasprincz97-dot/Outbox/actions/runs/41700171681) on `ubuntu-24.04`, at commit `bc91894`, which has the same library and harness code as `2252916`. Each is one run of 3 samples per cell, compared by median rate, so win counts don't apply and these are weaker evidence than the local tables. Samples spread widely: `PrinczDispatcher-p64` at 8 KB batch 100 spans 2,004 to 3,550 msg/s in one attempt.

Each cell gives first attempt, then second. Above 1 favours Princz:

| `PrinczDispatcher-p64` against | 512 B, batch 1 | 512 B, batch 100 | 8 KB, batch 1 | 8 KB, batch 100 |
|---|---:|---:|---:|---:|
| `Wolverine-native-pass` | 2.17, 4.78 | 2.90, 2.94 | 2.12, 3.04 | 2.07, 1.01 |
| `Wolverine-native-confirmed` | 0.39, 0.59 | 2.27, 2.15 | 0.58, 0.75 | 1.12, 0.84 |
| `Wolverine-native` | 0.35, 0.53 | 5.46, 6.46 | 0.65, 0.47 | 2.10, 1.79 |
| `PrinczDispatcher-p4` | 0.67, 1.10 | 1.83, 1.95 | 1.04, 1.04 | 1.33, 0.86 |

| Store and save rows | 512 B, batch 1 | 512 B, batch 100 | 8 KB, batch 1 | 8 KB, batch 100 |
|---|---:|---:|---:|---:|
| `PrinczDispatcher-p64-asynccommit` against `PrinczDispatcher-p64` | 1.77, 1.12 | 1.02, 1.09 | 1.26, 1.02 | 1.22, 1.25 |
| Read, `Princz` against `Wolverine` | 0.64, 0.60 | 0.80, 0.29 | 0.82, 0.34 | 0.70, 0.54 |
| Complete, `Princz` against `Wolverine` | 0.83, 0.89 | 0.65, 0.32 | 1.21, 0.51 | 1.94, 1.31 |
| Save, `Princz` against `Wolverine` | 1.19, 1.11 | 1.78, 0.90 | 1.22, 1.26 | 1.22, 1.68 |
| Save, `Princz` against `Wolverine-native-publish` | 1.14, 0.96 | 4.28, 5.67 | 1.10, 1.52 | 3.04, 4.03 |

**Agrees with the local results in both attempts:**

- Dispatch at 512 B batch 100 leads every Wolverine row.
- Batch 1 leads the polling pass and trails both hot-path rows.
- Reads trail in every cell.
- Saving through Wolverine's enlisted publish trails Princz at batch 100 by 3x or more.

**Doesn't hold up or differs from local:**

- **Dispatch at 8 KB batch 100.** Local leads were 2.36x to 6.57x. Runners gave as little as 1.01x against the pass, and 0.84x against the confirmed row.
- **Parallelism 64 at 8 KB batch 100:** local 1.43x, runners 1.33x and 0.86x. At 512 B batch 1, one attempt shows 0.67x with a sample range of 154 to 341 msg/s, which looks like noise but isn't proven.
- **Async commit at 512 B batch 100:** local 1.46x, runners 1.02x and 1.09x. Elsewhere it mostly helps, but less consistently than locally.
- **Saving at 512 B batch 100:** local 0.85x, runners 1.78x and 0.90x, so this cell isn't settled.
- **Inbox duplicates:** local Wolverine led at 0.78x, while runners gave `Princz-repository` 1.34x and 2.27x, so don't claim either side.

Why 8 KB differs wasn't investigated. It could be runner noise, or a smaller machine limiting what parallel publishes can gain. Settling it would take repeat runs on runners.

## Open risks

**Retry charges at 64 in flight, why the default is 4.** After one publish in a batch succeeds, a broker-wide stall isn't treated as an outage. All in-flight messages that then time out spend a retry:

- That's up to 64 messages per stall at parallelism 64, against 4 at parallelism 4. The successful publish frees a slot that is filled again before the others time out.
- A review reproduced this with the real dispatcher and an in-memory publisher and store, not a live stalled broker. With rows on their last retry, one stall dead-lettered 64 at parallelism 64 and 4 at parallelism 4. Rows with no retries spent need 5 stalls to get there.
- `OutboxDispatcher.cs` does this deliberately to handle flapping, and an existing test pins it, so the accounting is unchanged. Changing it needs its own design.

**CI's allocation check can fail on noise.** The first attempt on this pull request failed on `read/Princz/512B/batch100` (24,609 to 27,598 B/op) even after its recheck, and the re-run passed with that cell at +253 B/op. `ClaimAsync` didn't change, and 4 alternating local runs of each commit gave the same allocation, so this isn't a regression. The `process` lane, which then ran Princz at parallelism 4 on the base commit and 64 here, didn't trip.

**Few runner results.** There are only two attempts, too few to settle the 8 KB rows above. The job fits its 120-minute limit comfortably, at 8 minutes 58 seconds on the passing attempt.

**Not verified:**

- Whether RabbitMQ.Client's publish-return behaviour affects the row labelled unconfirmed. Wolverine's source was checked, and that client's wasn't.
- How Wolverine releases rows owned by a crashed node. This is one reason no row here claims to measure its behaviour after a crash.

## Verification

- Library tests: 169 passed, 0 failed, at `2252916`. That includes new tests for the replay and registration fixes, both seen failing before the fixes.
- Comparison script tests: passed at `2252916`, with 22 tests when last counted on `e880b1d`. `compare_results.py` hasn't changed since.
- An adversarial review of the diff and a check of the Wolverine claims against its `V6.59.1` source were done by separate agents, and their confirmed findings were fixed or are listed in this document. They read the code at `e880b1d`, before these fixes, and the fixes themselves had no second review.
