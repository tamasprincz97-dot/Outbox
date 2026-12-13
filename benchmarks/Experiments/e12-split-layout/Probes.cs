using CommunityToolkit.Diagnostics;
using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using Microsoft.Extensions.Logging;
using Npgsql;
using Princz.Outbox;
using Princz.Outbox.Persistence.Npgsql;

namespace E12.SplitLayout;

// ---------------------------------------------------------------- payloads (e9's generators) and the event that carries them

/// <summary>The event every producer writes; <see cref="RawSerializer"/> stores <see cref="Body"/> as the row's content.</summary>
public sealed class E12Message : IOutboxEvent
{
    public Guid OutboxMessageId { get; set; }
    public byte[] Body { get; set; } = [];
}

/// <summary>Stores the precomputed body as is, so every arm writes the same bytes. Format Json for the JSON payloads, Raw otherwise.</summary>
internal sealed class RawSerializer(OutboxContentFormat format) : IOutboxSerializer
{
    public OutboxContentFormat Format => format;
    public OutboxSerializedContent Serialize<T>(T outboxMessagePayload) => new(Body(outboxMessagePayload), OutboxContentEncoding.None);

    public OutboxContentEncoding Serialize<T>(T outboxMessagePayload, IBufferWriter<byte> bufferWriter)
    {
        bufferWriter.Write(Body(outboxMessagePayload));
        return OutboxContentEncoding.None;
    }

    public OutboxSerializedContent Serialize(object message, Type type) => new(Body(message), OutboxContentEncoding.None);
    public object? Deserialize(ReadOnlySpan<byte> data, Type type, OutboxContentFormat format, OutboxContentEncoding encoding) =>
        ThrowHelper.ThrowNotSupportedException<object?>("E12's publisher never deserializes.");

    private static byte[] Body<T>(T message) => (message as E12Message)?.Body ?? ThrowHelper.ThrowArgumentException<byte[]>("E12 writes only E12Message.");
}

internal static class Payloads
{
    private static readonly string[] Words =
        ["alpha", "harbor", "copper", "meadow", "lantern", "quartz", "summit", "willow", "ember", "falcon", "granite", "orchid",
         "pioneer", "river", "saffron", "timber", "velvet", "zephyr", "beacon", "cobalt"];

    /// <summary>Order-line-like JSON text cut to exactly <paramref name="size"/> ASCII bytes (e9's generator).</summary>
    public static byte[] Json(int size, int seed)
    {
        var r = new Random(size * 31 + seed);
        var sb = new StringBuilder("""{"orderId":"0f8fad5b-d9cb-469f-a165-70867728950e","customer":"customer-4711","currency":"EUR","lines":[""");
        while (sb.Length < size)
            sb.Append(CultureInfo.InvariantCulture, $$"""{"sku":"SKU-{{r.Next(1_000_000):D6}}","name":"{{Words[r.Next(Words.Length)]}} {{Words[r.Next(Words.Length)]}}","quantity":{{r.Next(1, 20)}},"unitPrice":{{r.Next(100, 99_999) / 100.0:F2}},"warehouse":"{{Words[r.Next(Words.Length)]}}"},""");
        return Encoding.ASCII.GetBytes(sb.ToString(0, size));
    }

    public static byte[] Random(int size, int seed)
    {
        var bytes = new byte[size];
        new Random(size * 31 + seed).NextBytes(bytes);
        return bytes;
    }

    /// <summary>
    /// The bodies a payload cycles through: 16 variants per size, so no two consecutive rows are identical. Profile M is
    /// 80% 500 B, 18% 4 KB and 2% 64 KB JSON, in a fixed order of 50 (40/9/1).
    /// </summary>
    public static (byte[][] Bodies, OutboxContentFormat Format) For(string payload)
    {
        byte[][] Variants(Func<int, int, byte[]> make, int size) => Enumerable.Range(0, 16).Select(i => make(size, i)).ToArray();
        switch (payload)
        {
            case "256": return (Variants(Random, 256), OutboxContentFormat.Raw);
            case "1k": return (Variants(Random, 1024), OutboxContentFormat.Raw);
            case "64k": return (Variants(Random, 65536), OutboxContentFormat.Raw);
            case "4kj": return (Variants(Json, 4096), OutboxContentFormat.Json);
            case "16kj": return (Variants(Json, 16384), OutboxContentFormat.Json);
            case "M":
                var small = Variants(Json, 500);
                var medium = Variants(Json, 4000);
                var large = Variants(Json, 64000);
                var bodies = new byte[50 * 16][];
                for (var i = 0; i < bodies.Length; i++)
                    bodies[i] = (i % 50) switch { 0 => large[i % 16], < 10 => medium[i % 16], _ => small[i % 16] };
                return (bodies, OutboxContentFormat.Json);
            default:
                return ThrowHelper.ThrowArgumentException<(byte[][] Bodies, OutboxContentFormat Format)>(
                    $"Unknown payload {payload}; use one of {string.Join(", ", Arms.AllPayloads)}.");
        }
    }
}

