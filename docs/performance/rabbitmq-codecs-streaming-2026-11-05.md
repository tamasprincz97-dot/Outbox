# RabbitMQ codecs and incremental Npgsql reading — 2026-11-05

Status (2026-12-02): a dated record; the measurements below are unchanged. The RabbitMQ default is plain
MessagePack, with LZ4 opt-in, and the versioned envelope is gone (REVISION 5): the format and compression are in the
row's `content_format` and `content_encoding`. `RabbitMqOutboxPublisherOptions.Serializer` is needed only for custom
formats. The streaming runner (`StreamingComparison`) was deleted in `03021df`, and the pooled codec arm now measures
plain MessagePack. The legacy JSON fallback still holds.

## Selected changes

New direct RabbitMQ setups use `AddRabbitMqOutboxSerializer()` or `MessagePackOutboxSerializer.CreateRabbitMqDefault()`: versioned MessagePack/LZ4, public POCO support, untrusted-data decoding and legacy JSON fallback. Explicit JSON and MemoryPack registrations remain available. The first DI serializer registration wins. Existing registrations and MassTransit's transport envelope keep their behavior.

The default uses MessagePack's supported `SequencePool` configuration with `ArrayPool<byte>.Shared`. This removed a repeated large allocation without adding a codec or native allocator dependency. Explicit MessagePack options preserve their own pool; the existing lower-level constructor/registration keep their defaults.

Pass the producer's serializer to `RabbitMqOutboxPublisherOptions.Serializer`. The publisher forwards stored bytes and identifies each row's actual content type, including legacy JSON. An explicit `ContentType` overrides every row. The factory setup in the integration README constructs the publisher before host creation without building a temporary service provider. Receivers need the matching decoder, including the existing version header.

This default favors compressible database/RabbitMQ payloads and ordinary event classes. The measurements do not establish one fastest format for every payload. MemoryPack had the lowest measured encoding CPU cost with generated contracts; plain MessagePack is a useful choice for high-entropy payloads (`useLz4: false`).

The incremental reader remains a benchmark prototype. It consistently reduced owned payload-buffer capacity and time to the first publish. It did not consistently improve throughput or managed allocation, and it held a database reader across broker waits.

## Codec evidence

There were **396 successful fresh-process samples**, three shuffled process repetitions per cell, with no failed or skipped benchmark cells. Builds/tests did not overlap measurements. Original codec CPU and broker matrices each contain 126 samples; streaming contains 72; paired pool CPU/broker and longer CPU controls contain 24 each. Original and pooled binaries/results are preserved separately.

The CPU benchmark calls the actual generic `Serialize<T>(T, IBufferWriter<byte>)` and runtime-type `DeserializeMemory`. It reuses a warmed pooled destination; byte-array-returning overloads still allocate their returned arrays. Cases use 512, 8,192 and 131,072 text characters, repeated `x` and deterministic random base64, identical GUID/number/text values, reflection/generated JSON, MemoryPack and indexed/contractless MessagePack. MemoryPack needs generated contracts; the contractless case uses an ordinary public class. The original phases have 250 ms warmup and at least 200 ms measurement. Follow-up phases run at least one second. Short phase timings varied with runtime/GC/scheduling and must not be added to predict round-trip time.

Longer 8 KiB repeated-text encoding medians [process range], microseconds:

| Codec | Encode µs | Warm encode B/message |
| --- | ---: | ---: |
| JSON | 1.87 [1.29–2.96] | 0 |
| Generated JSON | 1.12 [0.99–1.14] | 0 |
| MemoryPack | 0.31 [0.30–0.36] | 0 |
| Plain contractless MessagePack | 0.44 [0.44–0.59] | 0 |

Plain contractless MessagePack's measured round-trip median was 3.02 µs; MemoryPack's was 3.40 µs, with overlapping ranges. The encoding result alone does not rank complete consumers. JSON uses web defaults; base64 `+` characters require escaping, which affects its high-entropy wire size and CPU cost. These are local DTO results, not universal format rankings.

The confirmed RabbitMQ benchmark includes producer serialization, four shared publisher channels, 32 publishing lanes, consumer decoding/identity checks and manual acknowledgments. It uses a dedicated durable classic queue, persistent mandatory messages and awaited confirmations. Every delivery checks full decoded fields, unique header identity, content type and persistence; the first delivery of each phase also checks exact wire bytes. Database work is excluded. Whole-process allocation includes the RabbitMQ client, decoded strings and benchmark identity bookkeeping.

