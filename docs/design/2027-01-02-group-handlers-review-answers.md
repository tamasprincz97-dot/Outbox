# Group handlers: what the review changes in the design

2027-01-02. The design is `2027-01-02-group-handlers.md`. A review gave ten findings. Each was checked against the code of `53cdd530`. This page says what has to change in the design before `IHandleGroup<T>` is built. Nothing of it is built, and the design itself is not edited yet.

**MEASURED** ran on PostgreSQL 17.11 with Npgsql 10.0.3. **MODEL** is a small program that plays the rules through, not library code. **REASONED** did not run.

## 1. Answers

| # | Finding | Answer |
|---|---|---|
| 1 | A copy that was counted before can lose its last attempt in a shared run | Right. A message joins the shared run only when no delivery of its id in the group has `Counted > 0`. MODEL: 0 of 666 orders go wrong, 276 of 666 with the rule of the design |
| 2 | An old context or view can reach new work | Right. Each run, shared or alone, gets a new view and a new context, which are never opened again. The processor holds the run object in the solo phase too, so that it can close it for a handler that was left behind |
| 3 | A check at the entry is not enough for a call in flight | Right, and today's `IHandle<T>` has the same fault. See section 3 |
| 4 | `Fail` needs a provisional state and an order | Right. See section 2. Two cases are easy to miss: a database outage given to `Fail` after another reason still counts as an outage, and a group of one follows the same order |
| 5 | Decoding can change the group | Right. Each decode has its own `HandlerWatch.Begin/End`, and the handler has one more. After `End` says false, no delivery is touched |
| 6 | The removal of markers limits the promise about duplicates | Partly. The limit is there and documented: `InboxRetentionDuration`, 32 days. The design links to it |
| 7 | A timeout uses up the minute of the group | Right. The solo phase always gets a minute of its own, whatever ended the shared run. Use a new field `_budget`; `_started` stays for the metric. MODEL: a handler with a limit of 120 s and 100 messages that throws after 114 s needs 54 groups and 76.5 minutes with a restart only after timeouts, and 2 groups and 4.7 minutes with this rule. The warning is limited for each queue, on the `GroupRoute` |
| 8 | Keys need a test of their life and an example for several instances | Right. See section 4 |
| 9 | Group operations should be visible before the API is fixed | **Open, the owner decides.** See section 5 |
| 10 | The allocation limit needs a baseline | Right. Drop the 600 B. See section 6 |

Three sentences for the documents:

- Use a `DeliveryLimit` of 2 or more for group handlers. With 1, a neighbour that a shared hang charged once is at its last attempt.
- `Fail` cannot tell which database is away. An error of another database belongs in an exception of your own without it as `InnerException`; otherwise the whole group goes back uncounted.
- `RabbitMqMessagingOptions.cs:39` says that a group takes up to `GroupSize` times the limit of the handler. That is too little today: it is `GroupSize + 3` times. For a group handler it is 2 minutes plus 4 times the limit, and twice that for a message that waits in the buffer.

## 2. The corrected flow

