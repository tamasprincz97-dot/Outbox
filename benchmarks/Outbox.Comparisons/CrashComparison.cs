using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Princz.Outbox.Outbox.BackgroundService;
using Princz.Outbox.Outbox.Options;
using Princz.Outbox.Outbox.OutboxMessage.GenerateOutboxMessageId;
using Princz.Outbox.Outbox.Storage;
using Princz.Outbox.Outbox.UnitOfWork.Npgsql;
using Princz.Outbox.Serialization;

namespace Outbox.Comparisons;

/// <summary>What a killed PostgreSQL forgets when dispatch commits do not wait for the disk. Not a throughput lane and not in run-ci.sh.</summary>
internal static class CrashComparison
{
    private const int SeedRows = 40_000, SeedChunk = 1_000, KillAfterCompletions = 10_000, PayloadBytes = 512;
    private static readonly TimeSpan KillBound = TimeSpan.FromSeconds(60), StopBound = TimeSpan.FromSeconds(30), RestartBound = TimeSpan.FromSeconds(90), DockerBound = TimeSpan.FromSeconds(60);

    internal static async Task Run(string container, int rounds, string output)
    {
        Directory.CreateDirectory(output);
        var connection = Program.ConnectionString;
        await using var durable = NpgsqlDataSource.Create(connection);
        await using var asynchronous = Program.CreateAsyncCommitSource();
        await new PrinczAdapter(durable).Initialize();
        var results = new List<RoundResult>();
        for (var round = 0; round < rounds; round++)
            // With no saver nothing flushes the WAL but its own writer, the backlog drain async commit is meant for.
            foreach (var (label, dispatch, withSaver, single) in new[] { ("on", durable, true, false), ("off", asynchronous, true, false), ("off", asynchronous, false, false), ("on", durable, true, true), ("off", asynchronous, false, true) })
            {
                var result = await Round(container, connection, durable, dispatch, label, withSaver, single, round);
                results.Add(result); Console.WriteLine(result);
                await Save(output, container, rounds, results);
                Program.Assert(result.AcknowledgedSavesMissing == 0, $"round {round} synchronous_commit={label}: {result.AcknowledgedSavesMissing} acknowledged saves are missing");
                Program.Assert(result.RowsLost == 0, $"round {round} synchronous_commit={label}: {result.RowsLost} rows handed to the publisher are gone");
                Program.Assert(label == "off" || result.AcknowledgedCompletionsForgotten == 0, $"round {round}: synchronous_commit=on forgot {result.AcknowledgedCompletionsForgotten} acknowledged completions");
            }
    }

