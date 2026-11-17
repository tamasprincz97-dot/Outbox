# Plan: a Kafka publisher over Dekaf as a separate transport package

Written and implemented on 2026-11-16. The owner's instruction: adopt the Dekaf client as a separate transport and
benchmark it extensively; the Confluent transport stays for now. This follows the evaluation of 2026-11-15
(`docs/reviews/2026-11-15-dekaf-evaluation.md`), whose next step was a harness-local publisher; the owner chose a
package instead.

**Status:** implemented; every row and benchmark is "not measured" until the owner runs it on a quiet host. The gates
are at the end.

## What Dekaf 1.29.0 gives and withholds

Read from source at tag `v1.29.0` (commit `c03199d`); the items marked *run* were also seen in a test of this plan.

| Fact | Consequence here |
|---|---|
| `FireAsync(topic, key, value, headers, partition, timestamp, Action<RecordMetadata, Exception?>)` (an extension in `ProducerExtensions`) appends without a message object and calls the handler once per record with its outcome. It never starts a span and never adds a `traceparent`. | The batch path and the isolated retry use this call. |
| With a linger of 0, a record appended through that call stays in an open batch while an earlier batch is in flight, and is sent on the client's periodic pass only (`RecordAccumulator.ShouldDeferPartialBatchSeal`); the awaited `ProduceAsync` is sent at once. *(run: 16 concurrent callers of the bare client made 400 to 800 msg/s through the handler call and 20,000 to 50,000 through the awaited call, shared VM)* | `PublishAsync` uses the awaited call. The handler paths call `FlushAsync` after each run. Found in the first E17 smoke, where the handler call was still the only path. |
| The awaited call starts a span and appends a `traceparent` of its own when the host listens to the "Dekaf" activity source. *(run)* | Documented and pinned by a test: single publishes then carry two `traceparent` headers, the stored one first. |
| A value over about 1.05 MiB ends as an `ArgumentOutOfRangeException` from the client, not as `MessageTooLarge`. *(run)* | `MaxMessageBytes` (1 MiB less 16 KiB) dead-letters such a message before the client sees it. |
| The handler has no state argument, and a failure carries `default(RecordMetadata)`. | One pooled waiter per record in flight, each with its own cached delegate. |
| The returned `ValueTask` completes when the record is in a batch or its failure was handed to the handler. Until then the client may still read the value (topic metadata not cached yet) and the header value arrays (buffer full). It takes no token. | Every send awaits it before it returns, also past the caller's deadline; `MaxBlock` bounds that wait. Header arrays belong to the waiter, which is reused only after the handler ran. |
| A missing topic fails only after `MaxBlock`, per record. *(run)* | A topic that failed that way is remembered: for a second every send to it gets the same result at once, then one send probes. |
| A broker error fails every record of its batch with one exception; the response's per-record errors are not read. Only `MessageTooLarge` splits the batch. *(run for the size case)* | A batch-wide rejection is `Interrupted`; the retry runs alone on a second producer that sends one record at a time. |
| There is no records-per-batch setting. With linger 0 a record produced while no other is unresolved on its partition gets a batch of its own. | The isolated producer is gated: the next record is produced only when the previous one's handler has run, also when its caller gave up waiting. |
| Retriable broker errors and the idempotent producer's sequence errors are retried inside the client and surface only as a delivery timeout. There is no fatal state for a non-transactional producer. | No producer replacement (the Confluent publisher's `Generation`). A delivery timeout is `Unavailable`. |
| `InitializeAsync` is required before the first send and needs a broker. | The constructor builds without I/O; the first publish initializes, and a failed start is an `Outage` shared for a second. |
| `ProducerBuilder` has no public setter for `MaxRequestSize` (1 MiB), `Retries` or `CloseTimeout` (30 s). `ProducerOptions` cannot be copied. | The caller configures a builder. A record over 1 MiB is `Rejected` by the client whatever the topic allows: a known limit, named in the docs. |
| Defaults: acks all, idempotent, linger 0, delivery timeout 120 s, max block 60 s, auto-create topics on, buffer memory auto-sized from the process (floor 32 MiB). | The publisher sets delivery timeout 20 s, max block 10 s, auto-create off and buffer memory 64 MiB before the caller's configuration, and acks all with idempotence after it. |
| No error event; errors go to the logger factory. | No `OnError` option; the host passes `WithLoggerFactory`. |

## Decisions

