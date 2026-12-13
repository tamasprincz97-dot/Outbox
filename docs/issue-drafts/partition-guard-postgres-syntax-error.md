# Partition guard fails with a Postgres syntax error (42601) when another instance drops the partition meanwhile

**Status: fixed** on branch `ccr-695e1db2-i5wajc` (PR #40) with the suggested fix below and tests 1 and 2 of the
acceptance criteria (`PartitionGuard_Of...` in `OutboxPartitioningTests`). Test 3: `TwoStoresPurgingAtOnce` passed
40 of 40 looped runs (80 executions) after the fix.

## Summary

`outbox.partition_guard` builds its query with `format('... FROM %1$s ...', part)`, where `part` is a `regclass`.
When the partition is dropped after the `regclass` value was resolved but before `format` runs, PostgreSQL prints the
`regclass` as its bare OID (for example `16392`). The dynamic SQL becomes `SELECT 1 FROM 16392 WHERE ...` and fails with
SQLSTATE 42601, `syntax error at or near "16392"`. `GuardAsync` tolerates the two errors a concurrent drop was expected
to raise (42P01 and the XX000 "could not open relation" form) but not this one, so the exception ends the whole
`PurgeAsync` call.

The drop that causes it comes from a second instance running partition maintenance at the same time.
`OutboxPartitioningTests.TwoStoresPurgingAtOnce_DropEveryEligiblePartitionOnce_AndLeaveNothingPending` does exactly
that, and it has failed this way twice on 2026-12-09.

The mechanism is confirmed by hand against `postgres:17.11-alpine` with the shipped function body, and the test failed
again the same way in 1 of 40 filtered runs on the same VM (see Reproduction).

## Where it was seen

- Date: 2026-12-09.
- Environment: the shared cloud VM used for the .NET 11 runtime-async work (noisy; other jobs run on it), Docker with
  Testcontainers.
- Build: `Princz.Outbox.Test`, net10.0, Release, out-of-tree `--artifacts-path`.
- Database: `postgres:17.11-alpine` (`Princz.Outbox.Test/TestUtils/PostgreSql/DbInDocker.cs:19`).
- Run context: a full `Princz.Outbox.Test` run (1,631 of 1,639 passed) on the PR #40 branch (into `perf/net11-runtime-async`).
  The other seven failures were unrelated (NATS image pull, schema-script path, one allocation budget). The test passed
  when rerun alone.
- Recorded in `docs/performance/protopromise-adoption-candidates-2026-12-09.md` (section 3 "Builds" and open question 5).

## Observed error

**CI, 2026-12-09:** GitHub Actions `tests (Split)` on PR #40 at c6de4e4 (a docs-only commit; job 148657289957, run
48402933351) failed 1 of 1,661 tests with `Npgsql.PostgresException : 42601: syntax error at or near "21954"`. It had
the same stack as below: `GuardAsync` line 547, `MaintainAsync` line 397, `NpgsqlOutboxStore.PurgeAsync` line 334, test
line 861. So it also happens on a clean CI runner, not only on the shared VM.

The full message of the first failure was not kept. What was recorded: "a Postgres syntax error near a number in
`OutboxPartitioning.GuardAsync`". The same failure came back in a repeated run on 2026-12-09 (run 34 of 40, Split layout):

