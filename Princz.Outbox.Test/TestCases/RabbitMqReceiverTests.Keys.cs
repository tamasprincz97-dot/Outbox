using System.Collections.Concurrent;
using System.Diagnostics;
using Npgsql;
using Princz.Messaging;
using Princz.Messaging.RabbitMq;
using Princz.Outbox.Test.TestUtils;
using RabbitMQ.Client;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

// Handlers with a key: one message of each key at a time, and nothing kept however a message or a session ends.
public sealed partial class RabbitMqReceiverTests
{
    // Each lost connection counts an attempt for every message without an answer.
    private RabbitMqQueue Patient => Queue with { DeliveryLimit = 1_000, RetryMinimum = TimeSpan.FromMilliseconds(10), RetryMaximum = TimeSpan.FromMilliseconds(50) };

    private HandlerRoute<Job> KeyedRoute(Func<Job, MessageContext, CancellationToken, ValueTask> handle, Func<int, int?> key) => new(new Handler<Job>((job, context, ct) =>
    {
        _calls.Enqueue(job.Number);
        return handle(job, context, ct);
    }), Json) { KeyOf = message => key(((Job)message).Number) };

    private async Task CreateVersionsAsync(int rows)
    {
        await ExecuteAsync("CREATE TABLE IF NOT EXISTS key_rows (id int PRIMARY KEY, version int NOT NULL); TRUNCATE key_rows");
        await ExecuteAsync($"INSERT INTO key_rows SELECT i, 0 FROM generate_series(0, {rows - 1}) i");
    }

    private static async Task<int> VersionAsync(NpgsqlDataSource source, int row, CancellationToken ct)
    {
        await using var command = source.CreateCommand($"SELECT version FROM key_rows WHERE id = {row}");
        return (int)(await command.ExecuteScalarAsync(ct))!;
    }

