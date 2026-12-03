## Facts

Host key (the numbers come from different machines and are not comparable across rows):
- H-WIN: Windows 11 workstation, 24 logical cores, .NET 10.0.10, workstation GC, Docker Desktop/WSL2, PG 17.11 (docs/performance/experiments-2026-11-11-e14.md:90; benchmarks/Outbox.PayloadCodecs/results/sizes.md:3).
- H-VM: managed cloud VM, AMD EPYC 9V74, 2-core client cgroup quota, Debian 13, .NET runtime 10.0.14, shared with PG and RabbitMQ containers (docs/performance/results-2026-11-04.md:122).
- H-LIN4: Linux x64, 4 processors, workstation GC, RabbitMQ 4.4.0 durable classic queue (docs/performance/rabbitmq-codecs-streaming-2026-11-05.md:101).
- No measurement here is on production-like Linux with server GC on a quiet host. No bare-metal or quiet-KVM compression run exists.
- Message size: nothing is measured at exactly 4-8 KB with a real MassTransit envelope. The nearest cells are 512 B, 3,072 B (E14), 8,192 chars (codec benchmark) and 16,384 B (E14). Not measured: real MassTransit-envelope payloads.

### MessagePack LZ4 (Lz4BlockArray)
- Plain MessagePack is the default. LZ4 is opt-in via `useLz4: true`, applied per payload only if the serialized body is >= `lz4MinBytes`. Default threshold: `DefaultLz4MinBytes = 1024` (Princz.Outbox.Serialization.MessagePack/MessagePackOutboxSerializer.cs:34). Constructor `MessagePackOutboxSerializer(bool useLz4 = false, IOutboxSerializer? legacySerializer = null, MessagePackSerializerOptions? options = null, int lz4MinBytes = DefaultLz4MinBytes, MessagePackOutboxResolver resolver = Standard)` is at :52-54. The threshold check is in `WriteBody` at :175. Encoding value `MessagePackLz4BlockArray = 1` (Princz.Outbox.Abstractions/Serialization/OutboxContentFormat.cs:23); wire header `x-msgpack-lz4blockarray` (:39).
- The 1,024 B threshold has NOT been measured. The code comment at MessagePackOutboxSerializer.cs:33 asserts "LZ4 costs more CPU" without data (release-notes.md:236-237; measurement-plan-2026-12-02.md B20 at :1062 is the planned sweep, not run).
- The default was changed from LZ4 to plain in commit 21d0b89 (release-notes.md:~233-240). The decision rested on a single 8 KB high-entropy cell with overlapping ranges.
- Rows written with LZ4 stay readable after the default change: `content_encoding` selects the decoder (release-notes.md:240; MessagePackOutboxSerializer.cs:198-209).

Wire, stored and CPU numbers (all codec-only micro runs, 3 samples each, `docs/performance/data/rabbitmq-codecs-micro-v1-2026-11-05.csv`, H-LIN4). These are lead-only: 3 samples with wide min/max.

| Chars | Entropy | Plain MP payload B | LZ4 payload B | Plain encode ns (median) | LZ4 encode ns | LZ4 decode ns |
|---|---|---:|---:|---:|---:|---:|
| 512 | repeated `x` | 580 | 87 (contractless-lz4, lz4MinBytes 0) | 991 | 3,298 | 3,787 |
| 512 | random base64 | 580 | 596 (larger than plain) | 711 | 7,033 | 2,475 |
| 8,192 | repeated | ~8.2 KB (8,260 on wire, streaming:44-46) | 125 | not in the rows I read | 15,798 | 40,337 |
| 8,192 | random base64 | ~8.2 KB | 8,313 (larger than plain) | not in the rows I read | 16,355 | 20,036 |

- 512 B LZ4 arms compress at any size (`lz4MinBytes: 0`) in this benchmark (release-notes.md:204-205), so these 512 B cells show the cost the 1,024 threshold avoids. Encode is roughly 3x (repeated) and 10x (random) slower than plain at 512 B.
- Plain contractless MessagePack encode for 8 KiB repeated text: 0.44 us [0.44-0.59]; JSON 1.87 us [1.29-2.96]; MemoryPack 0.31 us (rabbitmq-codecs-streaming-2026-11-05.md:31-34, H-LIN4). The LZ4 8 KB encode above is 15.8 us (first CSV, pooled-micro rerun shows 2.2 us encode for contractless-lz4 8192 repeated in `rabbitmq-codecs-pool-micro-v2-2026-11-05.csv` row 2, so LZ4 encode cost varies several-fold between runs: lead only).
- 131,072 chars: the original LZ4 scratch pool allocated 393,248 B per encode; the RabbitMQ default reduced it to 0 B (streaming.md:54-60).

