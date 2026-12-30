using CommunityToolkit.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Microsoft.Extensions.DependencyInjection;
// The options types of the provider are internal API.
#pragma warning disable EF1001
using Npgsql.EntityFrameworkCore.PostgreSQL.Infrastructure.Internal;
using Npgsql.EntityFrameworkCore.PostgreSQL.Migrations;
using Princz.Outbox.Persistence.Npgsql;

namespace Princz.Outbox.Persistence.EFCore;

/// <summary>The schema of the library's tables for the ready-made contexts.</summary>
public static class OutboxSchemaOptionsBuilderExtensions
{
    /// <summary>
    /// Puts every library table of an <see cref="OutboxDbContext"/>, an <see cref="OutboxSplitDbContext"/> or a context derived from
    /// one in <paramref name="schema"/>, so that several services can share a database. Call it after <c>UseNpgsql</c>. The store,
    /// the writers, the inbox and the cleanup read the schema from the model. A context that calls <c>AddOutboxEntities</c>
    /// itself passes the schema there instead.
    /// </summary>
    /// <remarks>
    /// <para>For the two ready-made contexts themselves the migrations of the package create the tables in this schema, and their
    /// history is in <c>__EFMigrationsHistory</c> in the same schema, unless <c>MigrationsHistoryTable</c> named another schema.
    /// <c>HasPendingModelChanges</c> is always true for them then: the snapshot of the package has the default schema.
    /// A derived context has migrations of its own: add one after this call, as for every change of its model. Its history table
    /// stays where it is.</para>
    /// <para>It replaces services of EF Core, so EF Core refuses it together with <c>UseInternalServiceProvider</c>. The setting moves
    /// no table and no row.</para>
    /// </remarks>
    /// <param name="builder">The options of the context.</param>
    /// <param name="schema">A name that <c>AddOutboxSchema</c> accepts. <c>outbox</c>, the default, changes nothing.</param>
    /// <exception cref="ArgumentException"><paramref name="schema"/> cannot be the schema of the library's tables.</exception>
    /// <exception cref="InvalidOperationException"><c>UseNpgsql</c> was not called before, or the options already have another schema.</exception>
    public static DbContextOptionsBuilder UseOutboxSchema(this DbContextOptionsBuilder builder, string schema)
    {
        ArgumentNullException.ThrowIfNull(builder);
        OutboxSchemaName.Validate(schema);
        var known = builder.Options.FindExtension<OutboxSchemaOptionsExtension>()?.Schema;
        if (known == schema || (known is null && schema == OutboxSchemaName.Default)) return builder;
        if (known is not null)
            ThrowHelper.ThrowInvalidOperationException($"These options already use the schema {known} for the library's tables, so they cannot use {schema} too.");
        var npgsql = builder.Options.FindExtension<NpgsqlOptionsExtension>()
            ?? ThrowHelper.ThrowInvalidOperationException<NpgsqlOptionsExtension>("Call UseNpgsql before UseOutboxSchema.");

        var infrastructure = (IDbContextOptionsBuilderInfrastructure)builder;
        infrastructure.AddOrUpdateExtension(new OutboxSchemaOptionsExtension(schema));
        builder.ReplaceService<IModelCacheKeyFactory, OutboxModelCacheKeyFactory>();
        if (!OutboxSchemaOptionsExtension.IsReadyMade(builder.Options.ContextType)) return builder;

        // Only these contexts run the migrations of the package, which are written for the default schema.
        if (npgsql.MigrationsHistoryTableSchema is null)
            infrastructure.AddOrUpdateExtension((NpgsqlOptionsExtension)npgsql.WithMigrationsHistoryTableSchema(schema));
        return builder.ReplaceService<IMigrationsSqlGenerator, OutboxMigrationsSqlGenerator>()
            // The snapshot of the package has the default schema, which is no pending change.
            .ConfigureWarnings(static w => w.Ignore(RelationalEventId.PendingModelChangesWarning));
    }

    /// <inheritdoc cref="UseOutboxSchema(DbContextOptionsBuilder, string)"/>
    public static DbContextOptionsBuilder<TContext> UseOutboxSchema<TContext>(this DbContextOptionsBuilder<TContext> builder, string schema)
        where TContext : DbContext =>
        (DbContextOptionsBuilder<TContext>)UseOutboxSchema((DbContextOptionsBuilder)builder, schema);
}

