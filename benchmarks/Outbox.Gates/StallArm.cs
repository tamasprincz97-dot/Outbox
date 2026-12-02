using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Princz.Outbox;
using Princz.Outbox.Persistence.EFCore;
using Princz.Outbox.Persistence.Npgsql;

namespace Outbox.Gates;

public sealed class StallEvent : IOutboxEvent
{
    public Guid OutboxMessageId { get; set; }
    public string Text { get; set; } = "";
}

/// <summary>
/// The single-lane stall arm (plan 2026-11-22, Task D3): the real background worker, pipeline and Npgsql store with a stub
/// publisher that completes at once except for the messages it stalls. E2 pauses the whole broker; this stalls one publish
/// and leaves the other lanes alone, so it shows whether they keep working.
///   --stall every   every N-th publish (--every, default 1000) waits --stall-ms (default 2000), with an open-loop producer at
///                   --rate msg/s. Reports message_age_at_publish of the batches without a stall, and fresh reads per second.
///                   Without --rate it only measures the capacity and prints --load (default 0.5) of it: a rate calibrated
///                   per build is not a comparison, so both builds take the same --rate.
///   --stall first   (after one warm-up rep) waits until the worker is idle (waiting on the notifier, no row pending), then --idle-ms more, commits a
///                   backlog of --backlog batches (default 10) in one transaction and stalls the batch claimed first (the one
///                   holding the backlog's lowest id, as the claim orders by id). Reports the time from the commit's notifier
///                   signal (the wake) to the first confirmed message of any other batch, --reps times (default 5). The
///                   measurement for Task E3.
/// The age is the library's own instrument. The library records it per batch when the batch's save returns, so a stalled
/// message's batch mates wait for it too: "stalled batches" are told apart through the batch span, which a listener here
/// samples (both builds of a comparison pay that span). Reads are counted on the fresh lane of the store; a ClaimWithSave
/// chained read is not one, and the arm leaves ClaimWithSave off.
/// Build it against another checkout with -p:OutboxLibraryRoot=..., so the same arm measures both builds.
/// </summary>
internal static class StallArm
{
    private const int TypeId = 9301, BatchSize = 100, ConcurrentBatches = 4, Producers = 64;
    private const string StallKey = "outbox.gates.stall";
    private static double Freq => Stopwatch.Frequency;
    private static string ConnectionString => Environment.GetEnvironmentVariable("OUTBOX_COMPARISON_CONNECTION") ??
        "Host=127.0.0.1;Port=55432;Database=outbox_compare;Username=postgres;Password=outbox_compare";

    private static string[] _args = [];
    private static string Arg(string name, string fallback) => Array.IndexOf(_args, name) is var i and >= 0 && i + 1 < _args.Length ? _args[i + 1] : fallback;
    private static double Num(string name, double fallback) => double.Parse(Arg(name, fallback.ToString(CultureInfo.InvariantCulture)), CultureInfo.InvariantCulture);

    [DllImport("winmm.dll")] private static extern uint timeBeginPeriod(uint period);

    /// <summary>One completed message: when its age was recorded, the age in ms, whether its batch held a stalled publish.</summary>
    private readonly record struct Sample(long At, double AgeMs, bool StalledBatch);