```text
Failed Princz.Outbox.Test.TestCases.OutboxPartitioningTests.TwoStoresPurgingAtOnce_DropEveryEligiblePartitionOnce_AndLeaveNothingPending(layout: Split) [587 ms]
  Error Message:
   Npgsql.PostgresException : 42601: syntax error at or near "16855"
  Stack Trace:
   at Npgsql.Internal.NpgsqlConnector.ReadMessageLong(...)
   ...
   at Npgsql.NpgsqlCommand.ExecuteScalar(Boolean async, CancellationToken cancellationToken)
   at Princz.Outbox.Persistence.Npgsql.OutboxPartitioning.GuardAsync(NpgsqlConnection connection, String partition, DateTime processedBefore, DateTime failedBefore, CancellationToken ct) in /home/user/Outbox/Princz.Outbox.Persistence.Npgsql/Outbox/Storage/OutboxPartitioning.cs:line 547
   at Princz.Outbox.Persistence.Npgsql.OutboxPartitioning.MaintainAsync(NpgsqlConnection connection, OutboxLayoutSql sql, OutboxPartitioning p, DateTime now, DateTime processedBefore, DateTime failedBefore, ILogger logger, CancellationToken ct) in /home/user/Outbox/Princz.Outbox.Persistence.Npgsql/Outbox/Storage/OutboxPartitioning.cs:line 397
   at Princz.Outbox.Persistence.Npgsql.NpgsqlOutboxStore.PurgeAsync(DateTime processedBefore, DateTime failedBefore, DateTime inboxBefore, Int32 batchSize, CancellationToken ct) in /home/user/Outbox/Princz.Outbox.Persistence.Npgsql/Outbox/Storage/NpgsqlOutboxStore.cs:line 334
   ...
   at Princz.Outbox.Test.TestCases.OutboxPartitioningTests.TwoStoresPurgingAtOnce_DropEveryEligiblePartitionOnce_AndLeaveNothingPending(OutboxStorageLayout layout) in /home/user/Outbox/Princz.Outbox.Test/TestCases/OutboxPartitioningTests.cs:line 861
```

`16855` is an OID: the number Postgres prints for a `regclass` whose table no longer exists. The test run did not log
the server-side query text; the same error reproduced by hand with the shipped `outbox.partition_guard` body shows it
(verbose output):

```text
ERROR:  42601: syntax error at or near "16395"
LINE 1: SELECT EXISTS (SELECT 1 FROM 16395 WHERE processed_on_utc IS...
                                     ^
QUERY:  SELECT EXISTS (SELECT 1 FROM 16395 WHERE processed_on_utc IS NULL AND failed_permanently_on_utc IS NULL AND next_retry_at IS NULL)
        OR EXISTS (SELECT 1 FROM 16395 WHERE processed_on_utc IS NULL AND failed_permanently_on_utc IS NULL AND next_retry_at IS NOT NULL)
        OR EXISTS (SELECT 1 FROM 16395 WHERE processed_on_utc >= $1)
        OR EXISTS (SELECT 1 FROM 16395 WHERE failed_permanently_on_utc >= $2)
CONTEXT:  PL/pgSQL function outbox.partition_guard(regclass,timestamp with time zone,timestamp with time zone) line 4 at EXECUTE
LOCATION:  scanner_yyerror, scan.l:1244
```

In .NET this surfaces as `Npgsql.PostgresException` with `SqlState = "42601"` from `GuardAsync`, through
`MaintainAsync`, out of `NpgsqlOutboxStore.PurgeAsync`. In the test it fails the `Task.WhenAll` of the two purges.

## Reproduction attempts and results

1. **Mechanism, deterministic (reproduced).** In a scratch `postgres:17.11-alpine` container: create
   `outbox.partition_guard` exactly as in `FunctionsSql`, create `outbox.outbox_messages_p20261209100000`, keep its OID,
   drop it, then call `SELECT outbox.partition_guard(<oid>::oid::regclass, now(), now())`. Result: 42601 as above.
   `SELECT format('SELECT 1 FROM %1$s', <dropped oid>::oid::regclass)` returns `SELECT 1 FROM 16387`.

2. **Two-session race (reproduced, 1 of 1).** Session A runs
   `SELECT outbox.partition_guard(s.r, now(), now()) FROM (SELECT 'outbox.outbox_messages_p20261209110000'::regclass r, pg_sleep(3)) s;`
   Session B runs `DROP TABLE outbox.outbox_messages_p20261209110000` one second later. Session A fails with the 42601
   shown above. So a drop committed by another session between the `::regclass` cast and the `format` call is enough;
   session A takes no lock on the partition in that window, and nothing makes it re-check that the relation still exists.
   The `pg_sleep` only widens a window that exists in the real call too.

