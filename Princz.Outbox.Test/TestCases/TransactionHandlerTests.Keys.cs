using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using Princz.Messaging;
using Princz.Messaging.RabbitMq;
using Princz.Outbox.Persistence.Npgsql;
using Princz.Outbox.Test.TestUtils;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

// The lock of PostgreSQL for a key. The table of the receiver, which stands in front of it, is not here, so more than one worker can wait.
public sealed partial class TransactionHandlerTests
{
    private static readonly GroupLimits ShortWait = new() { MarkerWait = TimeSpan.FromMilliseconds(200) };

    private static List<Delivery> Keyed(List<Delivery> group, int? key)
    {
        foreach (var delivery in group) delivery.Key = key;
        return group;
    }

    private sealed class Warnings : ILogger, ILoggerProvider
    {
        public ConcurrentQueue<string> Lines { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Warning) Lines.Enqueue(formatter(state, exception));
        }

        public ILogger CreateLogger(string categoryName) => this;

        public void Dispose() { }
    }

    private sealed class MovedClock : TimeProvider
    {
        private long _ahead;

        public TimeSpan Ahead { set => Volatile.Write(ref _ahead, value.Ticks); }

        public override DateTimeOffset GetUtcNow() => base.GetUtcNow().AddTicks(Volatile.Read(ref _ahead));

        public override long GetTimestamp() => base.GetTimestamp() + (long)(TimeSpan.FromTicks(Volatile.Read(ref _ahead)).TotalSeconds * TimestampFrequency);
    }

    /// <summary>Another instance that holds <paramref name="sql"/>, or a migration.</summary>
    private sealed class Holder(NpgsqlDataSource source, NpgsqlConnection connection, NpgsqlTransaction transaction) : IAsyncDisposable
    {
        public static async Task<Holder> BeginAsync(string connectionString, string sql)
        {
            var source = NpgsqlDataSource.Create(connectionString);
            var connection = await source.OpenConnectionAsync();
            var transaction = await connection.BeginTransactionAsync();
            await using var command = new NpgsqlCommand(sql, connection, transaction);
            await command.ExecuteNonQueryAsync();
            return new(source, connection, transaction);
        }

        public async ValueTask DisposeAsync()
        {
            await transaction.DisposeAsync();
            await connection.DisposeAsync();
            await source.DisposeAsync();
        }
    }

    private Task<Holder> HoldKeyAsync(int key, int consumerId = ConsumerId) =>
        Holder.BeginAsync(TestDbContextFactory.ConnectionString, $"SELECT pg_advisory_xact_lock({consumerId}, {key})");

    private const string KeysHeld = """
        SELECT string_agg(classid::int8::text || '/' || objid::int8::text || '/' || objsubid, ',') FROM pg_locks WHERE locktype = 'advisory' AND pid = pg_backend_pid()
        """;

    // Each key has a counter that the handler reads and writes back, so two handlers of one key at the same time lose an update.
    [Theory]
    [InlineData(0)]
    [InlineData(20)]
    public async Task TwoReceivers_NeverOverlapOnAKey(int maxAutoPrepare)
    {
        const int Messages = 300, Keys = 5;
        var counters = Enumerable.Range(0, Keys).Select(_ => Guid.NewGuid()).ToArray();
        foreach (var id in counters) await ExecuteAsync($"INSERT INTO tx_counters VALUES ('{id}', 0)");
        var (running, overlaps) = (new int[Keys], 0);
        var waiting = new ConcurrentQueue<Delivery>();
        var open = Messages + Messages / 5;
        Func<Job, TransactionContext, CancellationToken, ValueTask> handle = async (job, context, ct) =>
        {
            var key = job.Number % Keys;
            if (Interlocked.Increment(ref running[key]) > 1) Interlocked.Increment(ref overlaps);
            var value = (int)(await SqlAsync(context, $"SELECT value FROM tx_counters WHERE id = '{counters[key]}'", ct))!;
            await Task.Delay(job.Number % 4, ct);
            await SqlAsync(context, $"UPDATE tx_counters SET value = {value + 1} WHERE id = '{counters[key]}'", ct);
            Interlocked.Decrement(ref running[key]);
        };
        async Task ReceiveAsync()
        {
            await using var source = Source(maxAutoPrepare);
            var keys = new KeyWaitLog();
            await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
            {
                using var processor = Processor(source, handle, keys: keys);
                while (Volatile.Read(ref open) > 0)
                {
                    if (!waiting.TryDequeue(out var delivery))
                    {
                        await Task.Delay(5);
                        continue;
                    }
                    await processor.ProcessAsync([delivery], default);
                    if (delivery.Settlement == Settlement.Return) waiting.Enqueue(delivery);
                    else Interlocked.Decrement(ref open);
                    Assert.Contains(delivery.Settlement, new[] { Settlement.Return, Settlement.Acknowledge });
                }
            })));
        }
        await using (var first = Source())
        {
            using var any = Processor(first, handle);
            foreach (var delivery in Group(Messages))
            {
                var number = JsonSerializer.Deserialize<Job>(delivery.Body.Span)!.Number;
                delivery.Key = 1_000 + number % Keys;
                waiting.Enqueue(delivery);
                // The broker can deliver a message twice, and both instances then want the key and the marker.
                if (number % 5 == number % 25 / 5) waiting.Enqueue(new() { MessageId = delivery.MessageId, Route = delivery.Route, Body = delivery.Body, Key = delivery.Key });
            }
        }
        Assert.Equal(open, waiting.Count);

        await Task.WhenAll(ReceiveAsync(), ReceiveAsync()).WaitAsync(TimeSpan.FromMinutes(1));

        var updates = 0;
        foreach (var id in counters) updates += await ScalarAsync($"SELECT value FROM tx_counters WHERE id = '{id}'");
        Assert.Equal((Runs: Messages, Overlaps: 0, Updates: Messages), (_calls.Count, overlaps, updates));
    }

    [Fact]
    public async Task FinishedMessage_DoesNotWaitForItsKey()
    {
        await using var source = Source();
        using var processor = Processor(source, WriteAsync, keys: new());
        var group = Keyed(Group(1), 7);
        await processor.ProcessAsync(group, default);
        AssertSettled(group, Settlement.Acknowledge);

        await using var holder = await HoldKeyAsync(7);
        var started = Stopwatch.GetTimestamp();
        await processor.ProcessAsync(group, default);

        Assert.InRange(Stopwatch.GetElapsedTime(started).TotalMilliseconds, 0, 1_000);
        Assert.Equal((Settlement.Acknowledge, true), (group[0].Settlement, group[0].Duplicate));
        Assert.Single(_calls);
    }

    // The batch of the claim fails each time, also while its statements are being prepared, and the worker goes on with its connection.
    [Theory]
    [InlineData(0, 0)]
    [InlineData(20, 0)]
    [InlineData(20, 4)]
    public async Task BusyKey_GoesBackUncounted_WithOneWarningAMinute(int maxAutoPrepare, int before)
    {
        await using var source = Source(maxAutoPrepare);
        var (log, clock, keys) = (new Warnings(), new MovedClock(), new KeyWaitLog());
        using var one = Processor(source, WriteAsync, ShortWait, keys: keys, logger: log, time: clock);
        using var other = Processor(source, WriteAsync, ShortWait, keys: keys, logger: log, time: clock);
        for (var i = 0; i < before; i++) await one.ProcessAsync(Keyed(Group(1), 8), default);
        var group = Keyed(Group(1, 50), 8);
        await using (await HoldKeyAsync(8))
        {
            foreach (var (processor, minutes, lines) in new[] { (one, 0, 1), (one, 0, 1), (other, 0, 1), (other, 2, 2), (one, 2, 2) })
            {
                clock.Ahead = TimeSpan.FromMinutes(minutes);
                await processor.ProcessAsync(group, default).AsTask().WaitAsync(Patience);
                AssertSettled(group, Settlement.Return);
                Assert.Equal(lines, log.Lines.Count);
            }
            Assert.All(log.Lines, line => Assert.Contains("waited 00:00:00.2000000 for its key or for the inbox table", line, StringComparison.Ordinal));
            Assert.Equal(before, _calls.Count);

            // Another key does not wait.
            var free = Keyed(Group(1, 60), 9);
            await one.ProcessAsync(free, default);
            AssertSettled(free, Settlement.Acknowledge);
        }

        await one.ProcessAsync(group, default);
        AssertSettled(group, Settlement.Acknowledge);
        await AssertStoredAsync(group, 1);
        Assert.Equal(2, log.Lines.Count);
    }

    // A migration. The command of the key reads the table too, and a null key does not change that.
    [Theory]
    [InlineData(11, 0)]
    [InlineData(11, 4)]
    [InlineData(null, 0)]
    public async Task LockedInboxTable_IsLogged(int? key, int before)
    {
        await using var source = Source(maxAutoPrepare: 20);
        var log = new Warnings();
        using var processor = Processor(source, WriteAsync, ShortWait, keys: new(), logger: log);
        for (var i = 0; i < before; i++) await processor.ProcessAsync(Keyed(Group(1), key), default);
        var group = Keyed(Group(1, 50), key);
        await using (await Holder.BeginAsync(TestDbContextFactory.ConnectionString, $"LOCK TABLE {TestSchema.In("outbox.inbox_messages")} IN ACCESS EXCLUSIVE MODE"))
        {
            for (var i = 0; i < 2; i++)
            {
                await processor.ProcessAsync(group, default).AsTask().WaitAsync(Patience);
                AssertSettled(group, Settlement.Return);
            }
        }
        Assert.Contains("for the inbox table", Assert.Single(log.Lines), StringComparison.Ordinal);

        await processor.ProcessAsync(group, default);
        AssertSettled(group, Settlement.Acknowledge);
    }

    // The lock is that of the two integers, which cannot meet the locks of the library on one bigint.
    [Theory]
    [InlineData(0)]
    [InlineData(20)]
    public async Task NullKey_TakesNoLock(int maxAutoPrepare)
    {
        await using var source = Source(maxAutoPrepare);
        string? held = null;
        using var processor = Processor(source, async (_, context, ct) => held = await SqlAsync(context, KeysHeld, ct) as string, keys: new());
        foreach (var key in new int?[] { null, -12, null, 13, null, -12 })
        {
            var group = Keyed(Group(1), key);
            await processor.ProcessAsync(group, default);
            AssertSettled(group, Settlement.Acknowledge);
            Assert.Equal(key is null ? null : $"{ConsumerId}/{(uint)key}/2", held);
        }
        // Each ended with its transaction.
        await using var locks = source.CreateCommand($"SELECT count(*)::int FROM pg_locks WHERE locktype = 'advisory' AND classid = {ConsumerId}");
        Assert.Equal(0, await locks.ExecuteScalarAsync());
    }

    // All releases must take the two locks in this order, or a message that is delivered twice during a deployment makes a deadlock.
    [Fact]
    public async Task KeyIsTakenBeforeTheMarker()
    {
        await using var source = Source();
        using var processor = Processor(source, WriteAsync, keys: new());
        var group = Keyed(Group(1), 10);
        Task processing;
        await using (await HoldKeyAsync(10))
        {
            processing = processor.ProcessAsync(group, default).AsTask();
            await WaitForTheKeyAsync();
            // Would wait for the marker of an open transaction, and fail.
            await ExecuteAsync(TestSchema.In($"BEGIN; SET LOCAL lock_timeout = '1s'; INSERT INTO outbox.inbox_messages (message_id, consumer_id) VALUES ('{group[0].MessageId}', {ConsumerId}); ROLLBACK"));
        }
        await processing.WaitAsync(Patience);
        AssertSettled(group, Settlement.Acknowledge);
    }

    private Task WaitForTheKeyAsync() => WaitAsync(async () =>
        await ScalarAsync($"SELECT count(*)::int FROM pg_locks WHERE locktype = 'advisory' AND classid = {ConsumerId} AND NOT granted") == 1);

    // An idle limit, a wait limit, the insert, the old wait limit and the two of the commit, and with a key its command.
    [Theory]
    [InlineData(false, 6)]
    [InlineData(true, 7)]
    public async Task HandlerWithoutKey_SendsNoKeyCommand(bool key, int commands)
    {
        var frames = new PostgresFrames();
        var database = new NpgsqlConnectionStringBuilder(TestDbContextFactory.ConnectionString);
        await using var proxy = PausableTcpProxy.Start(database.Host!, database.Port, frames);
        var settings = MessagingBuilder.WithDefaults(TestDbContextFactory.ConnectionString);
        (settings.Host, settings.Port, settings.SslMode, settings.GssEncryptionMode) = ("127.0.0.1", proxy.Port, SslMode.Disable, GssEncryptionMode.Disable);
        await using var source = NpgsqlDataSource.Create(settings);
        using var processor = Processor(source, static (_, _, _) => default, keys: key ? new() : null);
        await processor.ProcessAsync(Group(1), default);

        var before = frames['E'];
        await processor.ProcessAsync(Keyed(Group(1), key ? 1 : null), default);

        Assert.Equal(commands, frames['E'] - before);
    }

    // The claim is then half prepared, and what Npgsql keeps of it must not reach the next one.
    [Theory]
    [InlineData("stop")]
    [InlineData("connection lost")]
    public async Task ClaimThatEndsWhileItWaitsForTheKey_ReturnsTheMessage_AndTheNextOneWorks(string how)
    {
        await using var proxy = Proxy();
        proxy.RefuseNewConnections(TimeSpan.Zero);
        await using var source = Source(maxAutoPrepare: 20, port: proxy.Port);
        using var stop = new CancellationTokenSource();
        var keys = new KeyWaitLog();
        using var processor = Processor(source, WriteAsync, new() { MarkerWait = TimeSpan.FromMinutes(1), Outage = TimeSpan.Zero }, keys: keys);
        var group = Keyed(Group(1), 14);
        await using (await HoldKeyAsync(14))
        {
            var waiting = processor.ProcessAsync(group, stop.Token).AsTask();
            await WaitForTheKeyAsync();
            if (how == "stop") await stop.CancelAsync();
            else proxy.Cut();
            await waiting.WaitAsync(Patience);
            AssertSettled(group, Settlement.Return);
            // It did not wait for too long, so there is no warning.
            Assert.True(keys.Allows(TimeProvider.System));
        }
        proxy.RefuseNewConnections(TimeSpan.Zero);
        await processor.ProcessAsync(group, default).AsTask().WaitAsync(Patience);
        AssertSettled(group, Settlement.Acknowledge);
        await AssertStoredAsync(group, 1);
    }