    private async Task<int> SumOfVersionsAsync() => int.Parse(Assert.Single(await RowsAsync("SELECT sum(version)::text FROM key_rows WHERE $1 IS NOT NULL", [])), System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>A group commits in one batch, so its rows have one transaction.</summary>
    private async Task<int> BatchesAsync(Guid[] ids) => (await RowsAsync("SELECT DISTINCT xmin::text FROM receiver_effects WHERE message_id = ANY($1)", ids)).Count;

    private static void AssertNothingIsKept(RabbitMqReceiver receiver, CountingArrayPool bodies) => Assert.Equal((0, 0, 0), (bodies.Held, bodies.WrongReturns, receiver.Keys!.Count));

    // All of them change one row by its version. Without the key each run beside another one is for nothing: 31 to 41 runs.
    [Fact]
    public async Task SixteenMessages_OfOneKey_RunOnceEach()
    {
        await using var source = Source();
        await CreateVersionsAsync(1);
        await DeclareAsync();
        var ids = await PublishAsync(Enumerable.Range(0, 16));
        var log = new ListLogger();
        await using var receiver = Create(source, KeyedRoute(async (job, context, ct) =>
        {
            var version = await VersionAsync(source, 0, ct);
            context.ExecuteOne($"UPDATE key_rows SET version = {version + 1} WHERE id = 0 AND version = {version}");
            await Record(job, context);
        }, _ => 0), workers: 8, group: 16, logger: log);
        await receiver.StartAsync(default);
        await CommittedAsync(ids);
        await receiver.StopAsync(default);

        // As received, because none failed.
        Assert.Equal(Enumerable.Range(0, 16), _calls);
        Assert.Equal((16, 16), (await SumOfVersionsAsync(), await BatchesAsync(ids)));
        Assert.Empty(log.Lines);
        await AssertStoredOnceAsync(ids);
        await AssertQueuesAsync(waiting: 0, dead: 0);
    }

    [Fact]
    public async Task SixteenKeys_ShareOneBatch()
    {
        await using var source = Source();
        await DeclareAsync();
        var all = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var receiver = Create(source, KeyedRoute(async (job, context, ct) =>
        {
            if (job.Number < 0) await all.Task.WaitAsync(Patience, ct);
            await Record(job, context);
        }, number => number), workers: 1, group: 16, prefetch: 32);
        await receiver.StartAsync(default);
        await PublishAsync([-1]);
        await Polling.WaitUntil(() => _calls.Count == 1);
        var ids = await PublishAsync(Enumerable.Range(0, 16));
        await Polling.WaitUntil(() => receiver.Session!.OutstandingCount == 17);
        all.SetResult();
        await CommittedAsync(ids);
        await receiver.StopAsync(default);
        Assert.Equal((17, 1), (_calls.Count, await BatchesAsync(ids)));
    }

    // Each message adds 1 to the row of its key with a plain read and write, so two that are in work together until the commit lose one.
    [Theory]
    [InlineData(16, null, 1)]
    [InlineData(1, null, 2)]
    [InlineData(16, 40, 3)]
    public async Task Keys_AreNeverTwiceInWork_ThroughLossesAndFailures(int group, int? most, int seed)
    {
        const int Keys = 12, Messages = 3_000;
        // One third belongs to one key.
        static int Key(int number) => number % 3 == 0 ? 0 : number % Keys;
        var uri = new Uri(broker.ConnectionString);
        await using var proxy = PausableTcpProxy.Start(uri.Host, uri.Port);
        await using var source = Source();
        await CreateVersionsAsync(Keys);
        await Patient.DeclareAsync(_channel, [_name], default);
        var ids = new Guid[Messages];
        for (var i = 0; i < Messages; i++)
        {
            ids[i] = OutboxMessageIds.New();
            await PublishRawAsync(ids[i].ToString("D"), _name, System.Text.Encoding.UTF8.GetBytes($"{{\"Number\":{i}}}"), confirm: false);
        }

        var random = new Random(seed);
        var bodies = new CountingArrayPool();
        int losses = 0, stops = 0, overlaps = 0;
        var inWork = new int[Keys];
        var route = KeyedRoute(async (job, context, ct) =>
        {
            var key = Key(job.Number);
            if (Interlocked.Increment(ref inWork[key]) > 1) Interlocked.Increment(ref overlaps);
            try
            {
                var dice = new Random((seed * 100_000) + _calls.Count);
                var version = await VersionAsync(source, key, ct);
                if (dice.Next(20) == 0) throw new InvalidOperationException("Sometimes.");
                if (dice.Next(10) == 0) await Task.Delay(dice.Next(15), ct);
                context.Execute($"UPDATE key_rows SET version = {version + 1} WHERE id = {key}");
                await Record(job, context);
            }
            finally { Interlocked.Decrement(ref inWork[key]); }
        }, number => Key(number));
        RabbitMqReceiver Next() => Create(source, route, workers: 8, group, port: proxy.Port, queue: Patient, bodies: bodies, most: most);

        var started = Stopwatch.StartNew();
        while ((await MarkersAsync(ids)).Count < Messages)
        {
            Assert.True(started.Elapsed < TimeSpan.FromMinutes(3), "Not done in time.");
            await using var receiver = Next();
            await receiver.StartAsync(default);
            for (var loss = random.Next(4); loss > 0; loss--, losses++)
            {
                await Task.Delay(random.Next(20, 250));
                if (random.Next(2) == 0) proxy.Cut();
                else receiver.Session?.Lose(null);
            }
            await Task.Delay(random.Next(20, 400));
            // Every third stop does not wait for its handlers.
            await receiver.StopAsync(new CancellationToken(canceled: ++stops % 3 == 0)).WaitAsync(Patience);
            AssertNothingIsKept(receiver, bodies);
        }
        // What was committed without an answer.
        await using (var last = Next())
        {
            await last.StartAsync(default);
            await AssertQueuesAsync(waiting: 0, dead: 0);
            await last.StopAsync(default);
            AssertNothingIsKept(last, bodies);
        }

        output.WriteLine($"{_calls.Count} runs, {losses} losses, {stops} stops, at most {bodies.Most} arrays, {started.Elapsed.TotalSeconds:F0} s");
        Assert.Equal((0, Messages), (overlaps, await SumOfVersionsAsync()));
        Assert.True(losses > 0 && stops > 1);
        if (most is not null) Assert.InRange(bodies.Most, 1, most.Value);
        await AssertStoredOnceAsync(ids);
    }

    // Everything that a session has received waits for the key of the one that runs.
    [Fact]
    public async Task Reconnects_WhileAKeyIsBusy_KeepNoMoreArrays()
    {
        const int Prefetch = 32;
        var uri = new Uri(broker.ConnectionString);
        await using var proxy = PausableTcpProxy.Start(uri.Host, uri.Port);
        await using var source = Source();
        await Patient.DeclareAsync(_channel, [_name], default);
        var ids = await PublishAsync(Enumerable.Range(0, 60));
        var bodies = new CountingArrayPool();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var keys = 0;
        await using var receiver = Create(source, KeyedRoute(async (job, context, ct) =>
        {
            await release.Task.WaitAsync(Patience, ct);
            await Record(job, context);
        }, _ => { Interlocked.Increment(ref keys); return 1; }), workers: 4, group: 8, port: proxy.Port, queue: Patient, bodies: bodies);
        await receiver.StartAsync(default);

        var held = new List<int>();
        for (var loss = 0; loss <= 4; loss++)
        {
            if (loss > 0) proxy.Cut();
            await Polling.WaitUntil(() => Volatile.Read(ref keys) == (loss + 1) * Prefetch);
            held.Add(bodies.Held);
        }
        output.WriteLine("Arrays held at first and after each loss: " + string.Join(' ', held));
        Assert.Equal([Prefetch, Prefetch + 1, Prefetch + 1, Prefetch + 1, Prefetch + 1], held);
        Assert.Single(_calls);

        release.SetResult();
        await CommittedAsync(ids);
        await AssertQueuesAsync(waiting: 0, dead: 0);
        await receiver.StopAsync(default);
        await AssertStoredOnceAsync(ids);
        AssertNothingIsKept(receiver, bodies);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Stop_GivesBackWhatWaits_Uncounted(bool canceled)
    {
        await using var source = Source();
        await DeclareAsync();
        var ids = await PublishAsync(Enumerable.Range(0, 20));
        var bodies = new CountingArrayPool();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var keys = 0;
        await using var receiver = Create(source, KeyedRoute(async (job, context, ct) =>
        {
            await release.Task.WaitAsync(Patience, ct);
            await Record(job, context);
        }, _ => { Interlocked.Increment(ref keys); return 1; }), workers: 2, group: 4, bodies: bodies);
        await receiver.StartAsync(default);
        await Polling.WaitUntil(() => Volatile.Read(ref keys) == 8);
        var session = receiver.Session!;

        var stop = receiver.StopAsync(new CancellationToken(canceled));
        if (!canceled)
        {
            // Time for the cancel, as in MoreCleanStopsThanTheLimit.
            await Task.Delay(300);
            Assert.False(stop.IsCompleted);
            release.SetResult();
        }
        await stop.WaitAsync(Patience);

        AssertNothingIsKept(receiver, bodies);
        Assert.Null(session.LostBecause);
        var done = canceled ? 0 : 1;
        Assert.Equal(done, (await MarkersAsync(ids)).Count);
        await AssertQueuesAsync(waiting: 20 - done, dead: 0);
        for (var i = done; i < 20; i++) Assert.Equal(0, DeliveryCount(await GetAsync(Queue.Name)));
    }

    // The cancel of the consumer has no answer, so the end of the session gives up in the middle, while the handler does not listen.
    [Fact]
    public async Task StopWhileTheBrokerIsSilent_KeepsNothingThatWaits()
    {
        var uri = new Uri(broker.ConnectionString);
        await using var proxy = PausableTcpProxy.Start(uri.Host, uri.Port);
        await using var source = Source();
        await DeclareAsync();
        await PublishAsync(Enumerable.Range(0, 8));
        var bodies = new CountingArrayPool();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var keys = 0;
        await using var receiver = Create(source, KeyedRoute(async (_, _, _) => await release.Task, _ => { Interlocked.Increment(ref keys); return 1; }),
            workers: 2, group: 4, port: proxy.Port, abortWait: Patience, bodies: bodies);
        try
        {
            await receiver.StartAsync(default);
            await Polling.WaitUntil(() => Volatile.Read(ref keys) == 8);
            var session = receiver.Session!;
            proxy.PauseAtOnce();

            await receiver.StopAsync(new CancellationToken(canceled: true)).WaitAsync(Patience);

            Assert.NotNull(session.LostBecause);
            Assert.Equal((1, 1), (bodies.Held, receiver.Keys!.Count));
            release.SetResult();
            await Polling.WaitUntil(() => bodies.Held == 0);
            AssertNothingIsKept(receiver, bodies);
            Assert.Single(_calls);
        }
        finally { release.TrySetResult(); }
    }

    // The channel lives on, and with it the message that runs.
    [Fact]
    public async Task ConsumerCanceledByTheBroker_KeepsNothingThatWaits_AndTheKeyGoesOn()
    {
        await using var source = Source();
        await DeclareAsync();
        await PublishAsync(Enumerable.Range(0, 8));
        var bodies = new CountingArrayPool();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var keys = 0;
        await using var receiver = Create(source, KeyedRoute(async (job, context, ct) =>
        {
            await release.Task.WaitAsync(Patience, ct);
            await Record(job, context);
        }, _ => { Interlocked.Increment(ref keys); return 1; }), workers: 2, group: 4, bodies: bodies);
        await receiver.StartAsync(default);
        await Polling.WaitUntil(() => Volatile.Read(ref keys) == 8);
        var old = receiver.Session!;

        await _channel.QueueDeleteAsync(Queue.Name);
        await Polling.WaitUntil(() => receiver.Session is { } session && !ReferenceEquals(session, old));
        Assert.Equal((1, 1), (bodies.Held, receiver.Keys!.Count));
        var ids = await PublishAsync(Enumerable.Range(8, 6));
        await Polling.WaitUntil(() => Volatile.Read(ref keys) == 14);
        Assert.Equal([0], _calls);

        release.SetResult();
        await CommittedAsync(ids);
        await receiver.StopAsync(default);
        Assert.Equal([0, 8, 9, 10, 11, 12, 13], _calls);
        await AssertStoredOnceAsync(ids);
        AssertNothingIsKept(receiver, bodies);
    }

    [Theory]
    [InlineData("success")]
    [InlineData("failure")]
    [InlineData("unreadable")]
    [InlineData("no key")]
    [InlineData("given back")]
    [InlineData("spare")]
    public async Task EveryEnd_FreesKeyAndArray(string end)
    {
        var uri = new Uri(broker.ConnectionString);
        await using var proxy = PausableTcpProxy.Start(uri.Host, uri.Port);
        await using var source = Source();
        var queue = Queue with { DeliveryLimit = 1 };
        await queue.DeclareAsync(_channel, [_name], default);
        var bodies = new CountingArrayPool();
        var gone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var keys = new ConcurrentQueue<int>();
        await using var receiver = Create(source, KeyedRoute(async (job, context, _) =>
        {
            if (job.Number == 0)
            {
                var run = _calls.Count(number => number == 0);
                if (end is "failure" or "spare" && run == 1) throw new FormatException();
                if (end == "given back" && run <= 3) throw new NpgsqlException("away", new IOException());
                if (end == "spare" && run == 2)
                {
                    proxy.Cut();
                    await gone.Task;
                    throw new FormatException();
                }
            }
            await Record(job, context);
        }, number =>
        {
            keys.Enqueue(number);
            return end == "no key" && number == 0 ? throw new InvalidOperationException("No key.") : 1;
        }), workers: 2, group: 4, port: proxy.Port, queue: queue, bodies: bodies);
        try
        {
            await receiver.StartAsync(default);
            var id = OutboxMessageIds.New();
            await PublishRawAsync(id.ToString("D"), _name, end == "unreadable" ? "{"u8.ToArray() : "{\"Number\":0}"u8.ToArray());
            if (end is "unreadable" or "no key" or "spare")
            {
                Assert.Equal(id.ToString("D"), (await GetAsync(Queue.DeadLetterName)).BasicProperties.MessageId);
                // A spare delivery has none: nothing of it is decoded, and it does not wait for the handler that is gone.
                Assert.Equal(end == "unreadable" ? [] : [0, 0], keys);
                Assert.Equal(end == "spare" ? 2 : 0, _calls.Count);
                gone.SetResult();
            }
            else
            {
                await CommittedAsync([id]);
                Assert.Equal(end switch { "success" => 1, "failure" => 2, _ => 4 }, _calls.Count);
                Assert.Equal(_calls.Count, keys.Count);
            }
            // The same key, in the same pooled objects.
            var ids = await PublishAsync(Enumerable.Range(1, 12));
            await CommittedAsync(ids);
            await AssertQueuesAsync(waiting: 0, dead: 0);
            await receiver.StopAsync(default);
            await AssertStoredOnceAsync(ids);
            AssertNothingIsKept(receiver, bodies);
        }
        finally { gone.TrySetResult(); }
    }

    // It can commit nothing any more, so its key is free when its message has its answer. Its array is not, and the limit knows that.
    [Theory]
    [InlineData(null)]
    [InlineData(3)]
    public async Task LeftBehind_LetsTheNextOneRun(int? most)
    {
        await using var source = Source();
        await DeclareAsync();
        var ids = await PublishAsync(Enumerable.Range(0, 6));
        var bodies = new CountingArrayPool();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var receiver = Create(source, KeyedRoute(async (job, context, _) =>
        {
            await Record(job, context);
            if (job.Number == 0 && _calls.Count == 1) await release.Task;
        }, _ => 7), workers: 2, group: 4, abortWait: TimeSpan.FromMilliseconds(300), timeout: TimeSpan.FromMilliseconds(300), bodies: bodies, most: most);
        try
        {
            await receiver.StartAsync(default);
            await CommittedAsync(ids);
            await AssertQueuesAsync(waiting: 0, dead: 0);
            Assert.Equal((1, 0), (bodies.Held, receiver.Keys!.Count));

            release.SetResult();
            await Polling.WaitUntil(() => bodies.Held == 0);
            var later = await PublishAsync([10, 11, 12]);
            await CommittedAsync(later);
            await receiver.StopAsync(default);
            Assert.Equal([0, 1, 2, 3, 4, 5], _calls.Take(7).Distinct().Order());
            Assert.Equal(7 + 3, _calls.Count);
            await AssertStoredOnceAsync([.. ids, .. later]);
            AssertNothingIsKept(receiver, bodies);
            if (most is not null) Assert.InRange(bodies.Most, 1, most.Value);
        }
        finally { release.TrySetResult(); }
    }

    [Fact]
    public async Task NullKey_WaitsForNobody()
    {
        await using var source = Source();
        await DeclareAsync();
        var ids = await PublishAsync(Enumerable.Range(0, 4));
        var bodies = new CountingArrayPool();
        var together = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var receiver = Create(source, KeyedRoute(async (job, context, ct) =>
        {
            if (_calls.Count == 4) together.TrySetResult();
            await together.Task.WaitAsync(Patience, ct);
            await Record(job, context);
        }, _ => null), workers: 4, group: 1, bodies: bodies);
        await receiver.StartAsync(default);
        await CommittedAsync(ids);
        await receiver.StopAsync(default);
        Assert.Equal(4, _calls.Count);
        AssertNothingIsKept(receiver, bodies);
    }

    [Fact]
    public async Task CompressedBody_HasAKey()
    {
        await using var source = Source();
        await CreateVersionsAsync(2);
        await DeclareAsync();
        var ids = new List<Guid>();
        for (var i = 0; i < 16; i++) ids.Add(await PublishCompressedAsync(Compress(JsonZstd.Current, i)));
        var bodies = new CountingArrayPool();
        var route = KeyedRoute(async (job, context, ct) =>
        {
            var version = await VersionAsync(source, job.Number % 2, ct);
            context.Execute($"UPDATE key_rows SET version = {version + 1} WHERE id = {job.Number % 2}");
            await Record(job, context);
        }, number => number % 2);
        route.Decoder = (IOutboxContentDecoder)JsonZstd.Serializer(JsonZstd.Current);
        await using var receiver = Create(source, route, workers: 8, group: 4, bodies: bodies);
        await receiver.StartAsync(default);
        await CommittedAsync([.. ids]);
        await receiver.StopAsync(default);
        Assert.Equal((16, 16), (_calls.Count, await SumOfVersionsAsync()));
        await AssertStoredOnceAsync([.. ids]);
        AssertNothingIsKept(receiver, bodies);
    }

    [Fact]
    public async Task Filter_RunsAroundAKeyedHandler()
    {
        await using var source = Source();
        await CreateVersionsAsync(1);
        await DeclareAsync();
        var ids = await PublishAsync(Enumerable.Range(0, 16));
        var bodies = new CountingArrayPool();
        var (filtered, keyed) = (new ConcurrentQueue<object>(), new ConcurrentQueue<object>());
        var route = KeyedRoute(async (job, context, ct) =>
        {
            var version = await VersionAsync(source, 0, ct);
            context.Execute($"UPDATE key_rows SET version = {version + 1} WHERE id = 0");
            await Record(job, context);
        }, _ => 1);
        var keyOf = route.KeyOf!;
        route.KeyOf = message =>
        {
            keyed.Enqueue(message);
            return keyOf(message);
        };
        route.Filters = TestFilter.Around(Queue.Name, async (message, context, next) =>
        {
            filtered.Enqueue(message);
            if (((Job)message).Number % 4 == 3) context.Skip("every fourth");
            else await next.InvokeAsync();
        });
        await using var receiver = Create(source, route, workers: 8, group: 4, bodies: bodies);
        await receiver.StartAsync(default);
        await CommittedAsync(ids);
        await receiver.StopAsync(default);
        Assert.Equal((12, 12), (_calls.Count, await SumOfVersionsAsync()));
        // One object for the key, the filter and the handler.
        Assert.Equal(keyed, filtered, ReferenceEqualityComparer.Instance);
        await AssertStoredOnceAsync([.. ids.Where((_, i) => i % 4 != 3)]);
        AssertNothingIsKept(receiver, bodies);
    }
}
