# One message at a time for each key

Design, 2027-01-02, approved by the owner on the same day. Nothing of it is in the library yet; the steps are in the
[build plan](2027-01-02-one-message-at-a-time-per-key-build-plan.md). It is item B2 of the [implementation plan](2027-01-01-messaging-next-implementation-plan.md)
and covers MSG-3 and RMQ-9 of the performance guide. Prototypes of sections 4 and 5 ran in private copies, that of section 4 from `059e817c`.
Two independent reviews tried to refute it; their corrections are worked in.
MEASURED = run for this design. READ = seen in the code. REASONED = concluded, not run. Times come from a shared machine and are only leads.

## 1. Why

- **Waste.** All handlers of a group read before anything is committed. 16 messages that change one row by its version take 31 handler runs and
  31 batches, and 40 or 41 when more than one worker takes part (MEASURED). 16 are enough.
- **Counted attempts.** That contention also costs healthy messages their attempts. 256 messages for one row, a handler of 20 ms, three
  instances: 432 counted failures, and 9 messages had used 5 of them, so the next one makes a dead letter (MEASURED). With several instances a
  key reduces this for `IHandle<T>` to about a fifth (456 to 84 and 87, MEASURED). Only `IHandleInTransaction<T>` removes it.
- **Work that a version check cannot protect:** an insert "if there is none yet", a sum over rows, or a call to another system.

Some users run one instance and some run several. Both are supported, and the difference is part of the documentation (section 2).

**Not a goal:** to handle messages in the order in which they were sent. A message that failed comes back from the broker at least one second
later and behind the messages that wait, also with one instance (MEASURED in 14 ways of giving it back). So no name or text says "in order".

## 2. What the user writes and gets

```csharp
public sealed class ShipOrder : IHandle<OrderPlaced>, IHandle<OrderPaid>,
    IHandleByKey<OrderPlaced, Guid>, IHandleByKey<OrderPaid, Guid>
{
    public static Guid KeyOf(OrderPlaced message) => message.OrderId;
    public static Guid KeyOf(OrderPaid message) => message.OrderId;
    …
}
```

The only new public type:

```csharp
/// <summary>In one process, messages with one key are handled one at a time. With IHandleInTransaction&lt;T&gt; this holds for the
/// transactions of all instances.</summary>
public interface IHandleByKey<T, TKey> { static abstract TKey KeyOf(T message); }
```

The key may be a `Guid`, `int`, `long` or `string`, or the nullable form of one; `Guid` and `Guid?` count as one type. For an id type of your own,
return its value. Return null for a message that need not wait, never `Guid.Empty` or an empty string: those are one hot key. There is no option:
what a handler gets follows from its kind.

| | One instance: **only while one process runs** | Several instances, also during a rolling deployment |
|---|---|---|
| **`IHandle<T>` with a key** | One message of a key at a time. 16 messages of one row: 16 runs. | One at a time in **each** instance. Two instances can still handle one key together, so keep `ExecuteOne` with a version check: it protects the data. The later one runs again, and after three times in one delivery the attempt counts. |
| **`IHandleInTransaction<T>` with a key** | The same | Two transactions of one key never work towards a commit at the same time, in any instance, because PostgreSQL holds a lock for the key. |
| **Without a key** | As today | As today |
| **Order** | As received, until a message fails or comes back | None |
| **After a failure** | The next message of the key goes on. The failed one comes later. | The same |
| **After a crash, a lost connection or a deployment** | What was not acknowledged comes back, behind others | The same. The lock of a process that died is free at once, or when its running statement ends |
| **Cost** | No round trip. About 36 ns for each message, without `KeyOf` and the hash (lead). The bodies of a handler with a key are decoded one at a time | `IHandleInTransaction<T>`: one more command in the batch that is sent anyway |

Six things belong in the remarks, because they are not obvious:

1. **A rolling deployment runs two processes for a while**, also for a service with one instance. Keep `ExecuteOne` in `IHandle<T>`, or stop the old
   process first. With two instances and a plain `Execute` 128 of 256 updates were lost, without an error (MEASURED).
2. `KeyOf` only reads the message and never waits. It runs outside the time limit, and while it runs no worker of the receiver takes a message. One
   that blocked stopped all 40 other messages, and the health state stayed `Receiving` (MEASURED).
3. A handler that ignores its cancellation is left behind after its time limit, and the next message of its key begins. The old one can commit
   nothing, but its calls to other systems can overlap with the next one. Such calls need an idempotency key, as they do today. In
   `IHandleInTransaction<T>` the next one begins when PostgreSQL has ended the old transaction: by default 35 s after its last statement.
