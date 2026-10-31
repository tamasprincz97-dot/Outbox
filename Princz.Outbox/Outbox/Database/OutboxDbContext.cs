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

        protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
        {
            // Suppress the automatic index on outbox_messages.type_id. This is the same suppression a
            // bring-your-own-DbContext consumer applies, so both produce an identical schema.
            configurationBuilder.AddOutboxConventions();
        }
    }
}
