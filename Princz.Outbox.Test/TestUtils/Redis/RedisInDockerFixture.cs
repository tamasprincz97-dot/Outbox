using Princz.Outbox.Test.TestContainers;
using Xunit;

namespace Princz.Outbox.Test.TestUtils.Redis
{
    public class RedisInDockerFixture : IAsyncLifetime
    {
        public RedisInDocker RedisInDocker { get; set; } = null!;

        public async Task InitializeAsync()
        {
            await ParallelTestHelper.ConcurrentDockerContainersSemaphore.WaitAsync();

            RedisInDocker = new();
            await RedisInDocker.InitializeAsync();
        }

        public Task DisposeAsync()
        {
            ParallelTestHelper.ConcurrentDockerContainersSemaphore.Release();
            return Task.CompletedTask;
        }
    }
}
