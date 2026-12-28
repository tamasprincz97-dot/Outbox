using System.Diagnostics;
using System.Text.Json;
using Princz.Outbox;

namespace Outbox.EndToEnd;

internal static partial class Program
{
    private sealed class KafkaTrace
    {
        private const int MaxSamples = 512;
        // Keyed by row, not by id: a paced run gives an event its id only at admission (--event-ids admitted).
        private readonly Dictionary<Observation, Sample> _samples;
        private readonly Workload _workload;
        private readonly int _stride;

        public KafkaTrace(Workload workload, int sampleEvery)
        {
            // Spread the bounded sample over the loaded cohort even when the requested interval is small.
            _stride = Math.Max(sampleEvery, (workload.Measured.Length + MaxSamples - 1) / MaxSamples);
            _workload = workload;
            _samples = new Dictionary<Observation, Sample>(MaxSamples);
            for (var index = 0; index < workload.Measured.Length; index += _stride)
            {
                var row = workload.Measured[index];
                _samples.Add(row, new Sample(row));
            }
        }

        public void Received(Guid id, int partition, long offset)
        {
            if (_workload.Find(id) is { } row && _samples.TryGetValue(row, out var sample) && sample.Partition is null)
            {
                sample.Partition = partition;
                sample.Offset = offset;
            }
        }

        public void Published(Guid id, long startedAt, long completedAt, string boundary)
        {
            if (_workload.Find(id) is { } row && _samples.TryGetValue(row, out var sample))
                Interlocked.CompareExchange(ref sample.Confirmation, new Confirmation(startedAt, completedAt, boundary), null);
        }

        public async Task WriteAsync(string output, CancellationToken ct)
        {
            var samples = _samples.Values.Where(static sample => sample.Row.ProducerCommitAt != 0).Select(static sample =>
            {
                var row = sample.Row;
                var confirmation = sample.Confirmation;
                return new
                {
                    messageId = row.Message.OutboxMessageId,
                    partition = sample.Partition,
                    offset = sample.Offset,
                    confirmationBoundary = confirmation?.Boundary,
                    producerCommitToPublisherCallMs = confirmation is null ? (double?)null : Elapsed(row.ProducerCommitAt, confirmation.StartedAt),
                    producerCommitToPublisherConfirmationMs = confirmation is null ? (double?)null : Elapsed(row.ProducerCommitAt, confirmation.CompletedAt),
                    publisherCallToConfirmationMs = confirmation is null ? (double?)null : Elapsed(confirmation.StartedAt, confirmation.CompletedAt),
                    publisherConfirmationToReceiptMs = confirmation is null || row.BrokerReceivedAt == 0 ? (double?)null
                        : Elapsed(confirmation.CompletedAt, row.BrokerReceivedAt),
                    producerCommitToReceiptMs = row.BrokerReceivedAt == 0 ? (double?)null : Elapsed(row.ProducerCommitAt, row.BrokerReceivedAt),
                };
            });
            await using var stream = File.Create(Path.ChangeExtension(output, ".kafka-trace.json"));
            await JsonSerializer.SerializeAsync(stream, new { sampleEvery = _stride, samples }, cancellationToken: ct);
        }

        private sealed record Confirmation(long StartedAt, long CompletedAt, string Boundary);

        private sealed class Sample(Observation row)
        {
            public Observation Row { get; } = row;
            public int? Partition;
            public long? Offset;
            public Confirmation? Confirmation;
        }
    }

    private sealed class TracedKafkaPublisher(IOutboxBatchPublisher publisher, KafkaTrace trace) : IOutboxBatchPublisher
    {
        public async ValueTask<OutboxPublishResult> PublishAsync(OutboxStoredMessage message, CancellationToken ct = default)
        {
            var startedAt = Stopwatch.GetTimestamp();
            var result = await publisher.PublishAsync(message, ct);
            if (result.Status == OutboxPublishStatus.Published)
                trace.Published(message.Id, startedAt, Stopwatch.GetTimestamp(), "record-confirmation");
            return result;
        }

        public async ValueTask<OutboxPublishResult> PublishAloneAsync(OutboxStoredMessage message, CancellationToken ct = default)
        {
            var startedAt = Stopwatch.GetTimestamp();
            var result = await publisher.PublishAloneAsync(message, ct);
            if (result.Status == OutboxPublishStatus.Published)
                trace.Published(message.Id, startedAt, Stopwatch.GetTimestamp(), "isolated-record-confirmation");
            return result;
        }

        public async ValueTask PublishBatchAsync(IReadOnlyList<OutboxStoredMessage> messages, Memory<OutboxPublishResult> results,
            int maxInFlight, CancellationToken ct = default)
        {
            var startedAt = Stopwatch.GetTimestamp();
            await publisher.PublishBatchAsync(messages, results, maxInFlight, ct);
            var completedAt = Stopwatch.GetTimestamp();
            for (var index = 0; index < messages.Count; index++)
                if (results.Span[index].Status == OutboxPublishStatus.Published)
                    trace.Published(messages[index].Id, startedAt, completedAt, "batch-return");
        }
    }
}
