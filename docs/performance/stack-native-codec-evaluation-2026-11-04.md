# Stack storage, native allocators and library evaluation — 2026-11-04

Evaluation on the PR #4 working tree, branch `codex/performance-options`, based on `8b9207c`. The goal is less allocation and higher throughput while preserving durable business/outbox commits, fenced recovery and confirmed publication. Uploaded research and upstream claims were treated as evidence to check, not instructions to execute.

**The clearest result is to reuse owners and buffers before changing allocators.** Every allocator reached zero steady-state managed allocation when its owner was retained, including ArrayPool. Native allocation did not establish a consistent speed advantage, and real asynchronous transport still allocated substantial managed memory. InlineArray frequently enlarged managed owners or suspended/captured state. Nino did not demonstrate an allocation advantage over existing binary codecs.

This evaluation adds isolated probes and documentation. It adds no production dependency, allocator override, serialization format or environment default. The previous dispatcher simplifications remain in the working tree; their [222-test validation and allocation measurements](simplification-results-2026-11-04.md) are separate. At the original evaluation baseline, all 98 production/tuning source hashes and the compiled core DLL matched that earlier baseline; its full production suite was not rerun for this evaluation. The subsequent [JSON writer reuse work](json-writer-reuse-2026-11-04.md) changes the production serializer and has separate validation. The corrected native I/O rerun below uses an immutable copy of the earlier core DLL, not that changed build; dispatcher and publisher sources still match the earlier baseline.

## Decisions