    private static async Task<RoundResult> Round(string container, string connection, NpgsqlDataSource durable, NpgsqlDataSource dispatch, string label, bool withSaver, bool single, int round)
    {
        await Execute(durable, "truncate table outbox.outbox_messages cascade");
        Program.Assert(await Text(durable, "show synchronous_commit") == "on", "saving must use a durable source");
        Program.Assert(await Text(dispatch, "show synchronous_commit") == label, $"dispatch source is not synchronous_commit={label}");
        var startedAt = await Text(durable, "select pg_postmaster_start_time()::text");
        var serializer = new SystemTextJsonOutboxSerializer(Program.Json);
        var content = Program.CreateMessages(1, PayloadBytes)[0].Data;

        var saved = new RecordingIds(); var seedProvider = new NpgsqlOutboxUnitOfWorkProvider(durable, serializer, saved, TimeProvider.System, useBinaryCopy: true);
        for (var seeded = 0; seeded < SeedRows; seeded += SeedChunk)
        {
            await using var uow = await seedProvider.CreateUnitOfWork();
            for (var i = 0; i < SeedChunk; i++) uow.AddOutboxMessage(new ComparisonMessage(Guid.NewGuid(), content));
            await uow.CommitAsync(); saved.CommitPending();
        }

        await using var singleStore = single ? new NpgsqlSingleDispatcherOutboxStore(dispatch) : null;
        var handed = new ConcurrentQueue<Guid>(); var acknowledged = new RecordingStore((IOutboxStore?)singleStore ?? new NpgsqlOutboxStore(dispatch));
        var dispatcher = new OutboxDispatcher(acknowledged, new RecordingPublisher(handed), Options.Create(new OutboxOptions { OutboxProcessorMaxParalleism = 64 }), NullLogger<OutboxDispatcher>.Instance);
        var killed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stop = new CancellationTokenSource();
        async Task Loop(Func<Task> step)
        {
            try { while (!stop.IsCancellationRequested) await step(); }
            catch (Exception) when (killed.Task.IsCompleted) { }
        }
        var saving = !withSaver ? Task.CompletedTask : Task.Run(() => Loop(async () =>
        {
            var provider = new NpgsqlOutboxUnitOfWorkProvider(durable, serializer, saved, TimeProvider.System);
            await using var uow = await provider.CreateUnitOfWork();
            uow.AddOutboxMessage(new ComparisonMessage(Guid.NewGuid(), content));
            // An id counts only once the commit has returned.
            await uow.CommitAsync(); saved.CommitPending();
        }));
        var dispatching = Task.Run(() => Loop(async () =>
        {
            var result = await dispatcher.DispatchAsync("crash");
            if (result.Acknowledged == result.Published) acknowledged.ConfirmCompleted();
            if (result.Acquired == 0) Program.Assert(killed.Task.IsCompleted, "dispatcher ran out of rows before the kill");
        }));

        var clock = Stopwatch.StartNew();
        while (acknowledged.Count < KillAfterCompletions && clock.Elapsed < KillBound)
        {
            if ((withSaver && saving.IsCompleted) || dispatching.IsCompleted) { stop.Cancel(); await Task.WhenAll(saving, dispatching).WaitAsync(StopBound); break; }
            await Task.Delay(1);
        }
        Program.Assert(acknowledged.Count >= KillAfterCompletions, $"only {acknowledged.Count} completions before the kill");
        var completionsPerSecond = acknowledged.Count / clock.Elapsed.TotalSeconds;

        killed.SetResult();
        await Docker("kill", "-s", "KILL", container);
        var killAcknowledged = acknowledged.Count;
        stop.Cancel();
        await Task.WhenAll(saving, dispatching).WaitAsync(StopBound);
        Program.Assert((await Docker("inspect", "-f", "{{.State.Running}}", container)).Trim() == "false", "container still running after the kill");

        clock.Restart();
        await Docker("start", container);
        await WaitUntilReady(connection);
        var restartSeconds = clock.Elapsed.TotalSeconds;
        // Connections in these pools died with the server.
        NpgsqlConnection.ClearAllPools(); durable.Clear(); dispatch.Clear();
        Program.Assert(await Text(durable, "select pg_postmaster_start_time()::text") != startedAt, "PostgreSQL did not restart");

        var savedIds = saved.Committed(); var handedIds = handed.Distinct().ToArray(); var completedIds = acknowledged.Completed();
        return new RoundResult(round, label, withSaver, single, SeedRows, savedIds.Length - SeedRows, handedIds.Length, completedIds.Length, killAcknowledged, completionsPerSecond, restartSeconds,
            AcknowledgedSavesMissing: await Missing(durable, savedIds),
            AcknowledgedCompletionsForgotten: await Forgotten(durable, completedIds),
            RowsLost: await Missing(durable, handedIds),
            PendingAfterRestart: await Count(durable, "select count(*) from outbox.outbox_messages where processed_on_utc is null"));
    }

    private static async Task<long> Missing(NpgsqlDataSource db, Guid[] ids)
    {
        await using var cmd = db.CreateCommand("select count(*) from unnest($1) as wanted(id) where not exists (select 1 from outbox.outbox_messages m where m.id = wanted.id)");
        cmd.Parameters.Add(new NpgsqlParameter<Guid[]> { TypedValue = ids });
        return (long)(await cmd.ExecuteScalarAsync())!;
    }

