using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Princz.Outbox.Test.TestContainers
{
    /// <summary>
    /// Implements <see cref="IDbContextFactory{TContext}"/> for testing purposes.
    /// </summary>
    public class TestDbContextFactory<TDbContext> : IDbContextFactory<TDbContext>
        where TDbContext : DbContext
    {
        public string ConnectionString { get; }
        private readonly QueryTrackingBehavior _queryTrackingBehavior;
        private readonly Type _implementation;

        /// <param name="implementation">The context type to create: <typeparamref name="TDbContext"/> or a subclass (the
        /// per-layout test contexts), with a public constructor taking its own <c>DbContextOptions&lt;T&gt;</c>.</param>
        public TestDbContextFactory(
            string connectionString = null,
            QueryTrackingBehavior queryTrackingBehavior = QueryTrackingBehavior.TrackAll,
            Type? implementation = null)
        {
            ConnectionString = connectionString;
            _queryTrackingBehavior = queryTrackingBehavior;
            _implementation = implementation ?? typeof(TDbContext);
        }

        public TDbContext CreateDbContext() => CreateDbContext(null);

        /// <summary>A context of the factory's type and connection, with <paramref name="configure"/> applied last (interceptors, ...).</summary>
        public TDbContext CreateDbContext(Action<DbContextOptionsBuilder>? configure)
        {
            // Adding the name of the DbContext type to the connection string, to simulate that different dbContexts can have different connection strings.
            // This is necessary to validate that TransactionScope works, because it works only with exactly matching connection strings.
            var dbContextTypeSpecificConnectionString = $"{ConnectionString};Application Name=UnitTest.{typeof(TDbContext).Name}";

            var type = _implementation;
            var optionsBuilder = ((DbContextOptionsBuilder)Activator.CreateInstance(typeof(DbContextOptionsBuilder<>).MakeGenericType(type))!)
                .UseNpgsql(dbContextTypeSpecificConnectionString)
                .UseQueryTrackingBehavior(_queryTrackingBehavior)
                .ConfigureWarnings(x => x.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
            configure?.Invoke(optionsBuilder);

            var dbContext = Activator.CreateInstance(type, optionsBuilder.Options);
            if (dbContext == null)
                throw new Exception($"Could not create {type.Name}.");

            return (TDbContext)dbContext;
        }
    }
}
