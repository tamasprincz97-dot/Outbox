# Adoption design: review of the plans and answers to questions Q5 to Q30

> **Newer version:** [the design, version 2](2026-12-29-design-v2.md) counts where the two differ.
> This document stays for the reasons, the test results and the review history.

**Status:** Decided, except for the points in [section 12](#12-what-only-the-owner-can-decide). The owner decided Q5.1, a rule for
Q6, Q7 and Q9 first, then accepted 22 answers after two outside reviews (A1 to A22), and then answered the open questions (C1 to
C23). [Section 3](#3-decisions-that-stay-fixed) lists all of them with the alternatives. A recommendation without such an entry
needs the owner's yes to the step that contains it. On 2026-12-28 the owner answered the questions that the last reviews left open
(W1 to W21), and confirmed several earlier decisions. Five more decisions followed on the same day (W22 to W26). They change the
plan for the release, remove the questions about one production environment and add a repair for Npgsql 11.
**Date:** 2026-12-26. Third review added on 2026-12-27, reviews of all documents on 2026-12-28.
**Decider:** the owner
**Code state:** `main` at `e830ede1` (#87), 12 commits after 0.2.0. Line numbers belong to that commit. Step 1 is merged since then
(#88, `9d6e6dc5`).
**Reviews:** the hand-over of 2026-12-26 (`discussion_summary.md`, `concepts_brief.md`, `next-ideas-2026-12-25.md`,
`merged-ideas-ranking-2026-12-24.md`, the runs of 2026-12-25) and the Q5 guide of the same day
(`Q5-publishing-and-transactions.md`), which are not in the repository. Two outside reviews of an earlier version of this
document, called review G and review R here, were checked against the code point by point. A third outside review, of
2026-12-27, was checked in the same way. Its 33 points stand in [section 3](#the-third-outside-review). Two more reviews then
read the changes that it caused, and one more checked the test results behind them. They stand
[after it](#two-reviews-of-these-changes). A review of the built step 1 followed
([its points](#the-review-of-step-1)). A review of all documents followed on 2026-12-28. Its points on the publishing calls stand in
[the design of step 2](2026-12-27-step-2-publishing-calls.md#7-the-outside-review-of-2026-12-28), and
[the others](#the-review-of-all-documents) below. Two more read [the guide](#the-review-of-the-guide), and the last two read
[all design documents](#two-reviews-of-all-design-documents).

Contents: [1 Summary](#1-summary) · [2 How to read the evidence](#2-how-to-read-the-evidence) ·
[3 Decisions that stay fixed](#3-decisions-that-stay-fixed) · [4 Defects found](#4-defects-found) ·
[5 Corrections to the hand-over](#5-corrections-to-the-hand-over) · [6 The proposed design](#6-the-proposed-design-on-one-page)
· [7 Publishing, Q5 to Q11](#7-publishing-and-transactions) · [8 Contracts, Q12 to Q20](#8-contracts-and-frameworks) ·
[9 Performance and operations, Q21 to Q30](#9-performance-operations-and-scope) ·
[10 Backlog](#10-state-of-the-earlier-backlog) · [11 Order of work](#11-proposed-order-of-work) ·
[12 Owner decisions](#12-what-only-the-owner-can-decide) · [13 Limits](#13-what-was-not-checked) ·
[Appendix](#appendix-the-probe)

## 1. Summary

**The direction holds.** Explicit publishing calls first, ordinary message objects, and unchanged consumers fit the
present engine. The database side needs little change. Three things block the direction today:

1. Every writer and every MassTransit inbox class requires `IOutboxEvent`, so an ordinary message is refused. Only the
   lower-level `InboxProcessor` takes a plain message id.
2. There is no place to store a message id from outside, or a header.
3. An unchanged MassTransit consumer of a base interface can miss messages without an error, because the direct RabbitMQ
   publisher does not declare the exchange bindings that the native publisher declares
   ([Q16](#q16-destination-without-a-binding)).

**Two defects lost or invented messages.** Both were reproduced on `main` with both storage layouts, and on the released
0.2.0. The owner decided on 2026-12-26 to repair them before the API decisions. The repairs are built with tests and are
not released:

- A handler that caught an SQL error and carried on lost the whole delivery. The library reported success, the broker
  removed the message, and nothing was stored ([D1](#d1-a-swallowed-sql-error-loses-the-delivery)).
- An event from a failed EF Core handler attempt was published anyway, by the retry or by the next message
  ([D2](#d2-a-failed-ef-attempt-still-publishes-its-event)).

A third, smaller defect is repaired too: a save that was repeated after a rolled-back attempt stored its event but woke nobody
([D5](#d5-a-repeated-save-wakes-nobody)).

A fourth defect was found while the answers were checked: the Wolverine bus publisher sends non-persistent messages. A classic
queue drops them at a restart, so a restart of RabbitMQ can lose events that count as published
([D6](#d6-a-broker-restart-loses-events-sent-through-the-wolverine-bus)). The owner decided
to repair it in step 1 (C12). It is repaired, with tests that restart a real broker.

One related loss is still open:

- Some cases of D2 need the new publish call or a documented rule ([Q9](#q9-events-when-a-handler-fails-or-retries)).

Two more are closed in the same step. The unit of work had the fault of D1 too: after an ignored SQL error, a commit without an
event reported success and stored nothing. It now fails (C1). And `AddPendingMessage(message)`, which does not name a
`DbContext`, gives a compiler warning, because its event can be dropped in an async handler that does not save by itself (C2,
[D3](#d3-an-ambient-event-in-an-async-handler-is-dropped)).

**The main recommendations:**

| Topic | Recommendation |
|---|---|
| Publishing (Q5) | **Decided:** the event is staged on the caller's own context, and the caller's normal save stores it together with the business rows, or neither. The new call tracks the event as a row (decided, Q9). The call is `IOutbox.For(db).Stage(message)`. |
| Failed work (Q9) | **Decided:** when code clears the change tracker, an event staged with the new call is dropped, like the other unsaved changes. If the code detaches only the order, the event stays. `AddPendingMessage` keeps its behaviour. |
| The right transaction (Q6) | **Decided:** an event belongs to exactly one local transaction, the one of its business change if there is one. Proposed: the code names the context or the transaction, or asks for a new transaction by name (Q7). The library never chooses one. One application, one database, one dispatcher. |
| No business data (Q7) | **Decided:** the first version has the normal calls and a one-line call that commits its own transaction. It has no helper for repeated jobs (C4). A job that can run twice stores a row per planned run in its own table, together with the message. |
| Safe retry (Q10) | Fix the business id and the event id before the first attempt, and reuse both. **Accepted:** one exception type means "outcome unknown", and a retry of transient errors does not catch it by accident. The EF Core unit of work still throws the original error (Q10). |
| Identity (Q13) | **Accepted:** the row id is always time-ordered and made by the library's rules. An id from outside is a separate field and goes on the wire. |
| First migration proof (Q12) | **Accepted:** a native MassTransit 8.5 producer, and a consumer program that is built once and never rebuilt. What the producer sends is captured first. Only then are the JSON style and the new column `metadata` (outside ids and headers) fixed. |
| Acceptance (Q22) | **Decided:** run the path with the outbox and the path without it in turns, ten times each. The extra mean latency, with its 95% safety margin, must be at most 30 ms. In every run, the p99 from commit to handler must be below 100 ms, and the p99 of the wait before the commit at most 100 ms. The default poll of 5 s decides. The tuned WSL2 machine and the Linux server both count, and one of them is enough. |
| Memory (Q23) | Extra allocation below 10,000 bytes per message, measured as a difference. Estimates suggest that the Npgsql path meets it, and that the EF Core path does not. **Decided:** a miss does not hold up a release, and the measured result is published (C9). |
| Retention (Q26) | **Decided:** 1 day for published events, 14 days for dead letters and 16 days for inbox markers in the owner's installation. The library's defaults are 7, 30 and 32 days. The age of a message, taken from the time in its event id, decides whether it may be sent again. |
| Outages (Q27) | Promise that a total broker outage loses no committed event. **Decided:** the design target is an outage of 1 hour. Do not promise that the other destinations stay fast when one destination hangs. |
| Scope (Q30) | No messaging library before the outbox promise is proven and used. |

**Also decided:**

- There is one release, after all eight steps, and no version between (W22). It contains step 1 (C3) and the repairs of the open
  faults (W1, W2) too.
- The one-line call takes an optional event id for a retry after a lost answer (C5).
- The nine points B1 to B9, which only one review supports, are accepted (C6).
- The first applications use MassTransit 8 and EF Core (C14).
- The bus publishers must report an event that reaches no queue, as far as the bus allows it (C10, C11).
- Two messages with the same outside id are both sent (C13).
- The tests use the planned load: 500 per second with 1 event per commit and 3,000 per second with 5, 8 KB each, on one server,
  in one process, without a pooler (C16).
- A longer pause of an endpoint during the switch is fine (C18).
- Monitoring uses Prometheus, and operators may run SQL (C19).
- A migration is worth it at 1.5 times the steady rate, or at 30% less CPU time per message for users far below that rate (C20).
  Wolverine with one message at a time counts too (C21).
- None of these applies: several databases in one host, a stable id for every operation, an own need for a full messaging
  library (C22).
- RabbitMQ is tested with quorum queues on three nodes, and briefly with classic queues (C23, changed by W6).
- Each service can have a schema of its own for its outbox and inbox tables. Two services never share them (W11, W12).

**What is left for the owner:** a machine and a time window for the measured runs, and whether step 8 is still wanted after step 7.
[Section 12](#12-what-only-the-owner-can-decide) lists it. Step 1 of the [order of work](#11-proposed-order-of-work) is built with
tests. The repairs of the [open faults](#open-faults-in-released-code-and-texts) (W1, W2) are built with tests too and not
released; the repair for Npgsql 11 (W26) is built with tests on branch `fix/npgsql-11`, not released. Then comes everything
that needs no measured run (W24).

**The names of the calls are decided** (2026-12-27,
[design of step 2](2026-12-27-step-2-publishing-calls.md#6-decided-by-the-owner)): `factory` in this document is the service
`IOutbox`, and `publisher` in the one-line call is `IStandaloneOutbox`. The examples here keep the older words.

## 2. How to read the evidence

Each statement carries one of these labels where it matters:

| Label | Meaning |
|---|---|
| **probe** | Run for this document against a real PostgreSQL. The [appendix](#appendix-the-probe) has the scenarios. The probes of D6 and Q16 ran against a real RabbitMQ, and their results stand there. |
| **read** | Read in this repository, or in the source of the named version of another library. Not run. |
| **inferred** | Follows from code that was read. Not run. |
| **calculated** | Arithmetic on stated numbers. |
| **bytes** | An allocation measured in this repository. It hardly depends on the speed of the host, but it does depend on the runtime version, the GC mode, the build, the serializer and the payload. On a path that reads payloads from PostgreSQL it also changes with the number of reads that wait for the network (`docs/performance/decision-gates-2026-11-12.md`). |
| **web** | Read in public documentation on 2026-12-26. |
| **lead** | A time measured on WSL2, Windows or a shared host, without the pass rule of Q22. It shows where to look and decides nothing. |

No speed benchmark was run for this document. The few times measured for it, in Q5, Q7 and Q16, are leads. Paths without a
folder are file names that are unique in the repository. `README.md` without a folder is the one in the root.

## 3. Decisions that stay fixed

These were confirmed earlier and are not reopened:

- The library can be used beside a messaging library, or in place of its outbox and inbox.
- At most 20 to 30 ms extra mean latency standalone, and ideally below 10 KB extra managed allocation per message.
- Faster than the equivalent native reliability paths of MassTransit, Wolverine and CAP.
- Explicit publishing calls first. Transparent framework integration later.
- The caller passes ordinary message objects and never handles an envelope.
- When only the producer migrates, existing consumers stay entirely unchanged.
- A full messaging library stays possible later.

Decided on 2026-12-24:

- From the producer's commit to the handler: p99 below 100 ms.
- The wait before the commit is the time from the moment an event is offered to the producer until its commit. It has its own
  limit: p99 up to 100 ms and no dropped events.
- Production is Linux. The first text named one server of the owner. The library runs in many different applications, so there is no
  single production disk to measure (W23).
- Retention was **not** decided. It is now (C15).
- The planned test that decides the dispatcher's defaults (`benchmarks/Outbox.Gates`) stays. Of the runs in
  `docs/performance/performance-plan-2026-12-22.md`, run A (what fills an inbox group) is parked, and run B (the option
  `ClaimWithSave`) is dropped. The NATS JetStream trace is dropped. lz4 is the default compression for the payload column.

Decided on 2026-12-26 (Q5.1):

- When the application already has a `DbContext`, it stages the event on that context and calls its normal `SaveChangesAsync`.
  There is no second save, flush, commit or disposal through the publishing handle.
- If an outer transaction is open, its owner commits it.
- The names are proposals, not decisions. This decision did not include the injected factory. It was accepted later (A1).

Decided on 2026-12-26 (Q6). The answer in the owner's words: "Events are always tied to a transaction, usually one
application does not modify 2 databases in the same function, those modifications wouldn't be transactional. Usually for
changes in another database we publish event to message bus that another application processes."

- Confirmed as the rule: **"Every outgoing event belongs to exactly one local transaction. When an event accompanies a
  business change, both must be persisted atomically."**
- What follows for sending: an event can be sent only after the transaction that holds its row has committed.
- The answer also describes the normal case: one function changes one database, and a change in another database travels
  as an event.
- It does not decide the form of the call, an injected publisher, or the number of databases per application.

Decided on 2026-12-26 (Q7):

- The first version has **both** ways to publish a message without business data: the normal calls, and a one-line call that
  commits its own transaction.
- A helper makes a fixed event id. **Replaced on the same day:** the first version has no helper (C4). The call stays in step 2
  of the [order of work](#11-proposed-order-of-work) (C5).
- The names and the exact form are proposals, not decisions.

Decided on 2026-12-26 (Q9):

- **The new call only.** When code clears the change tracker, an event staged with the new call is dropped, like the other
  unsaved changes. `AddPendingMessage` keeps its behaviour.

Decided on 2026-12-26 (order of work):

- Repair D1 and D2 now, before the API decisions, and the wake signal after a repeated save (D5) as well. The release is a
  separate decision.

### Accepted on 2026-12-26 after two outside reviews

The owner's instruction was to "accept answers where they agree and also you agree with them". An answer stands in this table
only when both reviews support it in their own words, and the check against the code supports it too. A review that says
nothing, or that leaves the point to the owner, does not count as a yes. Names of calls stay open in every row. The owner can
reopen each row. Some of the questions below still show these points under "Recommended answer". For the points in this table
and in the tables B1 to B9, C1 to C23 and W1 to W26 below, the table counts. Where W1 to W26 change an earlier row, the newer one
counts.

| No. | Question | Accepted answer | Alternatives, and why they were not taken |
|---|---|---|---|
| A1 | Q5: form of the new calls | One injected factory. The call names the context or the transaction. With Npgsql or Dapper the event is inserted in the caller's own transaction. The object that `factory.For(...)` returns is called a handle. For the caller's own context it has no commit. | **The library finds the transaction itself:** the shortest call, but it stored an event for an order that did not exist (**probe**). **No insert for Npgsql and Dapper at first:** less work, but they could send only messages with `IOutboxEvent`. |
| A2 | Q6.1: context without the outbox | `For(db)` refuses at once. | **Check at the save:** the error comes far from the faulty line. **No check:** the event is stored, but nobody is woken (**probe**). |
| A3 | Q7: a job runs twice. When may the library say "already stored"? | Only after it has compared the message with the first one. | **Say it without comparing:** a different message could disappear without a sign. **A third result, "not compared":** honest, but each caller must handle it, and the statement in Q7 makes it unnecessary. That statement needs the key table, which the first version does not have (C4). There the one-line call with an event id inserts again when the first row is gone (Q7). |
| A4 | Q7: what counts as the same message | A written rule. It compares the type, the format and the serialized content before compression. | **Compare the stored bytes:** a new compression setting would look like a different message. **Compare nothing:** a customer forgotten in the key would hide a lost message. |
| A5 | Q7: the run row | The guide documents it as a safe way for scheduled jobs: a row for each run in the application's own table, stored together with the message. In the first version it is the only protection against a second run (C4). | **Only the library's helper:** less to write, but it protects only for as long as the library keeps its key, or the row with the fixed event id. |
| A6 | Q10: the answer to a commit is lost | An exception type of its own in `Princz.Outbox.Abstractions`. It is not transient and holds the original error. A retry loop must name it. | **Derived from `NpgsqlException` and transient:** present loops go on working, but any general retry would repeat the work. **An `Outcome` property:** easy to forget. **Documentation only:** no code, but an unknown outcome still looks like a plain error. |
| A7 | Q10: standard protection against a second effect | A unique business key, stored in the same transaction as the event. It must also hold when sent messages are deleted. | **The event id alone:** no extra key, but it protects only while the outbox row exists. **The transaction status (`pg_xact_status`):** needs no key, but the application must read the transaction id before the commit. It stays the way for a write without a unique key (Q10). |
| A8 | Q11: when the content is read | At the call, headers included. This follows from the tracked row of Q9. | **At the save:** includes later changes, but nobody sees that. **Copy the object:** more work than serializing it. |
| A9 | Q12: the first proof | A small MassTransit 8.5 pair built for this purpose. The consumer is built once and stays as it is. What the native producer sends is captured before the new column and the JSON style are fixed. | **Wolverine first:** quicker, but it does not test interface bindings. **CAP first:** shows text ids early, but the library cannot store text ids or CAP headers yet. **A real application first:** more convincing, but the work would wait for one. **Capture during the proof:** a wrong format would then have to change a second time. |
| A10 | Q13: ids | The row id is always time-ordered. An id from outside is stored in a field of its own and goes on the wire, and no age is calculated from it. | **Only time-ordered ids:** no work, but more than 99% of random ids are refused. **The outside id as row id when it passes the time check:** saves bytes, but lets false times in. |
| A11 | Q15: header values | A fixed list of types. Everything else is refused at the call, before anything is stored. | **Store all values as text:** simple, but the consumer gets another type. **Drop unknown values:** a loss without a sign. |
| A12 | Q16: exchange bindings | The library, the operator or a script may create them. "Consumers stay unchanged" may be said only where the bindings are the same as the native ones. Only review R says the second part, but it follows from the confirmed rule that existing consumers stay unchanged. | **The library always creates them:** needs rights on the broker. **Not mentioned:** a consumer of an interface can get nothing, with no error. |
| A13 | Q17: order of work | The MassTransit inbox classes accept ordinary messages before the proof of step 4, not after it. | **Leave it in step 5:** less work before the proof, but the chain "receive, change, publish" could not be proven with ordinary messages in the MassTransit inbox classes. |
| A14 | Q21: what is measured | 10, 500 and 3,000 messages per second, and a long run. Both poll intervals, 5 s (default) and 1 s, are measured and published. | **100 events per commit, as today:** not normal traffic. **Only 1 s:** says nothing about a default installation. **1 s as the new default:** more load for present users. Only review G names it, as one of two ways. The other way is to publish both, and review R asks for that too. |
| A15 | Q22: how it is measured | The paths with and without the outbox run in turns. An upper bound of the extra mean is judged, not the plain mean. Every pair is published. The exact numbers are decided (C8) and stand in Q22. | **Two separate series:** changes on the machine would enter the result. **Only the p99 limits:** they do not test the promise about the mean. |
| A16 | Q23: memory | No verdict until the fault in the benchmark's allocation counter is explained. The cause is now very probably found: a fault of .NET 10 itself (section 5). | **Use the counter as it is:** in 15 of 20 runs the total was smaller than one part of it. **Correct a wrong total by a fixed amount:** hides the fault. |
| A17 | Q24: comparison | One main result, named before the first run. Its numbers are in C20. | **Choose the best result afterwards:** one lucky run would be enough. |
| A18 | Q25: waking the dispatcher | A signal inside the process, `LISTEN/NOTIFY` between processes, and the poll as a safety net. | **Only the poll:** no extra connection, but up to 5 s of delay. **The WAL watcher as the default:** covers every producer, but needs a server restart and replication rights. It stays an option. |
| A19 | Q26: limit for sending again | The age of the event id decides, with the same check in every way to send again. This row decides no retention value. C15 does. | **The time of the first failure:** a replay erases it. **No limit:** an old message can run twice. |
| A20 | Q28: tools | First the schema script in the package, an error that names a missing table, and a limited replay of many messages that shows the attempts left. | **A dashboard first:** visible, but much work, and it would need the replay and the startup entry of Q28 as its base. |
| A21 | Q30: conditions for a full messaging library | The conditions of Q30 stay as they are. | **Start now:** competes before the first promise is proven. **Never:** against the confirmed direction. |
| A22 | Order: disk measurement | It must exist before step 4. It does not hold up steps 1 to 3. | **Before everything else:** the repairs would wait for a number that they do not need. |

**Supported by only one review, and accepted by the owner in the second round (C6).** The last column says what would happen
without the point:

| No. | Point | Which review | Without it |
|---|---|---|---|
| B1 | Q5: a return type of its own for each case | G. Review R does not mention it. | A commit could be offered where the caller owns the transaction. |
| B2 | Q5: no commit on the handle for the caller's own transaction | R. Review G also allows one with a clear name. | One call less for the caller, but two owners for one transaction. |
| B3 | Q6.1: a handle refuses work after its pooled context went back to the pool | R | The event could go into the next user's work. |
| B4 | Q7: trace and correlation ids do not count in the comparison. A different destination, tenant, outside id or header does. A stored rule gets a version number, which matters only if a helper with a key is built later. | R asks for a rule, but leaves parts of it open. | A harmless difference is refused, or an important one passes in silence. |
| B5 | Q10: the EF Core unit of work and the inbox sessions keep their present errors | None. Review G wants one type for EF Core and Npgsql. | One type to catch everywhere, but present retry loops of EF Core users stop working. |
| B6 | Q23: the counter is checked with a control that allocates a known amount | R | A second fault of the counter could stay hidden. |
| B7 | Q24: the settings of both sides are fixed before the first run, and failed and invalid runs are published with their reason | R | One side could be tuned until it wins. |
| B8 | Q25: the program logs which wake signal is active | R | An operator cannot see why delays are up to 5 s. |
| B9 | Q30: the conditions are planning criteria, not a promise, and never hold back a repair | R. Review G accepts them as gates. | A repair could wait for a condition that has nothing to do with it. |

**Points of the reviews that were not taken over.** (G) and (R) are the two outside reviews, review G and review R:

| Point | Why not |
|---|---|
| Remove saved event rows from the context (G) | It is safe only under several conditions (Q5), and it helps only when the same context saves again. A later save costs the same at every size, because EF Core does not compare the bytes again. The content does stay in memory, so the guide advises a new context or a cleared tracker between units of work. |
| After a failed save, clear the list of rows that need a wake signal (G) | The repeated save would then wake nobody. The rows are read after the save instead (Q5). |
| Causes for the counter fault: 32-bit overflow, imprecise counter (G) | The harness already uses 64-bit numbers and the precise counter (read). The third cause of review G, a mix of two processes, does not apply either, because the payload check counts in the same process (read). The cause that was found, server GC, stands in review R's list. |
| A second test beside the mean, for example "9 of 10 pairs at most 30 ms" (G) | Such a test counts pairs and does not judge the promised mean. In a simulation it failed about half of the good builds, with a mean of 20 ms, when 20% of the pairs were slow. All ten differences are published instead. |
| "MassTransit 9 consumers already work" (G) | Expected, but not tested. |
| A lifetime for each key (G) | One more value that two versions of a job can set differently. One lifetime for all keys is enough. |
| `PublishBatchTimeout` of 5 to 10 s as general advice (G) | Only a stopgap with a cost of its own (Q27). |
| Stable consumer names in step 3 already (G) | They stay in step 5. Without a name the id stays the hash of today, so names can come later and the markers stay valid (Q14). |
| No comparison of the content when the caller asks for that (G) | A different message could then disappear without a sign (A3). |
| An error that names the call for several messages when a list is passed to the call for one (G) | Not rejected. It is a detail of step 2. |
| Keep the helper for fixed event ids (R), or replace it by a key table (G) | The owner chose neither for the first version (C4). |

### Decided by the owner in the second round

On 2026-12-26 the owner answered the questions that were open in section 12. What still has no answer is listed there.
"Recommended" marks an alternative that this document had recommended.

| No. | Question | Decision | Alternatives not taken |
|---|---|---|---|
| C1 | D1: the unit of work reports success for an aborted transaction | Repair it too. EF Core needs no extra round trip, because its check is a savepoint that travels with the `COMMIT`. Npgsql needs one only once per new connection. | **Document it only:** no new error for code that ignores SQL errors, but work is still lost without a sign. |
| C2 | Q6.1: when does the compiler warn about the two `AddPendingMessage` calls without a context? | Now, in step 1 | **With the new call in step 2:** users change only once. **Never.** |
| C3 | What does version 0.3.0 contain? | All of step 1 | **The repairs first** (recommended): users of 0.2.0 get them sooner, but upgrade twice. |
| C4 | Q7: how does the library recognise the second run of a job? | Not at all in the first version. The guide and a tested sample show the run row in the application's own table. | **A separate key in a small table** (recommended): works for a one-line call, but adds a table. **A fixed event id,** the first plan: no table, but it protects only while the first message is in the outbox. |
| C5 | Q7: the one-line call without that helper | It stays in step 2, with an optional event id. A retry after a lost answer is then safe while the first message is still stored. A job that can run twice uses the normal calls with a run row. | **Wait for the helper:** a lone message then takes two or three lines. |
| C6 | The points B1 to B9 that only one review supports | All nine are accepted | See the table above |
| C7 | Section 5: which machine may decide a question about speed? | The tuned WSL2 machine and the Linux server. One of them is enough. | **Only the Linux server** (recommended), **the Linux server wins when they differ** (recommended), or **both must pass.** The price of the choice: a promise can be shown on WSL2 alone, while the production disk is slower. So every published time names its machine. |
| C8 | Q22: the pass rule | The strict rule, judged at the default poll of 5 s. The extra mean is at most 30 ms, with its 95% safety margin included. One run over a 100 ms limit fails the series. The limit also counts for each half of a run, except at 10 per second. | **Judged at 1 s:** hides most of the cost of a lost signal. **The plain average:** a lucky series can pass. |
| C9 | Q21, Q23: may a version be released when EF Core misses 10 KB, or the test at 3,000 per second fails? | Yes. The measured result is published, and no text claims more. | **Only the 10 KB may miss. No release until both are met.** |
| C10 | Q16: an event reaches no queue | The bus publishers must notice it too, not only the direct publisher | **Keep the bus publishers as they are** (recommended). **Ignore it everywhere,** as native MassTransit does. |
| C11 | Q16: Wolverine cannot notice it by itself | The guide sends users who need it to the direct RabbitMQ publisher with Wolverine's message format. The bus publisher learns to report a missing exchange. | **Send on a channel of the library's own:** works by hand, but Wolverine's tracking and failure rules no longer see the messages. **Retire the Wolverine bus publisher.** |
| C12 | D6: events sent through the Wolverine bus are lost at a broker restart | Repair it for 0.3.0, in step 1. The library sets the flag for its own sends, or refuses to start without it. A test restarts a real broker, and the guide has a warning. | **Warn in the guide only.** |
| C13 | Q13: two messages with the same outside id | Both are sent | **Refuse the second one:** protects only until the first row is deleted, and not on a table with partitions. |
| C14 | Q12, Q17 to Q19: first applications | MassTransit 8 and EF Core. Ordinary headers, no promise about order, no scheduled messages. The texts say that 9 was not run. (More on the formats in use: W19.) | **Npgsql or Dapper first. MassTransit 9. Wolverine or CAP.** |
| C15 | Q26: retention in days: published events, dead letters, inbox markers | 1, 14 and 16, in the owner's installation only. The library's defaults stay at 7, 30 and 30. (Changed on 2026-12-27: 32 for inbox markers, row 7 of section 12.) | **7, 30 and 32** (recommended): more time to resend, but 1.3 to 2.6 TB of published events at 500 per second. **New library defaults:** the cleanup would delete rows of present users right after an upgrade. **Keep 7, 30 and 30. Decide later.** |
| C16 | Q21, Q25: load and setup of the tests | 500 per second with 1 event per commit, 3,000 per second with 5, 8 KB each, one server, one process, no pooler | **Two processes, a pooler, or a small load as the main case.** |
| C17 | Q27: longest broker outage | 1 hour | **4 hours** (recommended): four times the disk space. **24 hours.** |
| C18 | Q20: pause of an endpoint during the switch | A longer pause is fine, for example a maintenance window of 30 minutes | **2 minutes, and redelivery within 24 hours** (recommended). **No pause:** old and new must run side by side. |
| C19 | Q28: monitoring | Prometheus. Operators may run the SQL recipes. | **No SQL:** tools for replay and schema would come first. **Another system.** |
| C20 | Q24: proof that a migration is worth it | At least 1.5 times the highest steady rate of the tuned native path. For users far below that rate: at least 30% less CPU time per message. | **Twice the rate only. Any clear gain.** |
| C21 | Q24: Wolverine, one message at a time | The case counts. If the gap stays, the report says that the goal is missed for it. | **A named exception.** |
| C22 | Several databases in one host, a stable id for every operation, an own need for a full messaging library | None of them applies | Each one would add work: one dispatcher per database (Q6.2), a wider recommendation of `CommitWithInsert` (Q10), an earlier start of a bus (Q30). |
| C23 | Q27: queue type | Classic durable queues and quorum queues are both tested. (Changed on 2026-12-28: quorum queues on three nodes, classic queues only in a short run, W6.) | **Quorum only** (recommended). **Classic only.** |

### The third outside review

A third outside review of 2026-12-27 read this document, the README and the release notes. It has 33 points, and each was
checked against the code or with a test. The table joins some points and splits others. No decision of the owner changes by
itself. Three points were good reasons to ask the owner again. They are rows 6 to 8 of
[section 12](#12-what-only-the-owner-can-decide), and the owner said yes to all three on 2026-12-27.

| Point of the review | Result | What follows |
|---|---|---|
| Random outside ids make the inbox slow at a high rate | **Right about the cost, wrong about the remedy.** In the test a random id wrote 17 times the WAL of a time-ordered one just after a checkpoint. For 3,000 per second the calculated factor is 19. Both are bytes, not time. Partitions do not change that. | [Q13](#q13-which-identity-survives) |
| Q5: the rule for the wake list holds rows in memory | **Right**, but only until the next `Clear()`. The proposed call scans the whole context. The rule had three worse faults. | New rule in [Q5](#q5-what-a-successful-publish-call-means) |
| Q8: a raw `COMMIT` leaves the transaction object open | **Wrong** for Npgsql 10.0.3. The object is completed, and `Dispose` sends nothing. **Right** that EF Core does not notice the commit. | Two limits in [Q8](#q8-signalling-a-commit-from-dapper-or-npgsql) |
| Q13: the header with the publish number reaches other services | **Partly right.** Only with raw JSON messages. The larger risk is in our own matching. | New name and rule in [Q13](#q13-which-identity-survives) |
| Q7: do not use `DO UPDATE` on the outbox table | **Right.** It waits behind the dispatcher. One repeat of the insert is not always enough. | [Q7](#the-one-line-call-proposed) |
| Q22: use six pairs of the same build | **Right.** Raised to eight later. | [Q22](#q22-the-pass-rule) |
| Q22: check first what a checkpoint does to the p99 | **Right.** The review's picture of random halves is wrong, because each run starts with a `CHECKPOINT`. | A pilot in [Q22](#q22-the-pass-rule) |
| Q5: replacing the factory in unit tests | **Partly right.** | One paragraph in [Q5](#q5-what-a-successful-publish-call-means) |
| Q5: detach saved rows in the ordinary case | **Partly right.** The proposed condition is not safe. Two more checks make it safe. | Stays out of step 2, with a better reason in [Q5](#q5-what-a-successful-publish-call-means) |
| Q10: check the token before `COMMIT`, keep a time limit | **Right.** | [Q10](#q10-safe-retry-after-a-lost-answer) |
| Q10: trust only the SQLSTATE `57014` | **Not enough.** PostgreSQL can report `57014` for a transaction that it committed. | The rule in [Q10](#q10-safe-retry-after-a-lost-answer) is corrected |
| Q15: where `metadata` stands with `Split` | **Right.** | [Q15](#q15-headers-routing-and-serialization) |
| Q15: `Guid?` in the correlation rule | **Right.** The native rule has more details. | [Q15](#q15-headers-routing-and-serialization) |
| Q15: numbers must stay numbers | **Already so.** Only `decimal` becomes text. | One sentence in Q15 |
| Q16: a batch of messages without a queue behaves in two ways | **Right.** There are three ways, and one event alone is the worst. | [Q16](#q16-destination-without-a-binding) |
| Q26: inbox markers for 32 days by default | **Right.** The reason in C15 does not apply to a longer time. | Row 7 of section 12 |
| Refuse the start with a Wolverine failure rule | **The loss is real, but there is a better repair.** | [D6](#d6-a-broker-restart-loses-events-sent-through-the-wolverine-bus), row 6 of section 12 |
| README and release notes do not warn about such rules | **Right.** | Corrected |
| Release notes: the unit of work is not named as open | **Right.** | Corrected |
| README: 16 savers, from the good series only | **Right as a warning.** | Both series are named now |
| README: the last retry interval is never waited | **Right.** | Corrected |
| 6,458, 6,459, 7,554 and 7,757 messages per second differ | **Wrong.** They are medians of four different runs, all copied correctly. | Q27 names the two that it uses |
| 755 s against 905 s | **Right.** Five time limits of 30 s make the difference. | Section 5 and Q27 |
| `RetryCount` of -1 is fragile | **Partly right.** A store that follows the contract of 0.2.0 still works. The proposed flag would break exactly that store. | Step 1: add `NextRetryCount`, which is never negative |
| README: usage comes after 330 lines of tuning | **Right.** | Row 8 of section 12 |
| README describes `main`, not the released packages | **Right**, and announced there. | Step 1: remove the notice before packing, with a check |
| README: two ways to register the RabbitMQ publisher | **Partly right.** Both work, but the page did not say why. | Corrected |
| README: the paragraph and the diagram on retries | **Partly right.** The table has no separate state for a deferred row. | Corrected |
| README: "cleanup in one host" | **Right.** Three hosts at once deleted each expired row exactly once. | Corrected |
| README: `await using` for the data source | **Partly right.** The host does not start then, so it is not silent. | A comment |
| Release notes: move the previews and harness entries out, remove internal references | **Right**, but the file has 1,691 lines, not 725. | Row 8 of section 12 |
| Release notes: long entries, no "Upgrading from 0.2.0" | **Partly right.** Two of the changes that the review lists do not exist yet. | Step 1 |
| Release notes: 0.1.1 names two defaults | **Partly right.** The section corrects itself, but far from the stale lines. | Corrected in both places |

The checks also found things that no review had named:

- Wolverine can lose a send without any failure rule ([D6](#d6-a-broker-restart-loses-events-sent-through-the-wolverine-bus)).
- The copy of consumed headers in Q15 would have made a consumer's publish fail (Q15).
- The quick start of the README had no queue, so the broker returned every message (run). It has one now.

### Two reviews of these changes

Two more outside reviews of 2026-12-27 read the documents after the changes above. Both recommend a yes to rows 6, 7 and 8 of
[section 12](#12-what-only-the-owner-can-decide). The owner approved them on 2026-12-27. Their other points were checked in the
same way:

| Point | Result | What follows |
|---|---|---|
| D1: an interceptor that answers the inbox session's final save | **Right, and wider than described.** The delivery was acknowledged and its work was lost, with an answer of 0 too (run). | A gap in the repair of [D1](#d1-a-swallowed-sql-error-loses-the-delivery). A tested repair joins step 1. |
| Q5: "a save that wrote rows" needs a definition | **Right.** The rule gave a false signal in 8 of 12 cases with an answered save (run). | Better evidence in [Q5](#q5-what-a-successful-publish-call-means) |
| Q5: remove a row at once when there is no transaction | **Right about the text** of that time. The rule tested then did so already. | Replaced: with the simpler rule in Q5 a written row stays listed |
| Q5: look for another entity with `Split` | **Wrong.** The EF Core model has one entity for both layouts, `OutboxMessageEntity` (read). | Nothing |
| Q10: the exception for severity `ERROR` contradicts the finding on `57014` | **Right.** The rule beside it was wrong too: it would have reported a serialization failure as unknown. | New rule in [Q10](#q10-safe-retry-after-a-lost-answer), and in both tables of Q7 |
| Q10: a canceled one-line call counts as unknown | **Taken over as the cautious choice.** By its source, PostgreSQL 17 cannot report this error after such a commit. | Q10, Q7 |
| Q10: does Npgsql know the state when it throws? | **Yes** (run, 52 errors). | Nothing |
| D6: a rule whose own retry succeeds | **Right.** The number of copies is limited, but the event can end as a dead letter although it arrived (run). | [D6](#d6-a-broker-restart-loses-events-sent-through-the-wolverine-bus) |
| D6: wrap the mapper of the user | **Right.** It works with telemetry on and off, and together with a rule (run). | D6, and the example in the guide |
| D6: the README does not show the mapper | **Right.** It only links to it. | Corrected |
| Q13: 17 times and 19 times are two different things | **Right.** | Corrected above |
| Q13: an outside id that already recognises repeats must stay | **Right.** | One sentence in [Q13](#q13-which-identity-survives) |
| Q22: the rule for the clocks | **Right.** The sentence could be read the wrong way round. | Corrected in [Q22](#q22-the-pass-rule) |
| Q22: the harness makes all event ids before the warm-up | **Right**, and it changes what is measured. | Q22 and step 4 |
| Q26: 32 days are no guarantee before step 5 | **Right.** | [Q26](#q26-replay-window-and-retention) |
| README: changes may be applied "in any order" | **Right.** Not every change allows that. | Corrected in the README and the guide |

**A check of the test results.** One more outside review of the same day compared the saved logs of these runs with the text. It
found no wrong result, and it also recommends a yes to rows 6, 7 and 8. Its points were run again where a run could decide them:

| Point | Result | What follows |
|---|---|---|
| D1: the tested repair can leave the context's automatic savepoints switched off | **Right** (run): when the search for changes throws | A second version, without this fault, in [D1](#d1-a-swallowed-sql-error-loses-the-delivery) |
| D1: "no further round trip" is wrong for a handler that only publishes an event | **Right** (run): 3 commands and not 2 | The second version needs 2 |
| D1: not every interceptor is caught | **Right** (run) | The limits stand in D1 |
| D1: test a repeat of the delivery, a group and a context that is used again | **Done** (run) | Listed as permanent tests in D1 |
| D6: the dead letter was not part of the run | **Right.** The run called the publisher five times, without the dispatcher. | Corrected in [D6](#d6-a-broker-restart-loses-events-sent-through-the-wolverine-bus) |
| D6: the result for one second was not in the saved log | **Right.** Run again with the same result, and saved | Nothing |
| Q10: both kinds of early cancellation used the same batch | **Right.** Now tested separately, also for a single `INSERT` | [Q10](#q10-safe-retry-after-a-lost-answer): `57014` can mean stored or not stored |
| Q10: name the public signal for the state | **Right.** The runs read it by reflection too. | Q10 |
| Q7: name `FATAL`, and do not promise that a second call always settles it | **Right.** | Both tables of Q7, and Q10 |

### The review of step 1

An outside review of 2026-12-27 read the code and the texts of step 1 and ran tests of its own against them. Its 12 failing tests
failed here in the same way, on both layouts where the layout matters. All of its findings were right:

| Point | Result | What follows |
|---|---|---|
| A Wolverine host that stops during a send: the row counts as published, and the queue is empty | **Right** (run). Wolverine's retry block returns without sending once its stop token is set (read, JasperFx 2.96.2). | Repaired, [D6](#d6-a-broker-restart-loses-events-sent-through-the-wolverine-bus) |
| An outgoing rule that delays the message: the row counts as published before RabbitMQ has it | **Right** (run) | Refused, D6 |
| An EF Core callback that ignores an SQL error after the save has written its rows: the delivery reports success and nothing is stored | **Right** (run), for the inbox session, a group and the unit of work | Repaired, [D1](#d1-a-swallowed-sql-error-loses-the-delivery) |
| A repeated save: no wake when only some events are repeated, a needless wake after a repeat was given up, and a cleared row that stays in memory | **Right** (run, three cases) | A simpler repair, [D5](#d5-a-repeated-save-wakes-nobody) |
| The shipping sample can release a shipment that was cancelled at the same moment | **Right** (run: `samples/smoke.sh` now forces both orders) | The handler updates and reads the status in one statement |
| The test of the Wolverine failure rules covers 14 of 28 combinations | **Right.** The other 14 pass. | All 28 are in the suite |
| The upgrade text treats an event without a marker as lost | **Right.** A missing marker does not prove a loss, and a marker does not prove the work. | Rewritten in the release notes |
| Several smaller errors in the README, the guide, the tuning options and this document | **Right** | Corrected |

The owner then decided five points on 2026-12-27:

| Point | Decision | Not taken |
|---|---|---|
| Check before an EF Core commit | A savepoint, sent together with the `COMMIT`. Nothing rolls back to it. | A `SELECT` before every commit: one more round trip. A check only when nothing was saved: a loss stays possible. |
| Rows that a Wolverine rule delays | `Failed`: five attempts in about 13 minutes, then a dead letter | `Rejected` at once: each row needs a replay by hand. No charge: the rows are read again and again. |
| Wake after a repeated save | Keep it, and wake only when events are saved again | Wake after every rollback: needless polls. No wake: up to 5 s of delay for each retried event. |
| Table check when the database is away at the start | Check again when it answers. A missing table is then logged as critical, and the host goes on. | No second check: the clear message is lost. No start: a short outage keeps restarted hosts down. |
| An SQL error that a transaction interceptor ignores while EF Core is already committing | A documented limit, with a test | A question after each commit: one more round trip, and a new unknown result. Refusing such interceptors: it also blocks harmless ones. |

**A second look at the repairs,** on the same day, gave more points. Each was checked against the code, and against the source of
Wolverine 6.59.1 and Npgsql 10.0.3 where it depends on them:

| Point | Result | What follows |
|---|---|---|
| A repeated save that an interceptor answers with 1 takes the wake away from the save that stores the event | **Right** (run). The first save of an event has the same fault. | Repaired, [D5](#d5-a-repeated-save-wakes-nobody) |
| When the database is away at the start, the comparison of the registered outboxes still asks it, and is not repeated | **Right** (run) | It now waits for the table check |
| A connection that is lost during the later table check ends the check with a critical error | **Not seen.** Npgsql reports such a loss as transient, and the check then runs again (read). | Two more error types are accepted, as a precaution |
| An interceptor that throws before the `COMMIT` of an aborted transaction could be hidden by the error of the rollback | **No.** The caller gets the interceptor's error (run). | A test |
| The mark for D6 overwrites a value that a host's rule put into `RoutingInformation`, or is overwritten by it | **Right** (run). In the second case every sent message was reported as failed. | Repaired in another way than proposed: a second place for the mark, chosen in the publisher's callback, would miss the rules that run after it |
| Endpoint names could be compared differently by Wolverine and by the library | **No.** Both compare them exactly (read). | Nothing |
| Two addresses of one endpoint give the same warning twice | **Right** (run) | One warning |
| Every save asks twice whether it is committed | **Only while somebody listens to `outbox.commit_duration`** (read) | Nothing |
| Gaps in the tests, the release script and the texts | **Right** | Closed |

### The review of all documents

An outside review of 2026-12-28 read this document, the design of step 2, the README and the release notes. Every point was
checked against the code, and with a program where a run could decide. Many points describe older versions of the texts and are done
since step 1. The points on the publishing calls stand in
[the design of step 2](2026-12-27-step-2-publishing-calls.md#7-the-outside-review-of-2026-12-28). The table
shows the main points among the others. Smaller additions stand in Q13, Q15, Q22, Q28 and rows 2 and 5 of section 12.

| Point | Result | What follows |
|---|---|---|
| Runs of step 4 on the production server need a database of their own | **Right.** The reason given was wrong for `Outbox.EndToEnd`, which truncates nothing (read) and works in a database of its own (run). It still loads the whole server. | [Q22](#q22-the-pass-rule) |
| Show that the gate can turn red | **Right.** One planted pair cannot be judged by a rule that needs ten. | Two checks in [Q22](#q22-the-pass-rule) |
| Allocation runs apart from latency runs | **Right.** Q23 contradicted itself. | [Q23](#q23-the-memory-budget) |
| The soak has nothing to delete | **Right.** No row of a 30 minute run is old enough. | [Q21](#q21-the-first-standalone-workload) |
| Name the time that a recovery takes | **Right** | [Q27](#q27-outages-and-recovery) |
| Disk figures without WAL archive | **Right** | [Q26](#q26-replay-window-and-retention) |
| Test an inbox of 100 million random ids before step 4 | **Mostly there.** Q13 plans one measurement on disk in step 4. | It is named in step 4 now |
| Refuse every Wolverine failure rule at the start | **Decided otherwise** (row 6 of section 12) | Nothing |
| A message that a Wolverine handler returns is published outside the inbox | **Right** (read) | [Q17](#q17-what-a-team-changes-when-it-adopts-the-inbox) |
| Test the Wolverine publisher with a killed broker | **Done once** (run): 200 of 200 messages were kept, and none without the repair | [Section 13](#13-what-was-not-checked) |
| Compare the frameworks only at the same rate | **Decided otherwise** (C20) | Nothing |

The check also found faults outside the design. They stand under [open faults](#open-faults-in-released-code-and-texts).

### The review of the guide

Two more outside reviews of 2026-12-28 read [the guide to steps 3 to 8](2026-12-28-steps-3-to-8-guide.md) and
[the design of step 2](2026-12-27-step-2-publishing-calls.md). They agree in most points. Every point was checked against the
code, the source of the named versions and, where possible, a run. The main results:

| Point | Result | What follows |
|---|---|---|
| Step 3: the new column needs a limit for its lock, a check at the start and a rule for the rollback | **Right** (run). An automatic retry of the lock is not taken over: each attempt can hold up all writers again. | Guide, step 3 |
| Step 3: places that write the id are missing in the table | **Right** (read) | Guide, step 3 |
| Step 3: a handler for returned messages that throws would hide a lost message | **Right as a warning** (run with the client). The present handler cannot throw. | Guide, step 3 |
| Step 3: without `host` in the envelope a consumer fails | **Wrong for the envelope, right for raw JSON** (run) | [Q15](#q15-headers-routing-and-serialization) |
| Step 3: `AllowNoSubscribers()` must cover the direct publishers | **Right.** A destination that names a queue must be left out of it (run). | [Q16](#q16-destination-without-a-binding) |
| Step 3: the check of MassTransit needs a reference to `MassTransit.RabbitMQ` | **Wrong** (run with 8.3.6 and 8.5.12) | Q16 |
| Step 3: refuse MassTransit's `ExcludeFrom` attributes and Newtonsoft's `JsonProperty` | **Wrong** (run). The type list is the same with them, and the native default serializer ignores `JsonProperty` too. | Nothing |
| Step 4: poll and commit give the same signal; a pilot of 5 minutes is too short; the same-build test has too few pairs; one node says nothing about a cluster | **Right** | Guide, step 4, and [Q22](#q22-the-pass-rule) |
| Step 4: reading the allocation total stops all threads and spoils the p99 | **Right about the stop, wrong about the effect** (run). It happens once, after the last commit of the producer. | To change in the harness: read the total without the precise flag there |
| Step 4: wait actively between two sends | **Rejected** (run). At these rates it uses a whole processor core. | Nothing |
| Step 4: a bootstrap bound, corrections for several tests, more distributions, Little's law, a scaling model | **Rejected** (calculated). The bootstrap bound is no better with ten pairs. Little's law is true by construction in this harness. C7 and C8 are decided. | Nothing |
| Step 5: a replay through the retry lane need not clear the lower bound | **Right** (run) | Guide, step 5 |
| Step 5: a replay of many can deadlock with the cleanup | **Wrong** (run). Two replays in different orders can. | `SKIP LOCKED`, guide, step 5 |
| Step 5: move the single `ReplayAsync` to the retry lane | **Rejected.** It would spend a retry against its documented promise. | Nothing |
| Step 6: a complete design with a pause column and a table of states | **Not taken over.** Its rule for the end of a pause left rows behind, and an older version sends its paused rows (run). It names real limits. | Guide, step 6, as limits and questions |
| Step 7: this library marks rows and the frameworks delete them; whose CPU time counts; faults that hit nothing; lost answers | **Right** (read) | Guide, step 7 |
| Step 7: correct for several tests, other tests of the difference | **Rejected** (calculated). With the correction nine of ten pairs could never pass. | Nothing |
| Step 8: publish after the last save loses the event | **Right** (run with the present call). A check at the end of the scope is not taken over: it cannot tell a failed request from a forgotten save (Q7). | Guide, step 8 |
| Step 2: the two one-line calls return different types | **Right.** It could not be changed after the release. | One receipt type |
| Step 2: the wake rule could refuse an id wrongly | **No,** but the check found another fault (run): an event that is detached and staged again with the same id is counted twice. | Rule 2 in [Q5](#q5-what-a-successful-publish-call-means) |
| Step 2: a priority attribute for overloads, an options type now, a generic `InsertManyAsync` | **Rejected** (compiled) | Three sentences in the design of step 2 |

### Two reviews of all design documents

Two more outside reviews of 2026-12-28 read this document, the design of step 2 and the guide together. They disagree on one point:
one wants the texts corrected before the pull request is merged, the other wants it merged as it is. Both want the known faults
repaired before 0.3.0. Every point was checked against the code, and with a program where a run could decide. The main results:

| Point | Result | What follows |
|---|---|---|
| The wake rule was changed after its test and not run again | **Right.** The full set was run again with 97 new cases. A simpler rule with one flag for each row did better than the old one. | New rules 1 to 5 in [Q5](#q5-what-a-successful-publish-call-means) |
| Use a `ConditionalWeakTable` with the transaction as its key | **Wrong** (run). Clones of one transaction are different objects. | Remove the handler, then add it (rule 4 of Q5) |
| Other loops of the notifiers start in the caller's context too | **Right** (run) | [Open faults](#open-faults-in-released-code-and-texts) |
| A failed save in an outer transaction can be committed in part | **Right,** and wider than the review says (run) | [Q7](#q7-publishing-without-business-data) and step 2 |
| `factory.CommitAsync` for two contexts on one transaction contradicts Q8 | **Right** (run) | Rule 5 in [Q6.1](#q61-how-the-code-names-the-transaction) |
| The overload with options makes calls of step 2 ambiguous | **Only for a bare `default` or `new()`** as the event id (compiled). Every call refuses the empty id. | One sentence in step 2 |
| The new column does not reach a detached partition | **Right** (run). Then no cleanup works any more. | Guide, step 3, with one SQL block that does |
| `text` for the metadata needs a conversion before it can be read as a stream | **Wrong** (run) | Nothing |
| 14 days of replay and 14 days of inbox markers pass the check at the start | **Right** (run with the real cleanup and an imitated claim): the marker was gone, so the effect would run twice | A warning below 2 days of margin, guide, step 5 |
| Never write the replay limit as a bound on the id | **Wrong** (run). The rounding refuses a row less than 1 ms too early and never accepts one too late. | A filter by error time uses its own index, guide, step 5 |
| Imported MassTransit marks can miss | **Right for types with `IOutboxEvent`** (the two ids: run, the import itself: inferred) | Third rule in [Q20](#q20-downtime-for-the-switch) |
| Spread the replayed rows over 5 to 10 s | **Rejected** (run). The retry lane sends one batch at a time, so there is no burst. | Nothing |
| 128 unanswered sends on AMQP 1.0 stop every destination | **Right** (run). AMQP 0.9.1 stops in a similar way with 33 or more on one channel, and not with 31. | [Open faults](#open-faults-in-released-code-and-texts) |
| A probe of the broker tells one hanging queue from a stopped broker | **Right,** with two conditions. The send stays open until the probe has answered (run with an imitated broker). On AMQP 0.9.1 a new connection must be asked too when the own one gives no answer (run). | Guide, step 6 |
| Put paused rows off to the end of the pause | **Wrong** (run): 6 to 7 updates for each row instead of 3.6. A fixed time with an early claim needs 1. | Guide, step 6 |
| The harness loses events that the producer could not send in time | **Wrong** (read). It counts them, and such a run fails. | A control run that shows it |
| The soak table holds rows past their retention | **Our text was wrong** (run). The first cleanup deletes them all. | [Q21](#q21-the-first-standalone-workload), guide, step 4 |
| The planted delay names no rate | **Right** (calculated) | [Q22](#q22-the-pass-rule) |
| The direct path of step 7 fails the fault tests | **Right.** It must, and that shows that the test works. | Guide, step 7 |
| Leave the foreign key indexes as they are in 0.3.0, and describe the effect | **Right.** 0.3.0 then needs no migration. The check found that a one-to-one relation also loses its unique index (run). | W3 |

### Decided by the owner on 2026-12-28

After the two reviews of all design documents the owner answered the questions that were left, and looked at the earlier decisions
again. "Recommended" marks an alternative that had been recommended.

| No. | Question | Decision | Alternatives not taken |
|---|---|---|---|
| W1 | Do the known faults wait? | No. They are repaired before 0.3.0, each fault in the code with a failing test first. Small cleanups of the code without an effect for users wait until after 0.3.0. | **Only the data loss first. Release first, then repair:** users upgrade twice, and known faults go out in a new version. |
| W2 | One RabbitMQ queue without a majority stops all others. What comes into 0.3.0? | The repair for AMQP 1.0, and one for AMQP 0.9.1 after a trial on three nodes. If the trial fails, 0.3.0 goes out with a warning for AMQP 0.9.1. | **AMQP 0.9.1 only in step 6. Both in step 6:** the production broker is a cluster (W5), so it can meet this fault. |
| W3 | Automatic indexes on the foreign keys of the application's own tables | 0.3.0 only explains the loss and shows `HasIndex(...).IsUnique()`. The indexes return in the release with the `metadata` column, in a migration of their own. | **In 0.3.0:** every such application needs a migration at once. **Never:** the library then removes a protection from tables that are not its own. |
| W4 | A failed save in an outer transaction (Q7) | A rule in the guide, with tests: never commit that transaction | **The library rolls back:** it would end a transaction that it does not own, and two cases stay open. **A savepoint of the library:** not tried, and at least one more command for each save. |
| W5 | What is the production broker? | A cluster with quorum queues | |
| W6 | On which broker does step 4 measure? This changes C23. | The full series with quorum queues on three nodes, and a short run with classic queues | **Both types on one broker:** no figure for a cluster. **Both, and three nodes in addition:** about 12.6 hours for the pairs alone. |
| W7 | An event reaches the exchange, but no queue takes it, and its type has no `AllowNoSubscribers()` | `Failed` with retries. After about 12.5 minutes it is a dead letter. | **A dead letter at once:** a queue that is created a little late costs a replay by hand, and a cluster that is rebuilt without its queues makes up to 1.8 million dead letters an hour at 500 per second. **Wait without limit:** healthy events wait too. |
| W8 | How does an older dispatcher notice a row that it does not understand? | A version number in `metadata` (Q15) | **An unknown name waits, without a number** (recommended): no additional bytes, but a released name may never change its meaning. **No check:** the message goes out incomplete, without an error. |
| W9 | `ReplayWindow` and the retention of inbox markers | The start refuses a window that is longer than the retention, and logs a warning when the margin is below 2 days | **Refuse below 2 days:** a host that starts today would stop after the upgrade. **No warning:** 14 and 14 days pass in silence. |
| W10 | Used attempts of a set-aside row that an operator brings back | 0, as today. The monitoring guide names the metric `outbox.messages_deferred`, because such a row can wait again and again. | **1:** an outage of about 13 minutes makes it a dead letter again. |
| W11 | Several inbox tables in one database | One setting for the schema of all tables of the library, `outbox` by default ([below Q26](#several-services-in-one-database)) | **A setting for the inbox table only:** small, but two services that publish still read each other's events. **The inbox first, the schema later:** two settings, and users change their setup twice. |
| W12 | How is the rule "two services never share an inbox table" protected? | By the guide, and by a log line at the start that names the tables | **A check of a service name at the start:** finds the mistake, but needs a new name and a stored value. |
| W13 | A paused destination that never comes back (step 6) | Its messages wait and never become dead letters. An alert reports a pause of 5 minutes. | **Spend attempts after 1 hour, or from the start:** good messages become dead letters in a long outage. |
| W14 | The outage test of step 4 | 500 per second during and after the outage, and a second outage of 10 minutes with a broker that answers nothing | **3,000 per second:** about 88 GB on the broker, and a recovery rate that has not been shown. **No silent broker:** the path that can spend attempts stays untested. |
| W15 | Tests on PostgreSQL 18 | A second job on GitHub with the partition and schema tests: 88 tests, about 1.5 minutes | **All tests twice. No.** |
| W16 | Who creates exchanges and bindings (Q16)? | The step is optional and can run at the start of the producer or as a command in the deployment | **Only one of the two:** some installations give an application no right to create exchanges. |
| W17 | Place of the Wolverine middleware for the inbox | A package of its own. It needs EF Core, and it must not need RabbitMQ. | **In the present Wolverine package** (recommended): one package less, but that package needs `WolverineFx.RabbitMQ`, and a test forbids it to refer to EF Core (read). |
| W18 | Compression of `metadata` | No setting of its own | **lz4:** in 50 combinations of sizes the column was compressed only beside a content below 2 KB: 1 of 10 cases with 200 bytes, 2 of 10 with 500 (run). The figures are sizes, not times. A new decision needs a new rule before a new run. |
| W19 | What the first applications use (adds to C14) | System.Text.Json, Newtonsoft, raw JSON, `TransactionScope` and Npgsql. MessagePack and other fast formats come later, so step 3 does not test them against unchanged consumers. | |
| W20 | Longest delayed redelivery | 24 hours | |
| W21 | Wolverine 6 or 7 in step 7 | Decided before step 7. Until then the package stays below 7.0. | **Support 7 first. Compare with 6.** |

**Decided later on 2026-12-28,** after these documents were merged for the first time:

| No. | Question | Decision | Alternatives not taken |
|---|---|---|---|
| W22 | When is the next version released? This changes C3 and W1 to W3. | After all eight steps, with no version between. | **0.3.0 after the repairs** (recommended): users of 0.2.0 get the repairs early. **Together with step 2.** |
| W23 | Which production environment do the plans assume? This changes A22 and C7. | None. This is a library for many different applications, so nobody can measure "the production disk". | **One measured environment:** its figures would hold for that one only. |
| W24 | What may be built after the repairs? | Everything that does not need the measured runs, each part as a change of its own. That is step 2, step 3, the test harness of step 4, step 5 without the alerts that need its figures, and the harness of step 7. Step 6 starts with its design. Step 8 waits for the result of step 7. | **Only step 2 first** (recommended, and chosen at first): a late change to its calls would mean work twice in step 3. |
| W25 | Wolverine 6 or 7 in step 7? This changes W21. | Both | **Only one of them.** |
| W26 | The dispatcher settings fail with Npgsql 11 ([open faults](#open-faults-in-released-code-and-texts)) | The repair is part of the plan. Its place, a change of its own directly after the repairs of W1 and W2 and before step 2, is proposed. | |

What follows from W22:

- The published 0.2.0 keeps the defects D1, D2, D5 and D6 and the open faults below until that release. Some of them lose events.
- Users get everything in one upgrade, the `metadata` column included. The release notes must cover all of it. Where W1, W2 and W3
  say "0.3.0", they mean the change with the repairs. The indexes of W3 still return in step 3, in a migration of their own.
- Small cleanups of the code (W1) wait until the repairs are merged, and not for a release.
- If step 8 is dropped after the comparison, step 7 is the last step, and the owner is asked about the release then.

What takes the place of facts about one environment (W23, the replacements are proposed):

| Earlier question to the owner | Replacement |
|---|---|
| How fast is the production disk? | `pg_test_fsync` runs on the test machine at the start of step 4. Its result stands beside every figure. The guide tells users to run it on their own disk and to compare. |
| WAL and checkpoint settings, distances, free disk | One written reference setup for all measured runs, and rules in the guide to calculate the disk space from rate and size |
| Messages per day, services that share a database | A table of sizes and the rule of W12 in the guide |
| Correlation rules, signatures, the id of the native envelope | The library handles each case, refuses it with a clear error, or the guide describes it. Nothing is assumed about an application. |
| One broker for each database, or a shared one | The design of step 6 must work for both |
| Names of the first applications | The samples stand in for them. C14, W5 and W19 stay as the first target and as the reference setup, not as facts about every user. |

**So the promise of 30 ms holds for the reference setup,** on a disk about as fast as the tested one. A slower disk can add more,
and every text that makes the promise must say so.

**Confirmed again on the same day,** after the new results had been shown: the calls and names of step 2 with `For(batch)`
(section 6 of its design); the wake after a commit, now with the simpler rule of Q5; C4 and C5 (jobs), C7 and C8 (machine and pass
rule), C9 (a missed goal does not block a release), C10 and C13 (missing queues, equal outside ids), C15 (1, 14 and 16 days), C20
and C21 (gain of a migration). The other decisions were not asked again. No new result speaks against them.

### Open faults in released code and texts

These were found by the checks. They are not part of the design. The released 0.2.0 still has them, except where an entry
says otherwise (W22). Branch `fix/repairs-before-0.3.0` holds the repairs: **repaired, not released** marks what it repairs,
and the text after it gives the behaviour as it is there now. Each repair in the code came with a test that failed first,
except the lock for two contexts that save at the same moment (probe only). Still open: the foreign key indexes,
whose texts only are corrected (they return in step 3, W3), and the limits of the RabbitMQ repairs named below. Npgsql 11
(W26) is repaired on branch `fix/npgsql-11`.
**Decided (W1 to W3, W22, W24):** one change with these repairs, then the next steps. No version is released between.

- **`LISTEN/NOTIFY` could abort a business transaction** (run, both layouts, also in 0.2.0). **Repaired, not released.** It
  needed `AddOutboxListenNotify` and an application that saves inside a `TransactionScope`. The first event save of a process
  started the loop that sends the signals. Its connection could join the caller's transaction, and then the commit failed with
  `TransactionAbortedException` and stored nothing. In one test 0 of 10 commits succeeded when 20 ms or more passed between the
  save and the end of the scope. The loop also kept the trace and the `AsyncLocal` values of the first request for the life of the
  process. The `LISTEN` loop and the WAL watcher start with the dispatcher, so only an application that called `WaitAsync` or
  started the host inside a scope met the fault there; `LISTEN` then heard nothing afterwards, without a log line (run). Now all
  three loops (`NOTIFY`, `LISTEN` and the WAL watcher) start without the caller's context, so they never join its
  `TransactionScope`, and the signal comes after the commit (next point).
- **The wake inside a `TransactionScope` or an enlisted transaction came before the commit** (run). The dispatcher found
  nothing, and the event waited for the poll. **Repaired, not released,** by rule 4 of
  [Q5](#q5-what-a-successful-publish-call-means) with its three details. The EF Core interceptor now signals once, when that
  transaction has ended without a rollback, also when the answer of its commit was lost (`InDoubt`), and none after a rollback.
  One handler of each notifier serves every save and every context of one transaction; it is removed and added again under a
  lock, so two contexts that save at the same moment give one signal (a probe without the lock gave two in 10 of 200
  transactions). The transaction is read when a save that can store an event begins, on the caller's thread, so a blocking
  wait on `SaveChangesAsync` in a scope without async flow also signals only after the end, and `outbox.commit_duration`
  records no value for it. A nested save that ends without writing (it fails and is caught, or another interceptor answers it)
  gives the save around it back its own transaction and commit-time start, at any depth (test); before, that save signalled
  inside its scope and timed from the nested save. A transaction disposed before the save ends no longer makes a successful
  save throw; the save signals at once (test). After `scope.Complete()` the read finds no transaction (`Transaction.Current`
  throws there, and only that is caught), so an empty save works, and a save with an event fails on EF's own connection inside
  EF's save, whose failure path keeps the rows of a save around it (run). The tests fail on the trial, one for each detail: a lost
  answer gave no signal, two interceptors of one notifier gave two signals, and after an inner `RequiresNew` scope the notifier's
  connection joined the outer scope, whose commit failed with 55000 (run). 634 tests of the notifier, writer, interceptor and WAL
  classes passed for each layout (run).
  Known limit: in a scope without async flow, an interceptor registered after the outbox one that waits asynchronously lets
  EF open the connection on another thread, outside the scope. The rows are then stored at the save even when the scope
  rolls back, and the signal comes late after a commit and not at all after a rollback, so the poll finds them. The guide
  advises `TransactionScopeAsyncFlowOption.Enabled` (probe).
- **Foreign key indexes:** a context that derives from `OutboxDbContext`, or calls `AddOutboxConventions()`, gets no automatic
  index on any foreign key, also not on the application's own tables. The next migration of an existing application then contains
  `DropIndex` (run). This was decided on 2026-11-09. For a one-to-one relation the lost index is the unique one, so the database
  then accepts a second row for the same parent (run). A way out exists: override `ConfigureConventions` and do not call the base
  method, leave out `AddOutboxConventions()` in a context of one's own, or write the index in the model, with `IsUnique()` for a
  one-to-one relation (run). **Texts corrected, not released:** the README, the guide, the release notes, the XML comment of
  `AddOutboxConventions` and the EGM of the model now describe the loss and say that the call is optional. **The code stays
  open:** the indexes return in step 3, in a migration of their own (W3).
- **RabbitMQ, one queue without a majority stopped all others** (run, RabbitMQ 4.4.1, three nodes). No event was lost in either
  case. A single broker without quorum queues cannot lose a majority, but on AMQP 1.0 a queue that hangs for another reason would
  do the same (read). On AMQP 0.9.1 only a quorum queue was tried.
  - AMQP 1.0: 128 unanswered sends to one queue counted as an outage of the broker, and the worker stopped for every destination.
    684 of 1,500 healthy messages were sent, and `ChargeUnavailableAfter` did not help. **Repaired, not released.** With
    `RoutingKeyForType` or wire formats the link then reports plain `Unavailable`, so batches that also hold rows of other
    destinations go on: in a run all 1,500 were sent. With one target it stays an outage. Still open: a fresh batch with only
    rows of the hanging queue publishes nothing, counts as an outage and is read again, until `ChargeUnavailableAfter` ends
    that stall or the queue answers. Because the result is plain `Unavailable`, the retry lane spends no attempts when no
    destination answers, as long as this process also reads fresh rows.
  - AMQP 0.9.1: with 33 or more unanswered messages on one channel the whole connection stood still after about 400 messages. With
    31 nothing happened. In a run with the worker 1,008 of 1,500 healthy messages were sent. With `ChargeUnavailableAfter` the
    healthy ones that waited were charged too. **Repaired, not released, after a trial on three nodes (W2).** Each channel counts
    the unanswered messages for each exchange and routing key. Once one of them has passed its time limit, further ones to that
    destination on that channel are refused as plain `Unavailable` while it has 31 unanswered, or while the channel holds 16 that
    passed their time limit. A late answer brings the destination back. With the worker and used channels, 1,500 of 1,500
    healthy rows went out in under 30 s and none was charged, in seven runs (one or four batches, per message or `BatchPublish`,
    with and without `ChargeUnavailableAfter`). All 500 rows of the queue that hung went out after the majority returned, and
    every row counted as sent was in its queue (run). With two of three nodes stopped, 100 rows with retry_count 1 kept it for
    the whole 90 s and all 2,000 rows went out afterwards (run). **Known limits, still open:** plain `Unavailable` costs this: a
    fresh batch made only of rows of the queue that hangs is an outage and waits until `ChargeUnavailableAfter` ends it. Not
    covered: more than 32 messages sent at once to such a queue before any passed its time limit, and a new channel. There the
    first message to the queue holds every confirm of that channel for 65 s until the broker rejects it. Without
    `ChargeUnavailableAfter` the healthy rows only waited (all sent by 197 s, none charged). With `ChargeUnavailableAfter` 5 s
    every one of the 1,500 healthy rows spent 3 of its 5 attempts (retry_count 3) and the 500 rows of the queue that hung reached
    3 too (run), so the option must be well above 65 s or unset. The messages of the queue that hangs still spend their attempts
    (retry_count 3 within 50 s in the used channel runs) and are dead letters after about 12.5 minutes, until step 6 pauses them.
    Also not covered: the counts belong to an exchange and routing key, and the publisher does not know the bindings. Several
    keys bound to one such queue each start without a timed-out message, so together they can pass 32: 16 past their time
    limit on one key, a window of 16 on a second, one more on a third. On three RabbitMQ 4.4 nodes three keys with 16 each
    stopped the connection about 3 s later; the healthy queue got 298 messages, then none until the majority was back (with
    one key, 41,313 in 30 s) (run, publisher only, without the worker). No small rule closes this without refusing healthy
    new destinations, so none was built; one routing key per queue through `RoutingKeyForType` avoids it, and step 6 must
    isolate by queue or by connection.
  - AMQP 0.9.1: one message that the broker never answered made the confirm tracking of its channel grow with the healthy
    traffic beside it, from 64 to 8,192 slots after 4,096 healthy sends, and it never shrank (test). **Repaired, not
    released:** such a message is set aside once its deadline has passed, so the tracking grows at most by the sends made
    within one publish deadline and then stops growing, however long the destination stays silent; a late answer still
    brings its destination back without settling another message (test). A batch that met such a destination while the
    connection was down went on sending; it now stops at that outage (test).
  - AMQP 1.0: when the publisher replaced its connection, messages in flight on other links were reported as a missing
    destination and could be charged one attempt. **Repaired, not released:** they are an outage now and are not charged.
    A link whose open finished during the replacement was used unmarked, with the same fault (test with a held open). Now a
    replacement marks the old connection as retired before it lists the links; such a link is left to the closing
    connection, which ends it, and opened again on the new connection, or the publish is an `Outage` while the old one
    closes. An accepted message stays published (test).
- **Partitions:** when the scan of an expired partition took longer than the command timeout, 30 s by default, the whole cleanup
  ended, every time (run with 1 s). Nothing was deleted then, also no inbox marker. Partitions are off by default. **Repaired,
  not released.** The scan now has `DetachTimeout` as its limit, at least 2 minutes, and a larger value set by the application
  is kept. A scan that takes longer is a warning that names the partition and the limit, and it skips only the drop of that
  partition, and the cleanup goes on with the other partitions and the inbox purge. After a timeout of the first scan the
  partition stays attached, so the row purge deletes its expired rows. After one of the second scan, just before the drop, it
  is already detached and keeps its rows until a later cleanup finishes that scan. When the server answers a cancel so late
  that Npgsql closes the connection, the cleanup opens it again. A scan that the server ends (`statement_timeout`) is a warning
  too, with PostgreSQL's message, and skips only that drop (test). `DetachTimeout` can be set through
  `AddOutboxPartitioning(OutboxPartitioning, bool)` and must be at most 4,294,967 s, about 49.7 days, the longest command
  timeout Npgsql takes (test); a larger value made every cleanup fail.
  `storage-layouts.md` said that a new column reaches every partition. It does not reach a detached one
  ([guide, step 3](2026-12-28-steps-3-to-8-guide.md#2-step-3-wire-contract)), and such a table cannot be attached again
  (42804). Before the repair every cleanup then failed. Now, while that partition holds rows that retention keeps, such as
  pending ones, the cleanup skips it with a warning that names the table lacking the column, also the records twin on Split
  and with `outbox` on the `search_path`, and quotes PostgreSQL's message; its pending rows are not sent until the column is
  added to it; without such rows it is dropped. On PostgreSQL 18 a partition whose detach is not finished then cannot be
  finalized either, and no other partition of the table can be detached, so none is dropped until then; the row and inbox
  purge still run (run on 17 and 18). The text is corrected. The partition and schema tests also run on PostgreSQL 18 in CI.
- **NATS headers (repaired, not released):** a type name of a wire format, or a content type, with letters outside ASCII
  arrived with question marks, and the row counted as published (run). The publisher now refuses such a text when it is
  created, unless the header encoding of the connection can hold it (`ArgumentException`). A content type from a serializer of
  the application is checked for each message, and such a message is `Failed` and not sent. A strict encoding that throws
  instead of writing a question mark is treated the same way (test). Every consumer needs the same
  encoding, so an ASCII name (`TypeName`) is the safe advice; the guide says so.
- **README and guide (corrected, not released):** a warning against Wolverine's `AutoPurgeOnStartup()`. A host that sends events
  and has it can delete waiting messages at its start, which count as published (run: 5 of 5 gone without `AutoProvision()`,
  none with it). The Wolverine listener example had no rule for a database that is away: 20 of 20 messages went to the dead
  letter queue (run). With `PauseThenRequeue` all were handled after its return (run). The rule now also looks inside the
  `DbUpdateException` of a failed save, two levels down; with WolverineFx 6.59.1 it matches a query, a save and a save under
  `EnableRetryOnFailure`, and not a duplicate key (run of its match object). The recipe for groups now says, as the recipe for
  single messages does, that a Kafka consumer needs `EnableAutoOffsetStore = false` and a `Seek` after a failure. Without them
  messages are lost (run: 16 of 32, and 8 of 32 without the `Seek`).
- **Guide, a failed save in an outer transaction (corrected, not released):** the guide did not warn against committing it
  ([Q7](#q7-publishing-without-business-data)). Now rule 7 of the EF Core save rules does: roll back, then do everything again
  with a new context in a new transaction. Its text for inbox handlers said that without EF Core's savepoint the transaction
  stays aborted after a failed save. After a conflict it does not, and it can hold a part of the save (run with a plain
  transaction).
- **Monitoring guide (corrected, not released):** the query for long transactions could miss a transaction that holds only a
  transaction id, such as an idle claim (run with a plain session; the real dispatcher was listed in all 23 samples), and the
  text on HOT updates was wrong, also in `storage-layouts.md`: a completed row never gets one (run, both layouts). The statement
  that brings set-aside rows back put them in front of every new event (run). With `next_retry_at = clock_timestamp()` they go
  through the retry lane, beside new events. With `retry_count = 0` (decided, W10) a row whose destination is still missing on
  the publisher's own exchange is then put off again and again and does not become a dead letter (run), so the text names
  `outbox.messages_deferred`. This statement is newer than 0.2.0.
- **Guide (corrected, not released):** four warnings were missing. A JetStream stream with interest retention confirms a message
  and drops it when no consumer exists for its subject, and the row counts as published (run). A stream with limits deletes the
  oldest messages when a limit is reached, also unread ones (run: 3 confirmed, 1 left). So the limits must lie above the
  longest outage of a consumer; `discard: new` makes the stream refuse a message at a count or size limit, but `max_age` still
  deletes unread messages (run). On a new RabbitMQ channel or link, one message to a quorum queue without a majority also held
  back the confirmations of healthy queues for more than a minute (run, RabbitMQ 4.4). `InboxFilter<T>` beside MassTransit's own
  `UseEntityFrameworkOutbox` on the same context fails at every delivery (run).
- **Release notes (corrected, not released):** the upgrade part now says that a store must accept a `RetryCount` of -1.
- **`UseOutboxDispatchSettings` fails with Npgsql 11** (run, W26). **Repaired on `fix/npgsql-11`, not released.** Npgsql 11 has no
  `Multiplexing` setting any more. The library is built against 10.0.3 and sets it, so an application with Npgsql 11 gets a
  `MissingMethodException` when it builds the data source of the dispatcher. The packages accept Npgsql 11, because they name
  10.0.3 only as the lowest version. Wolverine 7.4.3 brings Npgsql 11.0.0 with it. EF Core's provider 10.0.3 has no upper limit for
  Npgsql either (read).
  - The planned repair: set `Multiplexing` to false only where `ContainsKey("Multiplexing")` is true. It is true on 10.0.3 and
    false on 11.0.0 (run). Setting it by name without that question throws on 11.0.0 (run).
  - It is the only place where the library does not compile against 11.0.0 (run). Without that line, the library built against
    10.0.3 ran on 11.0.0 with 1,640 PostgreSQL tests for each layout: 1,638 passed. The tests of the brokers were not run.
  - The two others are one test in its two forms. A `TransactionScope` is completed after a save in it failed and the application
    ignored the error. On 11.0.0 the end of the scope throws `TransactionAbortedException`, on 10.0.3 it was silent. The test
    must accept both and still check that nothing is stored. The run stopped before that check. The guide names the difference.
  - Proof: a failing test first, on Npgsql 11, then a job on GitHub that runs the PostgreSQL tests with Npgsql 11 beside those
    with 10.0.3 (proposed). The lowest version stays 10.0.3. The guide says that Npgsql 11 itself refuses the
    keyword `Multiplexing` in a connection string.
  - Four benchmark programs set `Multiplexing` too. They change only when they move to Npgsql 11.
  - The repair: the setting is set by name where `ContainsKey("Multiplexing")` is true, as planned. The two tests fail on 11.0.0
    before it (run): 7 tests of the dispatcher settings per layout class with `MissingMethodException`, and the scope test in
    its two forms with `TransactionAbortedException`. After it, both classes pass on 10.0.3 and 11.0.0 in both layouts (run).
    On 10.0.3 a caller's `Multiplexing=true` becomes false (run). `ci/test-npgsql-11.sh` and the job `npgsql-11` run the
    suite with 11.0.0 against the library built on 10.0.3: 2,770 tests pass on each layout (run). `WolverineInboxClaimTests` (4)
    stay out, because WolverineFx.Postgresql 6.59.1 reads the removed setting itself (run).
  - EF Core's providers 10.0.3 and 10.0.4 use the removed setting too when they create or delete a database. With Npgsql 11,
    `MigrateAsync` or `EnsureCreatedAsync` on a missing database and `EnsureDeletedAsync` throw `MissingMethodException`;
    migrations on an existing database work (run). The library cannot repair that; the release notes say it.

## 4. Defects found

### D1. A swallowed SQL error loses the delivery

**State: repaired in the inbox sessions, not released. One gap was found later, see below.** The description below is the
behaviour of 0.2.0 and of `main` at `e830ede1`.

**What happens.** An inbox handler runs a statement that fails, for example a duplicate key. The handler catches the
exception and returns normally. PostgreSQL has already aborted the transaction. The library then sends `COMMIT`.
PostgreSQL answers with a rollback, and Npgsql does not report that as an error. `InboxProcessor` returns normally, so the
consumer acknowledges the message.

**Result (probe).** No business row, no inbox marker, no error. The message is gone.

| Session | Handler | Delivery reports | Stored |
|---|---|---|---|
| Npgsql | catches a failed statement | success | nothing |
| EF Core | catches a failed raw SQL statement, no tracked change | success | nothing |
| EF Core | the same, plus a tracked change | `DbUpdateException` | nothing (correct: the message comes again) |
| EF Core | catches a failed `SaveChangesAsync` and clears the tracker | success | marker and earlier row (correct: EF Core sets a savepoint) |

**What was documented.** The guide warned about this for `NpgsqlOutboxWriter` only. The inbox pages did not mention it,
and there the library sends the `COMMIT`, not the application.

**The repair.** An inbox session no longer reports success for an aborted transaction. The delivery fails with
`InvalidOperationException`, or with `DbUpdateException` when an EF Core session still had rows or events to save. The
PostgreSQL error `25P02` is the inner exception in both cases.

- **Npgsql session:** it first checks that the handler has not ended the transaction. Then it sends a trivial statement
  and `COMMIT` in one round trip. On an aborted transaction the statement fails, and the `COMMIT` does not run. The first
  delivery on each physical connection needs one more round trip, to prepare the two statements. A delivery without a
  handler allocates 1,528 bytes instead of 1,304.
- **EF Core session:** EF Core must send the `COMMIT` itself, because its interceptors wake the dispatcher. So the session sets a
  savepoint before every commit, and an aborted transaction refuses it. Nothing ever rolls back to it. Npgsql sends a savepoint
  together with the next command (read), so it costs no round trip, and handlers that write nothing or only raw SQL send one
  command less than with the first version of the repair (run, counted). After a failed check Npgsql closes the connection.
- **The first version trusted the row count of the save** and sent a check only when nothing had been written. An EF Core callback
  that ignored an SQL error after the save (`SavedChanges`) then still lost the delivery (**run** by the review of step 1).
- **Limit:** a transaction interceptor that runs its own SQL while EF Core is already committing (`TransactionCommitting`) and
  ignores the error. The check has passed by then, and the delivery is lost (run). The owner chose to document it.
- **Gap, closed in step 1: an interceptor that answers the session's final save itself** (`SuppressWithResult`). EF Core then
  writes nothing and returns the number that the interceptor gave. **Run** with the code before this repair, with the
  interceptor before and after the one of the outbox:

  | The handler left | Answer 0 | Answer 1 |
  |---|---|---|
  | rows or events to save, healthy transaction | Acknowledged. **Only the marker is stored**, so a repeat counts as a duplicate.
  | The same |
  | an aborted transaction | The delivery fails (correct) | Acknowledged. **Nothing is stored.** |
  | only raw SQL, healthy transaction | Acknowledged, everything is stored (correct) | The same |

  Such interceptors are rare, and 0.2.0 has the same fault (read). The repair, which the EF Core unit of work uses too
  (`EFCoreCheckedSave`):

  1. If a change in the tracker or a waiting event is left after the save, the delivery fails and nothing is stored.
  2. Otherwise set the savepoint and commit.

  - **Two earlier versions asked before the save whether there was something to save.** The savepoint makes that question
    unnecessary. The first of them had two faults. It asked after it had switched off the automatic savepoints, so an error in
    the search for changes left them off for the next use of the context (run). And it did not count waiting events, so a handler
    that only publishes an event paid one more round trip (run: 3 commands, not 2).
  - **Cost:** no further round trip for rows, events, raw SQL or an empty handler (run, counted), but one more search for
    changes in each delivery, which now looks only at the states of the tracked entities.
  - **Not caught:** an interceptor that answers the save *and* clears the tracker or accepts the changes, when only rows were to
    be saved. The rows are lost and the delivery is acknowledged (run). From outside it looks the same as an interceptor that
    wrote the rows itself, which must keep working. A plain property that is changed after the save is lost too (run), as with
    every EF Core save. The guide therefore advises against such interceptors.
  - An interceptor that adds rows *after* the save makes the delivery fail. In 0.2.0 those rows are lost without a sign (read).
  - **Permanent tests** cover these cases, the same message again on the same context, a third delivery and the number of
    commands. No test covers the real acknowledgement through a broker adapter for a save that was answered.
- **New restriction:** an inbox with a lock-wait limit no longer works with `Multiplexing=true` in the connection string,
  because Npgsql cannot prepare statements with it. Without the limit it never worked (read).

Tests: `InboxFailedAttemptTests`. The guide has a new section, "An SQL error in an inbox handler".

**Two effects.** A handler that ignores a duplicate key on purpose must use `ON CONFLICT` or a savepoint. Otherwise its
message now fails on every delivery. That is right where work was lost, but it also hits a handler whose row already exists,
where only the inbox marker is lost today. It concerns every failed statement that a handler catches, such as a lock timeout
or a failed read. If the cause stays, the message ends in the error queue or holds up its Kafka partition, and an effect
outside the database, such as a mail, repeats with each delivery. A failed `SaveChangesAsync` is not affected, because EF
Core sets a savepoint. The exception is a save that is canceled while its statement runs: EF Core uses the same token for
the rollback to the savepoint, so the transaction stays aborted. Before the repair such a delivery was lost too (tested). In
a group (`ProcessBatchAsync`, `InboxBatchConsumer<T>`) one swallowed error lost every message of the group (**probe**:
success reported, no marker and no row), and now the whole group fails. The remarks of `InboxBatchConsumer<T>` name the
savepoint. A claim in the caller's own transaction is not covered, because there the application commits.

**The unit of work, repaired too (C1).** After a swallowed SQL error, a unit without events reported success, and nothing was
stored. That held for the Npgsql unit in every writer mode and for the EF Core unit. With an event all of them failed correctly.
The same check repairs them. Tests: `UnitOfWorkAbortedTransactionTests`. The cost (read, and tested for the inbox session with
the same code):

| Commit | Extra round trip |
|---|---|
| EF Core | none, because the savepoint travels with the `COMMIT` |
| Npgsql, with an event | none |
| Npgsql, without an event | none, because the check travels with the `COMMIT`. The first use on each connection needs one to prepare it. |

### D2. A failed EF attempt still publishes its event

**State: repaired for attempts of an inbox session, not released.** The description below is the behaviour of 0.2.0 and of
`main` at `e830ede1`.

**What happens.** An event staged with `AddPendingMessage(dbContext, message)` waits in a list beside the context. When an
inbox attempt failed, the session cleared the change tracker but not that list. The next save on the same context wrote
the old event as well.

**Result (probe).**

| Situation | Events stored | Rows stored |
|---|---|---|
| `EnableRetryOnFailure`, first attempt fails before a save, new event id per attempt | event 1 **and** event 2 | row 2 |
| The same, with a fixed event id | none: the retry fails with "already being tracked", and so does the delivery | none |
| `EnableRetryOnFailure`, the handler saves right after staging, and that save fails once | event 1 **and** event 2 | row 2 |
| Shared scoped context, the framework retries the delivery | event 1 **and** event 2 | row 2 |
| Shared scoped context, message A fails for good, then message B succeeds | **the event of A** | the row of B |
| The handler catches a failed save, clears the tracker and returns | **the event of the dropped row** | none |
| The same, and it stages a second event, such as "rejected" (only `main`) | **both events**, for one message | none |
| New context per attempt | event 2 | row 2 (correct) |

The case with messages A and B is the worst: work that was given up is announced by an unrelated message.

**Who is affected.** Applications that publish from an EF Core inbox handler with `AddPendingMessage(dbContext, …)` and do one
of these:

- use a retrying execution strategy;
- use one context for several deliveries or attempts. `AddInboxServices()` without a type argument shares the scope's context;
- catch a failed save in the handler, clear the tracker and return. This needs no retry and no shared context.

Outside an inbox the same list causes the same fault: code stages an event, clears the tracker or rolls back before the save,
and later saves again on the same context (appendix).

**Workaround on 0.2.0.** Use a new context for each delivery attempt, and let the exception of a failed save leave the
handler. With `EnableRetryOnFailure` there is no complete workaround, because the retry uses the same context. Saving
right after staging helps only while that save succeeds.

**The repair.** A session that ends without a commit now drops the events staged on its context, together with the tracked
rows. Tests: `InboxFailedAttemptEventTests` and `InboxFailedAttemptTests`. The rows of the table in which a handler
catches a failed save stay open: [Q9](#q9-events-when-a-handler-fails-or-retries) lists every open case.

### D3. An ambient event in an async handler is dropped

**Result (probe).** `AddPendingMessage(message)` without a context, called in an `async` handler that does not save by
itself, stores the row and the marker but no event. There is no error. The same call in a synchronous handler works. The
guide states the rule, but nothing warns at run time.

The same loss happens outside an inbox: an `async` service publishes without a context, and its caller saves. The order is
stored, the event is lost, and there is no error (**probe**, `main` only). And in one database the event can go to another
context that saves first, and then survive the failure of its own order ([Q6](#q6-tying-an-event-to-its-transaction)).
**Done (C2):** the two context-free overloads are obsolete, with the compiler warning `OUTBOX001`.

### D4. Weaknesses found by reading

These were found by reading. Only what is marked "run" was tried later.

| Finding | Effect | Proposed handling |
|---|---|---|
| A canceled `COMMIT` that the server never answered surfaces as a plain `OperationCanceledException` (`NpgsqlArrayOutboxUnitOfWork.cs:78`) | The caller reads it as "not stored", although the row may be stored | [Q10](#q10-safe-retry-after-a-lost-answer) |
| A batch stays open until every publish has finished, at most 30 s (`OutboxOptions.cs:129`), and one message has no limit of its own | One destination that never confirms can hold each lane to about 100 messages per 30 s, for all destinations (calculated), and in the worst case the lane stops (run) | [Q27](#q27-outages-and-recovery) |
| A returned RabbitMQ message is matched by comparing its message id with the row id (`RabbitMqConfirmedChannel.cs:305-321`) | Correct today. With an outside id on the wire, a returned message would be saved as published | Fix before [Q13](#q13-which-identity-survives) ships |
| With `SingleTable`, partition detection and the schema check pass when the table is missing. With `Split` the start fails, but the error names a missing index | With `SingleTable` the host starts and fails later | **Repaired in step 1:** the start fails and names the tables and the script ([Q28](#q28-help-for-installation-tests-and-diagnosis)) |
| A publisher sends a row with an unknown payload encoding without a header (`OutboxWireText.cs`) | A consumer cannot decode it | **Repaired in step 1:** no publisher gets such a row. It waits like a row of an unknown type and spends no retry. |

### D5. A repeated save wakes nobody

**State: repaired, not released.** The description below is the behaviour of 0.2.0 and of `main` at `e830ede1`.

**What happened (probe),** both layouts. The guide's recipe for a retrying strategy saves with
`acceptAllChangesOnSuccess: false`. When the first attempt was rolled back and the save was repeated, the event was stored
once, as it should be, but the second commit gave no wake signal. The event then waited for the next poll, 5 s by default.
Nothing was lost.

**Cause.** The interceptor remembered the transaction of the first save by its id. The commit of the second one did not match.

**Repair.** The interceptor remembers that saved events belong to a transaction whose commit it has not seen. When a later save
begins outside that transaction, it looks through the tracked entities for event rows that EF Core is about to insert. If there
is one, the save is a repeat. It then signals like a first save: at once, or at the commit of its own transaction. A rolled-back
save that is given up wakes nobody. An ordinary save does not search.

An interceptor registered after the library's one can answer a save with a number above 0, and nothing is written. When the caller
also keeps the rows as they are (`acceptAllChangesOnSuccess: false`), EF Core gives no sign of the difference. Such a save signals,
and the next one looks for the rows again. So one wake may be needless, but the save that stores the event always wakes.

**The first repair remembered the first event row instead.** The review of step 1 found three faults in it: no wake when only
the other events were repeated, a needless wake after a failed repeat was given up with `AcceptAllChanges()`, and a row that
stayed in memory after `ChangeTracker.Clear()`. The present repair keeps no row.

A simpler version was built first and rejected: signal at the next commit of the context, whatever it contains. A second
transaction between the rollback and the repeat used that signal up, and the repeat stayed silent.

Twenty test cases per layout fail without the repair and pass with it (`EFCoreRetryTests`). They cover one and two lost
attempts, and nine ways to repeat a save, each with the synchronous and the asynchronous calls. More tests check that a save
that was given up wakes nobody, that a partial repeat wakes once, and that a detached or cleared row is not kept in memory.

**Not covered.** When the answer to a `COMMIT` is lost although PostgreSQL stored the event, EF Core reports no commit, so the
event waits for the poll (read).

### D6. A broker restart loses events sent through the Wolverine bus

**State: repaired in step 1 (C12), not released.** The description below is the behaviour of 0.2.0 and of `main` at `e830ede1`.

**What happens.** `WolverineOutboxPublisher` needs an endpoint with `SendInline()`. Wolverine 6.59.1 marks a message as
persistent only when the endpoint is *durable*, so an inline message is sent as non-persistent (read,
`RabbitMqSender.SendAsync`). RabbitMQ confirms it, the outbox row counts as published, and a restart of the broker deletes it
from a classic queue.

**Result (probe).** 200 messages to each queue, all confirmed, then one normal restart of RabbitMQ 4.4.1:

| Sent through | Queue | Reported as published | In the queue after the restart |
|---|---|---|---|
| `WolverineOutboxPublisher` | classic, durable | 200 | **0** |
| `WolverineOutboxPublisher` | quorum | 200 | 200 |
| `WolverineOutboxPublisher`, with an envelope mapper that sets `Persistent = true` | classic, durable | 200 | 200 |
| RabbitMQ client directly, persistent | classic, durable | 200 | 200 |

The direct RabbitMQ publisher sends persistent messages. MassTransit marks messages as durable by default, so its bus publisher
is not affected: after the same restart a classic queue still held 200 of 200 messages (**probe**, MassTransit 8.5.12).

**Repair (C12).** The library wraps the envelope mapper of every endpoint that the outbox uses and sets the flag there. This
covers every message on such an endpoint, also those that the application sends there itself. The start fails when an endpoint
was looked up before the host started, or when its mapper was replaced afterwards, and the error names the endpoint. A test
restarts a real broker: a classic queue kept 20 of 20 messages in all six ways to configure the endpoint, and none without the
repair. The cost: a classic queue must write each message to disk before it confirms.

**Found beside it, and repaired too (row 6 of section 12).** A host with a sending failure rule (`opts.SendingFailure`) that
matches the error makes Wolverine swallow a failed send, and the outbox row counts as published. This happened with `Discard()`,
`MoveToErrorQueue()`, `ScheduleRetry(...)`, `RetryOnce()`, `PauseSending(...)` and `CustomAction(...)`, and also for a rule of a
single endpoint (`ConfigureSending`) (**probe**, missing exchange). The startup check of 0.2.0 does not look for such rules. Two
repairs were tried (**probe**):

| Repair | For | Against |
|---|---|---|
| Refuse the start when a rule can apply to an endpoint of the outbox | Loud. About six lines, with public calls only. | It also refuses harmless rules, such as Wolverine's own example for messages that are too large. A working 0.2.0 host would not start after the upgrade. It does not see a rule that is added later. |
| **Check after each send** (chosen) | If the send returned normally but `envelope.SendAttempts` is above 0, a rule took a failure, and the row does not count as published. About three lines. It caught all seven rules without a false alarm. | If Wolverine's own second try succeeded, the message goes out once more. At-least-once allows that, and it happens only in hosts with such a rule. |

Built: the check after each send, and one warning at startup for each endpoint, which names the rules found. The check asks
first whether the endpoint is disconnected, and then reports an outage. Otherwise it reports `Failed`, with a text that names
the rule as the cause.

A rule for *another* error has the same effect, because Wolverine counts every failed attempt. When its own next try delivers
the message, the outbox sends the event once more (run).

**What the check costs when the rule's own retry succeeds** (**run** with the check in a copy of the publisher):

| Rule | Which tries fail | Result |
|---|---|---|
| `RetryOnce()` | Only the very first | Two copies with one event id, then published |
| `RetryOnce()` | The first try of every send | `Failed` five times, and five copies with one event id. With a retry limit of five the row then becomes **a dead letter, although the event arrived** (read, the run did not include the dispatcher). |
| `ScheduleRetry(1 s)` | The first try of every send | `Failed` each time. No copy arrived within 4 s, so here the check prevents a loss. |
| `Discard()` for another error, 200 sends at once | None | All published once, no false alarm |

So these copies are limited by the retry limit, because `Failed` spends an attempt. A crash, a manual repeat or an outage can
add more. An outage spends none, so the check must never report one for a connected endpoint. The text of the dead letter says
that the event may have arrived, so that nobody sends it again without a check. A test follows such a row through the
dispatcher into the dead letters.

**A second way to lose a send, without any rule.** When an endpoint has telemetry enabled, Wolverine catches a
`NotSupportedException` of the envelope mapper and goes on. The outbox row counted as published, and the queue held no message
(**probe**). The check after the send does not see this. It matters because the guide tells users to write a mapper. If the
library sets the flag through a mapper of its own, that mapper can wrap the user's mapper and turn this exception into another
type, with the original inside. **Built:** wrapped in this way the send is reported as `Failed`, with telemetry on and off.
With a `Discard()` rule for the new type only the check after the send catches it, so both repairs are needed. The library wraps
every mapper that a user configured. Tests: `WolverineSendLossTests`.

**A third way: a host that stops (run by the review of step 1).** Once Wolverine shuts down, its retry block returns without sending
(read). A send that already had its route then looked successful, also through the dispatcher and a database, and the row was
completed. The check after the send does not see this, because no attempt failed. **Built:** the library's mapper runs inside
Wolverine's RabbitMQ sender, so it marks the messages that get that far. The mark goes into a public property of the envelope
(`RoutingInformation`) after every rule of the host has run, and keeps the value that a rule set there. Only a marked message can
count as published. An unmarked one stays pending without a spent retry when the host stops, and is `Failed` otherwise. An error
during the stop counts as an outage. A message that RabbitMQ confirmed just before the stop still counts as published. The tests
run the library's own worker too, registered before and after Wolverine, and stopped one after the other and at the same time.

**A fourth way: a rule that delays the message (run by the review of step 1).** Wolverine keeps a delayed message in a local
queue and returns. **Built:** the publisher sees the delay before anything is handed over, and reports `Failed`.

**What every bus adapter must state.** Three of the four ways had one cause: a normal return was taken as proof. An adapter must
name the point at which the broker has the message, who repeats a failed send, and which settings of the host can break that.

## 5. Corrections to the hand-over

Most statements in the hand-over are right, including the figures for the December runs and the pinned line ranges. These
need a correction:

| The hand-over says | Correction |
|---|---|
| 3.5 KB (direct) against 27.5 KB (MassTransit) per message are publisher-only figures | They include the consumer in the same process (`README.md:674`). The direct publisher alone allocates about 0.35 KB at 512 B (`README.md:667`). |
| The paced harness gives usable allocation figures for the 10 KB goal | Not with server GC on .NET 10. In 15 of 20 runs of 2026-12-25 the process total is smaller than the payload check that it contains. The cause is very probably a known fault of the runtime: when server GC reduces its number of heaps, `GC.GetTotalAllocatedBytes` forgets the bytes of the heaps that it switched off. It is fixed in .NET 11 ([dotnet/runtime #131069](https://github.com/dotnet/runtime/pull/131069)), and a small test program showed the same error on 10.0.15. Measure allocation in runs of its own with `DOTNET_GCDynamicAdaptationMode=0` in both arms, and reject a report whose total is below its payload check. |
| Neither outage run met its conditions | The verdict is "invalid", not "failed". Both runs dropped offered messages. In the repeat at 800 per second, with four batches, the outbox was empty after 4 s, but the consumer finished only after 80 to 83 s. At 1,500 per second it did not finish inside the window. An empty outbox says little about recovery. |
| The outage runs used "an earlier build" | They used a preliminary version of #79 that never reached `main`. Repeat them before changing a default. |
| A stuck message is dead-lettered after 905 s | The sum is right: 755 s of waits, plus five attempts that each hang for the 30 s of `PublishBatchTimeout`. Since #79 it is much rarer, because the retry lane is not charged while the fresh lane is in an outage. |
| The new lower bound fixes the repeated index scans | True, with a side effect: a message that commits more than 10 s after its id was made is found up to about 5 s later (`docs/performance/release-notes.md`). |
| In-flight messages = replicas × concurrent batches × parallelism | Use concurrent batches **plus one**. The retry lane runs beside the fresh lane. |
| Consumer ids break on a rename | Only the default does. A fixed id is already supported (`InboxConsumer.cs:53`). What is missing is a check for two consumers with the same id. |
| 2.6 to 5.27 TB and 350 GB for retention | Right for 8 KB messages at 1,000 per second. At 3,000 per second it is 7.8 TB or more for 7 days, and about 1 TB of markers for 30 days (calculated). Cleanup runs only if a host registers it. |
| Custom headers are dropped (`next-ideas-2026-12-25.md`) | Out of date. Unchanged consumers may need them, and that requirement is confirmed. |
| Signalling after an own commit is an open question (Q8) | Mostly solved: `NotifyCommitted()` exists, and since #87 an Npgsql inbox session wakes by itself. |

Conflicts between documents that need one answer:

- **WSL2.** `docs/performance/benchmark-rules.md:13-16` accepts the tuned WSL2 machine as the quiet Linux host. The decision of
  2026-12-24 names the owner's own Linux server. **Decided:** both may decide a question about speed, and one of them is enough
  (C7). Neither stands for the production of a user (W23). That page stays as it is, with its conditions, such as the kept
  `preflight.txt`. The times quoted in this document stay leads, because no run used the pass rule of Q22.
- **Wolverine, one message at a time.** Decision O-3 (`benchmarks/Outbox.Comparisons/README.md:265-271`) says that
  Wolverine's lead there is by design and not a target. The confirmed goal says to beat the native paths.
  **Decided:** the case counts. If the gap stays, the report says that the goal is missed for it (C21,
  [Q24](#q24-the-gain-that-justifies-a-migration)).
- **Number of savers.** The guide recommends about 16, from runs of 2026-12-07. On 2026-12-25, 16 savers met the limit in
  only 2 of 20 runs. Both are leads. All 20 runs had 16 savers, with other consumer settings and slower disk syncs. So they do
  not show that 16 is no better than 4. They do show that 16 is not enough on that disk.
- **Which clock.** Three clocks are in use: scheduled arrival to the consumer's business commit (the latency goal in the
  brief), the producer's commit to the handler (the 100 ms limit), and the harness's own screen, which also includes the
  acknowledgement. A new run must name one pass rule, see [Q22](#q22-the-pass-rule).

## 6. The proposed design on one page

```csharp
// EF Core. Staged now as a tracked row, stored by the caller's own save (decided, Q5.1 and Q9).
db.Orders.Add(order);
Guid eventId = factory.For(db).Stage(new OrderPlaced(order.Id, order.Total));
await db.SaveChangesAsync(ct);

// Npgsql or Dapper, in the caller's transaction. A real insert.
Guid eventId = await factory.For(connection, transaction).InsertAsync(new OrderPlaced(id, total), ct);
await factory.CommitAsync(connection, transaction, ct);       // commits, then wakes the dispatcher (Q8)

// A message without business data (Q7): one line, in a transaction of its own. A second message must do no harm here.
await publisher.PublishInNewTransactionAsync(new RefreshSearchIndex(shopId), ct);

// In an inbox handler: always through the session.
var db = session.GetDbContext<BillingDbContext>();            // EF Core: never null, a clear error for another session
factory.For(db).Stage(new InvoiceIssued(invoice.Id));
await factory.For(session).InsertAsync(new InvoiceIssued(id), ct);      // Npgsql
```

Three names are decided since then: `factory` is `IOutbox`, `publisher` is `IStandaloneOutbox`, and `Stage` stays. `For(db)`,
`Stage` and `For(connection, transaction)` follow the Q5 guide. This document adds `For(session)`, `GetDbContext`, the returned
event id and an `InsertAsync` for one message. `factory.CommitAsync` also differs from the guide, for the reason given in Q8. It
sits on the factory, so that code with Dapper needs one injected service and not two. The handle for the caller's transaction has
no commit of its own.

Rules that hold across all questions:

1. **The name and the signature say how far the message has got.** No call waits for the broker or for a consumer.
2. **An event belongs to exactly one local transaction** (decided), and so to the attempt that published it. It shares the
   fate of that attempt's business rows.
3. **Two ids, never guessed from each other.** The *event id* is the primary key: time-ordered and checked strictly. The
   *message id* is optional, comes from outside, and can be any GUID except the empty one. The wire carries the message id
   if there is one, else the event id.
4. **The database and the poll give correctness. Signals only give speed.**
5. **One new nullable column, `metadata`,** holds the outside id, headers and reserved keys as JSON. It stays NULL for simple
   messages. With `Split` it stands in `outbox_message_records`, never in the state table. Its type is settled in step 3.
   Proposed: `text` (Q15).
6. **Failures are visible.** What cannot be represented is refused before the commit. What was stored and cannot be sent ends
   as a dead letter. These cases stay silent:
   - an event on a context that nobody saves, or in an Npgsql transaction that nobody commits,
   - an event of the new call, when the code clears the change tracker before the save (Q9),
   - an outer transaction that is committed after a failed save, or a `TransactionScope` that completes after a caught database
     error (Q7),
   - an event in a database that nobody sends from (Q6.2),
   - an event that no queue takes, sent through the Wolverine bus or through MassTransit without RabbitMQ (Q16),
   - a one-line call inside a business operation that rolls back (Q7),
   - a second run of a job whose application stores no run row, or has lost or deleted it (Q7).

Rule 3 settles a conflict between two questions. For a safe retry (Q10) the event id must be the primary key, so that a
second insert fails. For outside ids (Q13) the row id must stay time-ordered, because partitions, the claim bound and the
age metrics depend on it. One parameter cannot serve both, so there are two.

## 7. Publishing and transactions

### Q5. What a successful publish call means

**Business view.** The code saves an order and says "publish OrderPlaced". What does the developer know when that line
returns, and before the order is saved?

**Decided by the owner on 2026-12-26 (Q5.1).** The event is staged on the `DbContext` that the application already has. The
application's normal `SaveChangesAsync` stores the order and the event together. The publishing handle has no save, flush,
commit or disposal of its own. If an outer transaction is open, its owner commits it.

```csharp
db.Orders.Add(order);
factory.For(db).Stage(new OrderPlaced(order.Id));   // factory is the service IOutbox
await db.SaveChangesAsync(ct);
```

The owner's guide explains the choice (`Q5-publishing-and-transactions.md`).

**Words instead of letters.** The guide has two lists of lettered options with different meanings, one for Q5 (A to D) and one
for Q5.1 (A to C), so this document uses words:

| In words | Letter in the guide's Q5 table | State |
|---|---|---|
| Stage on the context, stored by the normal save | A (and A in Q5.1) | **decided** for an existing EF Core context |
| Insert at once in the caller's own transaction | B | accepted for Npgsql and Dapper (A1) |
| A separate call that commits by itself | C | **decided** for a message without business data, beside the normal calls. Proposed form in [Q7](#q7-publishing-without-business-data). |
| Wait for the broker or the consumer | D | rejected, a crash between save and send would lose the event |

**The factory (proposed by the owner).** One injected service with three starting points:

| Starting point | Call | True when it returns | Who commits |
|---|---|---|---|
| Existing EF Core context | `factory.For(db).Stage(message)` | The context has accepted the event. Nothing was sent. | the caller's save, or the owner of an outer transaction |
| Existing transaction | `await factory.For(connection, transaction).InsertAsync(message)` | The row is inserted and visible only in this transaction | the caller |
| Nothing yet | `await factory.CreateAsync()`, then `Stage` and `CommitAsync` | after `CommitAsync`: PostgreSQL has confirmed the commit | the new unit. It must also take business rows. Today's EF Core unit gives no access to its context (read). Not needed in the first version: one message has the one-line call (Q7), and several use a new context, or a new connection and transaction. |

Recommended: yes, with different return types, so that a handle for a borrowed context has no `CommitAsync`. The usual
objection to an injected publisher is that it does not say which context it uses. `factory.For(db)` names the context, so the
objection is weaker here. It does not check that the named context is the right one. Two conditions:

- The factory holds no waiting events. They belong to the context.
- `For(db)` uses nothing from the factory that belongs to one database. Serializer, clock, id limits and wake signal come
  from the outbox configuration of the context itself ([Q6](#q6-tying-an-event-to-its-transaction)). `CreateAsync` names
  no database, so it always uses the one for which the host is registered. With several databases, use a context or a
  transaction on the right one.

The existing units of work and `AddPendingMessage(dbContext, …)` stay. The new unit is close to today's
`IOutboxUnitOfWorkProvider`, so it is the least urgent of the three.

**One parameter or two for a transaction?** `For(transaction)` alone is shorter, because the transaction knows its
connection, and then the two cannot disagree. Keep both parameters. Npgsql hands out the same transaction object again for
the next transaction on that physical connection (read). A reference that is kept too long can therefore belong to another
caller, and the event would go into that caller's transaction without an error. The connection is the only thing that
shows it. Today's writer compares the two, and a test covers it. The comparison cannot see a later transaction on the same
connection object (read), so a handle must not outlive its operation.

**What the guide leaves open, and what the tests already show:**

| Open point in the guide | Evidence | Recommendation |
|---|---|---|
| Hold the event as a tracked row, or in a list beside the context (its section 3.4) | **Probe:** the tracked row gave the right result for every retry and every failed delivery that was tested, with one exception that the list shares: an entity loaded before the claim (Q6.1, rule 2). The list failed several more (D2). | Tracked row, for the new call only ([Q9](#q9-events-when-a-handler-fails-or-retries)) |
| When the message content is read | **Probe:** the present call stores a later change of the object. A tracked row stores the version at the call. | At the call ([Q11](#q11-changing-a-message-after-publishing-it)) |
| A stale event after a failed handler (its section 4.2 calls it a risk) | **Probe:** a reproduced defect, wider than a shared context | Repaired for inbox sessions ([D2](#d2-a-failed-ef-attempt-still-publishes-its-event)) |
| A commit on an aborted transaction (its section 5 names it for the caller's own transaction) | **Probe:** the library's own inbox sessions had the same fault | Repaired there ([D1](#d1-a-swallowed-sql-error-loses-the-delivery)). `factory.CommitAsync` must check too (Q8). |
| Waking the dispatcher | **Probe:** a tracked row wakes nobody today | Part of the work, see below |
| Commit and wake for the caller's own transaction | Forgetting the signal costs up to 5 s | [Q8](#q8-signalling-a-commit-from-dapper-or-npgsql) |

**One correction for inbox handlers.** The guide's pattern takes the `DbContext` from dependency injection. With
`AddInboxServices<TContext>()` the inbox creates its own context, so the injected one is a different object. An event staged
there is lost if nobody saves that context, and otherwise commits apart from the inbox marker (**probe**). Business rows saved
through the injected context have the same problem. In an EF Core inbox handler, use the context of the session for both
([Q6.1](#q61-how-the-code-names-the-transaction)).

**Strongest objection.** With a tracked row, code that clears the tracker between staging and saving, for example in a bulk
loop, drops the event. The old list keeps it. The tracked row still wins, because the same call drops the business rows, and
the old behaviour announces work that was thrown away.

**A second cost.** A tracked row uses the change tracker, which is not safe for several threads. `AddPendingMessage` accepts
calls from several threads on one context today, and a test covers it. A plain tracked row lost 19 of 3,625 events that way (run,
8 threads). With the lock in rule 6 below none of 4,000 was lost (run). The lock does not help when another thread uses the
context for something else, so the migration note must name it.

**Details to settle in the design:**

- Tracked rows wake nobody today (**probe**: no wake signal, against one for the old call), and `outbox.messages_enqueued`
  does not count them (read). Without a change an event waits for the 5 s poll. `Stage` therefore keeps a short list of its rows
  beside the context. The list decides only about the signal and the count, never about what is stored. The rule for it:
  1. Keep the rows, not their `EntityEntry`. Each listed row has one flag, "signal open". `Stage` opens it.
  2. **Look at the listed rows at three moments:** at the start of every save, after a save, and when a save fails or is canceled.
     Find each row by its id with `Local.FindEntry`, with `AutoDetectChanges` off for that moment. A row counts as found only when
     the entry holds this same row object. Otherwise an event that was detached and staged again with the same id is counted twice,
     and after `SaveChanges(false)` its signal can be missing until the next poll (run). Then:
     - Not found: forget the row.
     - `Added` at the start of a save: open the flag. This save inserts the row, perhaps again after a transaction that was lost.
     - `Unchanged` with an open flag: the row was written. Close the flag. A signal is due.
     - Anything else: change nothing. A written row stays listed until the context no longer knows it.
    3. The rows can still be `Added` after a save, as after `SaveChanges(false)`. A signal is then due only when the save succeeded,
       no earlier interceptor answered it, and it returned at least the number of these rows. The number alone is no proof, because
       an interceptor can answer a save without writing. Close their flags, so that a later `AcceptAllChanges()` gives no second
       signal.
  4. **A due signal belongs to the transaction, not to the rows.** Without a transaction it is given at once. In a transaction it
     is remembered once for the `DbTransaction` object, for all contexts and interceptors together, because a second context can
     join the transaction. The commit gives the signal, whichever context commits, as long as that context has the interceptor of
     the outbox. A rollback drops it, and so does the start of a new transaction on the same object, which Npgsql uses again. So
     neither `Clear()` nor a forgotten row cancels it.

     EF Core does not report the commit of an ambient or enlisted transaction. There the event `TransactionCompleted` gives the
     signal, unless the status is `Aborted`, because the event comes after a rollback too (run). Three details:
     - Subscribe once for each transaction, by removing the handler before adding it. The handler belongs to one object that all
       interceptors share: with a handler in each interceptor, two interceptors gave two signals (run). A `ConditionalWeakTable`
       with the `Transaction` as its key does not work, because it compares objects, and clones of one transaction are different
       objects (run). The handler does not hold the context. Remove and add run under one lock: two contexts that saved at the
       same moment gave two signals in 10 of 200 transactions without it, and one in all 200 with it (run).
     - Ask EF Core for the transaction (`EnlistedTransaction`, else `CurrentAmbientTransaction`), not `Transaction.Current`. With
       `Enlist=false` in the connection string the save commits at once, although a scope is open (run). Ask when the save
       begins, on the caller's thread: a blocking wait on `SaveChangesAsync` in a scope without async flow ends the save on
       another thread, where no ambient transaction is current, and the signal came before the commit (run).
     - Call the notifier without an ambient transaction. After an inner scope with `RequiresNew` the outer one is current in the
       handler, and a connection that is opened there joins it (run).

     **The signal is never given before the commit:** a notifier that then opens a connection can join the transaction and abort
     it (run).
  5. `Stage` does not clean the list. The next save does. Only a loop of `Stage` and `Clear()` that never saves makes it grow.
  6. `Stage` looks for an equal event id, adds its row and changes the list while it holds one lock. The first look at the context,
     which finds out whether it has the outbox, is made under the same lock, in `For(db)` too, because EF Core sets up a new
     context without a lock (run: 299 of 300 new contexts failed with eight threads, and none with the lock). So parallel calls of
     `Stage` on one context are safe with each other. An event id that the context already holds is refused before the row is
     added. Otherwise EF Core throws while it adds the row, and every later save on that context fails (run).
- **What was run:** a small copy of `Stage` with these rules, except for two details of rule 4. The copy subscribed once through a
  table of transaction ids, and it did not suppress the ambient transaction for the notifier. Removing and adding the handler was
  run with the present interceptor. The copy ran in 251 cases, each on both layouts and with synchronous and asynchronous calls
  (1,004 runs, EF Core 10.0.8, Npgsql 10.0.3, PostgreSQL 17). 154 cases are those of an earlier run. 97 are new: events that are
  detached and staged again, `TransactionScope`, enlisted and shared transactions. Each run compared the number of signals and the
  stored rows, each with its own expected value. 239 cases gave exactly the expected signals. The other 12 follow below. No event
  was lost in any case. An earlier form of the rules kept a transaction for each row and let written rows leave the list. It gave
  237, and it missed the signal when a rolled-back event was added again after another save.
- **What the rule does not see.** When an interceptor registered *after* the one of the outbox answers a save with a number that is
  large enough, the dispatcher is woken once for nothing. That counts as expected above. The other 12 cases:
  - Eight have a needless wake too: a failed save is given up with `AcceptAllChanges()` instead of `Clear()` (2), an interceptor
    registered *before* the one of the outbox stages an event in `SavedChanges` and does not save it, the only event of a
    transaction is undone by a rollback to a savepoint or removed again, a transaction is rolled back outside EF Core, and an SQL
    error is swallowed inside a scope or an enlisted transaction that then completes (2). In the last two cases nothing is stored.
  - Three get their signal late, with the next save of the context: after `SaveChanges(false)`, when an interceptor registered
    before the one of the outbox throws from `SavedChanges`.
  - One gets none and waits for the poll: the transaction belongs to a context without the interceptor of the outbox. Such code
    calls `NotifyCommitted()`.
- `outbox.messages_enqueued` counts a row when its signal becomes due, as today at the save and not at the commit. A save that is
  repeated after a rollback counts its rows again.
- Why not simpler. An earlier version of this document read a kept `EntityEntry` after the save. After `Clear()` such an entry
  still says `Added` (**probe**), and asking `dbContext.Entry(row)` then makes EF Core hold the row until the next `Clear()`
  (run). That rule also gave two signals after `SaveChanges(false)` with `AcceptAllChanges()`, and none when a rolled-back save
  was repeated, which is defect D5 again (run). `Local.Contains(row)`, which two reviews propose, holds nothing, but it cannot
  tell a pending row from a saved one, and gave a wrong number of signals in 5 of the 17 cases of an earlier test (run).
  `Local.Contains` and `Local.FindEntry` both search the whole context for changes first, about 2.5 MB with 10,000 other
  entities, unless `AutoDetectChanges` is off (run). `Clear()` raises no `StateChanged` event (**probe**), and
  `ChangeTracker.Entries<T>()` scans the whole tracker again (read).
- Saved event rows stay tracked, as they do with the present call. Each one costs 784 bytes for every later save on the same
  context (**bytes**, 1,000 rows of 200 B) and about 0.3 µs (lead). The list of `Stage` adds two lookups of 32 bytes for each of
  them (run). The size of the content does not matter: EF Core compares the bytes only when a row holds another array than at its
  save, and a saved row holds the same one (read, and measured up to 1 MB without a database). But the content stays in memory. The
  guide should say: use a new context, or clear the tracker, between units of work. After `Clear()` the list of rule 1 still holds
  the rows until the next save on that context. The library does not detach them. That is safe only when all of these hold: the
  changes were accepted, there is no current, enlisted or ambient transaction, and the connection is closed after the save. Without
  the last two checks an event can be lost after a rollback in a transaction that EF Core does not know. In three such cases the
  business row was then stored without its event (run). It would cost 208 bytes per event and save something only when the same
  context saves again.
- Tests of application code. The injected services, which are the factory and the one-line publisher, have interfaces. The
  handles stay small concrete types, so that a new method breaks nobody. A test of EF Core code needs no database: right after
  the call the event is a tracked row, with its type and content (run). A mock would hide the real mistakes, such as a context
  without the outbox. Code with Npgsql needs a database for its own SQL anyway. Layered code replaces its own interface (Q6.1).
- Let `Stage` and `InsertAsync` return the event id. The id says "this event has this id *if* the transaction commits". It is
  not a receipt.
- Do not add the single-message insert as an overload of the present `NpgsqlOutboxWriter.InsertAsync`. A generic overload
  would capture existing calls that pass an array. On the new handle, give the form for several messages its own name, for
  example `InsertManyAsync`, so that five events do not cost five round trips. `Stage` needs no such form in the first version,
  because it makes no round trip.
- In the new calls the runtime type of the message counts, and it must be registered. A loop over `IDomainEvent` can then call
  `Stage`, as it can call `AddPendingMessage(db, message.GetType(), message)` today. An earlier version of this document kept the
  rule that the declared type must be the real one. That rule stays for `AddPendingMessage` and the units of work. MassTransit's
  `Publish<IContract>(object)` chooses another type than the runtime type, so the migration guide must mention it.
- With database-generated keys, an event built before the save holds no real key. Use keys made in the application, or save,
  stage, save, commit in one transaction.
- Memory is no reason for the list: today's call also saves one tracked row per event, and that path misses the 10 KB goal
  (Q23).

**Accepted** ([A1](#accepted-on-2026-12-26-after-two-outside-reviews)): the factory, and the insert in the caller's
transaction. **Accepted by the owner** (C6: B1, B2): a return type of its own for each case, and no commit on the handle for the
caller's own transaction. The names were decided on 2026-12-27.

**Owner:** nothing more.

### Q6. Tying an event to its transaction

**Business view.** An order is saved, and `OrderPlaced` announces it. The stock belongs to another application with a database
of its own. That application receives the event and reserves the stock in its own transaction.

**Decided** ([section 3](#3-decisions-that-stay-fixed)). Every outgoing event belongs to exactly one local transaction.
When it accompanies a business change, both are stored atomically. One function usually changes one database. A change in
another database usually goes through an event on the message bus, and another application handles it.

**What follows, and what stays open:**

| Point | State |
|---|---|
| An event without a transaction is a fault | decided |
| An event in the transaction of other work is a fault too | decided: event and business change are stored atomically |
| No coordination between databases, no search for "the last active transaction", no transaction of its own when the expected one is missing | recommended, because each of them would break or hide the rule. The one-line call of Q7 is different: the caller asks for a new transaction by name. |
| Inbox marker, business change and new events in one transaction of a handler | recommended as a main case, not a special one. It works today through the session ([Q6.3](#q63-the-flow-between-two-applications)). |
| An adapter for a framework that cannot tell which transaction owns an event refuses it | recommended, to be decided with [Q19](#q19-transparent-integration-later) |
| Two databases in one function | not a case to design for. It stays correct when each event names its context (**probe**). |
| The code names the context or the transaction (Q6.1) | accepted with the factory (A1), because it fits the rule |
| The two calls without a context become obsolete | done in step 1 (C2), with a compiler warning |
| One application with several databases, for example one per customer (Q6.2) | decided (C22): no application needs it, so no work until one is named. The rule itself does not answer the case, because each function still changes one database there. |

#### Q6.1 How the code names the transaction

**Today.** `AddPendingMessage(dbContext, message)` binds the event to exactly that context object.
`AddPendingMessage(message)` without a context gives the event to whichever outbox context saves next in the same call flow.

**What the tests show with one database (probe,** both layouts, same results; the [appendix](#appendix-the-probe) has all
cases**):**

| Situation | The event names its context | The library chooses |
|---|---|---|
| Another outbox context, for example for an audit log, saves first. Then the save of the order fails. | nothing stored | `OrderPlaced` for an order that **does not exist** |
| The same, but the caller rolls the order back | nothing stored | `OrderPlaced` for an order that **does not exist** |
| An `async` service publishes, and its caller saves | order and event stored | order stored, event **lost without an error** |

So one database does not make the automatic choice safe. The third case is the usual shape of layered code.

| Option | For | Against |
|---|---|---|
| Always name it: `factory.For(db).Stage(message)` or `factory.For(connection, transaction)`. For EF Core, an extension method `db.Stage(message)` gives the same without an injected service. | The event shares the fate of the tracked rows of that context in the tested saves and rollbacks. The reader sees the transaction. | The publishing code needs the context at hand. A wrong name is not noticed. |
| The same, plus an injected publisher bound to the scope's context | Familiar to MassTransit teams. With one context per scope it stages on the same object, so it is right. | A few lines saved, and one more service to maintain. It is wrong for a context from `IDbContextFactory`, and in the inbox handler described next. |
| The library chooses: the next context that is saved | Shortest call | Breaks the rule, see the table above |

**The trap in inbox handlers (probe).** `AddInboxServices<TContext>()` creates a context of its own, so the injected
context is a different object. An event staged on the injected one was lost without an error. When the handler saved the
injected context too, two events were stored, one of them for a failed delivery. `factory.For(injectedDb)` falls into the
same trap, and business rows saved through the injected context also commit apart from the inbox marker: a failed first
delivery left its row, and the second delivery added another. When the inbox shared the context of the scope, one row, one
event and one marker were stored.

**Recommended answer.** The first option. Rules:

1. The rows and the event go into the same save, or into one explicit transaction. Stage the event before a repository
   saves by itself. `ExecuteUpdate`, `ExecuteDelete` and raw SQL commit alone outside a transaction (**probe**: the row
   was changed, the following save failed, and no event was stored). In an inbox handler the session already has the
   transaction. Elsewhere, open one around them, and with `EnableRetryOnFailure` do it inside the execution strategy
   (`docs/guide.md:468-470`). No publish call can repair rows that are already committed.
2. In an inbox handler, name the context of the session. Offer a registration in which the inbox shares the scope's
   context, for every `IOutboxDbContext`. Its name must say so, for example `AddInboxServicesOnSharedContext<TContext>()`. It
   must not be one more overload of `AddInboxServices`, where only a type argument shows the difference today. Today only
   `AddInboxServices()` does that, and only for contexts derived from `OutboxDbContext`.
   [D2](#d2-a-failed-ef-attempt-still-publishes-its-event) had to be repaired first, because a shared context shows it. The
   registration also needs a rule: one scope per delivery, and nothing loaded or staged on the context before the claim. A
   failed attempt clears the whole tracker. With `EnableRetryOnFailure`, a change to an entity that was loaded before the claim
   was then **not saved, but its event was**, also with a tracked row (**probe**).
3. `For(db)` takes the serializer, clock, id limits and wake signal from the outbox configuration on that context, and
   refuses a context without one. The handle refuses work after a pooled context went back to its pool. It checks this on
   every call, and the list for the wake signal starts empty in the next lease.
4. Mark the two calls without a context obsolete, first as a warning (D3).
5. When two contexts share a transaction, a commit must also wake the dispatcher for events of the context that joined. Commit
   through EF Core, with the context that began the transaction. When that context has the interceptor of the outbox, rule 4 of
   [Q5](#q5-what-a-successful-publish-call-means) then gives that signal. Otherwise call `NotifyCommitted()`. Today such an event
   waits for the poll (run). Every other context calls `Database.UseTransaction(null)` after the commit. Otherwise its next save
   fails (run). Do not use `factory.CommitAsync` there: then the next save fails on every context of the transaction (Q8).
6. Tests in step 2 pin the borders: a context without the interceptor is refused, a handle is refused after its lease, a
   handle that is kept until a second transaction on the same connection is documented as not noticed, no wake after a
   rollback, and the poll finds the row when the process dies between commit and signal.

**Layered applications.** The application layer owns a small interface, for example `IIntegrationEvents.Add(message)`, and
references neither EF Core nor this library. The infrastructure implements it with `factory.For(db)` on the same context
that the repositories use. Or entities collect domain events, and an interceptor stages them on the context that is being
saved (`docs/guide.md:286`). The guide should show both with a tested sample.

**Strongest objection.** If every layered team writes the same small adapter, the library could ship it once. That is a
question of size, not of safety, once the inbox can share the scope's context. An injected publisher can be added later
without breaking anything. Removing one later would break code.

**Done (C2):** the two calls without a context are obsolete since step 1. They keep working, with a compiler warning. A
project that treats warnings as errors stops compiling until it changes the call. The replacement exists today:
`AddPendingMessage(dbContext, message)`. It becomes obsolete too, once `Stage` is proven, so these users change twice.

#### Q6.2 Who sends from each database

**Today.** One host sends from one database: the first one registered (`docs/guide.md:244-251`). That fits one application
with one database.

**The open case** is one database per customer. A second dispatcher in the same process works (**probe**). It costs about
2.8 transactions per second and 3 connections per database when idle (**probe**, default options), so about 280 per second
and 300 connections for 100 databases (calculated). PostgreSQL allows 100 connections by default. A dispatcher that works
through a list of databases does not exist here. Wolverine starts from a list of customers and runs one background worker
per database. MassTransit 8.5 and CAP 10 do not support the case (read).

**Recommended answer.** One application, one database, one dispatcher. If an application needs several, use one dispatcher per
database for up to about ten. Do this work only when such an application is named:

- **A wake signal per database.** Today `UseOutbox` gives every context of a host the same signal (read), so an event in a
  second database waits for the poll, up to 5 s.
- **An error instead of silence.** An event in a database that nobody sends from is stored and waits, with no warning
  (**probe**). The check at the start sees only contexts that are registered with a factory, and the Npgsql unit of work.
  The one-line call must register there too. Compare the database of each saving context with the one that the host sends
  from, by asking both servers for their identity, and outside the save. A host that only writes cannot run this check.
- **One context object per customer at a time.** A connection that is changed between staging and save moves the row and
  the event to the new database (**probe**).
- **Separate numbers.** Hosts in one process share their metrics, and gauges show whichever host wrote last (read).
- **Row-level security.** If customers share one database, the dispatcher's role must bypass it for the outbox tables.
  Otherwise the outbox looks empty (inferred).

**Strongest objection.** Products with one database per customer usually have hundreds. For them this answer means "not yet".

**Decided (C22):** no application has more than one database of its own. No work until one is named.

#### Q6.3 The flow between two applications

The owner's normal case, with order and stock as an example. In one database, one save is simpler.

1. The order application stores the order as "waiting", together with `OrderPlaced`, in one commit.
2. The dispatcher sends the event, perhaps more than once.
3. The stock application stores the inbox marker, the stock change and `StockReserved` in one commit of its own database.
   Then it acknowledges the message.
4. Too little stock is a normal result, not an error. The handler stores the marker and `StockRejected`, and returns.
5. The order application handles the answer with an inbox of its own, and changes the order only if it is still "waiting".
   If it has already given the order up, it answers a late `StockReserved` with an event that releases the stock.
   Otherwise the stock stays reserved.

What the application must accept:

- No rollback reaches from one database into the other. Others can see the order before the stock is known. Undoing it is a
  new change with its own event.
- Delivery is at least once. Each side needs an inbox, or an effect that is safe to repeat. An unchanged consumer without
  either can reserve twice.
- If no answer comes, the order waits forever. The application needs its own check, because the library has no timeouts.
- The answer takes a second trip through an outbox, so the 100 ms limit applies once per direction.

**How to write the refusal (probe).** The stock application wants to answer "rejected":

| The handler | Today | With a tracked row |
|---|---|---|
| puts the condition in the statement (`UPDATE … WHERE quantity >= n`) and looks at the number of changed rows | one `StockRejected` | the same |
| stages "reserved", catches the failed save, clears the tracker, stages "rejected" | **both events**, for one message | one `StockRejected` |
| catches a failed SQL statement and stages "rejected" | every delivery fails with `25P02`, and the order application gets **no answer** | the same |

The first form is right when one row decides, and the guide must show it.

**An order with several lines.** The lines that were already changed commit together with the refusal (**probe**: line 1
stayed reserved for a rejected order, with no error). Set a savepoint before the first line, and roll back to it before
"rejected" is staged. The probe shows that this works. Or lock and check all rows first, always in the same order.

The second row of the table is one of the cases of D2 that the repair does not cover. The new publish call does. Until
then the rule is: do not catch a failed save and carry on. The repair added tests for an EF Core inbox handler that
publishes an event. The guide now has an example ("Change data and publish an event in an EF Core handler"), and the Shipping
sample does it with a real broker.

### Q7. Publishing without business data

**Business view.** A job runs every night at 2:00 and publishes `GenerateDailyReport`. It changes no business row. Two
things can go wrong. The message is lost, or the report is made twice, because the job runs on three replicas or runs
again after a crash.

A second case looks the same to the library: the developer had business data and forgot the transaction. The library
cannot tell the two apart.

**Today.** On EF Core, the normal save stores an event that is staged on a context without other changes. On Npgsql,
`IOutboxUnitOfWorkProvider` stores a lone event in two round trips, or in one with `CommitWithInsert` (read). A host that
registers only EF Core has no such provider (read), and does not need one.

**Decided by the owner on 2026-12-26: both calls, and no helper at first.** The first version has the normal calls and a
one-line call that commits its own transaction (C5). It has no helper that recognises a second run (C4). A job that can run
twice stores a *run row* in its own table, and the guide and a tested sample show how. The form of the one-line call is a
proposal. "First version" means here the first form of the new calls, which is step 2 of the
[order of work](#11-proposed-order-of-work). It is released together with the other steps (W22).

The first plan was a helper that makes a fixed event id. This document then recommended a separate key in a small table. [The
comparison](#where-the-protection-against-a-second-run-lives) below keeps the reasons, and the key is worked out for a later
version.

| Option | Letter in the question as first asked | For | Against | State |
|---|---|---|---|---|
| Commit by itself when no transaction is found | none | Nothing is refused | Against the decided rule. A forgotten transaction becomes a separate commit, with no sign. CAP 10 and Wolverine 6 work this way (read). | rejected |
| Normal calls only: a context and its save, or a transaction and its commit | A | No new API. The reader sees the commit. | More lines. On Npgsql a forgotten commit loses the message without an error. | |
| One-line call only | B | Shortest. The commit cannot be forgotten. | Several messages of one job cannot share a transaction | |
| **Both,** with different names | C | Each case has a fitting call | One more public service. It can be used by mistake inside a business operation, and then its message stays when the operation rolls back. | **decided** |
| Direct to the broker: publish, wait for the confirmation, and let the job retry | none | No database row and no dispatcher | If the broker is down at 2:00, only the job's own retry saves the message. No replay and no dead letter. | for the guide only |

**Which call when.** A *run row* is a row for each planned run, with a unique key, in the application's own table. It is stored
in the same transaction as the message:

| Situation | Call |
|---|---|
| Business rows change too | The normal calls, in the transaction of those rows. Never the one-line call. |
| One message, nothing else, outside an inbox handler, and the code cannot run twice, or a second message does no harm | The one-line call |
| Inside an inbox handler, also when no business row changes | Through the session (section 6), so that the message and the inbox marker commit together. Never the one-line call. |
| A job that can run twice, also with only one message | The normal calls, in one transaction, with a run row |
| Several messages that belong together | The normal calls, in one transaction |

#### Where the protection against a second run lives

Kubernetes says that a CronJob may start two jobs, or none, for one planned time (web). If each run makes a new event id, two
different messages go out, and no inbox recognises the second one. Something must recognise the second run:

| Option | For | Against |
|---|---|---|
| **The event id,** made of a name and the planned time. This is what the helper was planned to do. | No new table. The consumer sees the same id, so its inbox is a second protection, also after a restore of the producer's database. | The protection ends when the row is deleted: after 7 days by default, and at once with `DeleteMessage`, or with `DeleteInline` for small messages. A late job puts an old time into the table, see below. The comment of `IOutboxEvent.OutboxMessageId` forbids it today, for that reason. |
| **A key in a small table of its own** (recommended here, not chosen) | Works with every completion mode, for a late job, and with partitions. A person can read the key. An error can name the first message and say what differs. | One more table, and one step for each service that uses the call. A second run after the key is gone gets a new event id, so a consumer's inbox does not recognise it. |
| A key in the existing inbox table, in two rows | No new table. It passed the same tests, except one: when only one of the two rows was deleted, the same message was reported as different (**probe**). | The rows are numbers that nobody can read, in a table that means something else. An error cannot say what differs. Clearing the inbox removes the protection of the jobs without a sign. |
| A key column on the outbox table | One row | The key goes with the row. On a table with partitions it stops nothing, because a unique index there must contain the event id (web). |
| **Only a run row in the application's own table** (decided) | Nothing in the library. Kept as long as the application wants. | Every application writes a table, a migration and the check. It does not fit a one-line call. |

**What an old planned time in the event id costs.** The dispatcher normally skips old index entries, because it starts its
search at a lower id bound (#86). This document calls that its shortcut. A message that is stored more than about 10 s after
the time in its id makes the dispatcher search without the shortcut for 10 minutes. That slows the search for **all**
messages (read). In the worst case each search takes about 1 ms longer for every million finished messages in the table
(**lead**, one machine, `SingleTable` only, automatic cleanup switched off). After PostgreSQL has cleaned the index, only the
messages finished since then count (read):

| Finished messages in the table | Empty search with the shortcut | Without it |
|---|---|---|
| 200,000 | 0.38 ms | 0.62 ms |
| 1,000,000 | 0.33 ms | 1.49 ms |
| 3,000,000 | 0.39 ms | 4.50 ms |

This alone would not decide the question for one nightly job. A job that is late every few minutes would keep the shortcut off
most of the time. The message age in the metrics would also be wrong, and with partitions a job that is more than one day
late would be refused.

**Decided (C4).** Only the run row. It needs nothing in the library, and it protects for as long as the application wants. It
also does not depend on how long sent messages are kept, which matters now that the owner keeps them for one day only (C15). The
price: every application writes a table, a migration and the check itself, and the one-line call does not protect a job that can
run twice.

**What was recommended.** The key in a table of its own, because it is the only option inside the library that keeps its
protection when sent messages are deleted and still says clearly what went wrong.

**Strongest objection to that key table.** It is permanent, and it needs one more upgrade step for perhaps one message per
night. If the step is forgotten, the first run fails. That failure is loud and stores nothing (**probe**: `42P01`, no message).
The event id is still the smaller choice if no application deletes sent rows, sent rows stay longer than any job is repeated,
and the consumers have an inbox.

#### The one-line call (proposed)

```csharp
await publisher.PublishInNewTransactionAsync(new RefreshSearchIndex(shopId), ct);           // a new event id

var eventId = Guid.CreateVersion7();                                                        // once, before the first attempt
await publisher.PublishInNewTransactionAsync(new RefreshSearchIndex(shopId), eventId, ct);  // can be repeated after a lost answer
```

| Case | Result |
|---|---|
| Without an event id | The message is stored and committed. After a lost answer the caller cannot know whether it was stored, and a new call can send a second message. |
| With an event id, first call | `Stored` |
| The same id and the same message, while the first row exists | `AlreadyStored`, after a comparison of type, format and content (A3, A4). From step 3 on, another `MessageId`, destination, tenant or header that the caller set counts as a different message too. Trace and correlation ids do not (C6). |
| The same id, another message, while the first row exists | An exception that says what differs. This call stores nothing. |
| The same id, after the first row was deleted | `Stored`. The message goes out again **with the same event id**, so a consumer with an inbox drops it. From step 3 on a repeat must also bring the same `MessageId`, because that is then the key of the inbox (Q13). Nobody notices another one. |
| Two calls with the same id at the same time | The second waits. If the first commits, the second returns `AlreadyStored`, or throws the exception when the messages differ. If the first rolls back, the second returns `Stored`. |
| Error before the insert is sent, or an error of severity `ERROR` that PostgreSQL reports for it, except a cancellation (Q10) | That error. This call stores nothing. |
| Lost connection, timeout, cancellation or an error of severity `FATAL` after the insert was sent | `OutboxCommitUnknownException` (Q10). With an event id, call again with the same one. That settles it while the first row exists. Later the consumer's inbox must drop the copy. Without an event id a second call can send a second message. |
| Canceled before the insert was sent | `OperationCanceledException`. This call stores nothing. |
| Inside a `TransactionScope` that the call can see | Refused. The insert would join the scope, so "stored" would not be true yet. |

- **The id is made just before the first attempt.** It is meant for a retry within seconds or minutes. It must not come from a
  planned time, for the reason given above.
- **No third result.** The statement is `INSERT ... ON CONFLICT (id) DO NOTHING`, and then a plain `SELECT` of the first row
  when nothing was inserted. If the row is gone at that moment, the library inserts again, until it has one of the two results.
  It never reports `AlreadyStored` without a comparison. In 16,000 calls beside constant deletes the row was gone about 1,100
  times, and one call needed up to three inserts, so one repeat is not enough (run by hand, PostgreSQL 17 and 18).
- **Not the `DO UPDATE` of the key table below.** On the outbox table it needs a row lock. With `SingleTable` it would wait
  behind the dispatcher, for up to 30 s while the first message is being sent. `DO NOTHING` does not wait for that lock. It
  waits only while another transaction has just inserted, completed or deleted the same row, which is short (run, both layouts
  and a table with partitions).
- **How long the id protects:** as long as published events are kept, one day in the owner's installation. With `DeleteMessage`,
  or with `DeleteInline` for small messages, the row can be gone at once. The consumer's inbox is then the only protection.
- **A service of its own,** not a method of the factory, so that business code does not have the call at hand. The library
  cannot notice an open EF Core or Npgsql transaction. The name, the service and the documentation only make the mistake less
  likely.
- **Its registration names the database:** a data source for Npgsql, or a context type for EF Core. It never uses the
  dispatcher's data source, because that one may run with `synchronous_commit=off`, and then a crash of PostgreSQL could lose
  a message that was reported as stored. The registration also works alone, in a job process without a dispatcher. A second
  registration is refused, because otherwise one of two databases would be ignored without a sign.
- **`Stored` or `AlreadyStored`, not true or false.** "False" reads like a failure, and a caller that then tries again with a
  new id sends the message twice.
- **`Stored` only after the whole answer was read.** PostgreSQL reports the row count before it commits (read).
- **No retry inside,** with one exception. A short loop of the caller repeats the call with the same id. The guide shows the
  loop. When the token is canceled, the loop must stop and throw the `OutboxCommitUnknownException` of the earlier attempt
  again. An `OperationCanceledException` reads as "nothing stored", although the earlier attempt may have stored the message.
  The one exception: where the database's default isolation is stricter than `READ COMMITTED`, a call that waited fails with
  `40001`. The library repeats it once (**probe**, run with the key).
- **It wakes the dispatcher after both results,** because a first attempt with a lost answer never did.
- **The name** `PublishInNewTransactionAsync` says that it is not the caller's transaction. `PublishAndCommitAsync` can be
  read as "commits my order", and `PublishStandaloneAsync` hides that something is committed.
- **Not in the first version:** several messages in one call, and a compiler warning for a call inside a handler.

#### The run row (first version)

**The sample of a scheduled job,** to be tested in step 2. The normal calls with a run row:

```csharp
db.JobRuns.Add(new JobRun { Job = "daily-report", Day = day });   // unique key: job and day
factory.For(db).Stage(new GenerateDailyReport(day));
await db.SaveChangesAsync(ct);   // both or neither. A unique violation on the run row means: already done.
```

What to watch in the sample with the run row:

- The key of the run row comes from the planned time. The event id stays a normal new id.
- The run row must never commit alone. Otherwise a crash loses the message for good, because the next run finds the row
  and stops.
- One save holds one run and nothing else that is pending. A violation rolls back the whole save, so a second run in it would be
  lost and look done (run).
- On a unique violation, check that the constraint is the one of the run row. Any other violation is a real error.
- Then call `db.ChangeTracker.Clear()`. Otherwise the run row and its event stay pending, every later save on that context fails
  with the same violation, and later runs look "already done" although nothing was stored (run: 2 of 3 reports were missing).

The normal calls can also claim the run with `db.TryClaimInboxAsync` or `NpgsqlInbox.TryClaimAsync` in the same transaction,
without a table of their own (**probe**, EF Core). These compare nothing: a second message under the same key is skipped
without an error. The run row is the better sample.

A job that is a process of its own has no dispatcher. A dispatcher must run somewhere all the time. Without `LISTEN/NOTIFY` it
finds the message at its next poll.

**Where a job gets its planned time:** Quartz.NET has `ScheduledFireTimeUtc`. Kubernetes writes it as an annotation on the
Job, but the pod does not see it by itself (read). Hangfire gives the time of its own check, and `PeriodicTimer` gives none
(read). The sample therefore calculates it from the schedule of the job. An extra run that a person starts on purpose needs a
run row with another key.

#### Three rules for the normal calls (first version)

**A save that could commit in pieces.** For EF Core, refuse a save that holds events when `AutoTransactionBehavior.Never`
is set and there is no explicit, enlisted or ambient transaction. Ask EF Core for the last two, as in rule 4 of Q5: with
`Enlist=false` an open scope does not count. A normal `SaveChangesAsync` satisfies the rule, because EF Core opens a transaction
when a save needs one. The check sees the events that are staged before the interceptor of the outbox runs. So an interceptor that
stages events is registered before `UseOutbox`, as the guide already asks. Document that `ExecuteUpdate`, `ExecuteDelete` and raw
SQL commit by themselves outside a transaction, so together with an event they need an explicit one. Inside an inbox session they
belong to the session's transaction.

**A failed save in an outer transaction.** Never commit that transaction. EF Core undoes a failed save only with a savepoint.
There is none in a `TransactionScope`, with an enlisted transaction, or with `AutoSavepointsEnabled = false`. A part of the save
then stays in the transaction, and a commit stores it (run, both layouts, all 32 cases without a savepoint on each):

- After a `DbUpdateConcurrencyException` the event is stored without its change. Default settings and one batch are enough.
- After an error between two batches the first batch is stored. An order with a database-generated key and one line already
  gives two batches.
- After a cancellation between two batches this also happens with a savepoint, because EF Core uses the canceled token for the
  rollback to it.

Let the error leave the transaction, so that it is rolled back. Then clear the tracker and do everything again. A database error
inside a `TransactionScope` that is caught before the scope completes is worse: nothing is stored, and there is no error (run).

**A forgotten save.** Add no log on dispose. A request that fails and correctly stores nothing looks the same, so every
failed request would log an error. With tracked rows, `db.ChangeTracker.HasChanges()` is true, and a test or a development
middleware can check that. This works for `Stage` only: `AddPendingMessage` keeps its events beside the tracker, so the check stays
false (run).

#### The one-line call with a key (worked out, not in the first version)

This part is kept because it is tested by hand and answers the points of both reviews. It is the starting point if real users
ask for the helper.

```csharp
var key = OutboxKey.For("billing/daily-report", plannedTime);      // billing/daily-report@2026-12-26T02:00:00.000Z
await publisher.PublishInNewTransactionAsync(new GenerateDailyReport(day), key, ct);   // Stored or AlreadyStored
```

| Case | Result |
|---|---|
| First call | `Stored`. PostgreSQL has committed the message and the key. It is not sent yet. |
| Same key, same message | `AlreadyStored`, with the event id and time of the first message. Nothing new is stored. The first message may be waiting, sent, deleted, or a dead letter. |
| Same key, another type or content | An exception that names the key, the first event id, its time, and what differs. This call stores nothing. |
| Two calls at the same time | The second waits. It returns `AlreadyStored` if the first commits, and `Stored` if the first rolls back. Of 40 calls at once with two different messages, one stored its message, 19 got `AlreadyStored` and 20 the exception (**probe**). |
| The cleanup deletes the key at the same moment | Either `Stored`, as if the call had come a little later, or a full comparison with the first message. There is no third result: `AlreadyStored` is never returned without a comparison (**probe**). |
| The key was deleted before this call | `Stored`. The message goes out again, with a new event id. |
| Error before the insert is sent, or an error of severity `ERROR` that PostgreSQL reports for it, except a cancellation (Q10) | That error. This call stores nothing, and the key stays free (**probe**). |
| Lost connection, timeout, cancellation or an error of severity `FATAL` after the insert was sent | `OutboxCommitUnknownException` (Q10). Call again with the same key. That settles it while the key is kept. |
| Canceled before the insert was sent | `OperationCanceledException`. This call stores nothing. |
| Inside a `TransactionScope` that the call can see | Refused. The insert would join the scope, so "stored" would not be true yet (**probe**). |

How it works, tested by hand with both layouts (**probe**). `Split` inserts the record and then the state row in the same
statement:

```sql
WITH claim AS (
    INSERT INTO outbox.publish_keys (key, event_id, type_id, content_hash) VALUES ($8, $1, $2, $9)
    ON CONFLICT (key) DO UPDATE SET key = excluded.key      -- changes nothing, but locks and returns the first row
    RETURNING event_id, type_id, content_hash, created_on_utc),
message AS (
    INSERT INTO outbox.outbox_messages (id, type_id, content_format, content_encoding, correlation_id, traceparent, content)
    SELECT $1, $2, $3, $4, $5, $6, $7 FROM claim WHERE claim.event_id = $1)
SELECT event_id, type_id, content_hash, created_on_utc FROM claim;   -- our own event id means Stored
```

The statement runs without `BEGIN`, so message and key are committed together, in one round trip on a connection that has it
prepared. An earlier form used `DO NOTHING` and read the first row with a second statement. Both outside reviews pointed at the
gap between insert and read in the older plan with the fixed event id. The key had the same gap: the cleanup can delete it
there, and then a different message would have been reported as `AlreadyStored`. With `DO UPDATE` PostgreSQL returns the first
row, or inserts when it is gone. In 16,000 calls from 8 connections per layout, with about 50,000 deletes on the same 20 keys
beside them, every call either stored its message or got the first row to compare, and no key was without its message
(**probe**, both layouts). The price is one dead row version for a repeated call, and the right to `UPDATE`. A key took 280
bytes with its index, measured with 100,000 keys of about 50 characters.

Details:

- **The table** has the key as text with `COLLATE "C"`, the event id, the type, a SHA-256 of the format and the content, the
  version number of the comparison rule, and the time. The statement above does not show the version number yet. The
  collation keeps the index valid when the operating system changes its sorting rules (web).
- **It is not part of the EF Core model.** It comes from a function such as `OutboxSchema.PublishKeysSql`, a hand-written
  migration for each layout, and the scripts. A mapped table would force every application with its own `DbContext` to add a
  migration, also when it never uses the call, because EF Core refuses to migrate when the model has changed (web). The lz4
  setting of 0.2.0 was delivered in the same way (read).
- **Cleanup** deletes keys after `InboxRetentionDuration`, 32 days by default. It runs last, and only when the table exists.
  Otherwise a service that skipped the step would get an error in every pass.
- **A missing table** gives an error that names the step. The registration checks it when the host starts.
- **The service, its registration, its results and its name** are the same as for
  [the call without a key](#the-one-line-call-proposed). The key replaces the event id in a repeated call.
- **What is compared** is the type, the format and the serialized content before compression, so a new compression setting makes
  no difference. The table stores a version number of this rule beside the hash, so that the rule can change later. From step 3
  on, a different outside id, destination, tenant or header that the caller set counts as a different message too. Trace and
  correlation ids are not compared.
- **One lifetime for all keys,** and not one for each call. A lifetime in the call would be one more value that two versions of
  a job can set differently.
- **The database role needs `INSERT`, `SELECT` and `UPDATE`** on the key table (web).
- **The key is a required argument.** Code that cannot run twice makes a random key before its first attempt, so that a lost
  answer can be repeated safely.
- **Messages with `IOutboxEvent` are refused when a key is given.** Such a message carries its own id in its content, and
  every run makes a new one, so an honest second run would look like a different message. Comparing only the type would hide a
  forgotten customer in the key.
- **Left out of this call too:** the key for the normal calls.

#### The form of the key (not in the first version)

`OutboxKey.For(string name, DateTimeOffset plannedTime)` builds the text `name@2026-12-26T02:00:00.000Z`, always in UTC and
without the settings of the machine. `new OutboxKey(text)` takes any text of 1 to 200 characters.

- **Why a helper for a simple text.** C# writes a time in the format of the current culture. The same job, started by hand on
  another machine, would then make another key and send its message twice.
- **The form never changes after the release.** Everybody can read it, and can write it in SQL.
- **The name names the message, not only the job.** Two messages of one job need two names, and one message per customer
  needs the customer in the name. A mistake fails with the exception at the second message, also after the first one was sent
  and deleted (**probe**).
- **The time is the planned time, never the current time.** The helper refuses a time with a fraction of a millisecond. The
  current time nearly always has one, so this mistake fails at once. It also refuses a `DateTime` that is not UTC, because two
  hosts in different time zones would make two keys.
- **It also serves a retry** after a lost answer, with the id of the operation in the text in place of a planned time.
- **To repeat a job on purpose,** use a new key, or delete the old one first.

**Where a job gets its planned time:** see [the run row](#the-run-row-first-version). An extra run that a person starts on
purpose uses a new key.

**The content must be the same in every run.** Build the message from the planned time too. A message that contains the
current time differs in each run, so the second run gets the exception. The same can happen when a new version changes the
content or its encoding between two runs, or with a collection that has no fixed order. Nothing is lost in any of these cases,
because the first message is stored. The text of the exception must say so. A job that sends one message per customer should
catch it per message, go on, and fail at the end. Otherwise one harmless difference stops all later customers.

**What the key does not cover.** If the producer's database is restored from a backup, or a standby takes over that had not
received the last commit, the key is gone with the message. A repeated run then sends a new event id. From step 3 on, a job
where a second effect does real harm, such as a payment, can also send its own `MessageId` (Q13), so that the consumer's
inbox recognises the repeat.

#### The reviews and the decision

**The two reviews disagreed here.** Review G proposes the same small table. Review R wants to keep the fixed event id, and a run
row for late or important jobs. It read a version in which the key did not exist yet. For late or important jobs both want
the same two things: an event id with the true time, and a protection that lasts longer than the outbox row. Only the key
and the run row give both.

**Decided:** C4 and C5. The names were decided on 2026-12-27.

### Q8. Signalling a commit from Dapper or Npgsql

**Business view.** The application commits its own transaction. How does the dispatcher learn that there is work, without
waiting for its next look at the table?

**Today.** `NotifyCommitted()` after the commit wakes the dispatcher, in the same process or through `LISTEN/NOTIFY`. An
Npgsql inbox session does it by itself since #87, if the handler passes the session to `InsertAsync`. A forgotten call costs
time, never a message: the poll finds the row within 5 s.

| Option | For | Against |
|---|---|---|
| `NotifyCommitted()` only | Exists | Easy to forget, and only latency shows it |
| `factory.CommitAsync(connection, transaction)` commits and wakes | One call instead of two. Can also detect an aborted transaction (D1). | Does not help when other code commits |
| WAL watcher | No code in the producer. Covers a producer that dies after its commit. | Needs `wal_level = logical` (a server restart), a replication role, and one slot and one WAL sender per dispatcher. The server decodes all WAL of the database for each watcher. |
| `NOTIFY` inside the transaction | Atomic | Producers commit one after another: from 13,820 to 1,119 commits per second on a Windows workstation (`docs/performance/experiments-2026-11-10-e13.md`, lead). Already rejected. |

**Recommended answer.** Add `factory.CommitAsync` and document it as the normal form. It stays a choice: inserting an event
never commits the caller's transaction. It must fail on an aborted transaction,
which Npgsql's own commit does not. Keep `NotifyCommitted()` for code that commits elsewhere. Npgsql code inside
a `TransactionScope` gets no automatic signal and calls it after the scope. For EF Core see rule 4 in
[Q5](#q5-what-a-successful-publish-call-means). Use the WAL watcher when the commit is in code that the team cannot change.

**The transaction object after this commit** (run, Npgsql 10.0.3, PostgreSQL 17 and 18). The check and the `COMMIT` go to the
server together, in one round trip. Afterwards the `NpgsqlTransaction` is completed, `Dispose` sends nothing, and the pooled
connection is clean. A second commit or rollback throws, as it does after Npgsql's own commit. Two limits:

- **Not for a transaction that EF Core uses.** EF Core does not notice this commit. Its `CurrentTransaction` stays set, and the
  next `SaveChangesAsync` on that context fails until the code calls `UseTransaction(null)`. The same happens today with
  `NpgsqlTransaction.CommitAsync`. Such code commits through EF Core. The interceptor then gives the signal only for events that
  were staged on a context of that transaction. After `InsertAsync` on that transaction the code calls `NotifyCommitted()`
  itself, or the event waits for the next poll (run, both layouts). So `IOutbox` has that call too.
- **Not inside a `TransactionScope`.** A raw `COMMIT` there stored the row although the scope was never completed. So
  `factory.CommitAsync` refuses when it sees a scope.

**Reason.** With the 5 s poll, a missed signal waits about 2.5 s on average. One missed signal in a hundred then adds about
25 ms to the mean, which is the whole latency budget (calculated, for sparse traffic). At a 1 s poll it adds about 5 ms.

**Strongest objection.** The WAL watcher removes every forgotten call, and the owner controls the server, so the rights are
available. Its slot is temporary, so a stopped dispatcher holds back no WAL. It is a real alternative and worth a measurement
there. It is not the default because of the restart and the rights, and because the cost of decoding is not measured for this
workload.

**Owner:** nothing now. The WAL watcher stays an option for producers that cannot signal.

### Q9. Events when a handler fails or retries

**Business view.** A handler announces "invoice issued", then fails, and runs again. The customer must get one
announcement, and only for an invoice that exists.

**Today.** Repaired for the attempts of an EF Core inbox session
([D2](#d2-a-failed-ef-attempt-still-publishes-its-event)). In the Npgsql session the behaviour was always right, because
the rows are in the transaction and roll back with it.

**Recommended rule.** *An event belongs to the attempt that published it and shares the fate of that attempt's rows.* This
follows from the decided rule ([section 3](#3-decisions-that-stay-fixed)), and D2 broke it.

| Situation | What must happen |
|---|---|
| The handler throws | Marker, rows and events all go |
| A retrying strategy or the framework runs the handler again | The same. The handler publishes again. An inbox session clears the tracker before each attempt. |
| The same outside an inbox: a retrying strategy or a loop does the work again on one context | The code calls `ChangeTracker.Clear()` first. Otherwise the event of the failed attempt is stored beside the new one (run: 1 order, 2 events). A message with an id of its own fails loudly there, an ordinary message does not. |
| The same failed save is repeated on purpose, without a rerun | The event is kept and stored once. In an outer transaction that has no savepoint, roll that transaction back first (Q7). |
| The handler catches a failed save and clears the tracker | The event goes with the rows |
| Rollback to a savepoint, Npgsql writer | SQL removes the event |
| Rollback to a savepoint, EF Core | Clear the context and redo that work, events included |
| Rollback to a savepoint, Npgsql unit of work | The event stays, because the unit holds it in memory (inferred). Use the writer there. |
| Retry placed inside the inbox claim (`InboxFilter<T>` with the retry on the MassTransit consumer) | Not supported. What the failed attempt saved commits with the good one, or, after an SQL error outside `SaveChanges`, every retry fails. `InboxConsumer<T>` claims inside the consumer, so it is not affected. |

**Two steps:**

1. **Done, in the present API.** An EF Core inbox session that ends without a commit drops the events staged on its
   context, the event handlers of the open save, and what the interceptor remembers for the wake signal. These cases stay
   open for `AddPendingMessage`:

   - The handler catches a failed save, clears the tracker and returns, so the session commits. A test pins this.
   - The handler rolls back to a savepoint of its own while an event is staged and not saved. The event is stored (inferred).
   - A claim in the caller's own transaction (`ProcessInboxInTransactionAsync`, `TryClaimInboxAsync`) has no session that
     could drop anything (inferred).
   - Without an inbox: after a cleared tracker, or a rollback before the save, the next save still stores the old event.
   - An event on another context than the session's, for example the injected one.

   The guide says: *let the error of a failed save leave the handler*. For code without an inbox session: *repeat the same
   save, or use a new context*.
2. **With the new API.** `Stage` tracks the row, so EF Core's own rules give the right result. The probe shows this for
   the retrying strategy in an inbox session, for a failed save inside the handler, for a failed message followed by another, for
   a repeated save, and for a caught failure followed by a clear.

| Option for step 1 | For | Against |
|---|---|---|
| Drop staged events when the session rolls back | Small. Fixes every case in which an attempt of an inbox session fails. | Two stores of state must stay in step. Does not fix the handler that hides a failed save. |
| Drop them after every failed save | Simplest | Breaks the deliberate repeat of a save, which an existing test requires |
| Wait for tracked rows | One change instead of two | The defect stays in the released API |

Chosen for step 1: the first option, because it is small and keeps the deliberate repeat of a save.

**What tracked rows do not solve (probe).** Outside an inbox, the caller may roll back its own transaction and then save again
on the same context without clearing it:

- Rolled back **before** any save: the business row and the event are both stored.
- Rolled back **after** a successful save: neither is stored, and there is no error. EF Core counts both as saved. The old
  call behaves the same.

Row and event stay consistent with each other, but the caller may not expect either result. The rule for applications: after
a rollback or a failed commit, use a new context, then do the work again with the same ids. With the new call, clearing the
tracker is enough. With `AddPendingMessage` it is not, because its list keeps the old event.

**Removing only the order leaves its event (probe).** Code stages `OrderPlaced`, then detaches the order alone and saves.
The event is stored. The probe ran this with the tracked row. The present call does the same, because its list does not look
at the order (inferred). The library cannot know that the two belong together, because an event may stand for several rows,
a deletion or no row at all. The rule: stage after the last check that can drop the order. To give up the whole unit, clear
the tracker. To take back one event, detach its row by the id that `Stage` returned.

**Strongest objection.** Dropping on rollback also removes an event that the caller staged on a shared context before the
inbox started. With a retrying strategy that event is missing even though the second attempt succeeds. The tracked rows
were always cleared in that case, and keeping the event without its row would be worse. The release notes name this
change.

**The choice.** Code stages an event, its save fails, and it clears the change tracker and goes on with the same context.
Must the event go with the discarded rows?

| Option | For | Against |
|---|---|---|
| **New call only:** `Stage` holds the event as a tracked row. `AddPendingMessage` keeps its list. | The new call gave the right result in every tested retry and failure except one, which the old call shares (**probe**): on a shared context, a change to an entity loaded before the claim was lost in the retry, but its event was stored (Q6.1, rule 2). Nothing changes for released code. | Two behaviours exist until the old call goes. Code that uses one context from several threads can lose an event (run, Q5). The application's own code sees the outbox row, see below. |
| **Both calls** | One behaviour. The open cases of D2 end for present users too. | Released code loses events without an error, also with a single thread: it adds an event, clears the tracker to free memory, and saves. Two older tests demand that the event survives (`OutboxInterceptorLifecycleTests.cs`). Code that calls it while another thread uses the context would break too. |
| **Neither:** both keep a list | No change, and calls from several threads stay possible | A handler that hides a failed save still sends the event of the discarded row. The library must keep two places in step. |

**Decided by the owner on 2026-12-26: the new call only.** It gives new code the right rule, and it breaks nobody.

A failed save by itself drops nothing. The row stays `Added`, so the corrected save stores the event once, with the same id
(**probe**).

What the migration note must say about `Stage`:

- Do not use the context from another thread while `Stage` runs. Parallel calls of `Stage` alone are safe with each other (Q5,
  rule 6), but a query, an `Add` or a save beside them can lose an event.
- Interceptors, `SaveChanges` overrides and `HasChanges()` see the outbox row from the call on. An audit that copies every
  added row would copy the event's content too. The filter is `entry.Entity is not OutboxMessageEntity`.
- The content is read at the call (Q11), so stage last.
- `AddPendingMessage` with a context stays for the present users. It becomes obsolete only after the new call is proven.

No benchmark is needed before this choice, because both calls serialize the same content and save the same tracked row (read).
Compare them once `Stage` exists.

**Owner:** nothing more.

### Q10. Safe retry after a lost answer

**Business view.** The application sends `COMMIT` and the connection breaks. Was the order stored? If it tries again, will
there be two orders?

**Today.** The guide has four tested recipes (`docs/guide.md:466-730`). The library itself never says whether an outcome is
known. A canceled commit can look like "nothing happened" (D4).

| Option | For | Against |
|---|---|---|
| Documentation only | No new code | An unknown outcome still looks like a plain cancellation |
| An `Outcome` property | Precise | The writer returns no object that could carry it. Easy to forget. |
| One exception type for "unknown" | One contract for all commits. Cannot be missed by accident. | The library must classify every failure correctly |
| A lookup by event id | Easy to ask | "Not found" proves nothing if rows are deleted on success, or while the first attempt still runs |

**Recommended answer.** One rule makes the question unnecessary in most cases: **retry with the same ids. That is safe when
the operation has a unique business key, or while the event row still exists.** Fix the business id and the event id before
the first attempt, reuse both, and retry on a new context.

What stops the second effect:

- **A unique business key** with `ON CONFLICT DO NOTHING`, and publish only when a row was inserted. It works in every
  completion mode. This is the default advice.
- **The event id,** while the published row still exists. The second insert fails with `23505`, and the whole second
  transaction rolls back. That proves that the first one committed, but only when the error is about the key of
  the outbox table and the id was made for this operation. Another unique key gives the same `23505`, and with partitions the
  error names the constraint of the partition. The event id does not help with `DeleteMessage`, with
  `DeleteInline` (which deletes rows of up to 2,000 stored bytes), or after retention.
- **The event id of the one-line call** (C5, Q7). The second call with the same id returns `AlreadyStored` while the first row
  exists. After that row is deleted, the message goes out again with the same event id.
- **The transaction status** (`pg_xact_status`), for a write without a unique key, such as a stock decrement. The guide has a
  tested recipe (`docs/guide.md:657-723`).

A message without business data is protected by a run row (Q7), also after the outbox row is deleted. With only an event id, the
protection ends when the outbox row is deleted.

Three limits of an old event id: a retry that commits more than 10 s after the time in the id can wait one poll longer. The
dispatcher then searches without its shortcut for 10 minutes (Q7). And with partitioning an id older than `MaxIdAge` (1 day by
default) is refused.

An outside message id does not protect a retry, because the producer does not enforce that it is unique (Q13).

The contract for every commit that the library sends:

| Result | Meaning |
|---|---|
| Returns | Committed, by this call or, for `AlreadyStored`, by an earlier one |
| `OperationCanceledException` | Nothing is stored by this call. The library reports it only when that is certain, see below. |
| `OutboxCommitUnknownException` (new, a plain exception in `Princz.Outbox.Abstractions`, not transient, with the original error inside; carries the event ids where the call knows them). A retry loop must name it, so a retry of transient errors does not repeat the work by accident. A retry of every error still does. The EF Core unit of work passes the original error on instead, because EF Core calls `verifySucceeded` only for a transient error (**read**). | It may have committed, or may still commit |
| Any other error before the commit is sent, or an error that PostgreSQL reports for it: severity `ERROR`, and not `57014` | Nothing is stored by this call |
| A failure after a known commit: a notifier, a metrics listener, closing the connection | Never thrown by the call. One exception: an application's own EF Core interceptor that throws after the commit. Its error reaches the caller although everything is stored (**read**), so treat it as unknown. |

**A cancellation must not hide an unknown outcome.** When the token is canceled while a loop waits for its next attempt, the
loop must throw the `OutboxCommitUnknownException` of the earlier attempt again. EF Core's retrying strategy and the loops in
the guide throw a plain cancellation there today (run).

**What it changes for present users.** A lost `COMMIT` answer arrives today as a transient `NpgsqlException` (read). Loops that
were copied from the guide would no longer catch it. So the guide's loops name the new type in the same change, and the release
notes say so. The original error stays inside, so a check that looks at the inner errors still finds it. The inbox sessions
keep their present errors, because the marker makes a repeat safe there.

To make this true, do not pass the caller's token to a separate `COMMIT`. The inbox already does this. Check the token just
before it: at that moment nothing is committed, so a plain cancellation is right. The commit also needs a time limit of its
own. With `Command Timeout=0` and a silent server it was still waiting after 40 s, also with TCP keepalive (run).

With `CommitWithInsert` and the one-line call keep the token. A cancellation that the server confirms arrives as an
`OperationCanceledException` with a `PostgresException` inside. **For a statement that carries its own `COMMIT` this is no
proof.** With `log_min_duration_statement = 0`, which logs every statement, PostgreSQL finished the `COMMIT` and then answered
with `57014`, "canceling statement due to user request": 40 errors in 40 runs, and all 40 rows were stored (run, with a slowed
commit). An earlier version of this document, and the third review, would have reported "nothing stored" there. The reason is in
PostgreSQL's source: an explicit `COMMIT` is finished first, and the line for the log is written after it. That is a place where
a waiting cancellation is noticed (read, version 17).

**The rule, once a statement that can commit was sent:**

| What arrives | Meaning |
|---|---|
| `57014` (canceled, or `statement_timeout`), and the transaction is still open and failed | Nothing is stored |
| `57014`, and the transaction is completed, or there was none, as in the one-line call | Unknown |
| Another error of severity `ERROR` from PostgreSQL | Nothing is stored |
| `FATAL`, a timeout of the client, a lost connection | Unknown |

- **The state alone does not decide.** After a violated deferred key (`23505`) and a serialization failure (`40001`) at the
  `COMMIT` the transaction is completed too, and nothing was stored (run). Reported as unknown, a `40001` would stop the retry
  that it asks for. Npgsql knows the new state when it throws (run, 52 errors).
- **`57014` on a completed transaction can mean both.** Canceled in the logging after the `COMMIT`, the row was stored (20 of
  20). Canceled while the `COMMIT` still ran a slow deferred trigger, it was not stored (6 of 6), and the state looked the same
  (run). A single `INSERT` was not stored there either (3 of 3). So "unknown" is the only honest answer.
- **How the library reads the state.** `NpgsqlTransaction.IsolationLevel` is public. In every run it could be read while the
  transaction was open and failed, and it threw once the transaction or the connection had ended. If it throws, the answer is
  "unknown". A test through the real library call guards this, because Npgsql does not promise it.
- **Limits of these runs:** PostgreSQL 17.11 and four error codes: `57014`, `23505`, `40001`, and `57P01` for a terminated
  connection (`FATAL`, not stored, 9 of 9).
- **The one-line call.** PostgreSQL 17 commits a single statement only at the end of the message group, and by its source no
  cancellation is reported after that, unless the session listens for notifications (read). In 40 runs it never happened. The
  library still reports "unknown", because it cannot see the difference at run time. The price: a request that is canceled in
  the few milliseconds of the insert ends with `OutboxCommitUnknownException` and not with a plain cancellation. A second call
  with the same id settles it for as long as the first row exists. After that only the consumer's marker is left: it keeps the
  effect from running twice, but it does not tell the producer whether its own transaction was stored. Without the row the answer
  stays "unknown".

The application's own `SaveChangesAsync` is outside the contract: treat its cancellations, timeouts and lost connections as
unknown. With `UseCommitWithInsert()` the batch carries its own `COMMIT`, so the table above holds for its errors too. A `FATAL`
error can also arrive after the commit (read).

**Reason.** A retry with new ids is the dangerous case. Neither the outbox key nor a consumer's inbox can catch it.
Canceling a commit cannot undo it. It only turns a known answer into an unknown one.

**Strongest objection.** A receipt with the transaction id would answer in every mode. But a receipt that the commit returns
is lost with the connection. The application can read the id earlier at no cost, with `RETURNING` in its own statement, as
the guide's recipe does.

An operation without a natural key gets a row with a unique operation id in the same transaction. The same key with a different
operation is a conflict, not a success. The key must be kept for as long as a retry can come.

**Accepted** (A6, A7): the exception type, and the unique business key as the standard advice. It holds in every completion
mode, so it does not matter which application deletes sent rows.

**Decided (C22):** not every business operation has a stable id or a unique key. So `CommitWithInsert` stays off by default and
is not recommended in general.

### Q11. Changing a message after publishing it

**Business view.** Code publishes an object and then changes a field. Which version goes out?

**Today.** It depends on the path. The EF interceptor reads the content at the save, so the later version is stored
(**probe**). The id is read at the call, so row id and content can disagree (read). All Npgsql writers and the EF Core unit
of work read the content at the call.

| Option | For | Against |
|---|---|---|
| Serialize at the call | A snapshot. Errors appear at the line that caused them. One rule for all paths. | Work is wasted on a rollback. The bytes live from the call to the save. |
| Serialize at the save | Late changes are included | Silent changes. Errors appear in the save. Different from all other paths. |
| Copy the object, serialize at the save | A snapshot | More work than serializing |

**Recommended answer.** The version at the moment of the call, for every new call. After `Stage` returns, or after the
task of `InsertAsync` has completed, the caller may change or reuse the message, the collection and the batch. The probe
confirms this for tracked rows. The old call keeps its behaviour under its old name, says so, and becomes obsolete once the new
one is proven.

**Reason.** Every other path already works this way.

**Strongest objection.** Some code publishes early and fills the object until the save. With the new call the unfinished
version is stored, without an error. The migration note must say "publish last".

**Memory.** EF Core paths keep one exact byte array per message until the context lets go of it. Npgsql paths use pooled
buffers and return them when the call or the unit ends. Payloads near 85 KB and above belong on the Npgsql writers.

**Accepted** (A8). **Owner:** nothing more.

## 8. Contracts and frameworks

### Q12. The first migration example

**Business view.** The first proof must show that a real consumer keeps working when only the producer changes.

**Today.** Not proven. The wire-format tests build their consumers in this repository, with contracts that implement
`IOutboxEvent`, and the interface test changes the consumer's configuration
(`RabbitMqWireFormatEndToEndTests.cs:152-167`).

| Option | For | Against |
|---|---|---|
| MassTransit 8.5 with its EF outbox, to a plain MassTransit consumer | Hardest case: type lists, exchange bindings, redelivery ids. Largest measured allocation gap. | Needs a contract project without this library, and a capture tool |
| Wolverine to Wolverine | Smaller envelope, quicker | Does not test interface bindings |
| CAP | Shows text ids early | The library cannot store text ids or CAP headers yet |

**Recommended answer.** MassTransit first, Wolverine second, CAP later. Steps:

1. Capture what the native producer sends: body, properties, headers, exchange, routing key and bindings.
2. Build the consumer once, from contracts that do not reference this library. Record the file hash.
3. Switch only the producer. Run the same consumer file.
4. Run the switch while messages wait in the queue.
5. Remove only the binding of the interface exchange, publish, and check that the optional topology step of Q16 restores it.
   A send still succeeds in this state, because the queue of the concrete type gets the message.

The consumer program needs four parts: a consumer of the concrete type, a consumer of a base interface, an endpoint with the
native inbox, and a recorder of ids, headers and addresses. Test on a used broker and on an empty one. Each part catches a
fault that a single plain consumer hides. Record the consumer's dependency versions, endpoint settings and broker topology
beside the file hash.

**Strongest objection.** Wolverine is the stronger competitor on speed. It is still part of the measurement in Q18. The first
proof is about unchanged consumers.

**Accepted** (A9): the small MassTransit 8.5 pair built for this purpose, and the capture before the format is fixed.

**Decided (C14):** the first applications use MassTransit 8 and EF Core, with ordinary headers. There is no promise about
the order of messages, and there are no scheduled messages.

### Q13. Which identity survives

**Business view.** An existing system already gives its messages ids, often random GUIDs or text. A consumer may use that id
to recognise duplicates. It must arrive unchanged.

**Today.** One GUID is row id, wire id and inbox key. It must be time-ordered. A random GUID is refused in more than 99% of
cases.

| Option | For | Against |
|---|---|---|
| Today: only time-ordered ids | No work | Breaks "ordinary message objects", and every system with random ids |
| Put an outside id into the row id when it passes the time check | No extra bytes for time-ordered ids | Without `MaxIdAge`, about 0.08% of random GUIDs pass with a false time (calculated), and such a row disturbs the claim bound. With partitioning far fewer pass. |
| The row id is always the library's own; an outside id is stored separately | One rule. No false times. | About 50 bytes of JSON for messages that have an outside id (estimated) |

**Recommended answer.** The third option, because one rule covers all cases and no false time can enter the table:

1. A message that implements `IOutboxEvent` works as today. A different event id, or a `MessageId`, is refused at the call.
2. For any other message the library makes the event id at the call and returns it. A caller that needs safe retries can
   supply this id, made with `OutboxMessageIds.New()` (Q10).
3. An outside id is a separate option, `MessageId`: any GUID except the empty one. It is stored in `metadata` and sent on the
   wire.
4. Order, partitions, the claim bound, age and replay always use the event id.
5. GUIDs only at first. Text ids come with the CAP adapter.
6. The producer does not check that outside ids are unique. A consumer drops the second message only if it has an inbox or an
   effect that is safe to repeat.

| Message | Row id | Id on the wire | Key in this library's inbox | What stops a second insert |
|---|---|---|---|---|
| Implements `IOutboxEvent` | the id in the message | the same | the id in the message | the row id |
| Ordinary, no outside id | made by the library, or supplied | the row id | the wire id | the row id, if it was supplied |
| Ordinary, with `MessageId` | made by the library, or supplied | `MessageId` | `MessageId` | the row id, if it was supplied. **Never `MessageId`.** |

This table is for the normal calls. In the one-line call the row id is made by the library, or it is the optional event id of
the caller (C5). Only an event id that the caller gave stops a second insert, and only while the first row exists (Q7).

**Must be fixed in the same change.** Every publisher sends the row id today and must send the wire id instead.

- **RabbitMQ:** the matching of returned messages (D4) must not depend on a unique wire id, because two messages in flight can
  share an outside id. Without this fix, a message that the broker returned would be saved as published, and lost. The way:
  a message with an outside id carries the channel's publish number in the header `MT-Outbox-Seq`. The publisher writes it last,
  so it replaces a value from `metadata`. A message without an outside id never carries it. A return is matched in two steps.
  First, the number names a waiting message that has an outside id, and its wire id equals the returned id. Otherwise, the
  waiting message without an outside id whose row id equals the returned id. **The number alone never decides,** because a
  copied header could name another message in flight, which would then be lost. A return that fits no waiting message is counted
  and logged. Normally its message has already passed its time limit. Only when neither step finds a message, but the number names a
  waiting message with an outside id, does that message count as `Unavailable`, never as published.
  - The name starts with `MT-` because MassTransit does not copy such headers to the next message (run, 8.3.6 and 8.5.12). With
    another name, an unchanged consumer of raw JSON messages copies it. A consumer of the envelope format does not.
  - Tests: two messages in flight with one outside id, of which one is returned. An ordinary returned message with a stale
    number in its headers. An unchanged raw JSON consumer that publishes.
- **NATS:** keep the event id as `Nats-Msg-Id`, and send the outside id in another header. Proposed name: `message-id`, as on
  Kafka, and only when there is an outside id. With Wolverine's format the header `id` carries it. JetStream drops a second message
  with the same `Nats-Msg-Id`, and the row would still count as published. The guide tells consumers to use `Nats-Msg-Id` as
  the inbox key. It must then say: use the new header when it is present, else `Nats-Msg-Id`. A consumer that already uses
  `Nats-Msg-Id` as its key and is not changed never sees the outside id. So a producer-only migration with outside ids is not
  promised for NATS.
- **Wolverine:** the trace lookup matches on the id.
- **The age metric of the inbox** must come from the event id or from a sent time on the wire, never from an outside id. Of 10
  million random GUIDs, 0.08% passed the time check, with false ages of up to 7 years. The others were left out without a
  count (run). Messages without a known time get a counter.

**What a random id costs the consumer's inbox.** The outside id is the key of the marker. Time-ordered ids go to the end of the
index. Random ids go to a different page each time, and PostgreSQL writes the whole page to the WAL when it changes for the
first time after a checkpoint. Measured with the library's table and insert, 10 million markers and single commits, in memory,
so without disk times (**run**, PostgreSQL 17.11). The last two columns are calculated from it for one consumer, 16 days of
markers and a checkpoint every 5 minutes. The formula gave 0.861 and 0.311 pages per insert where 0.866 and 0.310 were measured.

| Id | Index of 10 million markers | WAL per marker, first 20,000 after a checkpoint | WAL per deleted marker in the vacuum of one day | 500 per second | 3,000 per second |
|---|---|---|---|---|---|
| Time-ordered (UUIDv7) | 386 MiB | 316 B | 87 B | 0.2 MB/s of WAL, 28 GB of index | 0.9 MB/s, 168 GB |
| Random | 512 MiB | 5,308 B | 613 B | 3 MB/s, 37 GB | 18 MB/s, 223 GB |
| Made by MassTransit (`NewId`) | 584 MiB | 4,715 B | 413 B | WAL between the two, 42 GB of index | WAL between the two, 254 GB of index |

`NewId` is time-ordered in SQL Server, but not in the order of PostgreSQL's `uuid`. Each producing process writes to up to
65,536 places of the index. At 3,000 per second one process gives about 0.8 KB of WAL per marker, and ten give about 3.6 KB
(calculated).

- **At both rates random ids add more than half** to the roughly 10 KB of WAL that a message costs today. When the index does
  not fit into memory, each marker also costs up to one read from the disk.
- **At 500 per second,** which is the main case (C16), that is 3 MB/s and an index of 37 GB. This looks affordable, but it was
  not measured on a disk. It matters, because the first applications bring MassTransit's own ids (A13, C14).
- **At 3,000 per second** it is 18 MB/s, about 1.5 TB of WAL per day, and up to 3,000 reads per second.
- **Partitions do not help.** A unique index must contain the partition key. Partitions by id touch just as many pages, and
  partitions by day would need a lookup in each of 16 days for every message. So the dropped item in section 10 stays dropped.
- **What helps:** give no outside id when nobody needs one. Where the producer makes the id, make it time-ordered. An id that
  already recognises repeats, for example one that arrives from another system, must stay as it is: a fresh id for each arrival
  would let every repeat through. The guide says so in step 3. Step 4 measures the inbox once on disk with MassTransit's own ids,
  and with random ids only if somebody plans them at a high rate. The report names the size of the marker index and of the server's
  memory, because their ratio decides how many reads reach the disk. With markers for 16 days it is about 42 GB of index at 500 per
  second (calculated).

**Strongest objection.** A separate `uuid` column takes 16 bytes and is easier to index. It loses because explicit ids are the
minority, and headers need the JSON column anyway.

**Install order.** Schema, then dispatchers, then producers.

**Decided (C13):** the producer's database does not refuse a second message with the same outside id. Both are sent. A consumer
with an inbox drops the second one, and any other consumer needs an effect that is safe to repeat.

### Q14. Duplicate history through renames and moves

**Business view.** A team renames a handler class. A message from yesterday arrives again. It must not run twice.

**Today.** The inbox key contains a 32-bit hash of the class name. A rename changes it, unless the team set a fixed id.
Nothing detects two handlers with the same id.

| Option | For | Against |
|---|---|---|
| Today: hash of the class name, or a fixed id if the team sets one | No work | A rename without a fixed id runs old messages again. Two handlers with the same id are not noticed. |
| A stable logical name, hashed to the same number | No schema change. Existing markers stay valid if the first name is the one that is hashed today: the full class name, and for a generic class the form in `InboxConsumerId`. | Someone must choose the name |
| Store the name as text | No collisions, readable | More bytes in the largest table |
| Check several old ids for each message | No copy step | Extra work for every message, for ever |

**Recommended answer.** A logical name at registration, because it needs no schema change and existing markers stay valid.
Without one, the id stays the hash that is used today, and the startup log prints
the constant to paste. Two names with the same hash in one process stop the startup.

Recipes for the guide:

- **Rename:** stop the old version, copy its markers to the new id for the replay window, start the new version.
- **Split into two queues:** copy a marker only to a handler whose work the old one already did, or new work is skipped for old
  messages. Create and bind the new queue first. Keep the old version running until every message that was
  published before the bind is handled, including delayed retries and the error queue. Then stop, copy and start both.
  Without this order, messages in the old queue never reach the new handler.
- **Merge:** claim both old ids in one transaction. Run each part only if its own claim is new.
- **Move to another database:** copy the markers in the same pause.

**Strongest objection.** A 32-bit hash can collide. With 100 consumers in one table the chance is about 1 in 870,000
(calculated), and the startup check finds the cases inside one process. Two services never share an inbox table (W12). Programs
of one service that are deployed apart share one, and they need a common list of names and numbers.

**Decided (C15):** dead letters stay 14 days, so the replay window is 14 days in the owner's installation. Proposed by
this document: the switch copies all markers that the inbox still holds.

### Q15. Headers, routing and serialization

**Business view.** A consumer that reads a header, or groups messages by a conversation id, must find the same values after
the producer changes.

**Today.** The MassTransit format writes five fields: message id, type, body, correlation id and sent time. There is no place
for headers. `README.md:27` names headers as a reason not to use the library.

| Option | For | Against |
|---|---|---|
| Write what the native capture shows, and store what cannot be computed in `metadata` | Consumers read what they read today | The adapter must know each framework's rules |
| Store the framework's complete envelope as the body | Exact output possible | Larger rows, tied to one framework |
| Send only today's five fields | No work | Silently drops data |

**Recommended answer.** The first option. The first MassTransit adapter must write:

- message type list and type exchange, content type, message id and sent time;
- the correlation id by the native rule: an explicit value, else `CorrelatedBy<Guid>`, else the first property of type `Guid` or
  `Guid?` named `CorrelationId`, `EventId` or `CommandId`, in this order and without regard to case. The property is chosen once
  per type. If its value is null or the empty GUID, there is no correlation id, and the next name is not tried (run, 14 cases,
  8.5.12). An application with a correlation rule of its own in MassTransit must register the same rule here. Without all this
  an unchanged consumer sees an empty value;
- the conversation id: the stored value, else the wire message id. Inside a consumer the publish call must store the consumed
  message's conversation id, and copy its headers as the native publisher does, see below;
- the initiator id inside a consumer: the consumed message's correlation id, else its request id, else none;
- the source and destination address;
- custom headers in the envelope **and** as broker headers;
- the body in the native JSON style: camelCase, and `decimal` as text, also nested, in lists and in dictionaries. Integers,
  `float`, `double` and enums stay numbers (run with 8.5.12), so use a converter for `decimal` and not a global setting.
  MassTransit reads both styles. Other readers of the queue may not. One more difference: for a property whose type is an
  interface, also in a list, MassTransit writes all members of the object, and System.Text.Json writes only those of the interface
  (run). The native style must do the same, or refuse such a type at the registration;
- in the raw JSON format, the header `MT-Host-Info` with the value `{}`. Without it `context.Host` is null, and a consumer that
  reads it fails at every delivery (run, 8.5.12, with a message made by hand).

**Copied headers are filtered, never refused.** The headers of a raw JSON message also hold `RabbitMQ-DeliveryTag`, which is an
unsigned number, and with RabbitMQ.Client 7.0.0 a text with the character U+0000 (run). A copy that went through the check below
would make a consumer's publish fail for headers that it never set. So the copy leaves out every name that starts with `MT-`,
`RabbitMQ-ExchangeName`, `RabbitMQ-RoutingKey`, `RabbitMQ-DeliveryTag`, `RabbitMQ-ConsumerTag`, `x-dotnet-pub-seq-no`,
`traceparent` and every name that the library owns. It drops a value that cannot be stored, and counts it. Only headers that the
caller set are refused. The copy reads the headers of the message, never those of the transport. All these names are compared
without regard to upper and lower case. The matching of returned messages reads exactly `MT-Outbox-Seq`.

**Where `metadata` stands.** With `SingleTable` in `outbox_messages`. With `Split` in `outbox_message_records`, because every
completion and every retry writes a new version of the state row. With `SingleTable` metadata costs about 2 bytes of WAL per
byte when the row is completed (run). The new column gets no lz4 setting (decided, W18): metadata of 200 bytes was compressed in 1
of 10 cases, and beside a content of 4 KB nothing up to 1,900 bytes was (run). One detail for step 3: `DeleteInline` decides today
by the size of the content alone. So more rows just below 2,000 bytes are stored out of line and still deleted. That is correct and
costs one or two more deletes in the TOAST table for each such row (run).

**Header values.** Supported are `string`, `long`, `double`, `bool`, `Guid` and `DateTimeOffset`. The last two travel as text
in a fixed format. Everything else, `NaN`, infinity and the character U+0000 are refused at the call. The values are copied at
the call, like the message. The dispatcher reads the stored headers as UTF-8 bytes from front to back and builds no
dictionary per message. The native producer sends a `DateTimeOffset` header as an AMQP timestamp in whole seconds and a `bool` as
the text `True` (run). The text form here keeps more, and the difference goes on the list.

**Header names.** A name has 1 to 255 bytes in UTF-8 and no control character. The call refuses any other name. Two names that
differ only in upper and lower case are one header, and the last value counts, as with the native publisher (run). NATS also
accepts no space and no colon in a name (run), so its publisher reports such a row as `Failed`, and the guide says so. A value
with letters outside ASCII arrives on NATS with question marks, unless both sides set `HeaderEncoding` to UTF-8 (run). The
publisher must report it as failed instead of sending it changed.

**The version number (decided, W8).** `metadata` starts with a small number, about 6 bytes. A dispatcher that meets a higher number
than it knows treats the row like one of an unknown type: the row waits and spends no attempt. Rows without `metadata` have no
number. Two rules (proposed): the number rises only when an older dispatcher would send the row wrongly, and a writer stores the
lowest number that fits the content of the row. Then an older dispatcher still sends all rows that it can send correctly.

**Which formats step 3 proves (W19).** System.Text.Json, Newtonsoft and raw JSON, each with a capture of its own. MessagePack and
MemoryPack work today between a producer and a consumer that both use this library. An unchanged MassTransit consumer of such a
format is not part of step 3.

**The column type. Proposed: `text`.** `jsonb` checks the text and can be queried, but the server parses it on insert and writes it
out again on every read, also with the binary protocol. It changes the order of the keys and takes slightly more space: 193 against
172 bytes in a sample (run). `text` returns the stored text unchanged, can be read in `psql`, and can be cast to `jsonb` for a
search by hand. Only rows with metadata pay.

A later adapter for Wolverine starts from a capture of its own. A native message of 6.59.1 carries at least `tenant-id`,
`conversation-id`, `source` and `sent-at` (run).

Refuse before the commit, with a clear error: request id, response and fault address, expiry, headers that the library owns,
and a signature over the whole envelope. A signature over the body bytes works.

**Strongest objection.** Exact equality is impossible, because the native output has a random conversation id and a block
about the host. So every remaining difference goes on a written list with a reason. The block about the host is left out of the
envelope. A consumer then sees a host whose fields are all empty, without an error (run, 8.5.12). A block about the dispatcher would
name the wrong process, and it costs about 220 bytes in every message.

**Decided (C14):** ordinary headers. This document assumes that no consumer needs a signature over the whole envelope, so such a
signature is refused, as described above.

### Q16. Destination without a binding

**Business view.** An event type has no subscriber yet, or someone mistyped an exchange name. Should the message count as
sent?

**Today.** The direct RabbitMQ publisher notices a message without a queue. If a wire format chose the destination, it retries
the message and dead-letters it after about 12 minutes 35 seconds. On the publisher's own exchange the same happens when
another message of its batch was confirmed. A new batch in which every message comes back counts as an outage, or its rows are
deferred, so nothing is charged at first (`docs/monitoring.md:213-223`). The MassTransit and Wolverine bus publishers do not
notice a missing queue, and the row counts as published. Native MassTransit does not notice it either.

| Option | For | Against |
|---|---|---|
| No route is a failure, unless the event type says otherwise | No silent loss | An event type without subscribers starts to produce dead letters after the migration |
| No route is success, as in native MassTransit and in the bus publishers today | Same as before | Hides mistakes, against "no dropped events" |
| Check all routes at startup | Early error | AMQP 0.9.1 cannot read a binding, and the start order of services would matter |

**Recommended answer.** The first option, with `AllowNoSubscribers()` per event type, because a lost event must be visible.
The exception covers only "the exchange exists and nothing is bound". A missing exchange stays a failure. For a destination that
names a queue the call is refused at the start: sent without the `mandatory` flag, a message to a queue that does not exist is
confirmed (run, 100 of 100), so a mistyped name would count as published. On Kafka and NATS the call changes nothing: a missing
topic or stream stays a failure.

**Decided (C10, C11): the bus publishers follow the same rule where they can.** This document had recommended to leave them as
they are, and the guide said that a bus gives no signal. That was wrong for MassTransit on RabbitMQ. A test against a real
broker showed:

| Bus | Missing queue or binding | What the library will do (step 3) |
|---|---|---|
| MassTransit 8 on RabbitMQ (8.3.6 and 8.5.12) | `PublishContext.Mandatory = true` makes `Publish` throw `MessageReturnedException` for exactly the message that no queue took (**probe**). In 1,000 publishes at once, all 500 without a queue failed and all 500 others arrived. No difference in rate or allocation beyond noise (lead). | The library sets the flag and reports the message as `Failed` (W7). It needs confirms, which are on by default. |
| MassTransit on other transports | Azure Service Bus, Amazon SQS and SNS and the PostgreSQL transport give no sign (read), nor does the in-memory one (**probe**) | Nothing changes. The guide says so. |
| Wolverine 6.59.1, binding or queue missing | Confirmed and lost. Wolverine never sends such a message with `mandatory` in the modes that the library allows, and offers no setting for it (**probe**). | The guide sends users to the direct RabbitMQ publisher with Wolverine's message format |
| Wolverine 6.59.1, exchange missing | The caller gets an error with reply code 404 after four tries, about 0.4 s. The library reports it as `Unavailable` today (**probe**). | The library reports `DestinationMissing` when the error has the code 404. In 3 of 20 runs RabbitMQ closed the whole connection, and the messages then failed without it (run). They stay `Unavailable`. |

`AllowNoSubscribers()` must come in the same version, for the direct and the bus publishers together. Otherwise present users
who publish events that nobody reads yet get retries, pauses and dead letters after the upgrade. The release notes must name
this. The rule finds only "no queue at all". If one of several subscribers is missing, nobody notices.

**The same missing subscriber has three outcomes today,** depending on the other messages of its batch (**run**, MassTransit
8.5.12, three retries of 1 s):

| Situation | What happens |
|---|---|
| One event without a queue, alone | Never charged and never a dead letter. It is read again and again, and each time the dispatcher pauses, for up to 5 s. A healthy event that arrived in the pause waited for about 5 s. The broker counts as unavailable, although it is healthy. |
| A full batch of such events | Put off for a minute or more, again and again. Never a dead letter. |
| Beside events that were sent | Charged at once, and a dead letter after the last attempt |

`AllowNoSubscribers()` cured all three, but only for the types that it names. For the others a returned message counts as `Failed`
instead of `DestinationMissing` (decided, W7), as the direct publisher already does for a destination that a wire format names.
RabbitMQ answered, so a pause gains nothing, and all three cases end in the same way. The price: after a broker is rebuilt without
its queues, the events are dead letters after about 12.5 minutes instead of waiting. Step 3 tests the three cases, the retry lane, a
type with `AllowNoSubscribers()`, and a missing exchange. No new package reference is needed: the flag is in
`MassTransit.Abstractions`, and the exception, which is in `MassTransit.RabbitMQ`, can be recognised by the name of its type (run
with 8.3.6 and 8.5.12). A test on RabbitMQ guards the name.

**Silent loss that this does not catch.** The native MassTransit publisher binds the exchange of a type to the exchanges of
its interfaces. The direct publisher of this library declares nothing. Bindings that the native producer made earlier normally
stay, so this concerns new event types and an empty broker. If any other queue is bound to the concrete type, the send
succeeds, and a consumer of the interface gets nothing, with no error (run). The MassTransit bus publisher does not have this
problem, because MassTransit declares its own bindings. The guide asks for a change on the consumer's bus
(`docs/guide.md:1929-1931`), which breaks the rule of unchanged consumers. So add an optional step for the producer or the
deployment that declares the same exchanges and bindings as the native publisher. It never deletes anything.

**Strongest objection.** Declaring topology can hide a wrong setup, and it needs rights on the broker. It is optional who does it:
this library, the old producer or a deployment script. The library offers its step both at the start of the producer and as a
command for the deployment (W16). Where native MassTransit producers may already create exchanges, the start of the producer needs
no new right. An application that may only publish needs the command. To create an exchange a user needs the right `configure` on
it, and for the binding `write` on the destination and `read` on the source. It is not optional that the bindings are the same. No
text may say that consumers stay unchanged unless that was checked, because a send that reaches one queue says nothing about the
others.

**Decided:** C10 and C11. No event type is exempt unless its application names it.

### Q17. What a team changes when it adopts the inbox

**Business view.** Later, a team also wants duplicate protection on the consumer side. What must it touch?

**Today.** `InboxFilter<T>` already protects a plain MassTransit consumer through its registration, with EF Core business
writes only (`docs/guide.md:1025-1049`). But contracts must implement `IOutboxEvent`, the id is read from the body, and the
consumer id is a number.

| Option | For | Against |
|---|---|---|
| Opt in with one registration line per consumer: `InboxFilter<T>`, extended to ordinary messages and a stable name | The handler signature stays | Publish calls and own transactions in handlers must change |
| Derive from `InboxConsumer<T>` | Exists | Changes every handler |
| Replace the native inbox without any code change | Smallest step | Not safe: native publish calls in the handler would not commit with the marker |

**Recommended answer.** The first option, with an honest list of the cost: the package, the inbox table, one line with a
stable name, retries on the endpoint and not on the consumer, business writes through the scope's context, and publish calls
changed to the explicit call.

Rules that matter for correctness:

- For ordinary messages the key is MassTransit's **original** message id: `GetOriginalMessageId()`, which reads the header
  `MT-OriginalMessageId` and otherwise the message id. A scheduled redelivery (`UseScheduledRedelivery`) gets a new message id
  each time, so a key on the current id would let the effect run twice. `UseDelayedRedelivery` keeps the id unless
  `ReplaceMessageId` is set. The original id was the same in every case (run with 8.5.12 on the in-memory transport). A
  message that is moved back from the error queue keeps its id too (run on RabbitMQ 4.4.1, envelope and raw JSON).
- For `IOutboxEvent` messages the key stays the id in the body, so existing markers stay valid.
- A message without an id is an error, never a silent pass.
- A handler that opens its own transaction fails with a message that says what to remove.
- The repair of D1 must be released first.
- A message that a Wolverine handler *returns* is a native publish. With the recipe of the README it is sent after the inbox has
  committed, so a stop in between loses it. It must become an outbox call (read).
- "Through the scope's context" needs `AddInboxServices()` today, and a context derived from `OutboxDbContext`. A context
  with another base class cannot be shared through a registration yet, only by claiming in its own transaction
  (`TryClaimInboxAsync`). Q6.1 proposes a registration for every `IOutboxDbContext`.
- A handler that also publishes must decide a refusal with a condition, not with a caught error
  ([Q6.3](#q63-the-flow-between-two-applications)).

**Strongest objection.** Users expect a drop-in filter. The third option would hide a loss: a native publish after the
library's commit is lost if the process stops in between, and the redelivery is skipped as a duplicate.

**Decided (C14):** the first consumers use EF Core.

### Q18. The first complete comparison with a framework

**Business view.** "Faster than the native path" needs a fair race.

**Today.** The comparison harness does not measure equal work, and says so. The MassTransit row finds completion by polling
with exceptions inside the measured time. CAP is never started.

| Option | For | Against |
|---|---|---|
| New end-to-end harness, with separate processes and real defaults | Answers the question | New code, long runs |
| Extend the present lanes | Less work | One process, and completion checks that cost time |
| Published figures | Free | Not comparable |

**Recommended answer.** The first option, in the order MassTransit, Wolverine, CAP. Arms for MassTransit: direct publish
without an outbox; native with defaults; native tuned; this library's publisher with the unchanged native consumer; this
library on both sides. The native arms keep their own topology.

**Correctness first.** An arm that fails a fault test gets no speed result. The direct arm is the exception: it is only the
reference, and a kill between its commit and its send must show a lost event. Faults: stop after the commit; kill between send and
save; broker restart; lost confirmation; database restart; consumer killed before and after its commit; a message without a route; a
long outage; the producer switched while messages wait. The harness must also catch a planted loss and a planted double effect.

**Version 9.** The direct publishers write the MassTransit envelope themselves, so version 9 consumers should be able to read
it. That is not tested.

**Versions.** The repository tests MassTransit 8.5.12, Wolverine 6.59.1 and CAP 10.0.2. On 2026-12-26 NuGet lists 8.5.13 and
9.3.1, 7.4.3, and 10.1.1. Update MassTransit 8 and CAP before the run. Wolverine 6 and 7 are both compared (W25).
Both cannot be loaded in one process, so each version has a build and a process of its own.

**Strongest objection.** The vendor's site states that support for MassTransit 8 ends on 2026-12-31, so the comparison may
soon look old. It is still the right first target: the users who look for an alternative are on version 8, and version 9
needs a paid licence for most companies.

**Decided (C14):** MassTransit 8. The report states that 9 was not run.

### Q19. Transparent integration later

**Business view.** Later, existing publish calls should stay as they are, and only the registration changes. What may not get
lost on the way?

| Option | For | Against |
|---|---|---|
| Start after the comparison passes | Uses a proven path | Later value for users with many publish calls |
| Start now | Earlier | Two unproven parts at once |
| Never | Least work | Against the confirmed direction |

**Recommended answer.** The first option. Capture the finished outgoing message after the framework's filters have run once,
not the object. Publish a table with three columns:

| Preserved | Passed through as before | Refused with a clear error |
|---|---|---|
| Ids, addresses, headers, transport properties, content type | Request and response | Scheduled messages |
| Scope and transaction, exactly one durable copy for each destination | | Other serializers, encryption |
| Handler output that commits with the marker | | Several contexts in one scope, the saga outbox, expiry |

An adapter that cannot tell which transaction owns an event must refuse it. Storing it in a transaction of its own could
announce an order that is rolled back afterwards.

**Reason.** The largest danger is a call that looks saved but is not. A fixed table plus refusal prevents that.

**Strongest objection.** Without this, a large application must touch every call. That is a reason to do it next, not first:
over an unproven wire format it would spread one error to every call.

**Decided (C14):** no promise about the order of messages.

### Q20. Downtime for the switch

**Business view.** How long must a service stop to change over?

| Option | For | Against |
|---|---|---|
| Producers first, per event type. Whoever wrote a row sends it. Consumers later, one endpoint at a time. | No row is ever in two outboxes. No producer downtime. Going back is a switch. | Two dispatchers for a while. A short pause per consumer endpoint. |
| Copy waiting rows into the new table | One dispatcher at once | A row that is being sent during the copy is sent twice or lost |
| Consumers first | The longer duplicate window is in place early | Changes the side that should stay unchanged |

**Recommended answer.** The first option, because no row ever has two owners, and one switch undoes the change.

- **Producer:** install the schema and dispatcher, put a switch per event type in front of the call, roll out. Keep the native
  delivery service until its tables are empty. Downtime: none.
- **Consumer, one endpoint at a time:** change the publish calls in the handler, stop the endpoint, import the native
  duplicate marks, start with the new inbox. Import only MassTransit rows that are both consumed and delivered. Downtime: up to
  about 2 minutes per endpoint (estimated). This is not a target, and a longer pause is fine (C18). Rehearse once with the real
  number of marks, and compare the counts per consumer before the start. Three rules (read in the source of 8.5.12):
  - A row that is consumed but not delivered still owes messages. Count these rows for this consumer only, after the stop. If there
    are any, start the native endpoint again: only a new delivery of the message sends what it still owes. A message in the error
    queue can keep such a row for ever, so decide about it by hand.
  - Import right after the stop. MassTransit's cleanup keeps running in the host and deletes marks that are older than its window
    of 30 minutes. After a long pause nothing may be left.
  - A type that implements `IOutboxEvent` has two keys: MassTransit marks the message id of the envelope, and this inbox uses the id
    in the body. They differ when a native producer did not set `MessageId` (run). The table of marks does not hold the id of the
    body, and equal counts do not show the difference. So move such an endpoint only when the longest delayed redelivery has
    passed since its producer was switched, and the error queue is empty. Or let the native producer set `MessageId` to that id. The
    same wait then counts from that change, because older messages still have two ids. The same holds for the way back. Ordinary
    messages have the same key on both sides.
- **Back again:** keep both tables until nothing waits. Write back only the marks that are younger than the native window
  (`DuplicateDetectionWindow`). MassTransit's cleanup deletes older ones at once, and the marks protect only as long as that window
  lasts.

**A risk for unchanged consumers.** A consumer without a native inbox has no duplicate protection at all, before or after
the switch. With a native inbox the window is short: 30 minutes in MassTransit, 5 minutes in Wolverine (read). CAP has none.
This library's charged retries run for about 12 minutes 35 seconds, but a broker outage spends no retry, so a second copy
can arrive as late as the outage ends. A dead letter can be sent again after days. After a lost confirmation, such a late
copy can run twice on an unchanged consumer. The guide must say so, and advise a longer native window where the consumer's
owner agrees.

**Strongest objection.** Consumers first would close that gap. It loses because a producer-only migration must work alone.

**Decided (C18):** a longer pause of an endpoint is fine, for example a maintenance window of 30 minutes. So the switch guide
shows the simplest safe way, and the 2 minutes above are no longer a target. The longest delayed redelivery is 24 hours (W20), and
the inbox markers of 16 days cover that.

## 9. Performance, operations and scope

### Q21. The first standalone workload

**Business view.** On which traffic is the latency promise tested?

**Today.** The harness sends 100 events per commit by default, which is not normal traffic.

| Option | For | Against |
|---|---|---|
| Today's default: 1,000 messages, 100 events per commit | Exists | Not normal traffic |
| Only 3,000 messages per second | The hardest number | Mixes queueing with added latency. On WSL2, 18 of 20 rounds missed the producer limit, so the result would mostly describe the disk (lead). |
| Only a steady 500 per second | Short and stable | Hides the wake-up after a quiet moment |
| Sparse and steady for the promise, 3,000 per second as a separate capacity test | Shows wake cost, steady cost and capacity separately | More machine time |

**Recommended answer.** The last option, because added latency and capacity are two different questions:

| Cell | Rate | Events per commit | Purpose |
|---|---|---|---|
| Sparse | 10/s | 1 | Promise: cost of waking up |
| Steady | 500/s | 1 | Promise: cost per message |
| Capacity | 3,000/s | 5 | The two 100 ms limits and zero drops. Reported apart. |
| Soak, 30 minutes | 500/s | 1 | Production settings, cleanup on, several checkpoints. It starts with rows whose age runs out during the run, because no row of the run itself is old enough to be deleted. |

Three more runs at the edge (review R): one message after a real pause, 1 against 5 events per commit at the same rate, and a
table that already holds old rows while cleanup runs.

Payload 8 KB. RabbitMQ with durable queues and confirms. Full commit durability. Both poll intervals are measured and published
(A14): the library's default of 5 s, and 1 s ([Q25](#q25-waking-a-separate-dispatcher)). The second one can run in the sparse
cell only, where a lost signal costs most. One process first, then a
separate dispatcher with `LISTEN/NOTIFY`. The Npgsql path is the reference. EF Core is a second profile with its own
numbers, and the two are never averaged.

**Strongest objection.** The real target is 3,000 per second, so a promise at 500 looks easy. The capacity test therefore has
its own verdict. Until it passes, the documents claim no 3,000 per second and name the highest rate that did pass.

**Decided (C7, C9, C16, W6):** the cells above, with 8 KB, on one server, with one process and without a pooler. The broker runs use
quorum queues on three nodes, and classic queues only in a short run (W6). A missed capacity test does not block a release, but the
measured limit is published, and no text claims a higher rate. `pg_test_fsync` runs on the test machine before the
series, and its result is published with it (W23).

### Q22. The pass rule

**Business view.** When may the project say "at most 30 ms extra"?

**Today.** The report has no mean, no p99.9 and no arm without an outbox. Any checkpoint marks a run as disturbed. Short
runs on the benchmark database rarely contain one, but the soak on production settings always would.

| Option | For | Against |
|---|---|---|
| Compare two medians from separate runs | Simple | Host drift enters the result. On the test disk 27% of single rounds passed by chance (`docs/performance/performance-ideas-2026-12-22.md:225`, lead). |
| Ten interleaved pairs with a one-sided 95% bound | A clear rule that includes noise | About 4.2 hours of machine time (calculated for sparse runs of 300 s, steady runs of 120 s, ten pairs, and eight pairs of the same build; without warm-up, pilot, allocation pairs, capacity test, soak, edge runs and outage). The short run with classic queues (W6) adds about 28 minutes. Missing harness parts. |
| Only the 100 ms p99 | Almost exists | Does not test the promise |

**Recommended answer.** The second option, written down before the run:

- For each pair: mean of the full path minus mean of the direct path. The clock runs from the scheduled arrival to the
  consumer's business commit, as the brief defines the goal. So it includes the outbox insert and the inbox marker. The part
  from the producer's commit to the handler is reported beside it.
- **Pass** when `mean + 1.833 × standard deviation / √10` is at most 30 ms, in the sparse and in the steady cell of Q21. Mean
  and standard deviation are taken over the ten pair differences. 1.833 is the one-sided 95% value of Student's t for ten
  pairs; another number of pairs needs another value. 20 ms is reported as "met" or "not met".
- In every full run: commit to handler p99 below 100 ms, wait before the commit p99 at most 100 ms, no dropped event, no lost
  and no doubled effect. The two p99 limits also count for each half of a run, except in the sparse cell. One failing run fails
  the series.
- With the two ends on separate hosts, the difference of their clocks is measured. A pair is void when the uncertainty of that
  measurement is above 1 ms, or when no limit for it is known.
- The harness makes each event id when the request is admitted, and a retry keeps it. Today it makes all ids before the warm-up
  (read, `benchmarks/Outbox.EndToEnd/Program.cs:592`). In a run of 120 s most messages are then stored more than 10 s after the
  time in their id, so the dispatcher searches without its shortcut (Q7). That is not the normal case. One control run uses late
  ids on purpose.
- Checkpoints are recorded and do not void a pair. Foreign database activity, CPU steal of 1% or more, or a harness error do.
- The order of the two paths changes from pair to pair. Which runs may be left out or replaced is written down before the
  series. Every attempted pair is published with its difference.
- Before each run: a `CHECKPOINT` and a fixed warm-up, for both paths. This restarts the checkpoint timer (run), so a steady run of
  120 s normally contains no checkpoint, and the ten pairs do not test one. This holds only when `max_wal_size` is large enough:
  with the default of 1 GB a checkpoint starts about every 108 s at 500 messages per second (calculated), mostly in the full path,
  because the direct path writes less WAL. So the value of the reference setup is noted before the series. A sparse run of 300 s
  contains the start of one near its end. The pilot below therefore contains a whole checkpoint. A direct run of the same length
  follows it. Together they are one longer pair, which shows the extra mean with a checkpoint in it. It is published and does not
  count among the ten (proposed).
- The report names `max_wal_size`, `checkpoint_timeout` and `checkpoint_completion_target`. Both paths use the values of the
  reference setup (W23). With the default `max_wal_size` of 1 GB, 3,000 messages per second start a checkpoint about every 18 s
  (calculated from 10 KB of WAL per message). For each half the report gives the number of checkpoints, their reason and the WAL
  bytes.
- **First a pilot** on the machine that decides: one run of the full path with the reference setup, until one whole
  checkpoint has started and ended, as the server log shows. With a `checkpoint_timeout` of 5 minutes that is about 10 minutes,
  because the checkpoint is spread over most of the next interval (run with 30 s, then calculated). It is judged in windows of 60
  s. No run on record shows the p99 during a checkpoint: all 675 local runs that counted them had none.
  If a normal checkpoint breaks the 100 ms, the series is not started, and the owner is asked again about C8. `pg_test_fsync`
  cannot replace the pilot, because it measures an idle disk.
- Then run the same build against itself, in eight pairs, four in each order. An odd number would leave a part of the order
  effect in the mean. The two-sided 95% interval of the difference, which is `mean ± 2.365 × standard deviation / √8`, must stay
  within 5 ms either side of 0. An earlier version had six pairs. If the pairs then spread by 3 ms, a sound harness fails in one
  case of five, and with eight in one of 25 (calculated). It need not contain 0: a very exact harness may show a tiny difference
  that does no harm.
- **Show that the gate can turn red.** The code that gives the verdict has a test with made-up pairs: 0 ms and 25 ms pass, 35 ms
  fails, and one run over 100 ms fails the series. One more pair of the same build has a planted delay of 35 ms in one arm, and the
  harness must report 25 to 45 ms (proposed). This pair runs at 10 per second. At 500 per second a sleep of 35 ms needs at least 19
  workers (with 2 ms of other work for each message), and with fewer a backlog grows and the difference is seconds (calculated).
- A series on WSL2 without its kept `preflight.txt` does not count. After a failed series the promise is not made, and a new
  attempt needs the owner's word and a rule written before it.
- The direct arm writes, commits, then sends. It is not crash-safe, and the report says so.

The comparison with a framework uses the same paired runs, the same limits and the same reasons to void a pair, with the
native path as the second arm. Its pass rule is the one in Q24.

**Reason.** The promise is about a mean, so a mean must be computed. The bound keeps a lucky series from passing.

**Strongest objection.** With large spread, ten pairs may fail although the true mean is fine. That is the safe direction. The
number of pairs may be raised before the series, never after.

**Accepted** (A15): runs in turns, an upper bound, and every pair published.

**One point of review G was not taken over.** It wants the p99 limit for the full run only, because 20 halves and two limits
give 40 chances of a false failure. The halves would then only show that delay and backlog do not grow. The rule keeps the
limit in both halves for the steady and the capacity cell, where 30,000 messages or more per half make a false failure unlikely.
In the sparse cell a half has only 1,500 messages, so the limit counts for the full run, and delay and backlog must not grow.
The harness checks both halves today only from the commit to the handler, not for the wait before the commit.

**Decided (C8):** the strict rule. The clock ends at the consumer's business commit. The bound, not only the average, must be at
most 30 ms. One run over a 100 ms limit fails the series. The p99 limit counts for each half of a run too, except in the sparse
cell. The library's default poll of 5 s decides, and 1 s is published beside it.

**Where it is run (C7):** on the tuned WSL2 machine or on the Linux server. One series that passes is enough. Every run uses a
PostgreSQL and a RabbitMQ that were started for the series, also on the production server, and never an instance that holds
real data ([rules](../performance/benchmark-rules.md#safety)). This
document adds: the report names the machine, its disk and the settings. The machine is chosen before the first pair. If both
machines were used, both results are published, also when they differ.

### Q23. The memory budget

**Business view.** "Below 10 KB extra per message" needs a definition that cannot be argued about later.

| Option | For | Against |
|---|---|---|
| All bytes of the whole path below 10 KB | One run | Charges the broker client, the driver and the business work to the outbox |
| Full path minus direct path | Matches "extra" | Needs the direct arm |
| Only the library's own code | Exists | Misses polling, waking and driver work |

**Recommended answer.** The second option. Extra bytes = bytes of the full arm ÷ its stored effects − bytes of the direct arm ÷
its stored effects, for one consumer, summed over all processes, in pairs of their own. They are built like those of Q22, but with a
fixed number of GC heaps, so they say nothing about latency (section 5). Proposed: the mean of the pair differences is judged, and
every pair is published. A lost or doubled effect makes the run
invalid. Limit: 10,000 bytes, decimal. It has its own verdict and does not decide the latency verdict, because the owner said
"ideally". Memory that stays in use is a separate figure.

What is known (bytes; all older than the present `main`; the harness's own payload check of 16,400 bytes is subtracted):

| Path | Figure | Meaning |
|---|---|---|
| Npgsql producer and inbox, whole path, eight runs of 5 s at 3,000/s, 8 KB, 5 events per commit, inbox groups of up to 4 | 5.9 to 6.0 KB in total | Below the limit for this load, which shares commits and batches. Q22 measures one event per commit. The raw files are not in the repository. |
| Npgsql producer and inbox, one event per commit and per batch: sum of separately measured parts, minus a direct publish | about 5.9 KB extra | Below the limit. Wake, poll and tracing are not in it. |
| Npgsql producer, pooled EF Core inbox, 500/s, 100 events per commit, two short runs each | 8.6 and 11.3 KB in total with raw SQL in the handler; 19.8 and 20.7 KB with a tracked row | Near the limit, or above it. One event per commit adds about 1.9 KB (calculated). |
| EF Core, a save with one event minus the same save without it (`docs/performance/ef-2026-12-22.md`) | 12.1 KB extra at 512 B, 19.9 KB at 8 KB. Without one copy of the content, which the direct path needs too, about 11.7 KB in both cases (calculated). | **Probably does not fit** |

So the path with Npgsql on both sides probably meets the goal. With an EF Core inbox there is little or no room, and the EF
Core producer probably misses it. Claim nothing until the paired runs exist, and publish EF Core's own number. Take the
allocation figures in runs with a fixed number of GC heaps (section 5), and repeat the figures above that way. First check the
counter with a control that allocates a known amount and stores each array in a static field. Otherwise .NET 10 may put the array on
the stack, and the counter rightly shows nothing (run).

**Strongest objection.** EF Core is the likely first API, so a goal that it misses looks worthless. It stays useful because it
shows the cost openly. An array insert inside the EF Core unit lowers memory but adds a round trip. With 1 to 5 events per
commit it was slower in 6 of 6 rounds, and with 100 events it was faster (lead). Latency is the harder promise.

**Decided (C9):** EF Core need not meet the goal before a release. The measured figure is published.

### Q24. The gain that justifies a migration

**Business view.** A team will ask: how much better is it, and for whom?

| Option | For | Against |
|---|---|---|
| Two gates, with one main result named before the run | No choice after the results are known | It must be named before anything is measured |
| Any one of four results is enough | Flexible | Four chances for one win by luck |
| No number | Simple | A matter of opinion |

**Recommended answer.** The first option, because a team should see one clear claim and not the best of several:

- **Gate 1, "faster than native" for one named case:** ahead in at least nine of ten paired rounds, and the median gain at
  least 5%, on the tuned WSL2 machine or on the Linux server (C7), against the tuned native path.
- **Gate 2, "worth migrating":** all fault tests pass, all owner limits hold, and one main result is reached. Main result: the
  highest steady rate at which both 100 ms limits hold, at least 1.5 times the tuned native path. For users far below that
  rate: CPU time per message at least 30% lower.

List functional reasons separately and never mix them with speed: long duplicate protection, dead letters with replay,
missing routes made visible.

The factors 1.5 and 30% are judgement, not data. Both sides run the same steps of the rate, for the same time and with the same
limits, all fixed before the first run. Failed and invalid runs are published with their reason. CPU time means producer, dispatcher
and consumer together. The CPU time of PostgreSQL and of the broker is published beside it.

**Strongest objection.** With one message at a time, Wolverine with confirmations was faster in the run of 2026-11-27: 630
against 488 messages per second at 512 B, and 619 against 466 at 8 KB, on a Windows workstation (lead). Its sender works from
memory and does not read the row again. Decision O-3 of the comparison calls this "by design" and not a target. The confirmed
goal does not mention an exception. The gap is about 0.5 ms per message (lead), which few users would notice. Keeping
the content of fresh messages in memory and still claiming the row would close little of it: the gap is almost the same at
512 B (0.46 ms) and at 8 KB (0.53 ms), so most of it is not the reading of the content (calculated). An earlier hand-over in
memory was removed because its P95 was worse (`benchmarks/Outbox.Comparisons/README.md:271`). So measure first.

**Decided (C20, C21):** 1.5 times the steady rate, or 30% less CPU time per message for users far below that rate. Against
Wolverine the single-message case counts too. If the gap stays, the goal counts as missed for this case, and the report says so.
This replaces decision O-3 for the published comparison.

### Q25. Waking a separate dispatcher

**Business view.** The API and the dispatcher run as two programs. How fast does the second one notice new work?

| Option | For | Against |
|---|---|---|
| Polling only | No extra connection. Works through every pooler. | At the default of 5 s it cannot meet the promise. A poll of 20 ms would add about 10 ms on average (calculated), for 50 empty queries per second and dispatcher. Not measured. |
| Signal in the process, `LISTEN/NOTIFY` between processes, poll as a safety net | Fast in both layouts. A lost signal costs time, never a message. | One listening connection per dispatcher. Does not pass a transaction pooler. |
| WAL watcher everywhere | No code in the producer. The fastest in the test (lead). | Replication rights, a slot, more to operate |

**Recommended answer.** The second option, because it is fast in both layouts and a lost signal cannot lose a message. The
third is for producers that cannot signal. Keep the library's default poll of 5 s. Both 5 s and 1 s are
measured and published (A14). The default of 5 s decides about the latency promise, and 1 s is shown beside it (C8).

**Missing today.** A failed wake path appears only as a warning in the log. No metric or health check shows it, and a producer
that never signals leaves no trace at all. Add a startup line with the wake mode, a gauge "wake connected",
a line for each reconnect of the listener,
and a counter "work found by the poll", split by the age of the id. Such a message does not prove a lost signal by itself: a
late commit and a backlog are found by the poll too. The poll loop wakes the worker in two places, at its interval and when the
backlog query finds an old message. Both must be counted. A startup check
cannot do this, because it cannot know whether another process produces messages.

**Contract text.** "With a working wake path, a message that commits within 10 s of the time in its id is picked up at once.
A later commit, or a lost signal, is found by the poll, normally within 10 s at default settings when no backlog waits." A
lost signal alone costs up to one poll, 5 s. A late commit can also wait for the next backlog query, up to 5 s more.

**Strongest objection.** The WAL watcher would remove every producer mistake, and its temporary slot leaves nothing behind. It
still needs a server restart, a role with `REPLICATION` and a direct connection, and many managed databases restrict slots
(see [Q8](#q8-signalling-a-commit-from-dapper-or-npgsql)).

**Decided (C16):** one process, no pooler. This document still plans a second run with a separate dispatcher (Q21).

### Q26. Replay window and retention

**Decided (C15):** the owner's installation keeps published events for 1 day, dead letters for 14 days and inbox markers for 16
days. The library's defaults are 7, 30 and, since step 1, 32 days (row 7 of section 12). **Accepted (A19):** the age of the
event id is the limit for sending again, with the same check in every way to send again.

**Business view.** How far back may a message be sent again without running its effect twice? And how much disk does that
cost?

**In 0.2.0.** Published rows 7 days, dead letters 30 days, inbox markers 30 days. The margin between the last two is zero: a
dead letter that is replayed on its last day can meet a deleted marker, and the effect runs twice. Step 1 raised the markers to 32
days.

| Option | For | Against |
|---|---|---|
| Keep today's values and document the risk | No change | Zero margin |
| Keep today's values, but keep inbox markers for 32 days | One changed default gives a margin of 2 days, for about 7% more markers | Nothing stops the replay of an old published row, or of a copy that waited longer |
| Limit replay by the time of the first failure | Sounds natural | Not possible: a replay erases that time |
| Limit replay by the time in the event id | Never changes, survives replays, needs no column | A message that waited long before it failed has less time left |

**Recommended answer.** The last option, because it is the only limit that a replay cannot move. Two rules:

1. **Producer:** a replay is accepted while the age of the event id is at most `ReplayWindow`. An older one is refused, unless
   the operator accepts repeated effects explicitly. Refusing loses nothing, because the row stays until its retention ends.
   The rule must hold for every path: `ReplayAsync`, a later replay of many, and the SQL statements in the guide, which check
   no age today.
2. **Consumer:** inbox retention ≥ `ReplayWindow` + the longest wait in the outbox after the replay (outage, retries and
   backlog) + the longest wait in a broker queue + a clock allowance.

A repeated job run is recognised by its run row, which the application keeps as long as it wants (Q7). This does not depend on
the retention of published rows.

The default of `ReplayWindow` is the retention of dead letters. In these profiles, and in the library's own defaults, the inbox
keeps its markers 2 days longer. The owner chose "normal":

| Profile | Published | Dead letters | Inbox markers |
|---|---|---|---|
| Small | 6 hours | 7 days | 9 days |
| **Normal (decided)** | 1 day | 14 days | 16 days |
| Long | 7 days | 30 days | 32 days |

The 2 days cover an outage of 1 hour (C17), the retries and a redelivery after 24 hours, together about 25 hours. A consumer
that can stand still for longer, for example over a long weekend, needs a longer inbox retention. No fixed retention covers an
outage without a limit, so an effect that must never repeat also needs a unique key in the business data.

**Disk (calculated).** 3,000 messages of 8 KB per second make about 1.1 TB of published rows per day if the content compresses
like order lines, and 2.3 TB if it does not compress. Published rows then need about 0.3 to 0.6 TB for "small", 1.1 to 2.3 TB
for "normal", and 7.8 to 15.8 TB for "long", which is also the present default. At 500 per second it is a sixth: 0.2 to 0.4 TB
for "normal" and 1.3 to 2.6 TB for "long". The inbox markers come on top. For 16 days a consumer needs about 0.5 TB when it gets
3,000 messages per second, or 0.1 TB at 500. **What counts is not the number of consumers but the messages that they get,** added up
over all consumers with an inbox in one database: about 2.2 GB for each million messages a day, or 3 GB with random ids and dead
rows. Until the owner knows these figures, plan 0.5 TB for each database, which is enough for 2,000 per second (calculated). A
consumer whose change is safe to repeat, for example because of a unique business key, needs no inbox.

A WAL archive needs about 0.4 TB for each day that it is kept at 500 per second, and 2.6 TB at 3,000, before compression. A standby
needs the same table space again on its own host. The inbox table has PostgreSQL's default vacuum settings, so it can hold up to
about 20% dead rows on top. With 691 million rows autovacuum then starts only after 138 million deleted rows, about every three
days, and on PostgreSQL 18 after 100 million, its default upper limit (all calculated). Proposed: give the inbox table settings by
row count, as the outbox tables have them, and compare both in the soak of step 4 before they become the default.

With random message ids the markers need about 10% more space and far more WAL ([Q13](#q13-which-identity-survives)).

**The margin is no guarantee before step 5.** Without the age limit a dead letter can be sent again for as long as it is kept,
and that time starts when it *becomes* a dead letter. A marker written on day 0 is deleted on day 32. If the message became a
dead letter only on day 3, after a long outage, it can still be sent again until day 33. So 2 days help while outage, retries
and queues together stay below 2 days. During a rolling upgrade the shortest setting of all running cleanup services wins, so
the margin starts when the last one has the new value.

**The third review asked for 32 days as the default for inbox markers,** while the other two defaults stay. The owner approved
it on 2026-12-27 (row 7 of [section 12](#12-what-only-the-owner-can-decide)), and it is built. C15 kept the defaults
because new ones would delete rows of present users right after an upgrade. A longer time cannot do that. It costs 6.7% more
markers, and only for hosts that never set the value. At 135 bytes per marker that is about 12 GB more for each consumer at 500
per second, and 70 GB at 3,000 (calculated). No accepted configuration would be refused: a host that sets only
`FailedRetentionDuration` to 31 or 32 days is refused today and would start then (run). A warning at startup alone would not
help: with the old defaults it would have appeared in every host.

**Consumers without this inbox** have their own short windows (Q20). For them, every manual replay of a message that may have
arrived needs the explicit confirmation.

**Strongest objection.** A dead letter that certainly never arrived could be sent at any age. The library cannot know that
after a lost confirmation. The explicit confirmation covers that case.

**Decided:** C15. The settings for the owner's services:

```csharp
services.Configure<OutboxOptions>(o =>
{
    o.ProcessedRetentionDuration = TimeSpan.FromDays(1);
    o.FailedRetentionDuration = TimeSpan.FromDays(14);
    o.InboxRetentionDuration = TimeSpan.FromDays(16);   // in every service that consumes
});
```

What the shorter times cost: a consumer that lost data can ask for old events only for one day, and a dead letter must be
handled within 14 days. The guide will show both sets of values (step 5). Not known yet: the free disk, WAL archive included, and
the messages per day of the consumers with an inbox. Do not shorten the inbox retention to make cleanup faster.

### Several services in one database

**Decided on 2026-12-28 (W11, W12).** Two services never share an inbox table. All processes of one service must share theirs, or a
second copy is not noticed. The best case stays one database for each service. For services that have to stay in one database, the
library gets a setting for the schema.

**Today.** The schema name `outbox` is fixed (read), so two services in one database share all tables. Sharing saves no disk,
because each consumer writes its own marker anyway. It has these effects:

| What is shared | Effect |
|---|---|
| Consumer numbers | A number is made from the full name of the consumer class. When two services use the same class, one of them skips what the other one handled, without an error. |
| Cleanup | It looks only at the time, not at the consumer or the event type (read). So the shortest retention of all services counts for all of them, for inbox markers, published rows and dead letters. |
| Outbox rows | Each dispatcher also reads the events of the other service. It does not know their types and can put them off for up to 15 minutes. When both use one type number for different events, an event can go out as the wrong type. |

| Option | For | Against |
|---|---|---|
| **One setting for the schema of all tables** (decided) | Separates events, markers and retention, and each table is vacuumed by itself | The larger change: every SQL text, both scripts, the partition functions and the EF Core model contain the name |
| A setting for the inbox table only | About 7 places | Two services that publish still share the outbox |
| One database for each service, no setting | Nothing to build | Not possible for every team |

**Rules for the design (proposed):**

1. One value for each service, `outbox` by default. A service that only consumes registers no outbox, so the inbox registrations
   take the value too. The public calls without a registration need it as an argument: `NpgsqlInbox.TryClaimAsync` and
   `TryClaimManyAsync`, `OutboxPartitioning.EnableSql` and `OutboxSchema.PostCreateSql` (read). With the default every SQL text
   stays as it is today, so present users see no difference. The value goes into SQL text, so it must be a lowercase identifier,
   checked at registration with the rule that the notify channel already has. That rule alone is not enough: the SQL texts write the
   name without quotes, so reserved words such as `order` or `user` are refused too, and names that start with `pg_`. The names that
   rule 4 makes from it must fit into 63 characters, so with the ending `_wal` at most 59 are left.
2. With EF Core the model holds the value, fixed for each context type, because EF Core keeps one model for each type. The store,
   the writer, the inbox and cleanup read it from there, as the outbox does with the layout today (read). Without EF Core the
   registration holds it. The dispatcher, cleanup, partitions, the check of the tables at the start and the WAL watcher use the same
   value. The health checks run no SQL (read), so they do not need it. The commands of the inbox live in pools for the whole process
   today, with a fixed text (read). They need a pool for each schema.
3. The migrations in the package fit only `outbox`. For another name the application makes its own migration from its model, or runs
   the SQL script with the name put in. An own migration also needs `OutboxSchema.PostCreateSql` for that schema. The script and the
   migrations of the package note their steps under fixed names in `__EFMigrationsHistory`, which stands outside the schema (read).
   A second run in the same database with another schema name finds them there and creates nothing, without an error. So each schema
   needs a migration history table of its own, and the script must name it.
4. The notify channel and the name of the WAL publication can be set already (read). For another schema their defaults are made from
   its name. Otherwise a commit of one service wakes the dispatcher of the other for nothing, and the second WAL watcher uses a
   publication that names the wrong table. The lock for the partition maintenance has one fixed number for the whole database
   (`OutboxPartitioning.PartitionLockKey`, read). Each schema needs a number of its own, and `outbox` keeps the present one.
   Otherwise one service skips its partition step while the other one does its own.
5. The start logs the tables with their schema (W12). The present check of the tables runs only in a host that registers an outbox
   store (read), so a host with only an inbox needs this line too. The line cannot show whether another service uses the same
   tables.
6. The setting does not move existing tables. A service that leaves a shared schema takes its unsent events and its inbox markers
   with it, or it sends or handles messages twice or not at all. How it does that is still to be designed.

**What it does not separate.** A long transaction still holds back vacuum in the whole database, and all services share its WAL, its
connections and its restore.

**If two services cannot be separated before the setting exists,** they need unique consumer numbers, the same values for all three
retention times (published rows, dead letters and inbox markers), unique event type numbers, and one dispatcher that knows all event
types.

**Tests at least:** two services with different schemas in one database, both layouts, with the same consumer class and the same
type number for two different event classes. The two services run in two processes, because the list of event types belongs to the
process and a second class with the same number throws (read). Each handles every message once, sends only its own events and keeps
its own retention. Then a cleanup and a partition change of one service while the other one works, and the present suite with a name
that is not the default.

**Not decided:** the name of the setting, and its place in the order of work. Proposed: a part of step 5, before two services of one
database move. The SQL block of step 3 takes the schema as a value from the start.

### Q27. Outages and recovery

**Business view.** The broker is down for one hour. What does the project promise, and when is everything normal again?

**Today.** With the direct RabbitMQ publisher, a closed or blocked connection costs no retries. If the broker hangs without
closing the connection, or with the MassTransit bus publisher, an outage looks like a timeout. Rows that already wait for a
retry can then be charged and dead-lettered when the process has no fresh messages to send. They are kept and can be replayed.
A failure of a single message is retried for about 12 minutes 35 seconds, plus up to 30 s for each attempt that hangs.

| Option | For | Against |
|---|---|---|
| Promise total and partial outages, with a long retry plan | Fewer dead letters | A healthy message may wait for hours after the repair. Hanging batches stay. |
| Promise total outages only; build isolation later | Matches the code today | One hanging destination slows the others until then |
| Build a time limit per message and a pause per type first, then promise partial outages too | The full promise | More work before the first version. Not designed yet. A message that hits the limit may be sent twice. |
| Retry without limit | No dead letters | A broken message is retried for ever |

**Recommended answer.** The second option, because it promises what the code can keep today.

- **Total broker outage:** no committed event is lost. After a hang, some may need a replay, before cleanup
  deletes the dead letters (30 days by default). For waiting messages only disk space limits the length. Design target:
  1 hour (C17). At 3,000 per second that is 10.8 million rows, about 46 to 94 GB with 8 KB payloads (calculated). A longer
  outage loses nothing either, as long as the disk has room.
- **Capacity:** dispatcher and consumer must each sustain twice the peak rate. Then the backlog is gone after about the
  length of the outage at peak rate, plus the time to reconnect and for retries (backlog ÷ (capacity − arrival rate)). For 3,000
  per second this means 6,000. That is not shown: short bursts on Windows reached 6,458 per second with one connection for
  publisher and consumer, and 7,757 with two, but only with four dispatcher batches and grouped inbox work. Without groups it
  was about 2,750 with 8 consumer workers and 3,970 with 16 (lead, `docs/performance/e2e-matrix-results-2026-12-04.md`).
- **During recovery** new events wait behind the backlog. The 100 ms promise pauses.
- **Database outage:** nothing is accepted without a commit.
- **Not promised:** one hanging destination beside healthy ones (D4). It needs a time limit per message and a pause per type. A
  limit alone does not end the full stop (run with an imitated broker). In the worst case nothing moves at all
  ([guide, step 6](2026-12-28-steps-3-to-8-guide.md#5-step-6-isolation)). On RabbitMQ a queue without a majority could also stop the
  whole connection. The repairs, not released, refuse further sends to it before that, with the limits named under
  [open faults](#open-faults-in-released-code-and-texts). Vacuum is held back too, for up to one batch at a time. There is no
  way around this inside one database: a schema of its own (W11) separates the tables, but not this
  effect, and an outbox in another database would not commit with the business data. Only services with their own database are
  separated. A lower `PublishBatchTimeout` is only a stopgap: with 5 to 10 s instead of 30 s a lane still moves about 10 to 20
  messages per second instead of 3 (calculated), and a slow but healthy send can be cut off and sent twice.

**Recovery is complete** when, for five minutes in a row, the oldest waiting message has a normal age, no retry is overdue,
the queue is normal, no new dead letter appears, and both 100 ms limits hold. A test also compares committed events with
committed business effects. The published recovery time runs from the return of the broker to the last business commit of the
backlog. An empty outbox alone is not enough: in the December runs the consumer needed 20 times longer.

**Strongest objection.** One unavailable queue is a realistic failure, so leaving it out weakens the offer. That is why
isolation has its own step in section 11. To promise it now would be false.

**Decided (C17, W5, W6, W14):** the target is an outage of 1 hour. Production uses a cluster with quorum queues, and the tests use
three nodes. Assumed: one broker per service database. Not known yet: the free disk of the database and of the broker. The broker
needs room too, because the backlog moves into the queue when the dispatcher is faster than the consumer: about 15 GB for one hour
at 500 per second and about 88 GB at 3,000, on each of the three nodes (calculated). A quorum queue survives the loss of a broker
only with at least three brokers on three different hosts. The test sends 500 per second during and after the outage (W14), because
twice the peak rate is not shown for 3,000. A second outage of 10 minutes uses a broker that answers nothing.

### Q28. Help for installation, tests and diagnosis

**Business view.** What does a new user miss on the first day, and an operator on the worst day?

**Today.** Metrics, health checks and SQL recipes exist. Replay takes one id at a time. In 0.2.0 the schema script is not in the
NuGet package, and with the default `SingleTable` layout a missing table does not stop the start. Step 1 repaired both.

| Option | For | Against |
|---|---|---|
| A dashboard first | Visible | Much work, login and hosting questions |
| Small tools that prevent or repair lost work | Each removes a way to fail silently | Less to show |

**Recommended answer.** The second option, because each item prevents or repairs a loss that shows no error today. In this
order:

1. The schema script in the package, and a startup error that names the missing table. **Done in step 1.**
2. Replay of many dead letters: filter by type, time or error; a dry run with a count first; at most 1,000 rows at a time;
   through the retry lane, so new events do not wait. Start them with `retry_count = 1`. With 0, a row whose destination is
   still missing on the publisher's own exchange is deferred again and again and never becomes a dead letter. (A destination
   chosen by a wire format is charged in both cases.) The cost of 1: the row has four charged attempts
   instead of five, and while the broker hangs, it can be charged and dead-lettered again. The rule is documented for the
   present resend statements (`docs/monitoring.md:219-222`), but it is easy to miss. The dry run shows the attempts that are left.
   With a policy of one attempt that is still one, because a due row is sent before its count is looked at. But then a missing
   destination makes it a dead letter again at once, and so does a broker that hangs once while the process has no new events to
   send (run without new events). The start moment is fixed before the first run, and only letters that failed before it are taken.
   Otherwise a message that fails again at once is replayed without end (run).
3. One startup entry with wake mode, retention, cleanup on or off, publisher, completion mode and schema version.
4. Alert rules as a file, with the free disk space of the database among them, because it limits the outage that Q27 promises to
   survive.

After that: a package for tests without a broker, "where is message X", and the samples test in CI.

**Strongest objection.** CAP has a dashboard, and people like it. It would need items 2 and 3 as its base anyway.

**Decided (C19):** Prometheus. Operators may run the SQL recipes of the guide in production.

### Q29. The missing feature that blocks adoption

**Business view.** Which gap makes a team say no?

| Option | For | Against |
|---|---|---|
| SQL Server next | Largest group of .NET projects by downloads | 20 to 30 days by the project's own guess, and outside the confirmed scope |
| Finish the path for ordinary messages and unchanged consumers | Serves the confirmed goal | Does not widen the market |
| Scheduled delivery and ordering | Common wishes | Ordering is large, and no real case has asked for it |

**Recommended answer.** The second option: ordinary message objects, then headers, then tests against current framework
versions (MassTransit 9, Wolverine 7, EF Core 11). Set an upper version limit on the Wolverine package until version 7 is
tested. Scheduled delivery follows when a real migration needs it. For order per key, write a recipe first.

**Reason.** Today the first contact fails on `IOutboxEvent` and on headers, not on the database.

**Strongest objection.** For the whole market, SQL Server is the largest gap by package downloads. Downloads show use, not
refusals. Keep a list of refused uses with the reason, and decide again after ten entries, or when three name the same gap.

**Decided (C14):** MassTransit 8 with EF Core on PostgreSQL. These are the first target, not a limit: the
library is meant for many different applications (W23).

### Q30. Evidence needed before a full messaging library

**Business view.** When does it make sense to build more than an outbox and an inbox?

| Option | For | Against |
|---|---|---|
| Start now | One product | Competes with mature libraries before the first promise is proven |
| Never | Clear focus | Against the confirmed decision to keep the option |
| Gates, with a small consumer host in between | Each step is useful alone | Slower. The numbers are judgement. |

**Recommended answer.** The third option:

1. **Proven:** Q22 passes for the Npgsql path on one of the two machines of C7, soak included. The outage test loses and doubles
   nothing. The memory figures are published.
2. **Used:** two applications in production for three months, one of them from outside the owner's projects.
3. **Asked for:** three users with a concrete need that the adapters cannot meet.
4. **Affordable:** a second maintainer or a fixed weekly time budget, and no open correctness defect.

These numbers are planning criteria, not a promise, and they never hold back a repair (C6). The owner's own need can replace
gates 2 and 3, never gate 1. After gate 1,
a small RabbitMQ consumer host is the step in between: connection, prefetch, inbox, acknowledge after the commit, limited
retries, clean shutdown. No sagas and no routing rules. If gates 2 and 3 are not met after 12 months, stay an outbox and inbox
library and say so.

**Strongest objection.** MassTransit 9 is commercial, so users look for alternatives now. The consumer host answers most of
that without promising a full bus.

**Decided (C22):** no own need for a bus. All four conditions apply.

### The open decisions in the brief

`concepts_brief.md` lists eight more. They are answered here:

| Open decision | Answer |
|---|---|
| 30 ms hard with a 20 ms target? 10,000 or 10,240 bytes? Tail and workload? | 30 ms hard, 20 ms target; 10,000 bytes (Q21 to Q23) |
| First reference deployment | One process, Npgsql, RabbitMQ; EF Core as a second profile; one event per commit (Q21) |
| What does a publish call guarantee before the commit? | Q5 |
| Which application first? | A MassTransit 8.5 pair (Q12). The first real applications use MassTransit 8 and EF Core (C14). The samples stand in for them (W23). |
| Cutover promise | No producer downtime, one pause per consumer endpoint, for example a maintenance window (C18), native marks imported (Q20) |
| Outside ids and metadata in the first release? Which routing, scheduling and ordering features block adoption? | GUIDs and headers yes, text ids later (Q13, Q15). Bindings as an optional step (Q16). Scheduling and order only when a real application needs them (Q29). |
| Retention, outage and diagnosis | Q26 to Q28. Decided: 1, 14 and 16 days (C15), an outage of 1 hour (C17), Prometheus (C19). |
| Which experiments need a new rule? | The outage comparison and the 3,000/s producer run. Write new rules after the disk of the test machine is measured. |

## 10. State of the earlier backlog

Checked against `main` at `e830ede1`.

| Item | State | Advice |
|---|---|---|
| Lower bound for the fresh claim | done, #86 | Tell users about the 5 s delay for late commits |
| Wake from an Npgsql inbox handler; business statements with the insert | done, #87 | Use both in the reference application |
| Insert in the caller's transaction | done, #81, #87 | The base for `factory.For(connection, transaction)` |
| Unknown types, outage charging, first connection, metrics, resend statements | done, #79, #80, #82, #83, #84 | none |
| Events of a failed EF Core attempt | **repaired**, not released (D2) | Release it. Some cases wait for step 2. |
| Aborted transaction reported as success, inbox sessions | **repaired**, not released (D1) | Release it |
| No wake signal after a repeated save | **repaired**, not released (D5) | Release it |
| Aborted transaction reported as success, unit of work without events | **repaired**, not released (D1) | Release it |
| Events sent through the Wolverine bus are lost at a broker restart | **repaired**, not released (D6) | Release it |
| Pause after a worker error up to 30 s | **repaired**, not released: at most 5 s | Release it |
| Schema script in the package, missing table named at the start | **built**, not released | Release it |
| Replay of many dead letters | open | Before the first production use |
| Refuse unknown payload encodings | **built**, not released | It must be released before any new encoding |
| `CommitWithInsert` with database-generated keys | open, no test | Test before recommending the option |
| One public "is the database away?" check (four copies today) | open | With the consumer adapter |
| Bus publishers do not notice a missing queue or exchange | open, decided (C10, C11) | Q16: build it in step 3, together with `AllowNoSubscribers` |
| Harness: target field, early stop, allocation counter | open | With the direct arm of Q22 |
| Custom headers | open. Keeping the headers that an unchanged consumer reads is a confirmed requirement. A general call for setting headers is not decided. | Q15 |
| Purge under load, cleanup interval | open. The retention values are decided (C15). | Measure it in the soak run of Q21, with 1, 14 and 16 days |
| Pausing dispatch | open | Not needed for the switch in Q20. Decide with the operator tools of Q28. |
| Partial outages | open | Q27, step 6 in section 11 |
| EF Core pooled context, CPU comparison (run C) | open | Low priority |
| Inbox partitioning by id, insert-only inbox | dropped | Leave dropped. It does not help random ids either (Q13). |
| `pg_test_fsync` on the test machine | open | First item of step 4 (W23) |
| The next release | decided (W22) | After all eight steps |

## 11. Proposed order of work

Step 1 is built with tests, merged and not released. [The design of step 2](2026-12-27-step-2-publishing-calls.md) has its calls
and its four parts. [A guide](2026-12-28-steps-3-to-8-guide.md) says what steps 3 to 8 need.
The decisions of section 3 changed this order: the capture moved to the start of step 3, the inbox for ordinary messages moved
from step 5 to step 3, both poll intervals are measured in step 4, D6 joined step 1, the helper for repeated jobs left step 2,
and the check of the bus publishers joined step 3.

| Step | Content | Needs |
|---|---|---|
| 0 | **Dropped** (W23). The disk of the test machine is measured at the start of step 4. | nothing |
| 1 | **Safety. Built with tests, not released.** D1 for inbox sessions and for units of work, with the gap of an interceptor that answers the save (C1). D2, D5 and D6, with the Wolverine check of row 6 and tests that restart a broker (C12). `OutboxRetry.NextRetryCount`. The two context-free `AddPendingMessage` overloads are obsolete (C2). Worker pause of at most 5 s. Schema scripts in the package, and an error at the start that names a missing table, or a critical log entry when the database was away at the start. The points of the [review of step 1](#the-review-of-step-1). Unknown encodings refused. WolverineFx below 7.0, tried with a real restore. Inbox markers for 32 days (row 7). A guide example and a sample of an EF Core inbox handler that changes data and publishes an event (Q6.3). Wrong advice in the guide and the README corrected, see below. The README and the release notes reordered (row 8), with "Upgrading from 0.2.0". `ci/pack-release.sh` stops while the README still says that it describes `main`. **After it:** the repairs of W1 and W2, as a change of their own, built with tests and not released ([open faults](#open-faults-in-released-code-and-texts)). Then the repair for Npgsql 11 (W26), still open. **Left for the release, after all steps (W22):** remove that notice, set the Status row of the README to the new version, change every "from the version after 0.2.0" there, give the release notes their heading, and set the version. The script checks the README, not the release notes (run). | nothing |
| 2 | **Explicit publishing.** The factory with `For(db)`, `For(connection, transaction)` and `For(session)`, `factory.CommitAsync`, `NotifyCommitted` for a commit that the library does not see (Q8), `session.GetDbContext`, an inbox registration that shares the scope's context, a sample for layered code, ordinary messages, wake for tracked rows and for a context that joined a transaction, `For(batch)`, which runs the caller's statements and the insert in one round trip (decided on 2026-12-27), the "unknown" exception, refusal of a save that could commit in pieces, the one-line call with its registrations for Npgsql and EF Core and an optional event id (C5), and one tested sample of a scheduled job with a run row (C4). Not in this step: `CreateAsync`, and a helper for repeated jobs. | Rules 1 and 2 of Q13 |
| 3 | **Wire contract.** First the capture of the native producer and the consumer that is built once (A9). This part can run beside step 2. Then the `metadata` column, outside ids, return matching, native JSON style, headers, optional topology step. `AllowNoSubscribers` together with the check of the bus publishers: a missing queue on MassTransit with RabbitMQ, a missing exchange on Wolverine (C10, C11). At the end: ordinary messages in `InboxFilter<T>`, `InboxConsumer<T>` and `InboxBatchConsumer<T>`, with MassTransit's original message id as the key (A13). | Q13, Q15, Q16, Q17 |
| 4 | **Proof.** Unchanged consumer. Event ids made at admission, then the checkpoint pilot (both Q22). Wake metrics and the startup entry (Q25, Q28), because the runs need them. Direct arm, allocation counter with its control, pass rule, then the paired runs, the capacity test and the soak, with quorum queues on three nodes and a short run with classic queues (W6). The inbox once on disk with MassTransit's own ids (Q13). A broker outage of 1 hour (C17). | Q12, Q21 to Q23, Q25, Q27 |
| 5 | **Switch.** Logical names, Wolverine middleware (its checked conditions stand in [the interop status](../2026-11-26-feature-gaps-and-interop.md)), a switch guide that may use a longer pause (C18), the age limit for every way to send again (A19), both sets of retention values in the guide (C15), replay of many, alert rules for Prometheus (C19), a schema for each service (W11, its place is proposed) | Q14, Q20, Q26, Q28 |
| 6 | **Isolation.** One hanging destination no longer slows the others | Q27 |
| 7 | **Comparison** with the frameworks, with Wolverine 6 and 7 (W25) | Q18, Q24 |
| 8 | **Transparent integration,** then the gates of Q30 | Q19, Q30 |

Notes on the order:

- Step 1 does not limit any later choice. It repairs released behaviour. The released 0.2.0 has all four defects (D1, D2,
  D5 and D6), so the repairs help nobody until a version is published. That happens after all steps (W22).
- The owner's normal flow is a chain: receive, change, publish. With this library's MassTransit inbox classes and ordinary
  messages it now works end to end after step 3. Between step 2 and the end of step 3 this library can send messages that those
  classes cannot receive.
- Step 2 adds no table. Step 3 adds one column, and every application
  with its own `DbContext` must then add a migration. The reserved keys in `metadata` cover the later steps.

**Advice that was wrong and is corrected now.** The outside reviews and the check after them found these errors in released
texts:

| Text | What was wrong | Effect if followed |
|---|---|---|
| MemoryPack contracts (README, guide) | Old and new versions were said to read each other's rows, and an existing contract could be switched to `VersionTolerant` | Wrong values without an error: 123 and 456 were read as 29884416 and 0 (run) |
| Retry of a stock change (guide) | After an exception, call the recipe again | The stock is taken twice when the event row is already deleted |
| Kafka offsets (guide) | The setting `EnableAutoOffsetStore = false` was missing | A crash can lose a message whose transaction never committed |
| Dropping late events (README, guide) | Late versions could always be dropped | A late "3 pieces taken" would be lost. Right only for events that carry the full state. |
| Retention of inbox markers (README, guide) | "At least as long" as dead letters | A dead letter that is sent again on its last day can run twice |
| Resending published events (guide) | A count of zero was said to prove that every row was queued | Rows that cleanup had deleted were missed |

Smaller corrections are in the same files: calls that are newer than 0.2.0, the packages to install, two old notes on AMQP 1.0,
missing destinations of wire formats, and cleanup in a service that only consumes.

**Improvements that wait.** A quick start for each version, with the business table. A tested stock
recipe with a unique row for each adjustment. One table of missing destinations for each transport. An upgrade index for each
release.

## 12. What only the owner can decide

The owner answered the earlier list of 22 questions on 2026-12-26, except for the disk measurement and a few facts. The answers are
C1 to C23 in [section 3](#decided-by-the-owner-in-the-second-round). Rows 2 to 5 asked for facts about one production environment.
They are closed, because there is none (W23). What is still needed stands in [section 8 of the
guide](2026-12-28-steps-3-to-8-guide.md#8-what-the-owner-needs-to-supply-by-date-of-need). The owner decided rows 1 and 6 to 8 on
2026-12-27, and row 9 on 2026-12-28. Rows 6 to 8 are built:

| # | Needed before | What is missing | Assumed until then | About |
|---|---|---|---|---|
| 1 | decided | The names of the new calls | **`IOutbox`, `Stage` and `IStandaloneOutbox`,** and `For(batch)` belongs to step 2 ([design of step 2](2026-12-27-step-2-publishing-calls.md#6-decided-by-the-owner)) | Q5, Q7 |
| 2 | closed | How long does the production disk need to confirm a write? | **No single production disk** (W23). The disk of the test machine is measured in step 4. | Q21 |
| 3 | closed | The distance between application, database and broker, the free disk, and the checkpoint settings | **A written reference setup** on one server (W23, C16). 500 per second need 0.2 to 0.4 TB for published events of one day. The guide shows how to calculate it. | Q21, Q26 |
| 4 | closed | The messages per day for each consumer with an inbox | **A table of sizes in the guide** (W23). 2,000 per second need 0.5 TB for each database. The longest delayed redelivery is 24 hours (W20), which fits the inbox markers of 16 days. | Q20, Q26 |
| 5 | closed | One broker cluster for each service database, or a shared one? | **The design covers both** (W23). The tests use a cluster of three nodes with quorum queues (W5), and one run stops a node. | Q27 |
| 6 | decided | A Wolverine sending failure rule can hide a failed send, and the event counts as published. How shall the library react? | **Yes:** check after each send and warn at startup. It caught all seven rules without stopping a host whose rule is harmless. Only an endpoint whose mapper the library cannot wrap is refused. | D6 |
| 7 | decided | May the default for inbox markers become 32 days? This changes one value of C15. | **Yes:** 30 days for dead letters plus 2 days of margin. The defaults of 7 and 30 days for published events and dead letters stay. | Q26 |
| 8 | decided | May the README and the published release notes be reordered? | **Yes.** In the README the three sections on usage stand in front of the tuning part, with a short note on speed near the top. The two previews have a file of their own, and internal references are gone from the notes. No fact changed. | README, release notes |
| 9 | decided | Shall a context that derives from `OutboxDbContext`, or calls `AddOutboxConventions()`, keep EF Core's automatic indexes on the foreign keys of the application's own tables? | **Yes, from the release with the `metadata` column on** (W3), because it needs a migration anyway. Every present user with such a context must then add one, or `Migrate` stops at the start (run). The indexes go into a migration of their own, because in one migration with the column the outbox is locked while they are built (run). Until then the README and the guide describe the loss. | [Open faults](#open-faults-in-released-code-and-texts) |

## 13. What was not checked

- The setting for the schema ([below Q26](#several-services-in-one-database)) is a design. Only the places with the fixed name were
  read and counted. The disk figures for inbox tables are calculated.
- No speed benchmark was run. Three small timings were made for this document on one machine: the dispatcher's search with and
  without its shortcut (Q7), the cost of rows that stay tracked (Q5), and the bus publishers with and without the new check
  (Q16). All other times come from earlier documents. All of them are leads.
- The allocation figures are older than the present `main`, except the 784 bytes per saved row in Q5. Measure them again
  before publishing any.
- The proposed calls do not exist. The probe imitates `Stage` by adding the outbox row to the context. It shows that such
  a row wakes nobody today. It does not test the proposed wake, the outside id or the new exception.
- That Npgsql sends the savepoint of D1 together with the `COMMIT` was read in its source and seen in the number of commands.
  It was not measured on the network.
- The repairs of D1, D2 and D5 were tested against PostgreSQL, not with a broker outage or a network failure during the
  commit. For a save that an interceptor answered, no test follows the acknowledgement through a broker adapter.
- For Q7 only the SQL was run, written by hand: the fixed event id, the key in the inbox table, and the key in a table of its
  own. The final statement with `DO UPDATE` was run on both layouts, but not on a table with partitions. The call,
  its errors, its registration, the migration, the cleanup of keys, its latency and its allocation do not exist yet. The
  behaviour of CAP, Wolverine, MassTransit, Quartz.NET, Hangfire and Kubernetes comes from their source or documentation. The
  versions read for Q7 are Wolverine 6.51.1, CAP 10.1.1 and MassTransit 8.5.13. Whether EF Core opens a transaction for a lone
  event was not tested.
- D6 was tested with one broker on one machine, with 200 messages per queue and a normal restart. A killed broker was tried
  once, and all 200 messages were kept. A power loss was not tested.
- The checks of the bus publishers called MassTransit and Wolverine directly. The changes in this library are a design. They
  were not run through the dispatcher and a database.
- For the one-line call with an event id only the SQL was run, by hand, with the repeated insert after a deleted row. The call
  itself does not exist.
- The checks of the third review, of the three after it and of the review of all documents used small programs beside the library.
  Three proposed changes exist only there: the wake list of Q5, the matching rule of Q13 and the check with the `COMMIT` of Q8.
  The repair of the gap in D1, the wrapped mapper of D6 and the check after a Wolverine send are built now, with tests in the
  library.
- The checks of the reviews of the guide used small programs too. The signal at the end of a `TransactionScope` was not tried with
  two databases in one transaction. The candidate for step 6 ran only with an imitated broker. The checkpoint intervals and disk
  sizes in Q22 and Q27 are calculated. A consumer that uses MassTransit's Newtonsoft serializer was not tested.
- The checks of the two reviews of all documents tested copies too: the wake rule with a copy of `Stage`, the repairs with a
  private copy of the library. The runs of the worker with RabbitMQ used only `SingleTable` and one dispatcher.
  That the worker on AMQP 0.9.1 stopped because of the limit of 32 is inferred from
  the counts. The SQL block for the new column was not run inside a migration of EF Core. The candidate for step 6 still has only an
  imitated broker, and exactly 32 unanswered messages on AMQP 0.9.1 were not tried. No rolling deployment with old and new versions
  was run.
- The cost of random ids (Q13) was measured in memory with 10 million markers. The figures for 16 days are calculated, and no
  latency was measured. The ids of MassTransit were imitated with a clock that gives half as many places in the index as the
  real one.
- The accepted answers rest on two outside reviews of an earlier version and on a check of their claims. The reviewed text had
  no separate key, and Q9 was still open.
- Lost answers were tested with a silent network, a paused server and canceled commits (Q10), with Npgsql 10.0.3 and PostgreSQL
  17 and 18. The late `57014` was seen only with a commit that was slowed down on purpose.
- Statements about MassTransit 8.5.12, Wolverine 6.59.1, CAP 10.0.2 and EF Core 10.0.8 come from their source, except where the
  text says **probe** or "run".
- Package versions, download counts, MassTransit's support dates, the Kubernetes page on CronJobs and RFC 9562 were read on
  the web on 2026-12-26.

## Appendix: the probe

Throwaway tests in a copy of the repository, not part of this change. They show the behaviour before the repairs of D1,
D2 and D5. They ran against PostgreSQL in a container: 100 cases on `main` at `e830ede1`, each with the `SingleTable` and the
`Split` layout. 26 of them also ran on the released 0.2.0: 15 with both layouts, 11 with `SingleTable` only. The column
"0.2.0" shows which. Where a case ran more than once, the results were the same, except the idle numbers: an earlier run
gave 89 and 90 transactions and 4 connections. "List" is the present `AddPendingMessage(dbContext, …)`. "Tracked" adds the
outbox row to the context at the call.

| Scenario | Path | Events stored | Rows stored | Marker | 0.2.0 |
|---|---|---|---|---|---|
| Retrying strategy, first attempt throws before a save, new ids | list | **1 and 2** | 2 | yes | one layout |
| | tracked | 2 | 2 | yes | both |
| The same with a fixed id | list | **none, the delivery fails** | none | no | one layout |
| | tracked | 1 | 2 | yes | not run |
| Retrying strategy, the handler's own save fails once | list | **1 and 2** | 2 | yes | not run |
| | tracked | 2 | 2 | yes | not run |
| Retrying strategy, handler saves, then throws | list | 2 | 2 | yes | one layout |
| Shared context, the framework retries | list | **1 and 2** | 2 | yes | one layout |
| New context per attempt | list | 2 | 2 | yes | one layout |
| Shared context: message A fails, then B succeeds | list | **event of A** | row of B | B only | one layout |
| | tracked | none | row of B | B (A not read) | both |
| Failed save, then the same save again | list | 1 | 1 | | both |
| | tracked | 1 | 1 | | both |
| Handler catches a failed save and clears the tracker | list | **event of the dropped row** | none | yes | both |
| | tracked | none | none | yes | both |
| Object changed between the call and the save | list | changed version | | | one layout |
| | tracked | version at the call | | | both |
| Tracker cleared, then another save | list | **event of the dropped row** | other row | | one layout |
| | tracked | none | other row | | both |
| Caller rolls back before its save, then saves without a clear | list (the test staged an event only, no row) | event of the rolled-back work | later row | | one layout |
| | tracked | event of the rolled-back work | both rows | | both |
| Caller saves, rolls back, then saves again without a clear | list | none | later row only | | not run |
| | tracked | none | later row only | | not run |
| Ambient call in an async handler | ambient | **none** | 1 | yes | one layout |
| Ambient call in a synchronous handler | ambient | 1 | 1 | yes | one layout |
| Wake signals after one save | list | 1 signal | | | both |
| | tracked | **no signal** | | | both |

| Scenario for D1 | Outcome | Rows stored | Marker | 0.2.0 |
|---|---|---|---|---|
| Npgsql session, no error | success | 1 | yes | both |
| Npgsql session, handler swallows an SQL error | **success** | **none** | **no** | both |
| EF Core session, handler swallows a raw SQL error, nothing tracked | **success** | **none** | **no** | both |
| EF Core session, the same with a tracked change | `DbUpdateException` | none | no | both |
| EF Core session, handler catches a failed save | success | earlier row | yes | both |
| Trivial statement and `COMMIT` in one batch, healthy transaction | success | 1 | | not run |
| The same, aborted transaction | `25P02` | none | | not run |
| The same, after the transaction was already rolled back | **success** | not read | | not run |
| Npgsql's own commit, healthy transaction | success | 1 | | not run |
| Npgsql's own commit, aborted transaction | **success** | none | | not run |
| Npgsql's own commit, after the transaction was already rolled back | `InvalidOperationException` | not read | | not run |
| Trivial statement through EF Core, aborted transaction | `25P02` | | | not run |
| Unit of work without an event (`Array`, `Copy`, EF Core), swallowed SQL error | **success** | **none** | | not run |
| The same units with an event | `25P02`, inside a `DbUpdateException` for EF Core | none | | not run |

| Scenario for several databases (`main` only) | Path | First database | Second database |
|---|---|---|---|
| Event meant for the first, second saves first | list, tracked | row and event | its own row |
| | ambient | row, **no event** | its own row and **the event of the first** |
| Event on the wrong context, never saved, no error | list, tracked | row, **no event** | nothing |
| Event on the wrong context, saved; the right save fails | list, tracked | nothing new | its own row and **an event without its row** |
| Connection changed between staging and save | list, tracked | nothing | row and event |
| One `TransactionScope` around both | no events | nothing: `55000`, prepared transactions are disabled | nothing |
| Events in both databases, one dispatcher | list | sent | **waiting, nothing logged** |
| Events in both databases, two dispatchers in one process | list | sent | sent |
| Idle for 30 s, no dispatcher on the second database | | | 2 transactions, 0 connections |
| Idle for 30 s, a dispatcher on the second database, default options | | | 88 and 82 transactions (one run per layout), 3 connections |

| Scenario for one database (`main` only) | Path | Outcome |
|---|---|---|
| Two contexts, one transaction, events on both, commit | list | rows and events stored, 1 wake signal |
| The same, rollback | list | nothing stored, no signal |
| Events only on the context that began the transaction | list | stored, 1 wake signal |
| Events only on the context that joined | list | stored, **no wake signal** |
| Context without the outbox interceptor | list | `InvalidOperationException` at the call, event not stored |
| | tracked | event stored, no error |
| Another outbox context saves first, then the order succeeds | list, tracked, ambient | order and event stored |
| Another outbox context saves first, then the order fails | list, tracked | no order, no event |
| | ambient | no order, **event stored** |
| Another outbox context saves first, then the caller rolls the order back | list, tracked | no order, no event |
| | ambient | no order, **event stored** |
| An `async` service publishes, its caller saves | list | order and event stored |
| | ambient | order stored, **no event** |
| Context from a factory, event on the injected context | list | order stored, **no event** |
| `ExecuteUpdate` without a transaction, then the save fails | tracked | **row changed, no event** |
| The same in an explicit transaction | tracked | nothing changed, no event |

| Scenario for an EF Core inbox handler (`main` only), two deliveries of one message | Path | Events stored | Rows stored | Marker |
|---|---|---|---|---|
| Inbox with its own context, event on the session's context, first delivery fails | list, tracked | 2 | 2 | yes |
| The same, event on the injected context, which is never saved | list, tracked | **none** | 2 | yes |
| The same, and the handler saves the injected context | list, tracked | **1 and 2** | 2 | yes |
| Inbox that shares the scope's context (repository built by hand), new scope per delivery | list, tracked | 2 | 2 | yes |
| Handler stages "reserved", catches the failed save, clears the tracker, stages "rejected" | list | **reserved and rejected** | none | yes |
| | tracked | rejected | none | yes |
| Handler catches a failed SQL statement, stages "rejected" | list, tracked | none, both deliveries fail with `25P02` | none | no |
| Handler uses a conditional update, stages "rejected" when no row changed | list, tracked | rejected | none | yes |
| The same with two order lines, only the first has stock | list, tracked | rejected | **line 1 changed** | yes |
| The same, with a rollback to a savepoint before "rejected" | list, tracked | rejected | none | yes |
| Business row saved through the injected context, first delivery fails | no events | none | **1 and 2** | yes |
| Shared context, retrying strategy, entity loaded before the claim (one delivery) | list | **1 and 2** | **change not saved** | yes |
| | tracked | 2 | **change not saved** | yes |
| Group of three messages, handler catches a failed SQL statement (one delivery) | no events | none, success reported | **none** | **none of three** |

Bold marks a result that is wrong, or that the new design must change.

**A fixed event id for Q7,** by hand-written SQL, with both layouts and the same results. It was the first plan for the helper,
which is not in the first version. The one-line call with an event id (C5) meets the same cases when it is repeated:

| Scenario | Result |
|---|---|
| The same id twice | First 1 row, then 0. One record and one state row. |
| The same id after the message was published | 0 rows. The message stays published and is not sent again. |
| The same id with another type | 0 rows and **no error.** The first type stays. The call must compare. |
| Second call while the first is not committed | Waits. 0 rows after a commit, 1 row after a rollback. |
| 20 calls at once | 1 stored, 19 found it stored |
| Insert and read of the stored type in one statement, after a wait | **Reads nothing.** A second statement reads the row. |
| Inside a `TransactionScope` that is not completed | The scope is visible to the call. The row is gone. |
| Fixed id from C# and from SQL | Equal. `outbox.message_time(id)` returns the planned time. |
| On a table with partitions, one layout | First 1 row, then 0. A plain insert of the same id fails with `23505`, and the error names the constraint of the partition, not of the parent table. A time without a partition fails with `23514`. |

**A separate key for Q7** (not in the first version), by hand-written SQL, with both layouts and the same results. The table
shows the earlier form, with `DO NOTHING` and a second statement that reads the first row. The results of the final statement
with `DO UPDATE` are in [Q7](#q7-publishing-without-business-data). It has no gap between two statements:

| Scenario | Table of its own | Two rows in the inbox table |
|---|---|---|
| Same key, same message | already stored | already stored |
| Same key, other content or other type | different content, different type | different, no reason known |
| The same after the message was deleted | the same results | the same results |
| Second call while the first is not committed | waits; already stored after a commit, stored after a rollback | the same |
| 40 calls at once, two contents | 1 stored, 19 already stored, 20 different | the same |
| The insert of the message fails | `23505`, and the key is free | the same |
| Key deleted between the two statements | already stored | only the hash row deleted: **"different" for the same message** |
| Default isolation `REPEATABLE READ`, two calls at once | `40001`, then already stored | the same |
| Table missing | `42P01`, no message stored | not possible |
| Size per key, 100,000 keys | 280 B | 238 to 240 B |

**The tracked row for Q9,** with both layouts and the same results:

| Scenario | Result |
|---|---|
| Failed save, order corrected, saved again | event stored once |
| Failed save, tracker cleared, other work saved | event not stored |
| Only the order detached, then saved | event **stored** |
| Saved with `acceptAllChangesOnSuccess: false`, rolled back, saved again | event stored once |
| The same with the present call and a notifier, before the repair of D5 | event stored once, **no wake signal** |

**The tests of the repairs** stay in the repository. On the code before the repairs, 21 of the first 39 cases failed, the
same ones with both layouts. With the repairs all pass.
