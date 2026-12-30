using System.Diagnostics;
using System.Text.Json;
using JasperFx.CodeGeneration;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Outbox.FrameworkComparison;
using Princz.Outbox;
using Princz.Outbox.Transport.RabbitMq;
using Wolverine;
using Wolverine.EntityFrameworkCore;
using Wolverine.ErrorHandling;
using Wolverine.Persistence.Durability;
using Wolverine.Postgresql;
using Wolverine.RabbitMQ;
using Wolverine.RabbitMQ.Internal;
using Wolverine.Runtime;
#if !WOLVERINE7
using Princz.Outbox.Inbox.Wolverine;
#endif

// One role of one arm: Outbox.FrameworkComparison.Wolverine6 or .Wolverine7 <settings.json>. ../framework_comparison.py starts it.
// Both versions compile this file.
var settings = RoleSettings.Load(args[0]);
await using var notifySource = NpgsqlDataSource.Create(settings.Database);
var times = new ConsumerTimes();
var builder = ArmHost.CreateBuilder(times);

switch (settings.Role)
{
    case "schema":
        await ArmHost.CreateSchemaAsync(settings);
        builder.UseWolverine(o => o.PersistMessagesWithPostgresql(settings.Database, Arm.Schema));
        using (var tables = builder.Build()) await tables.Services.GetRequiredService<IMessageStore>().Admin.MigrateAsync();
        return;
    case "exchange":
        await ArmHost.DeclareExchangeAsync(settings, Arm.Exchange, RabbitMQ.Client.ExchangeType.Fanout);
        return;
    // Wolverine sends from the process that published. A dispatcher of the native arms is another node of the same application: it
    // publishes nothing and takes over what a node that is gone left in the outbox.
    case "producer" or "dispatcher" when settings.System is "native" or "direct": Arm.AddSender(builder, settings); break;
    case "producer": LibrarySide.AddProducer(builder.Services, settings, notifySource, Arm.Serializer, Arm.Wire); break;
    case "dispatcher": LibrarySide.AddDispatcher(builder.Services, settings, notifySource, Arm.Serializer, Arm.Wire); break;
    case "consumer": Arm.AddConsumer(builder, settings, times); break;
    default: throw new ArgumentException($"Unknown role {settings.Role}.");
}

using var host = builder.Build();
await host.StartAsync();
await ArmHost.RunAsync(host, settings, Arm.Active(host.Services, settings), settings.Role == "producer" ? Arm.Writer(host.Services, settings) : null, times);

namespace Outbox.FrameworkComparison
{
    internal static class Arm
    {
        public const string Schema = "wolverine", Exchange = "orders";
        private const string Queue = "order-placed";

        // The time for which this library's default remembers duplicates (OutboxOptions.InboxRetentionDuration).
        private static readonly TimeSpan TunedDuplicateWindow = TimeSpan.FromDays(32);

        /// <summary>The options that a channel was really created with.</summary>
        private static WolverineRabbitMqChannelOptions? s_channel;

        // ------------------------------------------------------------------ producer

        public static void AddSender(IHostApplicationBuilder builder, RoleSettings settings)
        {
            var native = settings.System == "native";
            AddDb(builder.Services, settings, native);
            builder.UseWolverine(options =>
            {
                AddBroker(options, settings);
                var orders = options.PublishMessage<OrderPlaced>().ToRabbitExchange(Exchange);
                if (!native) return;
                options.PersistMessagesWithPostgresql(settings.Database, Schema);
                options.UseEntityFrameworkCoreTransactions();
                orders.UseDurableOutbox();
            });
        }

        public static ProducerLoop.WriteAsync Writer(IServiceProvider root, RoleSettings settings)
        {
            return EventWriter.Create(root, settings,
                native: (scope, message, headers) => PublishAsync(scope.GetRequiredService<IDbContextOutbox<AppDb>>(), message, headers),
                direct: (scope, message, headers) => PublishAsync(scope.GetRequiredService<IMessageBus>(), message, headers),
                // The two halves of SaveChangesAndFlushMessagesAsync, so the time of the commit can be taken between them.
                afterCommit: scope => scope.GetRequiredService<IDbContextOutbox<AppDb>>().FlushOutgoingMessagesAsync());

            static Task PublishAsync(IMessageBus bus, OrderPlaced message, Dictionary<string, object> headers)
            {
                var options = new DeliveryOptions();
                foreach (var (name, value) in headers) options.Headers[name] = $"{value}"; // Wolverine's headers are text
                return bus.PublishAsync(message, options).AsTask();
            }
        }

