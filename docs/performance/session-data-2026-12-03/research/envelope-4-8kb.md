## Facts

**Scope and hosts.** Nothing in the repository was edited. Scratch work is in `/tmp/claude-0/-home-user-Outbox/92fc1ecb-ddb2-58f1-889e-d5f44bde65d8/scratchpad/research/mtenv/` (`Program.cs`, `mtenv.csproj`, `out/*.json`). Hosts differ per source and are named on every number below. "Lead" means one run or one noisy host. "Ranges overlap" means the arms are not separable.

### 1. MassTransit envelope size (measured here)

Measured on the cloud VM (Linux 6.18, .NET 10.0.15). I serialized with MassTransit 8.5.12 `SystemTextJsonMessageSerializer.Instance.GetMessageBody(MessageSendContext<T>)`. 8.5.12 is `MassTransitTestVersion` (`Directory.Packages.props:15`); the floor is 8.3.6. The message was an `OrderSubmitted` record with 9 scalar fields (3 Guids, strings, a decimal, a DateTimeOffset) plus a `Lines` list of `{sku, name, qty, price, lineId}`. The context had message id, correlation id, conversation id, source and destination addresses and an `MT-Activity-Id` header.

- **The stored row is the bare message, not the envelope.** `MassTransitOutboxPublisher` (`Princz.Outbox.Transport.MassTransit/Outbox/BackgroundService/MassTransitOutboxPublisher.cs:15-24`) deserializes `message.Content` with the outbox's `IOutboxSerializer`. It then calls `endpoint.Publish(payload, type, MessageIdPipe...)`, so the bus builds the envelope at publish time. Only the row id, correlation id and `MT-Activity-Id` are carried over (`:44-58`).
- **The wire-format route also stores the bare message.** `RabbitMqOutboxPublisher` with `.MassTransit<T>(...)` writes the envelope around the stored JSON at send time, in `MassTransitEnvelope.Write` (`Princz.Outbox/Interop/OutboxWireFormat.cs:70-125`). That route needs the row stored as plain JSON (`docs/guide.md:626-680`).
- **The default serializer is System.Text.Json** (`README.md:373`, `Princz.Outbox/Outbox/BackgroundService/OutboxServiceCollectionExtensions.cs:42-50`).
- **MassTransit's own envelope is indented JSON.** The overhead was 992 B (indented) or 807 B (compact) with an empty `messageType` array, so add about 40 B per URN. I built the context directly, so `messageType` was `[]`. A real bus adds `"urn:message:Ns:Type"`, roughly 40 B per URN, so about 1.0 KB indented in practice.
- **The envelope JSON is rewritten with indentation, so it grows faster than the payload.** The nested message is re-indented.

| Domain message (bare STJ, Web defaults) | Bare bytes | MT envelope on the wire, indented | Envelope / bare |
|---|---:|---:|---:|
| 0 lines (header fields only) | 274 | 1,260 | 4.6x |
| 5 lines | 844 | 2,164 | 2.6x |
| 20 lines | 2,549 | 4,859 | 1.9x |
| 40 lines | 4,806 | 8,437 | 1.8x |
| 80 lines | 9,360 | 15,631 | 1.7x |

- **Single-string payload variant.** Domain payload of 0, 1, 4 and 8 KB filler text in one `Notes` property gave an envelope of 1,293, 2,316, 5,389 and 9,485 B (compact 1,108, 2,131, 5,204, 9,300). The overhead is a constant 992 B there, because a flat string is not re-indented.
- **Library wire-format envelope (Route 1), computed from source, not measured.** It is compact. Fixed part is 14+36+`","messageType":`+URN array+`,"message":`+14+28+2 bytes. For one 36-character URN that is about 161 B, plus 19+36 B when a correlation id is stored (`OutboxWireFormat.cs:85-96`, `:94-98`).
- **What "4-8 KB" means for stored rows.** A 4-8 KB envelope on the wire corresponds to a stored row of about 2.5-4.8 KB bare. A 4-8 KB domain message is a stored row of about 4.8-9.4 KB. That spans PostgreSQL's TOAST threshold either way.

### 2. What PostgreSQL stores (measured here, PostgreSQL 17.11-alpine, default `pglz`, one value per row, `bytea`)