    private static async Task<long> Forgotten(NpgsqlDataSource db, Guid[] ids)
    {
        await using var cmd = db.CreateCommand("select count(*) from outbox.outbox_messages where id = any($1) and processed_on_utc is null");
        cmd.Parameters.Add(new NpgsqlParameter<Guid[]> { TypedValue = ids });
        return (long)(await cmd.ExecuteScalarAsync())!;
    }

    private static async Task WaitUntilReady(string connection)
    {
        var clock = Stopwatch.StartNew();
        // Each attempt has a short limit of its own, so a server still recovering cannot use up the whole bound.
        var attempt = new NpgsqlConnectionStringBuilder(connection) { Pooling = false, Timeout = 2, CommandTimeout = 2 }.ConnectionString;
        while (true)
        {
            try
            {
                await using var conn = new NpgsqlConnection(attempt); await conn.OpenAsync();
                await using var cmd = new NpgsqlCommand("select pg_is_in_recovery()", conn);
                if (!(bool)(await cmd.ExecuteScalarAsync())!) return;
            }
            catch (Exception ex) when (ex is NpgsqlException or TimeoutException) { }
            if (clock.Elapsed > RestartBound) throw new TimeoutException($"PostgreSQL not ready after {RestartBound}");
            await Task.Delay(100);
        }
    }

    private static async Task<string> Docker(params string[] args)
    {
        var start = new ProcessStartInfo("docker") { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        using var timeout = new CancellationTokenSource(DockerBound);
        var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token); var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
        try { await process.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException) { process.Kill(); throw new TimeoutException($"docker {string.Join(' ', args)} took longer than {DockerBound}"); }
        Program.Assert(process.ExitCode == 0, $"docker {string.Join(' ', args)}: {await stderr}");
        return await stdout;
    }

    private static async Task Execute(NpgsqlDataSource db, string sql) { await using var cmd = db.CreateCommand(sql); await cmd.ExecuteNonQueryAsync(); }
    private static async Task<string> Text(NpgsqlDataSource db, string sql) { await using var cmd = db.CreateCommand(sql); return (string)(await cmd.ExecuteScalarAsync())!; }
    private static async Task<long> Count(NpgsqlDataSource db, string sql) { await using var cmd = db.CreateCommand(sql); return (long)(await cmd.ExecuteScalarAsync())!; }

    private static async Task Save(string output, string container, int rounds, List<RoundResult> results)
    {
        var summary = results.GroupBy(x => (x.SynchronousCommit, x.WithSaver, x.SingleDispatcher)).Select(g => new
        {
            g.Key.SynchronousCommit, g.Key.WithSaver, g.Key.SingleDispatcher, Rounds = g.Count(),
            AcknowledgedSavesMissing = g.Sum(x => x.AcknowledgedSavesMissing),
            RowsLost = g.Sum(x => x.RowsLost),
            AcknowledgedCompletionsForgottenTotal = g.Sum(x => x.AcknowledgedCompletionsForgotten),
            AcknowledgedCompletionsForgottenMax = g.Max(x => x.AcknowledgedCompletionsForgotten),
            RoundsThatForgot = g.Count(x => x.AcknowledgedCompletionsForgotten > 0),
            MedianCompletionsPerSecond = Program.Median(g.Select(x => x.CompletionsPerSecond)),
        });
        await File.WriteAllTextAsync(Path.Combine(output, "crash.json"), JsonSerializer.Serialize(new
        {
            completedAtUtc = DateTimeOffset.UtcNow, container, rounds, seedRows = SeedRows, killAfterCompletions = KillAfterCompletions, payloadBytes = PayloadBytes, summary, perRound = results,
            limitations = "docker kill -s KILL ends the PostgreSQL processes but not the operating system, so what they wrote without an fsync survives. A power loss can also lose that, so these counts are a lower bound for it. The durable saver's commits flush the WAL, including earlier unsynced dispatch commits, which narrows the window, so those rounds are a floor. Rounds with WithSaver false have no such flushes, which is the backlog-drain case, and can forget up to about three wal_writer_delay periods of completions. The no-op publisher lets dispatch run faster than a real broker would, so a real dispatcher has fewer completions in the same window."
        }, new JsonSerializerOptions { WriteIndented = true }));
    }

