# One message at a time for each key: build plan

**Goal:** a handler class with `IHandleByKey<T, TKey>` handles messages of one key one at a time: in one process for `IHandle<T>`, and over all
instances for `IHandleInTransaction<T>`.

**Spec:** [the approved design](2027-01-02-one-message-at-a-time-per-key.md). Where this plan is silent, the design decides.

**Base:** the branch of pull request 131 (`592fbe57`), because both change the receiver and the allocation tests.

## Rules for every task

- .NET 10, Npgsql 10.0.3, PostgreSQL 17, RabbitMQ 4.3 or later. No new package. One new public type: `IHandleByKey<T, TKey>`.
- A handler without a key pays null checks only: the two warm allocation tests stay green unchanged.
- No text, name or log line says "in order".
- Test first, seen to fail for the stated reason. Each task ends with the messaging tests green in both layouts (default, and
  `OUTBOX_TEST_LAYOUT=Split OUTBOX_TEST_SCHEMA=orders`) and one commit.
- `GroupProcessor` for `IHandle<T>`, `BodyBudget` and the format of the metadata do not change.

## Cases that are easy to miss, each with its test below

1. A class that has only `IHandleByKey` is found by `AddHandlers` and refused (task 1).
2. A handler without a key gives a message whose claim batch has no extra command, and a null key takes no lock (task 3).
3. A session that is lost while a message wants to wait: nothing is kept and nothing throws (task 2).
4. A migration that locks the inbox table leaves a visible warning (task 3).
5. A busy key and four reconnects: the number of rented arrays does not grow (task 2).

## Task 1: the interface, the hash and the checks at the start

**Files.** Create `Princz.Messaging/IHandleByKey.cs`, `Princz.Messaging/KeyHash.cs`. Change `MessagingBuilder.cs`, `HandlerEndpoints.cs`,
`HandlerRoute.cs`, `Delivery.cs`. Tests: `MessagingRegistrationTests.cs`, new `MessagingKeyTests.cs`.

**Produces**

```csharp
public interface IHandleByKey<T, TKey> { static abstract TKey KeyOf(T message); }

internal static class KeyHash              // no allocation, and never changed
{
    internal static uint Seed(string schema);          // FNV-1a over the UTF-16 units, low byte first, then one zero unit
    internal static int Of(uint seed, Guid key);       // 16 bytes, big-endian
    internal static int Of(uint seed, int key);        // 4 bytes, big-endian
    internal static int Of(uint seed, long key);       // 8 bytes, big-endian
    internal static int Of(uint seed, string key);     // UTF-16 units, low byte first
}

// Delivery
internal int? Key { get; set; }
internal object? Message { get; set; }         // decoded for the key, for the first run only
internal Exception? KeyFailure { get; set; }
// HandlerRoute
internal Func<object, int?>? KeyOf { get; set; }   // null when the class has no key
internal void ReadKey(Delivery delivery);          // does nothing for a spare delivery; an error goes to KeyFailure
```

**Steps**

1. `KeyHash_HasFixedValues`: one literal for each of the four types with the schema `outbox`, worked out once with a program outside the library; the
   schema `orders` gives another value. `KeyHash_AllocatesNothing`: 0 B for each type.
2. Registration tests. Each case of section 6 of the design throws `InvalidOperationException` at the start and names the class: a key for one message
   and not for another; two key types; a key type outside the four (`decimal`, a record); `IHandleByKey` for a message that is not handled; isolation
   `RepeatableRead`; `TimeoutSeconds = -1` on the class, and no limit from the option of all handlers; a class that has only a key, added by
   `AddHandlers`. `Guid` and `Guid?` in one class start.
3. Route tests: the first run gets the object that `KeyOf` saw; the second run decodes again; `KeyOf` that throws makes the run fail with that error;
   an unreadable body stays an `UnreadableMessageException`; a spare delivery calls nothing.
4. Remarks of the interface: points 1, 2, 3, 5 and 6 of section 2 of the design, short, and the sentence about null and `Guid.Empty`.

The check of the time limit uses the limit that the receiver resolves, not only the attribute.

## Task 2: keys in the receiver

**Files.** Create `Princz.Messaging.RabbitMq/KeysInWork.cs`. Change `RabbitMqReceiver.cs`, `RabbitMqSession.cs`. Tests: new
`RabbitMqReceiverTests.Keys.cs`, one in `MessagingHostTests.Keys.cs`.

**Consumes** `Delivery.Key`, `HandlerRoute.KeyOf`, `HandlerRoute.ReadKey`.

**Produces**

