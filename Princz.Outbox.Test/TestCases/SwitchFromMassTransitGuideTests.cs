using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.RegularExpressions;
using MassTransit;
using MassTransit.EntityFrameworkCoreIntegration;
using MassTransit.JobService;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Princz.Outbox.Persistence.EFCore;
using Princz.Outbox.Persistence.Npgsql;
using Princz.Outbox.Test.SwitchContracts;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using Princz.Outbox.Transport.MassTransit;
using Princz.Outbox.Transport.RabbitMq;
using RabbitMQ.Client;
using Xunit;
using Xunit.Abstractions;
using Order = Princz.Outbox.Test.TestCases.PublishingGuideSampleTests.Order;

namespace Princz.Outbox.Test.SwitchContracts
{
    /// <summary>An ordinary message: both inboxes take the message id of the envelope.</summary>
    public sealed record OrderPlaced(Guid OrderId, decimal Total);

    /// <summary>A message with an id in its body, which this library's inbox takes. MassTransit takes the one of the envelope.</summary>
    public sealed record OrderPaid(Guid OrderId) : IOutboxEvent
    {
        public Guid OutboxMessageId { get; init; } = OutboxMessageIds.New();
    }

    /// <summary>What the consumer answers.</summary>
    public sealed record OrderShipped(Guid OrderId);
}

