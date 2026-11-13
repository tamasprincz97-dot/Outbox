using MassTransit;
using Microsoft.EntityFrameworkCore;
using Princz.Outbox.Persistence.EFCore;
using Samples.Contracts;
using Samples.Shipping.Consumer;

var builder = Host.CreateApplicationBuilder(args);

// The inbox: a dedicated context per delivery, created by the factory, holds the marker and the business writes.
builder.Services.AddDbContextFactory<ShippingDbContext>(options => options.UseNpgsql(builder.Configuration.GetConnectionString("Shipping")));
builder.Services.AddInboxServices<ShippingDbContext>();

// RabbitMqOutboxPublisher sends the stored payload as it is (here System.Text.Json, content type application/json),
// not in MassTransit's envelope, so this receiver reads raw JSON. The id the inbox keys on is OrderPlaced.OutboxMessageId
// in the payload. The endpoint binds its queue to the producer's exchange instead of MassTransit's per-type exchanges.
var rabbit = builder.Configuration.GetSection("RabbitMq");
builder.Services.AddMassTransit(bus =>
{
    bus.AddConsumer<OrderPlacedConsumer>();
    bus.UsingRabbitMq((context, cfg) =>
    {
        cfg.Host(rabbit["Host"], rabbit.GetValue<ushort>("Port"), "/", host =>
        {
            host.Username(rabbit["Username"]!);
            host.Password(rabbit["Password"]!);
        });
        cfg.UseRawJsonDeserializer(RawSerializerOptions.AnyMessageType, isDefault: true);
        cfg.ReceiveEndpoint("sample.shipping.order-placed", endpoint =>
        {
            endpoint.ConfigureConsumeTopology = false;
            endpoint.Bind(OrderTopology.Exchange, binding =>
            {
                binding.ExchangeType = "topic";
                binding.RoutingKey = OrderTopology.OrderPlacedRoutingKey;
            });
            endpoint.ConfigureConsumer<OrderPlacedConsumer>(context);
        });
    });
});

var host = builder.Build();

// A sample shortcut: production applies the migrations as a deploy step. This creates the shipping database.
await using (var db = await host.Services.GetRequiredService<IDbContextFactory<ShippingDbContext>>().CreateDbContextAsync())
    await db.Database.MigrateAsync();

await host.RunAsync();
