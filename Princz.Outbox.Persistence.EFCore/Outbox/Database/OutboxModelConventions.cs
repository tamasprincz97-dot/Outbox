using Microsoft.EntityFrameworkCore;

namespace Princz.Outbox.Persistence.EFCore;

/// <summary>
/// Model-building convention helpers that keep the outbox/inbox schema identical regardless of
/// whether a consumer derives from <see cref="OutboxDbContext"/> or brings their own
/// <see cref="DbContext"/> via <see cref="ModelBuilderExtensions.AddOutboxEntities"/>.
/// </summary>
public static class OutboxModelConventions
{
    /// <summary>
    /// Applies the conventions of <see cref="OutboxDbContext"/>. There are none at present, so the call changes nothing and is
    /// optional: the outbox and inbox tables mapped by <see cref="ModelBuilderExtensions.AddOutboxEntities(ModelBuilder)"/> need
    /// none, and the application's own entities keep EF Core's, its automatic foreign key indexes included. Earlier versions
    /// removed those indexes from the whole model (docs/guide.md, "Indexes on your own foreign keys").
    /// </summary>
    /// <param name="configurationBuilder">The convention configuration builder.</param>
    /// <returns>The same <see cref="ModelConfigurationBuilder"/> instance for chaining.</returns>
    public static ModelConfigurationBuilder AddOutboxConventions(this ModelConfigurationBuilder configurationBuilder)
    {
        ArgumentNullException.ThrowIfNull(configurationBuilder);
        return configurationBuilder;
    }
}
