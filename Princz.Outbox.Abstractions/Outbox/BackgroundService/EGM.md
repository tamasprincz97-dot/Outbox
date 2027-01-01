# Notifier and Publisher Contracts

## Overview
This directory defines the two contracts through which the outbox dispatcher talks to the outside. `IOutboxNotifier`
wakes the dispatch worker when new messages may be ready. `IOutboxPublisher` sends one stored message to a broker and
reports how that ended.

The result type matters as much as the interface. `OutboxPublishStatus` is the only information the dispatcher has when
it decides whether a message is completed, retried, dead-lettered or released, so a transport that reports the wrong
status spends retries or loses messages.

All types are public and are in the namespace `Princz.Outbox`. The directory has no runtime behavior apart from two
default interface methods and the result factories. The dispatcher, the worker and the in-process notifier that use
these contracts are in [Princz.Outbox/Outbox/BackgroundService](../../../Princz.Outbox/Outbox/BackgroundService/EGM.md).
The rules below are documented obligations unless they say that the code enforces them.

## Interface
- `IOutboxNotifier` wakes the fresh-lane worker. Producers signal after a durable commit, and the worker waits.
  [IOutboxNotifier.cs:IOutboxNotifier]
- `SignalNewMessages()` says that new messages may be ready. [IOutboxNotifier.cs:SignalNewMessages]
- `Wake()` is the worker's own wake-up, used at startup, on a poll and after an error. Its default implementation calls
  `SignalNewMessages`. [IOutboxNotifier.cs:Wake]
- `WaitAsync(CancellationToken ct)` completes when a signal has arrived since the previous wait completed, or at once
  when one is pending. [IOutboxNotifier.cs:WaitAsync]
- `IOutboxPublisher.PublishAsync(OutboxStoredMessage message, CancellationToken ct = default)` sends one message and
  returns an `OutboxPublishResult`. [IOutboxPublisher.cs:PublishAsync]
- `IOutboxPublisher.PublishAloneAsync` republishes a message that another message interrupted. Its default
  implementation calls `PublishAsync`. [IOutboxPublisher.cs:PublishAloneAsync]
- `IOutboxPublisher.SendsToQueues` is false by default: the dispatcher then never hands over a row that names a queue. A
  publisher that returns true must send such a row to `OutboxStoredMessage.ReadQueue()` and nowhere else, `PublishBatchAsync`
  included. [IOutboxPublisher.cs:SendsToQueues]
- `IOutboxBatchPublisher` extends `IOutboxPublisher` with `PublishBatchAsync(messages, results, maxInFlight, ct)`, which
  sends a whole batch in one call. [IOutboxPublisher.cs:PublishBatchAsync]
- `OutboxPublishStatus` has the values `Failed` = 0, `Published` = 1, `Rejected` = 2, `Unavailable` = 3, `Outage` = 4,
  `Interrupted` = 5, `NotSent` = 6, `UnknownType` = 7 and `NoAnswer` = 8. [IOutboxPublisher.cs:OutboxPublishStatus]
- `IOutboxIsolatingPublisher` extends `IOutboxPublisher` with `GetDestination(typeId)`, `GetDestination(queue)`
  (`queue <name>` by default) and `PublishWithinAsync(message, limit, ct)`, the only call that may return `NoAnswer`. Its remarks state what the publisher does at the limit.
  [IOutboxIsolatingPublisher.cs:PublishWithinAsync]
- `OutboxPublishResult(Status, Error, RetryAfter)` is the outcome of one message. It has a static property or factory
  method for each status. [IOutboxPublisher.cs:OutboxPublishResult]
- `OutboxPublishResult.DestinationMissing` (init only) marks an `Unavailable` result whose destination the transport
  reports missing; `OutboxPublishResult.MissingDestination(error)` creates one. [IOutboxPublisher.cs:DestinationMissing]

## Invariants
- `PublishAsync` reports `Published` only when the transport has accepted the send, because the dispatcher marks such a
  message as completed. [IOutboxPublisher.cs:IOutboxPublisher]
- A publisher returns a result for every outcome that it can classify, and throws only for bugs and cancellation. The
  dispatcher charges an unexpected exception to the message as `Failed`, and treats an `OperationCanceledException` at
  the publish deadline as `Unavailable`. [IOutboxPublisher.cs:IOutboxPublisher]
- A publisher must be safe to call concurrently. Up to `PublishParallelism` single publishes of one batch run at once
  (16 by default), and overlapping fresh batches and the retry lane call the same instance, `PublishBatchAsync`
  included. [Princz.Outbox/Outbox/BackgroundService/OutboxDispatcher.cs:PublishInWindowAsync]
- `Failed` charges an attempt. The message waits `RetryAfter` when it is given and not negative, and the configured
  interval otherwise, and is dead-lettered when its last attempt fails. [IOutboxPublisher.cs:Failed]
- `Failed` is the zero value of the enum. A result that a publisher never set is therefore retried and not completed.
  [IOutboxPublisher.cs:Failed]
- `Rejected` dead-letters the message at once, whatever attempts remain. Use it only for a permanent rejection of that
  message. [IOutboxPublisher.cs:Rejected]
