using System.Diagnostics;
using System.Text.Json;
using MassTransit;
using MassTransit.Configuration;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Outbox.FrameworkComparison;
using Princz.Outbox;
using Princz.Outbox.Persistence.EFCore;
using Princz.Outbox.Persistence.Npgsql;
using Princz.Outbox.Transport.MassTransit;
using Princz.Outbox.Transport.RabbitMq;
using RabbitMQ.Client;

// One role of one arm: Outbox.FrameworkComparison.MassTransit <settings.json>. ../framework_comparison.py starts it.
var settings = RoleSettings.Load(args[0]);
await using var notifySource = NpgsqlDataSource.Create(settings.Database);
var builder = Host.CreateApplicationBuilder();
builder.Logging.ClearProviders();
builder.Logging.AddSimpleConsole(o => { o.SingleLine = true; o.TimestampFormat = "HH:mm:ss.fff "; o.UseUtcTimestamp = true; });
builder.Logging.SetMinimumLevel(LogLevel.Warning);
builder.Services.Configure<Microsoft.Extensions.Logging.Console.ConsoleLoggerOptions>(o => o.LogToStandardErrorThreshold = LogLevel.Trace);
var services = builder.Services;
var times = new ConsumerTimes();
services.AddSingleton(times);

switch (settings.Role)
{
    case "schema":
        await using (var db = new SchemaDb(new DbContextOptionsBuilder<SchemaDb>().UseNpgsql(settings.Database).Options)) await db.CreateAsync();
        return;
    case "exchange":
        // The event's exchange without a queue behind it, for the test of a message without a route.
        await using (var connection = await Arm.ConnectAsync(settings, CancellationToken.None))
            await RabbitMqMassTransitTopology.DeclareAsync(connection, [typeof(OrderPlaced)]);
        return;
    case "producer": Arm.AddProducer(services, settings, notifySource); break;
    case "dispatcher" when settings.System == "native": Arm.AddNativeBus(services, settings, dispatch: true); break;
    case "dispatcher": Arm.AddLibraryDispatcher(services, settings, notifySource); break;
    case "consumer": Arm.AddConsumer(services, settings); break;
    default: throw new ArgumentException($"Unknown role {settings.Role}.");
}

using var host = builder.Build();
await host.StartAsync();
var lifetime = host.Services.GetRequiredService<IHostApplicationLifetime>();
await RoleProcess.ReadyAsync(settings, Arm.Active(host.Services, settings));
if (settings.Role == "producer")
    await new ProducerLoop(settings, Arm.Writer(host.Services, settings)).RunAsync(lifetime.ApplicationStopping);
await host.WaitForShutdownAsync();
if (settings.Role == "consumer") times.Write(settings.OutputFile);

namespace Outbox.FrameworkComparison
{
    internal static class Arm
    {
        private const int TypeId = 7001, LibraryConsumerId = 7001;
        private const string Queue = "order-placed";

        // The tuned native arm. A dispatcher in a process of its own learns of a commit only by its poll, so the poll is short.
        private static readonly TimeSpan TunedDispatchPoll = TimeSpan.FromMilliseconds(25);
        // The time for which this library's default remembers duplicates (OutboxOptions.InboxRetentionDuration).
        private static readonly TimeSpan TunedDuplicateWindow = TimeSpan.FromDays(32);

