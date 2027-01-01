# Handover: messaging, 2027-01-01

Start here to continue the work on `Princz.Messaging`. This page is only on the branch `wip/schedule-own-sql-error`; do not merge it.

## State

| What | Where | State |
|---|---|---|
| `Send` and `Faulted<T>` with the fixes of findings 1 to 4 | [PR 126](https://github.com/tamasprincz97-dot/Outbox/pull/126), `feat/messaging-send-and-faulted` at `1dc8dc71`, into `main` | Open. At 20:50 UTC: `pack` and both `postgres-18` jobs passed; both `tests` jobs, `npgsql-11` and `masstransit-floor` still ran |
| Design of `Faulted<T>`, and the findings with their fixes | [PR 127](https://github.com/tamasprincz97-dot/Outbox/pull/127), `claude/eloquent-wozniak-95cxkv` at `16c29c80`, into the branch of PR 126 | Open, can be merged, documents only |
| Fix from the review of PR 125 | `063d91a8` on this branch, made on top of PR 126 | No pull request yet |

Merging is the owner's decision.

## Steps, in order

1. Wait for the CI of PR 126. If a job is red, find the cause; never skip a test. `ArrayWriter_CommitOnAnotherConnection_AllocatesNoMoreThanOnTheSame`
   is known to be unstable on `main` too: its way of measuring needs the repair, not its limit.
2. Two statements in the description of PR 126 are out of date: that a replayed message is returned uncounted (it is a dead letter at once now), and "0 warnings"
   (a clean build of the test project gave 649 warnings and 0 errors).
3. The owner merges PR 127 into the branch of PR 126, and then PR 126 into `main`.
4. Give the fix its own pull request (decided by the owner), from the new `main`, without this page:

   ```bash
   git fetch origin main wip/schedule-own-sql-error
   git switch -c fix/schedule-own-sql-error origin/main
   git cherry-pick 063d91a8
   ```

5. When PR 126 is in `main` and the owner agrees, delete `wip/messaging-send`, `wip/messaging-faulted` and `wip/messaging-handover`.

## The fix `063d91a8`

A handler of `IHandleInTransaction<T>` caught its own SQL error and then called `ScheduleAsync` or `CancelScheduledAsync`. These got `25P02`
(the transaction is aborted). `GroupProcessor.Decide` takes class 25 for a fault of the deployment, so the message went back uncounted, without a limit, and
never became a dead letter. `TransactionContext.WatchAsync` no longer remembers a `25P02`, and so no longer replaces an earlier real error with it.

The test `ScheduleAfterAnSqlErrorThatTheHandlerCaught_IsAFailureOfTheMessage` failed before the change in both of its cases. Checked after it:
`TransactionHandlerTests` in both layouts (49 of 49 each), `ScheduledMessagesTests` and the recovery test `EachMessageTwice_OnTwoHosts_HasItsEffectsOnce`
(52 of 52). Not run: the rest of the suite, PostgreSQL 18, Npgsql 11.

**Still open:** a handler gets a real deployment fault from `ScheduleAsync`, rolls back to a savepoint, and then catches an SQL error of its own. The
remembered fault still makes that message go back uncounted.

## The other findings of the review of PR 125

| Finding | Result |
|---|---|
| `docs/monitoring.md` did not cover scheduled messages; `inbox.message_age_at_handler` includes the planned wait | Documented in `063d91a8` |
| Rights and the extra connection of the schedule service | Documented in `063d91a8` |
| A recovery test did not release its handlers when its wait failed | Fixed in `063d91a8` |
| `CreateMove` makes up to 500 ids to move one message | True, about 8 KB for each move. Measure before a change |
| `context.Schedule` allocates a command, nine parameters and a copy of the body | Not measured. Measure against the gates of 2,400 B and 1,300 B |
| No test of scheduling with a partitioned outbox | Missing, worth adding |
| `Task.Delay` can overflow | Left: it needs a `RetryPollInterval` of about 49.7 days with a part of a millisecond |
| The wait starts again at 20 ms after a move into a full outbox | Left: it saves a few small queries a second |
| `Inbox/EGM.md` does not describe the schedule methods of `NpgsqlRecordedBatch` | Not checked |
| `ScheduleAsync` for EF Core and `IStandaloneOutbox`; a poll setting of its own | The owner decides before the first package |

## Work that does not conflict

- **From `main`:** repair the measuring of the unstable allocation test; a guide for the change from MassTransit; a design for sagas; preparing the packages, without
  publishing them.
- **From the branch of PR 126, in new test files only:** the missing tests of `Faulted<T>`, listed on the findings page of PR 127.
- **After PR 126:** recurring messages (the owner first chooses cron or intervals), and an in-memory test harness.
- **One at a time, not beside each other:** filters, order by key, group handlers. They change the same files.

## Rules and commands

- Commit messages, pull requests and documents say what changed, why and what was checked. They name no tool and no author other than the owner.
- Tests need Docker and create, truncate and drop tables: never point them at a database whose data matters.
- Default layout, and then the Split layout:

  ```bash
  dotnet test Princz.Outbox.Test -c Release --filter "FullyQualifiedName~TransactionHandlerTests"
  ```

  ```bash
  OUTBOX_TEST_LAYOUT=Split OUTBOX_TEST_SCHEMA=orders dotnet test Princz.Outbox.Test -c Release --filter "FullyQualifiedName~TransactionHandlerTests"
  ```

- Other versions: `OUTBOX_TEST_POSTGRES_IMAGE=postgres:18-alpine`, `OUTBOX_TEST_RABBITMQ_IMAGE=rabbitmq:4.3-alpine`, and `bash ci/test-npgsql-11.sh "<filter>"`.
- Allocation figures count on any machine. Times from a shared machine are only a lead.
