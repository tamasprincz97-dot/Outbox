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
            await using var publisher = await RabbitMqOutboxPublisher.CreateAsync(connection,
                new RabbitMqOutboxPublisherOptions { RoutingKey = queue, Serializer = workload.Serializer }, ct);
            await MeasureAsync(source, workload, settings, queue, publisher, ReceiveAsync, ct);
        }
        finally
        {
            await channel.QueueDeleteAsync(queue, cancellationToken: CancellationToken.None);
        }

        async Task ReceiveAsync(IInboxRepository inbox, CancellationToken token)
        {
            var failure = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var consumer = new AsyncEventingBasicConsumer(channel);
            consumer.ReceivedAsync += async (_, delivery) =>
            {
                try
                {
                    if (!Guid.TryParse(delivery.BasicProperties.MessageId, out var id))
                        throw new InvalidDataException("RabbitMQ delivery did not carry an outbox message id.");

                    var row = await workload.ProcessAsync(inbox, id, delivery.BasicProperties.ContentType, delivery.Body, token);
                    await channel.BasicAckAsync(delivery.DeliveryTag, multiple: false, cancellationToken: token);
                    workload.Acknowledged(row);
                }
                catch (Exception ex) { failure.TrySetException(ex); }
            };

            await channel.BasicQosAsync(prefetchSize: 0, prefetchCount: 100, global: false, cancellationToken: token);
            var tag = await channel.BasicConsumeAsync(queue, autoAck: false, consumer, cancellationToken: token);
            try { await failure.Task.WaitAsync(token); }
            finally { await channel.BasicCancelAsync(tag, cancellationToken: CancellationToken.None); }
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
                while (true)
                {
                    var delivery = consumer.Consume(token);
                    var id = Header(delivery.Message.Headers, KafkaOutboxHeaders.MessageId);
                    if (!Guid.TryParse(id, out var messageId))
                        throw new InvalidDataException("Kafka delivery did not carry an outbox message id.");

                    var row = await workload.ProcessAsync(inbox, messageId,
                        Header(delivery.Message.Headers, KafkaOutboxHeaders.ContentType), delivery.Message.Value, token);
                    consumer.Commit(delivery);
                    workload.Acknowledged(row);
                }
            }
            finally { consumer.Close(); }
        }, CancellationToken.None);
    }

    private static string? Header(Confluent.Kafka.Headers headers, string key) =>
        headers.TryGetLastBytes(key, out var value) && value is not null ? Encoding.UTF8.GetString(value) : null;
}