        public static Task<IConnection> ConnectAsync(RoleSettings settings, CancellationToken ct) => new ConnectionFactory
        {
            HostName = settings.BrokerHost, Port = settings.BrokerPort, VirtualHost = settings.VirtualHost,
            UserName = settings.BrokerUser, Password = settings.BrokerPassword,
            RequestedHeartbeat = TimeSpan.FromSeconds(10) // docs/guide.md, "Direct RabbitMQ publishing"
        }.CreateConnectionAsync(ct);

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
                    services.AddDbContext<AppDb>((sp, o) => o.UseNpgsql(settings.Database).UseOutbox(sp));
                    AddLibrarySerializer(services);
                    services.AddOutboxWriter(o => o.AddType<OrderPlaced>(TypeId));
                    if (settings.DispatchInProducer) AddLibraryDispatcher(services, settings, notifySource);
                    else services.AddOutboxListenNotify(notifySource); // the producer's half: one NOTIFY after each commit
                    break;
            }
        }

        public static ProducerLoop.WriteAsync Writer(IServiceProvider root, RoleSettings settings) =>
            async (message, headers, rollback, committed) =>
            {
                var planted = settings.Plant != "" && message.Sequence == settings.FirstSequence + 3 ? settings.Plant : "";
                await using var scope = root.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<AppDb>();
                db.Orders.Add(new Order { Id = message.OrderId, Sequence = message.Sequence, Amount = message.Amount });
                if (planted != "loss") await AddEventAsync();
                if (planted == "duplicate") await AddEventAsync();
                if (rollback || planted == "rolled-back")
                {
                    await using var transaction = await db.Database.BeginTransactionAsync();
                    await db.SaveChangesAsync(); // the order and the event are in the tables now
                    await transaction.RollbackAsync();
                    if (planted != "") await PublishAsync(scope.ServiceProvider.GetRequiredService<IBus>());
                    return;
                }
                await db.SaveChangesAsync();
                committed();
                if (settings.System == "direct") await PublishAsync(scope.ServiceProvider.GetRequiredService<IBus>());

                Task PublishAsync(IPublishEndpoint endpoint) => endpoint.Publish(message, context =>
                {
                    // Without it, the default, RabbitMQ confirms and drops an event that no queue takes. The outbox stores it with
                    // the message; set on the dispatcher's bus it does not reach the broker.
                    if (settings.Tuned) context.Mandatory = true;
                    foreach (var (name, value) in headers) context.Headers.Set(name, value);
                });

                async Task AddEventAsync()
                {
                    if (settings.System == "native") await PublishAsync(scope.ServiceProvider.GetRequiredService<IPublishEndpoint>());
                    else if (settings.System == "library")
                        scope.ServiceProvider.GetRequiredService<IOutbox>().For(db).Stage(message, options: new() { Headers = headers });
                }
            };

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
        private static void AddLibrarySerializer(IServiceCollection services) =>
            services.AddOutboxSerializers(new SystemTextJsonOutboxSerializer(new JsonSerializerOptions(JsonSerializerDefaults.Web)),
                s => s.For<OrderPlaced>(SystemTextJsonOutboxSerializer.CreateMassTransit()));

        public static void AddLibraryDispatcher(IServiceCollection services, RoleSettings settings, NpgsqlDataSource listenSource)
        {
            MessageTypeHelper.Add(TypeId, typeof(OrderPlaced));
            var formats = new OutboxWireFormats().MassTransit<OrderPlaced>(m => m.Publish().NativeContent(
                new Uri($"rabbitmq://{settings.BrokerHost}:{settings.BrokerPort}/{settings.VirtualHost}"), "orders"));
            if (settings.Role == "dispatcher") AddLibrarySerializer(services); // else the producer's part did
            services.AddOutboxWireFormats(formats);
            services.AddRabbitMqOutboxPublisher((_, ct) => ConnectAsync(settings, ct), o => o.WireFormats = formats);
            services.AddDbContextFactory<OutboxDbContext>(o => o.UseNpgsql(settings.Database));
            services.AddOutboxServices<OutboxDbContext>();
            if (settings.DeleteAtOnce) services.AddOutboxCompletion(OutboxCompletion.DeleteMessage);
            services.AddOutboxListenNotify(listenSource);
            services.Configure<OutboxOptions>(o =>
            {
                // Everything else is the default. These two are what samples/Orders.Worker sets for a load.
                o.BatchPublish = settings.Tuned;
                o.ClaimWithSave = settings.Tuned;
                o.CleanupInterval = TimeSpan.FromSeconds(settings.CleanupIntervalSeconds);
            });
            services.AddOutboxProcessorBackgroundService();
            services.AddOutboxCleanupService();
        }

        // ------------------------------------------------------------------ consumer

        public static void AddConsumer(IServiceCollection services, RoleSettings settings)
        {
            services.AddDbContext<AppDb>(o => o.UseNpgsql(settings.Database));
            if (settings.System == "library")
            {
                services.AddInboxServicesOnSharedContext<AppDb>();
                services.AddDbContextFactory<OutboxDbContext>(o => o.UseNpgsql(settings.Database));
                services.AddOutboxServices<OutboxDbContext>(); // for the retention only: this host starts no dispatcher
                services.Configure<OutboxOptions>(o => o.CleanupInterval = TimeSpan.FromSeconds(settings.CleanupIntervalSeconds));
                services.AddOutboxCleanupService();
            }

            AddBus(services, settings, x =>
            {
                if (settings.System == "library")
                    x.AddConsumer<OrderPlacedConsumer>((context, c) =>
                        c.Message<OrderPlaced>(m => m.UseFilter(new InboxFilter<OrderPlaced>(context, LibraryConsumerId))));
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
            retry.Handle<Exception>(Matches);

            static bool Matches(Exception? error) =>
                error is NpgsqlException { InnerException: System.Net.Sockets.SocketException or IOException }
                    or PostgresException { SqlState: "57P01" or "57P02" or "57P03" }
                || error?.InnerException is { } inner && Matches(inner);
        }

        // ------------------------------------------------------------------ what is really active

        /// <summary>Read from the built container, not from the settings, so a setting that did not arrive shows.</summary>
        public static Dictionary<string, object?> Active(IServiceProvider sp, RoleSettings settings)
        {
            var active = new Dictionary<string, object?>
            {
                ["role"] = settings.Role, ["system"] = settings.System, ["tuned"] = settings.Tuned,
                ["versions"] = new Dictionary<string, string?>
                {
                    ["MassTransit"] = Version(typeof(IBus)), ["Princz.Outbox"] = Version(typeof(OutboxOptions)),
                    ["Npgsql"] = Version(typeof(NpgsqlConnection)), ["RabbitMQ.Client"] = Version(typeof(IConnection)),
                    ["Microsoft.EntityFrameworkCore"] = Version(typeof(DbContext)), [".NET"] = Environment.Version.ToString()
                },
                ["hostedServices"] = sp.GetServices<IHostedService>().Select(s => s.GetType().Name).ToArray()
            };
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
            if (settings.System == "library" && settings.Role != "producer" || settings is { System: "library", DispatchInProducer: true })
            {
                var o = sp.GetRequiredService<IOptions<OutboxOptions>>().Value;
                active["outboxOptions"] = o;
                if (settings.Role == "consumer") active["duplicatesRememberedSeconds"] = o.InboxRetentionDuration.TotalSeconds;
                else
                {
                    active["publishedRowsKeptSeconds"] = settings.DeleteAtOnce ? 0 : o.ProcessedRetentionDuration.TotalSeconds;
                    active["completion"] = (sp.GetRequiredService<IOutboxStore>() as NpgsqlOutboxStore)?.Completion.ToString();
                }
            }
            return active;

            static string? Version(Type type) => type.Assembly.GetName().Version?.ToString();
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
                OrderId = context.Message.OrderId, MessageId = context.MessageId ?? Guid.Empty, Fingerprint = context.Message.Fingerprint(),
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
            times.Add(context.MessageId ?? Guid.Empty);
        }

        public void Probe(ProbeContext context) => context.CreateScope("times");
    }
}