I loaded the same bare and envelope JSON files into `bytea` columns. Whether a value was out of line is confirmed by the count of distinct chunk ids in the TOAST relation (5 values).

| Value | Raw B | Stored B, pglz | Stored B, lz4 | Placement |
|---|---:|---:|---:|---|
| bare 5 lines | 844 | 848 | 848 | inline, uncompressed |
| bare 20 lines | 2,549 | 1,618 | 1,629 | inline, compressed |
| bare 40 lines | 4,806 | 2,757 | 2,806 | TOAST, compressed |
| bare 80 lines | 9,360 | 4,973 | 5,100 | TOAST, compressed |
| envelope 20 lines | 4,859 | 2,303 | 2,458 | TOAST |
| envelope 40 lines | 8,437 | 3,560 | 3,790 | TOAST |

- **Compression ratio is about 0.5-0.6 for this JSON, which has many Guids and prices.** Using `STORAGE EXTERNAL`, stored equals raw.
- **The cutover sits between 1,618 and 2,303 stored bytes.** `SHOW toast_tuple_target` fails because it is a per-table storage parameter. The repository docs give 2,032 B (`docs/performance/experiments-2026-11-10-e12.md:133`).
- **Prior findings agree.** A 4 KiB JSON test row stored at 1,324 B inline (E9 part C, `docs/performance/experiments-2026-11-08.md:298`). 16 KiB JSON was TOASTed at 4,212 B (`:291`).
- **Real 4-8 KB JSON stored rows will mostly be out of line.** My 4.8 KB bare message is already TOASTed, and E9/E12's "4 KiB JSON" arms were synthetic and compressible enough to stay inline. The measured E12 results for 4 KiB therefore describe the inline case. They apply to the 4.8 KB bare message only if its compressed form stays under about 2 KB.
- **No outbox-level run (WAL, drain) exists at 4.8 KB or 9.4 KB JSON.** E14's 3,072 B and 16,384 B cells are the nearest (see Facts, "Storage" below).

### 3. Storage and TOAST (E14, E9, E12)

- **`STORAGE EXTERNAL` and lz4 (E14).** Windows 11, 24 logical cores, WSL2 Docker, PostgreSQL 17.11, 3 rounds, rates noisy (`docs/performance/experiments-2026-11-11-e14.md:91-93`; the doc says the 512 B control cells show up to 1.8x host noise between identical arms, so rates there are not evidence).
  - JSON 3,072 B: extended stored 1,790 B inline. Dispatch WAL was 3,555 B/msg with MarkProcessed (the update rewrites the inline payload). External stored 3,139 B out of line, dispatch WAL 418 B, table 4,185 B/row against 2,050 (`:46-67`).
  - JSON 16,384 B: extended stored 7,975 B. Dispatch WAL was 421 B, because the payload is out of line and the update does not copy it. External doubled the table and insert WAL (18,036 against 8,891 B/msg).
  - Verdict (`:13-24`): leave the column as is. lz4 compressed JSON 1.90x against pglz 2.06x at 16 kB, and no throughput difference was resolvable.
  - The saving applies only to rows the save UPDATEs. With `DeleteMessage` there is no rewrite (`:3`).
- **`toast_tuple_target = 128` (E12 arm `L1-T`).** Writes 59% more WAL at 4 KiB JSON (5,237 against 3,290 B/msg), drains at 0.54x and ends 2.7x larger. Rejected (`experiments-2026-11-10-e12.md:23-31`, `:105`).
- **Split vs SingleTable (E12; Ryzen 9 9900X, Windows, PostgreSQL 17.11 Docker, 99 of 126 runs, `experiments-2026-11-10-e12.md:3-12`).**
  - WAL per message with MarkProcessed at 4 KiB JSON: `L1-U` 3,290 B, `S-U` 2,043 B (`:23-31`). That is 36% less ("Split recommended", `:96-97`).
  - At 4 KiB JSON, `S-U` drained 25,624 against 30,460 msg/s (0.84x) and claim p99 was 1.88 against 1.08 ms (`:52-55`).
  - At 64 KiB the gain is about 0% (0.995).
  - Split lost the default rule at profile M (22% below the 25% needed) (`:90-92`).
  - 8 KB was not measured for Split. I expect a smaller gain for TOASTed rows, because the TOASTed part is not copied by an update (`docs/storage-layouts.md:37`). That is inference, not a measurement.
