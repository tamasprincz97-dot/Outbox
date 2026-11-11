using Princz.Outbox.Inbox;
using Microsoft.EntityFrameworkCore;

namespace Princz.Outbox.Outbox.Database
{
    /// <summary>
    /// Model-building helpers that let any <see cref="DbContext"/> map the outbox/inbox tables
    /// without deriving from <see cref="OutboxDbContext"/>.
    /// </summary>
    public static class ModelBuilderExtensions
    {
        /// <summary>
        /// Applies the outbox and inbox entity configurations (outbox_messages, outbox_message_types,
        /// inbox_messages — all in the <c>outbox</c> schema) to the model. Call this from a consumer's
        /// <see cref="DbContext.OnModelCreating(ModelBuilder)"/> when the context implements
        /// <see cref="IOutboxDbContext"/> directly instead of deriving from <see cref="OutboxDbContext"/>.
        /// </summary>
        /// <param name="modelBuilder">The model builder.</param>
        /// <param name="layout">
        /// The outbox table layout. EF caches one model per context type, so pass a per-type constant. The store, writer and
        /// retention that <c>AddOutboxServices</c> builds read the layout from this model.
        /// </param>
        /// <returns>The same <see cref="ModelBuilder"/> instance for chaining.</returns>
        public static ModelBuilder AddOutboxEntities(this ModelBuilder modelBuilder,
            Storage.OutboxStorageLayout layout = Storage.OutboxStorageLayout.SingleTable)
        {
            ArgumentNullException.ThrowIfNull(modelBuilder);

            modelBuilder.ApplyConfiguration(new OutboxMessageConfiguration(layout));
            modelBuilder.ApplyConfiguration(new OutboxMessageEntityTypeConfiguration());
            modelBuilder.ApplyConfiguration(new InboxMessageConfiguration());

            return modelBuilder;
        }
    }
}
