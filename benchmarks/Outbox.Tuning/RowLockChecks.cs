using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;
using Princz.Outbox.Outbox.BackgroundService;
using Princz.Outbox.Outbox.Options;
using Princz.Outbox.Outbox.Storage;

namespace Outbox.Tuning;

/// <summary>Database-backed checks for the experiment; not a broker/crash benchmark.</summary>
internal static class RowLockChecks
{
    internal static async Task<object> Run(NpgsqlDataSource source, int typeId)
    {
        var passed = new List<string>();
        var settings = new OutboxOptions { OutboxProcessorBatchSize = 2, OutboxProcessorMaxParalleism = 2, RetryIntervals = [TimeSpan.Zero] };

        async Task<Guid[]> Seed(int count)
        {
            await Program.Sql(source, "TRUNCATE outbox.outbox_messages");
            var ids = new Guid[count];
            for (var i = 0; i < count; i++)
            {
                ids[i] = Guid.NewGuid();
                await using var insert = source.CreateCommand("INSERT INTO outbox.outbox_messages (id, occurred_on_utc, type_id, content) VALUES ($1, clock_timestamp(), $2, $3)");
                insert.Parameters.AddWithValue(ids[i]);
                insert.Parameters.AddWithValue(typeId);
                insert.Parameters.Add(new NpgsqlParameter<byte[]> { NpgsqlDbType = NpgsqlDbType.Bytea, TypedValue = [(byte)i] });
                await insert.ExecuteNonQueryAsync();
            }
            return ids;
        }
        static void Require(bool condition, string description)
        {
            if (!condition) throw new InvalidOperationException("Row-lock check failed: " + description);
        }
        async Task<long> Count(string predicate) => long.Parse((await Program.Scalar(source, "SELECT count(*) FROM outbox.outbox_messages WHERE " + predicate))!);
        OutboxDispatcher Dispatcher(RowLockOutboxStore store, IOutboxPublisher publisher) => new(store, publisher, Options.Create(settings), NullLogger<OutboxDispatcher>.Instance);

        await Seed(7);
        await Program.Sql(source, """
            WITH rows AS (SELECT id, row_number() OVER (ORDER BY occurred_on_utc, id) n FROM outbox.outbox_messages)
            UPDATE outbox.outbox_messages m SET
              locked_by = CASE WHEN r.n = 5 THEN 'live-claimer' ELSE NULL END,
              leased_until = CASE WHEN r.n = 5 THEN clock_timestamp() + interval '5 minutes' ELSE NULL END,
              next_retry_at = CASE WHEN r.n = 6 THEN clock_timestamp() + interval '5 minutes' ELSE NULL END,
              failed_permanently_on_utc = CASE WHEN r.n = 7 THEN clock_timestamp() ELSE NULL END
            FROM rows r WHERE m.id = r.id
            """);
        await using (var first = new RowLockOutboxStore(source, settings))
        await using (var second = new RowLockOutboxStore(source, settings))
        {
            using var a = await first.ClaimAsync(2, "first", settings.LeaseDuration);
            using var b = await second.ClaimAsync(10, "second", settings.LeaseDuration);
            Require(a.Count == 2 && b.Count == 2 && !a.Select(m => m.Id).Intersect(b.Select(m => m.Id)).Any(), "competing transactions own disjoint eligible rows");
            await first.CompleteAsync(a.Select(m => m.Id).ToArray(), "first");
            await second.CompleteAsync(b.Select(m => m.Id).ToArray(), "second");
            await first.CommitAsync();
            await second.CommitAsync();
        }
        Require(await Count("processed_on_utc IS NOT NULL") == 4, "both competing workers commit exactly four eligible outcomes");
        Require(await Count("processed_on_utc IS NULL") == 3, "live lease, future retry and dead letter are excluded");
        passed.Add("competing-workers-and-eligibility");

        await Seed(2);
        var confirmed = new Publisher();
        await using (var store = new RowLockOutboxStore(source, settings))
        {
            var provisional = await Dispatcher(store, confirmed).DispatchAsync("rollback");
            Require(provisional.Acknowledged == 2 && confirmed.Published == 2, "publication precedes outcome commit");
            // Simulates loss after broker success but before the SQL finalization.
        }
        Require(await Count("processed_on_utc IS NOT NULL") == 0, "disposing never commits provisional successes");
        await using (var recovered = new RowLockOutboxStore(source, settings))
        {
            using var batch = await recovered.ClaimAsync(2, "recovered", settings.LeaseDuration);
            Require(batch.Count == 2, "rolled-back confirmed rows are available for at-least-once redelivery");
        }
        passed.Add("confirmed-publication-without-commit-rolls-back");

        var mixedIds = await Seed(2);
        await using (var store = new RowLockOutboxStore(source, settings))
        {
            var result = await Dispatcher(store, new Publisher(mixedIds[0])).DispatchAsync("mixed");
            Require(result.Published == 1 && result.Retried == 1, "publisher failure preserves a successful neighbour and poison outcome");
            await store.CommitAsync();
        }
        Require(await Count("processed_on_utc IS NOT NULL") == 1 && await Count("retry_count = 1 AND failed_permanently_on_utc IS NOT NULL") == 1,
            "successful and exhausted-retry outcomes commit together");
        passed.Add("mixed-success-and-poison-retry-commit");

        await Seed(1);
        await Program.Sql(source, """
            CREATE FUNCTION outbox.tuning_reject_row_lock_commit() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN RAISE EXCEPTION 'injected deferred commit failure' USING ERRCODE = '23514'; END $$;
            CREATE CONSTRAINT TRIGGER tuning_reject_row_lock_commit AFTER UPDATE ON outbox.outbox_messages
            DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION outbox.tuning_reject_row_lock_commit()
            """);
        try
        {
            var failed = false;
            await using (var store = new RowLockOutboxStore(source, settings))
            {
                await Dispatcher(store, new Publisher()).DispatchAsync("commit-failure");
                try { await store.CommitAsync(); }
                catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.CheckViolation) { failed = true; }
            }
            Require(failed && await Count("processed_on_utc IS NOT NULL") == 0, "deferred SQL failure is not an acknowledged completion");
        }
        finally
        {
            await Program.Sql(source, "DROP TRIGGER tuning_reject_row_lock_commit ON outbox.outbox_messages; DROP FUNCTION outbox.tuning_reject_row_lock_commit()");
        }
        passed.Add("deferred-commit-failure-rolls-back");