        // ------------------------------------------------------------------ Wolverine

        private static void AddDb(IServiceCollection services, RoleSettings settings, bool store, params CommitWatch[] watch)
        {
            // With the integration Wolverine's rows are part of the context's own save, as its documentation advises.
            if (store) services.AddDbContextWithWolverineIntegration<AppDb>(o => o.UseNpgsql(settings.Database).AddInterceptors(watch), Schema);
            else services.AddDbContext<AppDb>(o => o.UseNpgsql(settings.Database).AddInterceptors(watch));
        }

        private static void AddBroker(WolverineOptions options, RoleSettings settings)
        {
            options.ServiceName = settings.Role == "consumer" ? "shipping" : "orders";
            options.ApplicationAssembly = typeof(Arm).Assembly;
            // Version 7 expects code generated at build time in production. Compiled at the start, the same code runs in both versions.
            options.UseRuntimeCompilation();
            options.CodeGeneration.TypeLoadMode = TypeLoadMode.Dynamic;
            options.Discovery.DisableConventionalDiscovery();
            var broker = options.UseRabbitMq(factory =>
            {
                factory.HostName = settings.BrokerHost;
                factory.Port = settings.BrokerPort;
                factory.VirtualHost = settings.VirtualHost;
                factory.UserName = settings.BrokerUser;
                factory.Password = settings.BrokerPassword;
            }).AutoProvision();
            broker.ConfigureChannelCreation(channel =>
            {
                // Without both, the defaults, Wolverine deletes an event from its outbox as soon as it is written to the socket.
                if (settings is { Tuned: true, Role: not "consumer" })
                    channel.PublisherConfirmationsEnabled = channel.PublisherConfirmationTrackingEnabled = true;
                s_channel = channel;
            });
        }

        // ------------------------------------------------------------------ this library

        /// <summary>Wolverine's JSON for the event is that of System.Text.Json for the web, so an unchanged Wolverine consumer reads it.</summary>
        public static IOutboxSerializer Serializer => new SystemTextJsonOutboxSerializer(new JsonSerializerOptions(JsonSerializerDefaults.Web));

        public static void Wire(IServiceCollection services, RabbitMqOutboxPublisherOptions publisher)
        {
            publisher.WireFormats = new OutboxWireFormats().Wolverine<OrderPlaced>(w => w.ToExchange(Exchange));
            services.AddOutboxWireFormats(publisher.WireFormats);
        }

        // ------------------------------------------------------------------ consumer

