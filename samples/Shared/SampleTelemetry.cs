using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Princz.Outbox;

namespace Samples.Shared;

/// <summary>
/// What an OpenTelemetry SDK would do, in a few lines and without its packages: record every activity (so a message
/// enqueued inside a request stores its W3C traceparent and the dispatcher's <c>outbox.dispatch</c> span links to it), and
/// total the library's <c>Princz.Outbox</c> instruments. ponytail: in-process totals and a log line, use OpenTelemetry with
/// an exporter in production.
/// </summary>
public sealed class SampleTelemetry : IDisposable
{
    private readonly ActivityListener _activities;
    private readonly MeterListener _meters = new();
    private readonly ConcurrentDictionary<string, double> _totals = new();
    // Every histogram measurement with its UTC time, for benchmarks/Outbox.SampleApps; only when SAMPLE_TELEMETRY_RAW names
    // a file, written when the host disposes this. ponytail: unbounded in memory, fine for a benchmark run of minutes.
    private readonly string? _rawPath = Environment.GetEnvironmentVariable("SAMPLE_TELEMETRY_RAW");
    private readonly ConcurrentQueue<(string Name, long UtcTicks, double Value)> _raw = new();

    public SampleTelemetry()
    {
        _activities = new ActivityListener
        {
            // Without a listener that records, Activity.Current is null and rows store no traceparent.
            ShouldListenTo = source => source.Name is OutboxInstrumentation.ActivitySourceName or "Microsoft.AspNetCore"
                || source.Name.StartsWith("MassTransit", StringComparison.Ordinal),
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
        };
        ActivitySource.AddActivityListener(_activities);

        _meters.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == OutboxInstrumentation.MeterName) listener.EnableMeasurementEvents(instrument);
        };
        // Counters add up; histograms and gauges keep their last value, which is enough to see them move.
        _meters.SetMeasurementEventCallback<long>((instrument, value, _, _) => Record(instrument, value));
        _meters.SetMeasurementEventCallback<double>((instrument, value, _, _) => Record(instrument, value));
        _meters.Start();
    }

    private void Record(Instrument instrument, double value)
    {
        if (instrument is Counter<long>)
            _totals.AddOrUpdate(instrument.Name, static (_, amount) => amount, static (_, total, amount) => total + amount, value);
        else _totals[instrument.Name] = value;
        if (_rawPath is not null && instrument is Histogram<double>) _raw.Enqueue((instrument.Name, DateTime.UtcNow.Ticks, value));
    }

    /// <summary>Counter totals, and the last value of each histogram and gauge, by instrument name.</summary>
    public IReadOnlyDictionary<string, double> Snapshot()
    {
        _meters.RecordObservableInstruments(); // the gauges (oldest pending age, dead letters, partition headroom)
        return new SortedDictionary<string, double>(_totals, StringComparer.Ordinal);
    }

    public void Dispose()
    {
        _meters.Dispose();
        _activities.Dispose();
        if (_rawPath is not null)
            File.WriteAllLines(_rawPath, _raw.Select(m => FormattableString.Invariant($"{m.Name},{m.UtcTicks},{m.Value:R}")));
    }
}

/// <summary>Logs the library's metrics every <c>Telemetry:LogInterval</c> (default 10 s) while anything changed.</summary>
public sealed partial class SampleTelemetryLogger(SampleTelemetry telemetry, ILogger<SampleTelemetryLogger> logger, TimeSpan interval)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        string last = "";
        using var timer = new PeriodicTimer(interval);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            if (!logger.IsEnabled(LogLevel.Information)) continue;
            var line = string.Join(", ", telemetry.Snapshot().Select(static m => $"{m.Key}={m.Value:0.###}"));
            if (line.Length > 0 && line != last) LogMetrics(logger, line);
            last = line;
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "outbox metrics: {Metrics}", SkipEnabledCheck = true)]
    private static partial void LogMetrics(ILogger logger, string metrics);
}

public static class SampleTelemetryExtensions
{
    public static IServiceCollection AddSampleTelemetry(this IServiceCollection services, TimeSpan? logInterval = null)
    {
        services.AddSingleton<SampleTelemetry>();
        services.AddHostedService(sp => new SampleTelemetryLogger(sp.GetRequiredService<SampleTelemetry>(),
            sp.GetRequiredService<ILogger<SampleTelemetryLogger>>(), logInterval ?? TimeSpan.FromSeconds(10)));
        return services;
    }

    /// <summary>Registers the sample's event type ids (<see cref="Samples.Contracts.SampleEvents"/>) in this process.</summary>
    public static void RegisterSampleEvents()
    {
        foreach (var (id, type) in Samples.Contracts.SampleEvents.All)
            MessageTypeHelper.Add(id, type); // idempotent for the same pairing; a conflicting one throws
    }
}