        await Seed(1);
        await using (var store = new RowLockOutboxStore(source, settings))
        {
            using var batch = await store.ClaimAsync(1, "aborted", settings.LeaseDuration);
            await store.ReleaseAsync(new[] { batch[0].Id }, "aborted");
            await using var abort = new NpgsqlCommand("SELECT 1 / 0", store.Connection, store.Transaction);
            try { await abort.ExecuteNonQueryAsync(); }
            catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.DivisionByZero) { }
            var failed = false;
            try { await store.CommitAsync(); }
            catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.InFailedSqlTransaction) { failed = true; }
            Require(failed, "an aborted release-only transaction cannot silently report COMMIT success");
        }
        passed.Add("aborted-transaction-cannot-commit-as-rollback");

        await Seed(1);
        await using (var blocker = await source.OpenConnectionAsync())
        await using (var transaction = await blocker.BeginTransactionAsync())
        {
            await using var command = new NpgsqlCommand("LOCK TABLE outbox.outbox_messages IN ACCESS EXCLUSIVE MODE", blocker, transaction);
            await command.ExecuteNonQueryAsync();
            await using var store = new RowLockOutboxStore(source, settings);
            using var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));
            var canceled = false;
            try { using var batch = await store.ClaimAsync(1, "cancel", settings.LeaseDuration, deadline.Token); }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested) { canceled = true; }
            Require(canceled, "table-lock-blocked acquisition honors query cancellation");
            await transaction.RollbackAsync();
        }
        await using (var store = new RowLockOutboxStore(source, settings))
        {
            using var batch = await store.ClaimAsync(1, "after-cancel", settings.LeaseDuration);
            Require(batch.Count == 1, "canceled acquisition leaves the row and pool usable");
        }
        passed.Add("query-cancellation-releases-transaction-and-connection");

        await Seed(1);
        var staleCommitFailed = false;
        await using (var lost = new RowLockOutboxStore(source, settings))
        {
            await Dispatcher(lost, new Publisher()).DispatchAsync("lost-session");
            await using var terminate = source.CreateCommand("SELECT pg_terminate_backend($1, 5000)");
            terminate.Parameters.AddWithValue(lost.Connection.ProcessID);
            Require((bool)(await terminate.ExecuteScalarAsync())!, "PostgreSQL terminated the original owning session");
            try { await lost.CommitAsync(); }
            catch (NpgsqlException) { staleCommitFailed = true; }
            catch (InvalidOperationException ex) when (ex.Message.Contains("connection", StringComparison.OrdinalIgnoreCase)
                || ex.Message.Contains("transaction", StringComparison.OrdinalIgnoreCase)) { staleCommitFailed = true; }
        }
        Require(staleCommitFailed && await Count("processed_on_utc IS NOT NULL") == 0,
            "terminated original session cannot acknowledge buffered successful publications");
        await using (var replacement = new RowLockOutboxStore(source, settings))
        {
            var recovered = await Dispatcher(replacement, new Publisher()).DispatchAsync("replacement-session");
            Require(recovered.Acquired == 1 && recovered.Acknowledged == 1, "replacement session reacquires the original pending row");
            await replacement.CommitAsync();
        }
        Require(await Count("processed_on_utc IS NOT NULL") == 1, "only the replacement session commits completion");
        passed.Add("terminated-session-cannot-acknowledge-and-replacement-recovers");

        await Program.Sql(source, "TRUNCATE outbox.outbox_messages");
        await using (var empty = new RowLockOutboxStore(source, settings))
        {
            Require((await Dispatcher(empty, new Publisher()).DispatchAsync("empty")).Acquired == 0, "empty acquisition returns no work");
            await empty.CommitAsync();
        }
        passed.Add("empty-batch-closes-transaction");
        return new { Passed = passed.Count, Checks = passed, Guarantees = "SQL ownership/outcome checks with a deterministic publisher; real RabbitMQ is exercised by measured row-lock cases.",
            Limitations = "Does not simulate process power loss, network partitions, uncertain COMMIT replies or PostgreSQL failover." };
    }

    private sealed class Publisher(Guid? failing = null) : IOutboxPublisher
    {
        private int _published;
        internal int Published => _published;
        public ValueTask PublishAsync(OutboxLeasedMessage message, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            if (message.Id == failing) throw new InvalidOperationException("injected poison publish failure");
            Interlocked.Increment(ref _published);
            return ValueTask.CompletedTask;
        }
    }
}
