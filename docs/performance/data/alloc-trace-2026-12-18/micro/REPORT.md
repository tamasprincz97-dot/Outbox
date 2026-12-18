# In-process allocation measurements, 2026-12-18 (commit 22891ae)
Setup: WSL2 Ubuntu 24.04, .NET 10.0.15, workstation GC, x64. Only allocation bytes are valid; timings are not, because other work shared the machine.

How the numbers were taken:
- Probe: scripts/probe/Program.cs. Each operation repeats in rounds 200 ms apart for at least 30 s, then GC.GetAllocatedBytesForCurrentThread is read per call. Results are in probe.txt and probe2.txt (new).
- Benchmark: BenchmarkDotNet 0.15.8, ShortRun, --memory. The Allocated column is per BenchmarkDotNet operation, and many Micro.* classes process a whole batch (often 1,024 rows) per operation, so read the class before dividing. "-" means 0 B. Tables are in bdn/.
- Test: the allocation tests in tests.log (138 of 138 passed). A test proves its asserted bound, not an exact figure.

Results (component | operation | bytes | measured by | notes):
- Dispatcher | batch of 100, PublishParallelism 1 or 16, with or without a host token | 0 per batch | probe; tests WarmSequentialDispatch_AllocatesNothing and WarmWindowDispatch_*
- Dispatcher | empty batch | 0 | probe; test WarmDispatch_OfAnEmptyBatch_AllocatesNothing
- Dispatcher | batch of 100, ActivityListener on, untraced rows | 856 per batch | probe
- Dispatcher | batch of 100, traced rows | 21,688 per batch (about 217 per message) | probe; test WarmTracedDispatch_ReusesTheListOfLinks (bound 23,500)
- Dispatcher time limits | one batch | 0 (ReusedLimit, current) vs 464 (FreshSources, old) | BatchTimeLimitBenchmark
- Dispatcher outcomes, id reads, retry rows | one batch | 0 for all arms | M04, M23, M01, N02, M21, M20, M10, N03
- Read batch | OutboxMessageBatch.CopyFrom of 10 or 100 rows of 512 B, then Dispose | 72 per copy | probe, both runs; test CopyFrom_Warm_AllocatesOnlyTheBatchObject (bound 88)
- Read batch | enumeration and descriptor layout | 0 | M06, M07
- Worker | warm wake and drain | under 128 per wake | test WarmWakeAndDrain_StaysWithinTheCancelableWaitBudget
- Worker | default SaveAndReadNext when the save suspends | under 24 per call | test DefaultSaveAndReadNext_ReusesItsBox_WhenTheSaveSuspends (was 200 B before pooling)
- Notifier | SignalNewMessages during a relayed drain | 93 / 108 / 1,456 at 1 / 4 / 16 threads, against 0 for Control | N27_SignalDuringRelayedDrain
- Phase deadline | warm start and stop | 0 | test WarmStartAndStop_AllocateNothing
- Ids | UUID timestamp, purge compare, SkipInit, inlining, ULID | 0 | M02, M08, M18, M19, M22
- System.Text.Json serializer | flat event to an array / to a reused IBufferWriter | 456 / 0 | probe | row 425 B
- System.Text.Json serializer | FormatOrderPlaced to an array / to a reused IBufferWriter | 1,136 / 312 | probe | row 794 B; the only buffer-writer path that allocates
- MemoryPack / MessagePack / MessagePack native | to an array | 512 / 424 / 400; 0 to a reused IBufferWriter | probe; test ArrayOverloads_AllocateOnlyTheRow
- MessagePack+Lz4 | to an array / to a reused IBufferWriter | 400 / 0 | probe (new) | row 371 B
- MemoryPack / MessagePack / MessagePack native with the Zstd dictionary | to an array | 160 / 168 / 152; 0 to a reused IBufferWriter | probe (new) | rows 134 / 140 / 128 B
- Per-type serializer selection | Npgsql array writer, unit of 100 | 0 | N22_PerTypeSerializerWrite
- Npgsql write | bind a batch to cached insert commands | 0 | M05_InsertHolders
- EF Core write | events queued by one SaveChanges | 896 (Control, node objects) vs 0 (ValueEntries) | M14_PendingEventEntries
- Store admin | one page of dead letters | 128.21 KB (Control) / 136.09 KB (ValueRows) / 126.1 KB (Presized, current) | M15_DeadLetterRows
- Partition maintenance | one pass over the catalog | 816 vs 808 | M16_PartitionPairs
- RabbitMQ 0.9.1 | warm window dispatch of 100 | under 100 x 96 + 1,024 per batch | tests RabbitMqPublisherFastPathTests.* | the message id string per message
- RabbitMQ 0.9.1 | waiter array, channel slot, capped free list | 0 | M03, M13, M12
- RabbitMQ interop | MassTransit envelope at 256 B and 4 KB | 0 | I01
- RabbitMQ interop | property setup, plain vs Wolverine-native | 96 KB for both | I02 | per benchmark operation; the format adds nothing
- AMQP 1.0 | build a message | 920 (text id) / 792 (UUID id), the same at 512 B and 64 KiB | Amqp10MessageBenchmark.Build
- AMQP 1.0 | build and encode | 2,296 / 2,248 at 512 B; 67,320 / 67,272 at 64 KiB | Amqp10MessageBenchmark.BuildAndEncode | the encode belongs to the client
- AMQP 1.0 interop | plain vs Wolverine-native | 920 for both | I03
- AMQP 1.0 type property | type id 1 / 9102 | 0 / 32 per message, against 0 when cached (current) | AmqpTypeNameBenchmark
- Kafka Confluent and Dekaf | fill at 512 B / 8 KiB / 64 KiB, traced or not | 0 | KafkaClientMessageBenchmark (new) | best case, the array is reused
- Kafka Confluent | payload array over streams of lengths, per 1,024 messages, Control vs Alternate:
  - Fixed: 0 for both.
  - Alternating: 1,335,296 vs 0.
  - Burst: 167,936 vs 110,048.
  - Skewed: 253,096 vs 194,480.
  - Jitter: 1,050,016 vs 1,044,888.
  - Rotating: 1,246,696 for both.
  - LargeBetween: 8,800,256 vs 8,597,504.
  Source: N24_KafkaPayloadReuse.