End-to-end RabbitMQ/PG throughput by codec (msg/s; ranges overlap in places; H-VM and H-LIN4 are different experiments):
- 8 KB repeated text, codec-only sweep, concurrency 32: JSON 4,004, MemoryPack 4,275, plain MP 4,003, MP/LZ4 5,309 (results-2026-11-04.md:76, H-VM).
- 8 KB high-entropy base64, same sweep: JSON 2,298, MemoryPack 2,892, plain MP 3,207, MP/LZ4 2,438 (results-2026-11-04.md:78, H-VM). LZ4 was 24% slower than plain.
- Confirmed-broker 8 KiB, three fresh processes each, median [range] (streaming.md:44-48, H-LIN4): repeated: plain MP 3,676 [2,845-4,460], LZ4 4,910 [3,568-5,452], ranges overlap. Random base64: plain MP 5,113 [4,415-5,492], LZ4 4,553 [4,372-5,219], ranges overlap. A different indexed-LZ4 arm: 5,666 repeated, 3,995 [1,029-5,078] random. Wire bytes repeated: 8,260 plain vs 125/114 LZ4 (streaming.md:44-48).
- Combined pipeline, repetitive 8 KB, four cycles: Compatibility + MP/LZ4 6,589 vs JSON baseline; committed-memory + MP/LZ4 8,580 (results-2026-11-04.md:30-31, H-VM). Most of that gain is intentionally repetitive text, and it conflates codec and pipeline changes (:36).
- High-entropy 8 KB, committed memory: JSON 2,825 vs MP/LZ4 3,241 (+15%), vs +67% for repetitive (results-2026-11-04.md:45-48). This does not isolate LZ4 (:48).
- Quorum queue 8 KB: committed-memory JSON 3,930 vs MP/LZ4 6,612 msg/s (results-2026-11-04.md:87-88, repeated text, one-node quorum).
- With repetitive JSON the PG stored column was already about 205 B (pglz) while the wire carried 8,260 B; MP/LZ4 gave about 136 wire and 140 stored bytes. Benefit includes reduced DB transfer, broker transfer and decode, not a disk-read bottleneck (results-2026-11-04.md:107).

### Zstd (Princz.Outbox.Compression.Zstd)
- `ZstdDictionaryOutboxSerializer` wraps a plain inner serializer: zstd level 3 with a trained dictionary, `content_encoding = 2` (`OutboxContentEncoding.ZstdDictionary`, `x-zstd-dictionary`) (Princz.Outbox.Compression.Zstd/README.md:5-12; OutboxContentFormat.cs:25,40). Constructor at ZstdDictionaryOutboxSerializer.cs:39; `ZstdOutboxDictionaries.Train(...)` at :235 and :239 (`DefaultMaxBytes = 112_640` at :231); `AddZstdDictionaryOutboxSerializer(this IServiceCollection, IOutboxSerializer inner, byte[] currentDictionary, IEnumerable<byte[]>? previousDictionaries = null)` at :272. Inner serializer must not compress; `useLz4` must be off (README:12).
- Stored-size results (bytes, mean of 2,000 messages per set, H-WIN; sizes only, no encode/decode time; benchmarks/Outbox.PayloadCodecs/results/sizes.md, docs/performance/experiments-2026-11-10-e12.md:119-135). Share is of System.Text.Json:
  - Small (S1 STJ 268 B): MP native + Zstd3 dict 69 (26%); MP standard + Zstd3 dict 75 (28%); MP native plain 94; Zstd3 without dict 103 B (worse than uncompressed).
  - Medium (S1 2,067 B): MP native + dict 350 (17%); MP standard + dict 377 (18%); MP native plain 1,234 (60%); MP standard plain 1,216 (59%).
  - Large (S1 5,650 B): MP native + dict 953 (17%); MP standard + dict 1,051 (19%); MP native plain 3,696 (65%); MP standard plain 3,576 (63%); MemoryPack + dict 1,023 (18%).
  - Mix (60/30/10): MP native + dict 247 (18%); MP standard + dict 269 (20%); plain MP 797-804 (59-60%). Without dictionary Mix roughly doubles stored size vs dict (497 vs 247 B).
  - With a dictionary no message in any set exceeds the 2,032 B TOAST threshold; plain JSON exceeds it for 31% of Mix and MessagePack/MemoryPack for 10% (e12.md:133-135).
  - The Medium and Large sets are synthetic, with mean sizes 2,067 and 5,650 B for JSON, and Large's mean is the only size in the owner's 4-8 KB band. The trained dictionary is trained on the same distribution as the test messages (different indices), so real ratios on production data are likely lower. Compression ratios for dictionary-compressed repetitive synthetic data are lead-only.
