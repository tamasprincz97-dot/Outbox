using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Princz.Outbox;
using Princz.Outbox.Persistence.EFCore;
using Princz.Outbox.Transport.RabbitMq;
using RabbitMQ.Client;
using Samples.Contracts;

// The dispatcher's own deployment: it drains the orders database's outbox and publishes to RabbitMQ. Scaling the API
// does not multiply claim queries or broker channels, because only this host calls AddOutboxProcessorBackgroundService.
var builder = Host.CreateApplicationBuilder(args);

MessageTypeHelper.Add(OrderPlaced.TypeId, typeof(OrderPlaced));

// The caller owns the RabbitMQ connection and the topology; the publisher only sends to the exchange it is given.
var rabbit = builder.Configuration.GetSection("RabbitMq");
var connectionFactory = new ConnectionFactory
{
    HostName = rabbit["Host"]!,
    Port = rabbit.GetValue<int>("Port"),
    UserName = rabbit["Username"]!,
    Password = rabbit["Password"]!,
};
await using var connection = await connectionFactory.CreateConnectionAsync("outbox-sample-worker");
await using (var channel = await connection.CreateChannelAsync())
    await channel.ExchangeDeclareAsync(OrderTopology.Exchange, ExchangeType.Topic, durable: true);

// Created at asynchronous startup, registered before the outbox helpers. The singleton factory lets the container
// dispose the publisher when the host stops, before `connection` above is disposed.
var publisher = await RabbitMqOutboxPublisher.CreateAsync(connection, new RabbitMqOutboxPublisherOptions
{
    Exchange = OrderTopology.Exchange,
    RoutingKey = OrderTopology.OrderPlacedRoutingKey,
});
builder.Services.AddSingleton<IOutboxPublisher>(_ => publisher);

// The dispatcher touches only the outbox tables, so the library's own OutboxDbContext is enough here: the worker needs
// no business types. The API's migrations created those tables (SingleTable layout, the same as OutboxDbContext's).
builder.Services.AddDbContextFactory<OutboxDbContext>(options => options.UseNpgsql(builder.Configuration.GetConnectionString("Orders")));
builder.Services.AddSystemTextJsonSerializer(new JsonSerializerOptions(JsonSerializerDefaults.Web));
builder.Services.AddOutboxServices<OutboxDbContext>();
// Without LISTEN/NOTIFY (AddOutboxListenNotify) a commit in the API cannot wake this process, so it waits for the poll.
builder.Services.Configure<OutboxOptions>(options => options.PollInterval = TimeSpan.FromSeconds(1));
builder.Services.AddOutboxProcessorBackgroundService();

await builder.Build().RunAsync();
