using RedLockNet.SERedis;
using RedLockNet.SERedis.Configuration;
using StackExchange.Redis;

namespace Princz.Outbox.Inbox
{
    public static class RedLockFactoryHelper
    {
        /// <summary>
        /// Creates a <see cref="RedLockFactory"/> from the given Redis connection string.
        /// </summary>
        public static RedLockFactory CreateRedLockFactory(IConnectionMultiplexer connectionMultiplexer)
        {

            return RedLockFactory.Create([new RedLockMultiplexer(connectionMultiplexer)]);
        }
    }
}