- Not measured: Zstd encode/decode CPU, throughput, dictionary memory (each pooled Compressor loads its own dictionary copy; remaining-ideas.md:99), high-entropy behavior.

### PostgreSQL column compression and storage (E14, H-WIN, 3 rounds, rates not rankable)
Source: docs/performance/experiments-2026-11-11-e14.md rows :50-67; harness benchmarks/Experiments/e14-payload-storage. Measured 2026-11-11 before the package split; not rerun. 32 producers, 3 msg/commit, `default_toast_compression=pglz`, PG 17.11, `fsync`, `synchronous_commit` and `full_page_writes` on. Dispatch used MarkProcessed (the update rewrites an inline payload).

| Kind | Raw B | Setting | Write WAL B/msg | Dispatch WAL B/msg | Stored B | Table B/row |
|---|---:|---|---:|---:|---:|---:|
| json | 512 | extended / lz4 / external | 874 / 874 / 874 | 1,248 / 1,249 / 1,251 | 604 | 684 |
| json | 3,072 (raw 3,139) | extended (pglz) | 2,063 | 3,555 | 1,790 | 2,050 |
| json | 3,072 | lz4 | 2,168 | 3,717 | 1,894 | 2,052 |
| json | 3,072 | external | 3,705 | 418 | 3,139 | 4,185 |
| json | 16,384 (raw 16,458) | extended | 8,891 | 421 | 7,975 | 8,923 |
| json | 16,384 | lz4 | 9,684 | 420 | 8,658 | 9,854 |
| json | 16,384 | external | 18,036 | 417 | 16,458 | 18,547 |
| random base64 | 3,072 | extended / lz4 / external | 3,871 / 3,770 / 3,867 | 419 / 419 / 417 | 3,299 / 3,202 / 3,299 | 4,184 |
| random base64 | 16,384 | extended / lz4 / external | 19,231 / 18,579 / 19,243 | 417 / 420 / 417 | 17,651 / 16,991 / 17,651 | 18,795 / 18,698 / 18,811 |

- No CPU numbers per setting exist (E14 :88 says compression CPU was not isolated). Throughput medians with ranges up to 4x apart on identical 512 B rows (e14.md:73-75), so no rate is evidence either way.
- No 4-8 KB cell was run: the nearest are 3,072 and 16,384. 8 KB JSON is therefore not measured in E14.
- pglz vs lz4 JSON ratio: lz4 1.90x vs pglz 2.06x at 16 kB (e14.md:20-21; stored 8,658 vs 7,975).
- Key mechanism: PG compresses only above about 2 KB and keeps the compressed form only if it saves at least 25% (sizes.md:350). A JSON payload of about 3 kB compresses under 2 kB, so EXTENDED keeps it inline; MarkProcessed then rewrites it (3,555 B dispatch WAL). EXTERNAL moves it out of line and dispatch WAL becomes 418 B: 27% less total lifetime WAL (4,123 vs 5,618 B) for a table 2x as large (e14.md:26-30).
- Bytes written by EXTERNAL for compressible data: write WAL +80% at 3 kB, +103% at 16 kB, table 2x (rows above).
- Since 2026-12-02 the default completion is `DeleteMessage` (processed row is deleted, not rewritten), which removes the dispatch-update benefit of EXTERNAL (e14.md:3). It still applies to MarkProcessed, DeleteInline rows above 2,000 stored bytes, and retries. Under the Split layout the payload is never rewritten, so the question does not arise (e14.md:34).
- TOAST on a 2,000-row Mix table (sizes.md:348-360, H-WIN): STJ pglz avg pg_column_size 1,084 (10.2% compressed) vs lz4 988 (33.2% compressed), heap 704,512 vs 2,097,152, TOAST 1,802,240 vs 819,200 bytes. MessagePack and MemoryPack columns: pglz and lz4 gave essentially identical sizes (704/697, 758/770).
- E14 verdict: leave column storage as is; neither EXTERNAL nor lz4 is a better default (e14.md:15-24). `docs/storage-layouts.md:33` says lz4 is documented as an option only where it wins at least 10% WAL or drain throughput without raising claim p99 by more than 10%; it did not. The E12 Split-layout lz4 arm is "pending" (storage-layouts.md:137).
- PG lz4 availability: `ALTER TABLE ... SET COMPRESSION lz4` needs PostgreSQL 14+ built with lz4; E14 ran it on 17.11 Docker.
- `wal_compression`, PostgreSQL 18 data-checksum effects: not measured (not-measured-2026-11-12.md:55).