3. **The test, repeated (reproduced, 1 failure in 80 executions).** After `docker-up`, built once
   (`dotnet build Princz.Outbox.Test -c Release`, net10.0), then:
   - 40 runs of `dotnet test --no-build --filter "FullyQualifiedName~TwoStoresPurgingAtOnce"` (two cases each,
     SingleTable and Split, so 80 executions): **1 failure**, run 34, Split layout, the 42601 shown above. 39 runs passed.
   - 10 runs of the whole `OutboxPartitioningTests` class (`--filter "FullyQualifiedName~OutboxPartitioningTests"`):
     all passed.
   One failure in 80 executions is a single sample, not a rate; it shows the race is real and rare. The first failure was in a full
   suite run, under more load.

## Analysis

### Code path

All in `Princz.Outbox.Persistence.Npgsql/Outbox/Storage/OutboxPartitioning.cs` unless noted.

1. `OutboxCleanupService.ExecuteAsync` -> `CleanupAsync` -> `IOutboxRetention.PurgeAsync`
   (`Princz.Outbox/Outbox/Cleanup/OutboxCleanupService.cs:33`, `:44`).
2. `NpgsqlOutboxStore.PurgeAsync` -> `OutboxPartitioning.MaintainAsync`
   (`Princz.Outbox.Persistence.Npgsql/Outbox/Storage/NpgsqlOutboxStore.cs:334`).
3. `MaintainAsync` reads the partition list once (`ListAsync`, lines 349-355), then for each expired attached guard
   partition calls `GuardAsync` (line 397). That call runs in autocommit, outside `InPrologueAsync`, so it holds neither
   the advisory lock (`PartitionLockKey`) nor any table lock.
4. `GuardAsync` (lines 532-556) runs `SELECT outbox.partition_guard($1::regclass, $2, $3)` with the partition name as a
   text parameter (line 535). The cast resolves the name to an OID once.
5. `outbox.partition_guard` (lines 134-145) does
   `EXECUTE format($q$SELECT EXISTS (SELECT 1 FROM %1$s ...)$q$, part)` (lines 138-141). `%s` of a `regclass` calls
   `regclassout`, which prints the qualified name while the relation exists and the bare OID once it is gone.
6. Meanwhile the other instance, which has the advisory lock, runs `FinishAsync` -> `outbox.finish_partition`, which
   drops the detached partition with `DROP TABLE` (lines 182-183).
7. `GuardAsync` catches `42P01` and `XX000` "could not open relation..." (lines 551-552), the errors a drop raises when it
   lands after `format` (at `EXECUTE` parse or open). It does not catch 42601, so the exception propagates. `Tolerated`
   (lines 658-664) does not list 42601 either, and it is not on this path anyway.

The code already knows about this `regclass` behaviour in one place: `ListAsync` skips rows whose name "printed as an
oid" because the table was "dropped meanwhile" (line 474). `partition_guard` has the same exposure and no such guard.

### Suspected causes, ranked

1. **`regclass` printed as an OID after a concurrent drop (confirmed mechanism, very likely the cause).** Matches every
   recorded detail: a syntax error, "near a number" (an OID), in `GuardAsync`, only in the two-store test, rare and gone on
   rerun. The window is small (between the cast in step 4 and `format` in step 5), which fits a rare failure that a busy
   VM makes more likely. The first call of `partition_guard` on a new connection also compiles the PL/pgSQL function
   inside that window, which widens it.
2. **Other string-built SQL in maintenance (checked, ruled out).** `DetachAsync` (line 566), the FINALIZE statements
   (lines 376, 386) and `LOCK TABLE ONLY` (line 631) interpolate table names and a 14-digit suffix, but the suffix is
   validated as exactly 14 digits (line 474) and sits after `_p`, so it never stands alone as a token.
   `pg_try_advisory_xact_lock({PartitionLockKey})` (line 621) formats a positive `long` constant; it cannot be negative
   or culture-formatted with separators. `EnableSql` formats numbers with `CultureInfo.InvariantCulture`
   (lines 235-236) and is not on the purge path. `create_partitions` and `attach_standalone` use `%L` for bounds and run
   under the advisory lock. `finish_partition` also formats `regclass` values with `%s` (lines 182, 156), but under the
   advisory lock and `LOCK TABLE ONLY` on the parents, so no other instance can drop them meanwhile.
