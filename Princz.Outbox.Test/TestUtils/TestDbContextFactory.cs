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

        public TestDbContextFactory(
            string connectionString = null,
            QueryTrackingBehavior queryTrackingBehavior = QueryTrackingBehavior.TrackAll)
        {
            ConnectionString = connectionString;
            _queryTrackingBehavior = queryTrackingBehavior;
        }

        public TDbContext CreateDbContext()
        {
            // Adding the name of the DbContext type to the connection string, to simulate that different dbContexts can have different connection strings.
            // This is necessary to validate that TransactionScope works, because it works only with exactly matching connection strings.
            var dbContextTypeSpecificConnectionString = $"{ConnectionString};Application Name=UnitTest.{typeof(TDbContext).Name}";

            var optionsBuilder = new DbContextOptionsBuilder<TDbContext>()
                .UseNpgsql(dbContextTypeSpecificConnectionString)
                .UseQueryTrackingBehavior(_queryTrackingBehavior)
                .ConfigureWarnings(x => x.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));

            var type = typeof(TDbContext);

            var dbContext = Activator.CreateInstance(type, optionsBuilder.Options);
            if (dbContext == null)
                throw new Exception($"Could not create {type.Name}.");

            return (TDbContext)dbContext;
        }
    }
}
