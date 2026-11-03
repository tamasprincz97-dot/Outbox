# Serialization, compression and read options

Measured 2026-11-03, on the machine and with the method in [the Wolverine performance options](2026-11-03-wolverine-performance-options.md): 5 runs, 3 samples per cell, medians, and wins out of 5. A lead needs all 5 wins and a ratio of at least 1.10 or at most 0.91. These are local results with no GitHub runner check.

**One idea became library code:** single-dispatcher mode, `NpgsqlSingleDispatcherOutboxStore`, which is opt-in. It had one code review, whose fixes haven't been reviewed since. Everything else is measured through the benchmark harness, and whether to build it is an open decision.

## Summary

| Idea | Result | Verdict |
|---|---|---|
| Single-dispatcher mode, plain `SELECT` under an advisory lock | Dispatch 1.38x to 2.03x in 3 of 4 cells, level at 8 KB batch 100. Reads lead Wolverine in 3 of 4 cells | **Largest gain. Built as an option, for when one active dispatcher is acceptable** |
| MessagePack with LZ4 | 8 KB batch 100: save 1.56x, dispatch 1.44x. Other cells level | **Worth offering as an optional serializer, for large messages in batches** |
| Application compression with zlib or Brotli | 8 KB batch 100 gains, 512 B batch 100 save loses, allocates about 13x more | Only behind a size threshold, and only if the allocation can be reduced |
| MemoryPack alone | No real speed gain. Decodes 5x to 7.5x faster | Already supported. Use it when decoding matters |
| PostgreSQL `lz4` column compression | Save 1.30x with 1 run at 0.99x, table about 31% bigger | Not a clear win |
| Delete on complete | Dispatch 1.37x at 512 B batch 100, level elsewhere | Doesn't justify losing processed history |
| Hot-path send from memory | Not prototyped | The only idea that might close the batch 1 gap |

## Serialization and compression

The `--serialization` lane saves and dispatches one structured order event in each format, through the real unit of work, dispatcher and direct RabbitMQ publisher. Its consumer doesn't decode. Ratios are against `json`.

**The noise floor matters here.** At 512 B, `json`, `json-column-lz4` and `json-column-uncompressed` store identical bytes, yet their dispatch ratios at batch 100 span 0.77x to 1.08x across runs. An earlier run of this lane showed larger gains at 512 B, which turned out to be an ordering bias and was discarded. Rows now run in a random order after warm-up.

### Speed at batch 100

Each cell gives the median ratio, its range and the wins out of 5.

| Row | 512 B save | 512 B dispatch | 8 KB save | 8 KB dispatch | 8 KB save allocation against `json` |
|---|---:|---:|---:|---:|---:|
| `json-column-lz4` | 1.01 (0.98–1.04), 4 | 0.91 (0.77–1.05), 1 | 1.30 (0.99–1.34), 4 | 1.04 (0.91–1.18), 3 | 1.00 |
| `json-column-uncompressed` | 1.01 (0.99–1.02), 4 | 1.01 (0.79–1.08), 3 | 1.16 (0.55–1.20), 4 | 1.09 (1.01–1.16), 5 | 1.00 |
| `json-zlib` | 0.94 (0.91–0.96), 0 | 1.26 (1.03–1.34), 5 | 1.33 (1.28–1.36), 5 | 1.57 (1.41–1.62), 5 | 12.7 |
| `json-brotli` | 0.89 (0.87–0.93), 0 | 1.15 (1.02–1.18), 5 | 1.33 (1.15–1.34), 5 | 1.79 (1.46–1.83), 5 | 14.2 |
| `memorypack` | 1.03 (1.00–1.06), 5 | 1.06 (0.99–1.47), 4 | 0.96 (0.94–0.98), 0 | 1.10 (0.98–1.16), 4 | 0.73 |
| `memorypack-zlib` | 0.96 (0.94–0.97), 0 | 1.21 (0.95–1.23), 4 | 1.48 (1.21–1.49), 5 | 1.63 (1.42–1.88), 5 | 13.8 |
| `memorypack-brotli` | 0.91 (0.86–0.93), 0 | 1.13 (1.03–1.19), 5 | 1.38 (1.22–1.44), 5 | 1.61 (1.50–1.74), 5 | 15.8 |
| `messagepack` | 1.03 (0.98–1.06), 4 | 1.12 (1.03–1.39), 5 | 1.09 (0.97–1.10), 4 | 1.31 (1.18–1.39), 5 | 0.73 |
| `messagepack-lz4` | 1.00 (0.95–1.05), 4 | 1.13 (1.03–1.40), 5 | 1.56 (1.07–1.62), 5 | 1.44 (1.20–1.82), 5 | 0.74 |