3. **Shared command or batch across stores (ruled out).** Each store opens its own connection and every step creates its
   own `NpgsqlCommand`; nothing is shared between the two stores in the test.

## Impact

- Production: yes, with two or more instances running cleanup (`AddOutboxCleanupService`) against the same partitioned
  database. It needs one instance's guard check to overlap another instance's drop of the same partition, which happens
  only when both reach the same expired partition in the same cycle. Rare, but instances started together (for example
  by one deploy) run cleanup at about the same times, so it should be expected now and then.
- Effect: the failing instance's `PurgeAsync` throws. `OutboxCleanupService` logs it as a cleanup failure
  (`OutboxCleanupService.cs:35`) and tries again next interval. For that cycle, the instance skips the rest of partition
  maintenance and the row purges (processed, failed, inbox). The other instance has done the drop, so no partition is
  left half-done, and the next cycle recovers. No data loss and no lost messages.
- Cost: a spurious error log that looks like a SQL bug, and one skipped cleanup cycle on one instance. An alert on
  cleanup errors would fire.
- Single-instance deployments are not affected: only maintenance drops partitions, and one instance does not race itself.

## Suggested fix

Make `outbox.partition_guard` build its query from the relation's name, not its `regclass` text, and report a missing
relation as 42P01, which `GuardAsync` already treats as "dropped meanwhile":

```sql
CREATE OR REPLACE FUNCTION outbox.partition_guard(part regclass, processed_before timestamptz, failed_before timestamptz)
RETURNS boolean LANGUAGE plpgsql STABLE AS $fn$
DECLARE v_live boolean; v_name text;
BEGIN
    -- A regclass whose table was dropped meanwhile prints as its bare OID, which would make the query below a syntax error.
    SELECT format('%I.%I', n.nspname, c.relname) INTO v_name
    FROM pg_catalog.pg_class c JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
    WHERE c.oid = part;
    IF v_name IS NULL THEN
        RAISE EXCEPTION 'outbox: relation with OID % does not exist', part::oid USING ERRCODE = '42P01';
    END IF;
    EXECUTE format($q$SELECT EXISTS (... FROM %1$s ...) ...$q$, v_name)
    INTO v_live USING processed_before, failed_before;
    RETURN NOT v_live;
END
$fn$;
```

A drop that lands after the name lookup then fails `EXECUTE` with 42P01 "relation ... does not exist", which is also
caught. Every outcome of the race becomes `false` ("not safe to drop now"), and the next cycle settles the partition.
`FunctionsSql` is applied with `CREATE OR REPLACE`, so the change reaches existing databases the next time it is run;
the release notes should say to rerun it.

Rejected alternatives:
- Catching 42601 in `GuardAsync`: it would hide real SQL bugs.
- Running the guard under the advisory lock: it serialises a heap scan per candidate across instances for a rare race.
- Passing the name as `text` and formatting with `%I`: works, but changes the function's signature; a new overload
  would leave the old one in place on upgraded databases.

## Acceptance criteria and tests to add

1. A deterministic test in `OutboxPartitioningTests`, both layouts: create a standalone table named like a partition,
   read its OID, drop it, then run `SELECT outbox.partition_guard(<oid>::oid::regclass, now(), now())`. Today this
   fails with 42601; after the fix it raises 42P01. If `GuardAsync` gets an internal seam, assert it returns `false`.
2. A test that the guard still works on a live partition: empty -> `true`; one unprocessed row -> `false`.
3. `TwoStoresPurgingAtOnce` keeps passing; run it in a loop (for example 200 iterations, or with three or four stores
   instead of two) as a one-off check, not in CI.
4. No other `format(... %s ...)` of a `regclass` runs outside the advisory lock. (Today only `partition_guard` does;
   `finish_partition` and `attach_standalone` hold the lock.)