- **E9 (`experiments-2026-11-08.md:273-308`).** MessagePack with LZ4 was stored larger than plain MessagePack after pglz (1,341 against 1,260 B, and 5,499 against 4,364 B).

### 4. Completion mode

- **Default in the working tree is `MarkProcessed`.** `NpgsqlOutboxStore.cs:123` (`private OutboxCompletion _completion = OutboxCompletion.MarkProcessed;`). The enum doc at `OutboxStorageLayout.cs:17-30` says "Default since 0.1.1". Those files are uncommitted (`git status` shows them modified).
- **Docs and README still say `DeleteMessage` is the default.** `README.md:122,226`, `docs/performance/options.md:132-149`, `docs/storage-layouts.md:71`.
- **8 KB (the one measured size in this range).** Complete lane, batch of 100, quiet KVM host, 2 vCPU AMD EPYC 9645, Linux 6.12, median of 10 rounds (`docs/performance/experiments-2026-11-12-pr10.md:50-64`): MarkProcessed 1.765 ms [1.450-2.080], `DeleteMessage` 2.635 ms [2.181-3.339] (1.5x slower), Split 1.517 ms [1.330-2.849] (ranges overlap with MarkProcessed). The payload content type of that 8 KB cell was not checked.
- **512 B in the same run.** `DeleteMessage` 1.067 ms against MarkProcessed 1.823 ms.
- **WAL (E12, SingleTable, Windows).** `DeleteMessage` writes 38-47% less than MarkProcessed at 256 B, 1 KiB, 4 KiB JSON and profile M, and about 7% more at 64 KiB (`experiments-2026-11-10-e12.md:23-31`, `:99`). 4 KiB JSON: 1,744 against 3,290 B/msg.
- **End to end at 8 KB.** `-p64-delete` 8,731 against `-p64` 9,826 msg/s (`pr10.md:65-66`).
- **`DeleteInline` has no numbers.** It deletes rows of at most 2,000 stored bytes and marks larger ones (`docs/performance/options.md:151`). It was meant to cover exactly this boundary.

### 5. Writer mode (`OutboxWriterMode`, `OutboxWriterMode.cs:4`)

- **Default `Array`.** `AddNpgsqlOutboxServices(... writerMode = OutboxWriterMode.Array ...)` at `NpgsqlOutboxServiceCollectionExtensions.cs:70-72`.
- **`docs/performance/results-2026-11-04.md:64-74`** (client with 2-core quota, "managed environment", batch 100, mean save ms at 8 KB): Compatibility (now `Batch`) 8.21, Prepared 8.64, Array 8.53, COPY 7.69 ("small margin"). At 512 B, Array 3.35 against Compatibility 4.89.
- **`docs/performance/comparison-2026-11-11.md:97-101`** (workstation, OS and CPU not recorded, so rates are a lead; allocation figures stand). 8,192 B, 100 messages per commit: Princz (Batch) 12,817 msg/s [10,709-13,602], PrinczCopy 10,475 [8,616-10,738], PrinczArray 9,576 [8,588-10,418]. Allocation per message: Batch 820 B, Copy 364 B, Array 72 B.
- **Windows 11-27 data.** `docs/performance/results-review-2026-12-02.md:76` cites 1.18-1.33x for Batch over Array at 8 KB; I did not re-verify that row.
- **One message per commit** (the common case): rates differ by at most 30% between the Princz rows (`comparison-2026-11-11.md:121-124`).
- **Linux check of Batch vs Array at 8 KB: not measured** (`results-review-2026-12-02.md:76`, item 50).

### 6. LZ4 (MessagePack package)

