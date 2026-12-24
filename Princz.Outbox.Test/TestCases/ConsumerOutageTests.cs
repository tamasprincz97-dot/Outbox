using System.Net;
using System.Net.Sockets;
using MassTransit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Princz.Outbox.Persistence.Npgsql;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using Princz.Outbox.Transport.MassTransit;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using RabbitMQ.Client.Exceptions;
using Samples.Shared;
using Testcontainers.PostgreSql;
using Xunit;
using Xunit.Abstractions;

namespace Princz.Outbox.Test.TestCases;

/// <summary>
/// The consumer recipes of the README and docs/guide.md against a PostgreSQL restart, on RabbitMQ 4.4 quorum queues: healthy
/// messages wait for the database instead of going to the error or dead-letter queue, and a message that always fails still
/// reaches the dead-letter queue. The retry policy matches the Shipping and Billing samples; the raw handler mirrors the
/// guide's settlement rules.
/// </summary>
public sealed class ConsumerOutageTests(ConsumerOutageTests.Database database, RabbitMqPublisherFixture broker, ITestOutputHelper output)
    : IClassFixture<ConsumerOutageTests.Database>, IClassFixture<RabbitMqPublisherFixture>
{
    private const int Messages = 400;
    private static readonly TimeSpan Outage = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(25);

    /// <summary>A database of its own with a fixed host port, so the connection string stays valid across the restart.</summary>
    public sealed class Database : TestDbInDockerFixture
    {
        protected override PostgreSqlBuilder Configure(PostgreSqlBuilder builder)
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            return builder.WithPortBinding(port, 5432);
        }
    }

    public sealed record OutageEvent(Guid OutboxMessageId) : IOutboxEvent;

    public sealed class OutageConsumer(IInboxRepository inbox, ILogger<InboxConsumer<OutageEvent>> logger)
        : InboxConsumer<OutageEvent>(inbox, logger)
    {
        protected override Task ConsumeMessage(OutageEvent message, IInboxProcessingSession session, CancellationToken ct) =>
            InsertAsync(session, [message.OutboxMessageId], ct);
    }

    public sealed class OutageBatchConsumer(IInboxRepository inbox) : InboxBatchConsumer<OutageEvent>(inbox)
    {
        protected override Task ConsumeMessages(IReadOnlyList<OutageEvent> messages, IInboxBatchProcessingSession session,
            CancellationToken ct) => InsertAsync(session, messages.Select(m => m.OutboxMessageId).ToArray(), ct);
    }

    private sealed class OutageObserver : IRetryObserver
    {
        public readonly TaskCompletionSource DatabaseFailure = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task IRetryObserver.PostCreate<T>(RetryPolicyContext<T> context) => Task.CompletedTask;
        Task IRetryObserver.PreRetry<T>(RetryContext<T> context) => Task.CompletedTask;
        Task IRetryObserver.RetryFault<T>(RetryContext<T> context) => Task.CompletedTask;
        Task IRetryObserver.RetryComplete<T>(RetryContext<T> context) => Task.CompletedTask;

        Task IRetryObserver.PostFault<T>(RetryContext<T> context)
        {
            DatabaseFailure.TrySetResult();
            return Task.CompletedTask;
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(8)]
    public async Task MassTransit_WithTheDocumentedRetry_ADatabaseRestartMovesNoHealthyMessageToTheErrorQueue(int group)
    {
        var queue = "outage-mt-" + Guid.NewGuid().ToString("N")[..8];
        await using var source = await PrepareAsync();
        var observer = new OutageObserver();
        var services = new ServiceCollection().AddLogging();
        services.AddNpgsqlInboxServices(source);
        services.AddMassTransit(x =>
        {
            if (group == 1) x.AddConsumer<OutageConsumer>();
            else
            {
                x.AddConsumer<OutageBatchConsumer>(c => c.Options<BatchOptions>(o => o
                    .SetMessageLimit(group).SetTimeLimit(TimeSpan.FromMilliseconds(10))));
            }
            x.UsingRabbitMq((context, cfg) =>
            {
                cfg.Host(new Uri(broker.ConnectionString));
                cfg.ReceiveEndpoint(queue, e =>
                {
                    e.SetQuorumQueue();
                    e.ConfigureConsumeTopology = false;
                    e.PrefetchCount = 16;
                    e.UseMessageRetry(retry =>
                    {
                        DatabaseOutageRetry.Configure(retry);
                        retry.ConnectRetryObserver(observer);
                    });
                    if (group == 1) e.ConfigureConsumer<OutageConsumer>(context);
                    else e.ConfigureConsumer<OutageBatchConsumer>(context);
                });
            });
        });
        await using var provider = services.BuildServiceProvider();
        var bus = provider.GetRequiredService<IBusControl>();
        await bus.StartAsync(new CancellationTokenSource(Patience).Token);
        try
        {
            // The endpoint's own exchange: a send to queue: would declare a classic queue, which the quorum one refuses.
            var endpoint = await bus.GetSendEndpoint(new Uri("exchange:" + queue));
            var ids = Enumerable.Range(0, Messages).Select(_ => OutboxMessageIds.New()).ToArray();
            async Task SendAsync(IEnumerable<Guid> batch)
            {
                using var sending = new CancellationTokenSource(Patience);
                await Task.WhenAll(batch.Select(id => endpoint.Send(new OutageEvent(id), sending.Token)));
            }

            await SendAsync(ids.Take(Messages / 4));
            await WaitForFirstQuarterAsync(source, Messages);
            await WhileDatabaseIsStoppedAsync(async () =>
            {
                await SendAsync(ids.Skip(Messages / 4));
                await observer.DatabaseFailure.Task.WaitAsync(Patience);
            });
            await WaitForAsync(async () => await CountAsync(source, "SELECT count(DISTINCT message_id) FROM outage_rows") == Messages
                || await MessagesInAsync(queue + "_error") > 0, "every message processed or one in the error queue");

            output.WriteLine($"OUTAGE MassTransit group={group} messages={Messages} errorQueue={await MessagesInAsync(queue + "_error")}");
            Assert.Equal(0u, await MessagesInAsync(queue + "_error"));
            await AssertEveryMessageProcessedOnceAsync(source, ids);
        }
        finally
        {
            await bus.StopAsync(new CancellationTokenSource(Patience).Token);
            await DeleteQueuesAsync(queue, queue + "_error", queue + "_skipped");
        }
    }

    // Few messages and a short redelivery delay, so each failed message comes back often enough during the outage that a
    // reject in place of the nack would dead-letter it.
    [Fact]
    public async Task RabbitMqClient_TheGuidesHandler_ADatabaseRestartDeadLettersNoHealthyMessage()
    {
        const int messages = 12;
        await using var source = await PrepareAsync();
        var (queue, dead) = await DeclareAsync(delayedRetryMinimum: 100);
        var ids = Enumerable.Range(0, messages).Select(_ => OutboxMessageIds.New()).ToArray();
        await PublishAsync(queue, ids.Take(messages / 4));
        await using var connection = await ConsumerConnectionAsync();
        var handler = await ConsumeAsync(connection, queue, source, poison: Guid.Empty, nackEverything: false);

        await WaitForFirstQuarterAsync(source, messages);
        await WhileDatabaseIsStoppedAsync(async () =>
        {
            await PublishAsync(queue, ids.Skip(messages / 4));
            await handler.DatabaseFailure.Task.WaitAsync(Patience);
        });
        await WaitForAsync(async () => await CountAsync(source, "SELECT count(DISTINCT message_id) FROM outage_rows") == messages
            || await MessagesInAsync(dead) > 0, "every message processed or one dead-lettered");

        Assert.Equal(0u, await MessagesInAsync(dead));
        await AssertEveryMessageProcessedOnceAsync(source, ids);
        output.WriteLine($"OUTAGE RabbitMQ.Client messages={messages} deliveries={handler.Deliveries}");
        await DeleteQueuesAsync(queue, dead);
    }

    // RabbitMQ 4.3 stopped counting basic.nack towards x-delivery-limit; basic.reject still counts. The message here times
    // out on every delivery, which is not an outage, so the guide's handler rejects it.
    [Fact]
    public async Task RabbitMqClient_TheGuidesHandler_DeadLettersAMessageThatAlwaysTimesOutAfterTheDeliveryLimit()
    {
        await using var source = await PrepareAsync();
        // The guide's 1 s minimum delay, shortened so the test stays short.
        var (queue, dead) = await DeclareAsync(delayedRetryMinimum: 100);
        var poison = OutboxMessageIds.New();
        var good = Enumerable.Range(0, 20).Select(_ => OutboxMessageIds.New()).ToList();
        await PublishAsync(queue, good.Prepend(poison));
        await using var connection = await ConsumerConnectionAsync();
        var handler = await ConsumeAsync(connection, queue, source, poison, nackEverything: false);

        await WaitForAsync(async () => await MessagesInAsync(dead) == 1
            && await CountAsync(source, "SELECT count(*) FROM outage_rows") == good.Count, "the poison dead-lettered, the rest processed");

        Assert.Equal(6, handler.PoisonDeliveries); // the first delivery and five redeliveries
        await using (var channel = await connection.CreateChannelAsync())
            Assert.Equal(poison.ToString("D"), (await RabbitMqPublisherFixture.GetAsync(channel, dead, Patience)).BasicProperties.MessageId);
        await AssertEveryMessageProcessedOnceAsync(source, good);
        await DeleteQueuesAsync(queue, dead);
    }

    // The guide before RabbitMQ 4.3: a nack on every exception never reaches the delivery limit.
    [Fact]
    public async Task RabbitMqClient_NackingEveryFailure_RedeliversAMessageThatAlwaysFailsWithoutEnd()
    {
        await using var source = await PrepareAsync();
        var (queue, dead) = await DeclareAsync(delayedRetryMinimum: null);
        var poison = OutboxMessageIds.New();
        var good = Enumerable.Range(0, 20).Select(_ => OutboxMessageIds.New()).ToList();
        await PublishAsync(queue, good.Prepend(poison));
        await using var connection = await ConsumerConnectionAsync();
        var handler = await ConsumeAsync(connection, queue, source, poison, nackEverything: true);

        await WaitForAsync(() => Task.FromResult(Volatile.Read(ref handler.PoisonDeliveries) >= 50), "50 deliveries of the poison");

        Assert.Equal(0u, await MessagesInAsync(dead));
        await AssertEveryMessageProcessedOnceAsync(source, good);
        await connection.CloseAsync();
        await DeleteQueuesAsync(queue, dead);
    }

    /// <summary>
    /// docs/guide.md, "Consumers on other transports": the catch blocks are the guide's. The handler inserts the message id,
    /// or times out on the poison message.
    /// </summary>
    private sealed class GuideHandler(IChannel channel, IInboxRepository inbox, Guid poison, bool nackEverything)
    {
        public int Deliveries;
        public int PoisonDeliveries;
        public readonly TaskCompletionSource DatabaseFailure = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task OnReceivedAsync(object sender, BasicDeliverEventArgs delivery)
        {
            Interlocked.Increment(ref Deliveries);
            var messageId = Guid.Parse(delivery.BasicProperties.MessageId!);
            var bad = messageId == poison;
            if (bad) Interlocked.Increment(ref PoisonDeliveries);
            try
            {
                await InboxProcessor.ProcessAsync(inbox, messageId, 7, static async (state, session, ct) =>
                {
                    if (state.Bad && state.NackEverything) throw new InvalidOperationException("The message always fails.");
                    if (state.Bad)
                    {
                        var transaction = (NpgsqlTransaction)session.Transaction;
                        await using var sleep = new NpgsqlCommand("SELECT pg_sleep(5)", transaction.Connection, transaction) { CommandTimeout = 1 };
                        await sleep.ExecuteNonQueryAsync(ct);
                    }
                    await InsertAsync(session, [state.MessageId], ct);
                }, (MessageId: messageId, Bad: bad, NackEverything: nackEverything), NullLogger.Instance, delivery.CancellationToken);
            }
            catch (Exception) when (nackEverything)
            {
                await channel.BasicNackAsync(delivery.DeliveryTag, multiple: false, requeue: true);
                return;
            }
            catch (Exception exception) when (DatabaseOutageRetry.Matches(exception))
            {
                DatabaseFailure.TrySetResult();
                await Task.Delay(TimeSpan.FromSeconds(1));
                await channel.BasicNackAsync(delivery.DeliveryTag, multiple: false, requeue: true);
                return;
            }
            catch (Exception)
            {
                await channel.BasicRejectAsync(delivery.DeliveryTag, requeue: true);
                return;
            }

            await channel.BasicAckAsync(delivery.DeliveryTag, multiple: false);
        }
    }

    private static async Task InsertAsync(IInboxProcessingSession session, Guid[] messageIds, CancellationToken ct)
    {
        var transaction = (NpgsqlTransaction)session.Transaction;
        await using var insert = new NpgsqlCommand("INSERT INTO outage_rows SELECT unnest($1::uuid[])", transaction.Connection, transaction)
            { Parameters = { new() { Value = messageIds } } };
        await insert.ExecuteNonQueryAsync(ct);
    }

    private async Task<NpgsqlDataSource> PrepareAsync()
    {
        var source = NpgsqlDataSource.Create(database.TestDbInDocker.ConnectionString);
        await using var command = source.CreateCommand(
            "CREATE TABLE IF NOT EXISTS outage_rows (message_id uuid NOT NULL); TRUNCATE outage_rows; TRUNCATE outbox.inbox_messages");
        await command.ExecuteNonQueryAsync();
        return source;
    }

    private static Task WaitForFirstQuarterAsync(NpgsqlDataSource source, int messages) =>
        WaitForAsync(async () => await CountAsync(source, "SELECT count(*) FROM outage_rows") == messages / 4, "the first quarter processed");

    private async Task WhileDatabaseIsStoppedAsync(Func<Task> exercise)
    {
        await database.TestDbInDocker.StopAsync();
        try
        {
            await Task.WhenAll(exercise(), Task.Delay(Outage));
        }
        finally
        {
            await database.TestDbInDocker.StartAsync();
        }
    }

    private static async Task AssertEveryMessageProcessedOnceAsync(NpgsqlDataSource source, IReadOnlyCollection<Guid> expected)
    {
        await using var command = source.CreateCommand("SELECT message_id FROM outage_rows");
        await using var reader = await command.ExecuteReaderAsync();
        var actual = new List<Guid>(expected.Count);
        while (await reader.ReadAsync())
            actual.Add(reader.GetGuid(0));
        Assert.Equal(expected.Order(), actual.Order());
    }

    private static async Task<long> CountAsync(NpgsqlDataSource source, string sql)
    {
        await using var command = source.CreateCommand(sql);
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    private static async Task WaitForAsync(Func<Task<bool>> condition, string what)
    {
        var deadline = DateTime.UtcNow + Patience;
        while (!await condition())
        {
            Assert.True(DateTime.UtcNow < deadline, $"Not reached within {Patience}: {what}.");
            await Task.Delay(100);
        }
    }

    /// <summary>The guide's queue: quorum, x-delivery-limit 5 and a dead-letter queue, with delayed retry when a minimum is given.</summary>
    private async Task<(string Queue, string Dead)> DeclareAsync(int? delayedRetryMinimum)
    {
        var queue = "outage-rb-" + Guid.NewGuid().ToString("N")[..8];
        var dead = queue + "-dead";
        await using var connection = await broker.ConnectAmqp091Async();
        await using var channel = await connection.CreateChannelAsync();
        await channel.QueueDeclareAsync(dead, true, false, false, new Dictionary<string, object?> { ["x-queue-type"] = "quorum" });
        var arguments = new Dictionary<string, object?>
        {
            ["x-queue-type"] = "quorum", ["x-delivery-limit"] = 5, ["x-dead-letter-exchange"] = "", ["x-dead-letter-routing-key"] = dead,
        };
        if (delayedRetryMinimum is { } minimum)
        {
            arguments["x-delayed-retry-type"] = "all";
            arguments["x-delayed-retry-min"] = minimum;
            arguments["x-delayed-retry-max"] = minimum * 30;
        }
        await channel.QueueDeclareAsync(queue, true, false, false, arguments);
        return (queue, dead);
    }

    private async Task PublishAsync(string queue, IEnumerable<Guid> ids)
    {
        await using var connection = await broker.ConnectAmqp091Async();
        await using var channel = await connection.CreateChannelAsync(new CreateChannelOptions(true, true));
        await Task.WhenAll(ids.Select(id => channel.BasicPublishAsync("", queue, true,
            new BasicProperties { Persistent = true, MessageId = id.ToString("D") }, new byte[16]).AsTask()));
    }

    private Task<IConnection> ConsumerConnectionAsync() =>
        new ConnectionFactory { Uri = new Uri(broker.ConnectionString), ConsumerDispatchConcurrency = 8 }.CreateConnectionAsync();

    private static async Task<GuideHandler> ConsumeAsync(IConnection connection, string queue, NpgsqlDataSource source, Guid poison,
        bool nackEverything)
    {
        var channel = await connection.CreateChannelAsync();
        await channel.BasicQosAsync(0, 16, false);
        var handler = new GuideHandler(channel, new NpgsqlInboxRepository(source), poison, nackEverything);
        var consumer = new AsyncEventingBasicConsumer(channel);
        consumer.ReceivedAsync += handler.OnReceivedAsync;
        await channel.BasicConsumeAsync(queue, autoAck: false, consumer);
        return handler;
    }

    private async Task<uint> MessagesInAsync(string queue)
    {
        await using var connection = await broker.ConnectAmqp091Async();
        await using var channel = await connection.CreateChannelAsync();
        try { return (await channel.QueueDeclarePassiveAsync(queue)).MessageCount; }
        catch (OperationInterruptedException exception) when (exception.ShutdownReason?.ReplyCode == 404)
        {
            return 0; // MassTransit creates the error queue on the first failure.
        }
    }

    private async Task DeleteQueuesAsync(params string[] queues)
    {
        await using var connection = await broker.ConnectAmqp091Async();
        await using var channel = await connection.CreateChannelAsync();
        foreach (var queue in queues) await channel.QueueDeleteAsync(queue);
    }
}
