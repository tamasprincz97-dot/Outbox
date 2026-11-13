using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Princz.Outbox;
using Princz.Outbox.Persistence.EFCore;
using Samples.Contracts;
using Samples.Orders.Api;

var builder = WebApplication.CreateBuilder(args);

// Every process that writes or dispatches an event registers its type id once, before the first write.
MessageTypeHelper.Add(OrderPlaced.TypeId, typeof(OrderPlaced));

// The interceptor serializes pending messages at SaveChanges and adds them to the same save, so the order row and the
// outbox row commit together or not at all. This API only writes: the dispatcher runs in Samples.Orders.Worker.
builder.Services.AddSystemTextJsonSerializer(new JsonSerializerOptions(JsonSerializerDefaults.Web));
builder.Services.AddSingleton(sp => new OutboxSaveChangesInterceptor(sp.GetRequiredService<IOutboxSerializer>(), TimeProvider.System));
builder.Services.AddDbContext<OrdersDbContext>((sp, options) => options
    .UseNpgsql(builder.Configuration.GetConnectionString("Orders"))
    .AddInterceptors(sp.GetRequiredService<OutboxSaveChangesInterceptor>()));

var app = builder.Build();

// A sample shortcut: production applies the migrations as a deploy step (`dotnet ef migrations script --idempotent`).
await using (var scope = app.Services.CreateAsyncScope())
    await scope.ServiceProvider.GetRequiredService<OrdersDbContext>().Database.MigrateAsync();

app.MapPost("/orders", async (PlaceOrder request, OrdersDbContext db, CancellationToken ct) =>
{
    var order = new Order { Id = Guid.CreateVersion7(), Customer = request.Customer, Total = request.Total, PlacedAt = DateTimeOffset.UtcNow };
    db.Orders.Add(order);
    // Bound to this context: its next SaveChanges writes the message too.
    OutboxSaveChangesInterceptor.AddPendingMessage(db, new OrderPlaced { OrderId = order.Id, Customer = order.Customer, Total = order.Total });
    await db.SaveChangesAsync(ct); // one transaction: INSERT orders + INSERT outbox.outbox_messages
    return Results.Created($"/orders/{order.Id}", new { order.Id });
});

app.MapGet("/orders/{id:guid}", async (Guid id, OrdersDbContext db, CancellationToken ct) =>
    await db.Orders.AsNoTracking().FirstOrDefaultAsync(o => o.Id == id, ct) is { } order ? Results.Ok(order) : Results.NotFound());

app.MapGet("/health", () => Results.Ok());

await app.RunAsync();

internal sealed record PlaceOrder(string Customer, decimal Total);
