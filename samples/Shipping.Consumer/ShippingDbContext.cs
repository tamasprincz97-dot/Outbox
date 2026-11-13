using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Princz.Outbox.Persistence.EFCore;

namespace Samples.Shipping.Consumer;

/// <summary>
/// The shipping service's own database: its business table and the inbox table (<c>outbox.inbox_messages</c>, mapped by
/// <see cref="OutboxDbContext"/>), so the inbox marker and the shipment commit in one transaction.
/// </summary>
public sealed class ShippingDbContext(DbContextOptions<ShippingDbContext> options) : OutboxDbContext(options)
{
    public DbSet<Shipment> Shipments => Set<Shipment>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        modelBuilder.Entity<Shipment>(shipment =>
        {
            shipment.ToTable("shipments");
            // One shipment per order: if the inbox let a redelivery through, this key would fail the second insert.
            shipment.HasKey(s => s.OrderId);
            shipment.Property(s => s.OrderId).HasColumnName("order_id");
            shipment.Property(s => s.MessageId).HasColumnName("message_id");
            shipment.Property(s => s.Customer).HasColumnName("customer").HasMaxLength(200);
            shipment.Property(s => s.CreatedAt).HasColumnName("created_at");
        });
    }
}

public sealed class Shipment
{
    public Guid OrderId { get; set; }
    public Guid MessageId { get; set; }
    public string Customer { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>For <c>dotnet ef migrations add</c>; it never connects.</summary>
internal sealed class DesignTimeShippingDbContextFactory : IDesignTimeDbContextFactory<ShippingDbContext>
{
    public ShippingDbContext CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<ShippingDbContext>().UseNpgsql("Host=localhost;Database=shipping").Options);
}
