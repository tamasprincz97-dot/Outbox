# Handover 2026-11-19: MassTransit and Wolverine interop, steps 0 to 2 done, step 3 started

Read this first, then the design. It says where the work stands and how to resume it.

- Design: `docs/superpowers/specs/2026-11-18-masstransit-wolverine-interop-design.md`. Its "Build order and gates" section lists steps 0 to 6. Sections 5, 6 and 10 cover step 3.
- Wire research (the frameworks' own rules, from decompiled source and probes): `docs/design/2026-11-18-masstransit-wolverine-wire-research.md`.
- Branch: `feat/masstransit-wolverine-interop`, in the worktree `C:\Users\TamásPrincz\source\repos\Outbox-wt\interop`. The main checkout is on another branch. It has an untracked, older copy of the design, which you can ignore.

## 1. Owner decisions (fixed, from the design)

1. Wolverine bus publisher in a new package, `Princz.Outbox.Transport.Wolverine` (step 6).
2. All five raw publishers support the interop formats.
3. The outbox never declares topology. A missing destination is a retried failure.
4. Formats: each framework's own, plus raw JSON.
5. A strict start-up guard for Wolverine.
6. Per-type serializers are part of this change.
7. `NO_ROUTE` on a `Publish()` destination is `Failed`.

## 2. Done and committed

| Commit | Content |
|---|---|
| `67afbb8` | Steps 0 and 1: the test project references WolverineFx.RabbitMQ; `WolverineGuardFactsTests` pins the facts behind the Wolverine guard; per-type serializers (`OutboxSerializers`, `AddOutboxSerializers`, the format stored per row by every writer). Breaking: `OutboxContentMetadata` gains a format. |
| `0c1d441` | Step 2, in `Princz.Outbox/Interop/`: `OutboxWireNames` (MassTransit URN and URN list, entity name, Wolverine type name, for plain types only); the public `OutboxWireFormats` registry with the `MassTransitWireFormat` and `WolverineWireFormat` builders; `MassTransitEnvelope` (exact `GetLength`, the same bytes on every attempt); `RejectReason`; `AddOutboxWireFormats` with its start-up check. 33 tests in `OutboxWireFormatsTests` check against MassTransit 8.5.12 and Wolverine 6.59.1. |

Step 2 verification: the solution builds with 0 errors, Split passed 1257/1257 and SingleTable 1256/1257. The SingleTable failure is
`InboxProcessingTests.NpgsqlRepository_WarmDelivery_StaysUnderItsAllocationBound`: it allocates 1880 B against a 1800 B bound. It also fails
on base commit `35493c2`, so this work did not cause it. It is reported to the owner and left alone.

Pushing: this session has no GitHub credentials. The owner pushes with
`git -C "C:\Users\TamásPrincz\source\repos\Outbox-wt\interop" push -u origin feat/masstransit-wolverine-interop`.

## 3. Step 3 (RabbitMQ 0.9.1): in progress, uncommitted, does not build

Two files in the worktree are uncommitted:

- `Princz.Outbox.Transport.RabbitMq/Outbox/BackgroundService/RabbitMqWireFormat.cs` (new, complete). It holds:
  - `RabbitMqWireFormat`, one type's format resolved for this publisher: `CachedString` exchange and routing key, the type name, the content type, the envelope, `RetryAfter`, and the headers with their constants pre-encoded as UTF-8. `Missing(error)` returns `Failed(error, RetryAfter)`.
  - `RabbitMqFormatDestinationException : OperationInterruptedException` with an `OwnMessage` flag. Not compiled yet: if `OperationInterruptedException` turns out to be sealed in RabbitMQ.Client 7.3.0-beta.0, replace it with a verdict field on the waiter.
- `RabbitMqConfirmedChannel.cs`: one edit is applied. `PublishAsync` sends `waiter.Envelope` when `waiter.HasEnvelope` is true, and both members are still to be added to `ConfirmWaiter`. Finish the work below, or `git checkout` this file to start clean.

### Remaining plan for step 3

**Options** (`RabbitMqOutboxPublisherOptions`):
- `OutboxWireFormats? WireFormats`.
- `TimeSpan MissingExchangeRetryDelay = 5 s`, which must be positive.
- `CreateAsync` calls `options.WireFormats?.Validate(OutboxWireTransport.RabbitMq)`.

**Publisher fields:**
- `_wireFormats`;
- `ConcurrentDictionary<int, RabbitMqWireFormat?> _wire`, where a null value caches `None` and `UnknownType` is never cached;
- `ConcurrentDictionary<string, long> _missingUntil`, keyed by exchange name and holding a `TickCount64` deadline.

The default path checks `_wireFormats is null` once and otherwise runs as it does today.

**`TryWire(in message, out wire, out outcome)`**: returns false when the message must not be sent, with its outcome:
- `UnknownType` when `ResolveAmqp` says so.
- `Rejected(RejectReason(message, wire.Envelope is not null))` for a row that is not JSON, or not an object when it gets the envelope.
- `wire.Missing(...)` while `_missingUntil` holds the format's non-empty exchange. Remove the mark once it has expired.

Call it:
- before `TryEnter` in `PublishAsync`, so nothing is counted in `_active`;
- at the start of `PublishAloneAsync`;
- per message inside `SendRunAsync`, before `Arm`, so a skipped message takes no sequence number. Its result is written and its waiter set to null.

`PublishHeldBackAsync` and `SendAsync(slot, ...)` then take the wire as a parameter.

**What is sent:**
- exchange = `wire?.Exchange ?? _exchange`;
- routing key = the wire's key when `wire.Exchange` is set, otherwise `RoutingKeyFor(typeId)`;
- content type = `wire?.ContentType ?? ContentTypeOf(message)`;
- type = `wire?.TypeName ?? OutboxWireText.TypeName(typeId)`.

Add a `RabbitMqWireFormat? wire` parameter to `TrySend`, `SendAsync`, `FinishSendAsync`, both `Arm` methods and `EndSendAsync`. In the channel, `SendAsync`, `TrySend` and `FinishSendAsync` were the edits refused mid-way; redo them.

**`ConfirmWaiter.Arm`:**
- Store `Wire`.
- Add the format's headers to the reused `Properties.Headers`:
  - `Constant`: the pre-encoded bytes;
  - `RowId`: the `MessageId` string;
  - `CorrelationId`: the `CorrelationId` string, only when the row has one;
  - `TraceParent`: the waiter's traceparent `byte[]`, the same array under every name, only when the row recorded one.
- For an envelope: rent `GetLength` bytes from `ArrayPool<byte>.Shared`, `Write` into them, and expose `Envelope` (a `ReadOnlyMemory<byte>`) and `HasEnvelope`. Return the buffer when the owner count reaches 0, just before `owner.Recycle(this)`. This is after the confirm, so the client is done with it. Envelopes always use the copying publish overload, even with `ZeroCopyBody`.

  shortcut: an envelope never takes the zero-copy path. Pass an `IMemoryOwner` over the rented buffer if a measurement shows the copy costs.

**Classification.** Change `TryClassify(ex, wire, out result)`. In `ConfirmWaiter.Execute` pass `Wire`. In the batch, read `waiter.Wire` before awaiting, because the waiter may be recycled after the await. Then:
- `RabbitMqFormatDestinationException { OwnMessage: true }` with a wire that has an exchange: mark `_missingUntil[exchange] = now + MissingExchangeRetryDelay` when the exchange is not empty, then `wire.Missing(...)`.
- `RabbitMqFormatDestinationException { OwnMessage: false }`: `Interrupted`, so the message is republished alone.
- `PublishReturnException` with a wire that has an exchange: `wire.Missing(...)`. This covers `NO_ROUTE`, which also means a missing queue.
- Everything else as today: a 404 or 403 with no flagged message is still `Outage`.

**`OnShutdownAsync`:**
- When the reply code is 404 and a pending waiter has `Wire?.Exchange` set:
  - with exactly one pending waiter, give it `OwnMessage: true`;
  - otherwise give every pending waiter `OwnMessage: false`.
- Set `_closedByFormat`, so a later `Arm` on the closed channel throws `OwnMessage: false`. That Arm change was also refused mid-way; redo it.
- "Alone" therefore means "the only message in flight on the channel", which `PublishAloneAsync` guarantees.

**Batch:** after a settled result, also set `broken = draining = true` when the channel is no longer open. A `Failed` 404 closes the channel without an `Interrupted` result.

**Docs:**
- Rewrite the remark "This adapter does not produce MassTransit's transport envelope" at `RabbitMqOutboxPublisher.cs:46`.
- Add the README interop section for RabbitMQ (design section 11).
- Add both options to `options.md`.
- Add the release notes entry, with the behaviour changes `UnknownType` and `Failed` for format destinations.

### Tests for step 3 (design section 10)

At wire level, with `BasicGet` against `RabbitMqPublisherFixture`:
- the envelope's properties and headers, and the body equal to `MassTransitEnvelope.Write`;
- MassTransit raw JSON with `MT-MessageType`;
- Wolverine native: `type` = full name, `application/json`, `parent-id`;
- `Rejected` for a row that is not JSON;
- `UnknownType`, then `Published` after the type is registered, on the same publisher;
- `Validate` refusing a type with a Kafka-only destination;
- a missing queue gives `Failed` with `RetryAfter`;
- a missing exchange in a batch with other types:
  - the others end `Interrupted`, then `Published` when sent alone;
  - the type ends `Failed`;
  - inside the mark interval it is `Failed` with no channel close;
  - after the exchange is declared and the mark has expired, it is `Published`. Set `MissingExchangeRetryDelay` to about 200 ms.
- an exchange that is deleted after use: the next message is `Failed`;
- a 404 with no flagged message is still `Outage`;
- envelopes with `ZeroCopyBody` on and off, under concurrent batches: the bodies arrive intact.

End to end:
- a real MassTransit consumer, through the queue and through `Publish()` to a subscribed consumer;
- a raw JSON endpoint;
- a message with an enum, a decimal and a Guid;
- `_skipped` and `_error` stay empty.

`BrokerOutageTests` in `RabbitMqOutboxPublisherTests.cs` shows how to start a bus.

**Blocker for the Wolverine end-to-end tests:**
- A Wolverine handler needs runtime code generation.
- The test hosts use `TypeLoadMode.Static` with no handlers, because 6.59.1 ships no runtime compiler.
- The only cached `JasperFx.RuntimeCompiler` is 4.3.2. It depends on JasperFx 1.17, while WolverineFx 6.59.1 uses JasperFx 2.96.2.
- Find a matching RuntimeCompiler version, or check the received properties at wire level and leave the real listener to step 6.
- Ask the owner before adding a package.

Allocation: the existing RabbitMQ bounds must not change. Add a bound for a Wolverine-native publish, which adds headers only.

Benchmark (the owner runs it): an envelope-writer case and a formatted-versus-plain publish case in the micro-benchmark project. Describe both as not measured.

## 4. After step 3

- Step 4: AMQP 1.0, Kafka Confluent (also turn topic auto-creation off when `WireFormats` is set), Kafka Dekaf and NATS. One step each, design section 6.
- Step 5: `MassTransitOutboxPublisher`, so that a lost connection is `Unavailable` and the stored traceparent is forwarded (section 7).
- Step 6: the new package `Princz.Outbox.Transport.Wolverine` (section 8). Update `PackageBoundaryTests` and the CLAUDE.md project count.

Still open from earlier:
- the gap that rows which are not JSON leave on `WolverineOutboxPublisher` (design section 8);
- a second design review;
- the owner's open calls (design section "Open calls for the owner");
- the failing SingleTable inbox allocation gate.

## 5. Rules that bit in this work

- Commit only when the owner asks, as one commit unless they ask for a split. Stage explicit paths, and add no AI attribution lines.
- A hook reformats `.cs` files after Edit or Write, so check `git diff`. The working tree uses CRLF line endings.
- Run the whole suite on both layouts (`OUTBOX_TEST_LAYOUT=Split`). Each run takes about 12 minutes; start it in the background.
- `mutation/stryker-core.json` does not exist on this branch, so there is no Stryker filter to update.
