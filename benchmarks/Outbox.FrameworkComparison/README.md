# Comparison with the native outbox of other frameworks

These tools compare this library with the outbox that a framework brings itself: which events are lost or doubled under
faults, and, for the arms that lose none, the highest steady rate, the latency and the CPU time at equal limits. The design is
[section 6 of the steps guide](../../docs/design/2026-12-28-steps-3-to-8-guide.md); the rules were fixed before the first run.

Each framework, and each major version of one, is an executable of its own, and a run compares one of them:

| `--framework` | Version | Where it is pinned |
|---|---|---|
| `masstransit` (without the option) | MassTransit 8, the version that the repository tests | `MassTransitTestVersion` in `Directory.Packages.props` |
| `wolverine6` | Wolverine 6, the version that the repository tests | `Directory.Packages.props` |
| `wolverine7` | Wolverine 7.4.3 | `Wolverine7/Outbox.FrameworkComparison.Wolverine7.csproj` |
| `cap` | CAP 10.1.1 | `Cap/Outbox.FrameworkComparison.Cap.csproj` |

**MassTransit 9 was not run.** No figure of a run belongs in this file.

## The arms

Producer, dispatcher and consumer are a process each on one Linux host, so `Stopwatch` time stamps of all three come from the
same clock. PostgreSQL and RabbitMQ run in containers.

| Arm | Producer and dispatcher | Consumer |
|---|---|---|
| `direct` | commits, then publishes; no outbox, no dispatcher | the framework's own, defaults |
| `native-default` | the framework's outbox, defaults | the framework's own, defaults |
| `native-tuned` | the framework's outbox, tuned | the framework's own, tuned |
| `library-native` | this library, the framework's message format | the same consumer as in `native-tuned` |
| `library-library` | this library, the framework's message format | the framework's consumer with this library's inbox |

The handler of a framework writes one business row through the scoped `DbContext`. All arms use EF Core, 8 KiB of text per
event, persistent messages where the outbox sends them, and the retry policy of [the guide](../../docs/guide.md) for a database
restart where the framework needs one. "The framework's own" is its inbox; CAP has none, see below.

`wolverine7` has no `library-library`: `Princz.Outbox.Inbox.Wolverine` is limited to versions below 7.0.

**Wolverine and CAP send in the producer's process**, right after the commit, and have no dispatcher of their own. So their native
arms are two processes and not three, and the session has no row "native-tuned, dispatch in the producer" for them: this library's
row of that name is compared with the plain `native-tuned`. When a fault test kills their producer, it starts one more node of the
same application, which publishes nothing and has to finish what is left in the outbox.

### What differs from the defaults: MassTransit

| Setting | `native-tuned` | library arms |
|---|---|---|
| Finding new rows | poll of 25 ms (default: 10 s) | `LISTEN/NOTIFY`, default poll as the safety net |
| Sending | `Mandatory`, so an event without a queue is an error | `BatchPublish` and `ClaimWithSave`; `Mandatory` is the default |
| Isolation level | `ReadCommitted` on both sides (default: `RepeatableRead`) | |
| Duplicates remembered | 32 days, like this library's default (default: 30 minutes) | default, 32 days |
| Cleanup | inbox: 5,000 rows each second (default: 100 every 10 s) | `CleanupInterval` 30 s, so it works within a run (default: 5 minutes) |

Two arms differ from how MassTransit is often used. Its delivery service can run inside the producer's process, where a commit
wakes it without a poll; the rows "dispatch in the producer" of the session measure that for both sides. And without
`Mandatory`, its default, RabbitMQ confirms an event that no queue takes, so `native-default` can lose events in the test
`no-route`.

### What differs from the defaults: Wolverine 6 and 7

Both versions compile the same source, `Wolverine/Program.cs`. The library arms have the settings of the table above.

| Setting | `native-tuned` |
|---|---|
| Sending | publisher confirmations with tracking (default: neither, so an event leaves the outbox when it is written to the socket) |
| Listener | `PreFetchCount(100)` and `ListenerCount(5)`, the example of Wolverine's page about listening (default: one listener) |
| Duplicates remembered | `KeepAfterMessageHandling` 32 days, like this library's default (default: 5 minutes) |
| Cleanup | `HandledMessageCleanupPollingTime` 30 s, like this library's here (default: 1 minute) |

- Version 7 brings Npgsql 11, version 6 has Npgsql 10. This library's side of `wolverine7` runs on Npgsql 11 as well.
- Wolverine 7 expects handler code that was generated at build time. Here both versions generate it when they start.
- Every native arm uses the durable outbox and the durable inbox, and a context registered with
  `AddDbContextWithWolverineIntegration`, so Wolverine's rows are part of the application's own save.