// ---------------------------------------------------------------- ledger, publisher, timing decorator

/// <summary>Id ledger: what the producers committed and what the publisher received, first receipt time per id.</summary>
internal sealed class Ledger
{
    /// <summary>Committed ids and their commit timestamp. Registered just before the commit (0), stamped after it.</summary>
    public readonly ConcurrentDictionary<Guid, long> Sent = new();
    public readonly ConcurrentDictionary<Guid, long> Received = new();
    public readonly ConcurrentDictionary<Guid, byte> Foreign = new();
    public int Duplicates;

    public void Receive(Guid id)
    {
        var now = Stopwatch.GetTimestamp();
        if (!Sent.ContainsKey(id)) { Foreign.TryAdd(id, 0); return; }
        if (!Received.TryAdd(id, now)) Interlocked.Increment(ref Duplicates);
    }
}

/// <summary>An in-process publisher that records every delivery and fails a fixed share of attempts (each attempt independently).</summary>
internal sealed class FakePublisher(Ledger ledger, double failRate) : IOutboxPublisher
{
    public ValueTask<OutboxPublishResult> PublishAsync(OutboxStoredMessage message, CancellationToken ct = default)
    {
        if (failRate > 0 && (uint)HashCode.Combine(message.Id, message.RetryCount) < failRate * uint.MaxValue)
            ThrowInjectedFailure();
        ledger.Receive(message.Id);
        return new(OutboxPublishResult.Published);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static void ThrowInjectedFailure()
    {
        InjectedFailure failure = new();
        throw failure;
    }

    private sealed class InjectedFailure() : Exception("E12 injected publish failure");
}

internal readonly record struct Sample(long At, long Ticks, int Count, byte Kind);

/// <summary>Preallocated timing samples (store reads, saves, producer commits) and error counts for one cell.</summary>
internal sealed class Rec
{
    public const byte Fresh = 0, Due = 1, Save = 2, Commit = 3, Purge = 4;
    private readonly Sample[] _samples = new Sample[1 << 20];
    private int _count;
    public readonly ConcurrentDictionary<string, int> Errors = new();
    /// <summary>Messages in batches whose claim or save failed: they are read and published again.</summary>
    public int MessagesInFailedSaves, MovedRowFailures, MovedRowMessages, DivisionByZero;

    public void Add(byte kind, long start, int count)
    {
        var i = Interlocked.Increment(ref _count) - 1;
        if (i < _samples.Length) _samples[i] = new Sample(start, Stopwatch.GetTimestamp() - start, count, kind);
    }

    public void Count(string what) => Errors.AddOrUpdate(what, 1, static (_, v) => v + 1);

    public void Error(string where, Exception ex, int messages)
    {
        var postgres = ex as PostgresException ?? ex.InnerException as PostgresException;
        Count($"{where}:{(postgres is not null ? "PostgresException " + postgres.SqlState : ex.GetType().Name)}");
        // REVISION 7: a claim or save that touches a row a concurrent completion moved to the other partition.
        if (postgres is { SqlState: "40001" } && postgres.MessageText.Contains("already moved to another partition", StringComparison.Ordinal))
        {
            Interlocked.Increment(ref MovedRowFailures);
            Interlocked.Add(ref MovedRowMessages, messages);
        }
        if (postgres is { SqlState: "22012" }) Interlocked.Increment(ref DivisionByZero);
    }

