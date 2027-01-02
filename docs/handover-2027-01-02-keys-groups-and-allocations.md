# Messaging handover, 2027-01-02

For whoever continues the messaging library. It says what is on `main`, what lies on six unfinished branches, what is wrong or unchecked there, and what comes next. All work that existed at the handover is pushed.

## 1. Start here

- `main` is `b16a2e5f`. PRs 126 to 132 are merged. No code pull request is open.
- **Nothing on a `wip/` branch is ready to merge.** Each one builds on `main` and its own tests pass (section 2), but none had a review of its last state, and the full suite did not run on any of them.
- The order that loses the least: keys, then the three performance branches, then group handlers, then the tasks of the audit.

| Read | For |
|---|---|
| [One message at a time for each key](design/2027-01-02-one-message-at-a-time-per-key.md) and its [build plan](design/2027-01-02-one-message-at-a-time-per-key-build-plan.md) | The keys |
| [Group handlers](design/2027-01-02-group-handlers.md) and [what the review changes in them](design/2027-01-02-group-handlers-review-answers.md) | The groups. The second page wins where they differ |
| [What to build next](design/2027-01-02-audit-tasks/task-list.md), with seven pages of notes beside it | 20 tasks after the running work, with six decisions |
| [Implementation plan](design/2027-01-01-messaging-next-implementation-plan.md) | The plan and its milestones |
| [Performance guide](performance/messaging-performance-guide-2026-12-31.md) | Every performance item and its state |

```bash
git fetch origin
```

```bash
git switch -c my-keys origin/wip/handle-by-key
```

## 2. The branches

All stand on `b16a2e5f`. "Tests" is the run on exactly the pushed commit, in Release, with PostgreSQL 17.11, RabbitMQ 4.4 and Npgsql 10.0.3.

| Branch | Commit | What | Tests, one table / Split |
|---|---|---|---|
| `wip/handle-by-key` | `8b197f65` | `IHandleByKey<T, TKey>`: receiver and PostgreSQL lock | 354 of 354, and `MessagingKeyTests` 29 of 29 / the same |
| `wip/claim-size` | `d47abea3` | A claim that does not fit in one array | 317 of 317 / 317 of 317 |
| `wip/producer-allocations` | `ce35cdbf` | Fewer bytes to store, schedule and cancel | 385 of 385 / 385 of 385 |
| `wip/receive-allocations` | `538203db` | Fewer bytes to receive | 316 of 316 / 316 of 316 |
| `wip/late-calls-prototype` | `3bbb59f9` | Shows a fault of today's library, five ways out, two API shapes. **Never merge** | Builds; not run after the move onto `main` |
| `wip/pack-rehearsal` | `15b7f5f7` | The messaging packages as NuGet packages | Builds; not packed after the move onto `main` |

The filters took the classes that each branch touches: receiver, session, groups, transactions and host for the keys; the writers, headers, queue and schedule for the producer; the claim, drain and dispatcher for the claim size; receiver, groups, transactions and the builder for receiving.

This document is on a seventh, `claude/eloquent-wozniak-95cxkv`.

### 2.1 `wip/handle-by-key`

Three commits: the interface with its checks, the receiver, the PostgreSQL lock. They must be merged together, because the remarks of the interface promise the lock.

How it works: `KeysInWork` lets one delivery of a key through, and the others wait there and come back through the buffer. The key is freed in `ReturnBody`. `IHandleInTransaction<T>` also takes `pg_advisory_xact_lock(consumer, key)` in the round trip of its marker, **before** the marker.

Open, in this order:

1. **Two planted mistakes that no test found.** A test for each comes first.
   - In `RabbitMqReceiver`, the end drains the buffer before `Keys.DropWaiting()` and not after it. `Keys_AreNever…` passes with that order. Either a test shows what goes wrong, or the order does not matter and the comment says so.
   - In `NpgsqlTransactionClaim`, the batch is kept after an error while it waited for the key. `ClaimThatEndsWhileItWaitsForTheKey_…` was written for this. It was never run against the mistake.
2. Both halves were built apart and joined by the last commit. It applied without a conflict, but nobody has read the two together. Look at `HandlerEndpoints`, where the key and the shared `KeyWaitLog` meet.
3. Task 4 of the build plan: two hosts through RabbitMQ with one stopped in the middle, the allocation gate with a key, the guide, the release notes, both layouts, Npgsql 11.
4. The gate "at most 10 B more" cannot be decided with `WarmAllocation.MeasureAsync`. It returns the first round below its limit, which can be code that is not optimized yet.
5. Two reviews by somebody who did not build it: one tries to lose a message or to handle a key twice, one checks the promises, the cost and the size.