    public static async Task<int> RunAsync(string[] args)
    {
        _args = args;
        CultureInfo.DefaultThreadCurrentCulture = CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        if (OperatingSystem.IsWindows()) timeBeginPeriod(1); // Task.Delay(1) is otherwise ~15.6 ms, which makes the pacer bursty
        var mode = Arg("--stall", "every");
        if (mode is not ("every" or "first")) { Console.Error.WriteLine("--stall takes every or first."); return 1; }
        MessageTypeHelper.Add(TypeId, typeof(StallEvent));

        await using var admin = NpgsqlDataSource.Create(ConnectionString);
        await using (var context = new OutboxDbContext(new DbContextOptionsBuilder<OutboxDbContext>().UseNpgsql(admin).Options))
            await context.Database.MigrateAsync();
        await Sql(admin, "TRUNCATE outbox.outbox_messages");
        await Sql(admin, $"INSERT INTO outbox.outbox_message_types(id, assembly_qualified_type_name) VALUES ({TypeId}, 'Outbox.Gates.StallEvent') ON CONFLICT DO NOTHING");

        var producerBuilder = new NpgsqlDataSourceBuilder(ConnectionString);
        producerBuilder.ConnectionStringBuilder.MaxPoolSize = Producers;
        await using var producerSource = producerBuilder.Build();
        await using var dispatchSource = NpgsqlDataSource.Create(ConnectionString);

        var publisher = new StallingPublisher(TimeSpan.FromMilliseconds(Num("--stall-ms", 2000)));
        var notifier = new SignalClock(new OutboxNotifier());
        var services = new ServiceCollection();
        services.AddLogging(b => b.SetMinimumLevel(LogLevel.Warning));
        services.AddSystemTextJsonSerializer(new JsonSerializerOptions(JsonSerializerDefaults.Web));
        services.AddSingleton<IOutboxPublisher>(publisher);
        services.AddNpgsqlOutboxServices(producerSource, dispatchDataSource: dispatchSource);
        services.AddOutboxCompletion(OutboxCompletion.MarkProcessed); // MarkProcessed was the default when this ran; pinned so reruns measure the same.
        // The store, wrapped to count reads. The built-in store is its own retention; the wrapper is not, so name the inner one.
        var registered = services.Single(d => d.ServiceType == typeof(IOutboxStore));
        services.Remove(registered);
        services.AddSingleton<IOutboxStore>(sp => new CountingStore((IOutboxStore)registered.ImplementationFactory!(sp)));
        services.AddSingleton(sp => (IOutboxRetention)((CountingStore)sp.GetRequiredService<IOutboxStore>()).Inner);
        services.AddOutboxProcessorBackgroundService();
        services.Replace(ServiceDescriptor.Singleton<IOutboxNotifier>(notifier)); // the default in-process notifier, timed
        services.Configure<OutboxOptions>(o => { o.BatchSize = BatchSize; o.ConcurrentBatches = ConcurrentBatches; });

        var samples = new ConcurrentQueue<Sample>();
        using var spans = new ActivityListener
        {
            ShouldListenTo = source => source.Name == OutboxInstrumentation.ActivitySourceName,
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
        };
        ActivitySource.AddActivityListener(spans);
        using var meters = new MeterListener();
        meters.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == OutboxInstrumentation.MeterName && instrument.Name == "outbox.message_age_at_publish") listener.EnableMeasurementEvents(instrument);
        };
        // Recorded synchronously inside the dispatch, so Activity.Current is the batch's span.
        meters.SetMeasurementEventCallback<double>((_, seconds, _, _) =>
            samples.Enqueue(new Sample(Stopwatch.GetTimestamp(), seconds * 1000, Activity.Current?.GetCustomProperty(StallKey) is not null)));
        meters.Start();

        await using var provider = services.BuildServiceProvider();
        var producer = provider.GetRequiredService<IOutboxUnitOfWorkProvider>();
        var store = (CountingStore)provider.GetRequiredService<IOutboxStore>();
        var hosted = provider.GetServices<IHostedService>().ToArray();
        foreach (var service in hosted) await service.StartAsync(CancellationToken.None);
        var payload = (int)Num("--payload", 512);
        var text = string.Concat(Enumerable.Repeat("order-product-customer-", payload / 23 + 1))[..payload];
        Console.WriteLine($"stall arm: --stall {mode}, batch {BatchSize}, ConcurrentBatches {ConcurrentBatches}, payload {payload} B of text, stall {Num("--stall-ms", 2000)} ms");
        try
        {
            return mode == "every"
                ? await EveryAsync(producer, publisher, store, samples, text)
                : await FirstAsync(producer, publisher, notifier, store, samples, text);
        }
        finally
        {
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            foreach (var service in hosted)
            {
                try { await service.StopAsync(stop.Token); }
                catch (OperationCanceledException) { }
            }
        }
    }

    // ---------------------------------------------------------------- --stall every

    private static async Task<int> EveryAsync(IOutboxUnitOfWorkProvider producer, StallingPublisher publisher, CountingStore store,
        ConcurrentQueue<Sample> samples, string text)
    {
        var every = (int)Num("--every", 1000);
        var warmup = Num("--warmup", 5);
        var duration = Num("--duration", 30);
        var rate = Num("--rate", 0);
        if (rate <= 0)
        {
            // Calibration only: a rate measured per build differs between the builds, so it is printed and not measured at.
            // Capacity: closed-loop single-message producers, nothing stalled, confirmations per second.
            var seconds = Num("--capacity-seconds", 10);
            var end = Stopwatch.GetTimestamp() + (long)(seconds * Freq);
            long committed = 0;
            await Task.WhenAll(Enumerable.Range(0, Producers).Select(_ => Task.Run(async () =>
            {
                while (Stopwatch.GetTimestamp() < end) { await Send(producer, text, Guid.CreateVersion7()); Interlocked.Increment(ref committed); }
            })));
            var confirmed = samples.Count;
            if (!await WaitFor(() => samples.Count >= Interlocked.Read(ref committed), TimeSpan.FromSeconds(30))) // the rest of the closed loop's rows
            {
                Console.WriteLine($"invalid: the capacity phase did not drain ({samples.Count} of {committed} confirmed in 30 s)");
                return 2;
            }
            var capacity = confirmed / seconds;
            var suggested = capacity * Num("--load", 0.5);
            Console.WriteLine($"capacity {capacity:F0} msg/s confirmed; no measurement without --rate. Pass one rate to both builds, for example --rate {suggested:F0} (--load of this build's capacity)");
            await Write(new { Mode = "every", CapacityRate = capacity, SuggestedRate = suggested });
            return 0;
        }
        // With ConcurrentBatches = 1 a stall stops new claims until its drain ends, so it costs the whole worker: stalled more
        // than half of the time, the run measures backlog growth, not dispatch. Since E2 (9da333c), with more than one
        // lane a stall holds only its own lane while the others keep claiming; the guard stays at 50% for both, which is
        // conservative above one lane.
        var stallSeconds = Num("--stall-ms", 2000) / 1000;
        var stalledShare = every > 0 ? rate * stallSeconds / every : 0;
        if (stalledShare > 0.5)
        {
            Console.WriteLine($"invalid settings: --rate {rate} with a {stallSeconds} s stall every {every} publishes keeps the worker stalled {stalledShare:P0} of the time; keep it at or below 50% (raise --every or lower --rate)");
            return 2;
        }
        samples.Clear();
        publisher.Every = every;

        // Open loop: each message's id carries its scheduled time, so the age counts from the schedule (no coordinated omission).
        var origin = DateTimeOffset.UtcNow;
        var t0 = Stopwatch.GetTimestamp() + (long)(Freq / 10);
        var measureStart = t0 + (long)(warmup * Freq);
        var measureEnd = measureStart + (long)(duration * Freq);
        var interval = Freq / rate;
        var gate = new SemaphoreSlim(Producers);
        long maxLag = 0, readsAtStart = 0, readsAtEnd = 0, failures = 0, offered = 0, launched = 0, pending = 0;
        await Task.Run(async () =>
        {
            // A 1 ms tick starts every message due by then; each id still carries its own scheduled time.
            for (var i = 0L; ; await Task.Delay(1))
            {
                var now = Stopwatch.GetTimestamp();
                long due;
                for (; (due = t0 + (long)(i * interval)) <= now && due < measureEnd; i++)
                {
                    if (due >= measureStart && offered++ == 0) readsAtStart = Volatile.Read(ref store.FreshReads);
                    maxLag = Math.Max(maxLag, now - due);
                    var id = Guid.CreateVersion7(origin + TimeSpan.FromSeconds((due - t0) / Freq + 0.1));
                    launched++;
                    Interlocked.Increment(ref pending);
                    _ = Task.Run(async () =>
                    {
                        await gate.WaitAsync();
                        try { await Send(producer, text, id); }
                        catch (Exception) { Interlocked.Increment(ref failures); }
                        finally { gate.Release(); Interlocked.Decrement(ref pending); }
                    });
                }
                if (due >= measureEnd) break;
            }
            readsAtEnd = Volatile.Read(ref store.FreshReads);
        });
        await WaitFor(() => Interlocked.Read(ref pending) == 0, TimeSpan.MaxValue);
        var produced = launched - Interlocked.Read(ref failures);
        var drained = await WaitFor(() => samples.Count >= produced, TimeSpan.FromSeconds(Num("--drain-timeout", 60)));

        // The window holds the messages scheduled in it (scheduled = confirmed - age), so a backlog cannot move them out of it.
        var all = samples.ToArray();
        var window = all.Where(s => s.At - (long)(s.AgeMs * Freq / 1000) is var scheduled && scheduled >= measureStart && scheduled < measureEnd).ToArray();
        var healthy = drained ? Stats(window.Where(s => !s.StalledBatch).Select(s => s.AgeMs)) : null;
        var stalled = drained ? Stats(window.Where(s => s.StalledBatch).Select(s => s.AgeMs)) : null;
        var offeredRate = offered / duration;
        var confirmedRate = all.Count(s => s.At >= measureStart && s.At < measureEnd) / duration; // confirmations during the window, shown only
        // Overloaded: a message scheduled in the window is confirmed after the window's end + one stall + --slack-ms. A build
        // that keeps up confirms each message within about one stall of its schedule, whatever the stall's phase at the window
        // edges; a backlog that grows pushes the window's last messages past it. (A count of the confirmations inside the window
        // moves by up to stall / duration, 6.7% at 2 s and 30 s, so it rejected builds that kept up.)
        var deadline = measureEnd + (long)((stallSeconds + Num("--slack-ms", 1000) / 1000) * Freq);
        var late = window.Count(s => s.At > deadline);
        var overloaded = late > 0;
        var summary = new
        {
            Mode = "every", Every = every, StallMs = Num("--stall-ms", 2000), TargetRate = rate, OfferedRate = offeredRate,
            ConfirmedRate = confirmedRate, LateInWindow = late, Overloaded = overloaded, Valid = drained && !overloaded, StalledShare = stalledShare,
            ConfirmedInWindow = window.Length, StalledPublishes = publisher.Stalled, Failures = failures, Drained = drained,
            FreshReadsPerSecond = (readsAtEnd - readsAtStart) / duration, SchedulerMaxLagMs = maxLag * 1000 / Freq,
            NotStalledBatches = healthy, StalledBatches = stalled,
        };
        if (drained)
            Console.WriteLine($"| batches | n | p50 ms | p99 ms | p99.9 ms | max ms |\n|---|---|---|---|---|---|\n{Row("without a stall", healthy)}\n{Row("with a stall", stalled)}");
        else
            Console.WriteLine($"invalid: the run did not drain ({samples.Count} of {produced} confirmed), no percentiles");
        Console.WriteLine($"offered {offeredRate:F0} msg/s, confirmed {confirmedRate:F0} msg/s, {late} of the window's messages confirmed after its end + stall + slack{(overloaded ? " OVERLOADED" : "")}");
        Console.WriteLine($"fresh reads/s {summary.FreshReadsPerSecond:F1}, stalled publishes {publisher.Stalled}, failures {failures}, drained {drained}, scheduler max lag {summary.SchedulerMaxLagMs:F1} ms");
        await Write(summary);
        return failures == 0 && drained && !overloaded ? 0 : 2;
    }

    // ---------------------------------------------------------------- --stall first

    private static async Task<int> FirstAsync(IOutboxUnitOfWorkProvider producer, StallingPublisher publisher, SignalClock notifier,
        IOutboxStore store, ConcurrentQueue<Sample> samples, string text)
    {
        var reps = (int)Num("--reps", 5);
        var backlog = (int)Num("--backlog", 10) * BatchSize;
        var idle = TimeSpan.FromMilliseconds(Num("--idle-ms", 1000));
        var runs = new List<(double OtherMs, double StalledMs, double AllMs)>();
        var ok = true;
        // Rep 0 is a warm-up (JIT, connections, prepared statements) and is reported apart, not counted.
        for (var rep = 0; rep <= reps; rep++)
        {
            if (!await WaitIdle(notifier, store, TimeSpan.FromSeconds(Num("--drain-timeout", 60))))
            {
                ok = false;
                Console.WriteLine($"rep {rep}: invalid, the worker did not go idle (a drain running or a row pending); no more reps");
                break;
            }
            await Task.Delay(idle);
            samples.Clear();
            var ids = Enumerable.Range(0, backlog).Select(_ => Guid.CreateVersion7()).ToArray();
            publisher.StallMessage(ids.Min()); // the claim orders by id, so the lowest id is in the batch claimed first
            notifier.Arm();
            await using (var unit = await producer.CreateUnitOfWorkAsync())
            {
                foreach (var id in ids) unit.AddOutboxMessage(new StallEvent { OutboxMessageId = id, Text = text });
                await unit.CommitAsync();
            }
            var wake = notifier.SignaledAt; // the commit's signal, taken before the worker can see it
            var drained = await WaitFor(() => samples.Count >= backlog, TimeSpan.FromSeconds(Num("--drain-timeout", 60)));
            var all = samples.ToArray();
            double Since(long at) => (at - wake) * 1000 / Freq;
            var other = all.Where(s => !s.StalledBatch).Select(s => s.At).DefaultIfEmpty(long.MaxValue).Min();
            var stalled = all.Where(s => s.StalledBatch).Select(s => s.At).DefaultIfEmpty(long.MaxValue).Min();
            if (!drained || other == long.MaxValue || stalled == long.MaxValue || wake == 0 || notifier.PolledWhileArmed)
            {
                if (rep > 0) ok = false; // a failed warm-up is reported, not counted
                Console.WriteLine($"rep {rep}: invalid (drained {drained}, {all.Length} of {backlog} confirmed, stalled batch seen {stalled != long.MaxValue}, signal seen {wake != 0}, poll wake before the signal {notifier.PolledWhileArmed})");
                continue;
            }
            if (rep == 0)
            {
                Console.WriteLine($"warm-up rep: wake to first other batch confirmed {Since(other):F1} ms (not counted)");
                continue;
            }
            runs.Add((Since(other), Since(stalled), Since(all.Max(s => s.At))));
            Console.WriteLine($"rep {rep}: wake to first other batch confirmed {runs[^1].OtherMs:F1} ms, to stalled batch confirmed {runs[^1].StalledMs:F1} ms, to all {runs[^1].AllMs:F1} ms");
        }
        var summary = new
        {
            Mode = "first", StallMs = Num("--stall-ms", 2000), Backlog = backlog, Reps = reps, Valid = runs.Count,
            WakeToOtherBatchMs = runs.Select(r => r.OtherMs).ToArray(), WakeToStalledBatchMs = runs.Select(r => r.StalledMs).ToArray(),
            WakeToAllMs = runs.Select(r => r.AllMs).ToArray(),
        };
        if (runs.Count > 0)
            Console.WriteLine($"wake to first other batch confirmed, min / median / max: {runs.Min(r => r.OtherMs):F1} / {Median(runs.Select(r => r.OtherMs)):F1} / {runs.Max(r => r.OtherMs):F1} ms over {runs.Count} reps");
        await Write(summary);
        return ok ? 0 : 2;
    }

    // ---------------------------------------------------------------- helpers

    private static async Task Send(IOutboxUnitOfWorkProvider producer, string text, Guid id)
    {
        await using var unit = await producer.CreateUnitOfWorkAsync();
        unit.AddOutboxMessage(new StallEvent { OutboxMessageId = id, Text = text });
        await unit.CommitAsync();
    }

    private static async Task<bool> WaitFor(Func<bool> done, TimeSpan timeout)
    {
        var clock = Stopwatch.StartNew();
        while (!done()) { if (clock.Elapsed > timeout) return false; await Task.Delay(5); }
        return true;
    }

    /// <summary>Idle: the worker waits on the notifier and no row is pending (a pending signal then drains nothing).</summary>
    private static async Task<bool> WaitIdle(SignalClock notifier, IOutboxStore store, TimeSpan timeout)
    {
        var clock = Stopwatch.StartNew();
        while (!(notifier.Waiting && (await store.GetBacklogAsync()).OldestPending is null))
        {
            if (clock.Elapsed > timeout) return false;
            await Task.Delay(5);
        }
        return true;
    }

    private sealed record Pct(int N, double P50, double P99, double P999, double Max);

    private static Pct? Stats(IEnumerable<double> values)
    {
        var sorted = values.ToArray();
        if (sorted.Length == 0) return null;
        Array.Sort(sorted);
        return new Pct(sorted.Length, Percentile(sorted, .50), Percentile(sorted, .99), Percentile(sorted, .999), sorted[^1]);
    }

    /// <summary>Nearest-rank percentile, as in E6 and benchmarks/Outbox.Tuning.</summary>
    private static double Percentile(double[] sorted, double p) => sorted[Math.Clamp((int)Math.Ceiling(p * sorted.Length) - 1, 0, sorted.Length - 1)];

    private static double Median(IEnumerable<double> values)
    {
        var s = values.Order().ToArray();
        return s.Length % 2 == 1 ? s[s.Length / 2] : (s[s.Length / 2 - 1] + s[s.Length / 2]) / 2;
    }

    private static string Row(string name, Pct? p) => p is null ? $"| {name} | 0 | | | | |" : $"| {name} | {p.N} | {p.P50:F1} | {p.P99:F1} | {p.P999:F1} | {p.Max:F1} |";

    private static async Task Write(object summary)
    {
        var path = Arg("--out", "");
        if (path.Length == 0) return;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(summary, new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true }));
    }

    private static async Task Sql(NpgsqlDataSource source, string sql)
    {
        await using var command = source.CreateCommand(sql);
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>Completes at once, except the publishes it stalls: every <see cref="Every"/>-th (0: none) and the message given to <see cref="StallMessage"/>, once.</summary>
    private sealed class StallingPublisher(TimeSpan stall) : IOutboxPublisher
    {
        private long _count;
        private object? _target; // a boxed Guid, so it is read and cleared atomically
        public volatile int Every;
        public long Stalled;

        public void StallMessage(Guid id) => Volatile.Write(ref _target, id);

        public ValueTask<OutboxPublishResult> PublishAsync(OutboxStoredMessage message, CancellationToken ct = default)
        {
            var every = Every;
            var target = Volatile.Read(ref _target);
            return (target is Guid id && id == message.Id && Interlocked.CompareExchange(ref _target, null, target) == target)
                || (every > 0 && Interlocked.Increment(ref _count) % every == 0)
                ? StallAsync(ct)
                : new(OutboxPublishResult.Published);
        }

        private async ValueTask<OutboxPublishResult> StallAsync(CancellationToken ct)
        {
            // Marks the batch's span, so its messages' ages count as a stalled batch's.
            Activity.Current?.SetCustomProperty(StallKey, StallKey);
            Interlocked.Increment(ref Stalled);
            await Task.Delay(stall, ct); // the batch's publish limit cancels it, as it would a real send
            return OutboxPublishResult.Published;
        }
    }

    /// <summary>
    /// The registered notifier, passed through, with the time of the first producer signal after <see cref="Arm"/> and whether
    /// the worker waits on it. The worker's own wake-ups (startup, poll, error) are not timed.
    /// </summary>
    private sealed class SignalClock(IOutboxNotifier inner) : IOutboxNotifier
    {
        private int _armed, _waiting, _polledWhileArmed;
        private long _signaledAt;
        public long SignaledAt => Volatile.Read(ref _signaledAt);
        public bool Waiting => Volatile.Read(ref _waiting) == 1;
        /// <summary>The worker's poll woke it between <see cref="Arm"/> and the producer signal: it may have claimed first.</summary>
        public bool PolledWhileArmed => Volatile.Read(ref _polledWhileArmed) == 1;

        public void Arm() { Volatile.Write(ref _signaledAt, 0); Volatile.Write(ref _polledWhileArmed, 0); Volatile.Write(ref _armed, 1); }

        public void SignalNewMessages()
        {
            if (Volatile.Read(ref _armed) == 1 && Interlocked.Exchange(ref _armed, 0) == 1) Volatile.Write(ref _signaledAt, Stopwatch.GetTimestamp());
            inner.SignalNewMessages();
        }

        public void Wake()
        {
            if (Volatile.Read(ref _armed) == 1) Volatile.Write(ref _polledWhileArmed, 1);
            inner.Wake();
        }

        // Waiting is set only when the wait suspends: a wake already queued completes at once and the worker drains.
        public ValueTask WaitAsync(CancellationToken ct)
        {
            var wait = inner.WaitAsync(ct);
            return wait.IsCompleted ? wait : Suspended(wait);
        }

        [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(System.Runtime.CompilerServices.PoolingAsyncValueTaskMethodBuilder))]
        private async ValueTask Suspended(ValueTask wait)
        {
            Volatile.Write(ref _waiting, 1);
            try { await wait; }
            finally { Volatile.Write(ref _waiting, 0); }
        }
    }

    /// <summary>Counts the fresh lane's reads, empty ones included, and passes everything to the real store.</summary>
    private sealed class CountingStore(IOutboxStore inner) : IOutboxStore
    {
        public readonly IOutboxStore Inner = inner;
        public long FreshReads;

        public ValueTask<IOutboxReadBatch> ReadBatchAsync(int batchSize, OutboxReadLane lane = OutboxReadLane.Fresh, CancellationToken ct = default)
        {
            if (lane == OutboxReadLane.Fresh) Interlocked.Increment(ref FreshReads);
            return Inner.ReadBatchAsync(batchSize, lane, ct);
        }

        public ValueTask<IReadOnlyList<OutboxDeadLetter>> GetDeadLettersAsync(int limit, CancellationToken ct = default) => Inner.GetDeadLettersAsync(limit, ct);
        public ValueTask<int> ReplayAsync(Guid id, CancellationToken ct = default) => Inner.ReplayAsync(id, ct);
        public ValueTask<OutboxBacklog> GetBacklogAsync(CancellationToken ct = default) => Inner.GetBacklogAsync(ct);
    }
}
