using System.Diagnostics;
using System.Threading.Channels;
using Princz.Outbox.Transport.RabbitMq;
using Princz.Outbox.Transport.RabbitMqAmqp10;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using Amqp10 = RabbitMQ.AMQP.Client;

namespace Outbox.EndToEnd;

internal static partial class Program
{
    private static readonly TimeSpan BrokerCleanupTimeout = TimeSpan.FromSeconds(15);

    private static async Task RunRabbitAsync(BenchmarkDatabase database, Workload workload, Settings settings, string queue,
        CancellationToken ct)
    {
        var uri = new Uri(Environment.GetEnvironmentVariable("OUTBOX_COMPARISON_AMQP") ?? "amqp://compare:compare@127.0.0.1:55672/");
        var factory = new ConnectionFactory { Uri = uri };
        await using var connection = await factory.CreateConnectionAsync(ct);
        await using var channel = await connection.CreateChannelAsync(cancellationToken: ct);
        await channel.QueueDeclareAsync(queue, durable: true, exclusive: false, autoDelete: false,
            arguments: new Dictionary<string, object?> { ["x-queue-type"] = settings.RabbitQueue }, cancellationToken: ct);
        try
        {
            if (settings.Broker == "rabbitmq-amqp10")
            {
                // The AMQP 1.0 publisher owns its publishing connection and one sender link for this routing key.
                await using var publisher = await RabbitMqAmqp10OutboxPublisher.CreateAsync(
                    Amqp10.ConnectionSettingsBuilder.Create().Uri(uri).SaslMechanism(Amqp10.SaslMechanism.Plain)
                        .ContainerId(queue).Build(),
                    new RabbitMqAmqp10OutboxPublisherOptions { RoutingKey = queue, Serializer = workload.Serializer }, ct);
                await MeasureAsync(database, workload, settings, queue, publisher, ReceiveAsync, ct);
            }
            else
            {
                // RabbitMQ's flow control blocks a whole connection, so the 0.9.1 publisher can use a separate one.
                await using var publishing = settings.SeparateConnection ? await factory.CreateConnectionAsync(ct) : null;
                if (settings.Direct)
                {
                    await using var sender = new DirectSender(publishing ?? connection, queue, workload);
                    await MeasureAsync(database, workload, settings, queue, null, ReceiveAsync, ct, sender);
                    return;
                }

                await using var publisher = await RabbitMqOutboxPublisher.CreateAsync(publishing ?? connection,
                    new RabbitMqOutboxPublisherOptions
                    {
                        RoutingKey = queue, Serializer = workload.Serializer, ChannelCount = settings.Channels
                    }, ct);
                await MeasureAsync(database, workload, settings, queue, publisher, ReceiveAsync, ct);
            }
        }
        finally
        {
            await CleanUpBrokerAsync($"delete RabbitMQ queue {queue}",
                async token => { await channel.QueueDeleteAsync(queue, cancellationToken: token); });
        }

        async Task ReceiveAsync(IServiceProvider services, CancellationToken token)
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
            using var ackGate = settings.Consumers > 1 ? new SemaphoreSlim(1, 1) : null;
            var failure = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            // Prefetch bounds this queue. RabbitMQ reuses the body after the callback, so validate inside the callback.
            var pending = Channel.CreateUnbounded<(Observation Row, ulong Delivery)>();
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
            consumer.ShutdownAsync += (_, reason) =>
            {
                if (!stop.IsCancellationRequested)
                    failure.TrySetException(new IOException($"RabbitMQ consumer channel closed: {reason}"));
                return Task.CompletedTask;
            };

            await channel.BasicQosAsync(prefetchSize: 0, prefetchCount: checked((ushort)settings.Prefetch), global: false,
                cancellationToken: stop.Token);
            var consumerTag = await channel.BasicConsumeAsync(queue, autoAck: false, consumer, cancellationToken: stop.Token);
            var workers = StartInboxWorkers(services, workload, settings, pending.Reader, SettleAsync, failure, stop.Token);
            try
            {
                await failure.Task.WaitAsync(token);
            }
            finally
            {
                await stop.CancelAsync();
                await Task.WhenAll(workers);
                await CleanUpBrokerAsync($"cancel RabbitMQ consumer {consumerTag}",
                    ct => channel.BasicCancelAsync(consumerTag, cancellationToken: ct));
            }

            async ValueTask SettleAsync(ulong tag, bool replay, CancellationToken settleToken)
            {
                // Workers may commit out of delivery order. Serialize settlements on the shared channel.
                if (ackGate is not null)
                    await ackGate.WaitAsync(settleToken);
                try
                {
                    if (replay)
                        await channel.BasicNackAsync(tag, multiple: false, requeue: true, cancellationToken: settleToken);
                    else
                        await channel.BasicAckAsync(tag, multiple: false, cancellationToken: settleToken);
                }
                finally
                {
                    ackGate?.Release();
                }
            }
        }
    }

    private static Task[] StartInboxWorkers<TDelivery>(
        IServiceProvider services, Workload workload, Settings settings,
        ChannelReader<(Observation Row, TDelivery Delivery)> pending,
        Func<TDelivery, bool, CancellationToken, ValueTask> settle, TaskCompletionSource failure, CancellationToken token) =>
        Enumerable.Range(0, settings.Consumers).Select(_ => Task.Run(async () =>
        {
            // --inbox-linger-ms: one timer per worker, re-armed per wait, so lingering allocates nothing per group.
            CancellationTokenSource? linger = null;
            try
            {
                var group = new List<Observation>(settings.InboxBatch);
                var deliveries = new List<TDelivery>(settings.InboxBatch);
                while (await pending.WaitToReadAsync(token))
                {
                    group.Clear();
                    deliveries.Clear();
                    TakeQueued();
                    if (group.Count == 0)
                        continue;

                    // Without a linger, a group is whatever is queued at this instant, so its size follows runtime timing
                    // (review N8). With one, the worker waits up to the linger after its first delivery to fill the group.
                    if (settings.InboxLingerMilliseconds > 0 && group.Count < settings.InboxBatch)
                    {
                        var lingerEnd = Stopwatch.GetTimestamp()
                            + settings.InboxLingerMilliseconds * Stopwatch.Frequency / 1000;
                        while (group.Count < settings.InboxBatch)
                        {
                            var remaining = Stopwatch.GetElapsedTime(Stopwatch.GetTimestamp(), lingerEnd);
                            if (remaining <= TimeSpan.Zero)
                                break;
                            linger ??= CancellationTokenSource.CreateLinkedTokenSource(token);
                            linger.CancelAfter(remaining);
                            bool more;
                            try { more = await pending.WaitToReadAsync(linger.Token); }
                            catch (OperationCanceledException) when (!token.IsCancellationRequested)
                            {
                                // The linger ran out; a cancelled source cannot be reset, so the next wait takes a new one.
                                linger.Dispose();
                                linger = null;
                                break;
                            }

                            if (!linger.TryReset())
                            {
                                linger.Dispose();
                                linger = null;
                            }

                            if (!more)
                                break;
                            TakeQueued();
                        }
                    }

                    await workload.HandleAsync(services, group, token);
                    for (var index = 0; index < group.Count; index++)
                    {
                        var row = group[index];
                        var replay = settings.ProbeBrokerRedelivery && workload.TryRequestBrokerReplay(row);
                        await settle(deliveries[index], replay, token);
                        if (!replay)
                            workload.Acknowledged(row);
                    }
                }

                void TakeQueued()
                {
                    while (group.Count < settings.InboxBatch && pending.TryRead(out var item))
                    {
                        Interlocked.CompareExchange(ref item.Row.WorkerDequeuedAt, Stopwatch.GetTimestamp(), 0);
                        group.Add(item.Row);
                        deliveries.Add(item.Delivery);
                    }
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception ex) { failure.TrySetException(ex); }
            finally { linger?.Dispose(); }
        }, CancellationToken.None)).ToArray();

    private static async Task CleanUpBrokerAsync(string operation, Func<CancellationToken, Task> cleanup)
    {
        using var limit = new CancellationTokenSource(BrokerCleanupTimeout);
        try
        {
            await cleanup(limit.Token);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Could not {operation}: {ex.Message}");
        }
    }
}
