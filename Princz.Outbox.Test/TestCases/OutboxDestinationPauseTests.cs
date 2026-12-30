using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Princz.Outbox.Persistence.EFCore;
using Princz.Outbox.Persistence.Npgsql;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using Xunit;
using Xunit.Abstractions;

namespace Princz.Outbox.Test.TestCases;

/// <summary>
/// A destination that hangs, with the workers, PostgreSQL and an imitated broker: the tests of section 11 in
/// docs/design/2026-12-29-step-6-isolation.md, whose numbers the names carry. The times of the pause are a tenth of the real ones or less.
/// </summary>
public abstract class OutboxDestinationPauseTests(LayoutDatabases databases, OutboxStorageLayout layout, ITestOutputHelper output)
    : LayoutDbTestBase(databases, layout)
{
    private const int Hung = 9988, Healthy = 9989, Other = 9990;
    private static readonly string Mark = $"Paused: type {Hung}";

    [Theory]
    [InlineData(100, false)]
    [InlineData(2000, false)]
    [InlineData(100, true)]
    public async Task T1_FirstBatchOfOnlyHangingRows_DoesNotHoldBackTheHealthyOnes(int limitMilliseconds, bool afterAnOutage)
    {
        await SeedAsync((Hung, 100), (Healthy, 800));
        var broker = new ImitatedBroker();
        broker.Set(Hung, Way.Hangs);
        if (afterAnOutage) broker.Everything = Way.BrokerSilent;
        await using var host = await StartAsync(broker, o => o.DestinationTimeout = TimeSpan.FromMilliseconds(limitMilliseconds));
        if (afterAnOutage)
        {
            await Polling.WaitUntil(() => host.State.OutageSince is not null, "the outage is seen");
            Assert.Equal(0, await CountAsync("error IS NOT NULL OR retry_count > 0"));
            broker.Everything = Way.Answers;
        }

        await UntilAsync($"{OfType(Healthy)} AND processed_on_utc IS NULL", 0, "the healthy rows are sent");
        await UntilAsync($"error = '{Mark}' AND retry_count = 0 AND next_retry_at > now() + interval '10 minutes'", 100, "the others wait");
        Assert.Null(host.State.OutageSince);
        // One window of sends at most, and one more for the batches of the outage before.
        Assert.InRange(broker.SentTo(Hung, probes: false), 1, 16 * (afterAnOutage ? 20 : 1));
    }

    [Fact]
    public async Task T2_HangBesideHealthyTypes_SpendsNothing_WritesNothing_AndEndsInOrder()
    {
        await SeedAsync((Hung, 300), (Healthy, 300));
        await ExecuteAsync($"UPDATE {Tables.State} SET retry_count = 2, error = 'before', next_retry_at = now() + interval '1 second' " +
            $"WHERE id IN (SELECT id FROM {Tables.FirstInsert} WHERE type_id = {Hung} ORDER BY id DESC LIMIT 20)");
        var broker = new ImitatedBroker();
        broker.Set(Hung, Way.Answers, TimeSpan.FromMilliseconds(20));
        await using var host = await StartAsync(broker);
        await Polling.WaitUntil(() => broker.Taken.Count > 40, "sends are in flight");
        broker.Set(Hung, Way.Hangs);
        await Polling.WaitUntil(() => host.Isolation.Of(Hung).IsPaused, "the pause starts");
        await Task.Delay(300);
        var sentAtTheStart = broker.SentTo(Hung, probes: false);

        // A normal retry of another type goes on beside the probes.
        await SeedMoreAsync((Healthy, 5));
        await UntilAsync($"{OfType(Healthy)} AND processed_on_utc IS NULL", 0, "the healthy rows are sent");
        await UntilAsync($"processed_on_utc IS NULL AND error IS DISTINCT FROM '{Mark}'", 0, "every other row waits");
        Assert.Equal(0, await CountAsync("retry_count NOT IN (0, 2)"));
        await SeedMoreAsync((Hung, 30));
        await UntilAsync($"processed_on_utc IS NULL AND error IS DISTINCT FROM '{Mark}'", 0, "new rows wait too");

        var before = await VersionsAsync();
        var probes = broker.SentTo(Hung, probes: true);
        await Polling.WaitUntil(() => broker.SentTo(Hung, probes: true) >= probes + 3, "three probes");
        Assert.Equal(before, await VersionsAsync());
        Assert.Equal(sentAtTheStart, broker.SentTo(Hung, probes: false));
        // Each silent probe takes another row.
        Assert.Equal(broker.SentTo(Hung, probes: true), broker.Sends.Where(s => s.IsProbe).Select(s => s.Id).Distinct().Count());

        broker.Set(Hung, Way.Answers);
        await UntilAsync("processed_on_utc IS NULL", 0, "everything is sent");
        Assert.Equal(20, await CountAsync("retry_count = 2"));
        Assert.Equal(0, await CountAsync("retry_count NOT IN (0, 2)"));
        Assert.False(host.Isolation.Of(Hung).IsPaused);
    }

    [Fact]
    public async Task T3_ShortStopsOfTheWholeBroker_PauseNothing()
    {
        var broker = new ImitatedBroker();
        await SeedAsync((Hung, 1));
        await using var host = await StartAsync(broker);
        for (var i = 0; i < 20; i++)
        {
            broker.Everything = Way.BrokerSilent;
            await SeedMoreAsync((Hung, 20), (Healthy, 20));
            await Task.Delay(150);
            broker.Everything = Way.Answers;
            Assert.False(host.Isolation.Of(Hung).IsPaused || host.Isolation.Of(Healthy).IsPaused);
            Assert.Equal(0, await CountAsync("error IS NOT NULL OR retry_count > 0"));
        }
        await UntilAsync("processed_on_utc IS NULL", 0, "everything is sent");
        Assert.Equal(0, await CountAsync("retry_count > 0"));
        Assert.DoesNotContain(broker.Sends, s => s.IsProbe);
    }

    // 3 and 6 seconds against a limit of 1 second, at a tenth of the time.
    [Theory]
    [InlineData(300)]
    [InlineData(600)]
    public async Task T4_SlowBroker_LosesNoAttempts_AndDoesNotStayPaused(int milliseconds)
    {
        await SeedAsync((Hung, 40));
        var broker = new ImitatedBroker();
        broker.Set(Hung, Way.Answers, TimeSpan.FromMilliseconds(milliseconds));
        await using var host = await StartAsync(broker);

        await UntilAsync("processed_on_utc IS NULL", 0, "everything is sent");
        Assert.Equal(0, await CountAsync("retry_count > 0"));
        Assert.False(host.Isolation.Of(Hung).IsPaused);
        // The limit has followed, so the next rows are confirmed at the first send.
        var probes = broker.SentTo(Hung, probes: true);
        await SeedMoreAsync((Hung, 16));
        await UntilAsync("processed_on_utc IS NULL", 0, "later rows are sent");
        Assert.Equal(probes, broker.SentTo(Hung, probes: true));
    }

    [Fact]
    public async Task T5_OneBadMessage_ReachesTheDeadLetters_WhileTheOthersGoOn()
    {
        var bad = (await SeedAsync((Hung, 40)))[5];
        var broker = new ImitatedBroker();
        broker.Messages[bad] = Way.Hangs;
        await using var host = await StartAsync(broker, static o => o.PublishBatchTimeout = TimeSpan.FromSeconds(1));

        var deadline = DateTime.UtcNow.AddSeconds(40);
        while (await CountAsync("failed_permanently_on_utc IS NOT NULL") == 0)
        {
            Assert.True(DateTime.UtcNow < deadline, "The bad message never became a dead letter.");
            await SeedMoreAsync((Hung, 5));
            await Task.Delay(50);
        }
        await UntilAsync("processed_on_utc IS NULL AND failed_permanently_on_utc IS NULL", 0, "the others are sent");
        Assert.Equal(1, await CountAsync($"id = '{bad}' AND failed_permanently_on_utc IS NOT NULL"));
        Assert.Equal(1, await CountAsync("retry_count > 0"));
    }

    [Fact]
    public async Task T5_OnlyMessageOfItsType_WaitsAndSpendsNothing()
    {
        await SeedAsync((Hung, 1), (Healthy, 10));
        var broker = new ImitatedBroker();
        broker.Set(Hung, Way.Hangs);
        await using var host = await StartAsync(broker);
        await Polling.WaitUntil(() => broker.SentTo(Hung, probes: true) >= 4, "four probes of the one row");
        Assert.Equal(1, await CountAsync($"error = '{Mark}' AND retry_count = 0"));
        broker.Set(Hung, Way.Answers);
        await UntilAsync("processed_on_utc IS NULL", 0, "the row is sent");
    }

    [Theory]
    [InlineData(200)]
    [InlineData(1)]
    public async Task T6_AnotherDispatcherThatHasAWay_SendsWhatTheFirstPutOff(int rows)
    {
        await SeedAsync((Hung, rows));
        var without = new ImitatedBroker();
        without.Set(Hung, Way.Hangs);
        await using var first = await StartAsync(without);
        await UntilAsync($"error = '{Mark}'", rows, "the first dispatcher has put them off");

        // It never used the destination, so it knows of no pause.
        var with = new ImitatedBroker();
        await using var second = await StartAsync(with);
        await UntilAsync("processed_on_utc IS NULL", 0, "the second dispatcher sends them");
        Assert.Equal(rows, with.Taken.Distinct().Count());
        Assert.Equal(0, await CountAsync("retry_count > 0"));
        await Polling.WaitUntil(() => !first.Isolation.Of(Hung).IsPaused, "the first one's pause ends without rows");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task T7_RestartAndCrashDuringThePause_LeaveNothingBehind(bool crash)
    {
        await SeedAsync((Hung, 150), (Healthy, 20));
        var broker = new ImitatedBroker();
        broker.Set(Hung, Way.Hangs);
        await using (var first = await StartAsync(broker))
        {
            await UntilAsync($"error = '{Mark}'", 150, "the rows are put off");
            if (crash)
            {
                await Polling.WaitUntil(() => broker.SentTo(Hung, probes: true) > 0, "a probe runs");
                await ExecuteAsync($"SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE application_name = '{first.Name}'");
            }
        }
        broker.Set(Hung, Way.Answers);
        await using var second = await StartAsync(broker);
        await UntilAsync("processed_on_utc IS NULL", 0, "the next process sends them");
        Assert.Equal(0, await CountAsync("retry_count > 0"));
    }

    [Fact]
    public async Task T8_ConfirmationAfterTheLimit_IsNotStored_ByItself()
    {
        var id = (await SeedAsync((Hung, 1)))[0];
        var broker = new ImitatedBroker();
        broker.Set(Hung, Way.Answers, TimeSpan.FromMilliseconds(700));
        await using var host = await StartAsync(broker, static o => o.IsolationTimes = Times with { Probes = [TimeSpan.FromMinutes(1)] });
        await UntilAsync($"error = '{Mark}'", 1, "the row is put off");
        await UntilAsync("processed_on_utc IS NOT NULL", 1, "the probe that the late answer started stores it");
        // The late copy, and the one whose confirmation counts.
        Assert.Equal([id, id], broker.Taken);
        Assert.Equal([false, true], broker.Sends.Select(s => s.IsProbe));
    }

    [Fact]
    public async Task T13_EarlyClaim_ReadsALongBacklogOfAnotherDestinationOnce()
    {
        const int Backlog = 300_000;
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = PooledStore(source);
        await ExecuteAsync(Tables.Truncate);
        await SeedWaitingAsync(Other, Backlog, "Paused: other", "now() + interval '10 minutes' + g * interval '1 microsecond'");
        await SeedWaitingAsync(Hung, 25, Mark, "now() + interval '20 minutes'");
        await ExecuteAsync($"ANALYZE {Tables.State}");

        // The probe: four turns to the first row of its own, each looking at the next 100,000.
        OutboxEarlyPosition? at = null;
        var turns = 0;
        long first = 0;
        while (true)
        {
            var pages = await PagesAsync(source, 1, Mark, [], at);
            output.WriteLine($"{Layout}: probe turn {turns + 1}: {pages} pages");
            if (turns++ == 0) first = pages;
            var claim = await store.ClaimEarlyAsync(1, Mark, [], at);
            var found = claim.Batch.Messages.Count;
            await claim.Batch.DisposeAsync();
            at = claim.Reached;
            if (found > 0) break;
            Assert.NotNull(at);
            Assert.True(turns < 10);
        }
        Assert.Equal(4, turns);
        // The next probe and the release go on from there.
        var next = await PagesAsync(source, 1, Mark, [], at);
        var release = await PagesAsync(source, 10, Mark, [], at);
        // A sweep that leaves the other destination's rows out finds nothing in its part.
        var sweep = await PagesAsync(source, 1, null, ["Paused: other", Mark], null);
        output.WriteLine($"{Layout}: next probe {next}, release {release}, empty sweep {sweep} pages");
        Assert.InRange(next, 1, 60);
        Assert.InRange(release, 1, 60);
        // One bounded part, not the whole table: a third of the rows costs about what the probe's first turn cost.
        Assert.InRange(sweep, 1, first * 2);
        var swept = await store.ClaimEarlyAsync(1, null, ["Paused: other", Mark], null);
        Assert.Equal((0, false, true), (swept.Batch.Messages.Count, swept.Found, swept.Reached is not null));
        await swept.Batch.DisposeAsync();
    }

    [Fact]
    public async Task T13_ManyRowsWithTheSameTime_AreAllFound()
    {
        const int Rows = 250;
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = PooledStore(source);
        await ExecuteAsync(Tables.Truncate);
        await SeedWaitingAsync(Hung, Rows, Mark, "date_trunc('hour', now()) + interval '3 hours'");
        await SeedWaitingAsync(Other, Rows, "Paused: other", "date_trunc('hour', now()) + interval '3 hours'");

        var found = new HashSet<Guid>();
        OutboxEarlyPosition? at = null;
        do
        {
            var claim = await store.ClaimEarlyAsync(7, Mark, [], at);
            await using var batch = claim.Batch;
            Assert.All(batch.Messages, m => Assert.True(m.TypeId == Hung && found.Add(m.Id)));
            at = claim.Reached;
        }
        while (at is not null);
        Assert.Equal(Rows, found.Count);
    }

    [Fact]
    public async Task EarlyClaim_TakesOnlyMarkedRowsThatNobodyHolds_AndGivesThemBackUnwritten()
    {
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = PooledStore(source);
        await ExecuteAsync(Tables.Truncate);
        await SeedWaitingAsync(Hung, 3, Mark, "now() + interval '10 minutes'");
        await SeedWaitingAsync(Healthy, 3, "a normal retry", "now() + interval '5 minutes'");
        await SeedWaitingAsync(Healthy, 1, null, "now() + interval '5 minutes'");
        await SeedWaitingAsync(Hung, 1, Mark, "now() - interval '1 minute'");
        var before = await VersionsAsync();

        var first = await store.ClaimEarlyAsync(2, Mark, [], null);
        Assert.Equal(2, first.Batch.Messages.Count);
        // The rest; the first two are locked and count as seen.
        var second = await store.ClaimEarlyAsync(10, null, [], null);
        Assert.Single(second.Batch.Messages);
        Assert.Null(second.Reached);
        var third = await store.ClaimEarlyAsync(10, Mark, [], null);
        Assert.Equal((0, true), (third.Batch.Messages.Count, third.Found));
        var none = await store.ClaimEarlyAsync(10, null, [Mark], null);
        Assert.Equal((0, false), (none.Batch.Messages.Count, none.Found));
        foreach (var claim in new[] { first, second, third, none }) await claim.Batch.DisposeAsync();
        Assert.Equal(before, await VersionsAsync());
    }

    [Fact]
    public async Task CountPaused_CountsTheMarkedRows_UpToItsLimit()
    {
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = PooledStore(source);
        await ExecuteAsync(Tables.Truncate);
        Assert.Equal(0, await store.CountPausedAsync(10));
        await SeedWaitingAsync(Hung, 3, Mark, "now() + interval '10 minutes'");
        await SeedWaitingAsync(Other, 2, "Paused: other", "now() - interval '1 minute'");
        await SeedWaitingAsync(Healthy, 3, "a normal retry", "now() + interval '5 minutes'");
        await SeedWaitingAsync(Healthy, 1, null, "now() + interval '5 minutes'");
        Assert.Equal(5, await store.CountPausedAsync(10));
        Assert.Equal(4, await store.CountPausedAsync(4));
    }

    [Fact]
    public async Task Pause_ShowsInTheMetricsTheStateAndTheLog_AndIsGoneAfterwards()
    {
        // A name of its own: the instruments belong to the process, and other tests pause destinations too.
        var name = $"shown-{Layout}";
        await SeedAsync((Hung, 40), (Healthy, 40));
        var broker = new ImitatedBroker();
        broker.Set(Hung, Way.Hangs);
        using var metrics = new PauseMetrics(name);
        var log = new CapturedLog();
        await using (var host = await StartAsync(broker, o =>
        {
            o.DestinationForType = type => type == Hung ? name : null;
            o.IsolationTimes = Times with { Reminder = TimeSpan.FromMilliseconds(300) };
        }, log))
        {
            await Polling.WaitUntil(() => log.Count("has not answered for") >= 2, "the log repeats the pause");
            await Polling.WaitUntil(() => metrics.PausedMessages() == 40, "the sweep counts the waiting rows");
            Assert.True(metrics.PausedSeconds() > 0.3);
            Assert.Equal(name, Assert.Single(host.State.PausedDestinations).Name);
            Assert.Equal(40, metrics.PutOff);
            Assert.True(metrics.Claims("no_answer") > 0);
            Assert.Equal(1, log.Count($"Destination {name} does not answer, the broker does. Its messages wait."));

            broker.Set(Hung, Way.Answers);
            await UntilAsync("processed_on_utc IS NULL", 0, "everything is sent");
            await Polling.WaitUntil(() => host.State.PausedDestinations.Count == 0, "the state shows no pause");
            Assert.Null(metrics.PausedSeconds());
            Assert.Equal(1, log.Count($"Destination {name} answers again after"));
            await Polling.WaitUntil(() => metrics.PausedMessages() == 0, "the sweep counts no rows");
            Assert.True(metrics.Claims("confirmed") > 0);
            Assert.True(metrics.Claims("empty") > 0);

            broker.Set(Hung, Way.Hangs);
            await SeedMoreAsync((Hung, 1));
            await Polling.WaitUntil(() => metrics.PausedSeconds() is not null, "a second pause");
        }
        // The loop that would end this pause has stopped, so the process no longer reports it.
        Assert.Null(metrics.PausedSeconds());
    }

    [Fact]
    public async Task T15_OlderVersionBesideThePause_LeavesTheRowsAlone_UntilTheirTime()
    {
        await SeedAsync((Hung, 50), (Healthy, 50));
        var broker = new ImitatedBroker();
        broker.Set(Hung, Way.Hangs);
        await using var host = await StartAsync(broker);
        await UntilAsync($"error = '{Mark}'", 50, "the rows are put off");

        // A dispatcher without the setting reads the rows as an older version does.
        var older = new ImitatedBroker();
        await using var old = await StartAsync(older, static o => o.DestinationTimeout = null);
        await SeedMoreAsync((Healthy, 200));
        await UntilAsync($"{OfType(Healthy)} AND processed_on_utc IS NULL", 0, "the healthy rows are sent");
        await Task.Delay(1000);
        Assert.Equal(0, older.SentTo(Hung, probes: false));

        // Both read the due rows; those that the pausing one gets first are put off for another period.
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (await CountAsync("processed_on_utc IS NULL") > 0)
        {
            Assert.True(DateTime.UtcNow < deadline, "The older dispatcher never sent the rows that were due.");
            await ExecuteAsync($"UPDATE {Tables.State} SET next_retry_at = now() WHERE error = '{Mark}' AND next_retry_at > now()");
            await Task.Delay(100);
        }
        Assert.Equal(50, older.SentTo(Hung, probes: false));
        Assert.Equal(0, await CountAsync("retry_count > 0"));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("full")]
    [InlineData("too large")]
    [InlineData("silent broker")]
    [InlineData("no row")]
    public async Task T17_WhatTheFirstProbeMeets(string meets)
    {
        await SeedAsync((Hung, 20));
        var broker = new ImitatedBroker();
        broker.Set(Hung, Way.Hangs);
        await using var host = await StartAsync(broker, static o => o.IsolationTimes = Times with { Probes = [TimeSpan.FromSeconds(1), TimeSpan.FromMilliseconds(300)] });
        await UntilAsync($"error = '{Mark}'", 20, "the rows are put off");
        var pause = host.Isolation.Of(Hung);
        Assert.True(pause.IsPaused);
        Assert.Equal(0, broker.SentTo(Hung, probes: true));
        switch (meets)
        {
            case "missing":
                broker.Set(Hung, Way.Missing);
                await Polling.WaitUntil(() => !pause.IsPaused, "an answer of any kind ends the pause");
                // Released, they get what the retry lane gives such rows: these never failed before, so they are deferred.
                await UntilAsync("error = 'no route' AND retry_count = 0", 20, "the rows are judged as today");
                break;
            case "full":
                broker.Set(Hung, Way.Full);
                await Polling.WaitUntil(() => !pause.IsPaused, "an answer of any kind ends the pause");
                await UntilAsync($"retry_count = 0 OR error = '{Mark}'", 0, "the rows are charged as today");
                break;
            case "too large":
                broker.Messages[await FirstWaitingAsync()] = Way.TooLarge;
                await UntilAsync("failed_permanently_on_utc IS NOT NULL", 1, "the row is a dead letter");
                await Polling.WaitUntil(() => broker.SentTo(Hung, probes: true) >= 3, "the probes go on with others");
                Assert.True(pause.IsPaused);
                Assert.Equal(19, await CountAsync($"error = '{Mark}' AND retry_count = 0"));
                break;
            case "silent broker":
                broker.Everything = Way.BrokerSilent;
                await Polling.WaitUntil(() => broker.SentTo(Hung, probes: true) >= 3, "the same row is tried again");
                Assert.Single(broker.Sends.Where(s => s.IsProbe).Select(s => s.Id).Distinct());
                Assert.True(pause.IsPaused);
                Assert.Equal(20, await CountAsync($"error = '{Mark}' AND retry_count = 0"));
                break;
            default:
                await ExecuteAsync(Tables.Truncate);
                await Polling.WaitUntil(() => !pause.IsPaused, "a pause without rows ends");
                Assert.Equal(0, broker.SentTo(Hung, probes: true));
                break;
        }
    }

    private static readonly OutboxIsolationTimes Times = new()
    {
        Probes = [TimeSpan.FromMilliseconds(500), TimeSpan.FromMilliseconds(300), TimeSpan.FromMilliseconds(300)],
        ProbeLimit = TimeSpan.FromMilliseconds(100), BrokerSilent = TimeSpan.FromMilliseconds(100), Sweep = TimeSpan.FromSeconds(1),
        Questions = TimeSpan.FromMilliseconds(500),
    };

    private int _hosts;

    private async Task<Worker> StartAsync(ImitatedBroker broker, Action<OutboxOptions>? configure = null, ILoggerProvider? log = null)
    {
        var name = $"pause-{++_hosts}";
        var source = NpgsqlDataSource.Create($"{TestDbContextFactory.ConnectionString};Application Name={name}");
        var services = new ServiceCollection().AddLogging(logging =>
        {
            if (log is not null) logging.AddProvider(log);
        });
        services.AddSingleton<IOutboxPublisher>(broker);
        services.AddOutboxStorageLayout(Layout).AddTestSchema().AddNpgsqlOutboxServices(source).AddOutboxProcessorBackgroundService();
        services.Configure<OutboxOptions>(o =>
        {
            o.BatchSize = 100;
            o.PublishParallelism = 16;
            o.PublishBatchTimeout = TimeSpan.FromSeconds(4);
            o.PollInterval = o.RetryPollInterval = TimeSpan.FromMilliseconds(100);
            o.RetryIntervals = [TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(50)];
            o.DestinationTimeout = TimeSpan.FromMilliseconds(100);
            o.IsolationTimes = Times;
            configure?.Invoke(o);
        });
        var worker = new Worker(services.BuildServiceProvider(), source, name);
        foreach (var service in worker.Services) await service.StartAsync(default);
        return worker;
    }

    private sealed class Worker(ServiceProvider provider, NpgsqlDataSource source, string name) : IAsyncDisposable
    {
        internal string Name => name;
        internal IHostedService[] Services { get; } = provider.GetServices<IHostedService>().ToArray();
        internal OutboxDispatchState State => provider.GetRequiredService<OutboxDispatchState>();
        internal OutboxIsolation Isolation => provider.GetRequiredService<OutboxDispatcher>().Isolation!;

        public async ValueTask DisposeAsync()
        {
            foreach (var service in Services.Reverse()) await service.StopAsync(default);
            await provider.DisposeAsync();
            await source.DisposeAsync();
        }
    }

    private sealed class CapturedLog : ILoggerProvider, ILogger
    {
        private readonly ConcurrentQueue<string> _lines = new();
        internal int Count(string text) => _lines.Count(line => line.Contains(text, StringComparison.Ordinal));
        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            _lines.Enqueue(formatter(state, exception));
        public void Dispose() { }
    }

    /// <summary>What an operator sees of one destination. The two gauges are read on demand.</summary>
    private sealed class PauseMetrics : IDisposable
    {
        private readonly MeterListener _listener = new();
        private readonly ConcurrentDictionary<string, long> _claims = new();
        private double? _paused;
        private long? _messages;
        private long _putOff;

        internal PauseMetrics(string name)
        {
            _listener.InstrumentPublished = static (instrument, listener) =>
            {
                if (instrument.Meter.Name == OutboxInstrumentation.MeterName) listener.EnableMeasurementEvents(instrument);
            };
            _listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) =>
            {
                if (instrument.Name == "outbox.destinations_paused" && Tag(tags, "outbox.destination") == name) _paused = value;
            });
            _listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
            {
                if (instrument.Name == "outbox.messages_paused") _messages = value;
                if (instrument.Name == "outbox.messages_put_off" && Tag(tags, "outbox.destination") == name) Interlocked.Add(ref _putOff, value);
                if (instrument.Name == "outbox.early_claims" && Tag(tags, "outbox.result") is { } result) _claims.AddOrUpdate(result, value, (_, sum) => sum + value);
            });
            _listener.Start();
        }

        internal long PutOff => Interlocked.Read(ref _putOff);

        internal long Claims(string result) => _claims.GetValueOrDefault(result);

        internal double? PausedSeconds()
        {
            _paused = null;
            _listener.RecordObservableInstruments();
            return _paused;
        }

        internal long? PausedMessages()
        {
            _messages = null;
            _listener.RecordObservableInstruments();
            return _messages;
        }

        private static string? Tag(ReadOnlySpan<KeyValuePair<string, object?>> tags, string key)
        {
            foreach (var tag in tags)
                if (tag.Key == key) return tag.Value as string;
            return null;
        }

        public void Dispose() => _listener.Dispose();
    }

    private string OfType(int typeId) => $"id IN (SELECT id FROM {Tables.FirstInsert} WHERE type_id = {typeId})";

    private async Task<Guid[]> SeedAsync(params (int TypeId, int Count)[] rows)
    {
        await ExecuteAsync(Tables.Truncate);
        return await SeedMoreAsync(rows);
    }

    private async Task<Guid[]> SeedMoreAsync(params (int TypeId, int Count)[] rows)
    {
        await using var db = TestDbContextFactory.CreateDbContext();
        var ids = new List<Guid>();
        foreach (var (typeId, count) in rows)
        {
            for (var i = 0; i < count; i++)
            {
                ids.Add(OutboxMessageIds.New());
                db.OutboxMessages.Add(new OutboxMessageEntity
                {
                    Id = ids[^1], TypeId = typeId, ContentFormat = OutboxContentFormat.Raw, ContentEncoding = OutboxContentEncoding.None, Content = [1],
                });
            }
        }
        await db.SaveChangesAsync();
        return ids.ToArray();
    }

    private async Task SeedWaitingAsync(int typeId, int count, string? error, string time)
    {
        var text = error is null ? "NULL" : $"'{error}'";
        const string Columns = "id, type_id, content_format, content_encoding, content";
        var row = $"gen_random_uuid(), {typeId}, {(int)OutboxContentFormat.Raw}, {(int)OutboxContentEncoding.None}, '\\x01'::bytea";
        await ExecuteAsync(Layout == OutboxStorageLayout.Split
            ? $"WITH r AS (INSERT INTO {Tables.FirstInsert} ({Columns}) SELECT {row} FROM generate_series(1, {count}) RETURNING id) " +
              $"INSERT INTO {Tables.State} (id, error, next_retry_at) SELECT id, {text}, {time} FROM (SELECT id, row_number() OVER () AS g FROM r) n"
            : $"INSERT INTO {Tables.State} ({Columns}, error, next_retry_at) SELECT {row}, {text}, {time} FROM generate_series(1, {count}) g");
    }

    private async Task ExecuteAsync(string sql)
    {
        await using var db = TestDbContextFactory.CreateDbContext();
        db.Database.SetCommandTimeout(120);
        await db.Database.ExecuteSqlRawAsync(sql);
    }

    private async Task<T> ScalarAsync<T>(string sql)
    {
        await using var connection = new NpgsqlConnection(TestDbContextFactory.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        return (T)(await command.ExecuteScalarAsync())!;
    }

    private Task<long> CountAsync(string where) => ScalarAsync<long>($"SELECT count(*) FROM {Tables.State} WHERE {where}");

    private Task<Guid> FirstWaitingAsync() => ScalarAsync<Guid>($"SELECT id FROM {Tables.State} WHERE error = '{Mark}' ORDER BY next_retry_at, id LIMIT 1");

    /// <summary>The version of every waiting row: an update gives a new one, a lock does not.</summary>
    private Task<string> VersionsAsync() =>
        ScalarAsync<string>($"SELECT coalesce(string_agg(id::text || xmin::text || ctid::text, ',' ORDER BY id), '') FROM {Tables.State} WHERE next_retry_at IS NOT NULL");

    private async Task UntilAsync(string where, long count, string what)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        long now;
        while ((now = await CountAsync(where)) != count)
        {
            Assert.True(DateTime.UtcNow < deadline, $"Not in time: {what}. {now} rows instead of {count} with {where}");
            await Task.Delay(20);
        }
    }

    /// <summary>The pages that the first step of an early claim reads, from cache or disk.</summary>
    private async Task<long> PagesAsync(NpgsqlDataSource source, int limit, string? mark, string[] except, OutboxEarlyPosition? after)
    {
        await using var connection = await source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using (var off = new NpgsqlCommand("SET LOCAL enable_sort = off", connection, transaction)) await off.ExecuteNonQueryAsync();
        await using var command = new NpgsqlCommand("EXPLAIN (ANALYZE, BUFFERS, FORMAT JSON) " + OutboxLayoutSql.For(Layout, TestSchema.Current).EarlyWalk, connection, transaction)
        {
            Parameters =
            {
                new() { Value = limit },
                new() { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.TimestampTz, Value = (object?)after?.RetryAt ?? DBNull.Value },
                new() { Value = after?.Id ?? Guid.Empty },
                new() { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Text, Value = (object?)mark ?? DBNull.Value },
                new() { Value = except },
            },
        };
        using var plan = System.Text.Json.JsonDocument.Parse((string)(await command.ExecuteScalarAsync())!);
        var root = plan.RootElement[0].GetProperty("Plan");
        return root.GetProperty("Shared Hit Blocks").GetInt64() + root.GetProperty("Shared Read Blocks").GetInt64();
    }
}

[Collection(Name)]
public sealed class SingleTableOutboxDestinationPauseTests(LayoutDatabases databases, ITestOutputHelper output)
    : OutboxDestinationPauseTests(databases, OutboxStorageLayout.SingleTable, output)
{
    internal const string Name = "OutboxDestinationPauseTests";
}

[Collection(SingleTableOutboxDestinationPauseTests.Name)]
public sealed class SplitOutboxDestinationPauseTests(LayoutDatabases databases, ITestOutputHelper output)
    : OutboxDestinationPauseTests(databases, OutboxStorageLayout.Split, output);

[CollectionDefinition(SingleTableOutboxDestinationPauseTests.Name)]
public sealed class OutboxDestinationPauseTestsCollection : ICollectionFixture<LayoutDatabases>;
