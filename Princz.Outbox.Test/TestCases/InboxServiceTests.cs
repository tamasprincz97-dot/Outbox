using Princz.Outbox.Inbox;
using Princz.Outbox.Test.TestUtils.Redis;
using Microsoft.Extensions.DependencyInjection;
using RedLockNet;
using Xunit;

namespace Princz.Outbox.Test.TestCases
{
    public class InboxServiceTests : InboxTestBase
    {
        public InboxServiceTests(RedisInDockerFixture redisInDockerFixture) : base(redisInDockerFixture)
        {
        }

        [Fact]
        public void ServiceProvider_ResolvingServices_ShouldWork()
        {
            var redisClient = ServiceProvider.GetRequiredService<IInboxRedisClient>();
            Assert.NotNull(redisClient);

            var inboxService = ServiceProvider.GetRequiredService<IInboxService>();
            Assert.NotNull(inboxService);

            var distributedLockService = ServiceProvider.GetRequiredService<IDistributedLockFactory>();
            Assert.NotNull(distributedLockService);
        }

        [Fact]
        public async Task RedisClient_SetAdd_ShouldWork()
        {
            var redisClient = ServiceProvider.GetRequiredService<IInboxRedisClient>();
            Assert.NotNull(redisClient);

            var key = Random.Shared.Next(1000, 999999).ToString();
            var guid = Guid.NewGuid().ToString();

            var result = await redisClient.SetAddAsync(key, guid);
            Assert.True(result);

            var result2 = await redisClient.SetAddAsync(key, guid);
            Assert.False(result2);

            var result3 = await redisClient.SetContainsAsync(key, guid);
            Assert.True(result3);
        }

        [Fact]
        public async Task RedisClient_SetContains_ShouldWork()
        {
            var redisClient = ServiceProvider.GetRequiredService<IInboxRedisClient>();
            Assert.NotNull(redisClient);

            var key = Random.Shared.Next(1000, 999999).ToString();
            var guid = Guid.NewGuid().ToString();

            var result = await redisClient.SetContainsAsync(key, guid);
            Assert.False(result);

            var result2 = await redisClient.SetAddAsync(key, guid);
            Assert.True(result2);

            var result3 = await redisClient.SetContainsAsync(key, guid);
            Assert.True(result3);
        }

        [Fact]
        public async Task RedisClient_SetRemove_ShouldWork()
        {
            var redisClient = ServiceProvider.GetRequiredService<IInboxRedisClient>();
            Assert.NotNull(redisClient);

            var key = Random.Shared.Next(1000, 999999).ToString();
            var guid = Guid.NewGuid().ToString();

            var result = await redisClient.SetContainsAsync(key, guid);
            Assert.False(result);

            var result2 = await redisClient.SetAddAsync(key, guid);
            Assert.True(result2);

            var result3 = await redisClient.SetContainsAsync(key, guid);
            Assert.True(result3);

            var result4 = await redisClient.SetRemoveAsync(key, guid);
            Assert.True(result4);

            var result5 = await redisClient.SetContainsAsync(key, guid);
            Assert.False(result5);
        }
    }
}