- **Default is plain MessagePack, LZ4 off.** `useLz4 = false` (`Princz.Outbox.Serialization.MessagePack/MessagePackOutboxSerializer.cs:224-238`). `DefaultLz4MinBytes = 1024` (`:34`), "Below this size LZ4 costs more CPU than it saves", with no data behind it (`results-review-2026-12-02.md:71`, item 45; `measurement-plan-2026-12-02.md:1062-1090`). The sweep at 256-4,096 chars (plan B20) has not been run.
- **Codec RabbitMQ sweep, 8 KiB, three processes, high noise** (`rabbitmq-codecs-streaming-2026-11-05.md:42-52`, Linux cloud per that page, ranges overlap):
  - Repeated text: plain MessagePack 3,676 [2,845-4,460] msg/s, LZ4 4,910 [3,568-5,452]; wire bytes 8,260 against 125.
  - Random base64: plain 5,113 [4,415-5,492], LZ4 4,553 [4,372-5,219].
- **`results-2026-11-04.md:76-78`** (concurrency 32, 8 KB): JSON 4,004, MemoryPack 4,275, plain MessagePack 4,003, MessagePack with LZ4 5,309 msg/s. High-entropy: plain 3,207, LZ4 2,438.
- **It does not apply to the MassTransit routes.** `MassTransitOutboxPublisher` can use any registered serializer, but the wire-format route requires plain JSON rows (`docs/guide.md:651-657`). For a MassTransit envelope shape you would normally keep JSON.

### 7. Read buffer, streaming reader, BatchSize, parallelism

- **Npgsql `Read Buffer Size`: not set by the library** (no `ReadBufferSize` in `Princz.Outbox.Persistence.Npgsql`). `docs/performance/not-measured-2026-11-12.md:61` says it is not measured. A comparison row `Princz-readbuffer` adds `Read Buffer Size=65536` "so an 8 KB payload fits one buffer" (`benchmarks/Outbox.Comparisons/OperationComparisons.cs:78,115`). The 11-27 result cited for it is a head-against-base allocation change on that row (34,422 to 24,910 B, `unmeasured-items-results-2026-11-27.md:401`), not an effect of the setting. I found no side-by-side of it against `Princz-plainsource` in the docs I read.
- **Streaming (incremental) reader.** Removed in `03021df` (`docs/performance/remaining-ideas.md:118`), owner decision O13 proposed to close it (`changes-status-2026-12-02.md:93`). Last measured on Linux cloud at 8 KiB: owned payload capacity 800 KiB to 8 KiB, but process rate 657 [220-662] to 526 [248-650] msg/s (ranges overlap), reader scope 9 ms to 173 ms (`rabbitmq-codecs-streaming-2026-11-05.md:78-91`). There is nothing to opt into.
- **`BatchSize` default 100** (`Princz.Outbox/Outbox/Options/OutboxOptions.cs:56`, max 1,000). `results-2026-11-04.md:60`: 16/64/100/256 at concurrency 4, "256 modestly increased throughput, with much longer operation latency". The payload size of that sweep is not stated in the lines I read. At 8 KiB a batch of 100 owns about 800 KiB of payload (`rabbitmq-codecs-streaming-2026-11-05.md:86`).
- **`PublishParallelism` default 16** (`OutboxOptions.cs:34`). E3 was measured at 512 B only, Windows workstation, local broker: 16 gave 10,897 against 5,436 msg/s at 4 (2.00x), and stall duplicates were 16 against 8 (`experiments-2026-11-08.md:89-100`). 4-8 KB is not measured for it. The 8 KB end-to-end rows in the pr10 run (`pr10.md:65-66,87-89`) are for p64 against the base, not a 4-to-16 comparison.
- **`ConcurrentBatches` default 1** (`OutboxOptions.cs:72`), capped at 16. Not measured at 4-8 KB.

### 8. Opt-in API, quoted from source

