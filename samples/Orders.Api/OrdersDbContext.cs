using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Princz.Outbox.Persistence.EFCore;

namespace Samples.Orders.Api;

/// <summary>
/// The business table and the outbox tables in one context, so one SaveChanges writes both in one transaction.
/// Deriving from <see cref="OutboxDbContext"/> maps outbox_messages, outbox_message_types and inbox_messages (schema
/// <c>outbox</c>, SingleTable layout); this project's own migrations create them next to <c>orders</c>.
/// </summary>
public sealed class OrdersDbContext(DbContextOptions<OrdersDbContext> options) : OutboxDbContext(options)
{
    public DbSet<Order> Orders => Set<Order>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder); // the outbox mappings; without them the outbox store fails at startup
        modelBuilder.Entity<Order>(order =>
        {
            order.ToTable("orders");
            order.Property(o => o.Id).HasColumnName("id");
            order.Property(o => o.Customer).HasColumnName("customer").HasMaxLength(200);
            order.Property(o => o.Total).HasColumnName("total").HasPrecision(12, 2);
            order.Property(o => o.PlacedAt).HasColumnName("placed_at");
            order.Property(o => o.Status).HasColumnName("status").HasMaxLength(20);
            // Raised with every change and carried in each event, so a consumer can drop an event older than one it applied.
            order.Property(o => o.Version).HasColumnName("version").IsConcurrencyToken();
        });
    }
}

public sealed class Order
{
    public Guid Id { get; set; }
    public string Customer { get; set; } = "";
    public decimal Total { get; set; }
    public DateTimeOffset PlacedAt { get; set; }
    public string Status { get; set; } = OrderStatus.Placed;
    public int Version { get; set; } = 1;
}

public static class OrderStatus
{
    public const string Placed = "placed";
    public const string Cancelled = "cancelled";
}

/// <summary>For <c>dotnet ef migrations add</c>; it never connects.</summary>
internal sealed class DesignTimeOrdersDbContextFactory : IDesignTimeDbContextFactory<OrdersDbContext>
{
    public OrdersDbContext CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<OrdersDbContext>().UseNpgsql("Host=localhost;Database=orders").Options);
}