Original interleaved 8 KiB results, medians [range], messages/second:

| Codec | Repeated wire bytes | Repeated throughput | Random-base64 throughput |
| --- | ---: | ---: | ---: |
| JSON | 8,259 | 3,965 [1,827–4,972] | 3,593 [2,528–4,174] |
| MemoryPack | 8,221 | 2,594 [1,449–5,592] | 5,540 [5,456–5,811] |
| Plain contractless MessagePack | 8,260 | 3,676 [2,845–4,460] | 5,113 [4,415–5,492] |
| Contractless MessagePack/LZ4, original pool | 125 | 4,910 [3,568–5,452] | 4,553 [4,372–5,219] |
| Indexed MessagePack/LZ4, original pool | 114 | 5,666 [5,433–5,737] | 3,995 [1,029–5,078] |

Compression helped repetitive payloads; it slightly enlarged random-base64 MessagePack payloads and added CPU work. These three-process ranges contain substantial noise. Later pool comparisons belong to their own interleaved measurement window; do not compare their absolute rates to this table as a paired speedup.

## Large-message allocation fix

At 131,072 text characters, the original LZ4 scratch pool allocated **393,248 B per encode** in every original repetition. That matches the aligned allocation for a UTF-8 maximum-size buffer; MessagePack's default sequence pool has a smaller retained-array limit. Its public `WithPool` option allowed the runtime's shared array pool to retain that scratch storage.

Paired longer CPU and confirmed-broker measurements:

| 128 KiB text case | Original scratch pool | New RabbitMQ default |
| --- | ---: | ---: |
| Warm encode allocation, repeated or random | 393,248 B/message | **0 B/message** |
| Broker-process allocation, repeated | 789,518 B/message | 265,725 B/message |
| Broker-process allocation, random | 802,706 B/message | 267,626 B/message |
| Repeated broker throughput | 2,138 [451–2,148]/s | 2,834 [1,595–3,320]/s |
| Random broker throughput | 1,112 [1,049–1,147]/s | 1,235 [697–1,407]/s |

The broker allocation reduction was about two-thirds. Reconstructed strings/DTOs still allocate. Throughput ranges overlap, so this is a reliable allocation improvement with promising throughput rather than a stable throughput percentage.

Retention is the tradeoff: repeated-text single-encoder process live managed memory after collection was 1.59 → 2.34 MiB; the concurrent broker process was 9.30 → 13.12 MiB. These are whole-process snapshots with output buffers rooted, not exact pool attribution or peak memory. High-entropy broker snapshots varied in the opposite direction. The sequence-object cache holds twice the processor count; `ArrayPool<byte>.Shared` separately governs array retention/trimming and does not bound active serialization concurrency. Old/new compressed rows cross-read successfully, and 64 concurrent large-message operations retained independent contents.

## Incremental reading

The standalone harness compares:

1. `batch`: actual production single-query claim and complete owned batch.
2. `paired-full`: commit a thin ID claim, then fully materialize a token/ID-fenced payload SELECT.
3. `incremental`: the same committed ID claim and payload SELECT, yielding one pooled payload and awaiting its publication before advancing.

The paired full control separates iterator behavior from the extra query. Claim acquisition completes before any external publish; yielding from the production `UPDATE ... RETURNING` reader would lose that boundary. `ReadAsync` consumes a result stream, not one SQL round trip per row. All modes close their readers before batched token-fenced completion and check affected-row counts.

Each process uses batches of 100 deterministic random byte payloads, 10 warmup/20 measured cycles, one sequential publishing lane and the same completion-ID buffer. No producer serialization/compression is included. Both no-op and persistent confirmed RabbitMQ publishers are tested. Runtime-default pool retention and a fresh-child-only `DOTNET_SYSTEM_BUFFERS_SHAREDARRAYPOOL_MAXARRAYSPERPARTITION=256` control are included. No global runtime setting changed.

RabbitMQ results with retention 256, medians across three processes:

| Payload | Mode | Peak owned payload capacity | First publish ms | Reader scope ms | Process rate/s [range] | B/message |
| --- | --- | ---: | ---: | ---: | ---: | ---: |
| 8 KiB | Production batch | 800 KiB | 9.02 | 9.01 | 657 [220–662] | 2,688 |
| 8 KiB | Paired full | 800 KiB | 9.03 | 9.01 | 616 [529–651] | 2,697 |
| 8 KiB | Incremental | **8 KiB** | **4.50** | 173.19 | 526 [248–650] | 2,660 |
| 128 KiB | Production batch | 12.5 MiB | 30.47 | 30.46 | 414 [354–439] | 2,990 |
| 128 KiB | Paired full | 12.5 MiB | 32.18 | 32.16 | 329 [213–374] | 2,904 |
| 128 KiB | Incremental | **128 KiB** | **5.65** | 279.86 | 247 [231–499] | 2,650 |

