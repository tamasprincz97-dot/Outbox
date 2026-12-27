using MassTransit;
using Npgsql;
using Princz.Outbox;
using Princz.Outbox.Persistence.Npgsql;
using Princz.Outbox.Transport.MassTransit;
using Samples.Billing.Service;
using Samples.Contracts;
using Samples.Shared;

// The billing service: the direct Npgsql path, everything in one process. It consumes OrderPlaced through the Npgsql
// inbox, captures payments through an Npgsql unit of work, and dispatches PaymentCaptured itself through MassTransit.
// Its database uses the Split layout with id-range partitioning, and published messages are deleted, not kept.
if (args is ["train-dictionary", ..])
{
    BillingSerializers.TrainDictionary(args.Length > 1 ? args[1] : BillingSerializers.DictionaryFile);
    return;
}

var builder = WebApplication.CreateBuilder(args);
var connectionString = builder.Configuration.GetConnectionString("Billing")!;
var billing = builder.Configuration.GetSection("Billing");

SampleTelemetryExtensions.RegisterSampleEvents();
builder.Services.AddSampleTelemetry();
builder.Services.AddBillingSerializer(billing["Serializer"] ?? "zstd-memorypack");

// The business data source: writers and the inbox use it, so saved messages are as durable as the business transaction.
await using var dataSource = NpgsqlDataSource.Create(connectionString);
// The dispatcher's own data source. Its outcome commits do not wait for the disk: a crash can forget the last outcomes, so
// a message can be published again, which at-least-once consumers handle anyway. The pool keeps one warm connection
// per concurrent fresh batch and one for the retry lane.
const int concurrentBatches = 2;
var dispatch = new NpgsqlDataSourceBuilder(connectionString).UseOutboxDispatchSettings(concurrentBatches, OutboxDispatchConnections.Pooled);
dispatch.ConnectionStringBuilder.Options = "-c synchronous_commit=off";
await using var dispatchDataSource = dispatch.Build();

var writerMode = Enum.Parse<OutboxWriterMode>(billing["WriterMode"] ?? nameof(OutboxWriterMode.Array)); // Array, Batch or Copy
// Billing:CommitWithInsert (default false, the library default): see the OutboxOptions block below. Binary COPY has no batch to
// carry COMMIT, so the library rejects Copy with it; fail here, at startup, with the switch names rather than at the first capture.
var commitWithInsert = billing.GetValue("CommitWithInsert", false);
if (commitWithInsert && writerMode == OutboxWriterMode.Copy)
    throw new InvalidOperationException("Billing:CommitWithInsert=true needs Billing:WriterMode Array or Batch; Copy cannot commit with the insert.");
builder.Services.AddOutboxStorageLayout(OutboxStorageLayout.Split);   // must match the database (outbox-split.sql)
builder.Services.AddOutboxPartitioning();                             // must match OutboxPartitioning.EnableSql; runs maintenance
// Completion: the DeleteMessage opt-in (the library default is MarkProcessed since 0.1.1). This sample shows it: no
// history, so read published counts from the metrics; smoke.sh checks that the billing outbox keeps no row.
builder.Services.AddOutboxCompletion(OutboxCompletion.DeleteMessage);
builder.Services.AddNpgsqlOutboxServices(dataSource, writerMode, dispatchDataSource, OutboxDispatchConnections.Pooled);
builder.Services.AddNpgsqlInboxServices(dataSource);
builder.Services.Configure<OutboxOptions>(options =>
{
    options.ConcurrentBatches = concurrentBatches;
    // Billing:CommitWithInsert (default false, the library default) sends COMMIT in the outbox insert's round trip, one round
    // trip less per capture. A harness arm, not a recommendation: see OutboxOptions.CommitWithInsert for the wider ambiguous
    // window. The capture is safe to retry: its UPDATE matches only a pending payment.
    options.CommitWithInsert = commitWithInsert;
    // The writers of this process wake the dispatcher in-process after each commit; the poll covers rows written elsewhere.
    options.PollInterval = TimeSpan.FromSeconds(2);
    // InboxRetentionDuration must cover every way a message can come again, FailedRetentionDuration of the producer included
    // (Orders.Worker keeps dead letters 30 days, the default, so the default of 32 days covers them with 2 days to spare).
});

// The WAL watcher: wakes this dispatcher from PostgreSQL's logical replication stream on every commit that inserted outbox
// rows, from any process, with nothing sent by the producers. Needs wal_level=logical and a role with REPLICATION.
if (billing.GetValue("WalWatcher", false))
    builder.Services.AddOutboxWalWatcher(connectionString);

