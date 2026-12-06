using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Princz.Outbox;
using Princz.Outbox.Persistence.EFCore;
using Princz.Outbox.Persistence.Npgsql;
using Princz.Outbox.Transport.RabbitMq;
using RabbitMQ.Client;
using Samples.Contracts;
using Samples.Orders.Worker;
using Samples.Shared;

// The dispatcher's own deployment: it drains the orders database's outbox and publishes to RabbitMQ. Scaling the API
// does not multiply claim queries or broker channels, because only this host calls AddOutboxProcessorBackgroundService.
var builder = Host.CreateApplicationBuilder(args);
var connectionString = builder.Configuration.GetConnectionString("Orders")!;

SampleTelemetryExtensions.RegisterSampleEvents();
builder.Services.AddSampleTelemetry();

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
{
    await channel.ExchangeDeclareAsync(OrderTopology.Exchange, ExchangeType.Topic, durable: true);
    // The consumers' queues too, before the dispatcher starts: an event published before a queue is bound never reaches
    // it. The shape is a MassTransit receive endpoint's (a fanout exchange named after the queue, bound to the queue and
    // to the orders exchange), so the consumers' own declarations find it in place and add no second route.
    foreach (var (queue, routingKey) in OrderTopology.Subscriptions)
    {
        await channel.ExchangeDeclareAsync(queue, ExchangeType.Fanout, durable: true);
        await channel.QueueDeclareAsync(queue, durable: true, exclusive: false, autoDelete: false);
        await channel.QueueBindAsync(queue, queue, routingKey: "");
        await channel.ExchangeBindAsync(destination: queue, source: OrderTopology.Exchange, routingKey);
    }
}

// One serializer instance for the store and the publisher, so each row is sent with the content type of its format.
var serializer = SystemTextJsonOutboxSerializer.CreateSourceGenerated(
    new JsonSerializerOptions(JsonSerializerDefaults.Web), SampleOutboxJsonContext.Default);
builder.Services.AddSingleton<IOutboxSerializer>(serializer);

// Created at asynchronous startup, registered before the outbox helpers. RoutingKeyForType routes each type id to its own
// key (resolved once per type); RoutingKey is the fallback. The singleton factory lets the container dispose the
// publisher when the host stops, before `connection` above is disposed.
var rabbitPublisher = await RabbitMqOutboxPublisher.CreateAsync(connection, new RabbitMqOutboxPublisherOptions
{
    Exchange = OrderTopology.Exchange,
    RoutingKey = OrderTopology.OrderPlacedRoutingKey,
    RoutingKeyForType = OrderTopology.RoutingKeyFor,
    Serializer = serializer,
    ChannelCount = 4,
});
// SAMPLE_FAULT_INJECTION=off registers the RabbitMQ publisher alone, so the sample-apps benchmark can price the wrapper.
// Any other value, or none, keeps the wrapper (smoke.sh needs it for its flaky and poison orders).
var faultInjection = Environment.GetEnvironmentVariable("SAMPLE_FAULT_INJECTION") != "off";
builder.Services.AddSingleton<IOutboxPublisher>(sp => faultInjection
    ? new FaultInjectingPublisher(rabbitPublisher, sp.GetRequiredService<ILogger<FaultInjectingPublisher>>())
    : rabbitPublisher);

// The dispatcher touches only the outbox tables, so the library's own OutboxDbContext is enough here: the worker needs
// no business types. The API's migrations created those tables (SingleTable layout, the same as OutboxDbContext's).
// Pooled dispatch rents a connection for each active batch and returns it when the batch finishes.
builder.Services.AddDbContextFactory<OutboxDbContext>(options => options.UseNpgsql(connectionString));
builder.Services.AddOutboxServices<OutboxDbContext>(OutboxDispatchConnections.Pooled);
// Worker:Completion picks the completion mode: MarkProcessed, DeleteMessage or DeleteInline. Absent, empty or "Default"
// registers none, so the library default (MarkProcessed, since 0.1.1) applies. This project's appsettings.json sets it too: the
// sample shows processed history and its retention (below), smoke.sh waits for processed_on_utc and replays a row by
// clearing it, and the sample-apps benchmark reads processed_on_utc as the publish time. With a delete mode, published rows
// are gone, so those checks and the benchmark's published stage no longer apply.
var completion = builder.Configuration["Worker:Completion"];
if (!string.IsNullOrEmpty(completion) && !string.Equals(completion, "Default", StringComparison.OrdinalIgnoreCase))
    builder.Services.AddOutboxCompletion(Enum.Parse<OutboxCompletion>(completion, ignoreCase: true));

// Wake on the API's NOTIFY. One held LISTEN connection, reconnected with backoff; the poll carries on as the safety net.
await using var listenDataSource = NpgsqlDataSource.Create(connectionString);
builder.Services.AddOutboxListenNotify(listenDataSource);

builder.Services.Configure<OutboxOptions>(options =>
{
    options.PollInterval = TimeSpan.FromSeconds(5); // LISTEN/NOTIFY wakes it; the poll recovers a missed signal
    options.BatchSize = 100;
    options.ConcurrentBatches = builder.Configuration.GetValue("Worker:ConcurrentBatches", options.ConcurrentBatches);
    options.ClaimWithSave = true;                   // under a backlog, the save of one batch also claims the next
    options.BatchPublish = true;                    // RabbitMqOutboxPublisher gets each batch in one PublishBatchAsync
    options.PublishParallelism = 16;
    // Three attempts in all: wait 1 s after the first failure, 2 s after the second; the third failure dead-letters.
    options.RetryIntervals = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(3)];
    options.RetryPollInterval = TimeSpan.FromMilliseconds(500);
    // Retention, run by the cleanup service below: processed rows go after an hour, dead letters after 30 days.
    options.ProcessedRetentionDuration = TimeSpan.FromHours(1);
    options.CleanupInterval = TimeSpan.FromMinutes(1);
});
builder.Services.AddOutboxProcessorBackgroundService();
builder.Services.AddOutboxCleanupService();

await builder.Build().RunAsync();