- `library-library` runs the handler inline on the listener, with `UseHandlerInbox` and a dispatch concurrency of 20: this
  library's inbox needs no copy of the message in Wolverine's own.
- `direct` sends from Wolverine's memory, and such messages are not persistent.
- Wolverine never sets `Mandatory` for an exchange, and it has no option for it there. An event that no queue takes is lost in every
  native arm. Its option `ServerlessWithOutbox` sets it for a message that goes straight to a queue, which is another topology.
- **One message at a time (C21).** Against Wolverine the sparse rate counts as a goal of its own, because there every event is
  alone. The summary says for each library arm whether it is reached, missed or undecided.

### What differs from the defaults: CAP

| Setting | `native-tuned` |
|---|---|
| Sending | `PublishConfirms` and `EnablePublishParallelSend` (default: no confirmations, and the send is part of the caller's commit) |
| Consumer | `ConsumerThreadCount` 20 with a prefetch of 100 (default: one message at a time) |
| What was left behind | a pass every 10 s over rows older than 30 s (default: every 60 s, older than 240 s), with `UseStorageLock` |
| Duplicates | a marker in the handler's transaction, kept 32 days (default: none) |
| Cleanup | `CollectorCleaningInterval` 30 s (default: 5 minutes) |

- CAP has no inbox. It delivers at least once, and its documentation leaves the protection against a second copy to the handler.
  `native-default` has none, `native-tuned` has a marker table in the handler, and `library-library` has `TryClaimInboxAsync` there.
- `direct` uses CAP's storage in memory.
- This library has no CAP format. It needs none: the two headers `cap-msg-id` and `cap-msg-name`, the exchange
  `cap.default.router` and JSON with the names of the properties as they are in C# are enough for an unchanged CAP consumer.
- CAP never sets `Mandatory`, and `PublishConfirms` turns the confirmations on without anything that waits for them.

## Commands

On Linux with Docker, Python 3.12 and the .NET 10 SDK. Everything runs in containers named `step7-*` on the ports 27432
and 27672, which the script removes at its end.

```bash
dotnet build -c Release benchmarks/Outbox.FrameworkComparison/MassTransit   # or Wolverine6, Wolverine7, Cap
cd benchmarks/Outbox.FrameworkComparison

python3 -m unittest -v test_framework_comparison   # the judgements and the proxy; no container
python3 framework_comparison.py control            # the harness must find three planted faults
python3 framework_comparison.py faults             # every fault on every arm
python3 framework_comparison.py faults --arms native-tuned,library-library --faults no-route,broker-restart
python3 framework_comparison.py faults --framework wolverine6 --arms native-tuned
python3 framework_comparison.py smoke              # 20 seconds at 20 events per second on each arm and mode; no result
python3 framework_comparison.py session --plan     # the calculated duration
python3 framework_comparison.py session            # everything; only on a quiet machine
python3 framework_comparison.py outage             # brokers down for an hour, then silent for 10 minutes; only on a quiet machine
```

Each command takes `--framework`. Results go to `~/outbox-framework-comparison/<time>-<command>[-<framework>]/` (`--results` changes
that). Each run has a folder of its own with the settings, the log and the ledger of each process, and `*.active.json`: the
settings read back from the running process. A session writes `summary.md`.

**Duration.** What a full session takes at most by calculation. Repeated void runs come on top, at most three for each run, and
so does a rate that passes once and fails when it is confirmed.
`session --plan` prints it; `--seconds`, `--sparse-seconds`, `--steady-rate` and `--outage-seconds` change it.

| Framework | Control and faults | Highest rates | Pairs | Together |
|---|---|---|---|---|
| `masstransit` | 2.0 h | 1.1 h | 4.3 h | 7.5 h |
| `wolverine6` | 1.3 h | 1.1 h | 4.3 h | 6.8 h |
| `wolverine7` | 1.3 h | 0.8 h | 2.9 h | 4.9 h |
| `cap` | 2.1 h | 1.1 h | 4.3 h | 7.6 h |

`../full-benchmark.sh` leaves out `wolverine6` unless it is named (decided on 2026-12-30).

## Fault tests

Every event carries a number, and the producer writes a ledger: begin, committed, rolled back or error. The rules:

- A confirmed commit has exactly one effect, with the content and the headers that were sent.
- A rolled back transaction has none.
- A commit whose answer was lost has none or one, and it must agree with its business row: an order without its event is a loss.

A run must prove that its fault happened at the planned point. Without that proof it is **void**, never passed. In the fault
tests each process reaches RabbitMQ through a proxy (`amqp_proxy.py`) that reads the AMQP frames, so it can hold back one kind
of frame while the connection stays open. Measured runs have no proxy.

| Fault | What happens | Proof |
|---|---|---|
| `stop-after-commit` | the producer is killed after commits whose events are not sent yet | outbox arms: rows in the outbox that were not sent; `direct`: a held back send and more business rows than sends |
| `kill-between-send-and-save` | the sender is killed after the broker had the message and before it saved that | the confirmed or already handled message is still open in the outbox at the kill |
| `broker-restart` | `docker restart` under load | another start time, and commits meanwhile |
| `lost-confirmation` | confirmations are held back for 40 s on an open connection | the held back confirmations, and how long the connection stayed open |
| `database-restart` | `docker restart` under load | another start time, and transactions of the producer that ended with an error |
| `consumer-killed-before-commit` | the consumer is killed with inserted, uncommitted effects | sessions that wait for a lock inside their transaction, and a second delivery or an unhandled row in the inbox |
| `consumer-killed-after-commit` | the consumer is killed with committed, unacknowledged effects | the same messages are delivered again |
| `no-route` | events are sent while no queue is bound; the consumer comes later | no queue exists and events left the sender |
| `long-outage` | the broker is killed for `--outage-seconds` and started again | commits during the outage |
| `producer-switched` | from the other system to this one and back while messages wait | waiting messages at both switches, and each in one outbox only |
| `rollback` | every third transaction adds and saves its event and rolls back | PostgreSQL's count of inserts into the business table and the outbox, less the rows that stayed |

`direct` must lose an event in `stop-after-commit`; if it does not, that test is void, because it then finds nothing in the other
arms either. `kill-between-send-and-save` does not apply to `direct`.

An outbox that is slow is not lossy: a run waits until nothing has moved for 150 s before a missing effect counts as lost. For
Wolverine it is 240 s and for CAP 420 s, which is longer than their defaults need to take over the messages of a process that is
gone. An inbox that still holds an unhandled message counts as work too.

A sender without confirmations, as Wolverine and CAP by default, has none to hold back. `lost-confirmation` is then void. A
framework that sends itself is cut off from the broker during `producer-switched`, so that its messages wait as well.

Not covered: the loss of one node of a cluster (the fault tests use one broker), a lost disk, and a network that drops packets
without closing the connection.

### Results of 2026-12-29 and 2026-12-30

One run for each fault and arm on a busy machine, with the versions of this folder. They say what is lost or doubled, and nothing
about speed. The two library arms (`library-native`, `library-library`) passed all 11 faults with each framework; Wolverine 7 has
only `library-native`.

| Framework | `native-default` failed | `native-tuned` failed |
|---|---|---|
| MassTransit 8 | `no-route` (lost 20 of 20) | none |
| Wolverine 6 and 7 | `no-route` (lost 20 of 20), and see the note | `no-route` (lost 20 of 20), and see the note |
| CAP 10 | `no-route` (lost 20 of 20), `long-outage` (lost 112), and one event doubled in `broker-restart`, `database-restart` and both kills of the consumer | `no-route` (lost 20 of 20) |

- **Note:** of the native arms of Wolverine only `no-route` is listed here. For CAP the table covers nine faults; the two that kill
  the sender (`stop-after-commit`, `kill-between-send-and-save`) ran earlier, and only the result of the library arms was kept.
- `library-library` of CAP failed `producer-switched` once through a fault of the harness, which was repaired, and then passed.
- `no-route` matters where a sender can start before the queues and bindings exist. RabbitMQ confirms an event that no queue takes,
  unless the sender sets `mandatory`. Whoever creates every queue first does not meet this loss.
- **Consequence:** the speed of `native-tuned` of Wolverine and CAP counts only where every queue exists before the first event. See
  [Measured runs](#measured-runs).

## Outage runs

`outage` runs MassTransit 8 and EF Core with this library on both sides (`library-library`; `--arms` changes that) on three RabbitMQ
nodes and quorum queues, at 500 events per second during and after the outage. First all three nodes are killed for an hour, then,
in a run of its own, they are paused for 10 minutes: the connections stay open and nothing answers. There is no proxy. The load goes
on until the backlog is gone and twice the good minutes have passed.

`outage.json` has both times of Q27, from the return of the brokers: `backlogSeconds`, to the last business commit of what was
committed before the return, and `normalSeconds`, to the end of the first five minutes in a row in which every 10 seconds held both
limits of 100 ms at p99. A run passes when no event is lost, doubled or dropped by the producer and both times exist. Dead letters
are counted apart. The connections have a heartbeat of 10 s.

- An event that is still a dead letter at the end counts as lost here, because nothing replays it.
- The backlog needs disk on each of the three nodes, about 15 GB for the hour (calculated, Q27), and room in PostgreSQL.
- The script keeps all events in memory while it judges them.
- The loss of one of three nodes is not in it.

## Control of the harness

`control` runs the arm `native-tuned` once unchanged and once with each planted fault in the producer: an event that is never
added, an event that is added twice, and an event of a rolled back transaction that is published anyway. The run passes when
the harness finds exactly the planted fault. A session stops when the control fails.

## Measured runs

- **Arms that count.** An arm needs every fault test passed, else it gets no speed result and the summary says why. `direct` is
  the exception: it is a reference.
- **`native-tuned` and `no-route`** (decided by the owner on 2026-12-30, before any measured run). When this arm lost events in
  `no-route`, and nothing else went wrong in any fault test, it is compared all the same. The summary then says above the rates and
  the pairs that they count only where every queue exists before the first event. Any other fault still takes the speed result, and
  so does `no-route` for every other arm. In a measured run the consumer has made its queues before the producer starts, and a run
  that loses an event fails.
- **Limits.** p99 from the schedule to the commit at most 100 ms and from the commit to the handler below 100 ms, in the run and in
  each half of it, no dropped event, no wrong effect and no backlog that outlives the run by two minutes. Below 100 events per second
  the halves are not judged.
- **Highest rate.** The grid is fixed: 100 per second and then steps of 10%. A step passes when three runs pass. The arms take
  turns, one run each. The search halves the grid, so it takes a higher rate to be harder than a lower one. One pass is
  enough to try a higher rate; the rate that becomes the result needs all three.
- **Which rows.** The search covers the arms of the main result: `native-tuned` and the library arms. `--every-row` adds `direct`,
  `native-default` and the modes below.
- **Main result.** At least 1.5 times the highest rate of `native-tuned`. A side that passes the last rate of the grid may hold
  more: it is then undecided, unless this library already has 1.5 times.
- **Pairs.** At a sparse and at a steady rate, ten rounds in alternating order. "Faster" needs nine of ten pairs and a median gain
  of 5% in the mean time from the schedule to the consumer's commit. **Only pairs in which both runs passed count,** and all ten
  must, else the cell is undecided: the mean of a run with lost, dropped or late events says nothing. So after a pair that does not
  count, the arm gets no further pair in that cell.
- **CPU time.** Producer, dispatcher and consumer together, and beside it PostgreSQL and the broker. The claim needs 30% less in
  the median of the ten pairs, and is not made when in the median pair the servers rise by more than was saved. The time is read
  when the first measured event is due and one second after the producer's last commit. A run in which a measured event ended after
  that gives no CPU figure. `cpuWindow` in `run.json` has that number and the number of warm-up events that were still under way at
  the first reading, whose rest is in the figure.
- **Void runs.** Disturbance of the host (`host_reasons` of `quiet_run.py`: CPU steal), containers of others, builds or
  tests at the same time, or missing times. A void run is repeated up to three times. All failed and void runs stay in the results
  with their reason.
- **Old rows.** Before a run each table that keeps rows gets rows whose age runs out during the run, as many per second as
  arrive, so the cleanup has its steady work. `run.json` says how many were left.
- **Modes.** The main runs keep and clean up published rows. The rows "delete at once" use `OutboxCompletion.DeleteMessage`.
  MassTransit always deletes a sent row at once.
- Measured runs use quorum queues on three RabbitMQ nodes and one `CHECKPOINT` before each run.

`run.json` also holds what the broker says about the run: which role's channels are in confirm mode, the prefetch, the queue type,
and whether the messages arrived as persistent.

## Another framework

One executable that takes the settings file (`Shared/RoleSettings.cs`), prints `ready`, `measuring` and `done`, and writes the
ledger and the consumer's times. `Shared/` has all of that, the tables `orders` and `effects`, and this library's side; the project
imports `Shared/Arms.props`. `FRAMEWORKS` in `framework_comparison.py` gets a row with the arms and the queries for the messages
that are not sent or not handled yet, and `seed_old_rows` the tables that keep rows.
