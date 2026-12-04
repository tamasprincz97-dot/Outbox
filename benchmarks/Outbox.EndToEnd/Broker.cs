using System.Text;
using Confluent.Kafka;
using Confluent.Kafka.Admin;
using Npgsql;
using Princz.Outbox;
using Princz.Outbox.Transport.Kafka;
using Princz.Outbox.Transport.RabbitMq;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace Outbox.EndToEnd;

internal static partial class Program
{
    private static async Task RunRabbitAsync(NpgsqlDataSource source, Workload workload, Settings settings, string queue,
        CancellationToken ct)
    {
        var factory = new ConnectionFactory
        {
            Uri = new Uri(Environment.GetEnvironmentVariable("OUTBOX_COMPARISON_AMQP") ?? "amqp://compare:compare@127.0.0.1:55672/")
        };
        await using var connection = await factory.CreateConnectionAsync(ct);
        await using var channel = await connection.CreateChannelAsync(cancellationToken: ct);
        await channel.QueueDeclareAsync(queue, durable: true, exclusive: false, autoDelete: false, cancellationToken: ct);
        try
        {
            // RabbitMQ's flow control blocks a whole connection, so a publisher can share one with the consumer or not.
            await using var publishing = settings.SeparateConnection ? await factory.CreateConnectionAsync(ct) : null;
            await using var publisher = await RabbitMqOutboxPublisher.CreateAsync(publishing ?? connection,
                new RabbitMqOutboxPublisherOptions
                {
                    RoutingKey = queue, Serializer = workload.Serializer, ChannelCount = settings.Channels
                }, ct);
            await MeasureAsync(source, workload, settings, queue, publisher, ReceiveAsync, ct);
        }
        finally
        {
            await channel.QueueDeleteAsync(queue, cancellationToken: CancellationToken.None);
        }

        async Task ReceiveAsync(IInboxRepository inbox, CancellationToken token)
        {
            var failure = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            // The client reuses the body after the callback, so the callback decodes it and queues the result.
            var pending = System.Threading.Channels.Channel.CreateUnbounded<(Observation Row, ulong Tag)>();
            var consumer = new AsyncEventingBasicConsumer(channel);
            consumer.ReceivedAsync += (_, delivery) =>
            {
                try
                {
                    if (!Guid.TryParse(delivery.BasicProperties.MessageId, out var id))
                        throw new InvalidDataException("RabbitMQ delivery did not carry an outbox message id.");

                    pending.Writer.TryWrite((workload.Validate(id, delivery.BasicProperties.ContentType, delivery.Body),
                        delivery.DeliveryTag));
                }
                catch (Exception ex) { failure.TrySetException(ex); }

                return Task.CompletedTask;
            };

            // Each worker runs one inbox transaction at a time, over up to --inbox-batch deliveries, and acks after its commit.
            var workers = Enumerable.Range(0, settings.Consumers).Select(_ => Task.Run(async () =>
            {
                try
                {
                    var group = new List<(Observation Row, ulong Tag)>(settings.InboxBatch);
                    while (await pending.Reader.WaitToReadAsync(token))
                    {
                        group.Clear();
                        while (group.Count < settings.InboxBatch && pending.Reader.TryRead(out var item))
                            group.Add(item);
                        if (group.Count == 0)
                            continue;

                        await workload.HandleAsync(inbox, [.. group.Select(static item => item.Row)], token);
                        foreach (var (row, tag) in group)
                        {
                            await channel.BasicAckAsync(tag, multiple: false, cancellationToken: token);
                            workload.Acknowledged(row);
                        }
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { }
                catch (Exception ex) { failure.TrySetException(ex); }
            }, CancellationToken.None)).ToArray();

            await channel.BasicQosAsync(prefetchSize: 0, prefetchCount: (ushort)settings.Prefetch, global: false,
                cancellationToken: token);
            var tag = await channel.BasicConsumeAsync(queue, autoAck: false, consumer, cancellationToken: token);
            try { await failure.Task.WaitAsync(token); }
            finally
            {
                await channel.BasicCancelAsync(tag, cancellationToken: CancellationToken.None);
                await Task.WhenAll(workers);
            }
        }
    }

    private static async Task RunKafkaAsync(NpgsqlDataSource source, Workload workload, Settings settings, string topic,
        CancellationToken ct)
    {
        var brokers = Environment.GetEnvironmentVariable("OUTBOX_COMPARISON_KAFKA") ?? "127.0.0.1:39092";
        using var admin = new AdminClientBuilder(new AdminClientConfig { BootstrapServers = brokers }).Build();
        await admin.CreateTopicsAsync([new TopicSpecification { Name = topic, NumPartitions = 1, ReplicationFactor = 1 }],
            new CreateTopicsOptions { RequestTimeout = TimeSpan.FromSeconds(20) });
        try
        {
            await using var publisher = new KafkaOutboxPublisher(
                new ProducerConfig { BootstrapServers = brokers, Acks = Acks.All, EnableIdempotence = true },
                new KafkaOutboxPublisherOptions { Topic = topic, Serializer = workload.Serializer });
            await MeasureAsync(source, workload, settings, topic, publisher, ReceiveAsync, ct);
        }
        finally
        {
            try
            {
                await admin.DeleteGroupsAsync([topic], new DeleteGroupsOptions { RequestTimeout = TimeSpan.FromSeconds(20) });
            }
            catch (DeleteGroupsException ex) when (ex.Results.All(static result => result.Error.Code == ErrorCode.GroupIdNotFound))
            {
                // A failed startup may leave no consumer group to delete.
            }
            finally
            {
                await admin.DeleteTopicsAsync([topic], new DeleteTopicsOptions { RequestTimeout = TimeSpan.FromSeconds(20) });
            }
        }

        Task ReceiveAsync(IInboxRepository inbox, CancellationToken token) => Task.Run(async () =>
        {
            using var consumer = new ConsumerBuilder<Ignore, byte[]>(new ConsumerConfig
            {
                BootstrapServers = brokers,
                GroupId = topic,
                EnableAutoCommit = false,
                EnableAutoOffsetStore = false
            }).Build();
            consumer.Assign(new TopicPartitionOffset(topic, new Partition(0), Offset.Beginning));
            try
            {
                // Up to --consumers transactions of --inbox-batch deliveries run at once; one offset commit covers them.
                var size = settings.Consumers * settings.InboxBatch;
                var group = new List<(Observation Row, ConsumeResult<Ignore, byte[]> Delivery)>(size);
                while (true)
                {
                    group.Clear();
                    var delivery = consumer.Consume(token);
                    while (true)
                    {
                        var id = Header(delivery.Message.Headers, KafkaOutboxHeaders.MessageId);
                        if (!Guid.TryParse(id, out var messageId))
                            throw new InvalidDataException("Kafka delivery did not carry an outbox message id.");

                        group.Add((workload.Validate(messageId, Header(delivery.Message.Headers, KafkaOutboxHeaders.ContentType),
                            delivery.Message.Value), delivery));
                        if (group.Count == size || (delivery = consumer.Consume(TimeSpan.Zero)) is null)
                            break;
                    }

                    await Task.WhenAll(group.Chunk(settings.InboxBatch).Select(chunk =>
                        workload.HandleAsync(inbox, [.. chunk.Select(static item => item.Row)], token)));
                    consumer.Commit(group[^1].Delivery);
                    foreach (var (row, _) in group)
                        workload.Acknowledged(row);
                }
            }
            finally { consumer.Close(); }
        }, CancellationToken.None);
    }

    private static string? Header(Confluent.Kafka.Headers headers, string key) =>
        headers.TryGetLastBytes(key, out var value) && value is not null ? Encoding.UTF8.GetString(value) : null;
}
