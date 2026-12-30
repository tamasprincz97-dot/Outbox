using System.Diagnostics;
using System.Threading.Channels;
using Npgsql;
using NpgsqlTypes;
using Princz.Outbox;
using Princz.Outbox.Persistence.Npgsql;

namespace Outbox.EndToEnd;

internal static partial class Program
{
    /// <summary>The measured run's producer side. <paramref name="LoadEnd"/> is when the producer finished: a paced schedule
    /// offered its last group and every admitted group committed, or every closed-loop group committed.
    /// <paramref name="DrainEnd"/> is when the last admitted measured message settled (its AcknowledgedAt), observed in memory
    /// through the workload's settlement count, not through a database query.</summary>
    private sealed record ProducerRun(int AdmittedMessages, long OfferWindowEnd, ScopeBoundary LoadEnd, ScopeBoundary DrainEnd);

    /// <summary>Commits one group on the run's path and stamps its rows: through the outbox, or directly (--path).</summary>
    private delegate Task CommitGroup(Observation[] group, bool recordStages, CancellationToken ct);

    private static async Task ProduceWarmupAsync(CommitGroup commit, Workload workload, Settings settings,
        CancellationToken ct)
    {
        await ProduceClosedAsync(commit, workload.Warmup, settings, ct);
        await DrainAsync(workload.WarmupDone.Task, workload.Warmup, settings, ct);
    }

    private static async Task<ProducerRun> ProduceMeasuredAsync(CommitGroup commit, Workload workload,
        Settings settings, long startedAt, CancellationToken ct)
    {
        int admitted;
        long offerWindowEnd;
        if (settings.OfferedRate == 0)
        {
            admitted = workload.Measured.Length;
            workload.ExpectMeasuredAcks(admitted);
            await ProduceClosedAsync(commit, workload.Measured, settings, ct);
            offerWindowEnd = Stopwatch.GetTimestamp();
        }
        else
        {
            admitted = await ProducePacedAsync(commit, workload, settings, startedAt, ct);
            offerWindowEnd = startedAt + (long)Math.Ceiling((double)settings.Messages * Stopwatch.Frequency / settings.OfferedRate);
        }

        var loadEnd = ScopeBoundary.Take();
        if (admitted == 0)
            throw new InvalidOperationException("The producer queue admitted no messages.");
        // MeasuredDone completes when every admitted measured message has settled, so the drain ends on the pipeline's own
        // in-memory boundary. The dispatcher's outcome saves can still be finishing; CheckDatabaseAsync waits for those.
        await DrainAsync(workload.MeasuredDone.Task, workload.Measured, settings, ct);
        return new ProducerRun(admitted, offerWindowEnd, loadEnd, ScopeBoundary.Take());
    }

    private static Task ProduceClosedAsync(CommitGroup commit, Observation[] rows, Settings settings,
        CancellationToken ct) =>
        Parallel.ForEachAsync(rows.Chunk(settings.ProducerBatch),
            new ParallelOptions { MaxDegreeOfParallelism = settings.Producers, CancellationToken = ct },
            async (group, token) => await commit(group, false, token));

    private static async Task<int> ProducePacedAsync(CommitGroup commit, Workload workload, Settings settings,
        long startedAt, CancellationToken ct)
    {
        using var phase = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var queue = Channel.CreateBounded<Observation[]>(new BoundedChannelOptions(settings.ProducerQueue)
        {
            SingleWriter = true,
            SingleReader = settings.Producers == 1,
            FullMode = BoundedChannelFullMode.Wait
        });
        var workers = Enumerable.Range(0, settings.Producers).Select(_ => ConsumeAsync()).ToArray();
        var schedule = OfferAsync();
        await Task.WhenAll(workers.Append(schedule));
        return await schedule;

        async Task ConsumeAsync()
        {
            try
            {
                await foreach (var group in queue.Reader.ReadAllAsync(phase.Token))
                {
                    await PlantFaultsAsync(settings, startedAt, phase.Token);
                    await commit(group, settings.ProducerDiagnostics, phase.Token);
                }
            }
            catch
            {
                await phase.CancelAsync();
                throw;
            }
        }

        async Task<int> OfferAsync()
        {
            var offered = 0;
            var admitted = 0;
            try
            {
                foreach (var group in workload.Measured.Chunk(settings.ProducerBatch))
                {
                    var due = startedAt + (long)Math.Ceiling((double)offered * Stopwatch.Frequency / settings.OfferedRate);
                    var remaining = Stopwatch.GetElapsedTime(Stopwatch.GetTimestamp(), due);
                    while (remaining > TimeSpan.Zero)
                    {
                        await Task.Delay(TimeSpan.FromMilliseconds(Math.Max(1, remaining.TotalMilliseconds)), phase.Token);
                        remaining = Stopwatch.GetElapsedTime(Stopwatch.GetTimestamp(), due);
                    }

                    phase.Token.ThrowIfCancellationRequested();
                    var offeredAt = Stopwatch.GetTimestamp();
                    foreach (var row in group)
                    {
                        row.ScheduledAt = due;
                        row.OfferedAt = offeredAt;
                        row.ProducerAdmittedAt = offeredAt;
                    }

                    // Admit must stay before TryWrite: a delivery can follow the commit at any time, and its id must be known.
                    workload.Admit(group);

                    // A saturated producer queue drops an offered group. It never stretches the schedule to accept it.
                    if (queue.Writer.TryWrite(group))
                        admitted += group.Length;
                    else
                    {
                        foreach (var row in group)
                            row.ProducerAdmittedAt = 0;
                    }
                    offered += group.Length;
                }

                workload.ExpectMeasuredAcks(admitted);
                return admitted;
            }
            finally
            {
                queue.Writer.TryComplete();
            }
        }
    }