The zlib and Brotli rows use simple streams and buffers in the harness, so their allocation is an upper limit that a production version could reduce. MessagePack's LZ4 is built into its writer, so it needs no extra buffer.

**At batch 1 no format matters.** Every save and dispatch ratio falls between 0.99 and 1.04, most likely because the disk commit dominates.

### Size and decoding

Sizes are per stored message, where `Stored` is what `pg_column_size` reports after PostgreSQL's own compression. `Table` is `pg_table_size` per row, including TOAST. Decode ratios are against `json`.

| Row | 512 B stored | 512 B table | 512 B decode ratio | 8 KB content | 8 KB stored | 8 KB table | 8 KB decode ratio |
|---|---:|---:|---:|---:|---:|---:|---:|
| `json` | 584 | 705 | 1.00 | 8,244 | 2,878 | 3,252 | 1.00 |
| `json-column-lz4` | 584 | 705 | 0.99 | 8,244 | 3,061 | 4,276 | 1.03 |
| `json-column-uncompressed` | 584 | 705 | 0.88 | 8,244 | 8,244 | 8,786 | 1.02 |
| `json-zlib` | 502 | 606 | 0.59 | 2,807 | 2,807 | 3,252 | 0.74 |
| `json-brotli` | 437 | 532 | 0.49 | 2,080 | 2,080 | 2,912 | 0.63 |
| `memorypack` | 401 | 504 | 5.02 | 6,844 | 2,522 | 2,912 | 7.51 |
| `memorypack-zlib` | 361 | 479 | 1.53 | 2,524 | 2,524 | 2,912 | 2.28 |
| `memorypack-brotli` | 374 | 479 | 1.14 | 2,111 | 2,111 | 2,912 | 1.32 |
| `messagepack` | 335 | 430 | 1.50 | 4,788 | 2,697 | 3,162 | 2.09 |
| `messagepack-lz4` | 343 | 455 | 1.14 | 2,885 | 2,885 | 3,252 | 2.04 |

The JSON row's 512 B event is 580 bytes, and its 8 KB event is 8,244 bytes.

**What this shows:**

- **PostgreSQL already compresses large rows.** 8 KB JSON stores as 2,878 bytes by default, so application compression saves little disk there, at most about 10% of table size. Small rows aren't compressed by PostgreSQL, so a binary format saves more at 512 B: MessagePack's table is 39% smaller. The speed gain at 8 KB probably comes from the client sending fewer bytes and the server doing less compression work, which wasn't measured separately.
- **Table sizes move in steps,** because rows fill whole TOAST chunks and pages, so small differences in stored bytes don't always show.
- **Turning column compression off is a poor trade:** the table is 2.7x bigger for a save gain whose range includes 0.55x.
- **Decoding is cheap either way.** JSON decodes in about 3 µs at 512 B and 14 µs at 8 KB, against about 80 to 200 µs per message of dispatch at batch 100. It matters mainly on the path through `MassTransitOutboxPublisher`, which decodes each message before publishing. That path was not measured in this lane.

**Limits:** one payload shape with seeded, repetitive text, so random or already compressed content will gain less from compression. Binary formats also need attributes on message types.

### What adopting a format costs