    public Sample[] Snapshot() => _samples[..Math.Min(Volatile.Read(ref _count), _samples.Length)].Where(x => x.At != 0).ToArray();
}

/// <summary>
/// Wraps the store the real registration built: times reads (acquire + claim), saves and disposes, and records exceptions.
/// Also the registered <see cref="IOutboxRetention"/> (the registration resolves the store as one).
/// </summary>
internal sealed class TimedStore(NpgsqlOutboxStore inner, Rec rec) : IOutboxStore, IOutboxRetention, IAsyncDisposable
{
    public NpgsqlOutboxStore Inner => inner;

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    [RuntimeAsyncMethodGeneration(false)]
    public async ValueTask<IOutboxReadBatch> ReadBatchAsync(int batchSize, OutboxReadLane lane = OutboxReadLane.Fresh, CancellationToken ct = default)
    {
        var start = Stopwatch.GetTimestamp();
        IOutboxReadBatch batch;
        try { batch = await inner.ReadBatchAsync(batchSize, lane, ct); }
        catch (Exception ex) { rec.Error(lane == OutboxReadLane.Fresh ? "read-fresh" : "read-due", ex, 0); throw; }
        var count = batch.Messages.Count;
        rec.Add(lane == OutboxReadLane.Fresh ? Rec.Fresh : Rec.Due, start, count);
        return count == 0 ? batch : new TimedBatch(batch, rec);
    }

    public ValueTask<IReadOnlyList<OutboxDeadLetter>> GetDeadLettersAsync(int limit, CancellationToken ct = default) => inner.GetDeadLettersAsync(limit, ct);
    public ValueTask<int> ReplayAsync(Guid id, CancellationToken ct = default) => inner.ReplayAsync(id, ct);
    public ValueTask<OutboxBacklog> GetBacklogAsync(CancellationToken ct = default) => inner.GetBacklogAsync(ct);

    public async ValueTask<OutboxPurged> PurgeAsync(DateTime processedBefore, DateTime failedBefore, DateTime inboxBefore, int batchSize,
        CancellationToken ct = default)
    {
        var start = Stopwatch.GetTimestamp();
        try { return await inner.PurgeAsync(processedBefore, failedBefore, inboxBefore, batchSize, ct); }
        catch (Exception ex) { rec.Error("purge", ex, 0); throw; }
        finally { rec.Add(Rec.Purge, start, 0); }
    }

    public ValueTask DisposeAsync() => inner.DisposeAsync();

    private sealed class TimedBatch(IOutboxReadBatch batch, Rec rec) : IOutboxReadBatch
    {
        public IReadOnlyList<OutboxStoredMessage> Messages => batch.Messages;

        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
        [RuntimeAsyncMethodGeneration(false)]
        public async ValueTask<OutboxSavedOutcomes> SaveAsync(ReadOnlyMemory<Guid> confirmed, ReadOnlyMemory<OutboxRetry> failures,
            CancellationToken ct = default)
        {
            var start = Stopwatch.GetTimestamp();
            try { return await batch.SaveAsync(confirmed, failures, ct); }
            catch (Exception ex)
            {
                // The batch rolls back: its published messages are read and published again (duplicates the ledger explains).
                Interlocked.Add(ref rec.MessagesInFailedSaves, confirmed.Length);
                rec.Error("save", ex, confirmed.Length + failures.Length);
                throw;
            }
            finally { rec.Add(Rec.Save, start, confirmed.Length + failures.Length); }
        }

        public ValueTask DisposeAsync() => batch.DisposeAsync();
    }
}

/// <summary>Counts the warnings and errors the library logs, by level and event name.</summary>
internal sealed class LogCounter(Rec rec) : ILoggerProvider, ILogger
{
    public ILogger CreateLogger(string categoryName) => this;
    public void Dispose() { }
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        if (!IsEnabled(logLevel)) return;
        rec.Count($"log:{logLevel}:{eventId.Name ?? eventId.Id.ToString(CultureInfo.InvariantCulture)}");
        // The dispatcher logs a claim that failed on a moved row; the store decorator already counted it.
    }
}

// ---------------------------------------------------------------- producer

/// <summary>
/// Open-loop producer through the library's unit of work: <c>rate</c> messages per second in commits of
/// <c>perCommit</c>, at most <c>maxInFlight</c> commits at once. Each commit is timed; ids are UUIDv7.
/// </summary>
internal sealed class Producer(IOutboxUnitOfWorkProvider units, Ledger ledger, Rec rec, byte[][] bodies, int rate, int perCommit, int maxInFlight)
{
    private long _next;
    public int Failures;
    public long Committed;
    /// <summary>Messages the schedule asked for but that were not issued because maxInFlight commits were pending.</summary>
    public long Behind;

