using System.Diagnostics;
using System.Text.Json;
using DotNetCore.CAP;
using DotNetCore.CAP.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Outbox.FrameworkComparison;
using Princz.Outbox;
using Princz.Outbox.Persistence.EFCore;
using Princz.Outbox.Transport.RabbitMq;
using Headers = DotNetCore.CAP.Messages.Headers;

// One role of one arm: Outbox.FrameworkComparison.Cap <settings.json>. ../framework_comparison.py starts it.
var settings = RoleSettings.Load(args[0]);
await using var notifySource = NpgsqlDataSource.Create(settings.Database);
var times = new ConsumerTimes();
var builder = ArmHost.CreateBuilder(times);
var services = builder.Services;

switch (settings.Role)
{
    case "schema":
        await ArmHost.CreateSchemaAsync(settings);
        Arm.AddCap(services, settings with { Tuned = true }); // with the table of the storage lock
        await using (var tables = services.BuildServiceProvider())
            await tables.GetRequiredService<IStorageInitializer>().InitializeAsync(CancellationToken.None);
        return;
    case "exchange":
        await ArmHost.DeclareExchangeAsync(settings, RabbitMQOptions.DefaultExchangeName, RabbitMQ.Client.ExchangeType.Topic);
        return;
    // CAP sends from the process that published. A dispatcher of the native arms is another instance of the same application: it
    // publishes nothing and takes over what an instance that is gone left in the outbox.
    case "producer" or "dispatcher" when settings.System is "native" or "direct":
        services.AddDbContext<AppDb>(o => o.UseNpgsql(settings.Database).AddInterceptors(new CommitWatch(_ => Arm.Committed.Value?.Invoke())));
        Arm.AddCap(services, settings);
        break;
    case "producer": LibrarySide.AddProducer(services, settings, notifySource, Arm.Serializer, Arm.Wire); break;
    case "dispatcher": LibrarySide.AddDispatcher(services, settings, notifySource, Arm.Serializer, Arm.Wire); break;
    case "consumer": Arm.AddConsumer(services, settings, times); break;
    default: throw new ArgumentException($"Unknown role {settings.Role}.");
}

using var host = builder.Build();
await host.StartAsync();
await ArmHost.RunAsync(host, settings, Arm.Active(host.Services, settings), settings.Role == "producer" ? Arm.Writer(host.Services, settings) : null, times);

namespace Outbox.FrameworkComparison
{
    internal static class Arm
    {
        private const string Topic = "order.placed";
        public const string Group = "order-placed", Persistent = "arrived-persistent";

        // The time for which this library's default remembers duplicates (OutboxOptions.InboxRetentionDuration).
        public static readonly TimeSpan TunedDuplicateWindow = TimeSpan.FromDays(32);

        // ------------------------------------------------------------------ CAP

        public static void AddCap(IServiceCollection services, RoleSettings settings) => services.AddCap(cap =>
        {
            if (settings.System == "direct") cap.UseInMemoryStorage(); // no outbox: what is not sent is gone with the process
            else cap.UsePostgreSql(settings.Database);
            cap.UseRabbitMQ(broker =>
            {
                broker.HostName = settings.BrokerHost;
                broker.Port = settings.BrokerPort;
                broker.VirtualHost = settings.VirtualHost;
                broker.UserName = settings.BrokerUser;
                broker.Password = settings.BrokerPassword;
                if (settings.QuorumNodes > 0) broker.QueueArguments.QueueType = "quorum";
                // Only to see the delivery mode in the handler: CAP's header does not have it.
                broker.CustomHeadersBuilder = static (delivery, _) => [new(Persistent, $"{delivery.BasicProperties.Persistent}")];
                if (!settings.Tuned) return;
                broker.PublishConfirms = true;
                broker.BasicQosOptions = new RabbitMQOptions.BasicQos(100);
            });
            if (!settings.Tuned) return;
            cap.EnablePublishParallelSend = true;   // the default sends within the caller's commit
            cap.ConsumerThreadCount = 20;           // the default handles one message at a time
            cap.UseStorageLock = true;              // CAP asks for it as soon as an application has more than one instance
            // The first pass over what was left behind: the defaults are 60 s and only rows older than 240 s. 30 s is the least
            // that CAP recommends for the second.
            cap.FailedRetryInterval = 10;
            cap.FallbackWindowLookbackSeconds = 30;
            cap.CollectorCleaningInterval = (int)settings.CleanupIntervalSeconds;
        });

