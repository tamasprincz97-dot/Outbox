# Serialization, compression and read options

Measured 2026-11-03, on the machine and with the method in [the Wolverine performance options](2026-11-03-wolverine-performance-options.md): 5 runs, 3 samples per cell, medians, and wins out of 5. A lead needs all 5 wins and a ratio of at least 1.10 or at most 0.91. These are local results with no GitHub runner check, and nothing here has had an independent review.

**No library code changed.** Everything below is measured through the benchmark harness, and which of these to build is an open decision.

## Summary

| Idea | Result | Verdict |
|---|---|---|
| Single-dispatcher read, plain `SELECT` under an advisory lock | Dispatch 1.12x to 1.73x. Reads pass Wolverine in 3 of 4 cells | **Largest gain. Worth designing properly, if one active dispatcher is acceptable** |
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

## Dispatch and read prototypes

These rows use measurement-only stores in `ExperimentalStores.cs`. They aren't library features.

### Single-dispatcher read

`PlainSelectStore` holds a session advisory lock and reads with a plain `SELECT`, so a claim commits nothing. It copies each payload twice, which inflates its allocation, so the allocation figures aren't a fair estimate. Completion still commits.

Median ratio, range and wins out of 5:

| Comparison | 512 B, batch 1 | 512 B, batch 100 | 8 KB, batch 1 | 8 KB, batch 100 |
|---|---:|---:|---:|---:|
| Dispatch against `PrinczDispatcher-p64` | 1.40 (1.38–1.40), 5 | 1.73 (1.23–2.04), 5 | 1.31 (1.28–1.39), 5 | 1.12 (0.97–1.14), 4 |
| Read against `Princz` | 3.02 (2.91–3.17), 5 | 3.55 (3.39–3.80), 5 | 2.46 (2.36–2.50), 5 | 1.04 (0.92–1.49), 3 |
| Read against `Wolverine` | 1.34 (1.29–1.42), 5 | 1.31 (1.25–1.36), 5 | 1.23 (1.22–1.53), 5 | 0.87 (0.77–1.07), 2 |
| Dispatch against `Wolverine-native-pass` | 2.30 (2.26–2.31), 5 | 9.51 (6.65–9.82), 5 | 2.16 (2.10–2.18), 5 | 3.21 (2.97–3.61), 5 |
| Dispatch against `Wolverine-native-confirmed` | 0.76 (0.76–0.78), 0 | 8.58 (5.88–8.72), 5 | 0.72 (0.70–0.74), 0 | 2.72 (2.54–3.02), 5 |

It closes most of the read gap with Wolverine, whose read is also a plain `SELECT`. It doesn't catch the hot path at batch 1, which reads nothing.

**This is the most the idea could gain, not what a finished version would.** The prototype has no lease, retry, release or dead-letter handling. A real one needs:

- Failover: the advisory lock frees when the session ends, and a standby must take over and re-send what was in flight.
- Duplicates: rows sent but not completed when a dispatcher dies are sent again, as they are today.
- A connection held for the lock, which won't work behind a transaction-mode pooler.
- Only one active dispatcher per database, which gives up horizontal dispatch.

### Delete on complete

`DeleteOnCompleteStore` keeps the claim and deletes rows on completion.

| Comparison | 512 B, batch 1 | 512 B, batch 100 | 8 KB, batch 1 | 8 KB, batch 100 |
|---|---:|---:|---:|---:|
| Dispatch against `PrinczDispatcher-p64` | 1.01 (0.98–1.07), 3 | 1.37 (1.31–1.55), 5 | 1.00 (0.97–1.07), 2 | 0.98 (0.90–1.12), 2 |
| Complete against `Princz` | 1.02 (0.97–1.04), 3 | 1.30 (1.25–1.36), 5 | 1.01 (0.98–1.05), 4 | 0.65 (0.64–0.66), 0 |

It helps only at 512 B batch 100, and completes 8 KB batches more slowly, possibly because a delete also has to remove the row's TOAST data, which wasn't confirmed. It also loses processed history. Cleanup cost, which it would remove, was not measured.

### Hot-path send

**Not prototyped.** Sending from memory right after commit is the only idea left that could close the batch 1 gap with `Wolverine-native-confirmed`, because it skips the read entirely. It's a design change: rows need recovery when a process dies mid-send, and it needs a route from the unit of work to the publisher. A prototype wouldn't be a small store swap.

## Recommendation

1. **Single-dispatcher read mode is the next thing to design,** if one active dispatcher per database is acceptable for how this library is used. Prove failover first, before chasing speed.
2. **Offer MessagePack with LZ4 as an optional package,** documented for large messages in batches, with a marker for mixed tables.
3. **Don't build delete on complete or `lz4` column guidance.** Skip application zlib and Brotli until a case for them appears.
4. **Decide on hot-path send separately,** since it's the largest change and helps only single-message sends.

All of this is measured from the branch on top of the unmerged parallelism and async-commit changes, so a merge of those would come first.

## Reproducing

Raw samples aren't committed. The serialization lane is `--serialization`, documented in the harness README. The prototype rows are `Princz-delete`, `Princz-plainselect`, `PrinczDispatcher-p64-delete` and `PrinczDispatcher-p64-plainselect`, in the `--storage` and `--broker` lanes.
