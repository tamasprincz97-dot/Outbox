using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;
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
        services.AddTestSchema().AddNpgsqlInboxServices(source);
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

    // The workers start after all 21 deliveries are queued, so the first worker takes a group of 16 and the second one of 5:
    // the poison shares a group with good messages wherever the broker put it.
    [Fact]
    public async Task RabbitMqClient_TheGuidesGroups_DeadLetterOnlyAMessageThatAlwaysTimesOut()
    {
        await using var source = await PrepareAsync();
        var (queue, dead) = await DeclareAsync(delayedRetryMinimum: 100);
        var poison = OutboxMessageIds.New();
        var good = Enumerable.Range(0, 20).Select(_ => OutboxMessageIds.New()).ToList();
        await PublishAsync(queue, good.Take(5).Append(poison).Concat(good.Skip(5)));
        await using var connection = await broker.ConnectAmqp091Async();
        var handler = await ConsumeInGroupsAsync(connection, queue, source, poison);
        await WaitForAsync(() => Task.FromResult(Volatile.Read(ref handler.Deliveries) == 21), "every message queued");
        using var stop = new CancellationTokenSource();
        var workers = StartWorkers(handler, stop.Token);

        await WaitForAsync(async () => await MessagesInAsync(dead) is var deadLettered && (deadLettered > 1
            || deadLettered == 1 && await CountAsync(source, "SELECT count(*) FROM outage_rows") == good.Count),
            "the poison dead-lettered and the rest processed, or a second message dead-lettered");

        await StopAsync(stop, workers);
        Assert.Equal(1u, await MessagesInAsync(dead));
        Assert.True(handler.PoisonSharedAGroup);
        Assert.Equal(6, handler.PoisonDeliveries); // the first delivery and five redeliveries
        // No good message was returned, so none spent part of its delivery limit on the poison's group.
        Assert.Equal(good.Count, handler.Deliveries - handler.PoisonDeliveries);
        await using (var channel = await connection.CreateChannelAsync())
            Assert.Equal(poison.ToString("D"), (await RabbitMqPublisherFixture.GetAsync(channel, dead, Patience)).BasicProperties.MessageId);
        await AssertEveryMessageProcessedOnceAsync(source, good);
        await DeleteQueuesAsync(queue, dead);
    }

    // As at the single handler's test: few messages and a short redelivery delay, so a reject in place of the nack would
    // dead-letter a waiting group.
    [Fact]
    public async Task RabbitMqClient_TheGuidesGroups_ADatabaseRestartDeadLettersNoHealthyMessage()
    {
        const int messages = 12;
        await using var source = await PrepareAsync();
        var (queue, dead) = await DeclareAsync(delayedRetryMinimum: 100);
        var ids = Enumerable.Range(0, messages).Select(_ => OutboxMessageIds.New()).ToArray();
        await PublishAsync(queue, ids.Take(messages / 4));
        await using var connection = await broker.ConnectAmqp091Async();
        var handler = await ConsumeInGroupsAsync(connection, queue, source, poison: Guid.Empty);
        using var stop = new CancellationTokenSource();
        var workers = StartWorkers(handler, stop.Token);

        await WaitForFirstQuarterAsync(source, messages);
        await WhileDatabaseIsStoppedAsync(async () =>
        {
            await PublishAsync(queue, ids.Skip(messages / 4));
            await handler.DatabaseFailure.Task.WaitAsync(Patience);
        });
        await WaitForAsync(async () => await CountAsync(source, "SELECT count(DISTINCT message_id) FROM outage_rows") == messages
            || await MessagesInAsync(dead) > 0, "every message processed or one dead-lettered");

        await StopAsync(stop, workers);
        Assert.Equal(0u, await MessagesInAsync(dead));
        await AssertEveryMessageProcessedOnceAsync(source, ids);
        output.WriteLine($"OUTAGE RabbitMQ.Client groups messages={messages} deliveries={handler.Deliveries}");
        await DeleteQueuesAsync(queue, dead);
    }

    [Fact]
    public async Task RabbitMqClient_TheGuidesGroups_ProcessTheSameIdTwiceInOneGroupOnceAndAcknowledgeBoth()
    {
        await using var source = await PrepareAsync();
        var (queue, dead) = await DeclareAsync(delayedRetryMinimum: 100);
        var id = OutboxMessageIds.New();
        await PublishAsync(queue, [id, id]);
        await using var connection = await broker.ConnectAmqp091Async();
        var handler = await ConsumeInGroupsAsync(connection, queue, source, poison: Guid.Empty);
        // Listed before the workers start: until its first refresh the broker lists 0, which would pass without an acknowledgement.
        await WaitForAsync(async () => Volatile.Read(ref handler.Deliveries) == 2 && await ReadyAndUnacknowledgedAsync(queue) == 2,
            "both copies queued and listed");
        using var stop = new CancellationTokenSource();
        var workers = StartWorkers(handler, stop.Token);

        await WaitForAsync(async () => await CountAsync(source, "SELECT count(*) FROM outage_rows") == 1
            && await ReadyAndUnacknowledgedAsync(queue) == 0, "the id processed and both copies acknowledged");

        await StopAsync(stop, workers);
        Assert.Equal(2, handler.Deliveries);
        Assert.Equal(0u, await MessagesInAsync(dead));
        await AssertEveryMessageProcessedOnceAsync(source, [id]);
        await DeleteQueuesAsync(queue, dead);
    }

    // A group fails while the service stops: the worker ends without an exception, so the service can close the channel,
    // and the message returns to the queue without a settlement of its own.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RabbitMqClient_TheGuidesGroups_AFailureDuringShutdownEndsTheWorkerAndSettlesNothing(bool databaseAway)
    {
        await using var source = await PrepareAsync();
        var (queue, dead) = await DeclareAsync(delayedRetryMinimum: 100);
        await PublishAsync(queue, [OutboxMessageIds.New()]);
        using var stop = new CancellationTokenSource();
        await using (var connection = await broker.ConnectAmqp091Async())
        {
            var handler = await ConsumeInGroupsAsync(connection, queue, source, poison: Guid.Empty, new FailsWhileStopping(stop, databaseAway));

            await Task.WhenAll(StartWorkers(handler, stop.Token)).WaitAsync(Patience);

            Assert.Equal(1, handler.Deliveries);
            Assert.Equal(0, handler.Settlements);
        }
        await WaitForAsync(async () => await MessagesInAsync(queue) == 1, "the message back in the queue");
        Assert.Equal(0u, await MessagesInAsync(dead));
        await DeleteQueuesAsync(queue, dead);
    }

    // The broker closes the consumer's connection after the first group commits and before it is acknowledged. The
    // client's automatic recovery opens a new channel under the same IChannel and consumer, and the same workers go on.
    [Fact]
    public async Task RabbitMqClient_TheGuidesGroups_AConnectionClosedBeforeTheAcknowledgementLosesNoWorker()
    {
        const int messages = 20;
        await using var source = await PrepareAsync();
        var (queue, dead) = await DeclareAsync(delayedRetryMinimum: 100);
        var ids = Enumerable.Range(0, messages).Select(_ => OutboxMessageIds.New()).ToList();
        await PublishAsync(queue, ids);
        await using var connection = await broker.ConnectAmqp091Async();
        var handler = await ConsumeInGroupsAsync(connection, queue, source, poison: Guid.Empty);
        handler.AfterCommit = () => broker.ExecAsync("rabbitmqctl", "close_all_connections", "test");
        await WaitForAsync(() => Task.FromResult(Volatile.Read(ref handler.Deliveries) == messages), "every message queued");
        using var stop = new CancellationTokenSource();
        var workers = StartWorkers(handler, stop.Token);

        await WaitForAsync(async () => Volatile.Read(ref handler.Redeliveries) > 0
            && await CountAsync(source, "SELECT count(*) FROM outage_rows") == messages, "every message processed after a redelivery");
        ids.Add(OutboxMessageIds.New());
        await PublishAsync(queue, ids.TakeLast(1));
        await WaitForAsync(async () => await CountAsync(source, "SELECT count(*) FROM outage_rows") == messages + 1,
            "the message published after the recovery processed");

        Assert.Null(handler.AfterCommit);
        Assert.DoesNotContain(workers, worker => worker.IsCompleted);
        await StopAsync(stop, workers);
        Assert.Equal(0u, await MessagesInAsync(dead));
        await AssertEveryMessageProcessedOnceAsync(source, ids);
        output.WriteLine($"OUTAGE RabbitMQ.Client groups closed deliveries={handler.Deliveries} redeliveries={handler.Redeliveries}");
        await DeleteQueuesAsync(queue, dead);
    }

    private sealed class FailsWhileStopping(CancellationTokenSource stop, bool databaseAway) : IInboxRepository
    {
        public ValueTask<IInboxProcessingSession?> BeginProcessingAsync(Guid messageId, int consumerId, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public async ValueTask ExecuteProcessingAsync<TState>(Func<TState, CancellationToken, ValueTask> attempt, TState state,
            CancellationToken ct = default)
        {
            await stop.CancelAsync();
            throw databaseAway ? new NpgsqlException("The connection failed", new SocketException()) : new InvalidOperationException("The handler failed");
        }
    }

    /// <summary>
    /// docs/guide.md, "RabbitMQ.Client in groups": the worker loop and the settlement rules are the guide's
    /// <c>OrderPlacedGroups</c>, with the shared Npgsql repository in place of a scope, <see cref="DatabaseOutageRetry.Matches"/>
    /// as <c>DatabaseAway</c> and counters in place of the log. The callback queues every delivery, because the test sends
    /// no poison body. The handler inserts the message ids, or times out when the group holds the poison message.
    /// </summary>
    private sealed class GroupHandler(IChannel channel, IInboxRepository inbox, Guid poison)
    {
        private readonly record struct Delivery(ulong Tag, Guid MessageId);

        private readonly Channel<Delivery> _pending = Channel.CreateUnbounded<Delivery>();
        public int Deliveries;
        public int Redeliveries;
        public int PoisonDeliveries;
        public bool PoisonSharedAGroup;
        public int Settlements;
        public Func<Task>? AfterCommit;
        public readonly TaskCompletionSource DatabaseFailure = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task OnReceivedAsync(object sender, BasicDeliverEventArgs delivery)
        {
            Interlocked.Increment(ref Deliveries);
            if (delivery.Redelivered) Interlocked.Increment(ref Redeliveries);
            var messageId = Guid.Parse(delivery.BasicProperties.MessageId!);
            if (messageId == poison) Interlocked.Increment(ref PoisonDeliveries);
            _pending.Writer.TryWrite(new Delivery(delivery.DeliveryTag, messageId));
            return Task.CompletedTask;
        }

        public async Task RunWorkerAsync(CancellationToken ct)
        {
            var group = new List<Delivery>(16);
            try
            {
                while (await _pending.Reader.WaitToReadAsync(ct))
                {
                    group.Clear();
                    while (group.Count < 16 && _pending.Reader.TryRead(out var delivery)) group.Add(delivery);
                    if (group.Count > 0) await SettleGroupAsync(group, ct);
                }
            }
            catch (Exception) when (ct.IsCancellationRequested) { }
        }

        private async Task<bool> SettleGroupAsync(IReadOnlyList<Delivery> group, CancellationToken ct)
        {
            if (group.Count > 1 && group.Any(delivery => delivery.MessageId == poison)) PoisonSharedAGroup = true;
            try
            {
                await ProcessAsync(group, ct);
            }
            catch (Exception) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception) when (DatabaseOutageRetry.Matches(exception))
            {
                DatabaseFailure.TrySetResult();
                await Task.Delay(TimeSpan.FromSeconds(1), ct);
                await SettleAsync(group, static (channel, tag) => channel.BasicNackAsync(tag, multiple: false, requeue: true));
                return false;
            }
            catch (Exception) when (group.Count > 1)
            {
                for (var index = 0; index < group.Count; index++)
                {
                    if (!await SettleGroupAsync([group[index]], ct))
                    {
                        await SettleAsync(group.Skip(index + 1), static (channel, tag) => channel.BasicNackAsync(tag, multiple: false, requeue: true));
                        return false;
                    }
                }
                return true;
            }
            catch (Exception)
            {
                await SettleAsync(group, static (channel, tag) => channel.BasicRejectAsync(tag, requeue: true));
                return true;
            }

            if (Interlocked.Exchange(ref AfterCommit, null) is { } hook) await hook();
            await SettleAsync(group, static (channel, tag) => channel.BasicAckAsync(tag, multiple: false));
            return true;
        }

        private async Task SettleAsync(IEnumerable<Delivery> deliveries, Func<IChannel, ulong, ValueTask> settle)
        {
            foreach (var delivery in deliveries)
            {
                Interlocked.Increment(ref Settlements);
                try { await settle(channel, delivery.Tag); }
                catch (Exception) { } // the guide logs it
            }
        }

        private ValueTask ProcessAsync(IReadOnlyList<Delivery> group, CancellationToken ct) =>
            InboxProcessor.ProcessBatchAsync(inbox, [.. group.Select(static delivery => delivery.MessageId)], 7,
                static async (state, session, ct) =>
                {
                    var remaining = new HashSet<Guid>(session.NewMessageIds);
                    Guid[] fresh = [.. state.Group.Where(delivery => remaining.Remove(delivery.MessageId)).Select(static delivery => delivery.MessageId)];
                    if (fresh.Contains(state.Poison))
                    {
                        var transaction = (NpgsqlTransaction)session.Transaction;
                        await using var sleep = new NpgsqlCommand("SELECT pg_sleep(5)", transaction.Connection, transaction) { CommandTimeout = 1 };
                        await sleep.ExecuteNonQueryAsync(ct);
                    }
                    await InsertAsync(session, fresh, ct);
                }, (Group: group, Poison: poison), ct);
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
            TestSchema.In("CREATE TABLE IF NOT EXISTS outage_rows (message_id uuid NOT NULL); TRUNCATE outage_rows; TRUNCATE outbox.inbox_messages"));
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
        var handler = new GuideHandler(channel, new NpgsqlInboxRepository(source, schema: TestSchema.Current), poison, nackEverything);
        var consumer = new AsyncEventingBasicConsumer(channel);
        consumer.ReceivedAsync += handler.OnReceivedAsync;
        await channel.BasicConsumeAsync(queue, autoAck: false, consumer);
        return handler;
    }

    // The guide's wiring: prefetch 128 for 8 workers and groups of 16, ConsumerDispatchConcurrency left at 1.
    private static async Task<GroupHandler> ConsumeInGroupsAsync(IConnection connection, string queue, NpgsqlDataSource source, Guid poison,
        IInboxRepository? inbox = null)
    {
        var channel = await connection.CreateChannelAsync();
        await channel.BasicQosAsync(prefetchSize: 0, prefetchCount: 128, global: false);
        var handler = new GroupHandler(channel, inbox ?? new NpgsqlInboxRepository(source, schema: TestSchema.Current), poison);
        var consumer = new AsyncEventingBasicConsumer(channel);
        consumer.ReceivedAsync += handler.OnReceivedAsync;
        await channel.BasicConsumeAsync(queue, autoAck: false, consumer);
        return handler;
    }

    private static Task[] StartWorkers(GroupHandler handler, CancellationToken ct) =>
        [.. Enumerable.Range(0, 8).Select(_ => handler.RunWorkerAsync(ct))];

    // Cancellation at shutdown ends every worker without an exception.
    private static async Task StopAsync(CancellationTokenSource stop, Task[] workers)
    {
        await stop.CancelAsync();
        await Task.WhenAll(workers).WaitAsync(Patience);
    }

    // Ready and unacknowledged together; the AMQP passive declare counts only the ready ones. For a quorum queue the broker
    // refreshes this number about every 5 s, and lists 0 before the first refresh.
    private async Task<long> ReadyAndUnacknowledgedAsync(string queue)
    {
        var result = await broker.ExecAsync("rabbitmqctl", "list_queues", "--quiet", "--no-table-headers", "name", "messages");
        var line = result.Stdout.Split('\n').Select(static line => line.Split('\t')).Single(fields => fields[0] == queue);
        return long.Parse(line[1].Trim());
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
