using CommunityToolkit.Diagnostics;
using Princz.Outbox.Outbox.Options;
using Princz.Outbox.Outbox.OutboxMessage;
using Princz.Outbox.Outbox.Repository;
using Princz.Outbox.Serialization;
using Princz.Outbox.Telemetry;
using Princz.Outbox.Utils;
using MassTransit;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System.Diagnostics;

namespace Princz.Outbox.Outbox.BackgroundService
{
    internal sealed class OutboxProcessor
    {
        private readonly IOutboxRepository repository = null!;
        private readonly IPublishEndpoint publishEndpoint = null!;
        private readonly IOutboxSerializer serializer = null!;
        private readonly ILogger<OutboxProcessor> logger = null!;
        private readonly OutboxOptions _options = null!;
        private readonly OutboxDispatcher? _dispatcher;

        public OutboxProcessor(IOutboxRepository repository, IPublishEndpoint publishEndpoint,
            IOutboxSerializer serializer, IOptions<OutboxOptions> outboxOptions, ILogger<OutboxProcessor> logger)
        {
            this.repository = repository;
            this.publishEndpoint = publishEndpoint;
            this.serializer = serializer;
            this.logger = logger;
            _options = outboxOptions.Value;
        }

        public OutboxProcessor(OutboxDispatcher dispatcher) => _dispatcher = dispatcher;

        internal int LastAcquiredCount { get; private set; }

        internal bool LastPublisherUnavailable { get; private set; }

        /// <summary>
        /// Executes one lease-based dispatch cycle.
        /// Phase A: AcquireLeaseAsync commits immediately — no row locks held after this returns.
        /// Phase B: Publish all leased messages outside any DB transaction.
        /// Phase C: Mark processed or schedule retry per message, with per-message isolation.
        /// Returns the count of successfully published messages.
        /// </summary>
        public async Task<int> Execute(string instanceId, CancellationToken cancellationToken)
        {
            if (_dispatcher is not null)
            {
                var result = await _dispatcher.DispatchAsync(instanceId, cancellationToken).ConfigureAwait(false);
                LastAcquiredCount = result.Acquired;
                LastPublisherUnavailable = result.PublisherUnavailable;
                return result.Published;
            }
            // Each acquisition is distinct even when the process identity is reused.
            instanceId = $"{instanceId}/{Guid.NewGuid():N}";
            // Phase A — atomically lease a batch; commits immediately
            var leasedIds = await repository.AcquireLeaseAsync(
                _options.OutboxProcessorBatchSize, instanceId, _options.LeaseDuration, cancellationToken);
            LastAcquiredCount = leasedIds.Count;

            if (leasedIds.Count == 0)
                return 0;

            // Phase B — read the rows we own, then publish outside any DB transaction
            var messages = await repository.GetLeasedMessagesAsync(leasedIds, instanceId, cancellationToken);
            if (messages.Count == 0)
                return 0;

            // Copy to array for bounds-check elimination in the hot loops below.
            // JIT can eliminate bounds checks on direct array access but not on IReadOnlyList<T> indexers.
            var messagesArr = messages as OutboxLeaseDto[] ?? [.. messages];

            // Publish with bounded concurrency. Writing to distinct, pre-sized array slots from
            // parallel tasks is safe, and the index preserves the message↔result pairing.
            var results = new (bool Success, string? Error)[messagesArr.Length];
            var maxParallelism = Math.Max(1, _options.OutboxProcessorMaxParalleism);
            await Parallel.ForEachAsync(
                Enumerable.Range(0, messagesArr.Length),
                new ParallelOptions { MaxDegreeOfParallelism = maxParallelism, CancellationToken = cancellationToken },
                async (i, token) => results[i] = await PublishSingleAsync(messagesArr[i], token).ConfigureAwait(false));

            // Phase C — per-message outcome; one failure must not block others from being marked
            var successful = new List<Guid>(results.Length);
            var failed = new List<(Guid Id, string Error, int RetryCount)>();

            for (int i = 0; i < results.Length; i++)
            {
                if (results[i].Success)
                    successful.Add(messagesArr[i].Id);
                else
                    failed.Add((messagesArr[i].Id, results[i].Error!, messagesArr[i].RetryCount));
            }

            if (successful.Count > 0)
            {
                await repository.MarkProcessedAsync(successful, instanceId, cancellationToken);
                OutboxInstrumentation.MessagesPublished.Add(successful.Count);
            }

            foreach (var (id, error, retryCount) in failed)
            {
                await repository.ScheduleRetryAsync(
                    id, instanceId, retryCount, error,
                    _options.RetryIntervals, _options.MaxRetries, cancellationToken);
                OutboxInstrumentation.MessagesRetried.Add(1);
                // retryCount is the count *before* this retry attempt, so +1 is the new total
                if (retryCount + 1 >= _options.MaxRetries)
                    OutboxInstrumentation.MessagesFailedPermanently.Add(1);
            }

            return successful.Count;
        }

        private async Task<(bool Success, string? Error)> PublishSingleAsync(
            OutboxLeaseDto message, CancellationToken ct)
        {
            try
            {
                var messageType = MessageTypeHelper.GetTypeFromId(message.TypeId);
                var deserialized = serializer.Deserialize(message.Content, messageType);
                Guard.IsNotNull(deserialized);
                await publishEndpoint.Publish(deserialized, messageType, ct);
                return (true, null);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to publish outbox message {MessageId} (type {TypeId})",
                    message.Id, message.TypeId);
                return (false, ex.ToStringDemystified());
            }
        }
    }
}
