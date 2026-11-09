using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Metadata.Conventions;
using Microsoft.EntityFrameworkCore.Metadata.Conventions.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace Princz.Outbox.Outbox.Database
{
    /// <summary>
    /// Model-building convention helpers that keep the outbox/inbox schema identical regardless of
    /// whether a consumer derives from <see cref="OutboxDbContext"/> or brings their own
    /// <see cref="DbContext"/> via <see cref="ModelBuilderExtensions.AddOutboxEntities(ModelBuilder)"/>.
    /// </summary>
    public static class OutboxModelConventions
    {
        /// <summary>
        /// Applies the conventions required for the outbox schema. The outbox tables have no foreign keys,
        /// so this is a safety net: it suppresses any convention foreign-key index on the outbox entity
        /// (for example on <c>type_id</c>, should a consumer map a relationship to it), so the generated
        /// schema keeps only the library's indexes. The shipped contexts call it too, so contexts derived
        /// from them keep the foreign-key indexes of their own entities.
        /// <para>
        /// The suppression is scoped to the library's own <see cref="OutboxMessageEntity"/> ONLY: the
        /// <see cref="ForeignKeyIndexConvention"/> is <em>replaced</em> (not removed) with a subclass that
        /// skips index creation exclusively for that entity and otherwise defers to the stock behaviour.
        /// Every other entity in the model — including a bring-your-own-DbContext consumer's own tables —
        /// keeps its automatic foreign-key indexes. This makes the helper safe to call from a shared/BYO
        /// <see cref="DbContext"/> with no risk of silently dropping FK indexes across the rest of the model.
        /// </para>
        /// <para>
        /// A "bring-your-own-DbContext" consumer MUST call this from
        /// <see cref="DbContext.ConfigureConventions(ModelConfigurationBuilder)"/> in addition to calling
        /// <see cref="ModelBuilderExtensions.AddOutboxEntities(ModelBuilder)"/> from
        /// <see cref="DbContext.OnModelCreating(ModelBuilder)"/>. EF Core only allows the
        /// <see cref="ForeignKeyIndexConvention"/> to be replaced through <c>ConfigureConventions</c>; it
        /// cannot be suppressed from <c>OnModelCreating</c>/<c>AddOutboxEntities</c> alone because the
        /// convention re-adds (or refuses to drop) the index during model finalization.
        /// </para>
        /// </summary>
        /// <param name="configurationBuilder">The convention configuration builder.</param>
        /// <returns>The same <see cref="ModelConfigurationBuilder"/> instance for chaining.</returns>
        public static ModelConfigurationBuilder AddOutboxConventions(this ModelConfigurationBuilder configurationBuilder)
        {
            ArgumentNullException.ThrowIfNull(configurationBuilder);

            // Replace (do NOT remove) the FK-index convention so the suppression is scoped to the
            // outbox_messages.type_id FK only. Removing the convention model-wide would silently drop
            // the automatic FK indexes on every other entity in a shared / bring-your-own DbContext.
            configurationBuilder.Conventions.Replace<ForeignKeyIndexConvention>(
                sp => new OutboxAwareForeignKeyIndexConvention(
                    sp.GetRequiredService<ProviderConventionSetBuilderDependencies>()));

            return configurationBuilder;
        }

        /// <summary>
        /// A <see cref="ForeignKeyIndexConvention"/> that suppresses automatic foreign-key index creation
        /// for the library's own <see cref="OutboxMessageEntity"/> (the <c>outbox_messages.type_id</c> FK)
        /// while leaving every other entity's foreign-key indexes intact.
        /// </summary>
        internal sealed class OutboxAwareForeignKeyIndexConvention : ForeignKeyIndexConvention
        {
            public OutboxAwareForeignKeyIndexConvention(ProviderConventionSetBuilderDependencies dependencies)
                : base(dependencies)
            {
            }

            protected override IConventionIndex? CreateIndex(
                IReadOnlyList<IConventionProperty> properties,
                bool unique,
                IConventionEntityTypeBuilder entityTypeBuilder)
            {
                // Suppress the automatic FK index ONLY for the outbox_messages entity. All other entities
                // (including a BYO consumer's own tables) keep their normal FK indexes.
                if (entityTypeBuilder.Metadata.ClrType == typeof(OutboxMessageEntity))
                {
                    return null;
                }

                return base.CreateIndex(properties, unique, entityTypeBuilder);
            }
        }
    }
}