4. PostgreSQL releases the lock when a statement of the transaction fails, not when the handler returns (MEASURED). A handler that catches the
   error and goes on without a savepoint can overlap with the next one. It cannot commit.
5. Keys belong to one handler class. Two classes that change the same order do not wait for each other.
6. All instances must use the same database, as for the inbox, and the same `KeyOf`. While a deployment adds or changes a key, old and new
   instances do not wait for each other.

A handler for groups (`IHandleGroup<T>`, designed separately) may have a key. It gets the promise of `IHandle<T>`, and a key is at most once in a
group.

## 3. Approaches

**Inside a process**

| | 16 messages, one key | 16 keys | |
|---|---|---|---|
| Today | 31 to 41 runs | 1 batch | |
| **A. A table of the keys in work.** A message whose key is busy waits beside the buffer. | **16 runs, 16 batches** (MEASURED) | **1 batch** (MEASURED) when all 16 have arrived, else 2 or 3 | **Chosen.** About 184 lines in the prototype |
| B. A fixed worker for each key | 16 (REASONED) | about 7 batches (REASONED) | Small groups, a slow key blocks all keys of its worker, and about twice the code |
| C. Close the group when a key repeats (MSG-3 as written) | 51 to 58 runs, 4 to 7 counted failures (MEASURED) | 1 batch (REASONED) | Worse than today: other workers take the same key |

**Over several instances**

| | Result | |
|---|---|---|
| **A lock in PostgreSQL for the key**, in the batch that claims the marker | 300 messages, 5 keys, 3 × 8 workers: no overlap, no lost update. Without it about 290 overlaps and 211 to 223 of 300 updates lost (MEASURED, three runs) | **Chosen** for `IHandleInTransaction<T>` |
| The same for `IHandle<T>` | Needs an open transaction around the whole group, one more round trip, and a connection while the handlers run | No: that is what `IHandleInTransaction<T>` is for |
| `SELECT … FOR UPDATE` in the handler | Protects only a row that exists. The wait counts as handler time and can make a dead letter (MEASURED) | Stays possible without the library |
| Single active consumer of RabbitMQ | The second instance got 0 of 200 messages. A new one starts 1 to 3 ms after a stop began, while the old one still works. After a silent network failure both can work (MEASURED). Cannot be added to a queue later | No |
| A consistent-hash or modulus exchange with one queue for each instance | The broker gives each key one queue. The number of queues is fixed by hand | A page in the guide, if somebody asks for it |

## 4. Inside a process

`KeysInWork`, one for each receiver, null when its handler has no key. It has a lock and a table from the hash of a key to the messages that wait,
which are linked through a field of the pooled delivery.

1. **The worker reads the key**, in `TakeAsync`, before the message counts as taken. Not the callback of the client: user code would run on its
   thread. It happens under the turn of the receiver, hence remark 2. The decoded message stays on the delivery for the first run, so nothing is
   decoded twice. A later run decodes again, as today.
2. **The key is free:** the message joins the group. **It is busy:** the message waits. So a key is never twice in a group.
3. **When a message is settled**, its key goes to the first one that waits, and that one is written to the buffer. The buffer wakes a worker, so
   there is no second signal that could be lost. 400 messages of one key kept their order (MEASURED, nothing failed).
4. **Waiting messages** are not acknowledged, count in the prefetch and in `MaxBufferedBytes`, and go back uncounted at a stop.
5. **At the end of a session** everything that waits is dropped first, then the buffer is emptied. A message of a session that ends may not begin
   to wait; this is checked under the lock, and a session that is lost counts as one that ends (`_ending || _closed`, as in `TryTake`). Without the
   drop each reconnect with a busy key kept another prefetch of arrays: 32, 64, 96, 128
   (MEASURED). The prototype's other tests did not notice that, so this test is required.
6. **A handler that is left behind** frees its key when its message is settled (question 2).
7. **A spare delivery** is not decoded and has no key: decoding may be what killed the process, and no handler runs for it.
8. **`KeyOf` throws:** the message fails as if the handler had thrown, and the attempt counts. An unreadable body is a dead letter as today.
   **A null key:** the message waits for nobody.

Two keys with one hash wait for each other. That is safe and rare.

**A hot key.** Waiting messages fill the prefetch. Once all of it belongs to one key, the queue moves at the pace of that key: with 300 hot messages
in front and a prefetch of 128, 173 of them ran before the first other one; with 64 in front, none did (MEASURED). Three consequences:

- `IHandleInTransaction<T>` has a default prefetch of only 16. With a key it is `Concurrency` × 16, as for `IHandle<T>`: 128.
- The last message of a full prefetch of one key waits for all before it. After the consumer timeout, 30 minutes by default, RabbitMQ cancels the
  consumer and returns the messages uncounted, and the receiver connects again (broker side MEASURED on 4.4). No attempt is lost, but the whole
  prefetch is delivered again. With 128 messages of one key, a handler of more than 14 s reaches it.