### Not measured (say so in the README)
- Real MassTransit-envelope payloads at 4-8 KB, any codec.
- `lz4MinBytes` at any value other than 0 vs 1,024 default; no sweep (measurement-plan B20).
- LZ4 and Zstd CPU on server GC and a quiet Linux host; the Zstd encode and decode time.
- Zstd on high-entropy data; Zstd without a trained dictionary beyond sizes (103 vs 94 B at Small).
- PG lz4 at 4-8 KB; EXTERNAL at 8 KB.
- WAL volume with MessagePack LZ4 or Zstd on the column itself (these produce already-compressed bytes, so PG sees high-entropy data; E14 "random" rows are the stand-in: all three settings store the same bytes, e14.md:21-23).

## README draft

### Payload compression

By default the outbox stores plain MessagePack or JSON, and PostgreSQL's own TOAST compression (pglz) is the only compression that runs, and only on rows above about 2 KB. Three optional layers can shrink the stored and sent bytes. They sit at different places and have different trade-offs.

| Layer | Where it runs | Default | Gain | Cost |
|---|---|---|---|---|
| MessagePack LZ4 (`useLz4: true`) | in the app, before insert | off | repetitive text 8,260 B -> about 125 B on the wire and in the column | CPU, none or negative for high-entropy data |
| Zstd + trained dictionary (`Princz.Outbox.Compression.Zstd`) | in the app, before insert | off | 17-28% of JSON size on the synthetic sets, including small messages | dictionary files to version and ship to every consumer; CPU not measured |
| PostgreSQL column compression (`pglz` default, `lz4` option) | in the server, rows above about 2 KB | pglz on | about 2x on JSON | little: lz4 did no better than pglz |

What to expect by message size (each number has its host and file in the facts above, so treat these as leads):

| Payload | LZ4 (repetitive text) | LZ4 (random base64) | Zstd + dictionary (synthetic set, stored size) | PG column (JSON, E14) |
|---|---|---|---|---|
| 512 B | 580 -> 87 B, encode 3.3 us vs 1.0 us plain (H-LIN4 micro) | 580 -> 596 B (bigger), encode 7.0 us vs 0.7 us | Small set: 69-75 B vs 94-134 B plain, 26-28% of JSON (H-WIN) | all settings store identical rows below 2 kB |
| 1-4 KB | not measured | not measured | Medium set (mean 1,216 B plain MP): 350-377 B, 17-18% of JSON | 3 kB JSON: pglz stores 1,790 B inline, lz4 1,894, external 3,139 |
| 8 KB | 8.2 KB -> 125 B; encode 15.8 us; 5,309 vs 4,003 msg/s end to end (H-VM) | 8,313 B; 2,438 vs 3,207 msg/s plain (H-VM); 4,553 vs 5,113 (H-LIN4), ranges overlap | Large set (mean 3,576 B plain MP): 953-1,051 B, 17-19% of JSON | 8 KB JSON: not measured |
| 128 KB | encode 146-160 us, allocation 0 B/message with the RabbitMQ default pool (H-LIN4) | 131,664 B (no gain) | not measured | not measured |

Drawbacks and risks:
- LZ4 adds encode and decode CPU. On random or already compressed data it makes the body slightly larger and was slower in the 8 KB comparison (3,207 vs 2,438 msg/s, H-VM), though the second confirmed-broker run overlapped (H-LIN4).
- The gains on repetitive text are real but the test text was intentionally repetitive; your JSON envelope will sit between the two extremes. Measure your own payloads.
- Zstd needs a trained dictionary shipped with the app, versioned, and registered in every producer, dispatcher and consumer. An unregistered dictionary id throws `InvalidDataException`. Without a dictionary Zstd does not shrink small messages (103 B vs 94 B plain at Small).
- A direct RabbitMQ consumer must understand `x-msgpack-lz4blockarray` or `x-zstd-dictionary`. With `MassTransitOutboxPublisher` the dispatcher decodes the row and MassTransit sends its normal envelope, so consumers need nothing.
- Once the payload is compressed, the PG column sees high-entropy bytes. EXTERNAL then does nothing useful.
- Rows stay readable after you switch the setting: each row records its own `content_encoding`.