    public async Task CommitAsync(int count)
    {
        var events = new E12Message[count];
        for (var i = 0; i < count; i++)
        {
            var n = Interlocked.Increment(ref _next);
            events[i] = new E12Message { OutboxMessageId = Guid.CreateVersion7(), Body = bodies[n % bodies.Length] };
            ledger.Sent[events[i].OutboxMessageId] = 0;
        }
        var start = Stopwatch.GetTimestamp();
        try
        {
            await using var unit = await units.CreateUnitOfWorkAsync();
            foreach (var e in events) unit.AddOutboxMessage(e);
            await unit.CommitAsync();
            var now = Stopwatch.GetTimestamp();
            foreach (var e in events) ledger.Sent[e.OutboxMessageId] = now;
            Interlocked.Add(ref Committed, count);
            rec.Add(Rec.Commit, start, count);
        }
        catch (Exception ex)
        {
            Interlocked.Increment(ref Failures);
            rec.Error("commit", ex, count);
            foreach (var e in events) ledger.Sent.TryRemove(e.OutboxMessageId, out _);
        }
    }

    public async Task RunAsync(CancellationToken stop)
    {
        var start = Stopwatch.GetTimestamp();
        long issued = 0;
        var inFlight = new List<Task>();
        // ponytail: Task.Delay(1) ticks at ~15.6 ms on Windows, so commits leave in small bursts; rate holds per second.
        while (!stop.IsCancellationRequested)
        {
            inFlight.RemoveAll(t => t.IsCompleted);
            var due = (long)(Stopwatch.GetElapsedTime(start).TotalSeconds * rate);
            while (issued + perCommit <= due && inFlight.Count < maxInFlight)
            {
                inFlight.Add(CommitAsync(perCommit));
                issued += perCommit;
            }
            Behind = Math.Max(0, due - issued);
            try { await Task.Delay(1, stop); } catch (OperationCanceledException) { }
        }
        await Task.WhenAll(inFlight);
    }
}

// ---------------------------------------------------------------- harness-only DDL

internal static class HarnessSql
{
    /// <summary>
    /// REVISION 7 arm L1-LP: outbox_messages re-created as PARTITION BY LIST ((processed_on_utc IS NULL)) with a pending (true)
    /// and a processed (false) partition. No parent PK (PostgreSQL cannot put an expression key in one): each partition gets
    /// PRIMARY KEY (id) with fillfactor 100; the library's partial indexes (fresh, due, dead letters) are re-created on the parent
    /// from the migrated definitions; each partition gets the churn table's storage parameters. Library SQL is unchanged, so a
    /// completion UPDATE moves the row between partitions.
    /// </summary>
    public const string ListPartition = """
        DO $lp$
        DECLARE v_defs text[]; v_opts text; v_def text;
        BEGIN
            SELECT array_agg(pg_get_indexdef(i.indexrelid)) INTO v_defs FROM pg_index i
            WHERE i.indrelid = 'outbox.outbox_messages'::regclass AND NOT i.indisprimary;
            SELECT array_to_string(reloptions, ', ') INTO v_opts FROM pg_class WHERE oid = 'outbox.outbox_messages'::regclass;
            ALTER TABLE outbox.outbox_messages RENAME TO outbox_messages_plain;
            CREATE TABLE outbox.outbox_messages (LIKE outbox.outbox_messages_plain
                INCLUDING DEFAULTS INCLUDING CONSTRAINTS INCLUDING STORAGE INCLUDING COMPRESSION) PARTITION BY LIST ((processed_on_utc IS NULL));
            DROP TABLE outbox.outbox_messages_plain;
            EXECUTE format('CREATE TABLE outbox.outbox_messages_pending PARTITION OF outbox.outbox_messages FOR VALUES IN (true) WITH (%s)', v_opts);
            EXECUTE format('CREATE TABLE outbox.outbox_messages_processed PARTITION OF outbox.outbox_messages FOR VALUES IN (false) WITH (%s)', v_opts);
            ALTER TABLE outbox.outbox_messages_pending ADD CONSTRAINT outbox_messages_pending_pkey PRIMARY KEY (id) WITH (fillfactor = 100);
            ALTER TABLE outbox.outbox_messages_processed ADD CONSTRAINT outbox_messages_processed_pkey PRIMARY KEY (id) WITH (fillfactor = 100);
            FOREACH v_def IN ARRAY v_defs LOOP EXECUTE v_def; END LOOP;
        END
        $lp$
        """;
}