namespace Princz.Outbox.Test.TestCases
{
    /// <summary>
    /// docs/switch-from-masstransit.md on a real PostgreSQL and RabbitMQ, with MassTransit's own Entity Framework outbox and
    /// inbox on the other side. The SQL is read from the guide and run as psql runs it; the C# samples are copied here word for
    /// word (<see cref="EverySampleOfTheGuide_IsInTheTests"/> compares them).
    /// </summary>
    public sealed partial class SwitchFromMassTransitGuideTests(SwitchFromMassTransitGuideTests.OrderDatabases databases,
        RabbitMqPublisherFixture broker, ITestOutputHelper output)
        : IClassFixture<SwitchFromMassTransitGuideTests.OrderDatabases>, IClassFixture<RabbitMqPublisherFixture>
    {
        // One number for each consumer class, message type and queue. Never change a number, and never use one twice.
        public const int ShipOnPlaced = 101;
        public const int ShipOnPaid = 102;
        private static readonly TimeSpan Patience = TimeSpan.FromSeconds(60);

        static SwitchFromMassTransitGuideTests()
        {
            MessageTypeHelper.Add(9985, typeof(OrderPlaced));
            MessageTypeHelper.Add(9986, typeof(OrderPaid));
            MessageTypeHelper.Add(9987, typeof(OrderShipped));
        }

        public static TheoryData<OutboxStorageLayout> Layouts() => [OutboxStorageLayout.SingleTable, OutboxStorageLayout.Split];

        // -------------------------------------------------------------- the application of the samples

        /// <summary>The tables of both sides beside the business tables, as during a switch. An invoice is the effect of a consumer.</summary>
        public sealed class ShopDbContext(DbContextOptions<ShopDbContext> options) : PublishingGuideSampleTests.SampleDbContext(options)
        {
            protected override void OnModelCreating(ModelBuilder modelBuilder)
            {
                base.OnModelCreating(modelBuilder);
                modelBuilder.AddTransactionalOutboxEntities();
            }
        }

        public sealed class OrderDatabases : PublishingGuideSampleTests.ShopDatabases
        {
            protected override PublishingGuideSampleTests.SampleDbContext Context(string connectionString) =>
                new ShopDbContext(new DbContextOptionsBuilder<ShopDbContext>().UseNpgsql(connectionString).Options);
        }

        /// <summary>What a consumer should do beside its work: fail on the first delivery of an order, and what it noticed.</summary>
        public sealed class Script
        {
            public ConcurrentDictionary<Guid, byte> FailOnce { get; } = new();
            public ConcurrentQueue<Guid> DifferentIds { get; } = new();
            /// <summary>An order whose answer MassTransit cannot send: consumed, but not delivered.</summary>
            public Guid AnswerFails;
            public int Finished;
            public int Failed;

            public void Run(Guid orderId)
            {
                if (FailOnce.TryRemove(orderId, out _)) throw new InvalidOperationException("The first delivery fails.");
            }
        }

        // -------------------------------------------------------------- the samples

        // The message types that this library sends, by full class name. All others go through MassTransit.
        public sealed class SwitchedTypes(IEnumerable<string> names)
        {
            private readonly HashSet<string> _names = new(names, StringComparer.Ordinal);

            public bool Contains<T>() => _names.Contains(typeof(T).FullName!);
        }

        public sealed class PlaceOrder(ShopDbContext db, SwitchedTypes switched, IOutbox outbox, IPublishEndpoint masstransit)
        {
            public async Task HandleAsync(Order order, CancellationToken ct)
            {
                var message = new OrderPlaced(order.Id, order.Total);
                db.Orders.Add(order);
                if (switched.Contains<OrderPlaced>())
                    outbox.For(db).Stage(message);            // this library's outbox
                else
                    await masstransit.Publish(message, ct);   // MassTransit's bus outbox
                await db.SaveChangesAsync(ct);                // the order and the event, or neither
            }
        }

        private static void AddSwitch(IServiceCollection services, IConfiguration configuration)
        {
            services.AddSingleton(new SwitchedTypes(configuration.GetSection("SwitchedTypes").Get<string[]>() ?? []));
        }

        private static void AddDispatch(IServiceCollection services, string connectionString, Uri broker, Uri hostAddress)
        {
            var formats = new OutboxWireFormats()
                .MassTransit<OrderPlaced>(m => m.Publish().NativeContent(hostAddress, "order-service"))
                .MassTransit<OrderShipped>(m => m.Publish().NativeContent(hostAddress, "order-service"));

            services.AddOutboxWriter(o => o.Serializer = SystemTextJsonOutboxSerializer.CreateMassTransit());
            services.AddDbContextFactory<ShopDbContext>((sp, o) => o.UseNpgsql(connectionString).UseOutbox(sp));
            services.AddOutboxServices<ShopDbContext>();
            services.AddOutboxWireFormats(formats);
            services.AddRabbitMqOutboxPublisher(
                async (_, ct) => await new ConnectionFactory { Uri = broker }.CreateConnectionAsync(ct),
                o => o.WireFormats = formats);
            services.AddOutboxProcessorBackgroundService();
            services.AddOutboxCleanupService();
        }

        private static async Task PayAsync(ShopDbContext db, IPublishEndpoint masstransit, Guid orderId, CancellationToken ct)
        {
            var paid = new OrderPaid(orderId);
            await masstransit.Publish(paid, c => c.MessageId = paid.OutboxMessageId, ct);
            await db.SaveChangesAsync(ct);
        }

        private static void SetRetention(IServiceCollection services)
        {
            services.Configure<OutboxOptions>(o =>
            {
                o.ProcessedRetentionDuration = TimeSpan.FromDays(1);
                o.FailedRetentionDuration = TimeSpan.FromDays(14);   // ReplayWindow follows it
                o.InboxRetentionDuration = TimeSpan.FromDays(16);    // in every service that consumes
            });
        }

        /// <summary>The consumer before its switch, behind MassTransit's inbox.</summary>
        public sealed class NativeShipOrderConsumer(ShopDbContext db, Script script) : IConsumer<OrderPlaced>, IConsumer<OrderPaid>
        {
            public async Task Consume(ConsumeContext<OrderPlaced> context)
            {
                script.Run(context.Message.OrderId);
                db.Invoices.Add(new() { Number = context.Message.OrderId.ToString() });
                await context.Publish(new OrderShipped(context.Message.OrderId), c =>
                {
                    if (script.AnswerFails == context.Message.OrderId) c.Headers.Set("MT-Fail-Delivery", true);   // MassTransit's own test header
                });
            }

            public Task Consume(ConsumeContext<OrderPaid> context)
            {
                if (context.GetOriginalMessageId() != context.Message.OutboxMessageId)
                    script.DifferentIds.Enqueue(context.Message.OrderId);
                db.Invoices.Add(new() { Number = context.Message.OrderId.ToString() });
                return Task.CompletedTask;
            }
        }

        /// <summary>The same consumer after its switch, behind this library's inbox.</summary>
        public sealed class ShipOrderConsumer(ShopDbContext db, IOutbox outbox) : IConsumer<OrderPlaced>, IConsumer<OrderPaid>
        {
            public Task Consume(ConsumeContext<OrderPlaced> context)
            {
                db.Invoices.Add(new() { Number = context.Message.OrderId.ToString() });
                outbox.For(db).Stage(new OrderShipped(context.Message.OrderId));   // was: await context.Publish(...)
                return Task.CompletedTask;                                         // the inbox saves and commits
            }

            public Task Consume(ConsumeContext<OrderPaid> context)
            {
                db.Invoices.Add(new() { Number = context.Message.OrderId.ToString() });
                return Task.CompletedTask;
            }
        }

        private static void AddSwitchedConsumer(IBusRegistrationConfigurator x)
        {
            x.AddConsumer<ShipOrderConsumer>((context, c) =>
            {
                c.Message<OrderPlaced>(m => m.UseFilter(new InboxFilter<OrderPlaced>(context, ShipOnPlaced)));
                c.Message<OrderPaid>(m => m.UseFilter(new InboxFilter<OrderPaid>(context, ShipOnPaid)));
            });
        }

        // -------------------------------------------------------------- the hosts

        /// <summary>The producer and an unchanged consumer without an inbox, so that a second copy would show.</summary>
        private IHost ProducerHost(OutboxStorageLayout layout, Script script, string queue, params string[] switched)
        {
            var builder = Builder(script);
            for (var i = 0; i < switched.Length; i++) builder.Configuration[$"SwitchedTypes:{i}"] = switched[i];
            AddSwitch(builder.Services, builder.Configuration);
            builder.Services.AddScoped<PlaceOrder>();
            builder.Services.Configure<OutboxOptions>(o => o.PollInterval = o.RetryPollInterval = TimeSpan.FromMilliseconds(100));
            SetRetention(builder.Services);
            AddMassTransit(builder.Services, x => x.AddConsumer<UnchangedConsumer>().Endpoint(e => e.Name = queue), busOutbox: true);
            AddDispatch(builder.Services, layout);
            return builder.Build();
        }

        private void AddDispatch(IServiceCollection services, OutboxStorageLayout layout)
        {
            var address = new Uri(broker.ConnectionString);
            AddDispatch(services, databases[layout], address, new Uri($"rabbitmq://{address.Host}:{address.Port}/"));
        }

        private sealed class UnchangedConsumer(ShopDbContext db) : IConsumer<OrderPlaced>
        {
            public async Task Consume(ConsumeContext<OrderPlaced> context)
            {
                db.Invoices.Add(new() { Number = context.Message.OrderId.ToString() });
                await db.SaveChangesAsync();
            }
        }

        /// <summary>The service before its switch; without a <paramref name="queue"/> it only produces.</summary>
        private IHost NativeHost(OutboxStorageLayout layout, Script script, string? queue)
        {
            var builder = Builder(script);
            var connectionString = databases[layout];
            builder.Services.AddDbContext<ShopDbContext>(o => o.UseNpgsql(connectionString));
            AddMassTransit(builder.Services, x =>
            {
                if (queue is null) return;
                x.AddConsumer<NativeShipOrderConsumer>().Endpoint(e => e.Name = queue);
                x.AddConfigureEndpointsCallback((context, _, e) => e.UseEntityFrameworkOutbox<ShopDbContext>(context));
            }, busOutbox: true);
            return builder.Build();
        }

        private IHost SwitchedConsumerHost(OutboxStorageLayout layout, Script script, string queue)
        {
            var builder = Builder(script);
            AddDispatch(builder.Services, layout);
            builder.Services.AddInboxServicesOnSharedContext<ShopDbContext>();
            AddMassTransit(builder.Services, AddSwitchedConsumer, busOutbox: true, queue);
            return builder.Build();
        }

        private static HostApplicationBuilder Builder(Script script)
        {
            var builder = Host.CreateEmptyApplicationBuilder(null);
            builder.Services.AddLogging();
            builder.Services.AddSingleton(script);
            builder.Services.AddReceiveObserver(_ => new FinishedDeliveries(script));
            return builder;
        }

        private void AddMassTransit(IServiceCollection services, Action<IBusRegistrationConfigurator> consumers, bool busOutbox, string? queue = null)
        {
            services.AddMassTransit(x =>
            {
                consumers(x);
                if (busOutbox)
                {
                    x.AddEntityFrameworkOutbox<ShopDbContext>(o =>
                    {
                        o.UsePostgres();
                        o.QueryDelay = TimeSpan.FromMilliseconds(200);
                        o.UseBusOutbox();
                    });
                }
                x.UsingRabbitMq((context, bus) =>
                {
                    bus.Host(new Uri(broker.ConnectionString));
                    if (queue is null) bus.ConfigureEndpoints(context);
                    else bus.ReceiveEndpoint(queue, e => e.ConfigureConsumer<ShipOrderConsumer>(context));
                });
            });
            services.Configure<MassTransitHostOptions>(o => o.WaitUntilStarted = true);
        }

        /// <summary>Counts deliveries that left the receive pipe, and those that failed.</summary>
        private sealed class FinishedDeliveries(Script script) : IReceiveObserver
        {
            public Task PostReceive(ReceiveContext context)
            {
                Interlocked.Increment(ref script.Finished);
                return Task.CompletedTask;
            }

            public Task ConsumeFault<T>(ConsumeContext<T> context, TimeSpan duration, string consumerType, Exception exception) where T : class
            {
                Interlocked.Increment(ref script.Failed);
                return Task.CompletedTask;
            }

            public Task PreReceive(ReceiveContext context) => Task.CompletedTask;
            public Task PostConsume<T>(ConsumeContext<T> context, TimeSpan duration, string consumerType) where T : class => Task.CompletedTask;
            public Task ReceiveFault(ReceiveContext context, Exception exception) => Task.CompletedTask;
        }

        // -------------------------------------------------------------- the SQL of the guide

        /// <summary>The statement of the guide that starts with the comment <paramref name="title"/>, with the variables set as psql sets them.</summary>
        private static string Sql(string title, params (string Name, string Value)[] variables)
        {
            var directory = AppContext.BaseDirectory;
            while (!File.Exists(Path.Combine(directory, "docs", "switch-from-masstransit.md")))
                directory = Path.GetDirectoryName(directory) ?? throw new FileNotFoundException("docs/switch-from-masstransit.md was not found above the test output.");
            var guide = File.ReadAllText(Path.Combine(directory, "docs", "switch-from-masstransit.md")).Replace("\r\n", "\n", StringComparison.Ordinal);
            var blocks = SqlBlock().Matches(guide).Select(m => m.Groups[1].Value).ToArray();
            var statement = Assert.Single(blocks.SelectMany(b => b.Split("\n\n")), s => s.StartsWith("-- " + title + "\n", StringComparison.Ordinal));
            var defined = blocks.SelectMany(b => SetVariable().Matches(b)).Select(m => m.Groups[1].Value).ToHashSet();
            return Variable().Replace(statement, m =>
            {
                Assert.Contains(m.Groups[1].Value, defined);   // the guide sets it
                return "'" + variables.Single(v => v.Name == m.Groups[1].Value).Value + "'";
            });
        }

        [GeneratedRegex(@"```sql\n(.*?)```", RegexOptions.Singleline)]
        private static partial Regex SqlBlock();

        [GeneratedRegex(@":'(\w+)'")]
        private static partial Regex Variable();

        [GeneratedRegex(@"^\\set (\w+) ", RegexOptions.Multiline)]
        private static partial Regex SetVariable();

        private static (string, string)[] Mapping(int consumerId, Guid native) =>
            [("native", native.ToString()), ("consumer", consumerId.ToString(System.Globalization.CultureInfo.InvariantCulture)), ("window", "30 minutes")];

        private async Task<long[]> RowAsync(OutboxStorageLayout layout, string sql)
        {
            await using var source = NpgsqlDataSource.Create(databases[layout]);
            await using var command = source.CreateCommand(TestSchema.In(sql));
            await using var reader = await command.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            var row = Enumerable.Range(0, reader.FieldCount).Select(reader.GetInt64).ToArray();
            Assert.False(await reader.ReadAsync());
            return row;
        }

        private async Task AssertRowAsync(OutboxStorageLayout layout, string sql, params long[] expected) =>
            Assert.Equal(expected, await RowAsync(layout, sql));

        private async Task<int> ExecuteAsync(OutboxStorageLayout layout, string sql)
        {
            await using var source = NpgsqlDataSource.Create(databases[layout]);
            await using var command = source.CreateCommand(TestSchema.In(sql));
            return await command.ExecuteNonQueryAsync();
        }

        private static string WaitingHere(OutboxStorageLayout layout) =>
            Sql("What still waits in this library's outbox, " + (layout == OutboxStorageLayout.Split ? "Split" : "SingleTable") + ".");

        private const string WaitingNative = "What still waits in MassTransit's outbox.";
        private const string States = "The marks of this consumer, by state.";
        private const string Import = "Import the marks.";
        private const string Compare = "Compare. Both numbers must be equal.";
        private const string WriteBack = "Write the marks back.";
        private const string CompareBack = "Compare. The number must be 0.";

        // -------------------------------------------------------------- 1. the import

        [Theory]
        [MemberData(nameof(Layouts))]
        public async Task Import_OfALargeInbox_TakesEveryFinishedMarkOfTheConsumer_AndNoOther(OutboxStorageLayout layout)
        {
            // Two message types of the consumer that moves, and one consumer that stays. A mark was delivered an hour after it was consumed.
            Guid placed = Guid.NewGuid(), paid = Guid.NewGuid(), other = Guid.NewGuid(), shared = Guid.NewGuid();
            var consumerId = Random.Shared.Next(1, int.MaxValue) * -1;
            await ExecuteAsync(layout, $"""
                INSERT INTO "InboxState" ("MessageId", "ConsumerId", "LockId", "Received", "ReceiveCount", "Consumed", "Delivered")
                SELECT gen_random_uuid(), c.id, gen_random_uuid(), t.at, 1,
                    CASE WHEN c.state <> 'failed' THEN t.at - interval '1 hour' END, CASE WHEN c.state = 'done' THEN t.at END
                FROM (VALUES ('{placed}'::uuid, 'done', 80000), ('{paid}', 'done', 40000), ('{other}', 'done', 30000),
                             ('{placed}', 'owes', 300), ('{paid}', 'owes', 40), ('{placed}', 'failed', 200)) c(id, state, n),
                     generate_series(1, c.n) i, LATERAL (SELECT clock_timestamp() - i * interval '10 milliseconds' AS at) t;
                -- Two messages of different types with one id: the first was handled, the second was not.
                INSERT INTO "InboxState" ("MessageId", "ConsumerId", "LockId", "Received", "ReceiveCount", "Consumed", "Delivered")
                VALUES ('{shared}', '{placed}', gen_random_uuid(), now(), 1, now(), now()), ('{shared}', '{paid}', gen_random_uuid(), now(), 1, NULL, NULL);
                """);
            int placedNumber = consumerId, paidNumber = consumerId + 1;
            var (ofPlaced, ofPaid) = (Mapping(placedNumber, placed), Mapping(paidNumber, paid));

            await AssertRowAsync(layout, Sql(States, ofPlaced), 80_001, 300, 200);
            await AssertRowAsync(layout, Sql(States, ofPaid), 40_000, 40, 1);
            await AssertRowAsync(layout, Sql(Compare, ofPlaced), 80_001, 0);
            var watch = Stopwatch.StartNew();
            Assert.Equal(80_001, await ExecuteAsync(layout, Sql(Import, ofPlaced)));
            await AssertRowAsync(layout, Sql(Compare, ofPaid), 40_000, 0);   // one type does not count for the other
            Assert.Equal(40_000, await ExecuteAsync(layout, Sql(Import, ofPaid)));
            output.WriteLine($"{layout}: imported 120,001 marks in {watch.ElapsedMilliseconds} ms");
            await AssertRowAsync(layout, Sql(Compare, ofPlaced), 80_001, 80_001);
            await AssertRowAsync(layout, Sql(Compare, ofPaid), 40_000, 40_000);
            await AssertRowAsync(layout, $"SELECT consumer_id::bigint FROM outbox.inbox_messages WHERE message_id = '{shared}'", placedNumber);

            // The same message with the same time, and nothing of a row that is not finished or of the consumer that stays.
            await AssertRowAsync(layout, $"""
                SELECT count(*), count(s."MessageId") FROM outbox.inbox_messages i
                LEFT JOIN "InboxState" s ON s."MessageId" = i.message_id AND s."Delivered" = i.processed_on_utc
                    AND s."ConsumerId" = CASE i.consumer_id WHEN {placedNumber} THEN '{placed}'::uuid ELSE '{paid}' END
                WHERE i.consumer_id IN ({placedNumber}, {paidNumber})
                """, 120_001, 120_001);
            await AssertRowAsync(layout, $"""
                SELECT count(*) FROM outbox.inbox_messages i JOIN "InboxState" s ON s."MessageId" = i.message_id
                WHERE i.message_id <> '{shared}' AND (s."ConsumerId" = '{other}' OR s."Delivered" IS NULL)
                """, 0);
            Assert.Equal(0, await ExecuteAsync(layout, Sql(Import, ofPlaced)));   // a second run adds nothing

            // The way back keeps the two types apart too: the second message still has to run.
            await ExecuteAsync(layout, Sql(WriteBack, ofPlaced));
            await ExecuteAsync(layout, Sql(WriteBack, ofPaid));
            await AssertRowAsync(layout, Sql(CompareBack, ofPlaced), 0);
            await AssertRowAsync(layout, Sql(States, ofPaid), 40_000, 40, 1);
        }

        [Theory]
        [MemberData(nameof(Layouts))]
        public async Task SecondSwitch_KeepsTheNewestTimeOfAMark_InBothDirections(OutboxStorageLayout layout)
        {
            Guid native = Guid.NewGuid(), again = Guid.NewGuid(), newer = Guid.NewGuid(), failed = Guid.NewGuid(), owes = Guid.NewGuid();
            var consumerId = Random.Shared.Next(1, int.MaxValue) * -1;
            var mapping = Mapping(consumerId, native);
            string Here(Guid message, int minutes) => $"SELECT count(*) FROM outbox.inbox_messages WHERE message_id = '{message}' AND consumer_id = {consumerId} AND processed_on_utc = '2026-01-01Z'::timestamptz + {minutes} * interval '1 minute'";

            // Forward: both messages have a mark here from the first switch. MassTransit handled one of them again since then.
            await ExecuteAsync(layout, $"""
                INSERT INTO outbox.inbox_messages (message_id, consumer_id, processed_on_utc)
                VALUES ('{again}', {consumerId}, '2026-01-01 00:00Z'), ('{newer}', {consumerId}, '2026-01-01 00:20Z');
                INSERT INTO "InboxState" ("MessageId", "ConsumerId", "LockId", "Received", "ReceiveCount", "Consumed", "Delivered")
                SELECT id, '{native}', gen_random_uuid(), '2026-01-01 00:10Z', 1, '2026-01-01 00:10Z', '2026-01-01 00:10Z' FROM unnest(ARRAY['{again}', '{newer}']::uuid[]) id;
                """);
            await AssertRowAsync(layout, Sql(Compare, mapping), 2, 1);
            Assert.Equal(1, await ExecuteAsync(layout, Sql(Import, mapping)));
            await AssertRowAsync(layout, Sql(Compare, mapping), 2, 2);
            await AssertRowAsync(layout, Here(again, 10), 1);
            await AssertRowAsync(layout, Here(newer, 20), 1);   // never an older time

            // Back: this library handled all four a moment ago. MassTransit has two old marks, a failed row and one that owes messages.
            await ExecuteAsync(layout, $"""
                INSERT INTO "InboxState" ("MessageId", "ConsumerId", "LockId", "Received", "ReceiveCount", "Consumed", "Delivered")
                VALUES ('{failed}', '{native}', gen_random_uuid(), now(), 1, NULL, NULL), ('{owes}', '{native}', gen_random_uuid(), now(), 1, now(), NULL);
                INSERT INTO outbox.inbox_messages (message_id, consumer_id, processed_on_utc)
                SELECT id, {consumerId}, now() FROM unnest(ARRAY['{again}', '{newer}', '{failed}', '{owes}']::uuid[]) id
                ON CONFLICT (message_id, consumer_id) DO UPDATE SET processed_on_utc = excluded.processed_on_utc;
                """);
            await AssertRowAsync(layout, Sql(CompareBack, mapping), 4);
            Assert.Equal(3, await ExecuteAsync(layout, Sql(WriteBack, mapping)));
            await AssertRowAsync(layout, Sql(CompareBack, mapping), 1);
            await AssertRowAsync(layout, Sql(States, mapping), 3, 1, 0);   // the one that owes messages is untouched
            Assert.Equal(0, await ExecuteAsync(layout, Sql(WriteBack, mapping)));
        }

        // -------------------------------------------------------------- 2. the producer, forward and back

        [Theory]
        [MemberData(nameof(Layouts))]
        public async Task Producer_SwitchedForwardAndBackWhileMessagesWait_EveryMessageHasOneEffect(OutboxStorageLayout layout)
        {
            var queue = "switch-producer-" + Guid.NewGuid().ToString("N")[..8];
            var script = new Script();
            await using (var connection = await broker.ConnectAmqp091Async())
                await RabbitMqMassTransitTopology.DeclareAsync(connection, [typeof(OrderPlaced)]);
            await ExecuteAsync(layout, """DELETE FROM "OutboxMessage"; DELETE FROM "OutboxState";""" + OutboxTestTables.For(layout).Truncate);
            var orders = new List<Guid>();

            // Nothing sends yet, so all of these wait: MassTransit, this library, MassTransit again.
            using var native = ProducerHost(layout, script, queue);
            using var switched = ProducerHost(layout, script, queue, typeof(OrderPlaced).FullName!);
            var first = await PlaceAsync(native, 5);
            var second = await PlaceAsync(switched, 7);
            var third = await PlaceAsync(native, 3);
            await AssertRowAsync(layout, Sql(WaitingNative), 8);
            await AssertRowAsync(layout, WaitingHere(layout), 7);
            Assert.Equal(first.Concat(third), await NativeOrdersAsync(layout));
            Assert.Equal(second.Order(), (await OrdersHereAsync(layout)).Order());   // ids of one millisecond have no order among themselves

            // The host that is switched back sends for both outboxes. Two more switches while it runs.
            await native.StartAsync();
            try
            {
                await PlaceAsync(switched, 6);
                await PlaceAsync(native, 4);
                await WaitAsync(async () => await EffectsAsync(layout, orders) is var effects && effects.Length >= orders.Count, "every order has its effect");
                await WaitAsync(async () => (await RowAsync(layout, Sql(WaitingNative)))[0] == 0 && (await RowAsync(layout, WaitingHere(layout)))[0] == 0,
                    "both outboxes are empty");
                await Task.Delay(500);   // a second copy would come now
            }
            finally
            {
                await native.StopAsync();
            }

            Assert.Equal(25, orders.Count);
            Assert.Equal(orders.Order(), (await EffectsAsync(layout, orders)).Order());   // each one once
            Assert.Equal(25, script.Finished);
            Assert.Equal(0, script.Failed);

            async Task<Guid[]> PlaceAsync(IHost host, int count)
            {
                var placed = new Guid[count];
                for (var i = 0; i < count; i++)
                {
                    await using var scope = host.Services.CreateAsyncScope();
                    var order = new Order(placed[i] = Guid.CreateVersion7(), 10m + i);
                    await scope.ServiceProvider.GetRequiredService<PlaceOrder>().HandleAsync(order, default);
                }
                orders.AddRange(placed);
                return placed;
            }
        }

        private async Task<Guid[]> NativeOrdersAsync(OutboxStorageLayout layout)
        {
            await using var db = Observer(layout);
            var bodies = await db.Set<OutboxMessage>().OrderBy(m => m.SequenceNumber).Select(m => m.Body).ToListAsync();
            return bodies.Select(b => System.Text.Json.JsonDocument.Parse(b).RootElement.GetProperty("message").GetProperty("orderId").GetGuid()).ToArray();
        }

        private async Task<Guid[]> OrdersHereAsync(OutboxStorageLayout layout)
        {
            await using var db = Observer(layout);
            var rows = await db.OutboxMessages.AsNoTracking().Select(m => m.Content).ToListAsync();
            return rows.Select(c => System.Text.Json.JsonDocument.Parse(c).RootElement.GetProperty("orderId").GetGuid()).ToArray();
        }

        // -------------------------------------------------------------- 3. a consumer endpoint, there and back

        [Theory]
        [MemberData(nameof(Layouts))]
        public async Task Endpoint_StoppedImportedAndStarted_SkipsWhatTheOldInboxHandled_AndTheWayBackToo(OutboxStorageLayout layout)
        {
            var queue = "switch-consumer-" + Guid.NewGuid().ToString("N")[..8];
            var copies = queue + "-copies";
            var script = new Script();
            await using var connection = await broker.ConnectAmqp091Async();
            await using var channel = await connection.CreateChannelAsync();
            await RabbitMqMassTransitTopology.DeclareAsync(connection, [typeof(OrderPlaced), typeof(OrderPaid)]);
            await channel.QueueDeclareAsync(copies, durable: true, exclusive: false, autoDelete: false);
            await channel.QueueBindAsync(copies, "Princz.Outbox.Test.SwitchContracts:" + nameof(OrderPlaced), "");
            await channel.QueueBindAsync(copies, "Princz.Outbox.Test.SwitchContracts:" + nameof(OrderPaid), "");
            Guid ordinary = Guid.CreateVersion7(), failed = Guid.CreateVersion7(), sameId = Guid.CreateVersion7(), otherId = Guid.CreateVersion7();
            Guid[] all = [ordinary, failed, sameId, otherId];
            script.FailOnce.TryAdd(failed, 0);

            // The service before the switch: a native producer and MassTransit's inbox.
            using (var native = NativeHost(layout, script, queue))
            {
                await native.StartAsync();
                await PublishAsync(native, (db, bus) => PublishOrderAsync(db, bus, ordinary));
                await PublishAsync(native, (db, bus) => PublishOrderAsync(db, bus, failed));
                await PublishAsync(native, (db, bus) => PayAsync(db, bus, sameId, default));
                await PublishAsync(native, async (db, bus) =>
                {
                    await bus.Publish(new OrderPaid(otherId));   // without MessageId, as a producer that does not know the id in the body
                    await db.SaveChangesAsync();
                });
                await FinishedAsync(4);
                await native.StopAsync();
            }
            await AssertCountsAsync(all, 1, 0, 1, 1);
            Assert.Equal(otherId, Assert.Single(script.DifferentIds));   // the check of the guide finds this one only
            var before = new Dictionary<Guid, BasicGetResult>();
            foreach (var _ in all)
            {
                var copy = await RabbitMqPublisherFixture.GetAsync(channel, copies, Patience);
                var body = System.Text.Json.JsonDocument.Parse(copy.Body).RootElement;
                before.Add(body.GetProperty("message").GetProperty("orderId").GetGuid(), copy);
            }

            // The pause: the numbers of the consumer, the counts, the import.
            var (placedId, paidId) = Ids(queue);
            await AssertNativeIdsAsync(layout, before.Values.Select(MessageId).ToArray(), placedId, paidId);
            var (ofPlaced, ofPaid) = (Mapping(ShipOnPlaced, placedId), Mapping(ShipOnPaid, paidId));
            await AssertRowAsync(layout, Sql(States, ofPlaced), 1, 0, 1);
            await AssertRowAsync(layout, Sql(States, ofPaid), 2, 0, 0);
            Assert.Equal(1, await ExecuteAsync(layout, Sql(Import, ofPlaced)));
            Assert.Equal(2, await ExecuteAsync(layout, Sql(Import, ofPaid)));
            await AssertRowAsync(layout, Sql(Compare, ofPlaced), 1, 1);
            await AssertRowAsync(layout, Sql(Compare, ofPaid), 2, 2);

            // An unchanged consumer of the answers.
            await RabbitMqMassTransitTopology.DeclareAsync(connection, [typeof(OrderShipped)]);
            var answers = (await channel.QueueDeclareAsync()).QueueName;
            await channel.QueueBindAsync(answers, "Princz.Outbox.Test.SwitchContracts:" + nameof(OrderShipped), "");

            // After the switch every message from before arrives again.
            Guid fresh = Guid.CreateVersion7(), freshOtherId = Guid.CreateVersion7();
            using (var after = SwitchedConsumerHost(layout, script, queue))
            {
                await after.StartAsync();
                foreach (var copy in before.Values) await RedeliverAsync(copy);
                await FinishedAsync(8);
                // Not twice; the failed one runs now; and without a common id the imported mark does not match, so it runs again.
                await AssertCountsAsync(all, 1, 1, 1, 2);

                using var producer = NativeHost(layout, new Script(), queue: null);
                await PublishAsync(producer, (db, bus) => PublishOrderAsync(db, bus, fresh));
                await PublishAsync(producer, async (db, bus) =>
                {
                    await bus.Publish(new OrderPaid(freshOtherId));
                    await db.SaveChangesAsync();
                });
                await SendStoredAsync(layout, producer);
                await FinishedAsync(10);
                // The answers reach that consumer in MassTransit's envelope.
                var answered = new List<Guid>();
                for (var i = 0; i < 2; i++)
                {
                    var answer = System.Text.Json.JsonDocument.Parse((await RabbitMqPublisherFixture.GetAsync(channel, answers, Patience)).Body).RootElement;
                    Assert.Contains("urn:message:Princz.Outbox.Test.SwitchContracts:" + nameof(OrderShipped), answer.GetProperty("messageType").EnumerateArray().Select(t => t.GetString()));
                    answered.Add(answer.GetProperty("message").GetProperty("orderId").GetGuid());
                }
                Assert.Equal(new[] { failed, fresh }.Order(), answered.Order());
                await after.StopAsync();
            }
            await AssertCountsAsync([fresh, freshOtherId], 1, 1);
            Assert.Equal(new[] { failed, fresh }.Order(), (await AnswersHereAsync(layout, all, fresh)).Order());   // the answers of the new consumer are in this library's outbox
            for (var i = 0; i < 2; i++)
            {
                var copy = await RabbitMqPublisherFixture.GetAsync(channel, copies, Patience);
                var body = System.Text.Json.JsonDocument.Parse(copy.Body).RootElement;
                before.Add(body.GetProperty("message").GetProperty("orderId").GetGuid(), copy);
            }

            // The way back.
            foreach (var mapping in new[] { ofPlaced, ofPaid })
            {
                Assert.True((await RowAsync(layout, Sql(CompareBack, mapping)))[0] > 0);
                await ExecuteAsync(layout, Sql(WriteBack, mapping));
                await AssertRowAsync(layout, Sql(CompareBack, mapping), 0);
            }
            using (var native = NativeHost(layout, script, queue))
            {
                await native.StartAsync();
                foreach (var copy in before.Values) await RedeliverAsync(copy);
                await FinishedAsync(16);
                await native.StopAsync();
            }
            await AssertCountsAsync([.. all, fresh, freshOtherId], 1, 1, 1, 2, 1, 2);
            Assert.Equal(1, script.Failed);   // only the first delivery that had to fail

            async Task AssertCountsAsync(Guid[] orders, params int[] expected)
            {
                var effects = await EffectsAsync(layout, orders);
                Assert.Equal(expected, orders.Select(o => effects.Count(e => e == o)));
            }

            Task FinishedAsync(int count) => WaitAsync(() => Task.FromResult(Volatile.Read(ref script.Finished) >= count), $"{count} deliveries finished");

            async Task RedeliverAsync(BasicGetResult copy) =>
                await channel.BasicPublishAsync("", queue, true, new BasicProperties(copy.BasicProperties), copy.Body);
        }

        // A mark that is consumed and not delivered still owes the answer. It is not imported; the old consumer sends the answer when it
        // gets the message again, without a second effect, and then the mark can be imported.
        [Theory]
        [MemberData(nameof(Layouts))]
        public async Task Mark_ThatStillOwesAMessage_IsNotImported_UntilTheOldConsumerSentIt(OutboxStorageLayout layout)
        {
            var queue = "switch-owes-" + Guid.NewGuid().ToString("N")[..8];
            var order = Guid.CreateVersion7();
            var script = new Script { AnswerFails = order };
            await using var connection = await broker.ConnectAmqp091Async();
            await using var channel = await connection.CreateChannelAsync();
            await RabbitMqMassTransitTopology.DeclareAsync(connection, [typeof(OrderShipped)]);
            var answers = (await channel.QueueDeclareAsync()).QueueName;
            await channel.QueueBindAsync(answers, "Princz.Outbox.Test.SwitchContracts:" + nameof(OrderShipped), "");
            var (placedId, _) = Ids(queue);
            var mapping = Mapping(ShipOnPlaced, placedId);

            using (var native = NativeHost(layout, script, queue))
            {
                await native.StartAsync();
                await PublishAsync(native, (db, bus) => PublishOrderAsync(db, bus, order));
                await WaitAsync(() => Task.FromResult(Volatile.Read(ref script.Finished) >= 1), "the first delivery finished");
                await native.StopAsync();
            }
            await AssertRowAsync(layout, Sql(States, mapping), 0, 1, 0);
            Assert.Equal(0, await ExecuteAsync(layout, Sql(Import, mapping)));

            // The answer can be sent again. The message is moved back from the error queue to the old consumer.
            Assert.Equal(1, await ExecuteAsync(layout, $"""UPDATE "OutboxMessage" SET "Headers" = NULL WHERE "InboxConsumerId" = '{placedId}'"""));
            var failed = await RabbitMqPublisherFixture.GetAsync(channel, queue + "_error", Patience);
            using (var native = NativeHost(layout, script, queue))
            {
                await native.StartAsync();
                await channel.BasicPublishAsync("", queue, true, new BasicProperties(failed.BasicProperties), failed.Body);
                await WaitAsync(() => Task.FromResult(Volatile.Read(ref script.Finished) >= 2), "the second delivery finished");
                await native.StopAsync();
            }
            var answer = await RabbitMqPublisherFixture.GetAsync(channel, answers, Patience);
            Assert.Contains(order.ToString(), System.Text.Encoding.UTF8.GetString(answer.Body.Span), StringComparison.Ordinal);
            Assert.Equal(order, Assert.Single(await EffectsAsync(layout, [order])));
            await AssertRowAsync(layout, Sql(States, mapping), 1, 0, 0);
            Assert.Equal(1, await ExecuteAsync(layout, Sql(Import, mapping)));
        }

        private static Guid MessageId(BasicGetResult copy) => Guid.Parse(copy.BasicProperties.MessageId!);

        private static async Task PublishOrderAsync(ShopDbContext db, IPublishEndpoint masstransit, Guid orderId)
        {
            await masstransit.Publish(new OrderPlaced(orderId, 10m));
            await db.SaveChangesAsync();
        }

        private static async Task PublishAsync(IHost host, Func<ShopDbContext, IPublishEndpoint, Task> publish)
        {
            await using var scope = host.Services.CreateAsyncScope();
            await publish(scope.ServiceProvider.GetRequiredService<ShopDbContext>(), scope.ServiceProvider.GetRequiredService<IPublishEndpoint>());
        }

        /// <summary>Starts the producer until MassTransit has sent what is stored.</summary>
        private async Task SendStoredAsync(OutboxStorageLayout layout, IHost producer)
        {
            await producer.StartAsync();
            await WaitAsync(async () => (await RowAsync(layout, Sql(WaitingNative)))[0] == 0, "MassTransit's outbox is empty");
            await producer.StopAsync();
        }

        private static (Guid Placed, Guid Paid) Ids(string queue)
        {
            var placed = JobMetadataCache<NativeShipOrderConsumer, OrderPlaced>.GenerateJobTypeId(queue);
            var paid = JobMetadataCache<NativeShipOrderConsumer, OrderPaid>.GenerateJobTypeId(queue);
            return (placed, paid);
        }

        /// <summary>MassTransit has a row for each message, under one of the ids that the guide calculates. A failure shows the rows.</summary>
        private async Task AssertNativeIdsAsync(OutboxStorageLayout layout, Guid[] messageIds, Guid placedId, Guid paidId)
        {
            await using var db = Observer(layout);
            var rows = await db.Set<InboxState>().AsNoTracking().Where(s => messageIds.Contains(s.MessageId)).ToListAsync();
            Assert.True(rows.Count == messageIds.Length && rows.Select(r => r.ConsumerId).ToHashSet().SetEquals([placedId, paidId]),
                $"Expected {placedId} and {paidId} for {string.Join(", ", messageIds)} at {DateTime.UtcNow:O}, but InboxState has:\n" + string.Join('\n',
                    rows.Select(r => $"{r.MessageId} {r.ConsumerId}, received {r.Received:O}, consumed {r.Consumed:O}, delivered {r.Delivered:O}, expires {r.ExpirationTime:O}")));
        }

        private async Task<Guid[]> AnswersHereAsync(OutboxStorageLayout layout, Guid[] orders, Guid fresh)
        {
            await using var db = Observer(layout);
            var typeId = MessageTypeHelper.GetIdFromType<OrderShipped>();
            var rows = await db.OutboxMessages.AsNoTracking().Where(m => m.TypeId == typeId).OrderBy(m => m.Id).Select(m => m.Content).ToListAsync();
            return rows.Select(c => System.Text.Json.JsonDocument.Parse(c).RootElement.GetProperty("orderId").GetGuid())
                .Where(id => id == fresh || orders.Contains(id)).ToArray();
        }

        private ShopDbContext Observer(OutboxStorageLayout layout) =>
            new(new DbContextOptionsBuilder<ShopDbContext>().UseNpgsql(databases[layout]).Options);

        private async Task<Guid[]> EffectsAsync(OutboxStorageLayout layout, IReadOnlyCollection<Guid> orders)
        {
            await using var db = Observer(layout);
            var numbers = orders.Select(o => o.ToString()).ToArray();
            return (await db.Invoices.Where(i => numbers.Contains(i.Number)).Select(i => i.Number).ToListAsync()).Select(Guid.Parse).ToArray();
        }

        private static async Task WaitAsync(Func<Task<bool>> condition, string what)
        {
            var deadline = DateTime.UtcNow + Patience;
            while (!await condition())
            {
                Assert.True(DateTime.UtcNow < deadline, "Not in time: " + what);
                await Task.Delay(50);
            }
        }

        // -------------------------------------------------------------- the guide itself

        [Fact]
        public void EverySampleOfTheGuide_IsInTheTests() => PublishingGuideSampleTests.AssertSamplesAreInTheTests("switch-from-masstransit.md");
    }
}