        // ------------------------------------------------------------------ producer

        /// <summary>Called right after the commit of the producer's transaction, before CAP sends in the same call.</summary>
        public static readonly AsyncLocal<Action?> Committed = new();

        public static ProducerLoop.WriteAsync Writer(IServiceProvider root, RoleSettings settings) => settings.System == "native"
            ? (message, headers, rollback, committed) => WriteAsync(root, settings, message, headers, rollback, committed)
            : EventWriter.Create(root, settings, (_, _, _) => Task.CompletedTask,
                direct: static (scope, message, headers) => PublishAsync(scope.GetRequiredService<ICapPublisher>(), message, headers),
                // The least that a CAP consumer needs from another publisher: its two headers. CAP gives the AMQP message id and
                // the first of them the same value, and so does this.
                options: static headers =>
                {
                    var id = Guid.CreateVersion7();
                    return new() { EventId = id, Headers = new Dictionary<string, object>(headers) { [Headers.MessageId] = $"{id}", [Headers.MessageName] = Topic } };
                });

        /// <summary>CAP's outbox wants the transaction first, and the save before the event or after it. Else as EventWriter.</summary>
        private static async Task WriteAsync(IServiceProvider root, RoleSettings settings, OrderPlaced message, Dictionary<string, object> headers,
            bool rollback, Action committed)
        {
            var planted = EventWriter.Planted(settings, message);
            await using var scope = root.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDb>();
            var cap = scope.ServiceProvider.GetRequiredService<ICapPublisher>();
            db.Orders.Add(EventWriter.OrderOf(message));
            await using (var transaction = await db.Database.BeginTransactionAsync(cap, autoCommit: false))
            {
                await db.SaveChangesAsync();
                if (planted != "loss") await PublishAsync(cap, message, headers);
                if (planted == "duplicate") await PublishAsync(cap, message, headers);
                if (rollback || planted == "rolled-back") await transaction.RollbackAsync();
                else
                {
                    Committed.Value = committed;
                    await transaction.CommitAsync();
                }
            }
            if (planted == "rolled-back") await PublishAsync(cap, message, headers);
        }

        private static Task PublishAsync(ICapPublisher cap, OrderPlaced message, Dictionary<string, object> headers) =>
            cap.PublishAsync(Topic, message, headers.ToDictionary(static h => h.Key, static h => (string?)$"{h.Value}")); // CAP's headers are text

        // ------------------------------------------------------------------ this library

        /// <summary>CAP reads the names of the properties with their case, so not the JSON for the web.</summary>
        public static IOutboxSerializer Serializer => new SystemTextJsonOutboxSerializer(new JsonSerializerOptions());

        public static void Wire(IServiceCollection services, RabbitMqOutboxPublisherOptions publisher)
        {
            publisher.Exchange = RabbitMQOptions.DefaultExchangeName;
            publisher.RoutingKey = Topic;
        }

        // ------------------------------------------------------------------ consumer

        public static void AddConsumer(IServiceCollection services, RoleSettings settings, ConsumerTimes times)
        {
            services.AddDbContext<AppDb>(o => o.UseNpgsql(settings.Database).AddInterceptors(CommitWatch.Effects(times)));
            if (settings.System == "library") LibrarySide.AddInboxRetention(services, settings);
            else if (settings.Tuned) services.AddHostedService<HandledMessagesCleanup>();
            services.AddSingleton(settings);
            services.AddTransient<OrderPlacedSubscriber>();
            AddCap(services, settings);
        }

        // ------------------------------------------------------------------ what is really active