- Kafka interop | MassTransit rider headers | 0 | I04, I05
- Dekaf | waiter plus header state | 4 KB vs 2.5 KB (Embedded) | M11 | paid only when the pool grows
- Dekaf | hand-over result | 0 | M24
- NATS interop | header setup, plain vs Wolverine | 328 for both | I06
- Wolverine publisher | wait for a send with a cancelable token | 192 (Control) / 400 (WhenAny) / 88 (NoToken) | N23_WolverineSendWait
- Inbox | consumer id of a repeated type | 0 | test ConsumerId_OfARepeatedConsumerType_AllocatesNothing; N28_InboxConsumerIdLookup
- Inbox | first lookup, cases 0 / 1 / 2 | 0 / 200 / 1,392 (Control) vs 0 / 32 / 112 (Direct) | N28_InboxConsumerIdFirstLookup
- Tracing | traceparent parse from UTF-8 | less than the string path | test TryParse_ValidVersion00_AllocatesLessThanTheStringPath

What the results show: the warm dispatch path allocates nothing per batch without tracing, 856 B per batch with a listener, and about 217 B per traced message. Every binary codec, with or without Zstd or LZ4, allocates nothing when writing to a reused IBufferWriter. The array overloads cost the row plus 24 to 32 B, except JSON on the nested event. The largest per-message cost the library reaches in-process is the AMQP 1.0 message (792 to 920 B, or about 2.3 KB with the client's encode). The Confluent payload array is not reused for rotating or widely varying payload lengths.
=== end ===