        public static void AddConsumer(IHostApplicationBuilder builder, RoleSettings settings, ConsumerTimes times)
        {
            AddDb(builder.Services, settings, store: true, CommitWatch.Effects(times));
            if (settings.System == "library") LibrarySide.AddInboxRetention(builder.Services, settings);
            builder.UseWolverine(options =>
            {
                AddBroker(options, settings);
                options.Discovery.IncludeType(typeof(OrderPlacedHandler));
                options.PersistMessagesWithPostgresql(settings.Database, Schema);
                options.UseEntityFrameworkCoreTransactions();
                // An application's setting and not the inbox's, so every arm has it. Wolverine takes at most 25 times.
                options.OnException(ArmHost.IsDatabaseOutage).RetryWithCooldown([.. Enumerable.Repeat(TimeSpan.FromSeconds(2.5), 24)]);
                var queue = options.ListenToRabbitQueue(Queue, q =>
                {
                    q.BindExchange(Exchange);
                    if (settings.QuorumNodes > 0)
                    {
                        q.QueueType = QueueType.quorum;
                        q.Arguments["x-quorum-initial-group-size"] = settings.QuorumNodes;
                    }
                });
                // Only to see the delivery mode in the handler: Wolverine's envelope does not have it. It reads nothing else here.
                queue.UseInterop((_, mapper) => mapper.MapIncomingProperty(e => e.DeliverBy!,
                    (envelope, properties) => envelope.Headers[OrderPlacedHandler.Persistent] = $"{properties.Persistent}"));
#if !WOLVERINE7
                if (settings.System == "library")
                {
                    options.UseHandlerInbox<AppDb>(_ => LibrarySide.ConsumerId);
                    // This inbox needs no copy of the message in Wolverine's own inbox. On such a listener the parallelism is the
                    // broker client's (docs/guide/messaging/transports/rabbitmq/performance.md of Wolverine).
                    queue.ProcessInline().ConsumerDispatchConcurrency(20);
                    return;
                }
#endif
                options.Policies.AutoApplyTransactions();
                queue.UseDurableInbox();
                if (!settings.Tuned) return;
                // The example of Wolverine's page about listening to RabbitMQ.
                queue.PreFetchCount(100).ListenerCount(5);
                options.Durability.KeepAfterMessageHandling = TunedDuplicateWindow;
                options.Durability.HandledMessageCleanupPollingTime = TimeSpan.FromSeconds(settings.CleanupIntervalSeconds);
            });
        }

        // ------------------------------------------------------------------ what is really active

        /// <summary>Read from the built container, not from the settings, so a setting that did not arrive shows.</summary>
        public static Dictionary<string, object?> Active(IServiceProvider sp, RoleSettings settings)
        {
            var active = ArmHost.Active(sp, settings, ("Wolverine", typeof(WolverineOptions)));
            LibrarySide.AddActive(active, sp, settings);
            if (sp.GetService<IWolverineRuntime>() is not { } runtime) return active;
            var durability = runtime.Options.Durability;
            active["durability"] = new
            {
                Mode = $"{durability.Mode}", durability.StaleNodeTimeout, durability.OrphanedMessageSweepPollingTime, durability.NodeReassignmentPollingTime,
                durability.HandledMessageCleanupPollingTime, durability.HandledMessageCleanupBatchSize
            };
            if (settings is { Role: "consumer", System: "native" }) active["duplicatesRememberedSeconds"] = durability.KeepAfterMessageHandling.TotalSeconds;
            active["confirmations"] = s_channel is null ? null : new { s_channel.PublisherConfirmationsEnabled, s_channel.PublisherConfirmationTrackingEnabled };
            active["endpoints"] = runtime.Options.Transports.SelectMany(static t => t.Endpoints()).OfType<RabbitMqEndpoint>()
                .Where(static e => $"{e.Uri}".Contains("order", StringComparison.Ordinal))
                .Select(static e => new
                {
                    Uri = $"{e.Uri}", Mode = $"{e.Mode}", e.IsListener, e.ListenerCount, e.MaxDegreeOfParallelism,
                    PreFetchCount = (e as RabbitMqQueue)?.PreFetchCount, DispatchConcurrency = (e as RabbitMqQueue)?.ConsumerDispatchConcurrency,
                    QueueType = (e as RabbitMqQueue)?.QueueType.ToString()
                }).ToArray();
            return active;
        }
    }

    /// <summary>The handler of every Wolverine consumer. Wolverine saves and commits; the inbox is around it.</summary>
    public static class OrderPlacedHandler
    {
        public const string Persistent = "arrived-persistent";

        public static void Handle(OrderPlaced message, Envelope envelope, AppDb db) => db.Effects.Add(new Effect
        {
            OrderId = message.OrderId, MessageId = $"{envelope.Id}", Fingerprint = message.Fingerprint(),
            Headers = EventHeaders.Text(envelope.Headers.GetValueOrDefault(EventHeaders.Tenant), envelope.Headers.GetValueOrDefault(EventHeaders.Attempt)),
            Persistent = envelope.Headers.GetValueOrDefault(Persistent) == bool.TrueString, Handled = Stopwatch.GetTimestamp()
        });
    }
}
