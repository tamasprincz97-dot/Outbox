using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Princz.Outbox;
using Princz.Outbox.Persistence.EFCore;
using Princz.Outbox.Persistence.Npgsql;
using Samples.Contracts;
using Samples.Orders.Api;
using Samples.Shared;

var builder = WebApplication.CreateBuilder(args);
var connectionString = builder.Configuration.GetConnectionString("Orders")!;

// Every process that writes or dispatches an event registers its type ids once, before the first write.
SampleTelemetryExtensions.RegisterSampleEvents();
builder.Services.AddSampleTelemetry();

// LISTEN/NOTIFY: after each commit that wrote outbox rows, the writers signal the notifier, which sends one NOTIFY on a
// pooled connection of this data source, outside the business transaction. Orders.Worker LISTENs and wakes in about a
// millisecond instead of waiting for its poll. The caller owns the data source.
await using var notifyDataSource = NpgsqlDataSource.Create(connectionString);
builder.Services.AddOutboxListenNotify(notifyDataSource);

// The interceptor serializes pending messages at SaveChanges and adds them to the same save, so the order row and the
// outbox row commit together or not at all. AddOutboxWriter registers the serializer and the interceptor, which takes the
// registered notifier; UseOutbox attaches it to the context.
builder.Services.AddOutboxWriter(o => o.Serializer = SystemTextJsonOutboxSerializer.CreateSourceGenerated(
    new JsonSerializerOptions(JsonSerializerDefaults.Web), SampleOutboxJsonContext.Default));
// Samples:PooledDbContextFactory picks the context factory: false (the default) AddDbContextFactory, which also registers
// OrdersDbContext as a scoped service for the endpoints; true AddPooledDbContextFactory, which reuses context instances and
// registers no scoped context, so the endpoints get one leased from the pool. The interceptor keys its pending messages
// on the context's lease, so a pooled instance does not carry a failed request's messages into the next one.
if (builder.Configuration.GetValue("Samples:PooledDbContextFactory", false))
{
    builder.Services.AddPooledDbContextFactory<OrdersDbContext>((sp, options) => options
        .UseNpgsql(connectionString)
        .UseOutbox(sp));
    builder.Services.AddScoped(sp => sp.GetRequiredService<IDbContextFactory<OrdersDbContext>>().CreateDbContext());
}
else
{
    builder.Services.AddDbContextFactory<OrdersDbContext>((sp, options) => options
        .UseNpgsql(connectionString)
        .UseOutbox(sp));
}

// The outbox store, for the admin endpoints only (dead letters, replay, backlog). This API runs no dispatcher:
// it never calls AddOutboxProcessorBackgroundService, so it needs no publisher. Orders.Worker dispatches.
builder.Services.AddOutboxServices<OrdersDbContext>();

var app = builder.Build();

// A sample shortcut: production applies the migrations as a deploy step (`dotnet ef migrations script --idempotent`).
await using (var scope = app.Services.CreateAsyncScope())
    await scope.ServiceProvider.GetRequiredService<OrdersDbContext>().Database.MigrateAsync();

// 1. The interceptor, bound to a context: the preferred overload.
app.MapPost("/orders", async (PlaceOrder request, OrdersDbContext db, CancellationToken ct) =>
{
    var order = request.ToOrder();
    db.Orders.Add(order);
    // Bound to this context: its next SaveChanges writes the message too.
    OutboxSaveChangesInterceptor.AddPendingMessage(db, order.Placed());
    await db.SaveChangesAsync(ct); // one transaction: INSERT orders + INSERT outbox.outbox_messages
    return Results.Created($"/orders/{order.Id}", new { order.Id });
});

// 2. The interceptor's ambient overload: the messages wait in an AsyncLocal until the next SaveChanges on this flow,
// whichever context it is. Kept for compatibility; prefer the bound overload above, which cannot reach another context.
app.MapPost("/orders/bulk", async (PlaceOrder[] requests, OrdersDbContext db, CancellationToken ct) =>
{
    var orders = requests.Select(r => r.ToOrder()).ToList();
    db.Orders.AddRange(orders);
    foreach (var order in orders) OutboxSaveChangesInterceptor.AddPendingMessage(order.Placed());
    await db.SaveChangesAsync(ct); // every order and every event in one transaction
    return Results.Ok(orders.Select(o => new { o.Id }));
});

// 3. An explicit unit of work over a context and transaction this endpoint owns. EFCoreOutboxUnitOfWorkProvider would
// open its own context, which the business update could not join, so the unit of work is built by hand around ours.
// CommitAsync inserts the outbox row, saves the context (the order update) and commits; disposing it disposes the context.
app.MapPost("/orders/{id:guid}/cancel", async (Guid id, CancelOrder request, IDbContextFactory<OrdersDbContext> factory,
    IOutboxSerializer serializer, IOutboxNotifier notifier, CancellationToken ct) =>
{
    var db = await factory.CreateDbContextAsync(ct);
    await using var unitOfWork = new EFCoreOutboxUnitOfWork<OrdersDbContext>(db, await db.Database.BeginTransactionAsync(ct),
        serializer, TimeProvider.System, notifier);
    if (await db.Orders.FirstOrDefaultAsync(o => o.Id == id, ct) is not { } order) return Results.NotFound();
    if (order.Status == OrderStatus.Cancelled) return Results.Conflict(new { error = "already cancelled" });
    order.Status = OrderStatus.Cancelled;
    order.Version++;
    unitOfWork.AddOutboxMessage(new OrderCancelled { OrderId = order.Id, Reason = request.Reason, Version = order.Version });
    await unitOfWork.CommitAsync(ct);
    return Results.Ok(new { order.Id, order.Version });
});

app.MapGet("/orders/{id:guid}", async (Guid id, OrdersDbContext db, CancellationToken ct) =>
    await db.Orders.AsNoTracking().FirstOrDefaultAsync(o => o.Id == id, ct) is { } order ? Results.Ok(order) : Results.NotFound());

// Operations: IOutboxStore serves these through the store AddOutboxServices registered.
var admin = app.MapGroup("/admin/outbox");
admin.MapGet("/backlog", async (IOutboxStore store, CancellationToken ct) =>
{
    var backlog = await store.GetBacklogAsync(ct);
    return Results.Ok(new { backlog.OldestPending, backlog.DeadLetters });
});
admin.MapGet("/dead-letters", async (IOutboxStore store, int? limit, CancellationToken ct) =>
    Results.Ok(await store.GetDeadLettersAsync(limit ?? 50, ct)));
// Replay keeps the id and the content and resets the retry state; the message rejoins the fresh lane. The consumer's
// inbox still holds a marker if it had processed the message, so a replay is safe within InboxRetentionDuration.
admin.MapPost("/dead-letters/{id:guid}/replay", async (Guid id, IOutboxStore store, CancellationToken ct) =>
    await store.ReplayAsync(id, ct) == 1 ? Results.Accepted() : Results.NotFound());

app.MapGet("/metrics", (SampleTelemetry telemetry) => Results.Ok(telemetry.Snapshot()));
app.MapGet("/health", () => Results.Ok());

await app.RunAsync();

internal sealed record PlaceOrder(string Customer, decimal Total)
{
    public Order ToOrder() => new() { Id = Guid.CreateVersion7(), Customer = Customer, Total = Total, PlacedAt = DateTimeOffset.UtcNow };
}

internal sealed record CancelOrder(string Reason);

internal static class OrderEvents
{
    public static OrderPlaced Placed(this Order order) =>
        new() { OrderId = order.Id, Customer = order.Customer, Total = order.Total, Version = order.Version };
}