/// <summary>Holds the value of <c>UseOutboxSchema</c>; <see cref="OutboxModelCacheKeyFactory"/> gives each value a model of its own.</summary>
internal sealed class OutboxSchemaOptionsExtension(string schema) : IDbContextOptionsExtension
{
    internal string Schema { get; } = schema;

    public DbContextOptionsExtensionInfo Info => field ??= new ExtensionInfo(this);

    public void ApplyServices(IServiceCollection services) { }

    public void Validate(IDbContextOptions options) { }

    /// <summary>The value of <c>UseOutboxSchema</c> in the options of <paramref name="context"/>, or null.</summary>
    internal static string? SchemaOf(DbContext context) =>
        context.GetService<IDbContextOptions>().FindExtension<OutboxSchemaOptionsExtension>()?.Schema;

    internal static bool IsReadyMade(Type context) => context == typeof(OutboxDbContext) || context == typeof(OutboxSplitDbContext);

    private sealed class ExtensionInfo(OutboxSchemaOptionsExtension extension) : DbContextOptionsExtensionInfo(extension)
    {
        public override bool IsDatabaseProvider => false;
        public override string LogFragment => $"OutboxSchema={extension.Schema} ";
        // No service depends on the value, so every schema shares EF's internal service provider.
        public override int GetServiceProviderHashCode() => 0;
        public override bool ShouldUseSameServiceProvider(DbContextOptionsExtensionInfo other) => other is ExtensionInfo;
        public override void PopulateDebugInfo(IDictionary<string, string> debugInfo) => debugInfo["Outbox:Schema"] = extension.Schema;
    }
}

/// <summary>EF caches one model for each context type; with this key, one for each schema of it.</summary>
internal sealed class OutboxModelCacheKeyFactory(ModelCacheKeyFactoryDependencies dependencies) : ModelCacheKeyFactory(dependencies)
{
    public override object Create(DbContext context, bool designTime) => context is OutboxDbContext
        ? (base.Create(context, designTime), OutboxSchemaOptionsExtension.SchemaOf(context))
        : ThrowHelper.ThrowInvalidOperationException<object>($"UseOutboxSchema works on a context derived from {nameof(OutboxDbContext)}. "
            + $"{context.GetType().Name} is none: pass the schema to modelBuilder.AddOutboxEntities(layout, schema) in its OnModelCreating instead.");
}

/// <summary>Runs the migrations of the package, written for the default schema, in the schema of <c>UseOutboxSchema</c>.</summary>
internal sealed class OutboxMigrationsSqlGenerator(MigrationsSqlGeneratorDependencies dependencies, INpgsqlSingletonOptions options)
    : NpgsqlMigrationsSqlGenerator(dependencies, options)
{
    public override IReadOnlyList<MigrationCommand> Generate(IReadOnlyList<MigrationOperation> operations, IModel? model = null,
        MigrationsSqlGenerationOptions options = MigrationsSqlGenerationOptions.Default)
    {
        // The migrations of any other context are the application's, and they name their schema themselves.
        var context = Dependencies.CurrentContext.Context;
        if (OutboxSchemaOptionsExtension.IsReadyMade(context.GetType()) && OutboxSchemaOptionsExtension.SchemaOf(context) is { } schema)
        {
            foreach (var operation in operations) MoveTo(schema, operation);
        }
        return base.Generate(operations, model, options);
    }

    // In place: EF builds the operations anew for each run, and a second pass changes nothing.
    private static void MoveTo(string schema, MigrationOperation operation)
    {
        if (operation is SqlOperation sql) sql.Sql = OutboxSchemaName.In(sql.Sql, schema);
        if (operation is EnsureSchemaOperation { Name: OutboxSchemaName.Default } ensure) ensure.Name = schema;
        // Every operation names a schema in Schema, NewSchema or PrincipalSchema, and CREATE TABLE holds more operations.
        foreach (var property in operation.GetType().GetProperties())
        {
            if (property.GetIndexParameters().Length > 0) continue;
            switch (property.GetValue(operation))
            {
                case OutboxSchemaName.Default when property.CanWrite && property.Name.EndsWith("Schema", StringComparison.Ordinal):
                    property.SetValue(operation, schema);
                    break;
                case MigrationOperation nested:
                    MoveTo(schema, nested);
                    break;
                case IEnumerable<MigrationOperation> nested:
                    foreach (var item in nested) MoveTo(schema, item);
                    break;
            }
        }
    }
}
