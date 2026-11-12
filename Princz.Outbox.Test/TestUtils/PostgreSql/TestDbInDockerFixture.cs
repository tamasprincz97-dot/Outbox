using Microsoft.EntityFrameworkCore;
using Princz.Outbox.Test.TestContainers;
using Princz.Outbox.Test.TestUtils;
using Xunit;

namespace Princz.Outbox.Test.TestUtils.PostgreSql
{
    public class TestDbInDockerFixture : IAsyncLifetime
    {
        public TestDbInDocker TestDbInDocker { get; set; } = null!;

        public async Task InitializeAsync()
        {
            await ParallelTestHelper.ConcurrentDockerContainersSemaphore.WaitAsync();

            TestDbInDocker = new(Configure);
            await TestDbInDocker.InitializeAsync();

            await CreateDatabaseAsync();
        }

        /// <summary>Server settings a derived fixture needs, such as wal_level.</summary>
        protected virtual Testcontainers.PostgreSql.PostgreSqlBuilder Configure(Testcontainers.PostgreSql.PostgreSqlBuilder builder) => builder;

        public async Task DisposeAsync()
        {
            await TestDbInDocker.DisposeAsync();

            ParallelTestHelper.ConcurrentDockerContainersSemaphore.Release();
        }

        private async Task CreateDatabaseAsync()
        {
            using (var dbContext = TestDbInDocker.TestDbContextFactory.CreateDbContext())
            {
                await dbContext.Database.EnsureCreatedAsync();
                // What EnsureCreated cannot make (functions, fillfactor; under Split the fresh index, no linking FK).
                await dbContext.Database.ExecuteSqlRawAsync(
                    Princz.Outbox.Persistence.Npgsql.OutboxSchema.PostCreateSql(Princz.Outbox.Persistence.EFCore.OutboxModelLayout.Of(dbContext.Model)));
            }
            await TestDataFactory.SeedOutboxMessageTypesAsync(TestDbInDocker.TestDbContextFactory);
        }
    }
}
