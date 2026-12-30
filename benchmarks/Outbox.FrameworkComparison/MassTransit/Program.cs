using System.Diagnostics;
using MassTransit;
using MassTransit.Configuration;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Npgsql;
using Outbox.FrameworkComparison;
using Princz.Outbox;
using Princz.Outbox.Persistence.EFCore;
using Princz.Outbox.Transport.MassTransit;
using Princz.Outbox.Transport.RabbitMq;
using RabbitMQ.Client;

// One role of one arm: Outbox.FrameworkComparison.MassTransit <settings.json>. ../framework_comparison.py starts it.
var settings = RoleSettings.Load(args[0]);
await using var notifySource = NpgsqlDataSource.Create(settings.Database);
var times = new ConsumerTimes();
var builder = ArmHost.CreateBuilder(times);
var services = builder.Services;

switch (settings.Role)
{
    case "schema":
        await ArmHost.CreateSchemaAsync(settings);
        return;
    case "exchange":
        // The event's exchange without a queue behind it, for the test of a message without a route.
        await using (var connection = await ArmHost.ConnectAsync(settings, CancellationToken.None))
            await RabbitMqMassTransitTopology.DeclareAsync(connection, [typeof(OrderPlaced)]);
        return;
    case "producer": Arm.AddProducer(services, settings, notifySource); break;
    case "dispatcher" when settings.System == "native": Arm.AddNativeBus(services, settings, dispatch: true); break;
    case "dispatcher": LibrarySide.AddDispatcher(services, settings, notifySource, Arm.Serializer, Arm.Wire(settings)); break;
    case "consumer": Arm.AddConsumer(services, settings); break;
    default: throw new ArgumentException($"Unknown role {settings.Role}.");
}

using var host = builder.Build();
await host.StartAsync();
await ArmHost.RunAsync(host, settings, Arm.Active(host.Services, settings), settings.Role == "producer" ? Arm.Writer(host.Services, settings) : null, times);

namespace Outbox.FrameworkComparison
{
    internal static class Arm
    {
        private const string Queue = "order-placed";

        // The tuned native arm. A dispatcher in a process of its own learns of a commit only by its poll, so the poll is short.
        private static readonly TimeSpan TunedDispatchPoll = TimeSpan.FromMilliseconds(25);
        // The time for which this library's default remembers duplicates (OutboxOptions.InboxRetentionDuration).
        private static readonly TimeSpan TunedDuplicateWindow = TimeSpan.FromDays(32);

        // ------------------------------------------------------------------ producer

        public static void AddProducer(IServiceCollection services, RoleSettings settings, NpgsqlDataSource notifySource)
        {
            switch (settings.System)
            {
                case "direct":
                    services.AddDbContext<AppDb>(o => o.UseNpgsql(settings.Database));
                    AddBus(services, settings, _ => { });
                    break;
                case "native":
                    AddNativeBus(services, settings, dispatch: settings.DispatchInProducer);
                    break;
                case "library":
                    LibrarySide.AddProducer(services, settings, notifySource, Serializer, Wire(settings));
                    break;
            }
        }

        public static ProducerLoop.WriteAsync Writer(IServiceProvider root, RoleSettings settings)
        {
            return EventWriter.Create(root, settings,
                native: (scope, message, headers) => PublishAsync(scope.GetRequiredService<IPublishEndpoint>(), message, headers),
                direct: (scope, message, headers) => PublishAsync(scope.GetRequiredService<IBus>(), message, headers));

            Task PublishAsync(IPublishEndpoint endpoint, OrderPlaced message, Dictionary<string, object> headers) => endpoint.Publish(message, context =>
            {
                // Without it, the default, RabbitMQ confirms and drops an event that no queue takes. The outbox stores it with
                // the message; set on the dispatcher's bus it does not reach the broker.
                if (settings.Tuned) context.Mandatory = true;
                foreach (var (name, value) in headers) context.Headers.Set(name, value);
            });
        }

        // ------------------------------------------------------------------ MassTransit

        private static void AddBus(IServiceCollection services, RoleSettings settings, Action<IBusRegistrationConfigurator> configure,
            Action<IBusRegistrationContext, IRabbitMqBusFactoryConfigurator>? endpoints = null)
        {
            services.Configure<MassTransitHostOptions>(o => o.WaitUntilStarted = settings.Role != "producer");
            services.AddMassTransit(x =>
            {
                configure(x);
                x.UsingRabbitMq((context, cfg) =>
                {
                    cfg.Host(settings.BrokerHost, settings.BrokerPort, settings.VirtualHost, h =>
                    {
                        h.Username(settings.BrokerUser);
                        h.Password(settings.BrokerPassword);
                    });
                    endpoints?.Invoke(context, cfg);
                });
            });
        }

        /// <summary>The bus with MassTransit's own outbox: it only stores the events, or with <paramref name="dispatch"/> it also sends them.</summary>
        public static void AddNativeBus(IServiceCollection services, RoleSettings settings, bool dispatch)
        {
            services.AddDbContext<AppDb>(o => o.UseNpgsql(settings.Database));
            AddBus(services, settings, x => x.AddEntityFrameworkOutbox<AppDb>(o =>
            {
                o.UsePostgres();
                o.DisableInboxCleanupService(); // the producer's database has no inbox rows
                if (settings.Tuned)
                {
                    o.QueryDelay = TunedDispatchPoll;
                    // With the default, RepeatableRead, the parallel deliveries of one dispatcher end in serialization errors (40001)
                    // and wait up to half a minute before they go on.
                    o.IsolationLevel = System.Data.IsolationLevel.ReadCommitted;
                }
                o.UseBusOutbox(b => { if (!dispatch) b.DisableDeliveryService(); });
            }));
        }

