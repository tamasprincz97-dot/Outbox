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

            TestDbInDocker = new();
            await TestDbInDocker.InitializeAsync();

            await CreateDatabaseAsync();
        }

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
            }
            await TestDataFactory.SeedOutboxMessageTypesAsync(TestDbInDocker.TestDbContextFactory);
        }
    }
}
