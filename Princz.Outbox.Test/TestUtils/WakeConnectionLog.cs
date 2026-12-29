using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;

namespace Princz.Outbox.Test.TestUtils;

/// <summary>Keeps a notifier's Information lines, which are its reconnects, and reads the gauge of its connection.</summary>
internal sealed class WakeConnectionLog : ILogger
{
    private readonly ConcurrentQueue<string> _reconnects = new();

    public IReadOnlyCollection<string> Reconnects => _reconnects;

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        if (logLevel == LogLevel.Information) _reconnects.Enqueue(formatter(state, exception));
    }

    /// <summary>The sample of outbox.wake_connected for this kind of connection, or null when there is none.</summary>
    public static int? Gauge(string kind)
    {
        // The gauge exists from the first use of the instruments, which is a worker's; a test may run without one.
        RuntimeHelpers.RunClassConstructor(typeof(OutboxInstrumentation).TypeHandle);
        int? sample = null;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (published, l) =>
        {
            if (published.Name == "outbox.wake_connected") l.EnableMeasurementEvents(published);
        };
        listener.SetMeasurementEventCallback<int>((_, value, tags, _) =>
        {
            if ((string?)tags[0].Value == kind) sample = value;
        });
        listener.Start();
        listener.RecordObservableInstruments();
        return sample;
    }
}