- **Direct RabbitMQ consumers receive the stored bytes as they are,** so they must decode the same format, and `RabbitMqOutboxPublisherOptions.ContentType` has to match. A compressed row should also be marked so consumers can tell.
- **Rows already stored stay in the old format.** A mixed table needs a marker in the row, or a drain before switching.
- **MessagePack would be a new dependency,** so an optional package fits better than adding it to the core library. `IOutboxSerializer` is public, so an application can do this today in about 6 lines, as `SerializationComparison.cs` does.
- **MessagePack's non-generic API copies the input,** because `IOutboxSerializer` passes a span. That's included in the numbers.

## Dispatch and read options

### Single-dispatcher mode

`AddNpgsqlOutboxServices(dataSource, singleDispatcher: true)` selects `NpgsqlSingleDispatcherOutboxStore`. The instance holding a session advisory lock reads with a plain `SELECT` and runs its writes on the same connection, so a read commits nothing and a holder that loses its session can't complete rows. Other instances read nothing until the lock frees. The [README](../../README.md#single-active-dispatcher) covers how to run it.

Measured on the final code, whose 181 tests passed. Median ratio, range and wins out of 5:

| Comparison | 512 B, batch 1 | 512 B, batch 100 | 8 KB, batch 1 | 8 KB, batch 100 |
|---|---:|---:|---:|---:|
| Dispatch against `PrinczDispatcher-p64` | 1.38 (1.35–1.51), 5 | 2.03 (1.74–2.18), 5 | 1.41 (1.20–1.53), 5 | 1.08 (0.81–1.16), 4 |
| Read against `Princz` | 2.95 (2.54–3.43), 5 | 3.61 (3.40–3.96), 5 | 2.39 (2.14–2.55), 5 | 1.44 (1.18–1.70), 5 |
| Read against `Wolverine` | 1.34 (1.06–1.47), 5 | 1.33 (1.21–1.56), 5 | 1.18 (1.03–1.31), 5 | 1.12 (0.94–1.30), 4 |
| Complete against `Princz` | 1.10 (0.96–1.19), 4 | 1.15 (1.07–1.25), 5 | 1.10 (0.97–1.11), 4 | 1.20 (1.03–1.31), 5 |
| Complete against `Wolverine` | 1.04 (0.79–1.06), 4 | 0.87 (0.79–0.93), 0 | 1.07 (0.94–1.15), 4 | 1.87 (1.79–1.95), 5 |
| Dispatch against `Wolverine-native-pass` | 2.20 (1.77–2.41), 5 | 9.17 (7.60–10.41), 5 | 2.19 (1.89–2.68), 5 | 3.63 (2.83–4.29), 5 |
| Dispatch against `Wolverine-native-confirmed` | 0.76 (0.65–0.87), 0 | 8.25 (7.44–9.25), 5 | 0.73 (0.67–0.78), 0 | 2.67 (2.26–3.35), 5 |

**What this shows:**

- **It closes the read gap with Wolverine,** whose read is also a plain `SELECT`, in 3 of 4 cells. At 8 KB batch 100 it has no lead, because one run of 5 lost.
- **Faster reads don't always reach dispatch.** At 8 KB batch 100, reads are 1.44x faster but dispatch stays level, so something else limits that cell. What limits it wasn't measured.
- **It doesn't catch the hot path at batch 1,** which reads nothing.
- **Allocation:** reads allocate 0.35x to 0.88x of `Princz`, and dispatch allocates about the same as `PrinczDispatcher-p64` (0.96x to 1.00x).
- **GitHub runners may disagree at 8 KB batch 100,** where they already didn't reliably confirm the claiming dispatcher's lead. These rows haven't run there.

### Crash test

Each round kills PostgreSQL under load and restarts it, with 5 rounds per configuration and about 10,500 acknowledged completions per round. No configuration lost a row or an acknowledged save.

| Dispatcher | `synchronous_commit` | Saver running | Forgotten completions per round |
|---|---|---|---:|
| Claiming | `on` | Yes | 0, 0, 0, 0, 0 |
| Single | `on` | Yes | 0, 0, 0, 0, 0 |
| Claiming | `off` | Yes | 0, 0, 0, 0, 0 |
| Claiming | `off` | No | 600, 400, 500, 300, 300 |
| Single | `off` | No | 200, 200, 300, 200, 200 |

