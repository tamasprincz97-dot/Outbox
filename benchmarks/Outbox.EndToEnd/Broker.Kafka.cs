using System.Diagnostics;
using System.Text;
using Confluent.Kafka;
using Confluent.Kafka.Admin;
using Princz.Outbox;
using Princz.Outbox.Transport.Kafka;
using Princz.Outbox.Transport.KafkaDekaf;

namespace Outbox.EndToEnd;

internal static partial class Program
{
    private static async Task RunKafkaAsync(BenchmarkDatabase database, Workload workload, Settings settings, string topic,
        CancellationToken ct)
    {
        var brokers = Environment.GetEnvironmentVariable("OUTBOX_COMPARISON_KAFKA") ?? "127.0.0.1:39092";
        var trace = settings is { DispatchTraceEvery: > 0, Output: not null }
            ? new KafkaTrace(workload, settings.DispatchTraceEvery) : null;
        using var admin = new AdminClientBuilder(new AdminClientConfig { BootstrapServers = brokers }).Build();
        await admin.CreateTopicsAsync(
            [new TopicSpecification
            {
                Name = topic,
                NumPartitions = settings.KafkaPartitions,
                ReplicationFactor = checked((short)settings.KafkaReplicas),
                Configs = settings.KafkaFlush ? new Dictionary<string, string> { ["flush.messages"] = "1" } : null,
            }],
            new CreateTopicsOptions { RequestTimeout = BrokerCleanupTimeout });
        try
        {
            if (settings.Broker == "kafka-dekaf")
            {
                await using var publisher = new KafkaDekafOutboxPublisher(builder => builder
                    .WithBootstrapServers(brokers).WithLinger(TimeSpan.FromMilliseconds(settings.KafkaLingerMilliseconds)),
                    new KafkaDekafOutboxPublisherOptions { Topic = topic, Serializer = workload.Serializer });
                await MeasureKafkaAsync(publisher);
            }
            else
            {
                await using var publisher = new KafkaOutboxPublisher(
                    new ProducerConfig
                    {
                        BootstrapServers = brokers, Acks = Acks.All, EnableIdempotence = true, LingerMs = settings.KafkaLingerMilliseconds
                    }, new KafkaOutboxPublisherOptions { Topic = topic, Serializer = workload.Serializer });
                await MeasureKafkaAsync(publisher);
            }

            if (trace is not null)
                await trace.WriteAsync(settings.Output!, ct);
        }
        finally
        {
            await CleanUpBrokerAsync($"delete Kafka group {topic}", async _ =>
            {
                try
                {
                    await admin.DeleteGroupsAsync([topic], new DeleteGroupsOptions { RequestTimeout = BrokerCleanupTimeout });
                }
                catch (DeleteGroupsException ex) when (ex.Results.All(static result => result.Error.Code == ErrorCode.GroupIdNotFound))
                {
                    // A failed startup may leave no consumer group to delete.
                }
            });
            await CleanUpBrokerAsync($"delete Kafka topic {topic}",
                _ => admin.DeleteTopicsAsync([topic], new DeleteTopicsOptions { RequestTimeout = BrokerCleanupTimeout }));
        }

        Task MeasureKafkaAsync(IOutboxBatchPublisher publisher) =>
            MeasureAsync(database, workload, settings, topic,
                trace is null ? publisher : new TracedKafkaPublisher(publisher, trace), ReceiveAsync, ct);

        Task ReceiveAsync(IServiceProvider services, CancellationToken token) => Task.Run(async () =>
        {
            using var consumer = new ConsumerBuilder<Ignore, byte[]>(new ConsumerConfig
            {
                BootstrapServers = brokers,
                GroupId = topic,
                EnableAutoCommit = false,
                EnableAutoOffsetStore = false,
                SocketTimeoutMs = 10_000,
                // librdkafka also uses the group session timeout while a commit waits for the coordinator.
                SessionTimeoutMs = 10_000
            }).Build();
            // This run owns the whole topic. Manual assignment starts every partition at the beginning without a group rebalance.
            consumer.Assign(Enumerable.Range(0, settings.KafkaPartitions)
                .Select(partition => new TopicPartitionOffset(topic, partition, Offset.Beginning)));
            try
            {
                var pollSize = checked(settings.Consumers * settings.InboxBatch);
                var group = new List<KafkaDelivery>(pollSize);
                var committedInboxRows = new List<Observation>();
                var nextOffsets = new Dictionary<Partition, Offset>();
                long oldestPendingCommitAt = 0;
                while (true)
                {
                    token.ThrowIfCancellationRequested();
                    CommitExpired();

                    // A bounded poll lets the last partial interval commit even when the topic goes idle.
                    var delivery = committedInboxRows.Count == 0
                        ? consumer.Consume(token)
                        : consumer.Consume(TimeSpan.FromMilliseconds(Math.Clamp(RemainingCommitMilliseconds(), 0, 50)));
                    if (delivery is null)
                        continue;

                    group.Clear();
                    do
                    {
                        var id = KafkaHeader(delivery.Message.Headers, KafkaOutboxHeaders.MessageId);
                        if (!Guid.TryParse(id, out var messageId))
                            throw new InvalidDataException("Kafka delivery did not carry an outbox message id.");

                        var row = workload.Validate(messageId, KafkaHeader(delivery.Message.Headers, KafkaOutboxHeaders.ContentType),
                            delivery.Message.Value);
                        trace?.Received(messageId, delivery.Partition.Value, delivery.Offset.Value);
                        group.Add(new KafkaDelivery(row, delivery.Partition, delivery.Offset));
                    }
                    while (group.Count < pollSize && (delivery = consumer.Consume(TimeSpan.Zero)) is not null);

                    var processing = ProcessKafkaPollAsync(services, workload, settings, group, token);
                    await CompleteInboxPollAsync(processing);
                    token.ThrowIfCancellationRequested();

                    if (settings.ProbeBrokerRedelivery && group.Any(item => workload.TryRequestBrokerReplay(item.Row)))
                    {
                        // The inbox work is durable. Rewind this poll per partition and keep the earlier offset frontier.
                        foreach (var partition in group.GroupBy(static item => item.Partition))
                        {
                            var first = partition.First();
                            consumer.Seek(new TopicPartitionOffset(topic, first.Partition, first.Offset));
                        }

                        continue;
                    }

                    // A poll only advances offsets after every inbox transaction in it succeeded. Poll order is partition order,
                    // even when offsets have gaps, so a failed group can never be skipped by advancing a later offset.
                    foreach (var item in group)
                    {
                        // Partitions can finish out of poll order. Include the time the oldest durable inbox commit
                        // spent waiting for the rest of the poll before its offset could advance.
                        var committedAt = item.Row.BusinessCommitAt;
                        oldestPendingCommitAt = committedInboxRows.Count == 0
                            ? committedAt : Math.Min(oldestPendingCommitAt, committedAt);
                        nextOffsets[item.Partition] = new Offset(item.Offset.Value + 1);
                        committedInboxRows.Add(item.Row);
                        if (committedInboxRows.Count == settings.KafkaCommitEvery)
                            CommitPending();
                    }

                    if (settings.KafkaCommitEvery == 0)
                        CommitPending();
                    else
                        CommitExpired();
                }

                double RemainingCommitMilliseconds() => settings.KafkaCommitMilliseconds -
                    Stopwatch.GetElapsedTime(oldestPendingCommitAt).TotalMilliseconds;

                void CommitExpired()
                {
                    if (committedInboxRows.Count > 0 && RemainingCommitMilliseconds() <= 0)
                        CommitPending();
                }

                async Task CompleteInboxPollAsync(Task processing)
                {
                    if (committedInboxRows.Count == 0 || processing.IsCompleted)
                    {
                        await processing;
                        return;
                    }

                    try
                    {
                        await processing.WaitAsync(TimeSpan.FromMilliseconds(Math.Max(0, RemainingCommitMilliseconds())));
                    }
                    catch (TimeoutException)
                    {
                        try
                        {
                            if (!processing.IsCompleted && !token.IsCancellationRequested)
                                CommitPending();
                        }
                        finally
                        {
                            // Observe completion or the inbox's own exception before closing its service provider.
                            await processing;
                        }
                    }
                }

                void CommitPending()
                {
                    consumer.Commit(nextOffsets.Select(offset => new TopicPartitionOffset(topic, offset.Key, offset.Value)));
                    foreach (var row in committedInboxRows)
                        workload.Acknowledged(row);
                    committedInboxRows.Clear();
                    nextOffsets.Clear();
                    oldestPendingCommitAt = 0;
                }
            }
            finally { consumer.Close(); }
        }, CancellationToken.None);
    }

    private static Task ProcessKafkaPollAsync(
        IServiceProvider services, Workload workload, Settings settings, List<KafkaDelivery> group, CancellationToken ct)
    {
        if (!settings.KafkaOrdered)
            return Task.WhenAll(group.Chunk(settings.InboxBatch).Select(chunk =>
                workload.HandleAsync(services, [.. chunk.Select(static item => item.Row)], ct)));

        return Parallel.ForEachAsync(group.GroupBy(static item => item.Partition),
            new ParallelOptions { MaxDegreeOfParallelism = settings.Consumers, CancellationToken = ct },
            async (partition, token) =>
            {
                foreach (var chunk in partition.Chunk(settings.InboxBatch))
                    await workload.HandleAsync(services, [.. chunk.Select(static item => item.Row)], token);
            });
    }

    private static string? KafkaHeader(Headers? headers, string key) =>
        headers is not null && headers.TryGetLastBytes(key, out var value) && value is not null
            ? Encoding.UTF8.GetString(value) : null;

    private readonly record struct KafkaDelivery(Observation Row, Partition Partition, Offset Offset);
}