    private sealed record RoundResult(int Round, string SynchronousCommit, bool WithSaver, bool SingleDispatcher, int Seeded, int AcknowledgedDuringRun, int HandedToPublisher, int AcknowledgedCompletions, int AcknowledgedAtKill, double CompletionsPerSecond, double RestartSeconds, long AcknowledgedSavesMissing, long AcknowledgedCompletionsForgotten, long RowsLost, long PendingAfterRestart);

    /// <summary>Remembers each generated row id, and treats it as saved only after <see cref="CommitPending"/>. One unit of work at a time.</summary>
    private sealed class RecordingIds : IOutboxMessageIdGenerator
    {
        private readonly ByteAetherUlidMessageIdGenerator _inner = new();
        private readonly List<Guid> _pending = [];
        private readonly ConcurrentQueue<Guid> _committed = new();
        public Guid GenerateNewMessageId() => Add(_inner.GenerateNewMessageId());
        public Guid GenerateNewMessageId(DateTimeOffset idTimestamp) => Add(_inner.GenerateNewMessageId(idTimestamp));
        private Guid Add(Guid id) { _pending.Add(id); return id; }
        internal void CommitPending() { foreach (var id in _pending) _committed.Enqueue(id); _pending.Clear(); }
        internal Guid[] Committed() => _committed.ToArray();
    }

    private sealed class RecordingPublisher(ConcurrentQueue<Guid> handed) : IOutboxPublisher
    {
        public ValueTask PublishAsync(OutboxLeasedMessage message, CancellationToken ct = default) { handed.Enqueue(message.Id); return default; }
    }

    /// <summary>The real store, remembering which completions the database confirmed until the dispatcher returns from that batch.</summary>
    private sealed class RecordingStore(IOutboxStore inner) : IOutboxStore
    {
        private readonly List<Guid> _batch = [];
        private readonly ConcurrentQueue<Guid> _completed = new();
        private int _count;
        internal int Count => Volatile.Read(ref _count);
        internal Guid[] Completed() => _completed.ToArray();
        internal void ConfirmCompleted() { foreach (var id in _batch) _completed.Enqueue(id); Interlocked.Add(ref _count, _batch.Count); _batch.Clear(); }
        public async ValueTask<int> CompleteAsync(ReadOnlyMemory<Guid> messageIds, string claimToken, CancellationToken ct = default)
        {
            var completed = await inner.CompleteAsync(messageIds, claimToken, ct);
            if (completed == messageIds.Length) _batch.AddRange(messageIds.ToArray());
            return completed;
        }
        public ValueTask<OutboxMessageBatch> ClaimAsync(int batchSize, string claimToken, TimeSpan leaseDuration, CancellationToken ct = default) => inner.ClaimAsync(batchSize, claimToken, leaseDuration, ct);
        public ValueTask<int> RetryAsync(ReadOnlyMemory<OutboxRetry> failures, string claimToken, TimeSpan[] retryIntervals, CancellationToken ct = default) => inner.RetryAsync(failures, claimToken, retryIntervals, ct);
        public ValueTask<int> RenewAsync(string claimToken, TimeSpan leaseDuration, CancellationToken ct = default) => inner.RenewAsync(claimToken, leaseDuration, ct);
        public ValueTask<int> ReleaseAsync(ReadOnlyMemory<Guid> messageIds, string claimToken, CancellationToken ct = default) => inner.ReleaseAsync(messageIds, claimToken, ct);
        public ValueTask<IReadOnlyList<OutboxDeadLetter>> GetDeadLettersAsync(int limit, CancellationToken ct = default) => inner.GetDeadLettersAsync(limit, ct);
        public ValueTask<int> ReplayAsync(Guid id, CancellationToken ct = default) => inner.ReplayAsync(id, ct);
    }
}
