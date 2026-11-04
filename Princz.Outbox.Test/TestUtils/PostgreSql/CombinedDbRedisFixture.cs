using Princz.Outbox.Test.TestContainers;
using Princz.Outbox.Test.TestUtils;
using Testcontainers.Redis;
using Xunit;

namespace Princz.Outbox.Test.TestUtils.PostgreSql
{
    /// <summary>
    /// xUnit fixture that starts both PostgreSQL and Redis for inbox tests
    /// that require durable DB dedup AND the Redis fast-path.
    /// Acquires one semaphore slot for the pair (not two).
    /// </summary>
    public sealed class CombinedDbRedisFixture : IAsyncLifetime
    {
        public TestDbInDocker TestDb { get; private set; } = null!;
        public string RedisConnectionString { get; private set; } = null!;

        private RedisContainer _redisContainer = null!;
        private bool _semaphoreAcquired;

        public async Task InitializeAsync()
        {
            await ParallelTestHelper.ConcurrentDockerContainersSemaphore.WaitAsync();
            _semaphoreAcquired = true;

            _redisContainer = new RedisBuilder().WithImage("redis:7-alpine").Build();
            TestDb = new TestDbInDocker();

            await Task.WhenAll(
                _redisContainer.StartAsync(),
                TestDb.InitializeAsync()
            );

            RedisConnectionString = _redisContainer.GetConnectionString();

            using var dbContext = TestDb.TestDbContextFactory.CreateDbContext();
            await dbContext.Database.EnsureCreatedAsync();
            await TestDataFactory.SeedOutboxMessageTypesAsync(TestDb.TestDbContextFactory);
        }

        public async Task DisposeAsync()
        {
            await Task.WhenAll(
                _redisContainer?.DisposeAsync().AsTask() ?? Task.CompletedTask,
                TestDb?.DisposeAsync() ?? Task.CompletedTask
            );
            if (_semaphoreAcquired)
                ParallelTestHelper.ConcurrentDockerContainersSemaphore.Release();
        }
    }
}