        /// <summary>Read from the built container, not from the settings, so a setting that did not arrive shows.</summary>
        public static Dictionary<string, object?> Active(IServiceProvider sp, RoleSettings settings)
        {
            var active = ArmHost.Active(sp, settings, ("CAP", typeof(CapOptions)));
            LibrarySide.AddActive(active, sp, settings);
            if (sp.GetService<ICapPublisher>() is null) return active;
            var cap = sp.GetRequiredService<IOptions<CapOptions>>().Value;
            var broker = sp.GetRequiredService<IOptions<RabbitMQOptions>>().Value;
            active["cap"] = new
            {
                cap.FailedRetryInterval, cap.FallbackWindowLookbackSeconds, cap.FailedRetryCount, cap.EnablePublishParallelSend, cap.ConsumerThreadCount,
                cap.EnableSubscriberParallelExecute, cap.UseStorageLock, cap.CollectorCleaningInterval, cap.SucceedMessageExpiredAfter
            };
            active["broker"] = new { broker.PublishConfirms, broker.BasicQosOptions?.PrefetchCount, broker.QueueArguments.QueueType };
            if (settings.Role != "consumer") active["publishedRowsKeptSeconds"] = cap.SucceedMessageExpiredAfter;
            else if (settings.System == "native") active["duplicatesRememberedSeconds"] = settings.Tuned ? TunedDuplicateWindow.TotalSeconds : 0;
            return active;
        }
    }

    /// <summary>
    /// The handler of every CAP consumer. CAP has no inbox: it delivers at least once and its documentation leaves the protection
    /// against a second copy to the handler. So the default arm has none, the tuned arm has the marker that the documentation
    /// describes, and the last arm has this library's claim. Both are in the transaction of the effect.
    /// </summary>
    public sealed class OrderPlacedSubscriber(AppDb db, RoleSettings settings) : ICapSubscribe
    {
        [CapSubscribe("order.placed", Group = Arm.Group)]
        public async Task HandleAsync(OrderPlaced message, [FromCap] CapHeader headers)
        {
            var handled = Stopwatch.GetTimestamp();
            var id = headers[Headers.MessageId]!;
            await using var transaction = await db.Database.BeginTransactionAsync();
            // CAP's own ids are decimal numbers. With zeros in front one is a Guid, the same for each copy; this library's ids are one already.
            if (settings.System == "library" && !await db.TryClaimInboxAsync(Guid.Parse(id.PadLeft(32, '0')), LibrarySide.ConsumerId)) return;
            if (settings is { System: "native", Tuned: true } && await db.Database.ExecuteSqlAsync(
                $"insert into handled_messages (id, handled_at) values ({id}, now()) on conflict do nothing") == 0) return;
            db.Effects.Add(new Effect
            {
                OrderId = message.OrderId, MessageId = id, Fingerprint = message.Fingerprint(),
                Headers = EventHeaders.Text(headers.GetValueOrDefault(EventHeaders.Tenant), headers.GetValueOrDefault(EventHeaders.Attempt)),
                Persistent = headers.GetValueOrDefault(Arm.Persistent) == bool.TrueString, Handled = handled
            });
            await db.SaveChangesAsync();
            await transaction.CommitAsync();
        }
    }

    /// <summary>The markers of the tuned arm leave after the same time as this library's.</summary>
    internal sealed class HandledMessagesCleanup(IServiceScopeFactory scopes, RoleSettings settings, ILogger<HandledMessagesCleanup> log) : BackgroundService
    {
        protected override async Task ExecuteAsync(CancellationToken stop)
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(settings.CleanupIntervalSeconds));
            while (await timer.WaitForNextTickAsync(stop))
                try
                {
                    await using var scope = scopes.CreateAsyncScope();
                    var before = DateTimeOffset.UtcNow - Arm.TunedDuplicateWindow;
                    await scope.ServiceProvider.GetRequiredService<AppDb>().HandledMessages.Where(m => m.HandledAt < before).ExecuteDeleteAsync(stop);
                }
                catch (Exception error) when (error is not OperationCanceledException)
                {
                    log.LogWarning(error, "The cleanup of the handled messages failed. The next pass repeats it.");
                }
        }
    }
}