| Candidate | What was actually evaluated | Decision for the current outbox |
|---|---|---|
| `stackalloc` | Compiler/lifetime checks and synchronous Guid scratch | Use only for bounded synchronous unmanaged scratch; no useful direct replacement for current async completion buffers |
| `InlineArray` | Descriptor owners, suspended state machines and real Parallel.ForAsync captures | Keep warmed pooled arrays; fixed capacity inside a retained owner can be reconsidered for a demonstrated hotspot |
| [Microsoft mimalloc](https://github.com/microsoft/mimalloc) | Native build, upstream API tests, cross-thread smoke, buffer measurements, real async SQL/broker I/O | Compatible through an explicit owner, but no demonstrated reason to add it |
| [Microsoft snmalloc](https://github.com/microsoft/snmalloc) | Isolated prefixed native build, cross-thread smoke, buffer measurements, real async SQL/broker I/O | Same; GCC/Linux-only trial is not a scaling or platform ranking |
| [TerraFX.Interop.Mimalloc](https://github.com/terrafx/terrafx.interop.mimalloc) | Actual managed port built from source, cross-thread smoke and buffer measurements | Distinguish its old managed port from current native mimalloc; no demonstrated win |
| [XenoAtom.Allocators](https://github.com/XenoAtom/XenoAtom.Allocators) | Actual package, caller-backed TLSF chunks, cross-thread smoke and buffer measurements | Adds token/chunk/thread-safety responsibilities; no demonstrated win over reusable ArrayPool owners |
| [Nino](https://github.com/JasonXuDeveloper/Nino) | Stable/prerelease real packages, runtime-type adapters, round trips, allocations and diagnostic timing | Keep existing codecs; foreign-writer copying and migration costs need a concrete application benefit |
| [FastEnum](https://github.com/xin9le/FastEnum) | Exact package/source and actual Outbox enum call-site review | No applicable hot path; do not add it for performance |
| [TurboMqtt](https://github.com/petabridge/TurboMqtt) | Published package, pinned source and six real-broker protocol checks | Optional MQTT transport would be a separate feature and delivery contract; no core performance dependency |

## Stackalloc and InlineArray

The actual `OutboxLeasedMessage` is 40 B on this runtime and contains a managed reference through ReadOnlyMemory<byte>. Outcome storage is 16 B and also contains references. `stackalloc OutboxLeasedMessage[...]` is rejected with CS0208. A Span<Guid> used across await is rejected with CS4007. Managed InlineArray storage can survive suspension and forced full GC, but then lives inside managed state rather than automatically on the stack.

New Linux/.NET 10.0.14 measurements, excluding prebuilt payloads:

| Metadata operation | Managed allocation |
|---|---:|
| Fresh owner, warmed pooled descriptor array | ~32 B/batch |
| Fresh exact 100-descriptor array and owner | 4,056 B/batch |
| Fresh InlineArray capacity-100 owner, even for one descriptor | 4,024 B/batch |
| Reused exact-array or inline owner | ~0 B/batch after warmup |
| Forced async, 32 pending: separate pooled owner | ~185 B/call |
| Forced async, 32 pending: inline local hoisted across await | ~3,896 B/call |
| Captured outcomes with real Parallel.ForAsync: pooled array | ~568 B/batch |
| Captured outcomes with real Parallel.ForAsync: inline outcomes | ~2,160 B/batch |

At one pending operation the native pooled async builder made the inline model about 30 B cheaper; that did not survive the 32-pending case. Pool capacity and concurrency matter. Capturing 100 inline outcomes adds about 1,592 B to the display class compared with an array reference.

Synchronous bounded Guid stack scratch and warmed ArrayPool scratch both allocated approximately zero. Stack scratch can avoid rent/return work, but CompleteAsync takes ReadOnlyMemory<Guid> and awaits I/O. Introducing a copy solely to permit stackalloc has no demonstrated benefit. Never copy reference-bearing descriptors into unmanaged memory: their references must remain GC-tracked.

[Source, raw allocation samples, compiler cases and lifetime checks](../../artifacts/next-ideas/stack-inline/README.md). These are metadata probes, not payload or application throughput results. Historical Windows Outbox.Buffers results were not reused as new Linux evidence.

## Native allocators: actual builds and tests

| Implementation | Pin/version | Tested integration |
|---|---|---|
| Microsoft mimalloc | `dcd6f09b1d878e06d62949dabea3417eec98c89a`, native 3.6.1 | Release shared, MI_OVERRIDE=OFF, explicit LOCAL_DYNAMIC TLS |
| Microsoft snmalloc | `48997b556044756940e9ccc283b8f1f412cfbbd5` | Prefixed static build inside an isolated shared shim; dynamic loading enabled |
| TerraFX.Interop.Mimalloc | `b48b194bce1fa82e0ff38d03bb532bf18ec37cb5`, 1.6.7.3-rc1 | Managed C# port of mimalloc 1.6.7, built for net10.0 |
| XenoAtom.Allocators | 3.2.1, source `9391b45b6ac8aa95d7e9e656630857f9153e140a` | TLSF over caller-supplied NativeMemory chunks, allocation tokens retained directly |

Native mimalloc, snmalloc and TerraFX use MIT licensing; XenoAtom uses BSD-2-Clause. No LD_PRELOAD, malloc interposition or process-wide allocator replacement was used. Modules stay loaded for process lifetime. Snmalloc was built with available GCC 14.2; upstream prefers Clang. Only Linux x64 was executed, and snmalloc's full upstream suite was not run.

**20/20 payload cases passed** for the four candidate implementations at 512 / 8,300 / 51,200 / 131,072 / 1,048,576 B. Each fills and verifies all bytes across an await, then frees on an explicitly different physical thread. Mimalloc's two upstream API tests passed. A separate initial mimalloc TLS-profile smoke also passed; the dlopen-compatible LOCAL_DYNAMIC TLS profile was used in the reported comparison.

TerraFX is a managed port allocating unmanaged payloads, not a P/Invoke binding to native mimalloc 3.6.1. XenoAtom supplies TLSF metadata, not an async MemoryManager; it is not thread safe. The trial locks Allocate/Free/Reset. An async continuation is not guaranteed to resume on its allocating thread, so a thread-local allocator alone does not solve ownership. Each XenoAtom owner retains its allocation token; no per-message pointer dictionary is needed.

### Buffer measurements

**108/108 randomized fresh-process samples completed:** six backends (ArrayPool, NativeMemory and the four candidates), three payload sizes (8,300 B / 128 KiB / 1 MiB), per-call and retained-owner policies, three processes per cell. Every cell warms 8 MiB and fills/checksums 256 MiB. Tiered compilation was disabled consistently. Builds and other coordinated experiments were paused.

- All per-call backends allocated **56 managed B/op**, the common managed Lease object.
- All retained-owner backends allocated **0 managed B/op** after construction, including ArrayPool.
- There was **no consistent native timing advantage**. Candidate order changed by size, with broad overlapping ranges. For example, 1 MiB ArrayPool samples spanned 152.6–289.6 μs and snmalloc 147.4–195.6 μs. Retained-policy timing contains no allocator calls and cannot rank allocator throughput.
- ArrayPool backs an 8,300 B request with a 16,384 B array; native requested bytes are exact, but native bucket/cache overhead is additional and was not measured exactly.
- All tracked native requests were freed. XenoAtom retained its exact **4 MiB chunk until Reset**; other native internal cache capacities remain unknown. Requested outstanding bytes reaching zero does not prove zero retained native memory.
- Whole-process post-release RSS was roughly **32–40 MiB**. Large runtime-reported private-memory values for snmalloc (~256 GiB) and mimalloc (~1 GiB) reflect large address-space mappings here, not measured resident payload memory or proof of a leak.

[Builds, APIs, licenses and provenance](../../artifacts/native-exploration/README.md); [full buffer timing/memory tables and raw samples](../../artifacts/native-exploration/buffer-run-20261104T112938Z/RESULTS.md).

### Actual asynchronous SQL and RabbitMQ boundary

A raw pointer cannot satisfy the current ReadOnlyMemory<byte> publication API. The isolated bridge uses a MemoryManager plus SafeHandle for NativeMemory/native mimalloc/snmalloc. Pin holds a SafeHandle reference; release is deferred until Unpin. A separate logical-disposal flag rejects new Memory, GetSpan and Pin access after disposal, including access through an earlier Memory value, while existing pins remain valid until Unpin. Already acquired unpinned Span use concurrent with Dispose is outside this exclusive ownership contract. ArrayPool has a normal managed owner. Every owner stays alive through awaited I/O; retained owners have one in-flight message at a time.

**31/31 corrected checks passed**: four await/full-GC/pin/idempotent-dispose/cancellation-scope checks, three native dispose-while-pinned checks, and 24 exact-byte SQL/broker cases. Each native pinned-dispose check also rejects new owner.Memory, an earlier Memory.Span, GetSpan and new Pin, verifies the existing pinned bytes, and confirms release after Unpin. The I/O path is asynchronous Npgsql bytea streaming into the selected memory, reader/connection disposal, the earlier core snapshot's persistent/mandatory/confirmed RabbitMQ publisher, then exact message ID and full payload verification. It covers 8,300 B / 128 KiB / 1 MiB, four backends, and per-call/retained policies. All native requested-byte counters ended at zero. Cancellation exercised cleanup around a cancelled delay; it did not interrupt database/broker I/O.

The corrected diagnostic timing run completed 24 cells, with three warmups and three samples of five messages each. Its process also reran the seven lifetime checks. Retained-owner medians in this fixed-order run were:

| Retained owner | 8,300 B ms/message | 128 KiB ms/message | 1 MiB ms/message |
|---|---:|---:|---:|
| ArrayPool | 7.187 | 8.276 | 33.055 |
| NativeMemory | 5.609 | 9.982 | 15.302 |
| Native mimalloc | 5.819 | 7.488 | 14.504 |
| Snmalloc | 4.526 | 8.356 | 21.767 |

Ordering changed from the earlier diagnostic run, and these short, variable samples do not establish a general ranking. At 1 MiB, retained ArrayPool samples ranged from 14.126–33.581 ms/message and native mimalloc from 13.234–26.829 ms/message. They provide no basis for adopting native allocation from an isolated median. Large-message managed allocation remained approximately one payload per send even with native memory (~1.055 MB at 1 MiB), including receiver/driver/harness work; retained ArrayPool showed a similar allocation. Allocation stacks are needed to attribute it. Native payloads do not make the path zero-copy or zero-allocation.

PostgreSQL fsync/synchronous_commit/full_page_writes were on. RabbitMQ used a durable classic queue on one broker, persistent messages, mandatory routing and awaited confirms. This trial excludes business writes, Outbox claim/renew/complete, codecs, consumer business work, concurrent publishers, process loss and sustained fragmentation. It is not an end-to-end Outbox benchmark or crash durability test. Temporary table/queue cleanup completed and dedicated services were stopped.

[Corrected probe source, checks, raw samples, image/dependency/source hashes and limitations](../../artifacts/native-exploration/async-io/README.md). The archived probe DLL SHA256 is `dfe97af89100e4a1d27e9ea6cb5b75548dff2c17bf2ca2214899599f652d4115`; its immutable core DLL SHA256 is `98ab0f676ac7e0a8aece549928e836c7b956f068d52c0bfd155756e16cbacc31`. Previous owner-version evidence is archived separately and superseded.

## Nino: tested, but no reason to add a production dependency yet

Official package probes used Nino **4.0.0-rc.7** at source `ffc21b0805bf81af185423c162aa3a784a386df0`, and stable **3.9.17** at `e7b9b32582ee06dc49f5729b1983221dce65863f`. Actual runtime assets were net10.0 and net8.0 respectively, both executed on .NET 10.0.14. Controls were MemoryPack 1.21.4, MessagePack 3.1.12 and the runtime JSON serializer. No Nino dependency was added to production.

Correctness checks passed: **80 for v4**, **42 for stable default encoding**, and **42 for stable `[NinoUtf8]`**. The event has a Guid identity and text at 512, 8,192 and 131,072 characters, with repetitive and seeded base64 inputs. Checks include actual buffer-writer paths and round trips; v4 also exercises runtime-Type APIs, keyed field evolution and an explicit full-input reader. These bounded checks are not a general security or cross-release compatibility certification.

The measured codec-only trial used 100 warmups followed by three randomized samples of 300 synchronous calls, with other coordinated builds/measurements paused. Serialization reuses grown target buffers; deserialization creates fresh event/string objects and uses runtime-Type APIs where the current Outbox adapter does. Managed allocations are current-thread allocation deltas, excluding native/retained memory. This is not an Outbox throughput comparison.

| Warm serializer, 128 KiB text | Repetitive µs/message | Random µs/message | Managed B/message |
|---|---:|---:|---:|
| Nino v4, actual foreign-writer adapter | 12.79 | 16.25 | 0 |
| Existing MemoryPack path, same v4 process | 6.35 | 7.49 | 0 |
| Nino v4, separate native-writer design | 5.97 | 8.63 | 0 |
| Stable Nino UTF-8, foreign-writer adapter | 11.75 | 16.23 | 0 |
| Existing MemoryPack path, same stable process | 11.30 | 11.90 | 0 |

These are medians of three sample means. Timing spread was substantial, including an 8 KiB MemoryPack sample spanning 0.52–285.76 µs/message and a reused-JSON case spanning 6.72–64.91 µs/message. The runs do not support stable small speed rankings or a direct speed comparison between the two Nino processes. In the v4 process, Nino won one 8 KiB serialization median and lost the other; at 128 KiB its copied path trailed MemoryPack in both cells.

The allocation result is clearer: **all warmed binary serializers allocated 0 B/message**, as did reused JSON writers; a fresh JSON writer allocated **136 B/message**. Every fresh decoder allocated **16,448 B/message at 8 KiB** and approximately **262 KB/message (256 KiB) at 128 KiB**, primarily the returned object/string. Nino supplies no new fresh-decoding allocation advantage on this contract. Its pooled or in-place decoding is a separate ownership contract and cannot silently replace an interface that returns objects retained by asynchronous consumers.

The buffer API explains why upstream headline results do not transfer directly. V4 accepts `IBufferWriter<byte>`, but its foreign-writer path writes to thread-local Nino scratch storage and copies the whole payload into the destination. Only `NinoArrayBufferWriter` gets its in-place path. Stable v3 requires `INinoBufferWriter`, which additionally exposes WrittenCount/Span/Memory; the measured generic Outbox-compatible adapter therefore reuses Nino scratch storage then copies into the foreign writer. The native-writer row is explicitly a different buffer ownership design.

Wire size also gives little reason to migrate this string-heavy event. At 8 KiB/128 KiB, v4 and stable UTF-8 produce **8,216/131,096 bytes**, versus existing MemoryPack **8,217/131,097**. Stable Nino's default UTF-16 representation instead produces **16,408/262,168 bytes**; its UTF-8 attribute is necessary for that comparison. Nino is not a replacement for compression where compressible text dominates.

Stored-format adoption would still need a codec/version marker, old-row fallback and consumer rollout. V3 and v4 are incompatible. Default positional member layouts require discipline; v4 keyed/version-tolerant options have different costs and limits. Both tested releases accepted trailing bytes by default. V4's public Reader supports an explicit Eof check, which the probe verified. Main-branch settings/claims should not be assumed to exist in the pinned rc.7 package.

**Decision:** retain the existing codecs. Revisit Nino only for a representative application contract that demonstrates a useful improvement through the actual Outbox buffer path and end-to-end workload. JSON writer reuse already provides an allocation reduction without introducing another stored format.

Evidence: [archived source, commands and versions](../../artifacts/next-ideas/library-evaluation/nino/README.md), [raw v4 samples](../../artifacts/next-ideas/library-evaluation/nino/results/perf-v4.json), [raw stable UTF-8 samples](../../artifacts/next-ideas/library-evaluation/nino/results/perf-v3-utf8.json), [complete tables](../../artifacts/next-ideas/library-evaluation/nino/performance-summary.md). Artifacts are ignored, contain only public test data/source, and include SHA256 manifests.

## FastEnum: no applicable hot path

Official FastEnum **2.0.8** supports .NET 10, but the current Outbox implementation has no repeated enum parsing, name lookup, string formatting or HasFlag hotspot. The only recurring candidate is generic native `Enum.IsDefined(writerMode)` once per unit of work. `OutboxWriterMode` has contiguous values 0..4; native .NET 10 already uses cached enum metadata and an unsigned range check for that shape. The private dispatch-state enum is compared directly.

No FastEnum dependency or irrelevant enum-parse benchmark was added. Source inspection is sufficient to establish the missing candidate; it does not claim measured equivalence for every FastEnum API. Revisit only if a real profile or a new enum-heavy payload contract identifies work it can remove. Cached-array ownership, whitespace/flags parsing and formatting semantics also differ from native APIs.

Provenance is explicit: the NuGet 2.0.8 manifests advertise source **`28539db674d49c6eecc674a72ea27b5ecb051a8f`**; the `v2.0.8` GitHub archive is **`bc1dbec7ece032847356816166c2ae4198922239`**. The four relevant audited implementation files were fetched at the NuGet pin and matched the release-tag copies byte-for-byte. Native comparison source is dotnet/runtime **v10.0.8**, not a measurement of this task's .NET 10.0.14 runtime.

Evidence: [archived audit, exact source pins and commands](../../artifacts/next-ideas/library-evaluation/fastenum/README.md), [call-site/source audit](../../artifacts/next-ideas/library-evaluation/fastenum/audit.md). No performance run was performed for FastEnum.

## TurboMqtt: a separate transport choice

The actual published package **1.0.0** was restored and tested, matching source [`3a06f3cdd498d5789948f20a7fd4c7ae4e92c7b9`](https://github.com/petabridge/TurboMqtt/tree/3a06f3cdd498d5789948f20a7fd4c7ae4e92c7b9), rather than newer main-branch code. **Six real-broker checks passed** against pinned Mosquitto 2.0.22: exact 512/8,192 B payloads at QoS1 and QoS2, a repeated business ID in two QoS2 publishes, and QoS1 publication with no matching subscriber. The repeat produced two deliveries; publication with no matching subscriber succeeded. Broker persistence was disabled for this protocol smoke, so there is no broker-durability or performance result.

MQTT protocol QoS does not replace durable SQL-outbox/inbox coordination. QoS2 deduplicates its protocol exchange, not a separate retry carrying the same business identity. A successful MQTT 3.1.1 QoS1 publish can have no matching subscriber; the current RabbitMQ publisher uses mandatory routing and treats unroutable returns as failures. CleanSession defaults to true; retained MQTT values are not a durable queue of every event.

The active TurboMqtt [inbound flow](https://github.com/petabridge/TurboMqtt/blob/3a06f3cdd498d5789948f20a7fd4c7ae4e92c7b9/src/TurboMqtt/Streams/ClientAckingFlow.cs#L207) queues protocol acknowledgements before downstream application processing. These acknowledgements are not enlisted in a consumer business transaction. An optional MQTT publisher adapter must await the chosen QoS **and inspect IPublishResult.IsSuccess**: the client can complete its Task normally with a failed result. Such an adapter requires explicit routing, session, storage and consumer semantics.

The source supplies useful examples of byte-bounded batching and pooled ownership, but it is not an allocation-free replacement: public publishing returns Task<IPublishResult>, creates message/packet objects, and uses Akka Ask, cancellation and pending tracking. The stable active encoder batches using lists/ToList; its decoder copies inbound pooled bytes into owned arrays. These are source observations, not allocation measurements. RabbitMQ.Client 7.2.2 already drains pooled frames through PipeWriter before flushing, so another wire-batching layer does not automatically save a write.

The advertised hundreds-of-thousands throughput figure is not a comparable SQL-outbox result. The inspected [MQTT TCP benchmark](https://github.com/petabridge/TurboMqtt/blob/3a06f3cdd498d5789948f20a7fd4c7ae4e92c7b9/benchmarks/TurboMqtt.Benchmarks/Mqtt311/Mqtt311End2EndTcpBenchmarks.cs#L58) uses FakeMqttTcpServer and OperationsPerInvoke = PacketCount * 2, counting publish and receive separately. No TurboMqtt throughput ranking was produced here. Keep it as an application-requested MQTT feature candidate, not a core dependency introduced to make RabbitMQ/SQL faster.

[Exact source review, six checks, runnable project, broker config, resolved package metadata and hashes](../../artifacts/next-ideas/library-evaluation/turbomqtt/README.md).

## Next implementation priorities

1. Attribute real large-message allocation stacks and ArrayPool allocation/drop events under the current four-batch pipeline. Test the existing runtime retention setting in fresh processes within a memory budget; the earlier synthetic probe eliminated churn without custom native ownership.
2. The subsequent [exclusive Utf8JsonWriter reuse implementation](json-writer-reuse-2026-11-04.md) uses the existing object pool and validates reentrancy, converter/destination failure and destination-reference release. Its actual-assembly allocation measurements are separate from the exploratory 136-to-0 B/message probe above.
3. Benchmark the already checked native Npgsql batching opportunities: producer INSERT+COMMIT and completion N+claim N+1. They target round trips rather than adding another scheduler or allocator.
4. Consider owner pooling/shared producer-buffer transfer only where allocation stacks show a material cost. Start with a reusable managed owner, then require a reproducible benefit under concurrency, byte limits, cancellation and failures before adding unmanaged storage.

The [prior exploration](next-ideas-2026-11-04.md) contains these smaller candidates and their limits. The transaction-held SELECT FOR UPDATE SKIP LOCKED store remains benchmark-only: its earlier correctness checks passed, but throughput was mixed and it holds a database transaction during broker waits. This continuation supplies no evidence to remove claims from production globally.

None of these component trials establishes a win over other .NET outbox libraries. That requires repeatable, production-shaped comparisons with matched durability, confirmation, serialization and consumer work. Zero warmed serializer/buffer-owner allocation is useful evidence; it is not zero allocation for the entire SQL/broker pipeline.

## Evidence and reproducibility

Runtime: .NET 10.0.14, SDK 10.0.403, Linux x64, four reported processors. Coordinated measurement windows were serialized; each probe documents its own allocation counter, warmup, sample count and timing limitations. Native build flags, immutable source/dependency/image identities, raw measurements and probe source are linked above under ignored artifacts. Source/package retrieval kept normal TLS and package verification enabled.

The original evaluation core DLL SHA256 was `98ab0f676ac7e0a8aece549928e836c7b956f068d52c0bfd155756e16cbacc31`; the corrected native I/O rerun uses an archived copy of that DLL. This is historical experiment identity, not a claim that the subsequent JSON serializer build is unchanged or newly validated. Evidence includes 20 cross-thread allocator cases, two native mimalloc upstream API tests, 108 allocator samples, 31 corrected real-I/O/lifetime checks plus 24 corrected diagnostic I/O cells, 80+42+42 Nino checks, six MQTT checks, and the stack/inline compiler and lifetime probes. FastEnum was a source/call-site audit only.

The `artifacts/` evidence links above resolve in this workspace. Those artifacts are ignored by Git and will not be available through a pushed PR unless separately archived or attached for reviewers.