- A lost connection counts one attempt for every message without an answer, also for those that only wait. `IHandle<T>` has this today.

The guide says: a slow handler with a hot key needs a smaller `Prefetch`.

There is **no limit for the messages that wait for one key**. One review asked for a quarter or half of the prefetch, and to give the rest back. A
message given back returns after a second and behind later ones. That would change the order with one instance too, and the hot key would be
delivered again and again: 876 deliveries in place of 120 in the comparable run with a lock that does not wait (MEASURED).

## 5. Over several instances, `IHandleInTransaction<T>`

One command between the limit and the insert of the marker, in the batch of the claim:

```sql
SELECT pg_advisory_xact_lock($consumer, $key) WHERE NOT EXISTS (<the marker of this message>)
```

- **First the key, then the marker, for ever.** Two releases with different orders deadlock when one message is delivered twice (MEASURED).
- **`NOT EXISTS`:** the repeated delivery of a finished message does not wait for the key: 8 ms in place of 1,812 (MEASURED).
- **`$key`** is a 32-bit hash of schema and key that is equal in all processes. `GetHashCode` of a string is not: each process has its own. That is
  why only four types are allowed. It is a small new function: FNV-1a as in `InboxConsumerId`, over the UTF-16 units of the schema, a zero unit, and
  then the 16 bytes of the `Guid` in big-endian order, the 4 or 8 bytes of the number in big-endian order, or the UTF-16 units of the string. It makes
  no string, and it may never change: two releases with different hashes do not exclude each other. The same hash serves section 4.
- **The form with two integers** cannot meet the two locks that the library has, which use one `bigint` (MEASURED).
- **The wait** has the limit that the claim has today, 5 s. After it the message goes back **uncounted**. Waiting can never make a dead letter.
- **The table of section 4 stands in front of it**, so at most one worker of an instance waits for a key. Without it a hot key took all workers, and
  half of the other messages waited 2.5 s or more in place of 56 ms (lead).
- **Only with `READ COMMITTED`.** A stricter level reads from a snapshot older than the lock and sees old data (MEASURED). A key together with
  `REPEATABLE READ` or `SERIALIZABLE` stops the start, with a text that says so.
- **The log:** a warning, at most once a minute for each queue as `UnknownNameLog` does it: "waited 5 s for the key or for the inbox table". Not
  `Debug`: the command reads the inbox table, so a migration that locks the table gives the same 55P03 as a busy key (MEASURED), and every
  message would go back without a visible line.
- **PgBouncer** in transaction mode works (MEASURED).

A handler that goes on sending statements after its time limit holds the lock until it returns: its transaction is never idle. The other messages
of the key wait 5 s and go back, again and again, uncounted. A process that is killed during a long statement holds the lock until the statement
ends, unless the server has `client_connection_check_interval`. Both go into the guide.

## 6. What stops the start

- A class has a key for one of its messages and none for another.
- Its `KeyOf` methods return different types, or a type other than the four and their nullable forms.
- `IHandleByKey<T, …>` without a handler for `T`. `AddHandlers` skips a class without a handler interface today, so it must pass on a class that has
  only a key. Otherwise the class is ignored without a word and its messages are never handled.
- A key with an isolation level above `READ COMMITTED`.
- A key with `TimeoutSeconds = -1`, also when it comes from the option for all handlers. One handler that hangs would never free its key, and its key
  would fill the prefetch: 0 of 40 other messages ran, and 40 of 40 without a key (MEASURED).

## 7. Where it changes

| File | Change | Lines (prototype or estimate) |
|---|---|---:|
| `IHandleByKey.cs` | new | 15 |
| `HandlerEndpoints.cs`, `HandlerRoute.cs`, `Delivery.cs` | find `KeyOf`, check it, read the key and keep the decoded message | 70 |
| `KeysInWork.cs` | new | 76 |
| the hash of section 5 | new | 20 |
| `MessagingBuilder.cs` | one condition in `AddHandlers`, the checks of section 6 | 15 |
| `RabbitMqReceiver.cs`, `RabbitMqSession.cs` | take, free, drop | 25 |
| the claim of `IHandleInTransaction<T>` | one command, the warning | 35 |
| Guide | the table of section 2, the hot key, the warnings of section 5 | 50 |

`GroupProcessor` for `IHandle<T>`, `BodyBudget` and the metadata format do not change.

## 8. Tests

In both layouts. **Bold** ones must be seen to fail on a version without the step they guard.

