using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using Princz.Outbox;

namespace Outbox.EndToEnd;

internal static partial class Program
{
    private sealed record DispatchCapture(int SampleEvery, DateTimeOffset MeasurementStartedUtc, double ClockReadWindowMs,
        long DispatchBatchesObserved, long WorkerWakesObserved,
        double[] WorkerWakeAtMs, DispatchBatchSample[] Batches);

    private sealed record DispatchBatchSample(string? Lane, string? ClaimMode, Guid[] MessageIds, double? ClaimStartedAtMs,
        double? ClaimCompletedAtMs, double? PublishStartedAtMs, double? PublisherCompletedAtMs);

    private sealed class DispatchTrace(int sampleEvery) : IDisposable
    {
        private const int MaxSamples = 512;
        private readonly ConcurrentQueue<Activity> _batches = new();
        private readonly ConcurrentQueue<long> _wakes = new();
        private ActivityListener? _listener;
        private DateTimeOffset _clockSampleUtc;
        private long _clockSampleAt;
        private double _clockReadWindowMs;
        private long _batchCount;
        private long _wakeCount;

        public void Start()
        {
            // The samples use Stopwatch. Bracket the UTC read once to align them with external diagnostic logs.
            var before = Stopwatch.GetTimestamp();
            _clockSampleUtc = DateTimeOffset.UtcNow;
            var after = Stopwatch.GetTimestamp();
            _clockSampleAt = before + (after - before) / 2;
            _clockReadWindowMs = Elapsed(before, after);

            _listener = new ActivityListener
            {
                ShouldListenTo = static source => source.Name == OutboxInstrumentation.ActivitySourceName,
                Sample = (ref ActivityCreationOptions<ActivityContext> options) => Sample(options.Name, options.SamplingTags),
                SampleUsingParentId = (ref ActivityCreationOptions<string> options) => Sample(options.Name, options.SamplingTags),
                ActivityStopped = OnStop
            };
            ActivitySource.AddActivityListener(_listener);
        }

        private ActivitySamplingResult Sample(string name, ActivityTagsCollection tags)
        {
            long index;
            if (name == "outbox.dispatch") index = Interlocked.Increment(ref _batchCount) - 1;
            else if (name == "outbox.worker.wake") index = Interlocked.Increment(ref _wakeCount) - 1;
            else return ActivitySamplingResult.None;

            if (index % sampleEvery != 0 || index / sampleEvery >= MaxSamples) return ActivitySamplingResult.None;
            tags.Add("outbox.capture_local_timings", true);
            return ActivitySamplingResult.AllData;
        }

        private void OnStop(Activity activity)
        {
            if (activity.OperationName == "outbox.dispatch" && activity.GetCustomProperty("outbox.dispatch.message_ids") is Guid[])
                _batches.Enqueue(activity);
            else if (activity.OperationName == "outbox.worker.wake" && activity.GetCustomProperty("outbox.worker.wake") is long timestamp)
                _wakes.Enqueue(timestamp);
        }

        public DispatchCapture Capture(long startedAt)
        {
            double? Phase(Activity span, string name) => span.GetCustomProperty(name) is long timestamp ? Elapsed(startedAt, timestamp) : null;

            var measurementStartedUtc = _clockSampleUtc - Stopwatch.GetElapsedTime(startedAt, _clockSampleAt);
            return new DispatchCapture(sampleEvery, measurementStartedUtc, _clockReadWindowMs, _batchCount, _wakeCount,
                _wakes.Order().Select(timestamp => Elapsed(startedAt, timestamp)).ToArray(),
                _batches.Select(span => new DispatchBatchSample(span.GetTagItem("outbox.lane") as string,
                        span.GetTagItem("outbox.claim.mode") as string, (Guid[])span.GetCustomProperty("outbox.dispatch.message_ids")!,
                        Phase(span, "outbox.claim.started"), Phase(span, "outbox.claim.completed"),
                        Phase(span, "outbox.publish.started"), Phase(span, "outbox.publisher.completed")))
                    .OrderBy(static batch => batch.PublishStartedAtMs).ToArray());
        }

