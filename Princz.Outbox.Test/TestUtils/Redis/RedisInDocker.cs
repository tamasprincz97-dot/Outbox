using Testcontainers.Redis;
using Xunit;

namespace Princz.Outbox.Test.TestUtils.Redis
{
    public class RedisInDocker : IAsyncLifetime
    {
        private readonly RedisContainer _redisContainer;
        public string ConnectionString => _redisContainer.GetConnectionString();

        public RedisInDocker()
        {
            _redisContainer = new RedisBuilder().WithImage("redis:7-alpine").Build();
        }

        public async Task InitializeAsync()
        {
            await _redisContainer.StartAsync();
        }

        public async Task DisposeAsync()
        {
            await _redisContainer.DisposeAsync();
        }
    }
}

