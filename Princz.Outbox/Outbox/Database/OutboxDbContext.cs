using Princz.Outbox.Inbox;
using Microsoft.EntityFrameworkCore;

namespace Princz.Outbox.Outbox.Database
{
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

        public DbSet<InboxMessageEntity> InboxMessages { get; set; } = null!;

        /// <summary>The outbox table layout of this context's model. EF caches one model per context type, so this must be a per-type constant.</summary>
        protected virtual Storage.OutboxStorageLayout StorageLayout => Storage.OutboxStorageLayout.SingleTable;

        /// <summary>Maps the outbox entities. A derived context that overrides this must call <c>base.OnModelCreating</c>;
        /// otherwise the outbox store fails at startup, because the model no longer maps the outbox tables.</summary>
        protected override void OnModelCreating(ModelBuilder modelBuilder) => modelBuilder.AddOutboxEntities(StorageLayout);

        protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
        {
            // Scoped to the outbox entity: a context derived from this one keeps the foreign-key indexes of its own entities.
            configurationBuilder.AddOutboxConventions();
        }
    }

    /// <summary>
    /// Ready-made context for the split layout (<see cref="Storage.OutboxStorageLayout.Split"/>): outbox_message_records
    /// (written once) and outbox_message_state (updated by dispatch). It owns the Migrations/Split set and outbox-split.sql.
    /// </summary>
    public class OutboxSplitDbContext : OutboxDbContext
    {
        public OutboxSplitDbContext(DbContextOptions<OutboxSplitDbContext> options)
            : base(options) { }

        protected OutboxSplitDbContext(DbContextOptions options)
            : base(options) { }

        protected override Storage.OutboxStorageLayout StorageLayout => Storage.OutboxStorageLayout.Split;
    }
}
