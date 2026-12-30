using Microsoft.EntityFrameworkCore;
using Princz.Outbox.Persistence.EFCore;

namespace Outbox.FrameworkComparison;

/// <summary>
/// The context of every arm, in the producer's and in the consumer's database: the business table, the effects, the
/// framework's tables and this library's tables. Every arm uses the same one, so the work of EF Core on the business data is equal.
/// </summary>
public partial class AppDb : OutboxDbContext
{
    // The typed options: a host that registers OutboxDbContext as well, for its dispatcher, would otherwise hand over those.
    public AppDb(DbContextOptions<AppDb> options) : base(options) { }
    protected AppDb(DbContextOptions options) : base(options) { }

    public DbSet<Order> Orders => Set<Order>();
    public DbSet<Effect> Effects => Set<Effect>();

    protected override void OnModelCreating(ModelBuilder model)
    {
        base.OnModelCreating(model);
        model.Entity<Order>(order =>
        {
            order.ToTable("orders");
            order.HasKey(o => o.Id);
            order.Property(o => o.Id).HasColumnName("id");
            order.Property(o => o.Sequence).HasColumnName("sequence");
            order.Property(o => o.Amount).HasColumnName("amount");
        });
        model.Entity<Effect>(effect =>
        {
            effect.ToTable("effects");
            effect.HasKey(e => e.Id);
            effect.Property(e => e.Id).HasColumnName("id");
            effect.Property(e => e.OrderId).HasColumnName("order_id");
            effect.Property(e => e.MessageId).HasColumnName("message_id");
            effect.Property(e => e.Fingerprint).HasColumnName("fingerprint");
            effect.Property(e => e.Headers).HasColumnName("headers");
            effect.Property(e => e.Persistent).HasColumnName("persistent");
            effect.Property(e => e.Handled).HasColumnName("handled");
        });
        AddFrameworkTables(model);
    }

    /// <summary>For the frameworks whose tables are part of the application's model.</summary>
    partial void AddFrameworkTables(ModelBuilder model);
}

/// <summary>Creates the tables. This library's come from its own script, with the settings and functions EF Core would leave out.</summary>
public sealed class SchemaDb(DbContextOptions options) : AppDb(options)
{
    protected override void OnModelCreating(ModelBuilder model)
    {
        base.OnModelCreating(model);
        foreach (var type in model.Model.GetEntityTypes().Select(static e => e.ClrType).Where(static t => t.Assembly == typeof(OutboxDbContext).Assembly).ToArray())
            model.Ignore(type);
    }

    public async Task CreateAsync()
    {
        await Database.EnsureCreatedAsync();
        // Not ExecuteSqlRaw, which reads the script's braces as parameters.
        var connection = Database.GetDbConnection();
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "outbox.sql"));
        await command.ExecuteNonQueryAsync();
    }
}

public sealed class Order
{
    public Guid Id { get; set; }
    public long Sequence { get; set; }
    public decimal Amount { get; set; }
}

/// <summary>One run of the handler. No unique key but its own number, so a second effect of one event is stored and seen.</summary>
public sealed class Effect
{
    public long Id { get; set; }
    public Guid OrderId { get; set; }
    public string MessageId { get; set; } = "";              // the AMQP message id as it was sent: CAP's is a number
    public string Fingerprint { get; set; } = "";
    public string Headers { get; set; } = "";
    public bool Persistent { get; set; }
    public long Handled { get; set; }
}
