using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Conventions;

namespace Princz.Outbox.Persistence.EFCore
{
    /// <summary>
    /// Model-building convention helpers that keep the outbox/inbox schema identical regardless of
    /// whether a consumer derives from <see cref="OutboxDbContext"/> or brings their own
    /// <see cref="DbContext"/> via <see cref="ModelBuilderExtensions.AddOutboxEntities(ModelBuilder)"/>.
    /// </summary>
    public static class OutboxModelConventions
    {
        /// <summary>
        /// Applies the conventions the outbox schema needs: EF Core's <see cref="ForeignKeyIndexConvention"/> is removed
        /// for the WHOLE model, so no foreign key gets an automatic index. This is deliberate and covers a consumer's own
        /// entities in a derived or bring-your-own context too: index a foreign key explicitly (<c>HasIndex</c>) when
        /// joins or cascading deletes on it need one.
        /// <para>
        /// A bring-your-own-DbContext consumer must call this from
        /// <see cref="DbContext.ConfigureConventions(ModelConfigurationBuilder)"/> in addition to calling
        /// <see cref="ModelBuilderExtensions.AddOutboxEntities(ModelBuilder)"/> from
        /// <see cref="DbContext.OnModelCreating(ModelBuilder)"/>. EF Core only lets conventions change through
        /// <c>ConfigureConventions</c>.
        /// </para>
        /// </summary>
        /// <param name="configurationBuilder">The convention configuration builder.</param>
        /// <returns>The same <see cref="ModelConfigurationBuilder"/> instance for chaining.</returns>
        public static ModelConfigurationBuilder AddOutboxConventions(this ModelConfigurationBuilder configurationBuilder)
        {
            ArgumentNullException.ThrowIfNull(configurationBuilder);
            configurationBuilder.Conventions.Remove<ForeignKeyIndexConvention>();
            return configurationBuilder;
        }
    }
}