// MassTransit carries both directions: it receives the orders exchange's raw JSON and publishes PaymentCaptured in its own
// envelope. MassTransitOutboxPublisher decodes each row (whatever its stored format) and publishes the event object, so
// consumers need no codec. Its known cost: a deserialize, a reserialize and an allocation per message.
var rabbit = builder.Configuration.GetSection("RabbitMq");
builder.Services.AddMassTransit(bus =>
{
    bus.AddConsumer<OrderPlacedPaymentConsumer>();
    bus.UsingRabbitMq((context, cfg) =>
    {
        cfg.Host(rabbit["Host"], rabbit.GetValue<ushort>("Port"), "/", host =>
        {
            host.Username(rabbit["Username"]!);
            host.Password(rabbit["Password"]!);
        });
        // Shipping's queue for PaymentCaptured, declared and bound to the type's exchange before the first publish, so a
        // payment captured while shipping has never started waits in that queue. BindQueue binds the named exchange to the
        // queue and nothing to that exchange, so it names the type's own exchange. Shipping's endpoint adds a second route
        // to the same queue later; RabbitMQ still puts one copy of a message in a queue, however many routes reach it.
        // MassTransit publishes to an exchange per implemented interface too. Exclude the library's marker interfaces, or the
        // first publish creates Princz.Outbox:IOutboxEvent and :IOutboxCorrelated exchanges and binds every event's exchange to them.
        cfg.Publish<IOutboxEvent>(p => p.Exclude = true);
        cfg.Publish<IOutboxCorrelated>(p => p.Exclude = true);
        var paymentExchange = cfg.MessageTopology.GetMessageTopology<PaymentCaptured>().EntityName;
        cfg.Publish<PaymentCaptured>(publish => publish.BindQueue(paymentExchange, PaymentTopology.ShippingPaymentCapturedQueue));
        cfg.ReceiveEndpoint(OrderTopology.BillingOrderPlacedQueue, endpoint =>
        {
            endpoint.UseRawJsonDeserializer(RawSerializerOptions.AnyMessageType, isDefault: true);
            endpoint.ConfigureConsumeTopology = false;
            endpoint.Bind(OrderTopology.Exchange, binding =>
            {
                binding.ExchangeType = "topic";
                binding.RoutingKey = OrderTopology.OrderPlacedRoutingKey;
            });
            endpoint.UseMessageRetry(DatabaseOutageRetry.Configure);
            endpoint.ConfigureConsumer<OrderPlacedPaymentConsumer>(context);
        });
    });
});
builder.Services.AddMassTransitOutboxPublisher();
builder.Services.AddOutboxProcessorBackgroundService();

var app = builder.Build();
await BillingDatabase.EnsureCreatedAsync(connectionString, app.Logger);

// The Npgsql unit of work: the outbox rows go into the transaction it opens; business commands enlist on its connection
// and transaction. CommitAsync commits both, then signals the in-process dispatcher.
app.MapPost("/payments/{orderId:guid}/capture", async (Guid orderId, IOutboxUnitOfWorkProvider outbox, CancellationToken ct) =>
{
    await using var unitOfWork = (INpgsqlOutboxUnitOfWork)await outbox.CreateUnitOfWorkAsync(ct);
    await using var capture = new NpgsqlCommand("""
        UPDATE payments SET status = 'captured', captured_at = now()
        WHERE order_id = $1 AND status = 'pending' RETURNING amount
        """, unitOfWork.Connection, unitOfWork.Transaction) { Parameters = { new() { Value = orderId } } };
    if (await capture.ExecuteScalarAsync(ct) is not decimal amount)
        return Results.NotFound(new { error = "no pending payment for this order" }); // disposing without commit rolls back
    var captured = new PaymentCaptured { OrderId = orderId, Amount = amount, CapturedAtUtc = DateTime.UtcNow };
    unitOfWork.AddOutboxMessage(captured);
    await unitOfWork.CommitAsync(ct);
    return Results.Ok(new { orderId, amount, messageId = captured.OutboxMessageId }); // the consumers' inbox key
});

app.MapGet("/payments/{orderId:guid}", async (Guid orderId, CancellationToken ct) =>
{
    await using var query = dataSource.CreateCommand("SELECT status, amount FROM payments WHERE order_id = $1");
    query.Parameters.Add(new() { Value = orderId });
    await using var reader = await query.ExecuteReaderAsync(ct);
    return await reader.ReadAsync(ct) ? Results.Ok(new { status = reader.GetString(0), amount = reader.GetDecimal(1) }) : Results.NotFound();
});

app.MapGet("/admin/outbox/backlog", async (IOutboxStore store, CancellationToken ct) =>
{
    var backlog = await store.GetBacklogAsync(ct);
    return Results.Ok(new { backlog.OldestPending, backlog.DeadLetters });
});
app.MapGet("/metrics", (SampleTelemetry telemetry) => Results.Ok(telemetry.Snapshot()));
app.MapGet("/health", () => Results.Ok());

await app.RunAsync();
