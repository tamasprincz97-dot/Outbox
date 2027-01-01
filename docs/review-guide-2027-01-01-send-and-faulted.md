# Reviewer Guide — `Send` and `Faulted<T>` (`feat/messaging-send-and-faulted`)

Pull Request: https://github.com/tamasprincz97-dot/Outbox/pull/126
Base: `origin/main` (`0d754986`, after squash-merging PR 125).
Branch: `feat/messaging-send-and-faulted` (`583bd7d`) — clean cherry-pick of `wip/messaging-send` + `wip/messaging-faulted` + review fixes + combined tests + recovery-host stdout race fix.

---

## 1. Scope and Commit Structure

1. **Send to a named queue + OUT-2** (`fd9ed55`, `3373270`, `074f101`)
   - `OutboxPublishOptions.Queue`, `OutboxQueues.Add(...)`, `MessagingBuilder.SendsTo(...)`, `MessageContext.Send(...)`, `TransactionContext.Send(...)`, `RecordedEvent.Queue`.
   - Metadata v3 (`"v":3`, `"queue":"..."`) written only when `Queue` is set; older rows keep their bytes.
   - `IOutboxPublisher.SendsToQueues` (false by default): non-supporting publishers leave queue-targeted rows waiting without spending retries (counted in `outbox.unknown_type`, logged once).
   - `RabbitMqOutboxPublisher` / `RabbitMqIsolatingOutboxPublisher`: sends through the default exchange `""` with routing key = queue name, always `mandatory` (even for `AllowNoSubscribers` types); missing queue returns `OutboxPublishResult.MissingDestination`.
   - `IOutboxIsolatingPublisher.GetDestination(string)` (OUT-2): isolates hanging queues per queue name instead of per message type.

2. **`Faulted<T>` and library-managed delivery limit** (`8873ddc`, `253b7a7`, `ef10661`)
   - Implements the owner's 2027-01-01 decisions (`docs/design/2027-01-01-faulted-messages.md`, §7):
     - Queue argument `x-delivery-limit = DeliveryLimit + 1` (six attempts stay; the extra delivery is the spare delivery after a crash/disconnect on the last attempt and runs no handler).
     - Opt-in per failing service via `messaging.PublishFaults()`.
   - Wire name: `<name>.faulted` (max 127 bytes total, so `T` ≤ 119 bytes); `Faulted<Faulted<T>>` rejected at startup; `MessageTypeHelper.AllowNoSubscribers` enabled automatically for `Faulted<T>`.
   - Derived deterministic message id (`GroupProcessor.FaultId`): 48-bit timestamp from original message id + UUIDv7 version/variant + 74-bit SHA-256 over `"princz.faulted.v1"`, original id, **queue name**, and replay round (`x-death` count sum + max timestamp). New outbox row id from `OutboxMessageIds.New()`, derived id placed in metadata `messageId`.

3. **Post-join review fixes and combined tests** (`d299fdf`, `583bd7d`)
   - `HandlerRoute.WriteBody`: guard empty/whitespace JSON bodies (`if (!reader.Read()) return;`) and null `Decoder` so a spare delivery with a blank body never writes `"message":,`.
   - `OutboxQueues.EnsureAllowed`: stack-allocate `Span<byte> utf8 = stackalloc byte[MaxBytes]` instead of allocating a `byte[]` per write.
   - `HandlerTestResult.RecordedEvent.Name`: resolve `Faulted<T>` wire names via `MessagingNames.TryOf(Type)`.
   - `GroupProcessor.Faults.cs`: change `// ponytail:` to `// shortcut:`; return `Settlement.Return` in `WithoutFault` when `delivery.Round != default` (replayed messages have no spare delivery, so rejecting during a DB outage would exceed `x-delivery-limit` and lose the fault).
   - `RecoveryHost.RunAsync`: serialize `ready` and `holding` stdout writes with a `Lock` so pre-queued messages entering `OnHold` during `host.StartAsync()` cannot print `holding` before `ready`.

---

## 2. Critical Review Focus Areas

### Public API (cannot change after first package release)
- `OutboxPublishOptions.Queue`, `OutboxQueues.Add(params string[])`, `IOutboxPublisher.SendsToQueues`, `IOutboxIsolatingPublisher.GetDestination(string)`.
- `MessagingBuilder.SendsTo(params string[])`, `MessagingBuilder.PublishFaults()`, `MessageContext.Send`, `TransactionContext.Send`, `RecordedEvent.Queue`, `RecordedEvent.Name`.
- `Faulted<T>` JSON field names (`faultedMessageId`, `message`, `queue`, `reason`, `exceptionType`, `attempts`, `faultedAt`) and `FaultReason` enum serialized as strings.
  - **Open design point before first package:** adding a new `FaultReason` value later will fail deserialization on older subscribers unless handled as unknown/extensible.

