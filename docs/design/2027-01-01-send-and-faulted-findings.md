# `Send` and `Faulted<T>`: what they do, what is wrong, and how to fix it

State: [PR 126](https://github.com/tamasprincz97-dot/Outbox/pull/126) at `583bd7d2`, not merged, all seven CI jobs green. The fixes below are **not** in its code.
They are in [one patch](2027-01-01-send-and-faulted-fixes.patch) beside this page. The decisions behind `Faulted<T>` are in [its design](2027-01-01-faulted-messages.md).

## 1. The feature

```csharp
services.AddMessaging(m => m.SendsTo("billing.charge-card").PublishFaults() /* … */);

context.Send(new ChargeCard(order), "billing.charge-card");        // one queue, and not the subscribers
public sealed class CancelOrder : IHandle<Faulted<ChargeCard>> …   // a handler elsewhere gave up
```

**`Send`.** The queue name travels in the metadata of the outbox row (version 3). Only names given at the start are accepted. The message goes through
the default exchange and is always `mandatory`. With `DestinationTimeout` a hanging queue pauses only its own rows. A publisher that cannot send
to a queue leaves the row waiting.

**`Faulted<T>`.** With `DeliveryLimit` 5 a handler gets six attempts. What happens at the last one:

| At the last attempt | What follows |
|---|---|
| The handler fails | The library stores a `Faulted<T>` in the outbox, then rejects the message, which becomes a dead letter |
| The process or connection ends | The broker delivers once more, the *spare delivery*. No handler runs. The fault is stored with the reason `ConnectionLost` |
| The handler fails and no fault can be stored now | The message is rejected and counted, which leads to the spare delivery. That one waits until the fault can be stored |
| Any of these, for a message that was a dead letter before (a *replay*) | There is no spare delivery. **Findings 1 and 2 are here** |

## 2. The faults

Measured on RabbitMQ 4.4 and PostgreSQL 17 with `DeliveryLimit = 1`, so two attempts are right. The handler always failed, and PostgreSQL refused the
fault with `53100` for 12 seconds.

| Message | Handler runs | Afterwards |
|---|---|---|
| Never a dead letter | 2 | fault stored, but with the reason `ConnectionLost` (finding 3) |
| `x-death` of its own queue | **101** (finding 1) | fault stored |
| `x-death` of another queue | **3** (finding 2) | **dead letter without a fault** |

The 101 comes from the short pauses of the test (1 ms and 100 ms). With the default settings it is slower, but it has no limit either.

### Finding 1, must fix: a replay runs its handler without a limit

- **Where:** `GroupProcessor.Faults.cs`, `WithoutFault`, the line `_ when delivery.Round != default => Settlement.Return`.
- **Cause:** a return is not counted, and a replay has no spare delivery. So the same last attempt comes again, with its handler.
- **When:** the handler fails for a reason of its own while the outbox insert fails for another: a missing right, a missing partition, a full disk.
- **Effect:** a payment or an email of the handler repeats for as long as the outage lasts. The log says that the handler does not run.

### Finding 2, must fix: a fault is lost and nobody is told

- **Where:** the same line, and `RabbitMqReceiver.ReadCount`.
- **Cause:** `Round` counts only the `x-death` entries of its own queue. For a dead letter that was moved to another queue it is zero, so the code
  expects a spare delivery. `ReadCount` gives none to any message with `x-death`.
- **Effect:** the broker ends the message with `delivery_limit`. There is no fault and no count in `inbox.faults_not_stored`, and the log says that
  the message comes again until the fault is stored.

### Finding 3, should fix: `ConnectionLost` is not always true

- **Where:** `Faulted.cs`, `FaultReason.ConnectionLost`.
- **Cause:** the spare delivery also follows when the handler failed and only the fault could not be stored. The real error is gone by then.
- **Effect:** somebody looks for a crash that never happened.

### Finding 4, before the first package: a new reason breaks older subscribers

- **Where:** `Faulted.cs`, the converter of `FaultReason`.
- **Cause:** the reason is sent as text, and an unknown text is an error.
- **Effect:** the older subscriber cannot read the whole message, which becomes a dead letter there.

### Small ones

- **Finding 5:** the design of `Faulted<T>` was only on `wip/messaging-handover`, which is to be deleted. It is now beside this page.
- **Finding 6:** the text of PR 126 says "0 warnings". A clean build of the test project and what it needs shows 649 warnings and no error. Whether the
  pull request added any was not checked. Correct the text.

## 3. The fixes

| Finding | Change |
|---|---|
| 1, 2 | `Delivery.IsReplayed`, set for every message with `x-death`. Such a message is a dead letter at once when its fault cannot be stored, with an error in the log and a count in `inbox.faults_not_stored`. The short way for the rest of a group (`if (_outage)`) counts as well |
| 3 | The description of the value and the guide name both causes. The behaviour stays |
| 4 | `FaultReason.Unknown = 0` and a `FaultReasonConverter` that reads any unknown text as that. It is public, because source generated JSON of an application names it |

**One choice belongs to the owner.** For a replay during an outage there are three ways:

| Way | Advantage | Disadvantage |
|---|---|---|
| Return it (now) | The fault is stored in the end | The handler runs without a limit |
| Reject it with a count | Ends by itself | One more run of the handler, and the broker ends it without a count or a true log line |
| Dead letter at once, counted (in the patch) | The handler keeps its limit; the loss can be seen and alerted on | The subscribers hear nothing of this round |

Recommended is the third: the message is safe in the dead-letter queue and can be sent again, while a repeated payment cannot be taken back.

### Apply and check

On `feat/messaging-send-and-faulted`, with these files present:

```bash
git apply docs/design/2027-01-01-send-and-faulted-fixes.patch
```

```bash
dotnet build Princz.Outbox.Test -c Release -nodeReuse:false
```

```bash
dotnet test Princz.Outbox.Test -c Release --no-build --filter "FullyQualifiedName~GroupProcessorTests|FullyQualifiedName~RabbitMqReceiverTests|FullyQualifiedName~MessagingHostTests"
```

The patch also changes the guide, the monitoring page and the design. Its tests:

- `ReplayWhileNoFaultCanBeStored_EndsAfterItsLastAttempt`: a real broker, `x-death` of the own and of another queue
- `ReplayedLastAttempts_WhileNoFaultCanBeStored_AreDeadLetters_AndEachIsCounted`: replaces the test that expected the return
- `ReasonOfANewerSender_CanBeRead`

**Checked with the patch:** 275 of 275 in the default layout (group processor, receiver, host, tracing and `HandlerTest` tests) and 105 of 105 in the Split layout (group
processor and three receiver tests, two cases each). **Not checked with it:** the rest of the suite, RabbitMQ 4.3, PostgreSQL 18, Npgsql 11.

### Still without a test

A process that is killed at the last attempt; a connection lost at the last and at the spare delivery; many clean stops and a 60 s outage at the last
attempt; a partitioned outbox; an old and a new dispatcher together; the allocation gate with `PublishFaults()`; a queue that really hangs.

## 4. Work that can start beside this

The fixes touch `Princz.Messaging` (`Delivery`, `Faulted`, `GroupProcessor.Faults`), `RabbitMqReceiver`, their `…Faults.cs` tests and three pages.

| Step | Start from | Why it does not conflict |
|---|---|---|
| Correct how `ArrayWriter_CommitOnAnotherConnection_AllocatesNoMoreThanOnTheSame` measures. It fails now and then, also on `main`. Keep the limit | `main` | One test |
| Guide for moving a service from MassTransit to `Princz.Messaging`, both directions | `main` | A new page |
| Design of sagas (M4): tables, lock order with the inbox markers, timeouts | `main` | A new page, no code |
| Prepare the packages: metadata, `ci/pack-release.sh`, a pack check. Publish nothing | `main` | Project files and CI |
| The missing tests above, in new files | PR 126 | New files only. A test of a replay must wait for the fixes |
| Recurring messages (M3) | after PR 126 | Schedule code only. First the owner decides: cron texts or only intervals |
| Harness in memory (M2) | after PR 126 | Mostly new files, small changes in `MessagingBuilder` |

**Not at the same time:** filters, order by key and group handlers. They change `GroupProcessor` and the routes.
