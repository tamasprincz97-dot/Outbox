using Princz.Outbox.Inbox;
using MassTransit;
using Microsoft.Extensions.DependencyInjection;
using StackExchange.Redis;
using Xunit;

namespace Princz.Outbox.Test.TestUtils.Redis
{
    public class InboxTestBase : IClassFixture<RedisInDockerFixture>
    {
        private readonly RedisInDockerFixture _redisInDockerFixture;
        private readonly ServiceProvider _serviceProvider;
        private readonly IConnectionMultiplexer _connectionMultiplexer;


        protected string RedisConnectionString => _redisInDockerFixture.RedisInDocker.ConnectionString;

        protected ServiceProvider ServiceProvider => _serviceProvider;



        public InboxTestBase(RedisInDockerFixture redisInDockerFixture)
        {
            _redisInDockerFixture = redisInDockerFixture;
            _connectionMultiplexer = ConnectionMultiplexer.Connect(RedisConnectionString);
            _serviceProvider = BuildServiceProvider();
        }


        private ServiceProvider BuildServiceProvider()
        {
            var serviceCollection = new ServiceCollection();

            serviceCollection.AddSingleton<IConnectionMultiplexer>(_connectionMultiplexer);
            serviceCollection.AddInboxServices(_connectionMultiplexer);

            // Second microservice config
            serviceCollection.AddMassTransitTestHarness(cfg =>
            {
                // TODO
            });

            return serviceCollection.BuildServiceProvider();
        }
    }
}