1. **Package and names.** `Princz.Outbox.Transport.KafkaDekaf`, the thirteenth package: `KafkaDekafOutboxPublisher`,
   `KafkaDekafOutboxPublisherOptions`, `KafkaDekafOutboxHeaders` (the same names and values as `KafkaOutboxHeaders`, so a
   consumer reads either publisher's messages; a test holds them equal). It references the core and `Dekaf` only.
2. **Construction.** `new KafkaDekafOutboxPublisher(Action<ProducerBuilder<byte[], ReadOnlyMemory<byte>>> configure, options)`.
   The delegate runs once per producer the publisher builds (two at most), after the publisher's defaults and before
   acks all and idempotence, which it cannot turn off. A `transactional.id` is not supported and cannot be detected.
3. **Two send paths.** `PublishAsync` awaits `ProduceAsync` with the caller's token. `PublishBatchAsync` and
   `PublishAloneAsync` hand records over with `FireAsync` and a pooled waiter per record, then flush. The first plan
   was `FireAsync` everywhere; the partial-batch stall above ruled that out for single publishes. The value is the
   stored content, not copied here (the client copies it into its batch); the Confluent publisher copies it into an
   exact-length array first.
4. **Deadlines.** In the awaited path the token ends the publish (`Unavailable`: the record may still arrive). In the
   handler paths it ends the wait for the outcome, not the hand-over: a send that waits for metadata or buffer room
   can pass the dispatcher's deadline by up to `MaxBlock`.
5. **Outcomes.** See `Classify` and the table in `options.md`. In short: published; `Rejected` for a record over a size
   limit; `Interrupted` for a batch-wide rejection (then `Rejected` when sent alone); `Unavailable` for timeouts,
   a missing or closed topic and replica or leader trouble; `Outage` for authentication, cluster authorization,
   protocol and a disposed publisher; `Failed` for the rest.
6. **Disposal.** New publishes report `Outage`; sends in flight get 30 seconds, then the producers are disposed, which
   fails what is left (`Unavailable`). A waiter whose handler never ran is settled after that.
7. **Header arrays.** Each record in flight has its own, reused only after the client delivered the record; after a
   failure or a cancellation the next record gets new ones, because nobody knows when the client stops reading them.
8. **What stays.** `Princz.Outbox.Transport.Kafka` (Confluent) is unchanged apart from sharing the type and text
   byte caches through the core. Nothing switches a host over.

## Benchmarks

- **Publishers lane** (`benchmarks/Outbox.Comparisons`, `publishers`): `Dekaf-confirmed-raw-p16`, `-batch-p16`, `-p64`,
  `-linger5-p16`, `-linger5-batch-p16`, `-linger5-fsync-batch-p16`, beside the `Confluent.Kafka-confirmed-raw-*` rows.
  Dekaf's default linger is 0 and librdkafka's is 5 ms, so compare `Dekaf-*` with `Confluent.Kafka-*-linger0-*`, and
  `Dekaf-*-linger5-*` with the plain Confluent rows (the `-fsync` pair both linger 5 ms).
- **Broker lane** (`brokers`): `PrinczDispatcher-kafkadekaf-p16` and `-p16-batch`, stored rows to consumer arrival;
  their pairs are `PrinczDispatcher-kafka-linger0-p16` and `-linger0-p16-batch`.
- **Probe E17** (`benchmarks/Experiments/e17-kafka-clients`): both publishers against one broker and topic settings,
  arms alternating per round, per payload size and parallelism, single and batch path: messages per second, processor
  time per message, allocated bytes per message and collections, and the time of one batch or message at p50, p95 and
  p99; with `--arm` one client alone, for memory (working set, private bytes, GC committed; idle, peak, drained) and
  thread count. `--lanes` runs several callers at once, the `window` path publishes a batch as awaited sends, and
  `--slow-neighbour` keeps a second, flushed topic busy through the same publisher. `--traced` adds a stored
  traceparent and a listener on Dekaf's activity source.
- **BenchmarkDotNet** (`KafkaClientMessageBenchmark`): what each publisher does to a stored row before the client takes
  it (Confluent: fill the scratch message and copy the payload; Dekaf: fill the waiter's headers), per payload size.

## Gates (the owner's, on a quiet host)

1. Publishers lane, 10 samples: the `Dekaf-*` rows against their Confluent pairs for msg/s, p95 and B/op.
2. E17 with `--rounds 10`: processor time and allocation per message, per cell; then each arm alone for footprint.
3. The whole suite on both layouts with the new tests.
4. E17 with `--paths batch,window --lanes 1,4 --rounds 10`, once plain and once with `--slow-neighbour`: whether
   `PublishBatchAsync` keeps the delivery handler and the flush, or becomes a window of awaited sends. The flush waits
   for everything the producer holds, so several lanes wait for each other (review of `74d5d20`). What the handler path
   gives up if it goes: no allocation per record, and no second `traceparent` on batch-published records.
5. A decision whether the Dekaf package ships, and whether it stays opt-in. Not decided here.

## Not covered

Kafka 3.x and other brokers than `apache/kafka:4.4.0`, TLS and SASL, more than one broker, Dekaf's open issues, and a
soak run. A cell with mixed payload sizes, the dispatcher's PostgreSQL transaction time under several lanes (E17 measures
the publish part of it), and how consumers treat two `traceparent` headers. Dekaf states that it is tested against Kafka 4.0 to 4.4 only.