```text
// run: a new object for each call, also for a group of one: view, context, Members, Names, Outage, open flag.
// Fail(reason): EnsureOpen; Names.TryAdd; if IsDatabaseAway(reason) then Outage ??= reason
// Shareable(d): IsOpen(d), and no delivery of d.MessageId in the group has Counted > 0

ProcessAsync:
  _budget = _started
  if GroupRoute and count(Shareable) >= 2 { await TryAsGroupAsync; _budget = now }   // IsOverTime reads _budget
  if not _returned: TryAloneAsync      // as today; it also sets _run, with one member, around its handler

TryAsGroupAsync:
  while count(Shareable) >= 2 and not IsOverTime
    EndRecording(); end the scope; run = new
    foreach d where Shareable(d)
      _current = d; _watch.Begin(ct); try m = Decode(d) catch e
      if not _watch.End(out late) { _returned = true; return }        // touch no delivery
      if late and not IsDatabaseAway(e): e = OverTime(e)
      if ct is canceled { GoBack(e, false); return }
      if IsDatabaseAway(e) { GoBack(e, true); return }
      if e != null: d.Failure = e   else run.Add(d, m)
    if run.Count < 2 return                                           // 0: nothing left. 1: alone
    _current = run[0]; _run = run; token = _watch.Begin(ct)
    try { scope; await handler(run, token) } catch thrown
    run.Close()
    if not _watch.End(out late) { _returned = true; return }          // the names stay on the run
    _run = null
    if ct is canceled { GoBack(thrown, false); return }
    if (IsDatabaseAway(thrown) ? thrown : run.Outage) is {} away { GoBack(away, true); return }
    if late { Warn(OverTime(thrown)); return }
    if run.Names.Any { copy the reasons to Failure; if thrown != null Warn(thrown); continue }
    if thrown != null { Warn(thrown); return }
    foreach d in run: _batch.Keep(d.MessageId)
    if not await SendSharedAsync() return

SendSharedAsync, as SendAsync, but:
  committed                         -> acknowledge all; false
  marker conflict                   -> found = FindStoredAsync(ids); EndRecording(); SetDone(found); return found.Count > 0
  stop, outage, marker error, deployment fault, deadlock more than 3 times -> GoBack; false
  any other error (before OwnerOf)  -> Warn(error); false

SettleLeftBehindAsync(lost):
  if lost._run is {} r { r.Close(); each member.Failure = OverTime }   else lost.Current.Failure = OverTime
```

A group of one throws in this order: the outage, thrown or given; then the named reason; then what was thrown.

`_run` is null outside `Begin` and `End` of a handler. Otherwise this case charges a healthy message: a shared run of A, B and C throws, A commits alone, B hangs alone, and C gets the timeout too.

## 3. Calls that arrive late, also in today's library

A handler that returns without awaiting a call, or that uses its context from two threads, breaks the rule "await everything that uses the context". Today that is not always refused. MEASURED with today's code:

- 40 handlers that recorded from two threads at a time: 12 committed, and 10 of those were damaged **without an error**: 21 statements were missing.
- An event of message A was stored by the transaction of message B, with the content of B, and it was not valid JSON.

Branch `wip/late-calls-prototype` has the reproduction and five ways to refuse it, chosen with the variable `LATE_MODE`. The counts change from run to run; what counts is whether damage without an error is possible.

| Way | Two threads at a time | Event of a call in flight | Bytes for a message, groups of 16 |
|---|---|---|---:|
| 0, today | damage without an error | wrong content, stored | 146 |
| 1, check again before the append | damage without an error | wrong content, stored | 142 |
| 2, also compare a run number | damage without an error | wrong content, stored | 148 |
| 3, a new context for each run | damage without an error | wrong content, stored | 239 |
| 4, as 3, and refuse the second call at a time | no damage, the handler fails | right | 243 |
| 5, as 3, with a lock | no damage, all 40 committed | right | not measured |

With way 4 the 149 other tests of the groups, the test harness and the recorded SQL pass. One does not: `FilterThatOnlyGoesOn_AllocatesNothingForAMessage` finds 144 B, because of the new context for each message.

Not tried: the flag of way 4 or the lock of way 5 **without** a new context, together with the run number of way 2. REASONED: that covers both cases and allocates nothing. Try it first. What it cannot cover is a task that kept the context itself and calls it again during a later run; only a new context refuses that.

For `IHandle<T>` this is a fix of its own and does not have to wait for group handlers.

## 4. Keys and several rows

MEASURED, two instances that both read version 7 of the same rows: a plain `UPDATE … FROM unnest(…)` committed four markers and changed two rows. Two effects were lost without an error. With one `ExecuteOne` for each row the whole batch failed and nothing was stored, in the same single round trip.