    /// <summary>The faults a run plants to prove that a verdict sees them: a delay before every commit (--plant-delay-ms), and
    /// all producer workers standing still once from the middle of the window on (--plant-stall-ms).</summary>
    private static async Task PlantFaultsAsync(Settings settings, long startedAt, CancellationToken ct)
    {
        if (settings.PlantDelayMilliseconds > 0)
            await Task.Delay(settings.PlantDelayMilliseconds, ct);
        if (settings.PlantStallMilliseconds == 0)
            return;
        var stalled = Elapsed(startedAt, Stopwatch.GetTimestamp()) - 500.0 * settings.Messages / settings.OfferedRate;
        if (stalled >= 0 && stalled < settings.PlantStallMilliseconds)
            await Task.Delay(TimeSpan.FromMilliseconds(settings.PlantStallMilliseconds - stalled), ct);
    }

    private static async Task CommitGroupAsync(IOutboxUnitOfWorkProvider provider, Observation[] group,
        bool oneBusinessWritePerTransaction, bool recordStages, CancellationToken ct)
    {
        var started = Stopwatch.GetTimestamp();
        var stages = recordStages ? new ProducerStages() : null;
        await using (var unit = await provider.CreateUnitOfWorkAsync(ct))
        {
            if (stages is not null) stages.Acquired = Stopwatch.GetTimestamp();
            var events = new BenchmarkEvent[group.Length];
            var operationId = oneBusinessWritePerTransaction ? group[0].Message.OutboxMessageId : Guid.Empty;
            for (var index = 0; index < group.Length; index++)
            {
                var row = group[index];
                row.InsertStartedAt = started;
                row.ProducerOperationId = operationId;
                if (row.ProducerAdmittedAt == 0)
                    row.ProducerAdmittedAt = started;
                events[index] = row.Message;
                if (row.IsHanging)
                    unit.AddOutboxMessage(new HangingBenchmarkEvent(row.Message.OutboxMessageId, row.Message.Text));
                else
                    unit.AddOutboxMessage(row.Message);
            }

            if (stages is not null) stages.Prepared = Stopwatch.GetTimestamp();
            var npgsql = (INpgsqlOutboxUnitOfWork)unit;
            await WriteProducerBusinessAsync(npgsql.Connection, npgsql.Transaction, events, oneBusinessWritePerTransaction, ct);
            if (stages is not null) stages.Business = Stopwatch.GetTimestamp();
            await unit.CommitAsync(ct);
            var committed = Stopwatch.GetTimestamp();
            foreach (var row in group)
                row.ProducerCommitAt = committed;
        }

        if (stages is not null)
        {
            stages.Released = Stopwatch.GetTimestamp();
            group[0].Stages = stages;
        }
    }

    private static async Task DrainAsync(Task completion, Observation[] rows, Settings settings, CancellationToken ct)
    {
        try
        {
            await completion.WaitAsync(TimeSpan.FromSeconds(settings.DrainTimeoutSeconds), ct);
        }
        catch (TimeoutException ex)
        {
            var pending = rows.Count(static row => row.ProducerCommitAt != 0 && Interlocked.Read(ref row.AcknowledgedAt) == 0);
            throw new DrainDeadlineExceededException($"Inbox drain timed out with {pending} committed messages awaiting settlement.", ex);
        }
    }

    private static async Task ProbeProducerRollbackAsync(NpgsqlDataSource source, IOutboxUnitOfWorkProvider provider,
        string messageText, Settings settings, CancellationToken ct)
    {
        var eventCount = settings.OneBusinessWritePerTransaction ? settings.ProducerBatch : 1;
        var messages = Enumerable.Range(0, eventCount).Select(_ => new BenchmarkEvent(OutboxMessageIds.New(), messageText)).ToArray();
        const string constraint = "bench_rollback_probe_unique";
        await using (var setup = source.CreateCommand($"""
            CREATE TABLE bench_rollback_probe (
                id integer NOT NULL,
                CONSTRAINT {constraint} UNIQUE (id) DEFERRABLE INITIALLY DEFERRED
            )
            """))
            await setup.ExecuteNonQueryAsync(ct);

        await using (var unit = await provider.CreateUnitOfWorkAsync(ct))
        {
            foreach (var message in messages)
                unit.AddOutboxMessage(message);
            var npgsql = (INpgsqlOutboxUnitOfWork)unit;
            await WriteProducerBusinessAsync(npgsql.Connection, npgsql.Transaction, messages, settings.OneBusinessWritePerTransaction, ct);
            await using var violateAtCommit = new NpgsqlCommand(
                "INSERT INTO bench_rollback_probe (id) VALUES (1), (1)", npgsql.Connection, npgsql.Transaction);
            await violateAtCommit.ExecuteNonQueryAsync(ct);
            try
            {
                await unit.CommitAsync(ct);
                throw new EffectException("The deferred producer failure did not prevent commit.");
            }
            catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation
                && ex.ConstraintName == constraint)
            {
                // PostgreSQL failed COMMIT after the transactional writes had reached the server.
            }
        }

