using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Npgsql.EntityFrameworkCore.PostgreSQL.Infrastructure;
using Princz.Outbox.Persistence.EFCore;
using Princz.Outbox.Test.TestUtils;

namespace Princz.Outbox.Test;

/// <summary>
/// <c>UseNpgsql</c> of the tests: it also gives an <see cref="OutboxDbContext"/> the schema of the run. Being in the tests' own
/// namespace, it wins over the provider's method in every test, so no test has to remember the schema. The tests of the schema
/// setting itself call the provider's method by its class name.
/// </summary>
public static class TestSchemaOptions
{
    public static DbContextOptionsBuilder UseNpgsql(this DbContextOptionsBuilder builder, Action<NpgsqlDbContextOptionsBuilder>? npgsql = null) =>
        InTestSchema(NpgsqlDbContextOptionsBuilderExtensions.UseNpgsql(builder, npgsql));

    public static DbContextOptionsBuilder UseNpgsql(this DbContextOptionsBuilder builder, string? connectionString, Action<NpgsqlDbContextOptionsBuilder>? npgsql = null) =>
        InTestSchema(NpgsqlDbContextOptionsBuilderExtensions.UseNpgsql(builder, connectionString, npgsql));

    public static DbContextOptionsBuilder UseNpgsql(this DbContextOptionsBuilder builder, DbConnection connection, Action<NpgsqlDbContextOptionsBuilder>? npgsql = null) =>
        InTestSchema(NpgsqlDbContextOptionsBuilderExtensions.UseNpgsql(builder, connection, npgsql));

    public static DbContextOptionsBuilder<T> UseNpgsql<T>(this DbContextOptionsBuilder<T> builder, Action<NpgsqlDbContextOptionsBuilder>? npgsql = null) where T : DbContext =>
        (DbContextOptionsBuilder<T>)UseNpgsql((DbContextOptionsBuilder)builder, npgsql);

    public static DbContextOptionsBuilder<T> UseNpgsql<T>(this DbContextOptionsBuilder<T> builder, string? connectionString, Action<NpgsqlDbContextOptionsBuilder>? npgsql = null) where T : DbContext =>
        (DbContextOptionsBuilder<T>)UseNpgsql((DbContextOptionsBuilder)builder, connectionString, npgsql);

    public static DbContextOptionsBuilder<T> UseNpgsql<T>(this DbContextOptionsBuilder<T> builder, DbConnection connection, Action<NpgsqlDbContextOptionsBuilder>? npgsql = null) where T : DbContext =>
        (DbContextOptionsBuilder<T>)UseNpgsql((DbContextOptionsBuilder)builder, connection, npgsql);

    // Other contexts have no library tables, or name the schema in AddOutboxEntities.
    private static DbContextOptionsBuilder InTestSchema(DbContextOptionsBuilder builder) =>
        builder.Options.ContextType.IsAssignableTo(typeof(OutboxDbContext)) ? builder.UseOutboxSchema(TestSchema.Current) : builder;
}