- **Completion:** `AddOutboxCompletion(this IServiceCollection services, OutboxCompletion completion)` (`NpgsqlOutboxServiceCollectionExtensions.cs:111`); values `MarkProcessed`, `DeleteMessage`, `DeleteInline` (`OutboxStorageLayout.cs:17-30`).
- **Writer mode:** `AddNpgsqlOutboxServices(this IServiceCollection services, NpgsqlDataSource dataSource, OutboxWriterMode writerMode = OutboxWriterMode.Array, NpgsqlDataSource? dispatchDataSource = null, OutboxDispatchConnections connections = OutboxDispatchConnections.Pooled)` (`:70-72`); modes `Array`, `Batch`, `Copy` (`OutboxWriterMode.cs:4`).
- **Storage layout:** `AddOutboxStorageLayout(this IServiceCollection services, OutboxStorageLayout layout)` (`:128`); `OutboxStorageLayout.SingleTable` (default) or `.Split` (`OutboxStorageLayout.cs:6-15`). Split also needs the `outbox-split.sql` schema (`docs/storage-layouts.md:8`).
- **LZ4:** `AddMessagePackOutboxSerializer(bool useLz4 = false, ..., int lz4MinBytes = MessagePackOutboxSerializer.DefaultLz4MinBytes, ...)` and `AddRabbitMqOutboxSerializer(...)` (`MessagePackOutboxSerializer.cs:224-238`).
- **Column storage:** `ALTER TABLE outbox.outbox_messages ALTER COLUMN content SET STORAGE EXTERNAL;` (`experiments-2026-11-11-e14.md:32`); lz4 compression is `ALTER ... SET COMPRESSION lz4` (E14 method, `:82`).
- **Read buffer:** connection-string key `Read Buffer Size=65536` on the dispatch data source (`OperationComparisons.cs:115`).
- **Batch and parallelism:** `services.Configure<OutboxOptions>(o => { o.BatchSize = ..; o.PublishParallelism = ..; o.ConcurrentBatches = ..; })` (`OutboxOptions.cs:34,56,72`).

## README draft

### Tuning for 4-8 KB messages

A typical MassTransit message is a domain record of a few hundred bytes to a few KB. The outbox stores only the bare message, serialized as plain JSON by default. MassTransit's own envelope is added at publish time and is not stored. In this library's measurements, a MassTransit JSON envelope around a 4.8 KB message is about 8.4 KB on the wire, because MassTransit indents the nested message. The stored row is the 4.8 KB bare message.

PostgreSQL puts a row on the TOAST path when its stored value passes about 2 KB. In a quick check on this repository's test image, a 2.5 KB message of order-line JSON compressed to 1.6 KB and stayed in the row. A 4.8 KB message compressed to 2.8 KB and went out of line, and a 9.4 KB message to 5.0 KB. That is why several settings behave differently around 4-8 KB.

| Setting | Default | What the measurements say at 4-8 KB | Change it when |
|---|---|---|---|
| `OutboxCompletion` | `MarkProcessed` | 8 KB, batch of 100: MarkProcessed 1.77 ms, `DeleteMessage` 2.64 ms (quiet 2 vCPU Linux KVM, one run set). `DeleteMessage` writes 38-47% less WAL at 4 KiB JSON (Windows workstation). `DeleteInline` is not measured. | History is not needed and rows stay under about 2 KB stored: `DeleteMessage`. |
| `OutboxWriterMode` | `Array` | 8 KB, 100 per commit: Batch 12,817, Copy 10,475, Array 9,576 msg/s (workstation, OS not recorded, lead). Batch allocates 820 B per message against 72 B for Array. One message per commit: within 30%. | Bulk saves of about 100 messages of 8 KB: `Batch`. Measure on your host. |
| LZ4 (`useLz4`) | off | At 8 KiB, ranges overlap with plain MessagePack. Stored after PostgreSQL's own compression, MessagePack with LZ4 was larger than plain. `lz4MinBytes = 1024` is not swept. | Only with MessagePack and compressible bodies. Not for a MassTransit wire-format route, which needs JSON rows. |
| Column `STORAGE EXTERNAL` | `EXTENDED` | Only helps rows whose compressed size is 2-4 KB and that the save rewrites. Above that the payload is already out of line. At 3 KB it cut dispatch WAL from 3,555 to 418 B per message and doubled the table. | `MarkProcessed`, WAL volume matters, stored size 2-4 KB. |
| `OutboxStorageLayout.Split` | `SingleTable` | At 4 KiB compressible JSON: 36% less WAL (2,043 against 3,290 B/msg) but 0.84x drain and 1.88 against 1.08 ms claim p99. About 0% at 64 KiB. 8 KB not measured. | `MarkProcessed`, rows that stay inline (about 1-4 KiB stored), WAL is your limit. |
| `BatchSize` | 100 | 256 was modestly faster with much longer latency at 512 B and 8 KB (cloud VM, 2023-11-04 sweep; sizes not split in the text). A batch of 100 at 8 KiB is about 800 KiB. | Rarely. |
| `PublishParallelism` / `ConcurrentBatches` | 16 / 1 | Measured only at 512 B. Duplicates after a broker stall grow with the value. | See the options page. |
| Npgsql `Read Buffer Size` | Npgsql default | Not measured. A larger value lets an 8 KB row fit one buffer. | Experiment on your host. |