- `Unavailable` is charged like `Failed` when another message of the same batch was published, or when the message is a
  due retry and the dispatcher's own fresh lane is not in an outage. Otherwise it counts as an outage and the message
  spends no retry; `Failed` messages of the same batch are
  still charged. `OutboxOptions.ChargeUnavailableAfter` can put a time limit on that exemption.
  [IOutboxPublisher.cs:Unavailable]
- With `DestinationMissing`, an uncharged `Unavailable` row is treated like an `UnknownType` row: deferred when such rows
  fill half of a full fresh read, and always in the due lane, where it is charged only when its retry count is above
  zero. Set it only in a publisher with more than one destination; with one, a missing destination stops every message
  and must stay a plain `Unavailable` or an `Outage`. [IOutboxPublisher.cs:DestinationMissing]
- `Outage` means a broker-wide outage that does not depend on the message. It is never charged, and dispatch pauses.
  [IOutboxPublisher.cs:Outage]
- The text of an `Unavailable` or `Outage` result that is not charged is logged once per reason, so it must hold no
  secret and no value that changes from message to message or batch to batch; such a value repeats the warning for each
  batch. The text of a missing destination may name the destination. [IOutboxPublisher.cs:OutboxPublishResult]
- Once the host is stopping, an `Unavailable` or `Outage` result and an `OperationCanceledException` release the message
  without a retry and do not count as an outage. `Failed` and `Rejected` are still recorded.
  [Princz.Outbox/Outbox/BackgroundService/OutboxDispatcher.cs:abandonToken]
- `NotSent` releases the message without a retry. `UnknownType` releases or defers it without a retry, and is counted
  in the metric `outbox.unknown_type`. [IOutboxPublisher.cs:UnknownType]
- A publisher whose messages share a transport resource reports the messages that another one broke as `Interrupted`.
  The dispatcher then republishes them one at a time through `PublishAloneAsync`. It stops when one of them finds the
  broker unavailable or the publish limit passes, and releases the rest without a retry.
  [IOutboxPublisher.cs:Interrupted] [Princz.Outbox/Outbox/BackgroundService/OutboxDispatcher.cs:PublishAloneAsync]
- A message that `PublishAloneAsync` held back until the deadline and never sent is reported as `NotSent`.
  [IOutboxPublisher.cs:PublishAloneAsync]
- While `PublishAloneAsync` runs, no other send of the publisher, from any batch, may be able to make it fail. A failure
  there is charged to this message, also when the result is `Interrupted`. [IOutboxPublisher.cs:PublishAloneAsync]
- A publisher that reports `Interrupted` should override `PublishAloneAsync`. With the default body a concurrent batch
  can interrupt the retry and spend the message's attempts. [IOutboxPublisher.cs:PublishAloneAsync]
- `RetryAfter` is a hint for `Failed` only. It replaces the configured delay while attempts remain and never adds an
  attempt. [IOutboxPublisher.cs:RetryAfter]
- The cancellation token is valid only until the returned task completes. The dispatcher reuses it for later phases and
  batches, so a publisher that keeps it can see the deadline of another batch. [IOutboxPublisher.cs:CancellationToken]
- `PublishBatchAsync` writes each outcome to the same index of `results`. An entry that it leaves unwritten keeps the
  caller's value, which the dispatcher presets to `NotSent`. [IOutboxPublisher.cs:results]
- At most `maxInFlight` messages of a batch may be sent and not yet settled at any time. A message that was sent but not
  settled when the token is canceled must be reported as `Unavailable`. [IOutboxPublisher.cs:maxInFlight]
- `PublishBatchAsync` must not return or throw while a send can still read a message's content, unless it holds the
  content through `OutboxStoredMessage.ContentLease`. The payload memory is reused after the batch ends.
  [IOutboxPublisher.cs:ContentLease]
- An exception from `PublishBatchAsync` other than cancellation fails the whole dispatch, and no outcome of the batch is
  saved, so messages that were already sent are sent again. [IOutboxPublisher.cs:PublishBatchAsync]
- The batch path is used only with `OutboxOptions.BatchPublish` and for more than one message. A batch publisher must
  still implement the single calls, which serve batches of one, `PublishAloneAsync` and a `PublishParallelism` of 1.
  [IOutboxPublisher.cs:IOutboxBatchPublisher]
- `SignalNewMessages` must not throw or block, because it runs after the producer's commit.
  [IOutboxNotifier.cs:SignalNewMessages]
- `Wake` must reach only the waiter of this process. A notifier whose signal leaves the process must override the
  default. [IOutboxNotifier.cs:Wake]
- Signals coalesce: any number of signals before a wait complete one wait. A missed signal costs latency only, because
  the worker also polls at `OutboxOptions.PollInterval`. [IOutboxNotifier.cs:IOutboxNotifier]

## Side Effects
- None

## Verification
- Run: `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release` from the repository root. The test project
  needs Docker, because it uses Testcontainers.
- Run:
  `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release --filter "FullyQualifiedName~OutboxPublishResultTests|FullyQualifiedName~OutboxDispatcherContractTests|FullyQualifiedName~OutboxDispatcherBatchPublisherTests|FullyQualifiedName~OutboxNotifierTests"`
  from the repository root, for the tests that cover this directory.
