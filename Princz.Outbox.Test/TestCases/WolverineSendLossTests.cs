using System.Collections.Concurrent;
using JasperFx.CodeGeneration;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Princz.Outbox.Persistence.EFCore;
using Princz.Outbox.Persistence.Npgsql;
using Princz.Outbox.Test.TestContainers;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using Princz.Outbox.Transport.Wolverine;
using RabbitMQ.Client;
using Testcontainers.RabbitMq;
using Wolverine;
using Wolverine.ErrorHandling;
using Wolverine.RabbitMQ;
using Wolverine.RabbitMQ.Internal;
using Wolverine.Runtime;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

public sealed record WolverineLossOrder(int Number);

/// <summary>
/// The ways in which a send through the Wolverine bus could end as published without the event being safe in a queue: a message
/// that is not persistent, a sending failure rule that swallows the error, an envelope mapper whose
/// <see cref="NotSupportedException"/> Wolverine ignores, an outgoing rule that schedules the message, and a host that stops.
/// </summary>
public sealed class WolverineSendLossTests(TestDbInDockerFixture database, RabbitMqPublisherFixture fixture)
    : TestDbTestBase(database), IClassFixture<RabbitMqPublisherFixture>
{
    private const int OrderType = 9804;
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    static WolverineSendLossTests() => MessageTypeHelper.Add(OrderType, typeof(WolverineLossOrder));

    private static OutboxStoredMessage Row() => new(OutboxMessageIds.New(), OrderType, "{\"Number\":42}"u8.ToArray(), 0,
        OutboxContentFormat.Json, OutboxContentEncoding.None);

    private static string QueueName() => "outbox-loss-" + Guid.NewGuid().ToString("N");

    private static IHost HostFor(string uri, string address, Action<WolverineOptions> configure, ILoggerProvider? logs = null, bool provision = true,
        Action<IServiceCollection>? first = null, Action<IServiceCollection>? last = null, Action<WolverineOutboxPublisherOptions>? publisher = null) =>
        Host.CreateDefaultBuilder()
            .ConfigureLogging(logging =>
            {
                logging.ClearProviders().SetMinimumLevel(LogLevel.Warning);
                if (logs is not null) logging.AddProvider(logs);
            })
            .ConfigureServices(services => first?.Invoke(services))
            .ConfigureServices(services => services.AddWolverineOutboxPublisher(options =>
            {
                options.DefaultEndpoint = address;
                publisher?.Invoke(options);
            }))
            .UseWolverine(options =>
            {
                options.Durability.UseSyncRetryBlock = true;
                options.Discovery.DisableConventionalDiscovery();
                options.CodeGeneration.TypeLoadMode = TypeLoadMode.Static;
                var transport = options.UseRabbitMq(new Uri(uri)).ConfigureChannelCreation(channel =>
                {
                    channel.PublisherConfirmationsEnabled = true;
                    channel.PublisherConfirmationTrackingEnabled = true;
                });
                if (provision) transport.AutoProvision();
                configure(options);
            })
            .ConfigureServices(services => last?.Invoke(services))
            .Build();

    private async Task<Guid[]> StoreRowsAsync(int count)
    {
        await using var db = TestDbContextFactory.CreateDbContext();
        await db.Database.ExecuteSqlRawAsync(TestLayout.Tables.Truncate);
        var ids = Enumerable.Range(0, count).Select(static _ => OutboxMessageIds.New()).ToArray();
        db.OutboxMessages.AddRange(ids.Select(static id => new OutboxMessageEntity
        {
            Id = id, TypeId = OrderType, ContentFormat = OutboxContentFormat.Json, ContentEncoding = OutboxContentEncoding.None,
            Content = "{\"Number\":42}"u8.ToArray(),
        }));
        await db.SaveChangesAsync();
        return ids;
    }

    private async Task<IReadOnlyList<string?>> DrainAsync(string queue)
    {
        await using var connection = await fixture.ConnectAmqp091Async();
        await using var channel = await connection.CreateChannelAsync();
        var ids = new List<string?>();
        while (await channel.BasicGetAsync(queue, autoAck: true) is { } got) ids.Add(got.BasicProperties.MessageId);
        return ids;
    }

    private static void AddRule(SendingFailurePolicies policies, string rule)
    {
        var on = policies.OnException<TimeoutException>();
        _ = rule switch
        {
            "Discard" => on.Discard(),
            "MoveToErrorQueue" => on.MoveToErrorQueue(),
            "ScheduleRetry" => on.ScheduleRetry(TimeSpan.FromMinutes(5)),
            "RetryOnce" => on.RetryOnce(),
            "RetryTimes" => on.RetryTimes(3),
            "PauseSending" => on.PauseSending(TimeSpan.FromMilliseconds(100)),
            "CustomAction" => on.CustomAction((_, _, _) => ValueTask.CompletedTask, "does nothing"),
            _ => throw new ArgumentOutOfRangeException(nameof(rule)),
        };
    }

    // ------------------------------------------------------------------ persistence

    /// <summary>Every way in which a host can set its envelope mapper, each for its own classic durable queue.</summary>
    [Fact]
    public async Task ABrokerRestart_KeepsEveryPublishedMessageOfAClassicQueue_WhateverTheEndpointsMapper()
    {
        const int messages = 20;
        string[] queues = ["plain", "own-instance", "own-factory", "customized", "masstransit", "exchange", "named"];
        await using var broker = new RabbitMqBuilder("rabbitmq:4.4-alpine").Build();
        await broker.StartAsync();
        var hosts = new List<IHost>();
        try
        {
            foreach (var queue in queues)
            {
                var host = HostFor(broker.GetConnectionString(), queue switch
                {
                    "exchange" => "rabbitmq://exchange/orders-exchange", "named" => "a-name-of-its-own", _ => queue,
                }, options =>
                {
                    if (queue == "exchange")
                    {
                        options.PublishMessage<WolverineLossOrder>().ToRabbitExchange("orders-exchange", exchange => exchange.BindQueue(queue)).SendInline();
                        return;
                    }
                    var endpoint = options.PublishMessage<WolverineLossOrder>().ToRabbitQueue(queue).SendInline();
                    if (queue == "own-instance") endpoint.UseInterop(new ScriptedMapper(null, static _ => null));
                    if (queue == "own-factory") endpoint.UseInterop((runtime, e) => new ScriptedMapper(new RabbitMqEnvelopeMapper(e, runtime), static _ => null));
                    if (queue == "customized") endpoint.UseInterop((_, mapper) => mapper.MapPropertyToHeader(e => e.MessageType!, "x-type"));
                    if (queue == "masstransit") endpoint.UseMassTransitInterop();
                    if (queue == "named") endpoint.Named("a-name-of-its-own");
                });
                hosts.Add(host);
                await host.StartAsync();
                var publisher = host.Services.GetRequiredService<IOutboxPublisher>();
                for (var i = 0; i < messages; i++)
                    Assert.Equal(OutboxPublishStatus.Published, (await publisher.PublishAsync(Row())).Status);
            }

            await broker.StopAsync();
            await broker.StartAsync();

            await using var connection = await ConnectAfterARestartAsync(broker.GetConnectionString());
            await using var channel = await connection.CreateChannelAsync();
            var kept = new List<string>();
            foreach (var queue in queues) kept.Add($"{queue} {await channel.MessageCountAsync(queue)}");
            Assert.Equal(queues.Select(queue => $"{queue} {messages}"), kept);
        }
        finally
        {
            await Task.WhenAll(hosts.Select(async host => { await host.StopAsync(); host.Dispose(); }));
        }
    }

    // The container counts as started when its log says so, and after a restart the log still holds the line of the first start.
    private static async Task<IConnection> ConnectAfterARestartAsync(string uri)
    {
        using var deadline = new CancellationTokenSource(Patience);
        while (true)
        {
            try { return await new ConnectionFactory { Uri = new Uri(uri) }.CreateConnectionAsync(deadline.Token); }
            catch (RabbitMQ.Client.Exceptions.BrokerUnreachableException) { await Task.Delay(100, deadline.Token); }
        }
    }

    /// <summary>Wolverine builds the sender with the mapper it finds, so one built earlier would stay without the library's mapper.</summary>
    [Fact]
    public async Task AnEndpointBuiltBeforeTheHostStarts_IsRefused_ByName()
    {
        var queue = QueueName();
        using var host = HostFor(fixture.ConnectionString, queue, options => options.PublishMessage<WolverineLossOrder>().ToRabbitQueue(queue).SendInline());
        Assert.NotNull(host.Services.GetRequiredService<IWolverineRuntime>().Endpoints.EndpointFor(new Uri($"rabbitmq://queue/{queue}")));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => host.StartAsync());

        Assert.Contains(queue, error.Message, StringComparison.Ordinal);
        Assert.Contains("persistent", error.Message, StringComparison.Ordinal);
        await host.StopAsync();
    }

    // ------------------------------------------------------------------ sending failure rules

    [Theory]
    [CombinatorialRules]
    public async Task ARuleThatTakesAFailedSend_IsNotReportedAsPublished(string rule, bool telemetry, bool global)
    {
        var queue = QueueName();
        using var host = HostFor(fixture.ConnectionString, queue, options =>
        {
            var endpoint = options.PublishMessage<WolverineLossOrder>().ToRabbitQueue(queue)
                .UseInterop((runtime, e) => new ScriptedMapper(new RabbitMqEnvelopeMapper(e, runtime), static _ => new TimeoutException("the send fails")))
                .SendInline().TelemetryEnabled(telemetry);
            if (global) AddRule(options.SendingFailure, rule);
            else endpoint.ConfigureSending(policies => AddRule(policies, rule));
        });
        await host.StartAsync();
        try
        {
            var result = await host.Services.GetRequiredService<IOutboxPublisher>().PublishAsync(Row());

            Assert.Equal(OutboxPublishStatus.Failed, result.Status);
            if (rule is not ("RetryOnce" or "RetryTimes"))
            {
                Assert.Contains("sending failure rule", result.Error, StringComparison.Ordinal);
                Assert.Contains("TimeoutException", result.Error, StringComparison.Ordinal);
                Assert.Contains("may have arrived", result.Error, StringComparison.Ordinal);
            }
            Assert.Empty(await DrainAsync(queue));
        }
        finally { await host.StopAsync(); }
    }

    private sealed class CombinatorialRulesAttribute : Xunit.Sdk.DataAttribute
    {
        public override IEnumerable<object[]> GetData(System.Reflection.MethodInfo testMethod) =>
            from rule in new[] { "Discard", "MoveToErrorQueue", "ScheduleRetry", "RetryOnce", "RetryTimes", "PauseSending", "CustomAction" }
            from telemetry in new[] { true, false }
            from global in new[] { true, false }
            select new object[] { rule, telemetry, global };
    }

    /// <summary>The broker itself refuses this send, so the error comes from the client and not from a mapper.</summary>
    [Fact]
    public async Task AMissingExchange_WithADiscardRule_IsNotReportedAsPublished()
    {
        var exchange = QueueName();
        using var host = HostFor(fixture.ConnectionString, $"rabbitmq://exchange/{exchange}", options =>
            options.PublishMessage<WolverineLossOrder>().ToRabbitExchange(exchange).SendInline().ConfigureSending(policies => policies.OnException<Exception>().Discard()),
            provision: false);
        await host.StartAsync();
        try
        {
            var result = await host.Services.GetRequiredService<IOutboxPublisher>().PublishAsync(Row());
            Assert.NotEqual(OutboxPublishStatus.Published, result.Status);
        }
        finally { await host.StopAsync(); }
    }

    [Fact]
    public async Task ALostConnection_WithADiscardRule_IsAnOutage_AndSpendsNoRetry()
    {
        await using var broker = new RabbitMqBuilder("rabbitmq:4.4-alpine").Build();
        await broker.StartAsync();
        var queue = QueueName();
        using var host = HostFor(broker.GetConnectionString(), queue, options =>
        {
            options.PublishMessage<WolverineLossOrder>().ToRabbitQueue(queue).SendInline();
            options.SendingFailure.OnException<Exception>().Discard();
        });
        await host.StartAsync();
        try
        {
            var publisher = host.Services.GetRequiredService<IOutboxPublisher>();
            Assert.Equal(OutboxPublishStatus.Published, (await publisher.PublishAsync(Row())).Status);
            await broker.StopAsync();
            var guard = host.Services.GetRequiredService<WolverineOutboxGuard>();
            using var deadline = new CancellationTokenSource(Patience);
            while (!guard.IsDisconnected(new Uri($"rabbitmq://queue/{queue}"))) await Task.Delay(50, deadline.Token);

            Assert.Equal(OutboxPublishStatus.Unavailable, (await publisher.PublishAsync(Row(), deadline.Token)).Status);
        }
        finally { await host.StopAsync(); }
    }

    /// <summary>
    /// Wolverine counts a failure before it looks for a rule, and its retry block may then send the message. The library cannot
    /// tell this from a swallowed failure, so the event goes out again: a second copy, not a loss.
    /// </summary>
    [Fact]
    public async Task ARuleForAnotherError_AndAnInternalRetryThatSucceeds_IsFailed_AndTheTextSaysThatTheEventMayHaveArrived()
    {
        var queue = QueueName();
        var tries = 0;
        using var host = HostFor(fixture.ConnectionString, queue, options => options.PublishMessage<WolverineLossOrder>().ToRabbitQueue(queue)
            .UseInterop((runtime, e) => new ScriptedMapper(new RabbitMqEnvelopeMapper(e, runtime),
                _ => Interlocked.Increment(ref tries) == 1 ? new TimeoutException("only the first try fails") : null))
            .SendInline().ConfigureSending(policies => policies.OnException<FormatException>().Discard()));
        await host.StartAsync();
        try
        {
            var publisher = host.Services.GetRequiredService<IOutboxPublisher>();
            var row = Row();

            var first = await publisher.PublishAsync(row);
            Assert.Equal(OutboxPublishStatus.Failed, first.Status);
            Assert.Contains("may have arrived", first.Error, StringComparison.Ordinal);
            Assert.Equal(OutboxPublishStatus.Published, (await publisher.PublishAsync(row)).Status);

            Assert.Equal([row.Id.ToString(), row.Id.ToString()], await DrainAsync(queue));
        }
        finally { await host.StopAsync(); }
    }

    [Fact]
    public async Task ManySendsAtOnce_WithARuleThatNeverMatches_AreAllPublishedOnce()
    {
        var queue = QueueName();
        using var host = HostFor(fixture.ConnectionString, queue, options => options.PublishMessage<WolverineLossOrder>().ToRabbitQueue(queue)
            .SendInline().ConfigureSending(policies => policies.OnException<TimeoutException>().Discard()));
        await host.StartAsync();
        try
        {
            var publisher = host.Services.GetRequiredService<IOutboxPublisher>();
            var rows = Enumerable.Range(0, 200).Select(_ => Row()).ToArray();

            var results = await Task.WhenAll(rows.Select(row => Task.Run(async () => await publisher.PublishAsync(row))));

            Assert.All(results, result => Assert.Equal(OutboxPublishStatus.Published, result.Status));
            Assert.Equal(rows.Select(row => row.Id.ToString()).Order(), (await DrainAsync(queue)).Order());
        }
        finally { await host.StopAsync(); }
    }

    /// <summary>
    /// The dearest case: Wolverine's own second try delivers each time, so every attempt of the row sends a copy, and the row ends
    /// as a dead letter although the event arrived. Its text must say so, because an operator may otherwise send it again.
    /// </summary>
    [Fact]
    public async Task ARuleThatRetriesEverySend_EndsAsADeadLetterWhoseTextSaysThatTheEventMayHaveArrived()
    {
        var queue = QueueName();
        var seen = new ConcurrentDictionary<Envelope, int>(ReferenceEqualityComparer.Instance);
        using var host = HostFor(fixture.ConnectionString, queue, options => options.PublishMessage<WolverineLossOrder>().ToRabbitQueue(queue)
            .UseInterop((runtime, e) => new ScriptedMapper(new RabbitMqEnvelopeMapper(e, runtime),
                envelope => seen.AddOrUpdate(envelope, 1, static (_, tries) => tries + 1) == 1 ? new TimeoutException("every first try fails") : null))
            .SendInline().ConfigureSending(policies => policies.OnException<TimeoutException>().RetryOnce()));
        await host.StartAsync();
        try
        {
            var id = Assert.Single(await StoreRowsAsync(1));
            await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
            using var store = new NpgsqlPooledOutboxStore(source) { Schema = TestSchema.Current, Layout = TestLayout.Current, Completion = OutboxCompletion.MarkProcessed };
            var dispatcher = Dispatcher(store, host.Services.GetRequiredService<IOutboxPublisher>(), Patience,
                options => options.RetryIntervals = [TimeSpan.Zero, TimeSpan.Zero]);

            await dispatcher.DispatchAsync(OutboxReadLane.Fresh);
            for (var round = 0; round < 5; round++) await dispatcher.DispatchAsync(OutboxReadLane.Due);

            var dead = Assert.Single(await store.GetDeadLettersAsync(10));
            Assert.Equal((id, 2), (dead.Id, dead.RetryCount));
            Assert.Contains("may have arrived", dead.Error, StringComparison.Ordinal);
            Assert.Equal(Enumerable.Repeat<string?>(id.ToString(), 2), await DrainAsync(queue));
        }
        finally { await host.StopAsync(); }
    }

    [Fact]
    public async Task AtStartup_EachRuleIsNamedWithItsEndpoint_AndAHostWithoutRulesGetsNoWarning()
    {
        foreach (var withRules in new[] { true, false })
        {
            var queue = QueueName();
            var logs = new WarningLog();
            using var host = HostFor(fixture.ConnectionString, queue, options =>
            {
                var endpoint = options.PublishMessage<WolverineLossOrder>().ToRabbitQueue(queue).SendInline();
                if (!withRules) return;
                endpoint.ConfigureSending(policies => policies.OnException<TimeoutException>().Discard());
                options.SendingFailure.OnException<FormatException>().MoveToErrorQueue();
                // The same endpoint under its second address.
            }, logs, publisher: options => options.EndpointForType[typeof(WolverineLossOrder)] = $"rabbitmq://queue/{queue}");
            await host.StartAsync();
            await host.StopAsync();

            var warnings = logs.Lines.Where(line => line.Contains("sending failure rule", StringComparison.Ordinal)).ToArray();
            if (!withRules)
            {
                Assert.Empty(warnings);
                continue;
            }
            var warning = Assert.Single(warnings);
            Assert.Contains(queue, warning, StringComparison.Ordinal);
            Assert.Contains("TimeoutException", warning, StringComparison.Ordinal);
            Assert.Contains("FormatException", warning, StringComparison.Ordinal);
        }
    }

    // ------------------------------------------------------------------ rules that use the routing information

    /// <summary>
    /// The library marks on the envelope that the message reached the sender. A host may use the same property, in a rule that
    /// runs before the publisher's callback or in one that runs after it, and read it in its own mapper.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARuleThatSetsTheRoutingInformation_KeepsItForTheMapper_AndTheSendIsPublished(bool metadataRule)
    {
        var queue = QueueName();
        var seen = new ConcurrentQueue<object?>();
        using var host = HostFor(fixture.ConnectionString, queue, options =>
        {
            var endpoint = options.PublishMessage<WolverineLossOrder>().ToRabbitQueue(queue).SendInline()
                .UseInterop((runtime, e) => new ScriptedMapper(new RabbitMqEnvelopeMapper(e, runtime), envelope =>
                {
                    seen.Enqueue(envelope.RoutingInformation);
                    return null;
                }));
            if (metadataRule) options.MetadataRules.Add(new RoutingRule());
            else endpoint.CustomizeOutgoing(static envelope => envelope.RoutingInformation = "tenant-7");
        });
        await host.StartAsync();
        try
        {
            var row = Row();
            var result = await host.Services.GetRequiredService<IOutboxPublisher>().PublishAsync(row);

            Assert.Equal((OutboxPublishStatus.Published, null), (result.Status, result.Error));
            Assert.Equal("tenant-7", Assert.Single(seen));
            Assert.Equal(row.Id.ToString(), Assert.Single(await DrainAsync(queue)));
        }
        finally { await host.StopAsync(); }
    }

    private sealed class RoutingRule : IEnvelopeRule
    {
        public void Modify(Envelope envelope) { }
        public void ApplyCorrelation(IMessageContext originator, Envelope outgoing) => outgoing.RoutingInformation = "tenant-7";
    }

    /// <summary>Wolverine may map an envelope again for its own next try.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("tenant-7")]
    public void AnEnvelopeThatIsMappedTwice_ShowsTheMapperTheSameRoutingInformation(string? routing)
    {
        var seen = new List<object?>();
        var mapper = new OutboxEnvelopeMapper(new ScriptedMapper(null, envelope => { seen.Add(envelope.RoutingInformation); return null; }), new Uri("rabbitmq://queue/orders"));
        var envelope = new Envelope { RoutingInformation = routing };

        for (var i = 0; i < 2; i++) mapper.MapEnvelopeToOutgoing(envelope, new BasicProperties());

        Assert.Equal([routing, routing], seen);
    }

    // ------------------------------------------------------------------ outgoing rules that schedule

    /// <summary>Wolverine would keep a scheduled message in a local queue and return, so the row would count as published.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARuleThatSchedulesTheMessage_IsFailedBeforeAnythingIsHandedOver_AndAnImmediateSendStillWorks(bool atATime)
    {
        var queue = QueueName();
        var delay = TimeSpan.FromMilliseconds(500);
        using var host = HostFor(fixture.ConnectionString, queue, options => options.PublishMessage<WolverineLossOrder>().ToRabbitQueue(queue)
            .SendInline().CustomizeOutgoing(envelope =>
            {
                if (atATime) envelope.ScheduleAt(DateTimeOffset.UtcNow + delay);
                else envelope.ScheduleDelayed(delay);
            }));
        await host.StartAsync();
        try
        {
            var publisher = host.Services.GetRequiredService<IOutboxPublisher>();
            var result = await publisher.PublishAsync(Row());
            Assert.Equal(OutboxPublishStatus.Failed, result.Status);
            Assert.Contains("ScheduleDelayed", result.Error, StringComparison.Ordinal);
            await Task.Delay(TimeSpan.FromSeconds(2));
            Assert.Empty(await DrainAsync(queue));

            // A time that has passed is no schedule.
            delay = TimeSpan.FromSeconds(-1);
            var row = Row();
            Assert.Equal(OutboxPublishStatus.Published, (await publisher.PublishAsync(row)).Status);
            Assert.Equal([row.Id.ToString()], await DrainAsync(queue));
        }
        finally { await host.StopAsync(); }
    }

    // ------------------------------------------------------------------ a host that stops

    /// <summary>
    /// Once Wolverine stops, its retry block returns without sending, as if the send had succeeded. The send here has its route and
    /// waits in an outgoing rule while the host stops.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AHostThatStopsDuringASend_LeavesTheRowPending_WithoutSpendingARetry(bool linkStopToken)
    {
        var queue = QueueName();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim(false);
        using var host = HostFor(fixture.ConnectionString, queue, options => options.PublishMessage<WolverineLossOrder>().ToRabbitQueue(queue)
            .SendInline().CustomizeOutgoing(_ =>
            {
                entered.TrySetResult();
                Assert.True(release.Wait(Patience));
            }));
        await host.StartAsync();
        var stopping = linkStopToken ? host.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping : CancellationToken.None;
        await StoreRowsAsync(1);
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = new NpgsqlPooledOutboxStore(source) { Schema = TestSchema.Current, Layout = TestLayout.Current, Completion = OutboxCompletion.MarkProcessed };
        var dispatcher = Dispatcher(store, host.Services.GetRequiredService<IOutboxPublisher>(), Patience);

        var dispatch = Task.Run(async () => await dispatcher.DispatchAsync(OutboxReadLane.Fresh, stopping));
        try
        {
            await entered.Task.WaitAsync(Patience);
            await host.StopAsync().WaitAsync(Patience);
        }
        finally { release.Set(); }
        try { await dispatch; }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested) { /* a stop may also end the dispatch */ }

        Assert.Empty(await DrainAsync(queue));
        await using var read = TestDbContextFactory.CreateDbContext();
        var row = await read.OutboxMessages.SingleAsync();
        Assert.Equal((null, 0), (row.ProcessedOnUtc, row.RetryCount));
    }

    /// <summary>The broker has the message, so a stop at that moment must not send it again.</summary>
    [Fact]
    public async Task ASendThatTheBrokerConfirmedBeforeTheStop_IsPublished()
    {
        var queue = QueueName();
        using var tap = new BlockingTap();
        using var host = HostFor(fixture.ConnectionString, queue, options => options.PublishMessage<WolverineLossOrder>().ToRabbitQueue(queue)
            .SendInline().UseWireTap(), first: services => services.AddSingleton<IWireTap>(tap));
        await host.StartAsync();
        var publisher = host.Services.GetRequiredService<IOutboxPublisher>();
        var row = Row();

        var publish = Task.Run(async () => await publisher.PublishAsync(row));
        try
        {
            await tap.Confirmed.Task.WaitAsync(Patience);
            await host.StopAsync().WaitAsync(Patience);
        }
        finally { tap.Release.Set(); }

        Assert.Equal(OutboxPublishStatus.Published, (await publish).Status);
        Assert.Equal([row.Id.ToString()], await DrainAsync(queue));
    }

    /// <summary>
    /// The library's own worker in the same host, stopped before Wolverine, after it or at the same time. Every row that counts as
    /// published is in the queue, and the next host sends the others.
    /// </summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task TheHostedWorker_StoppedDuringASend_LosesNoRow(bool workerFirst, bool stopConcurrently)
    {
        var queue = QueueName();
        var ids = await StoreRowsAsync(5);
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        var sent = new List<string?>();
        for (var round = 0; round < 2; round++)
        {
            using var store = new NpgsqlPooledOutboxStore(source) { Schema = TestSchema.Current, Layout = TestLayout.Current, Completion = OutboxCompletion.MarkProcessed };
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var (stopping, held) = (CancellationToken.None, round);
            void AddWorker(IServiceCollection services)
            {
                services.AddSingleton<IOutboxStore>(store);
                services.AddTestSchema().AddNpgsqlOutboxServices(source);
                services.AddOutboxStorageLayout(TestLayout.Current);
                services.AddSystemTextJsonSerializer(TestDataFactory.OutboxJsonSerializerOptions);
                services.AddOutboxProcessorBackgroundService();
                services.Configure<OutboxOptions>(options => options.PollInterval = TimeSpan.FromMilliseconds(100));
                services.Configure<HostOptions>(options => options.ServicesStopConcurrently = stopConcurrently);
            }
            using var host = HostFor(fixture.ConnectionString, queue, options => options.PublishMessage<WolverineLossOrder>().ToRabbitQueue(queue)
                .SendInline().CustomizeOutgoing(_ =>
                {
                    // The first send of the first host waits for Wolverine's stop. A worker that stops first waits for the send, so
                    // the wait ends after a second and the send then succeeds.
                    if (Interlocked.Exchange(ref held, 1) != 0) return;
                    entered.TrySetResult();
                    stopping.WaitHandle.WaitOne(TimeSpan.FromSeconds(1));
                }), first: workerFirst ? AddWorker : null, last: workerFirst ? null : AddWorker);
            stopping = host.Services.GetRequiredService<IWolverineRuntime>().Cancellation;
            await host.StartAsync();
            if (round == 0) await entered.Task.WaitAsync(Patience);
            else await WaitForAllProcessedAsync();
            await host.StopAsync();

            sent.AddRange(await DrainAsync(queue));
            await using var read = TestDbContextFactory.CreateDbContext();
            var processed = await read.OutboxMessages.Where(x => x.ProcessedOnUtc != null).Select(x => x.Id).ToListAsync();
            Assert.Empty(processed.Select(id => id.ToString()).Except(sent));
        }
        Assert.Equal(ids.Select(id => id.ToString()).Order(), sent.Distinct().Order());

        async Task WaitForAllProcessedAsync()
        {
            using var deadline = new CancellationTokenSource(Patience);
            await using var read = TestDbContextFactory.CreateDbContext();
            while (await read.OutboxMessages.AnyAsync(x => x.ProcessedOnUtc == null, deadline.Token)) await Task.Delay(50, deadline.Token);
        }
    }

    /// <summary>Wolverine calls it after the broker's confirmation and before the send returns.</summary>
    private sealed class BlockingTap : IWireTap, IDisposable
    {
        public TaskCompletionSource Confirmed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ManualResetEventSlim Release { get; } = new(false);

        public ValueTask RecordSuccessAsync(Envelope envelope)
        {
            Confirmed.TrySetResult();
            Release.Wait(Patience);
            return ValueTask.CompletedTask;
        }

        public ValueTask RecordFailureAsync(Envelope envelope, Exception exception) => ValueTask.CompletedTask;
        public void Dispose() => Release.Dispose();
    }

    // ------------------------------------------------------------------ the envelope mapper

    /// <summary>With telemetry on, Wolverine catches exactly this exception and goes on as if the message had been sent.</summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task AMapperThatThrowsNotSupported_IsFailed_WithTheOriginalErrorInTheText(bool telemetry, bool discardRule)
    {
        var queue = QueueName();
        using var host = HostFor(fixture.ConnectionString, queue, options =>
        {
            var endpoint = options.PublishMessage<WolverineLossOrder>().ToRabbitQueue(queue)
                .UseInterop((_, _) => new ScriptedMapper(null, static _ => new NotSupportedException("this mapper cannot write the header")))
                .SendInline().TelemetryEnabled(telemetry);
            if (discardRule) endpoint.ConfigureSending(policies => policies.OnException<InvalidOperationException>().Discard());
        });
        await host.StartAsync();
        try
        {
            var result = await host.Services.GetRequiredService<IOutboxPublisher>().PublishAsync(Row());

            Assert.Equal(OutboxPublishStatus.Failed, result.Status);
            Assert.Contains(discardRule ? "sending failure rule" : "this mapper cannot write the header", result.Error, StringComparison.Ordinal);
            Assert.Empty(await DrainAsync(queue));
        }
        finally { await host.StopAsync(); }
    }

    /// <summary>Fails as told, and otherwise maps with <paramref name="inner"/> or sets the message id only. It never asks for persistence.</summary>
    private sealed class ScriptedMapper(IRabbitMqEnvelopeMapper? inner, Func<Envelope, Exception?> fail) : IRabbitMqEnvelopeMapper
    {
        public void MapEnvelopeToOutgoing(Envelope envelope, IBasicProperties outgoing)
        {
            if (fail(envelope) is { } error) throw error;
            if (inner is null) outgoing.MessageId = envelope.Id.ToString();
            else inner.MapEnvelopeToOutgoing(envelope, outgoing);
        }

        public void MapIncomingToEnvelope(Envelope envelope, IReadOnlyBasicProperties incoming) => inner?.MapIncomingToEnvelope(envelope, incoming);
    }

    private sealed class WarningLog : ILoggerProvider, ILogger
    {
        public ConcurrentQueue<string> Lines { get; } = new();
        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Lines.Enqueue(formatter(state, exception));
        public void Dispose() { }
    }
}