Opt in:

```csharp
// 8 KB rows, History not needed: delete instead of mark
services.AddOutboxCompletion(OutboxCompletion.DeleteMessage);

// Bulk saves of ~100 messages of 8 KB
services.AddNpgsqlOutboxServices(dataSource, writerMode: OutboxWriterMode.Batch);

// Keep payloads out of the row rewrite (MarkProcessed)
services.AddOutboxStorageLayout(OutboxStorageLayout.Split); // needs outbox-split.sql

// MessagePack only: compress bodies of 1 KB and up
services.AddMessagePackOutboxSerializer(useLz4: true, lz4MinBytes: 1024);
```

```sql
ALTER TABLE outbox.outbox_messages ALTER COLUMN content SET STORAGE EXTERNAL; -- 2-4 KB compressed rows, MarkProcessed only
```

Risks: `DeleteMessage` leaves no history and is slower at 8 KB; Split writes two rows and was slower to drain at 4 KiB; EXTERNAL doubles the table for compressible payloads; Batch allocates more.

## Default recommendation

- **Keep the defaults for 4-8 KB.** The current working-tree defaults (Array writer, MarkProcessed, SingleTable, plain serialization, no LZ4, BatchSize 100, parallelism 16) are the ones that did best or tied at 8 KB in the measurements that exist. No size-dependent setting has a measured win large enough to flip a default.
- **Completion: keep `MarkProcessed`.** It is at `NpgsqlOutboxStore.cs:123` and in `OutboxStorageLayout.cs:17-30` in the uncommitted working tree. Docs still to change: `README.md:122,226`, `docs/performance/options.md:132-149`, `docs/storage-layouts.md:71`, the E4 status line in `experiments-2026-11-08.md:12`. 8 KB favours MarkProcessed (1.765 against 2.635 ms), and a 4.8 KB bare message already crosses the TOAST threshold. At 4 KiB JSON that stays inline, `DeleteMessage` is cheaper in WAL, so say so in the README as an opt-in.
- **Writer: keep `Array`** (`NpgsqlOutboxServiceCollectionExtensions.cs:72`). The 8 KB Batch advantage is a lead (workstation OS not recorded, one 2-core cloud sweep shows COPY ahead by a small margin, Windows 1.18-1.33x not re-verified), and Batch costs 820 B per message against 72 B. Run the Linux check from `results-review-2026-12-02.md:76` before changing anything.
- **LZ4: keep off.** Cite `MessagePackOutboxSerializer.cs:34`; MassTransit wire-format rows must be JSON anyway.
- **STORAGE / TOAST: no change** (E14). Add the sentence that for 4-8 KB JSON the payload is out of line, so a MarkProcessed update does not rewrite it (about 420 B per update at 16 KB, E14).
- **Split: keep `SingleTable`.** Evidence at 4-8 KB is E12 4 KiB JSON only (inline) and nothing at 8 KB; it also failed its own default rule at profile M.
- **Not measured, run before touching defaults:** a 4.8 KB and 9.4 KB JSON-row run of E12 and E4 (`measurement-plan-2026-12-02.md:206-219`, `A1`, with `--payloads 512,2048,8192,65536`); `DeleteInline` at 4-8 KB; Npgsql `Read Buffer Size` side by side; `lz4MinBytes` sweep (plan B20); E3 parallelism at 4-8 KB.
- **For the 4-8 KB target, add a harness cell with realistic envelope-sized JSON.** The existing cells use synthetic payloads: E12's "4 KiB JSON" compresses to 1.3 KB and stays inline, unlike the 4.8 KB bare message I measured (2.7 KB stored, TOASTed). That is the likeliest place for the E12 result and a real MassTransit workload to disagree.

Memory: nothing from the stored notes was used in this report.