### Correctness & Failure Rules
- **Metadata compatibility:** Verify `OutboxEventId.MetadataOf` keeps both `unlistedQueues` and `ownId` (scheduled messages with `Queue` preserve both `messageId` and `queue` in v3 metadata), and `OutboxMetadata.Difference` rejects a repeated standalone publish with a different `Queue`.
- **Mandatory flag on queues:** Verify `RabbitMqConfirmedChannel` keeps `mandatory: true` on default exchange `""` even when a type has `AllowNoSubscribers` (covered by `NoSubscribersTests.Direct091_AnExemptTypeForAQueue_IsRefusedWithoutTheQueue_AndArrivesWithIt`).
- **Faulted departures from initial design (intentional, verify acceptability):**
  1. No spare delivery when `x-death` is present (a local RabbitMQ shovel carries `x-delivery-count` along, so treating it as spare would skip the handler). Cost: a crash during the last attempt of a replay can dead-letter without a new fault.
  2. Replay round hashes `sum(count)` + `max(time)` from `x-death` (whole seconds; two replays in the same second can share an id).
  3. `TransactionEndedException` when fault storage fails dead-letters immediately and increments `inbox.faults_not_stored` (requeuing would ack via the committed marker and hide the loss).
  4. `UnreadableMessageException` when fault storage fails returns uncounted (`Settlement.Return`).
- **Upgrade notes:**
  - `x-delivery-limit` increased by 1 (`DeliveryLimit + 1`): existing queues from earlier unreleased builds must be deleted before starting the host.
  - `x-death` reason for exhausted handler failures is now `rejected` instead of `delivery_limit`.
  - Dispatchers must be upgraded to metadata v3 (with `OutboxQueues.Add` / `SendsTo`) before producers write `Queue` rows; version 0.2.0 ignores metadata and would publish to subscribers.

---

## 3. Verification Performed

- **Build:** `dotnet build Princz.Outbox.sln -c Release -nodeReuse:false` — **0 warnings, 0 errors**.
- **SingleTable (PostgreSQL 17.11, RabbitMQ 4.4):** **390 / 390 passed** (0 failed, 0 skipped), including:
  - `OutboxQueueTests`, `OutboxMetadataTests`, `OutboxIsolationTests`, `NoSubscribersTests`, `MessagingRegistrationTests`, `HandlerTestTests`, `GroupProcessorTests` (including `Faults`), `MessagingHostTests` (including `Queues`, `Faults`, combined `Send` + `Faulted<T>`, same-`ConsumerId` two-queue faults, compressed + source-generated JSON faults), `RabbitMqReceiverTests` (including `Faults`), `WarmReceiver_StaysInsideItsAllocationGate`, `WarmGroup_*` round-trip gates, and `WarmSequentialDispatch_AllocatesNothing`.
- **RabbitMQ 4.3 (`rabbitmq:4.3-alpine`, SingleTable):** **117 / 117 passed** (0 failed, 0 skipped) across `RabbitMqReceiverTests`, `MessagingHostTests`, and `MessagingUnknownNameTests`.
- **Split layout (`OUTBOX_TEST_LAYOUT=Split OUTBOX_TEST_SCHEMA=orders`):**
  - **336 / 336 passed** on `OutboxQueueTests`, `OutboxMetadataTests`, `OutboxIsolationTests`, `NoSubscribersTests`, `HandlerTestTests`, `GroupProcessorTests`, `MessageHeadersPathTests`, `OutsideMessageIdTests`, `RabbitMqIsolatingPublisherTests`, `OutboxDispatcherDetailTests`, and `WarmSequentialDispatch_AllocatesNothing`.
  - `MessagingRecoveryTests`: 11 / 12 passed before the `RecoveryHost.RunAsync` stdout race fix; `ProcessKilledInAHandler_AnotherHostFinishes` verified after the fix.

### Not Yet Run Locally (Run Locally or via PR CI)
- Full Split-layout run of `MessagingHostTests`, `MessagingTracingTests`, `MessagingUnknownNameTests`, `RabbitMqReceiverTests`, and full `MessagingRecoveryTests` (timed out at 10-minute command cap when batched together; run per class or via `docs/handover-2027-01-01-messaging-tests.sh`).
- Npgsql 11 (`bash ci/test-npgsql-11.sh`), PostgreSQL 18 (`postgres:18-alpine`), `masstransit-floor`, and `pack`.
- Remaining missing `Faulted<T>` design §5 tests (killed process at last attempt, connection lost at both last and spare delivery, repeated clean stops + 60 s outage at last attempt, partitioned outbox, old vs. new dispatcher).
- Allocation gate (`WarmReceiver_StaysInsideItsAllocationGate`) explicitly with `PublishFaults()` enabled in committed test code (previously measured manually as 1,874–1,909 B single / 787–819 B grouped of 16).
- Real-broker hanging-queue isolation test (currently tested with imitated and scripted brokers) and non-RabbitMQ transports one by one.
