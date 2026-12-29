using System.Collections.Concurrent;
using System.Text;
using MassTransit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Princz.Outbox.Persistence.EFCore;
using Princz.Outbox.Persistence.Npgsql;
using Princz.Outbox.Test.ExampleServices.FirstMicroservice.Entities;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using Princz.Outbox.Transport.MassTransit;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

public sealed record ConversationStarted(Guid CorrelationId, string Name);
public sealed record ConversationReply(Guid EventId, string Name);

/// <summary>
/// What a message published while a MassTransit consumer handles another one takes over, on each inbox class and both layouts.
/// Beside each stands a plain consumer that publishes the same message with MassTransit: the row must hold what the native
/// message carries.
/// </summary>
public sealed class InboxConversationTests(RabbitMqPublisherFixture broker, LayoutDatabases databases)
    : IClassFixture<RabbitMqPublisherFixture>, IClassFixture<LayoutDatabases>
{
    public enum Inbox { Filter, Consumer, Batch }

    private static readonly SystemTextJsonOutboxSerializer Serializer = SystemTextJsonOutboxSerializer.CreateMassTransit();

    static InboxConversationTests() => MessageTypeHelper.Add(9972, typeof(ConversationReply));

    private sealed class Seen
    {
        public readonly TaskCompletionSource<Guid> Row = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource<ConsumeContext<ConversationReply>> Native = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public IOutbox Outbox = null!;

        public async Task PublishAsync(FirstMicroserviceDbContext db, string name, CancellationToken ct)
        {
            var id = Outbox.For(db).Stage(new ConversationReply(Reply, name));
            await db.SaveChangesAsync(ct);
            Row.TrySetResult(id);
        }
    }

    private static readonly Guid Reply = Guid.Parse("aaaaaaaa-0000-4000-8000-00000000000a");

    private sealed class FilteredConsumer(FirstMicroserviceDbContext db, Seen seen) : IConsumer<ConversationStarted>
    {
        public Task Consume(ConsumeContext<ConversationStarted> context) => seen.PublishAsync(db, context.Message.Name, context.CancellationToken);
    }

    private sealed class OwnConsumer(IInboxRepository repository, ILogger<InboxConsumer<ConversationStarted>> logger, Seen seen)
        : InboxConsumer<ConversationStarted>(repository, logger)
    {
        protected override Task ConsumeMessage(ConversationStarted message, IInboxProcessingSession session, CancellationToken ct) =>
            seen.PublishAsync(session.GetDbContext<FirstMicroserviceDbContext>(), message.Name, ct);
    }

    private sealed class BatchConsumer(IInboxRepository repository, Seen seen) : InboxBatchConsumer<ConversationStarted>(repository)
    {
        protected override Task ConsumeMessages(IReadOnlyList<ConversationStarted> messages, IInboxBatchProcessingSession session, CancellationToken ct) =>
            seen.PublishAsync(session.GetDbContext<FirstMicroserviceDbContext>(), messages[0].Name, ct);
    }

    private sealed class NativeConsumer : IConsumer<ConversationStarted>
    {
        public Task Consume(ConsumeContext<ConversationStarted> context) => context.Publish(new ConversationReply(Reply, context.Message.Name));
    }

    private sealed class NativeBatchConsumer : IConsumer<Batch<ConversationStarted>>
    {
        public Task Consume(ConsumeContext<Batch<ConversationStarted>> context) => context.Publish(new ConversationReply(Reply, context.Message[0].Message.Name));
    }

    private sealed class ReplyConsumer(Seen seen) : IConsumer<ConversationReply>
    {
        public Task Consume(ConsumeContext<ConversationReply> context)
        {
            seen.Native.TrySetResult(context);
            return Task.CompletedTask;
        }
    }

    public static TheoryData<OutboxStorageLayout, Inbox, string> Cases
    {
        get
        {
            var data = new TheoryData<OutboxStorageLayout, Inbox, string>();
            foreach (var layout in new[] { OutboxStorageLayout.SingleTable, OutboxStorageLayout.Split })
            foreach (var inbox in Enum.GetValues<Inbox>())
            foreach (var serializer in new[] { "stj", "newtonsoft", "raw" })
                data.Add(layout, inbox, serializer);
            return data;
        }
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task AMessagePublishedByAConsumer_ContinuesTheConversation_AsMassTransitDoes(OutboxStorageLayout layout, Inbox inbox, string serializer)
    {
        var seen = new Seen { Outbox = new OutboxService(new NpgsqlOutboxWriter(Serializer, TimeProvider.System, null, layout)) };
        var factory = databases.Factory(layout);
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(seen);
        services.AddScoped(_ => factory.CreateDbContext(o => o.AddInterceptors(new OutboxSaveChangesInterceptor(Serializer, TimeProvider.System))));
        services.AddScoped<OutboxDbContext>(sp => sp.GetRequiredService<FirstMicroserviceDbContext>());
        services.AddInboxServices();
        services.AddMassTransit(cfg =>
        {
            void Batched<T>() where T : class, IConsumer => cfg.AddConsumer<T>(c => c.Options<BatchOptions>(o => o.SetMessageLimit(1).SetTimeLimit(TimeSpan.FromMilliseconds(50))))
                .Endpoint(e => e.Name = $"{typeof(T).Name}-{suffix}");
            switch (inbox)
            {
                case Inbox.Filter:
                    cfg.AddConsumer<FilteredConsumer>((context, c) => c.Message<ConversationStarted>(m =>
                        m.UseFilter(new InboxFilter<ConversationStarted>(context, 77)))).Endpoint(e => e.Name = "filter-" + suffix);
                    break;
                case Inbox.Consumer: cfg.AddConsumer<OwnConsumer>().Endpoint(e => e.Name = "consumer-" + suffix); break;
                default: Batched<BatchConsumer>(); break;
            }
            if (inbox == Inbox.Batch) Batched<NativeBatchConsumer>();
            else cfg.AddConsumer<NativeConsumer>().Endpoint(e => e.Name = "native-" + suffix);
            cfg.AddConsumer<ReplyConsumer>().Endpoint(e => e.Name = "reply-" + suffix);
            cfg.UsingRabbitMq((context, b) =>
            {
                b.Host(new Uri(broker.ConnectionString));
                if (serializer == "newtonsoft") b.UseNewtonsoftJsonSerializer();
                if (serializer == "raw") b.UseRawJsonSerializer();
                b.ConfigureEndpoints(context);
            });
        });
        await using var provider = services.BuildServiceProvider(validateScopes: true);
        var bus = provider.GetRequiredService<IBusControl>();
        await bus.StartAsync(new CancellationTokenSource(TimeSpan.FromSeconds(60)).Token);
        try
        {
            var conversation = Guid.NewGuid();
            var correlation = Guid.NewGuid();
            await bus.Publish(new ConversationStarted(correlation, suffix), context =>
            {
                context.ConversationId = conversation;
                context.Headers.Set("tenant", "north \u0151");
                context.Headers.Set("attempt", 3L);
                context.Headers.Set("ratio", 1.5);
                context.Headers.Set("flag", true);
                context.Headers.Set("MT-Outbox-Seq", 5L);
                context.Headers.Set("RabbitMQ-RoutingKey", "old");
            });

            var id = await seen.Row.Task.WaitAsync(TimeSpan.FromSeconds(60));
            var native = await seen.Native.Task.WaitAsync(TimeSpan.FromSeconds(60));
            await using var scope = provider.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<FirstMicroserviceDbContext>();
            OutboxMessageEntity? row = null;
            for (var i = 0; row is null && i < 500; i++)
            {
                row = await db.OutboxMessages.AsNoTracking().SingleOrDefaultAsync(m => m.Id == id);
                if (row is null) await Task.Delay(20);
            }

            Assert.Equal(OutboxMetadataState.Readable, OutboxMetadata.ReadAll(Encoding.UTF8.GetBytes(row!.Metadata!), out var metadata));
            var (conversationId, initiatorId) = (metadata.ConversationId, metadata.InitiatorId);
            var headers = OutboxMetadata.ReadHeaders(metadata.Headers).ToDictionary(h => h.Key, h => h.Value);
            Assert.Equal((conversation, correlation, Reply), (conversationId, initiatorId, row.CorrelationId));
            Assert.Equal((native.ConversationId, native.InitiatorId, native.CorrelationId), (conversationId, initiatorId, row.CorrelationId));
            Assert.Equal("north \u0151", headers["tenant"]);
            Assert.DoesNotContain(headers.Keys, name => name.StartsWith("MT-", StringComparison.OrdinalIgnoreCase) || name.StartsWith("RabbitMQ-", StringComparison.OrdinalIgnoreCase));
            Assert.Equal(["attempt", "flag", "ratio", "tenant"], headers.Keys.Order(StringComparer.Ordinal));
            if (serializer != "raw") Assert.Equal((3L, 1.5), (headers["attempt"], headers["ratio"]));
            Assert.Equal("True", headers["flag"].ToString());
        }
        finally { await bus.StopAsync(new CancellationTokenSource(TimeSpan.FromSeconds(20)).Token); }
    }
}
