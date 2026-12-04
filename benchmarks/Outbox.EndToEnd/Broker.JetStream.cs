using System.Threading.Channels;
using NATS.Client.Core;
using NATS.Client.JetStream;
using NATS.Client.JetStream.Models;
using Npgsql;
using Princz.Outbox.Transport.Nats;

namespace Outbox.EndToEnd;

internal static partial class Program
{
    private static async Task RunJetStreamAsync(NpgsqlDataSource source, Workload workload, Settings settings, string stream,
        CancellationToken ct)
    {
        var url = Environment.GetEnvironmentVariable("OUTBOX_COMPARISON_NATS") ?? "nats://127.0.0.1:44222";
        var subject = $"outbox.e2e.{stream}";
        await using var connection = new NatsConnection(new NatsOpts { Url = url, Name = stream });
        var js = new NatsJSContext(connection);
        await js.CreateStreamAsync(new StreamConfig(stream, [subject])
        {
            Storage = StreamConfigStorage.File,
            NumReplicas = settings.JetStreamReplicas
        }, ct);
        try
        {
            // With no delivery subject this durable consumer uses pull requests. Its server-side credit bounds the inbox queue.
            var consumer = await js.CreateOrUpdateConsumerAsync(stream, new ConsumerConfig("inbox")
            {
                AckPolicy = ConsumerConfigAckPolicy.Explicit,
                MaxAckPending = settings.Prefetch
            }, ct);
            await using var publisher = new NatsOutboxPublisher(connection, new NatsOutboxPublisherOptions
            {
                Subject = subject, Serializer = workload.Serializer, AckTimeout = TimeSpan.FromSeconds(30)
            });
            await MeasureAsync(source, workload, settings, stream, publisher, ReceiveAsync, ct);

            async Task ReceiveAsync(IServiceProvider services, CancellationToken token)
            {
                using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
                var failure = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var pending = Channel.CreateBounded<(Observation Row, INatsJSMsg<byte[]> Delivery)>(
                    new BoundedChannelOptions(settings.Prefetch) { SingleWriter = true, SingleReader = settings.Consumers == 1 });
                var workers = StartInboxWorkers(services, workload, settings, pending.Reader, SettleAsync, failure, stop.Token);
                var reader = ReadAsync();
                try
                {
                    await failure.Task.WaitAsync(token);
                }
                finally
                {
                    await stop.CancelAsync();
                    await reader;
                    await Task.WhenAll(workers);
                }

                async Task ReadAsync()
                {
                    try
                    {
                        var options = new NatsJSConsumeOpts { MaxMsgs = settings.Prefetch };
                        await foreach (var delivery in consumer.ConsumeAsync<byte[]>(opts: options, cancellationToken: stop.Token))
                        {
                            delivery.EnsureSuccess();
                            if (!Guid.TryParse(JetStreamHeader(delivery.Headers, NatsOutboxHeaders.MessageId), out var id))
                                throw new InvalidDataException("JetStream delivery did not carry an outbox message id.");

                            var row = workload.Validate(id, JetStreamHeader(delivery.Headers, NatsOutboxHeaders.ContentType),
                                delivery.Data);
                            await pending.Writer.WriteAsync((row, delivery), stop.Token);
                        }

                        if (!stop.IsCancellationRequested)
                            throw new IOException("The JetStream pull consumer stopped receiving.");
                    }
                    catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
                    catch (Exception ex) { failure.TrySetException(ex); }
                }
            }
        }
        finally
        {
            // Deleting the isolated stream also deletes its durable consumer.
            await CleanUpBrokerAsync($"delete JetStream stream {stream}",
                async token => { await js.DeleteStreamAsync(stream, token); });
        }

        static ValueTask SettleAsync(INatsJSMsg<byte[]> delivery, bool replay, CancellationToken token) =>
            replay ? delivery.NakAsync(cancellationToken: token) : delivery.AckAsync(new AckOpts { DoubleAck = true }, token);
    }

    private static string? JetStreamHeader(NatsHeaders? headers, string key) =>
        headers is not null && headers.TryGetLastValue(key, out var value) ? value : null;
}
