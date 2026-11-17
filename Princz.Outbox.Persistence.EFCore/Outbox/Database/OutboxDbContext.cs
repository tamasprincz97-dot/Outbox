using Microsoft.EntityFrameworkCore;
using Princz.Outbox.Persistence.Npgsql;

namespace Princz.Outbox.Persistence.EFCore;

public interface IOutboxDbContext
{
    public DbSet<OutboxMessageEntity> OutboxMessages { get; set; }

    public DbSet<OutboxMessageEntityType> OutboxMessageTypes { get; set; }

    public DbSet<InboxMessageEntity> InboxMessages { get; set; }
}


public class OutboxDbContext : DbContext, IOutboxDbContext
{
    public OutboxDbContext(DbContextOptions<OutboxDbContext> options)
        : base(options) { }

    protected OutboxDbContext(DbContextOptions options)
        : base(options) { }


    public DbSet<OutboxMessageEntity> OutboxMessages { get; set; }

    public DbSet<OutboxMessageEntityType> OutboxMessageTypes { get; set; }

    public DbSet<InboxMessageEntity> InboxMessages { get; set; }

    /// <summary>The outbox table layout of this context's model. EF caches one model per context type, so this must be a per-type constant.</summary>
    protected virtual OutboxStorageLayout StorageLayout => OutboxStorageLayout.SingleTable;

    /// <summary>Maps the outbox entities. A derived context that overrides this must call <c>base.OnModelCreating</c>;
    /// otherwise the outbox store fails at startup, because the model no longer maps the outbox tables.</summary>
    protected override void OnModelCreating(ModelBuilder modelBuilder) => modelBuilder.AddOutboxEntities(StorageLayout);

    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
    {
        // No automatic foreign-key indexes anywhere in the model, including a derived context's own entities.
        configurationBuilder.AddOutboxConventions();
    }
}

/// <summary>
/// Ready-made context for the split layout (<see cref="OutboxStorageLayout.Split"/>): outbox_message_records
/// (written once) and outbox_message_state (updated by dispatch). It owns the Migrations/Split set and outbox-split.sql.
/// </summary>
#pragma warning disable MA0053, ZA0901 // Open on purpose: derive from it to add your own entities (the protected constructor).
public class OutboxSplitDbContext : OutboxDbContext
#pragma warning restore MA0053, ZA0901
{
    public OutboxSplitDbContext(DbContextOptions<OutboxSplitDbContext> options)
        : base(options) { }

    protected OutboxSplitDbContext(DbContextOptions options)
        : base(options) { }

    protected override OutboxStorageLayout StorageLayout => OutboxStorageLayout.Split;
}