        public void Dispose() => _listener?.Dispose();
    }

    private sealed record DispatchBatchSizeCapture(long Batches, long Rows, double? MeanRows, DispatchBatchSizeBucket[] Histogram);

    private sealed record DispatchBatchSizeBucket(long Size, long Count);

    // Rows per claimed batch from the outbox.messages_acquired counter, which the dispatcher records once per non-empty
    // claim, retry-lane claims included. Unlike DispatchTrace, listening to the counter leaves the dispatch path unchanged.
    private sealed class DispatchBatchSizes : IDisposable
    {
        private readonly Lock _lock = new();
        private readonly Dictionary<long, long> _counts = [];
        private MeterListener? _listener;
        private bool _recording;

        public void Start()
        {
            lock (_lock) _recording = true;
            _listener = new MeterListener
            {
                InstrumentPublished = static (instrument, listener) =>
                {
                    if (instrument.Meter.Name == OutboxInstrumentation.MeterName && instrument.Name == "outbox.messages_acquired")
                        listener.EnableMeasurementEvents(instrument);
                }
            };
            // Several dispatch lanes record at once.
            _listener.SetMeasurementEventCallback<long>((_, rows, _, _) =>
            {
                lock (_lock)
                {
                    if (_recording) _counts[rows] = _counts.GetValueOrDefault(rows) + 1;
                }
            });
            _listener.Start();
        }

        public void Stop()
        {
            lock (_lock) _recording = false;
        }

        public DispatchBatchSizeCapture Capture()
        {
            lock (_lock)
            {
                var batches = _counts.Values.Sum();
                var rows = _counts.Sum(static bucket => bucket.Key * bucket.Value);
                return new DispatchBatchSizeCapture(batches, rows, batches > 0 ? (double)rows / batches : null,
                    [.. _counts.OrderBy(static bucket => bucket.Key).Select(static bucket => new DispatchBatchSizeBucket(bucket.Key, bucket.Value))]);
            }
        }

        public void Dispose() => _listener?.Dispose();
    }

    private sealed record InboxMetricsCapture(long Attempts, long MessagesProcessed, double? MeanGroup);

    // The library's inbox counts, as an operator would read them: inbox.handler_duration has one value per attempt that
    // started the handler, inbox.messages_processed counts their new messages. inbox.message_age_at_handler is left out:
    // the workload makes every id before the run, so the age would measure the time since then, not a delay.
    private sealed class InboxMetrics : IDisposable
    {
        private readonly Lock _lock = new();
        private MeterListener? _listener;
        private bool _recording;
        private long _attempts;
        private long _messages;

        public void Start()
        {
            lock (_lock) _recording = true;
            _listener = new MeterListener
            {
                InstrumentPublished = static (instrument, listener) =>
                {
                    if (instrument.Meter.Name == OutboxInstrumentation.MeterName
                        && instrument.Name is "inbox.handler_duration" or "inbox.messages_processed")
                        listener.EnableMeasurementEvents(instrument);
                }
            };
            // Several consumers record at once.
            _listener.SetMeasurementEventCallback<long>((_, messages, _, _) =>
            {
                lock (_lock)
                {
                    if (_recording) _messages += messages;
                }
            });
            _listener.SetMeasurementEventCallback<double>((_, _, _, _) =>
            {
                lock (_lock)
                {
                    if (_recording) _attempts++;
                }
            });
            _listener.Start();
        }

        public void Stop()
        {
            lock (_lock) _recording = false;
        }

        public InboxMetricsCapture Capture()
        {
            lock (_lock)
                return new InboxMetricsCapture(_attempts, _messages, _attempts > 0 ? (double)_messages / _attempts : null);
        }

        public void Dispose() => _listener?.Dispose();
    }
}