One sentence is missing in the design: the first decode of a message with a key runs under the receiver's turn and outside the time limit of the handler.

### 2.2 `wip/claim-size`

The first commit lets a claim above 2 GiB take fewer rows instead of failing for ever. A review found three faults in it, and the second commit repairs them:

- Large rows of unknown types at the head were claimed again and again. A claim that was cut short now counts as a full read.
- The guide gave a wrong limit. The second read needs about 145 MB/s from PostgreSQL within the default `BatchReadTimeout` of 30 s.
- Nothing said that a claim was cut. The store now logs it once.

Before the move onto `main`, 1,680 tests passed in each layout. The claim takes 696 B as before; the state machine of a dispatch grew from 400 to 424 B.

Open: somebody tries to refute the repair. Two planted mistakes of the repair were prepared and never run, both in `OutboxPipeline` and `OutboxDispatcher`: a cut batch counts as a partial one, and a cut batch without progress does not stop the fan-out. A real claim above 2 GiB never ran; the tests use a limit of 4 KB.

### 2.3 `wip/producer-allocations`

A pooled writer uses its commands for one message, a schedule and a cancel again. MEASURED, bytes for each call when warm:

| Call | Before | Now |
|---|---:|---:|
| `IOutbox` insert of one message | 1,376 | 816, of which Npgsql alone takes 792 |
| Move of 500 messages | 8,840 | 816 |
| Schedule in a recorded group | 2,384 | 232 |
| Cancel in a recorded group | 456 | 0 |

One message now has a plain `INSERT` in place of the array statement.

Open:

1. **Remove the last commit**, `ce35cdbf`. It is the probe, `ProducerProbe.cs`.
2. Check the thread's own copies with care: `OutboxPublishOptions` and `OutboxMetadata` keep the last queue for each thread. The claim is that nothing can change them.
3. `OutboxHeaders` skips the exact size when an upper bound of 6 bytes for each character fits. Try values that are not text.
4. A message with a header of 12 KB still costs 122,032 B. Nobody has looked at it.
5. Performance guide and release notes, then a review.

### 2.4 `wip/receive-allocations`

The async methods of a group, its batch and the transaction of a handler use `SharedPoolValueTaskMethodBuilder`. The pool of the runtime keeps one object for each thread, and these methods often end on another thread. MEASURED, bytes for each message without its decoding, median of three rounds:

| Case | Before | Now |
|---|---:|---:|
| `IHandle<T>`, alone | 2,275 | 1,998 |
| `IHandle<T>`, groups of 16 | 1,099 | 1,071 |
| `IHandle<T>` from a scope, alone | 2,609 | 2,329 |
| `IHandle<T>` from a scope, groups of 16 | 1,139 | 1,121 |
| `IHandleInTransaction<T>`, alone | 4,507 | 4,270 |
| `IHandle<T>`, alone, with a tracing listener | 3,320 | 3,046 |

Open: lower the limits of the `WarmReceiver_Stays…` tests and run them alone three times; the performance guide and the release notes; a review. The review looks first at whether an object can come back to the pool twice. A trial merge with the keys has one conflict, in `NpgsqlTransactionClaim.cs`. The claim and the producer branch merge with the keys without one.

### 2.5 `wip/late-calls-prototype`

**A fault of today's library.** A handler that records from two threads at a time, or returns before its call ends, can lose statements without an error, and can store an event of one message under another. It breaks a documented rule, but the rule is not enforced. The figures, five ways out and a proposal that should allocate nothing are in section 3 of [the answers to the review](design/2027-01-02-group-handlers-review-answers.md). It can be fixed for `IHandle<T>` now.

### 2.6 `wip/pack-rehearsal`

The metadata and the exact versions of sibling packages now cover `Princz.Messaging.*`. A rehearsal packed the files; nothing was published. Still missing before a release:

- `Description`, `PackageTags`, licence and README in the three messaging projects, and `IsPackable=false` has to go.
- `expected=16` in `ci/pack.sh:35`, and the number in `ci/pack-release.sh:34` and `:64`.
- The word "sixteen" in `publish-nuget.yml:4`, `EGM.md:9` and `docs/guide.md:7` and `:34`.
- Wrong text about NU1608 in `Princz.Outbox.Persistence.Npgsql/EGM.md:59-60` and `docs/performance/release-notes.md:1594`.

## 3. Next steps