#if DEBUG
    [Fact(Skip = "Allocation bound is measured on Release builds only.")]
#else
    [Fact]
#endif
    public async Task KeyOfAClaim_AllocatesNothing()
    {
        await using var source = Source(maxAutoPrepare: 20);
        await using var connection = await source.OpenConnectionAsync();
        using NpgsqlTransactionClaim without = new(TestSchema.Current, ConsumerId, 5_000, 35_000, hasKey: false), with = new(TestSchema.Current, ConsumerId, 5_000, 35_000, hasKey: true);
        var used = new double[3];
        // The distance from the lowest to the highest, so that a kind which is not warm yet hides nothing.
        var extra = await WarmAllocation.MeasureAsync(async () =>
        {
            const int Claims = 300;
            Array.Fill(used, double.MaxValue);
            for (var repeat = 0; repeat < 3; repeat++)
            {
                for (var kind = 0; kind < used.Length; kind++)
                {
                    var before = GC.GetTotalAllocatedBytes(precise: true);
                    for (var i = 0; i < Claims; i++)
                    {
                        await using var transaction = await connection.BeginTransactionAsync();
                        if (!await (kind == 0 ? without : with).TryClaimAsync(connection, transaction, OutboxMessageIds.New(), kind == 1 ? null : i, default)) Assert.Fail("Claimed before.");
                    }
                    used[kind] = Math.Min(used[kind], (GC.GetTotalAllocatedBytes(precise: true) - before) / (double)Claims);
                }
            }
            return used.Max() - used.Min();
        }, 8);
        // Less than the smallest object.
        Assert.True(extra < 8, $"Without a key {used[0]:F1} B, with a null key {used[1]:F1} B, with a key {used[2]:F1} B.");
    }

    [Message("tx.keyed.v1")]
    public sealed record KeyedJob(string? Account);

    public sealed class KeyedHandler : IHandleInTransaction<KeyedJob>, IHandleByKey<KeyedJob, string?>
    {
        public static string? KeyOf(KeyedJob message) => message.Account;

        public ValueTask HandleAsync(KeyedJob message, TransactionContext context, CancellationToken ct) => default;
    }

    // As the host makes them: the class says that it has a key, and all workers of its queue have one warning.
    [Fact]
    public async Task WorkersOfAHandlerWithAKey_LockIt_AndShareTheWarning()
    {
        var log = new Warnings();
        var services = new ServiceCollection();
        services.AddLogging(logging => logging.AddProvider(log)).AddTestSchema().AddOutboxStorageLayout(TestLayout.Current);
        services.AddMessaging(m => m.ForService("keys").UseNpgsql(TestDbContextFactory.ConnectionString).UseRabbitMq("amqp://nowhere").AddHandler<KeyedHandler>());
        await using var provider = services.BuildServiceProvider();
        var endpoint = Assert.Single(provider.GetRequiredService<HandlerEndpoints>().All);
        var delivery = new Delivery
        {
            MessageId = OutboxMessageIds.New(), Route = Assert.Single(endpoint.Routes.Values), Body = JsonSerializer.SerializeToUtf8Bytes(new KeyedJob("7-3"), JsonSerializerOptions.Web),
        };
        delivery.Route.ReadKey(delivery);
        var key = KeyHash.Of(KeyHash.Seed(TestSchema.Current), "7-3");
        using var one = endpoint.CreateProcessor(ShortWait);
        using var other = endpoint.CreateProcessor(ShortWait);
        await using (await HoldKeyAsync(key, endpoint.ConsumerId))
        {
            foreach (var processor in new[] { one, other })
            {
                await processor.ProcessAsync([delivery], default);
                Assert.Equal(Settlement.Return, delivery.Settlement);
            }
        }
        Assert.Contains(nameof(KeyedHandler), Assert.Single(log.Lines), StringComparison.Ordinal);
        await one.ProcessAsync([delivery], default);
        Assert.Equal(Settlement.Acknowledge, delivery.Settlement);
    }
}
