using Microsoft.EntityFrameworkCore;
using Princz.Outbox.Persistence.Npgsql;

namespace Princz.Outbox.Persistence.EFCore;

/// <summary>
/// Model-building helpers that let any <see cref="DbContext"/> map the outbox/inbox tables
/// without deriving from <see cref="OutboxDbContext"/>.
/// </summary>
public static class ModelBuilderExtensions
{
    /// <summary>
    /// Applies the outbox and inbox entity configurations (outbox_messages, outbox_message_types,
    /// inbox_messages, all in <paramref name="schema"/>) to the model. Call this from a consumer's
    /// <see cref="DbContext.OnModelCreating(ModelBuilder)"/> when the context implements
    /// <see cref="IOutboxDbContext"/> directly instead of deriving from <see cref="OutboxDbContext"/>.
    /// </summary>
    /// <param name="modelBuilder">The model builder.</param>
    /// <param name="layout">
    /// The outbox table layout. EF caches one model per context type, so pass a per-type constant. The store, writer and
    /// retention that <c>AddOutboxServices</c> builds read the layout from this model.
    /// </param>
    /// <param name="schema">
    /// The schema of every library table of this service, a per-type constant too; <c>AddOutboxSchema</c> has the rules. Everything
    /// that uses this context reads it from the model. The migrations of the context create the tables there; its
    /// migration for <see cref="OutboxSchema.PostCreateSql"/> must pass the same name.
    /// </param>
    /// <returns>The same <see cref="ModelBuilder"/> instance for chaining.</returns>
    public static ModelBuilder AddOutboxEntities(this ModelBuilder modelBuilder,
        OutboxStorageLayout layout = OutboxStorageLayout.SingleTable, string schema = "outbox")
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);

        modelBuilder.ApplyConfiguration(new OutboxMessageConfiguration(layout, schema));
        modelBuilder.ApplyConfiguration(new OutboxMessageEntityTypeConfiguration(schema));
        modelBuilder.ApplyConfiguration(new InboxMessageConfiguration(schema));

        return modelBuilder;
    }
}