A forgotten completion means that message is published again, which at-least-once consumers must handle. With a saver running, its durable commits flush the async ones, which is why the no-saver rounds exist.

Don't read the last two rows as single-dispatcher mode being safer. A run before the review fixes forgot 100 to 1,300 per crash in the same configuration, so the spread is wider than the difference.

### Limits

- **The crash test doesn't cover takeover or fencing.** Killing the server ends every session at once, so no standby takes over from a live holder. Those behaviours are proven only by library tests that use `pg_terminate_backend`.
- **Failover time wasn't measured.** The README's figures of about 45 seconds and many minutes come from the keepalive settings and operating system behaviour, not from a test.
- **A holder that can't reach the broker keeps the lock,** so standbys that could reach it stay idle. This is documented rather than fixed, and needs a health check that restarts the instance.
- **Only one active dispatcher per database,** which gives up horizontal dispatch.
- **All instances must set it.** A claiming dispatcher takes no lock, so a rolling deployment that mixes them can send a row twice.
- **It needs a session,** so dispatch can't go through a transaction-mode pooler.

### What the review changed

The review found no message loss or wrong completion. It led to these fixes:

- Failed completions and retries are kept and saved before the next read, so a database that accepts reads but rejects writes can't cause endless republishing.
- Acquiring the lock is one command, so a failing `SET` can't leave the lock held, and a failed acquire makes a best-effort unlock.
- Disposal is checked again after waiting for the gate.
- Writes respect a live lease, so a claiming dispatcher's claim isn't overwritten.
- Tests no longer accept any exception, and wait for the terminated backend to exit.

### Delete on complete

This row uses a measurement-only store in `ExperimentalStores.cs`, not a library feature. `DeleteOnCompleteStore` keeps the claim and deletes rows on completion.

| Comparison | 512 B, batch 1 | 512 B, batch 100 | 8 KB, batch 1 | 8 KB, batch 100 |
|---|---:|---:|---:|---:|
| Dispatch against `PrinczDispatcher-p64` | 1.01 (0.98–1.07), 3 | 1.37 (1.31–1.55), 5 | 1.00 (0.97–1.07), 2 | 0.98 (0.90–1.12), 2 |
| Complete against `Princz` | 1.02 (0.97–1.04), 3 | 1.30 (1.25–1.36), 5 | 1.01 (0.98–1.05), 4 | 0.65 (0.64–0.66), 0 |

It helps only at 512 B batch 100, and completes 8 KB batches more slowly, possibly because a delete also has to remove the row's TOAST data, which wasn't confirmed. It also loses processed history. Cleanup cost, which it would remove, was not measured.

### Hot-path send

**Not prototyped.** Sending from memory right after commit is the only idea left that could close the batch 1 gap with `Wolverine-native-confirmed`, because it skips the read entirely. It's a design change: rows need recovery when a process dies mid-send, and it needs a route from the unit of work to the publisher. A prototype wouldn't be a small store swap.

## Recommendation

1. **Keep single-dispatcher mode as an opt-in, not the default,** because it gives up horizontal dispatch. Before recommending it for production, review the fixes, run it on GitHub runners, and test takeover on a real host failure.
2. **Offer MessagePack with LZ4 as an optional package,** documented for large messages in batches, with a marker for mixed tables.
3. **Don't build delete on complete or `lz4` column guidance.** Skip application zlib and Brotli until a case for them appears.
4. **Decide on hot-path send separately,** since it's the largest change and helps only single-message sends.

All of this is measured from the branch on top of the unmerged parallelism and async-commit changes, so a merge of those would come first.

## Reproducing

Raw samples aren't committed. The serialization lane is `--serialization`, documented in the harness README. The rows are `Princz-single`, `Princz-delete`, `PrinczDispatcher-p64-single` and `PrinczDispatcher-p64-delete`, in the `--storage` and `--broker` lanes. The crash test's single-dispatcher rounds run with the other crash configurations.