1. **16 messages of one key and row: 16 runs, 16 batches, no counted failure.** 16 keys: 1 batch; the test holds the worker until all 16 have
   arrived.
2. **No key twice at the same time** in 3,000 messages with random connection losses, failures and stops; nothing lost, doubled or kept.
3. **Arrays held over four reconnects while a key is busy** do not grow.
4. A stop while messages wait: all come back, none counted.
5. The array and the key are free after: success, failure, unreadable body, `KeyOf` that throws, group given back, spare delivery.
6. A handler left behind that waits without a statement: the next message of its key runs; after the old one ends nothing is held.
7. Two message types of one class share a key. Two classes do not.
8. **Two receivers, `IHandleInTransaction<T>`, 300 messages, 5 keys:** no overlap, no lost update. The same with `IHandle<T>` and `ExecuteOne`:
   the data are right. That it may overlap is documented and not tested.
9. **A repeated delivery of a finished message does not wait for the key.** A busy key longer than the limit: back, uncounted, one warning.
10. The hash has one fixed expected value for each of the four types, so that it cannot differ between processes or releases.
11. Each case of section 6, and a class that has only a key under `AddHandlers`.
12. A compressed body, a null key, and a filter together with a key.

**Gates.** The two warm allocation tests stay as they are for handlers without keys. By construction they gain null checks and no allocation. The plan
allows 10 B; the prototype's runs differ by more than that on this machine, so the proof needs a quiet host or the lowest of confirmed samples.
With a key: 0 B for the table (MEASURED with a constant key). `KeyOf` and the hash must add 0 B; that is not measured yet.

## 9. Left out

A limit for one key. Keys over several handler classes. Several keys for one message. A lock for `IHandle<T>`. Strict isolation with a key. Order
after a failure. Kafka and NATS.

**A separate weakness, not part of this:** a version check that fails three times in one delivery counts as a failed attempt, also when only other
messages of the row were faster. A key removes it within one process. Whether it should count at all is a question of its own.

## 10. Decisions of the owner, 2027-01-02

The name is `IHandleByKey<T, TKey>`. A handler that is left behind frees its key when its message is settled. The lock for several instances is part
of the first version. The questions as they were asked:

**1. What is the interface called?**
*Operation:* a service handles two messages of one order, and its class says what the order id is. *Assumptions:* the package is not published, so the
name is still free.
- *`IHandleByKey<T, TKey>`.* For: short, next to `IHandle<T>` in the list. Against: does not say what it does with the key, and looks as if it
  replaced `IHandle<T>`. Who forgets `IHandle<T>` gets an error at the start (section 6).
- *`IOneAtATime<T, TKey>`.* For: says the promise. Against: reads as if it held for all instances, which for `IHandle<T>` it does not.
- *`IOneAtATimePerProcess<T, TKey>`*, close to the name both reviews proposed. For: names the limit. Against: wrong for `IHandleInTransaction<T>`,
  where the promise holds over all instances.

Recommendation: `IHandleByKey<T, TKey>`, because the promise depends on the kind of handler and the table in the documentation states it.

**2. When does a handler that ignores its cancellation free its key?**
*Operation:* a handler hangs in a call for longer than its 30 s and the 5 s after it. Its message is given back, and others of the same order wait.
*Assumptions:* the old handler can commit nothing any more.
- *When its message is settled.* For: the queue goes on (in `IHandleInTransaction<T>` once PostgreSQL has ended the old transaction), and the limit
  of 8 such handlers still stops a receiver that is broken. Against: the calls
  of the old one to other systems can overlap with the next message.
- *When it ends.* For: no overlap in the process. Against: one that never ends blocks its key and in time the whole queue, and no limit notices.

Recommendation: when its message is settled.

**3. Is the lock for several instances part of the first version?**
*Operation:* a service with three instances handles payments of one account in `IHandleInTransaction<T>`. *Assumptions:* measured on a shared machine
with a simulated broker.
- *Build it.* For: the promise holds with one and with several instances, without a round trip; about 30 lines. Against: one more lock to explain.
- *Only describe it:* the user takes the lock in the first line of the handler. For: no code. Against: the wait counts as handler time and can make
  a dead letter, and nobody checks the isolation level.

Recommendation: build it.

## 11. Not checked

The library itself at a real consumer timeout of the broker. How much slower a handler becomes when its bodies are decoded one at a time. How many
more
acknowledgements are sent when an old message waits. The batch with the lock command was not measured for bytes, latency or WAL. Keys with compressed
bodies, filters, `Faulted<T>`, a database outage or a real loss of the broker. A cluster of brokers, and a PostgreSQL failover while a lock is held.
Npgsql 11. Sections 4 and 5 were each run, but never together. Several instances ran only with a simulated broker.
