using MassTransit;
using Microsoft.EntityFrameworkCore;
using Princz.Outbox.Persistence.EFCore;
using Samples.Contracts;
using Samples.Shared;
using Samples.Shipping.Consumer;

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddSampleTelemetry(); // the inbox's duplicate counter and handler duration

// The inbox: a dedicated context per transaction holds the marker and the business writes.
// Samples:PooledDbContextFactory (default false) uses AddPooledDbContextFactory instead, so each transaction leases a reused
// context instance. The inbox needs only the factory either way.
var shippingConnection = builder.Configuration.GetConnectionString("Shipping");
if (builder.Configuration.GetValue("Samples:PooledDbContextFactory", false))
    builder.Services.AddPooledDbContextFactory<ShippingDbContext>(options => options.UseNpgsql(shippingConnection));
else
    builder.Services.AddDbContextFactory<ShippingDbContext>(options => options.UseNpgsql(shippingConnection));
builder.Services.AddInboxServices<ShippingDbContext>();

var rabbit = builder.Configuration.GetSection("RabbitMq");
var orderPlacedInboxBatch = builder.Configuration.GetValue("Samples:OrderPlacedInboxBatch", 1);
const int concurrentInboxBatches = 8;
// The prefetch is size times 8 groups and must fit RabbitMQ's 16 bits.
if (orderPlacedInboxBatch is < 1 or > ushort.MaxValue / concurrentInboxBatches)
    throw new InvalidOperationException(
        $"Samples:OrderPlacedInboxBatch must be between 1 and {ushort.MaxValue / concurrentInboxBatches}.");

builder.Services.AddMassTransit(bus =>
{
    if (orderPlacedInboxBatch == 1)
        bus.AddConsumer<OrderPlacedConsumer>();
    else
        // MassTransit's defaults are a wait of 1 s and one group at a time. It raises the endpoint's prefetch to size times groups.
        // Groups run at the same time, so the order of messages is lost; the consumer's insert does not depend on it.
        bus.AddConsumer<OrderPlacedBatchConsumer>(consumer => consumer.Options<BatchOptions>(options => options
            .SetMessageLimit(orderPlacedInboxBatch)
            .SetTimeLimit(TimeSpan.FromMilliseconds(10))
            .SetTimeLimitStart(BatchTimeLimitStart.FromFirst)
            .SetConcurrencyLimit(concurrentInboxBatches)));

    bus.AddConsumer<OrderCancelledConsumer>();
    bus.AddConsumer<PaymentCapturedConsumer>();
    bus.UsingRabbitMq((context, cfg) =>
    {
        cfg.Host(rabbit["Host"], rabbit.GetValue<ushort>("Port"), "/", host =>
        {
            host.Username(rabbit["Username"]!);
            host.Password(rabbit["Password"]!);
        });

        // RabbitMqOutboxPublisher sends the stored payload as it is (here System.Text.Json, content type application/json),
        // not in MassTransit's envelope, so these endpoints read raw JSON. The id the inbox keys on is OutboxMessageId in
        // the payload. They bind to the producer's topic exchange by routing key, not to MassTransit's per-type exchanges.
        void FromOrders(string queue, string routingKey, Action<IReceiveEndpointConfigurator> consumer) =>
            cfg.ReceiveEndpoint(queue, endpoint =>
            {
                endpoint.UseRawJsonDeserializer(RawSerializerOptions.AnyMessageType, isDefault: true);
                endpoint.ConfigureConsumeTopology = false;
                endpoint.Bind(OrderTopology.Exchange, binding =>
                {
                    binding.ExchangeType = "topic";
                    binding.RoutingKey = routingKey;
                });
                endpoint.UseMessageRetry(DatabaseOutageRetry.Configure);
                consumer(endpoint);
            });
        FromOrders(OrderTopology.ShippingOrderPlacedQueue, OrderTopology.OrderPlacedRoutingKey, endpoint =>
        {
            if (orderPlacedInboxBatch == 1)
                endpoint.ConfigureConsumer<OrderPlacedConsumer>(context);
            else
                endpoint.ConfigureConsumer<OrderPlacedBatchConsumer>(context);
        });
        FromOrders(OrderTopology.ShippingOrderCancelledQueue, OrderTopology.OrderCancelledRoutingKey, e => e.ConfigureConsumer<OrderCancelledConsumer>(context));

        // MassTransitOutboxPublisher (billing) publishes in MassTransit's envelope to its per-type exchange: default topology.
        cfg.ReceiveEndpoint(PaymentTopology.ShippingPaymentCapturedQueue, endpoint =>
        {
            endpoint.UseMessageRetry(DatabaseOutageRetry.Configure);
            // Waits for the shipment, which may not exist yet. An outage passes through to the retry above.
            endpoint.UseMessageRetry(retry =>
            {
                retry.Interval(10, TimeSpan.FromSeconds(1));
                retry.Ignore<Exception>(DatabaseOutageRetry.Matches);
            });
            endpoint.ConfigureConsumer<PaymentCapturedConsumer>(context);
        });
    });
});

var host = builder.Build();

// A sample shortcut: production applies the migrations as a deploy step. This creates the shipping database.
await using (var db = await host.Services.GetRequiredService<IDbContextFactory<ShippingDbContext>>().CreateDbContextAsync())
    await db.Database.MigrateAsync();

await host.RunAsync();