Payload capacity fell **100×**. This excludes descriptors, retained idle pool buffers, Npgsql buffers and broker memory. Reader scope includes pool acquisition through reader/connection disposal; it is an occupancy proxy, not an exact database activity trace. First-publish/reader figures summarize per-process cycle medians; rate includes all measured elapsed time and its outliers.

The no-op control shows why `IAsyncEnumerable` does not inherently reduce allocation: at retention 256, production/paired/incremental allocation was 164/226/229 B/message for 8 KiB, and 276/335/375 B/message for 128 KiB. Its strongest benefits here are bounded payload ownership and earlier publication. Broker-mode allocation differences include asynchronous scheduling/client activity. Raw default-retention controls are also published.

The prototype has a 30-second cycle cancellation timeout, a two-minute lease and a conservative expiry guard. It has no renewal loop. A guard cannot protect a publish already in flight, and an open SELECT can contain rows selected before later ownership changes. Production adoption needs renewal of the complete claimed set, explicit payload lifetime/backpressure and capacity testing for readers held during broker waits. The production dispatcher remains unchanged. Compression already reduces retained payload size for repetitive messages, so combine these findings using actual stored byte sizes.

## Reproduction, builds and validation

Machine: Linux x64, four reported processors, .NET SDK 10.0.403/runtime 10.0.14, workstation GC. PostgreSQL 17.11 with actual library migrations and `fsync=on`, `synchronous_commit=on`; RabbitMQ 4.4.0 durable classic queues. Core packages: Npgsql 10.0.3, RabbitMQ.Client 7.2.2, MemoryPack 1.21.4 and MessagePack 3.1.12. These are warm-process/local-service experiments, not sustained-load, remote-network or power-loss tests. Independent units are fresh processes, not individual messages or cycles; three repetitions give weak tail estimates. All outliers are retained.

Parent commit was `eaf74a3eed2fc888bdc24ce73d7b65fc060e1dc2`, with measured source changes recorded in manifests. Loaded core DLL SHA-256 was `e88d9473613c4313233afc903e174bb14d9628b5b2c0b17a176aaee6d1ead0b0` in both rounds. Original/final MessagePack integration hashes were `08240b852d9e9cec5ae79a5ddacae9e7d033b7fd14394baf6db86ea1d7aa6d61` / `ca2c32923466dc99e217d4f17ad0a0a36e06e521932a2f3fc358a3abf7fe44ee`. Original/final codec harness hashes were `76dad5e9d49f7c8c13f889a49f55a55ffc6a5a36aa98296bae7d87575feaef05` / `90c960c0a455ee36a13d0738f3b8f33e401feb281693e052fb9c6c07936b30a2`. Streaming harness SHA-256 was `30db5e5ba38149ba4fc4ad8b51139882df0326433982a80ee1747ea7fe2e53a1`.

The codec [runner](../../benchmarks/Outbox.CodecComparison/run-comparison.py) records every sample, source/dependency hash, sample count, median and range. Use `--codecs contractless-lz4,contractless-lz4-pooled --chars 8192,131072 --minimum-ms 1000 --samples 3` for the pool CPU control, and `--mode broker` for its confirmed counterpart. The streaming runner defaults to the 72-process reader matrix. Build once before measuring; run the runners sequentially.

Reviewable CSVs are in [data](data/): `rabbitmq-codecs-*-2026-11-05.csv` and [incremental-reading-2026-11-05.csv](data/incremental-reading-2026-11-05.csv). Ignored raw logs/JSON/manifests, original source snapshot and compiled artifacts are under `artifacts/codec-streaming/`. Both final source-manifest checks passed.

Validation: the original 236-test regression run passed 234 cases; two Docker container-creation timeouts occurred during the cloud outage. Those two passed on retry. After the pool change, all 11 affected codec/broker cases passed, including three new large-message cases. This covers 239 unique cases across runs, not a single uninterrupted 239-case run. Six standalone reader correctness configurations passed before measurement, and every measured process also passed its checks for committed ownership, full identity/payloads, fencing, cancellation, disposal/reuse, failures, reclaim and expiry. Both benchmark builds passed. Final database state was 100 rows/100 processed/zero leases, and no broker queues remained.
