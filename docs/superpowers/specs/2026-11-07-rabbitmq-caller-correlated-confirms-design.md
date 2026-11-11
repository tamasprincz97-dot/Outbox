# RabbitMQ Publisher: Caller-Correlated Confirms

**Status:** Implemented on 2026-11-07 in `RabbitMqConfirmedChannel`, including the optional per-waiter `BasicProperties` reuse.
The real stack went from ~1 436 to ~346 B per message (−76%), measured the same way as the table below. What remains is the
`MessageId` string, which the inbox deduplicates on, and client internals: one inbound-frame state machine and one
`BasicAckEventArgs` per ack frame, plus a `PublisherConfirmationInfo` per send. Ack frames cover more messages as more are in
flight, so a higher `OutboxProcessorMaxParalleism` also lowers the per-message cost. Not yet covered by a dedicated test: a
cancellation before the ack followed by a late ack, which reuse safety relies on.

## Why

Allocation was traced through the whole dispatch flow (read → publish → save) with allocation-free fakes, then with the real
Npgsql store and the real `RabbitMqOutboxPublisher` against local containers (PostgreSQL 17, RabbitMQ 4.4, 100-message batches,
`OutboxProcessorMaxParalleism = 4`, `GC.GetTotalAllocatedBytes(precise: true)` plus `GCAllocationTick` sampling):

| Layer | Bytes per batch | Bytes per message |
|---|---:|---:|
| Dispatcher and pipeline, fake store and publisher | ~500 | ~5 |
| + real Npgsql store | ~4 800 | ~48 |
| + real `RabbitMqOutboxPublisher` | ~143 000 | ~1 430 |

About 97% of the total is inside RabbitMQ.Client 7.2.2's per-message confirmation tracking
(`publisherConfirmationTrackingEnabled: true`). The largest sampled types were the `BasicPublishAsync`,
`MaybeEndPublisherConfirmationTrackingAsync` and `MaybeWaitForConfirmationAsync` state machines, `PublisherConfirmationInfo`,
`TaskCompletionSource<bool>` with its `ConcurrentDictionary` node, the `CancellationPromise` from `Task.WaitAsync(ct)`, and a
`Dictionary<string, object>` per message: the client adds an `x-dotnet-pub-seq-no` header so that it can match returns. Our own
`BasicProperties` and `MessageId` string are the rest. A `gc-verbose` trace with allocation stacks was collected for PerfView.

A BenchmarkDotNet A/B (task-scoped project, `MemoryDiagnoser`, ShortRun, same properties and body in both arms, same broker):

| Method | Mean per message | Allocated per message |
|---|---:|---:|
| Client-tracked, one awaited confirm per message, 4 channels (today) | 118.95 µs | 1 225 B |
| Tracking off, publish 100, wait once for the multiple-ack covering them | 21.07 µs | 351 B |

The second arm is a prototype of the mechanism, not of the full failure handling below. It shows a 71% allocation reduction and a
5.6× lower per-message latency. The latency gain comes from not paying one confirmation round trip per message on each lane.

## Proposal

Keep `IOutboxPublisher` and the dispatcher unchanged. Inside `RabbitMqOutboxPublisher`, open channels with
`publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: false` and correlate confirmations ourselves.

Each channel slot gets a **confirm window**: a fixed ring of reusable waiters indexed by `sequenceNumber % capacity`. A waiter is
a pooled `IValueTaskSource` built on `ManualResetValueTaskSourceCore`, so `PublishAsync` keeps returning a `ValueTask` that
completes when the broker confirms that one message, and no object is allocated per message once the ring is warm.

- **Publish:** take the channel's publish lock, read `GetNextPublishSequenceNumberAsync`, arm the waiter for that sequence
  number, call `BasicPublishAsync`, release the lock and return the waiter's `ValueTask`. Capacity equals the in-flight limit, so
  a slot is never re-armed while it still waits.
- **`basic.ack` (multiple or single):** complete every armed waiter up to the delivery tag. Acks arrive in order per channel.
- **`basic.nack`:** fault the covered waiters with the same exception type the client raises today (`PublishException`), so the
  dispatcher keeps classifying them as message failures that spend a retry.
- **`basic.return` (mandatory, unroutable):** AMQP sends it before the ack for the same message. Match the returned
  `MessageId` against the armed waiters of that channel by scanning the window (at most the in-flight count, so no map is
  needed), mark the waiter as returned, and fault it when its ack arrives. A return with no `MessageId` match is logged and
  ignored.
- **Channel or connection shutdown:** fault every armed waiter with `OutboxPublishInterruptedException`, or
  `OutboxPublisherUnavailableException` when the connection is closed. This keeps today's mapping.
- **Cancellation:** a canceled waiter completes with `OperationCanceledException` at once, but its slot stays reserved until
  the ack, nack or shutdown for its sequence number arrives. A version token prevents a late confirm from completing the next
  use of the slot.

Optional second step (idea 6 in `docs/performance/next-ideas-2026-11-04.md`): give each waiter its own `BasicProperties` instance and reuse it. One shared instance per channel is unsafe, because several sends share a channel. Measure this before adopting it. It is
safe only if the client has finished with the properties when `BasicPublishAsync` returns, which is the case with tracking off
but must be verified against the 7.2.x source. The `MessageId` string stays, because the AMQP API takes a string. The expected
floor is therefore about 100–150 B per message.

## Risks and costs

- We take over correctness that the client provides today: ordering assumptions, the return-before-ack rule, and recovery after
  automatic connection recovery resets sequence numbers. Each needs a test against a real broker.
- Isolated retries (`PublishIsolatedAsync`) still need the "republish alone" guarantee within a batch. Today this is a property
  of the dispatcher, not the publisher, and it does not change.
- `MassTransitOutboxPublisher`, the default registration, is unaffected and was not measured here. It deserializes each payload
  and republishes through MassTransit. MassTransit v9+ also requires a commercial license.

## Test plan

Against Testcontainers RabbitMQ: multiple-acks over a full batch; a forced nack; an unroutable message with `mandatory: true`;
a channel closed with messages in flight; a connection drop and recovery; a cancellation before the ack with a late ack
afterwards; and a long run proving that slots are reused without cross-message completion. Add a `MemoryDiagnoser` benchmark to
`Princz.Outbox.Benchmark` for the coverage suite once the design is accepted.
