using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;
using Princz.Outbox;
using Princz.Outbox.Persistence.EFCore;
using Princz.Outbox.Persistence.Npgsql;
using Princz.Outbox.Transport.RabbitMq;

namespace Outbox.FrameworkComparison;

/// <summary>This library's producer, dispatcher and retention, with the same settings against every framework. What differs is
/// how the event is stored and sent, so that an unchanged consumer of the framework reads it.</summary>
public static class LibrarySide
{
    public const int TypeId = 7001, ConsumerId = 7001;

    public static void AddProducer(IServiceCollection services, RoleSettings settings, NpgsqlDataSource notifySource, IOutboxSerializer serializer,
        Action<IServiceCollection, RabbitMqOutboxPublisherOptions> wire)
    {
        services.AddDbContext<AppDb>((sp, o) => o.UseNpgsql(settings.Database).UseOutbox(sp));
        AddSerializer(services, serializer);
        services.AddOutboxWriter(o => o.AddType<OrderPlaced>(TypeId));
        if (settings.DispatchInProducer) AddDispatcher(services, settings, notifySource, serializer, wire);
        else services.AddOutboxListenNotify(notifySource); // the producer's half: one NOTIFY after each commit
    }

    private static void AddSerializer(IServiceCollection services, IOutboxSerializer serializer) =>
        services.AddOutboxSerializers(new SystemTextJsonOutboxSerializer(new(System.Text.Json.JsonSerializerDefaults.Web)), s => s.For<OrderPlaced>(serializer));

    public static void AddDispatcher(IServiceCollection services, RoleSettings settings, NpgsqlDataSource listenSource, IOutboxSerializer serializer,
        Action<IServiceCollection, RabbitMqOutboxPublisherOptions> wire)
    {
        MessageTypeHelper.Add(TypeId, typeof(OrderPlaced));
        if (settings.Role == "dispatcher") AddSerializer(services, serializer); // else the producer's part did
        var publisher = new RabbitMqOutboxPublisherOptions();
        wire(services, publisher);
        services.AddRabbitMqOutboxPublisher((_, ct) => ArmHost.ConnectAsync(settings, ct), o =>
        {
            o.WireFormats = publisher.WireFormats;
            o.Exchange = publisher.Exchange;
            o.RoutingKey = publisher.RoutingKey;
        });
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

    /// <summary>The cleanup of the inbox in a consumer. It starts no dispatcher.</summary>
    public static void AddInboxRetention(IServiceCollection services, RoleSettings settings)
    {
        services.AddDbContextFactory<OutboxDbContext>(o => o.UseNpgsql(settings.Database));
        services.AddOutboxServices<OutboxDbContext>();
        services.Configure<OutboxOptions>(o => o.CleanupInterval = TimeSpan.FromSeconds(settings.CleanupIntervalSeconds));
        services.AddOutboxCleanupService();
    }

    public static void AddActive(Dictionary<string, object?> active, IServiceProvider sp, RoleSettings settings)
    {
        if (settings.System != "library" || settings is { Role: "producer", DispatchInProducer: false }) return;
        var o = sp.GetRequiredService<IOptions<OutboxOptions>>().Value;
        active["outboxOptions"] = o;
        if (settings.Role == "consumer") active["duplicatesRememberedSeconds"] = o.InboxRetentionDuration.TotalSeconds;
        else
        {
            active["publishedRowsKeptSeconds"] = settings.DeleteAtOnce ? 0 : o.ProcessedRetentionDuration.TotalSeconds;
            active["completion"] = (sp.GetRequiredService<IOutboxStore>() as NpgsqlOutboxStore)?.Completion.ToString();
        }
    }
}

/// <summary>One business transaction with its event, for every framework that adds the event before the save.</summary>
public static class EventWriter
{
    public delegate Task Publish(IServiceProvider scope, OrderPlaced message, Dictionary<string, object> headers);

    /// <param name="native">Adds the event to the framework's own outbox.</param>
    /// <param name="direct">Publishes without an outbox: the direct arm, and the planted event of a rolled back transaction.</param>
    /// <param name="afterCommit">What the framework's outbox still needs after the commit.</param>
    /// <param name="options">For this library: what goes beside the message.</param>
    public static ProducerLoop.WriteAsync Create(IServiceProvider root, RoleSettings settings, Publish native, Publish direct,
        Func<IServiceProvider, Task>? afterCommit = null, Func<Dictionary<string, object>, OutboxPublishOptions>? options = null) =>
        async (message, headers, rollback, committed) =>
        {
            var planted = Planted(settings, message);
            await using var scope = root.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDb>();
            db.Orders.Add(OrderOf(message));
            if (planted != "loss") await AddEventAsync();
            if (planted == "duplicate") await AddEventAsync();
            if (rollback || planted == "rolled-back")
            {
                await using var transaction = await db.Database.BeginTransactionAsync();
                await db.SaveChangesAsync(); // the order and the event are in the tables now
                await transaction.RollbackAsync();
                if (planted != "") await direct(scope.ServiceProvider, message, headers);
                return;
            }
            await db.SaveChangesAsync();
            committed();
            if (settings.System == "direct") await direct(scope.ServiceProvider, message, headers);
            else if (settings.System == "native" && afterCommit is not null) await afterCommit(scope.ServiceProvider);

            Task AddEventAsync()
            {
                if (settings.System == "native") return native(scope.ServiceProvider, message, headers);
                if (settings.System == "library")
                    scope.ServiceProvider.GetRequiredService<IOutbox>().For(db).Stage(message, options: options?.Invoke(headers) ?? new() { Headers = headers });
                return Task.CompletedTask;
            }
        };

    public static string Planted(RoleSettings settings, OrderPlaced message) => message.Sequence == settings.FirstSequence + 3 ? settings.Plant : "";
    public static Order OrderOf(OrderPlaced message) => new() { Id = message.OrderId, Sequence = message.Sequence, Amount = message.Amount };
}