When to use:
- LZ4: repetitive text bodies of 1 KB or more, direct RabbitMQ publishing, and a quick opt-in without extra files.
- Zstd + dictionary: event streams with a stable schema where bytes on disk or the wire matter, and you are willing to operate dictionary files.
- PG `STORAGE EXTERNAL`: only if you keep `MarkProcessed` and your compressible payloads sit in the 2-4 kB band (see below). Not needed with the default `DeleteMessage`.
- PG `lz4`: no measured benefit; not recommended.

Opt in:

```csharp
// MessagePack with LZ4 (threshold 1024 bytes by default)
services.AddMessagePackOutboxSerializer(useLz4: true);                  // Princz.Outbox.Serialization.MessagePack
services.AddMessagePackOutboxSerializer(useLz4: true, lz4MinBytes: 2048); // raise the threshold
// direct RabbitMQ helper
services.AddRabbitMqOutboxSerializer(useLz4: true);
```

```csharp
// Zstd level 3 with a trained dictionary (Princz.Outbox.Compression.Zstd)
var inner = new MessagePackOutboxSerializer();                // plain, no useLz4
byte[] dict = ZstdOutboxDictionaries.Train(inner, sampleEvents); // a few thousand real events, offline
File.WriteAllBytes("outbox-v1.zdict", dict);
services.AddZstdDictionaryOutboxSerializer(inner, File.ReadAllBytes("outbox-v1.zdict"));
// rotate: new file current, old file previous
services.AddZstdDictionaryOutboxSerializer(inner, current, [previous]);
```

```sql
-- PostgreSQL (affects rows written afterwards)
ALTER TABLE outbox.outbox_messages ALTER COLUMN content SET STORAGE EXTERNAL;            -- no server compression, out of line
ALTER TABLE outbox.outbox_messages ALTER COLUMN content SET COMPRESSION lz4;             -- PG 14+ built with lz4
```

Note: `STORAGE EXTERNAL` at 3 kB JSON cut MarkProcessed dispatch WAL from 3,555 to 418 B per message (27% less over the message's life) at the price of 2x write WAL and a 2x table (E14, H-WIN). It does nothing for payloads under 2 kB or for payloads your app already compressed. With the default `DeleteMessage` completion the processed row is deleted, so the saving does not apply.

## Default recommendation

Keep both defaults for 4-8 KB messages:
1. Keep plain MessagePack as the default (`useLz4 = false`). Evidence does not support turning LZ4 on for everyone: the only high-entropy 8 KB cell favored plain by 24% (results-2026-11-04.md:78) and the second run overlapped (streaming.md:44-47). Gains exist only for repetitive text. A MassTransit JSON envelope carries a message body and a few headers, so it likely sits in the middle: not measured. No code change is justified until the B20 sweep (measurement-plan-2026-12-02.md:1062) runs on a quiet Linux host with server GC.
2. If LZ4 is later made default, the threshold should be above the owner's lower bound: today `DefaultLz4MinBytes = 1024` (MessagePackOutboxSerializer.cs:34), which would compress most 4-8 KB bodies. Changing the defaults would touch `useLz4 = false` at MessagePackOutboxSerializer.cs:52 and :73, and the extension methods at :225 and :234. Don't make that change yet.
3. Keep PostgreSQL storage as is (E14 verdict, e14.md:15-24). With the default `DeleteMessage` completion, `STORAGE EXTERNAL` has no lifetime-WAL benefit; with `MarkProcessed` it helps only 2-4 kB compressible JSON, and 8 KB JSON is not measured. Do not add `SET COMPRESSION lz4`; it was not better than pglz.
4. Zstd stays opt-in: it needs dictionary operations that a library default cannot hide. Its size savings (17-19% of JSON at the Large set, mean 3,576 B plain MP) are the strongest of the three, but CPU is not measured, so recommend it in docs only for teams that can version dictionaries.
5. Doc follow-up: results review lists item 45 ("Measure the 1,024-byte LZ4 threshold or say it is not measured"); the README text above says not measured. Release-notes.md:238-239 cite results-2026-11-04.md:70 and :72 for the 8 KB numbers, but the rows are at :76 and :78 in the current file.