        // ------------------------------------------------------------------ this library

        /// <summary>MassTransit's own JSON for the event, so an unchanged MassTransit consumer reads it (step 3).</summary>
        public static IOutboxSerializer Serializer => SystemTextJsonOutboxSerializer.CreateMassTransit();

        public static Action<IServiceCollection, RabbitMqOutboxPublisherOptions> Wire(RoleSettings settings) => (services, publisher) =>
        {
            publisher.WireFormats = new OutboxWireFormats().MassTransit<OrderPlaced>(m => m.Publish().NativeContent(
                new Uri($"rabbitmq://{settings.BrokerHost}:{settings.BrokerPort}/{settings.VirtualHost}"), "orders"));
            services.AddOutboxWireFormats(publisher.WireFormats);
        };

        // ------------------------------------------------------------------ consumer

        public static void AddConsumer(IServiceCollection services, RoleSettings settings)
        {
            services.AddDbContext<AppDb>(o => o.UseNpgsql(settings.Database));
            if (settings.System == "library")
            {
                services.AddInboxServicesOnSharedContext<AppDb>();
                LibrarySide.AddInboxRetention(services, settings);
            }

            AddBus(services, settings, x =>
            {
                if (settings.System == "library")
                    x.AddConsumer<OrderPlacedConsumer>((context, c) =>
                        c.Message<OrderPlaced>(m => m.UseFilter(new InboxFilter<OrderPlaced>(context, LibrarySide.ConsumerId))));
                else
                {
                    x.AddConsumer<OrderPlacedConsumer>();
                    x.AddEntityFrameworkOutbox<AppDb>(o =>
                    {
                        o.UsePostgres();
                        if (!settings.Tuned) return;
                        o.DuplicateDetectionWindow = TunedDuplicateWindow;
                        o.IsolationLevel = System.Data.IsolationLevel.ReadCommitted;
                        // The cleanup deletes one such group per delay, so with the defaults rows can come faster than they leave.
                        o.QueryDelay = TimeSpan.FromSeconds(1);
                        o.QueryMessageLimit = 5000;
                    });
                }
            }, (context, cfg) => cfg.ReceiveEndpoint(Queue, endpoint =>
            {
                if (settings.QuorumNodes > 0) endpoint.SetQuorumQueue(settings.QuorumNodes);
                endpoint.UseFilter(new TimesFilter(context.GetRequiredService<ConsumerTimes>()));
                // An application's setting and not the outbox's, so every arm has it: a restart of the database ends in the
                // error queue without it (docs/guide.md, "A database restart on a MassTransit endpoint").
                endpoint.UseMessageRetry(DatabaseOutage);
                if (settings.System == "native") endpoint.UseEntityFrameworkOutbox<AppDb>(context);
                endpoint.ConfigureConsumer<OrderPlacedConsumer>(context);
            }));
        }

        private static void DatabaseOutage(IRetryConfigurator retry)
        {
            retry.Interval(30, TimeSpan.FromSeconds(2));
            retry.Handle<Exception>(ArmHost.IsDatabaseOutage);
        }

        // ------------------------------------------------------------------ what is really active

        /// <summary>Read from the built container, not from the settings, so a setting that did not arrive shows.</summary>
        public static Dictionary<string, object?> Active(IServiceProvider sp, RoleSettings settings)
        {
            var active = ArmHost.Active(sp, settings, ("MassTransit", typeof(IBus)));
            if (settings.System == "native")
            {
                var delivery = sp.GetRequiredService<IOptions<OutboxDeliveryServiceOptions>>().Value;
                active["delivery"] = new { delivery.QueryDelay, delivery.QueryMessageLimit, delivery.QueryTimeout, delivery.MessageDeliveryLimit, delivery.MessageDeliveryTimeout };
            }
            if (settings is { Role: "consumer", System: "native" })
            {
                var inbox = sp.GetRequiredService<IOptions<InboxCleanupServiceOptions<AppDb>>>().Value;
                active["duplicatesRememberedSeconds"] = inbox.DuplicateDetectionWindow.TotalSeconds;
                active["inboxCleanup"] = new { inbox.QueryDelay, inbox.QueryMessageLimit };
            }
            LibrarySide.AddActive(active, sp, settings);
            return active;
        }
    }

    /// <summary>The handler of both consumers, unchanged between them. It saves; the inbox around it owns the transaction.</summary>
    public sealed class OrderPlacedConsumer(AppDb db) : IConsumer<OrderPlaced>
    {
        public async Task Consume(ConsumeContext<OrderPlaced> context)
        {
            var handled = Stopwatch.GetTimestamp();
            db.Effects.Add(new Effect
            {
                OrderId = context.Message.OrderId, MessageId = $"{context.MessageId}", Fingerprint = context.Message.Fingerprint(),
                Headers = EventHeaders.Text(context.Headers.Get<string>(EventHeaders.Tenant), context.Headers.Get<long>(EventHeaders.Attempt)),
                Persistent = context.ReceiveContext.TryGetPayload<RabbitMqBasicConsumeContext>(out var rabbit) && rabbit.Properties.DeliveryMode == DeliveryModes.Persistent,
                Handled = handled
            });
            await db.SaveChangesAsync(context.CancellationToken);
        }
    }

    /// <summary>Around everything else on the endpoint, so the time it takes is after the inbox committed.</summary>
    internal sealed class TimesFilter(ConsumerTimes times) : IFilter<ConsumeContext>
    {
        public async Task Send(ConsumeContext context, IPipe<ConsumeContext> next)
        {
            await next.Send(context);
            times.Add($"{context.MessageId}");
        }

        public void Probe(ProbeContext context) => context.CreateScope("times");
    }
}