1. Keys: section 2.1, then a pull request.
2. Beside it: the three performance branches, each as its own pull request. Receive last, because it shares files with the keys.
3. The late calls of `IHandle<T>`: section 2.5, a small pull request.
4. Group handlers: first correct the design with the answers, then get decision 1 below, then build. They need the keys.
5. T1 of the task list can start at once and touches none of the files above. Its first fix is one line: `database.CloseConnection();` in `EnlistedContext.End()` in `Princz.Messaging.EntityFrameworkCore/DbContextEnlistment.cs`, between `UseTransaction(null)` and `SetDbConnection(null, …)`. T2, T3 and T4 are free as well.

For each finished topic the owner wants a pull request of its own on a new branch, and a review guide that another reader can use without asking: what changed, how it was checked, where it is weak, and questions worth asking.

## 4. Decisions

**Made by the owner, not to be asked again:**

- The interface is `IHandleByKey<T, TKey>`.
- A handler that was left behind frees its key when its message is given back.
- The PostgreSQL lock for several instances is in the first version.
- One instance and several instances are both supported, and the documents say where they differ.
- `IHandleGroup<T>` is built after the keys, with `Fail`. Filters on it refuse the start. An event that belongs to no single message has no correlation id.

**Open:**

1. The shape of the group handler: with `MessageContext`, or everything on the group. Section 5 of the answers to the review.
2. Which .NET 11 and EF Core 11 applications are supported.
3. What may change on a RabbitMQ queue after it was created.
4. What the code of a saga may do, and what happens without a saga.
5. How an answer comes back to the one who asked.
6. SQL Server, now or not.
7. Dekaf or Confluent.Kafka for receiving.
8. Whether the messaging packages are released before milestone M2.
9. Whether a version check that fails three times counts as an attempt.
10. Whether a message links to a trace that is not sampled.

Decisions 2 to 7 are written out with options and a recommendation in section 7 of the [task list](design/2027-01-02-audit-tasks/task-list.md). One point of task T8 is open there: a bad message alone in its queue is tried every 30 seconds without end.

## 5. Rules for the work

- Merging, publishing a package and deleting a branch each need the owner's yes for that one action.
- Repository texts describe the change: what, why, and what was really checked. They do not credit who or what wrote them.
- A question to the owner gives the operation, the assumptions, every option with its costs and figures, and the recommendation last.
- Bytes and counts hold on any machine. Times from a shared machine are leads and decide nothing. A decision rule is written down before the run and then applied as written.
- Tests and harnesses create and drop databases. Use only a disposable server.
- A branch's commits carry the author of the machine that made them. Check the author when a pull request is squashed.

Build and test:

```bash
dotnet build Princz.Outbox.Test -c Release
```

```bash
dotnet test Princz.Outbox.Test -c Release --no-build --filter "FullyQualifiedName~MessagingKeyTests"
```

The second layout:

```bash
OUTBOX_TEST_LAYOUT=Split OUTBOX_TEST_SCHEMA=orders dotnet test Princz.Outbox.Test -c Release --no-build --filter "FullyQualifiedName~MessagingKeyTests"
```

`OUTBOX_TEST_POSTGRES_IMAGE=postgres:18-alpine` chooses PostgreSQL 18. CI has seven jobs for a pull request and takes about 50 minutes.

## 6. Known traps

- Look for planted mistakes before a commit. Search for `KEYS_FAULT`, `LATE_MODE` and `Environment.GetEnvironmentVariable` in the library projects.
- Two stores that purge at once may both count the same dropped partition. The test allows that since `7d82f2e3`; it is not a double deletion.
- `WarmAllocation.MeasureAsync` is good for a limit and useless for a comparison.
- A planted mistake that no test finds says more than a test that passes. Every new test of these branches should be seen to fail once.

## 7. Old branches

Their work is merged or was replaced. They can go when the owner agrees: `perf/messaging-allocations`, `docs/keys-and-groups-design`, `wip/messaging-faulted`, `wip/messaging-handover`, `wip/messaging-send`, `wip/schedule-own-sql-error`, `test/messaging-recovery-2027-01-02`, `feat/messaging-filters`, `feat/messaging-send-and-faulted`, `fix/messaging-review-and-memory-2027-01-01`, `claude/messaging-library-design-da89a4`.

## 8. Not checked

- The full suite on any `wip/` branch, PostgreSQL 18, Npgsql 11 and a Debug build.
- The branches merged together, except for conflicts in the text with the keys.
- Any time, on any branch.
