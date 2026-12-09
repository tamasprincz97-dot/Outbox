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
///   --stall batch   (B9 of measurement-plan-2026-12-02.md) the open loop of --stall every, but the stall is one claimed batch:
///                   after --every publishes counted since the previous stall ended, the batch of the next publish hangs; every
///                   publish of that batch (its span) waits until --stall-ms after the stall's start or until the batch's publish
///                   limit (--publish-timeout) cancels it, while the other lanes' publishes complete. A batch that reaches the
///                   limit with nothing published is a broker outage to the library: the drain stops reading on every lane and
///                   the worker backs off (1 s, doubling). Reports, per stall, the time from its start to the first confirmed
///                   message of another batch and to the first confirmed message scheduled after the start, and the age of the
///                   messages scheduled during the stall.
/// Every mode also takes --concurrent-batches (default 4), --publish-timeout in seconds (default: the library's 30 s) and
/// --completion mark|delete|inline (default mark, as every run before 2026-12-02), and reports the outbox.publisher_outages and
/// outbox.messages_retried counts from the start of the measured phase to the end of the drain, and the time the worker spent
/// backing off after an outage: from each "Broker unavailable" warning of the fresh worker to its next fresh read.
/// The age is the library's own instrument. The library records it per batch when the batch's save returns, so a stalled
/// message's batch mates wait for it too: "stalled batches" are told apart through the batch span, which a listener here
/// samples (both builds of a comparison pay that span). Reads are counted on the fresh lane of the store; a ClaimWithSave
/// chained read is not one, and the arm leaves ClaimWithSave off.
/// Build it against another checkout with -p:OutboxLibraryRoot=..., so the same arm measures both builds.
/// </summary>
internal static class StallArm
{
    private const int TypeId = 9301, BatchSize = 100, Producers = 64;
    private const string StallKey = "outbox.gates.stall", SeenKey = "outbox.gates.published";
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
        if (mode is not ("every" or "first" or "batch")) { Console.Error.WriteLine("--stall takes every, first or batch."); return 1; }
        var concurrentBatches = (int)Num("--concurrent-batches", 4);
        var publishTimeout = Num("--publish-timeout", 0); // seconds; 0 keeps the library's default
        var completionArg = Arg("--completion", "mark");
        OutboxCompletion? completion = completionArg switch
        {
            "mark" => OutboxCompletion.MarkProcessed,
            "delete" => OutboxCompletion.DeleteMessage,
            "inline" => OutboxCompletion.DeleteInline,
            _ => null,
        };
        if (completion is null) { Console.Error.WriteLine("--completion takes mark, delete or inline."); return 1; }
        if (concurrentBatches < 1 || publishTimeout < 0) { Console.Error.WriteLine("--concurrent-batches must be at least 1 and --publish-timeout positive."); return 1; }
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
        var outages = new OutageClock();
        services.AddLogging(b => b.SetMinimumLevel(LogLevel.Warning).AddProvider(outages));
        services.AddSystemTextJsonSerializer(new JsonSerializerOptions(JsonSerializerDefaults.Web));
        services.AddSingleton<IOutboxPublisher>(publisher);
        services.AddNpgsqlOutboxServices(producerSource, dispatchDataSource: dispatchSource);
        services.AddOutboxCompletion(completion.Value); // --completion; mark (MarkProcessed) by default, as every run before 2026-12-02.
        // The store, wrapped to count reads. The built-in store is its own retention; the wrapper is not, so name the inner one.
        var registered = services.Single(d => d.ServiceType == typeof(IOutboxStore));
        services.Remove(registered);
        services.AddSingleton<IOutboxStore>(sp => new CountingStore((IOutboxStore)registered.ImplementationFactory!(sp), outages));
        services.AddSingleton(sp => (IOutboxRetention)((CountingStore)sp.GetRequiredService<IOutboxStore>()).Inner);
        services.AddOutboxProcessorBackgroundService();
        services.Replace(ServiceDescriptor.Singleton<IOutboxNotifier>(notifier)); // the default in-process notifier, timed
        services.Configure<OutboxOptions>(o =>
        {
            o.BatchSize = BatchSize;
            o.ConcurrentBatches = concurrentBatches;
            if (publishTimeout > 0) o.PublishBatchTimeout = TimeSpan.FromSeconds(publishTimeout);
        });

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
            if (instrument.Meter.Name == OutboxInstrumentation.MeterName
                && instrument.Name is "outbox.message_age_at_publish" or "outbox.publisher_outages" or "outbox.messages_retried")
                listener.EnableMeasurementEvents(instrument);
        };
        meters.SetMeasurementEventCallback<long>((instrument, value, _, _) =>
        {
            if (instrument.Name == "outbox.publisher_outages") Interlocked.Add(ref outages.Outages, value);
            else Interlocked.Add(ref outages.Retried, value);
        });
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
        var timeout = provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<OutboxOptions>>().Value.PublishBatchTimeout;
        Console.WriteLine($"stall arm: --stall {mode}, batch {BatchSize}, ConcurrentBatches {concurrentBatches}, PublishBatchTimeout {timeout.TotalSeconds:F1} s, completion {completion}, payload {payload} B of text, stall {Num("--stall-ms", 2000)} ms");
        try
        {
            return mode is "every" or "batch"
                ? await EveryAsync(mode, producer, publisher, store, samples, text, outages, concurrentBatches, timeout, completion.Value)
                : await FirstAsync(producer, publisher, notifier, store, samples, text, outages, concurrentBatches, timeout, completion.Value);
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

    private static async Task<int> EveryAsync(string mode, IOutboxUnitOfWorkProvider producer, StallingPublisher publisher, CountingStore store,
        ConcurrentQueue<Sample> samples, string text, OutageClock outages, int concurrentBatches, TimeSpan timeout, OutboxCompletion completion)
    {
        var batchMode = mode == "batch";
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
            await Write(new { Mode = mode, CapacityRate = capacity, SuggestedRate = suggested });
            return 0;
        }
        // With ConcurrentBatches = 1 a stall stops new claims until its drain ends, so it costs the whole worker: stalled more
        // than half of the time, the run measures backlog growth, not dispatch. Since E2 (9da333c), with more than one
        // lane a stall holds only its own lane while the others keep claiming; the guard stays at 50% for both, which is
        // conservative above one lane.
        var stallSeconds = Num("--stall-ms", 2000) / 1000;
        // A batch hangs until --stall-ms or its publish limit, whichever comes first, but the stall stays selected (and
        // publishes are not counted toward the next one) until --stall-ms after its start, so stalls never overlap and one
        // cycle is --stall-ms plus --every publishes at --rate. The share is the hang over that cycle; it is reported, not
        // refused (B9 measures what it costs).
        var hangSeconds = batchMode ? Math.Min(stallSeconds, timeout.TotalSeconds) : stallSeconds;
        var stalledShare = every <= 0 ? 0 : batchMode ? hangSeconds / (stallSeconds + every / rate) : rate * stallSeconds / every;
        if (!batchMode && stalledShare > 0.5)
        {
            Console.WriteLine($"invalid settings: --rate {rate} with a {stallSeconds} s stall every {every} publishes keeps the worker stalled {stalledShare:P0} of the time; keep it at or below 50% (raise --every or lower --rate)");
            return 2;
        }
        samples.Clear();
        outages.Reset();
        if (batchMode) publisher.BatchEvery = every;
        else publisher.Every = every;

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

        // Per stall (batch mode): from its start to the first confirmed message of another batch, to the first confirmed message
        // scheduled after the start, and the age of the messages scheduled during it.
        var stalls = publisher.StallStarts.Order().ToArray();
        double Ms(long ticks) => ticks * 1000 / Freq;
        double? FirstAfter(long start, Func<Sample, bool> which) =>
            all.Where(x => x.At > start && which(x)).Select(x => (double?)Ms(x.At - start)).Min();
        long Scheduled(Sample x) => x.At - (long)(x.AgeMs * Freq / 1000);
        var stallSpan = (long)(stallSeconds * Freq);
        var perStall = stalls.Select(start => new
        {
            StartS = (start - t0) / Freq,
            ToFirstOtherConfirmMs = FirstAfter(start, x => !x.StalledBatch),
            ToFirstNewConfirmMs = FirstAfter(start, x => Scheduled(x) > start),
            ScheduledDuringStall = Stats(all.Where(x => Scheduled(x) >= start && Scheduled(x) < start + stallSpan).Select(x => x.AgeMs)),
        }).ToArray();
        var duringStalls = Stats(all.Where(x => stalls.Any(start => Scheduled(x) >= start && Scheduled(x) < start + stallSpan)).Select(x => x.AgeMs));
        double? MedianOf(IEnumerable<double?> values) => values.Where(v => v is not null).Select(v => v!.Value).ToArray() is { Length: > 0 } v ? Median(v) : null;
        var summary = new
        {
            Mode = mode, Every = every, StallMs = Num("--stall-ms", 2000), ConcurrentBatches = concurrentBatches,
            PublishTimeoutS = timeout.TotalSeconds, Completion = completion.ToString(), TargetRate = rate, OfferedRate = offeredRate,
            ConfirmedRate = confirmedRate, LateInWindow = late, Overloaded = overloaded, Valid = drained && !overloaded, StalledShare = stalledShare,
            ConfirmedInWindow = window.Length, StalledPublishes = publisher.Stalled, Failures = failures, Drained = drained,
            FreshReadsPerSecond = (readsAtEnd - readsAtStart) / duration, SchedulerMaxLagMs = maxLag * 1000 / Freq,
            NotStalledBatches = healthy, StalledBatches = stalled,
            PublisherOutages = Interlocked.Read(ref outages.Outages), MessagesRetried = Interlocked.Read(ref outages.Retried),
            BackoffMs = outages.BackoffMs, Backoffs = outages.Backoffs,
            Stalls = stalls.Length, StallToFirstOtherConfirmMedianMs = MedianOf(perStall.Select(x => x.ToFirstOtherConfirmMs)),
            StallToFirstNewConfirmMedianMs = MedianOf(perStall.Select(x => x.ToFirstNewConfirmMs)),
            ScheduledDuringStalls = duringStalls, PerStall = perStall,
        };
        if (drained)
            Console.WriteLine($"| batches | n | p50 ms | p99 ms | p99.9 ms | max ms |\n|---|---|---|---|---|---|\n{Row("without a stall", healthy)}\n{Row("with a stall", stalled)}");
        else
            Console.WriteLine($"invalid: the run did not drain ({samples.Count} of {produced} confirmed), no percentiles");
        Console.WriteLine($"offered {offeredRate:F0} msg/s, confirmed {confirmedRate:F0} msg/s, {late} of the window's messages confirmed after its end + stall + slack{(overloaded ? " OVERLOADED" : "")}");
        Console.WriteLine($"fresh reads/s {summary.FreshReadsPerSecond:F1}, stalled publishes {publisher.Stalled}, failures {failures}, drained {drained}, scheduler max lag {summary.SchedulerMaxLagMs:F1} ms");
        Console.WriteLine($"publisher outages {summary.PublisherOutages}, messages retried {summary.MessagesRetried}, backoff {summary.BackoffMs:F0} ms in {summary.Backoffs} pauses");
        if (batchMode)
            Console.WriteLine($"{stalls.Length} batch stalls; median ms from a stall's start to the first other batch confirmed {summary.StallToFirstOtherConfirmMedianMs:F1}, to the first message scheduled after it confirmed {summary.StallToFirstNewConfirmMedianMs:F1}; messages scheduled during a stall: {Row("age", duringStalls)}");
        await Write(summary);
        return failures == 0 && drained && !overloaded ? 0 : 2;
    }

    // ---------------------------------------------------------------- --stall first

    private static async Task<int> FirstAsync(IOutboxUnitOfWorkProvider producer, StallingPublisher publisher, SignalClock notifier,
        IOutboxStore store, ConcurrentQueue<Sample> samples, string text, OutageClock outages, int concurrentBatches, TimeSpan timeout,
        OutboxCompletion completion)
    {
        outages.Reset();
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
            Mode = "first", StallMs = Num("--stall-ms", 2000), ConcurrentBatches = concurrentBatches, PublishTimeoutS = timeout.TotalSeconds,
            Completion = completion.ToString(), Backlog = backlog, Reps = reps, Valid = runs.Count,
            PublisherOutages = Interlocked.Read(ref outages.Outages), MessagesRetried = Interlocked.Read(ref outages.Retried),
            BackoffMs = outages.BackoffMs, Backoffs = outages.Backoffs,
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

    /// <summary>
    /// Completes at once, except the publishes it stalls: every <see cref="Every"/>-th (0: none), the message given to
    /// <see cref="StallMessage"/>, once, and with <see cref="BatchEvery"/> above 0 every publish of one batch (its span) per stall.
    /// </summary>
    private sealed class StallingPublisher(TimeSpan stall) : IOutboxPublisher
    {
        private long _count, _sinceStall;
        private object? _target; // a boxed Guid, so it is read and cleared atomically
        private readonly Lock _batchLock = new();
        private Activity? _stalledBatch;
        private long _stallEnd;
        public volatile int Every;
        /// <summary>--stall batch: after this many publishes since the previous batch stall ended, the next publish's batch stalls.</summary>
        public volatile int BatchEvery;
        public long Stalled;
        /// <summary>Stopwatch timestamps at which a batch stall started.</summary>
        public readonly ConcurrentQueue<long> StallStarts = new();

        public void StallMessage(Guid id) => Volatile.Write(ref _target, id);

        public ValueTask<OutboxPublishResult> PublishAsync(OutboxStoredMessage message, CancellationToken ct = default)
        {
            if (BatchEvery > 0) return BatchPublishAsync(ct);
            var every = Every;
            var target = Volatile.Read(ref _target);
            return (target is Guid id && id == message.Id && Interlocked.CompareExchange(ref _target, null, target) == target)
                || (every > 0 && Interlocked.Increment(ref _count) % every == 0)
                ? StallAsync(ct)
                : new(OutboxPublishResult.Published);
        }

        private ValueTask<OutboxPublishResult> BatchPublishAsync(CancellationToken ct)
        {
            // The dispatcher publishes inside the batch span, so Activity.Current tells the batches apart (the arm samples it).
            var batch = Activity.Current;
            long end;
            lock (_batchLock)
            {
                var now = Stopwatch.GetTimestamp();
                if (_stalledBatch is not null && now >= _stallEnd) _stalledBatch = null; // the stall is over
                // Only at a batch's first publish, so the stalled batch publishes nothing and reaches its limit as an outage.
                var first = batch is not null && batch.GetCustomProperty(SeenKey) is null;
                if (first) batch!.SetCustomProperty(SeenKey, SeenKey);
                if (_stalledBatch is null && ++_sinceStall > BatchEvery && first)
                {
                    _sinceStall = 0;
                    _stalledBatch = batch;
                    _stallEnd = now + (long)(stall.TotalSeconds * Freq);
                    StallStarts.Enqueue(now);
                    batch!.SetCustomProperty(StallKey, StallKey);
                }
                if (_stalledBatch is null || !ReferenceEquals(batch, _stalledBatch)) return new(OutboxPublishResult.Published);
                end = _stallEnd;
            }
            return HangUntilAsync(end, ct);
        }

        // Until the stall's end, or until the batch's publish limit cancels it, as it would a real send; then published.
        private async ValueTask<OutboxPublishResult> HangUntilAsync(long end, CancellationToken ct)
        {
            Interlocked.Increment(ref Stalled);
            var remaining = end - Stopwatch.GetTimestamp();
            if (remaining > 0) await Task.Delay(TimeSpan.FromSeconds(remaining / Freq), ct);
            ct.ThrowIfCancellationRequested();
            return OutboxPublishResult.Published;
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
        [System.Runtime.CompilerServices.RuntimeAsyncMethodGeneration(false)]
        private async ValueTask Suspended(ValueTask wait)
        {
            Volatile.Write(ref _waiting, 1);
            try { await wait; }
            finally { Volatile.Write(ref _waiting, 0); }
        }
    }

    /// <summary>Counts the fresh lane's reads, empty ones included, ends a backoff the clock is timing, and passes everything to the real store.</summary>
    private sealed class CountingStore(IOutboxStore inner, OutageClock outages) : IOutboxStore
    {
        public readonly IOutboxStore Inner = inner;
        public long FreshReads;

        public ValueTask<IOutboxReadBatch> ReadBatchAsync(int batchSize, OutboxReadLane lane = OutboxReadLane.Fresh, CancellationToken ct = default)
        {
            if (lane == OutboxReadLane.Fresh)
            {
                Interlocked.Increment(ref FreshReads);
                outages.FreshRead();
            }
            return Inner.ReadBatchAsync(batchSize, lane, ct);
        }

        public ValueTask<IReadOnlyList<OutboxDeadLetter>> GetDeadLettersAsync(int limit, CancellationToken ct = default) => Inner.GetDeadLettersAsync(limit, ct);
        public ValueTask<int> ReplayAsync(Guid id, CancellationToken ct = default) => Inner.ReplayAsync(id, ct);
        public ValueTask<OutboxBacklog> GetBacklogAsync(CancellationToken ct = default) => Inner.GetBacklogAsync(ct);
    }

    /// <summary>
    /// The outage meters' counts, and the time the fresh worker spent backing off: from each "Broker unavailable" warning of
    /// OutboxBackgroundService (logged once per drain that ended in an outage, right before its delay) to the next fresh read.
    /// The warnings are the library's own; the retry worker's are not counted.
    /// </summary>
    private sealed class OutageClock : ILoggerProvider, ILogger
    {
        public long Outages, Retried;
        private long _backoffTicks, _since;
        private int _backoffs;
        public double BackoffMs => Interlocked.Read(ref _backoffTicks) * 1000 / Freq;
        public int Backoffs => Volatile.Read(ref _backoffs);

        public void Reset()
        {
            Interlocked.Exchange(ref Outages, 0);
            Interlocked.Exchange(ref Retried, 0);
            Interlocked.Exchange(ref _backoffTicks, 0);
            Interlocked.Exchange(ref _since, 0);
            Volatile.Write(ref _backoffs, 0);
        }

        public void FreshRead()
        {
            if (Volatile.Read(ref _since) == 0) return;
            var since = Interlocked.Exchange(ref _since, 0);
            if (since != 0) Interlocked.Add(ref _backoffTicks, Stopwatch.GetTimestamp() - since);
        }

        public ILogger CreateLogger(string categoryName) =>
            categoryName.EndsWith(".OutboxBackgroundService", StringComparison.Ordinal) ? this : Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel != LogLevel.Warning || state is not IReadOnlyList<KeyValuePair<string, object?>> values) return;
            foreach (var (key, value) in values)
            {
                if (key != "{OriginalFormat}" || value is not string format || !format.StartsWith("Broker unavailable", StringComparison.Ordinal)) continue;
                Interlocked.Increment(ref _backoffs);
                Interlocked.CompareExchange(ref _since, Stopwatch.GetTimestamp(), 0);
                return;
            }
        }

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public void Dispose() { }
    }
}