```csharp
internal sealed class KeysInWork(ChannelWriter<RabbitMqDelivery> buffer)
{
    internal int Count { get; }
    internal bool TryBegin(RabbitMqDelivery delivery);          // false: it waits here now
    internal void End(RabbitMqDelivery delivery);               // gives the key to the next one, through the buffer, under the lock
    internal List<RabbitMqDelivery> DropWaiting();              // at the end of a session, before the buffer is emptied
}
// RabbitMqSession
internal bool IsEnding { get; }                                 // _ending || _closed, as TryTake
```

`TakeAsync` reads the key and calls `TryBegin` before `Session.TryTake`. `ReturnBody` frees the key. A handler that is left behind frees it after its
message is settled. The default prefetch of an `IHandleInTransaction<T>` with a key is `Concurrency` × 16.

**Tests** (design section 8, numbers in brackets)

- `SixteenMessages_OfOneKey_RunOnceEach` (1): 16 runs, 16 batches, 0 counted failures. `SixteenKeys_ShareOneBatch`: 1 batch; the worker is held until
  all 16 are in the buffer.
- `Keys_AreNeverTwiceInWork_ThroughLossesAndFailures` (2): 3,000 messages, fixed seeds, groups of 1 and 16; nothing lost, doubled or kept; the table
  and the rented arrays are empty at the end.
- `Reconnects_WhileAKeyIsBusy_KeepNoMoreArrays` (3): four reconnects, the count after the fourth equals that after the second. Fails without `DropWaiting`.
- `Stop_GivesBackWhatWaits_Uncounted` (4). `EveryEnd_FreesKeyAndArray` (5), a theory over the six ends. `LeftBehind_LetsTheNextOneRun` (6).
- `TwoMessageTypes_ShareAKey` and `TwoClasses_DoNot` (7). `NullKey_WaitsForNobody`, `CompressedBody_HasAKey`, `Filter_RunsAroundAKeyedHandler` (12).
- `LostSession_RefusesToWait`: `TryBegin` with a closed session returns true and keeps nothing. Fails with `_ending` alone.
- `Prefetch_OfAKeyedTransactionHandler_Is128`.

## Task 3: the lock of PostgreSQL

**Files.** Change `NpgsqlTransactionClaim.cs`, `GroupProcessor.Transaction.cs`, the log of the processor. Tests: `TransactionHandlerTests.Keys.cs`, the
tests of the claim.

**Produces** `NpgsqlTransactionClaim(string schema, int consumerId, int lockWaitMilliseconds, int? idleMilliseconds, bool hasKey)` and
`TryClaimAsync(connection, transaction, Guid messageId, int? key, ct)`.

With `hasKey` one command stands between the limit and the insert:
`SELECT pg_advisory_xact_lock($1, $2) WHERE NOT EXISTS (SELECT FROM <schema>.inbox_messages WHERE message_id = $3 AND consumer_id = $1)`.
The function is strict, so a null key takes no lock and needs no second batch. The key comes before the marker and that never changes; the code says why.

**Tests**

- `TwoReceivers_NeverOverlapOnAKey` (8): 300 messages, 5 keys, two processors with their own sources, a value that is read and written back: 0 lost.
  Fails without the command.
- `FinishedMessage_DoesNotWaitForItsKey` (9): the key is held elsewhere, the repeated delivery is acknowledged in less than 1 s. Fails without `NOT EXISTS`.
- `BusyKey_GoesBackUncounted`: after the limit `Settlement.Return`, no counted attempt, one warning; a second one within a minute writes none.
- `LockedInboxTable_IsLogged`: `LOCK TABLE … IN ACCESS EXCLUSIVE MODE` elsewhere gives that warning.
- `NullKey_TakesNoLock`, and `HandlerWithoutKey_SendsNoKeyCommand` (the number of commands in the batch).
- `WarmMessage_IsThreeRoundTrips` also for a handler with a key.

The warning says: waited 5 s for the key or for the inbox table. At most once a minute for each processor's queue.

## Task 4: both parts together, and the guide

- `Instances_TwoReceivers_ThroughRabbitMq`: two hosts on one queue, `IHandleInTransaction<T>` with a key, one host stopped in the middle: every
  message handled once, no overlap. The same with `IHandle<T>` and `ExecuteOne`: the data are right.
- `WarmGroup_WithAKey_AllocatesNoMore` against the same handler without one: at most 10 B more for each message, the lowest of confirmed samples.
- The **bold** tests are seen to fail on a version without the step they guard, one after another; the commit message names which.
- The guide of the messaging library: the table of section 2 of the design, the hot key with `prefetch × time of the handler`, the two warnings of
  section 5, and what changes during a deployment.
- The whole suite in both layouts, and Npgsql 11.

## Done when

All tests of tasks 1 to 4 pass in both layouts, the allocation tests without a key are unchanged, and a review that did not build it has tried to lose
a message, to handle a key twice and to keep an array.