- The example in the remarks: **one `ExecuteOne` for each different row, after its messages are added up, in the order of the row's key.** Two messages for the same row with the same version always fail otherwise.
- A check of the count in the array form is not the normal way. Sent with `Execute` it is an ordinary error when the message runs alone, so it costs an attempt at once.
- Say that a group handler suits rows that other instances seldom change. One stale row of 16 means 1 + 16 round trips.
- A key is freed in `ReturnBody`. The exception is the current message of a handler that was left behind: `Keys.End` frees it after it is settled. The run object is closed before the first `ReturnBody`.
- After a shared run that was left behind, `Release(processor.Current)` must not run either, because an entry of the run may still point to that delivery.
- `GroupRoute` takes each message through `HandlerRoute.Take` and does not decode itself. Otherwise a message whose `KeyOf` threw runs without its key.
- `MessagesOf` and the text of `CheckKeys` must know `IHandleGroup<>`.

Tests: two receivers with several rows and one stale version; a shared run with two keys that is left behind, after which a waiting message of each key runs and `Keys.Count` is 0; a `KeyOf` that throws for one member and fails only that one.

## 5. Open: the shape of the API

The operation: a handler gets up to 16 messages, reads what it needs for all, and records statements and events for the group. Both shapes are in `docs/prototypes/group-handler-api` on branch `wip/late-calls-prototype`.

- **A, as approved:** `HandleAsync(MessageGroup<T> group, MessageContext context, CancellationToken ct)`. For: helper methods for `MessageContext` work, 6 public types. Against: `context.MessageId` compiles and throws when it runs, because a group has several ids. 120 B for a run with storage that is used again.
- **B:** `HandleAsync(MessageGroup<T> group, CancellationToken ct)`, with `group.Execute`, `ExecuteOne`, `Publish`, `Send`, `Schedule` and `CancelScheduled`. For: no member that throws, a helper that needs the message id does not compile, 48 B for a run. Against: one more public type, a common base for `MessageContext` and the group, and helper methods must take that base.

Recommendation: B, because the compiler finds the mistake. It changes `MessageContext`, so it has to be decided before the first release. The name `Fail` stays, and its documentation begins with "drops everything that this run recorded and runs the others again".

## 6. The allocation gate

MEASURED, bytes for each message with one row and one event:

| Messages in the group | One INSERT each | One array INSERT |
|---:|---:|---:|
| 16 | 128 | 175 |
| 100 | 54 | 85 |
| 1,000 | 790 | 86 |

An array saves no memory at 16. It does above 256 statements of one text, because only 256 idle commands are kept for each text. Section 1 of the design says otherwise and must be corrected.

The gate, written down before any measurement: in one test, with the same rows and both arms in turn, a group handler that only publishes, against an `IHandle<T>` that only publishes. At most 256 B for each run plus 20 B for each message. At least 5 rounds, 200 ms apart, and the lowest value that 3 rounds confirm. Report 1, 16, 100 and 1,000 messages and one replay.

`WarmAllocation.MeasureAsync` cannot decide this: it returns the first round below its limit, and that can be code that is not optimized yet. The same holds for the gate "at most 10 B more" of the keys.

## 7. For users of MassTransit and Wolverine

A short table for the guide. Read in the source of MassTransit 8.3.6 and in the documentation of Wolverine.

| | Here | MassTransit `Batch<T>` | Wolverine batching |
|---|---|---|---|
| When a group starts | With what is there, often one message | Full, or after a time | Full, or after a time |
| An error that names nobody | Each message runs alone at once | All members fail | Retried and dead-lettered as a unit by default |
| One bad message | `Fail(reason)`: it counts an attempt, the others run again | No way in the batch | `DeadLetterAndReplayOthers` ends it at once |
| Keep the work of the others without a new run | Not possible: one recording cannot be divided | No | `DeadLetterAndAckOthers` |
| Messages of one key | At most one in a group (`IHandleByKey`) | Not checked | Not checked |