        var table = settings.OutboxLayout == "split" ? "outbox.outbox_message_records" : "outbox.outbox_messages";
        var producerKey = settings.OneBusinessWritePerTransaction ? "operation_id" : "message_id";
        await using var check = source.CreateCommand($"""
            SELECT EXISTS (SELECT 1 FROM bench_producer WHERE {producerKey} = ANY($1))
                OR EXISTS (SELECT 1 FROM {table} WHERE id = ANY($1))
            """);
        check.Parameters.Add(new NpgsqlParameter<Guid[]> { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid,
            TypedValue = messages.Select(static message => message.OutboxMessageId).ToArray() });
        if (await check.ExecuteScalarAsync(ct) is not false)
            throw new EffectException("An aborted producer left a business or outbox row visible.");
    }

    private static async Task ProbeInboxReplayAsync(NpgsqlDataSource source, IServiceProvider services, Workload workload,
        Settings settings, CancellationToken ct)
    {
        var row = workload.Measured.First(static row => row.ProducerCommitAt != 0);
        var attempts = row.HandlerAttempts;
        var businessCommit = row.BusinessCommitAt;
        await workload.ReplayAsync(services, row, ct);
        if (attempts == 0 || businessCommit == 0 || row.HandlerAttempts != attempts || row.BusinessCommitAt != businessCommit)
            throw new EffectException("An already committed inbox delivery re-entered the business handler.");

        // A conflict on the second business row must not leave the first row or either marker committed.
        if (settings.OneInboxWritePerGroup)
        {
            var first = new Observation(new BenchmarkEvent(OutboxMessageIds.New(), row.Message.Text), measured: false);
            var second = new Observation(new BenchmarkEvent(OutboxMessageIds.New(), row.Message.Text), measured: false);
            await using var conflict = source.CreateCommand("INSERT INTO bench_business VALUES ($1, -1)");
            conflict.Parameters.AddWithValue(second.Message.OutboxMessageId);
            await conflict.ExecuteNonQueryAsync(ct);
            try
            {
                await workload.ProbeGroupAsync(services, [first, second], ct);
                throw new EffectException("The grouped inbox accepted a conflicting business key.");
            }
            catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation && ex.TableName == "bench_business") { }

            await using var check = source.CreateCommand("""
                WITH original AS (DELETE FROM bench_business WHERE message_id = $2 AND payload_length = -1 RETURNING 1)
                SELECT (SELECT count(*) FROM original) = 1
                   AND NOT EXISTS (SELECT FROM bench_business WHERE message_id = $1)
                   AND NOT EXISTS (SELECT FROM outbox.inbox_messages WHERE message_id IN ($1, $2))
                """);
            check.Parameters.AddWithValue(first.Message.OutboxMessageId);
            check.Parameters.AddWithValue(second.Message.OutboxMessageId);
            if (await check.ExecuteScalarAsync(ct) is not true)
                throw new EffectException("An aborted inbox group left a business write or marker visible.");
        }

        var duplicate = new Observation(new BenchmarkEvent(OutboxMessageIds.New(), row.Message.Text), measured: false);
        await workload.ProbeGroupAsync(services, [duplicate, duplicate], ct);
        if (duplicate.HandlerAttempts != 1 || duplicate.BusinessCommitAt == 0)
            throw new EffectException("Two occurrences of a fresh inbox ID in one group did not produce exactly one handler entry.");

        await using var cleanup = source.CreateCommand("""
            WITH business AS (DELETE FROM bench_business WHERE message_id = $1 RETURNING 1),
                 inbox AS (DELETE FROM outbox.inbox_messages WHERE message_id = $1 RETURNING 1)
            SELECT (SELECT count(*) FROM business) = $2 AND (SELECT count(*) FROM inbox) = 1
            """);
        cleanup.Parameters.Add(new NpgsqlParameter<Guid> { NpgsqlDbType = NpgsqlDbType.Uuid, TypedValue = duplicate.Message.OutboxMessageId });
        cleanup.Parameters.AddWithValue(settings.EmptyHandler ? 0 : 1);
        if (await cleanup.ExecuteScalarAsync(ct) is not true)
            throw new EffectException("The same-group replay probe left unexpected business rows or inbox markers.");
    }
}

/// <summary>The drain deadline (<c>--drain-timeout-seconds</c>) expired with committed messages still unsettled. The partial
/// report records it as a workload deadline, apart from other failures.</summary>
internal sealed class DrainDeadlineExceededException(string message, Exception inner) : TimeoutException(message, inner);
