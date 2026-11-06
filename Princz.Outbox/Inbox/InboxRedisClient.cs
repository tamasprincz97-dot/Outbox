using Polly;
using Polly.Retry;
using StackExchange.Redis;
using System.Collections.Frozen;
using System.Net.Sockets;

namespace Princz.Outbox.Inbox
{
    public sealed class InboxRedisClient(IConnectionMultiplexer connectionMultiplexer) : IInboxRedisClient
    {
        private readonly IConnectionMultiplexer _connectionMultiplexer = connectionMultiplexer;

        /// <summary>
        /// Adds a string value to a Redis SET data structure
        /// </summary>
        /// <param name="key">Name of the Redis SET</param>
        /// <param name="value">Value to add</param>
        /// <returns>True if the value was not already in the set else false</returns>
        public ValueTask<bool> SetAddAsync(string key, string value, CancellationToken ct = default)
        {
            var database = _connectionMultiplexer.GetDatabase();
            return RedisResiliencePipeline.ExecuteAsync(
                static (state, _) => new ValueTask<bool>(state.db.SetAddAsync(state.key, state.value)),
                (db: database, key, value),
                ct);
        }

        /// <summary>
        /// Returns a value indicating whether the given string value can be found in the a Redis SET data structure
        /// </summary>
        /// <param name="key">Name of the Redis SET</param>
        /// <param name="value">Value to find</param>
        /// <returns>True if the value was found in the set else false</returns>
        public ValueTask<bool> SetContainsAsync(string key, string value, CancellationToken ct = default)
        {
            var database = _connectionMultiplexer.GetDatabase();
            return RedisResiliencePipeline.ExecuteAsync(
                static (state, _) => new ValueTask<bool>(state.db.SetContainsAsync(state.key, state.value)),
                (db: database, key, value),
                ct);
        }

        /// <summary>
        /// Removes a value from a Redis SET data structure
        /// </summary>
        /// <param name="key">Name of the Redis SET</param>
        /// <param name="value">Key to remove</param>
        /// <returns>True if the value was present in the set else false</returns>
        public ValueTask<bool> SetRemoveAsync(string key, string value, CancellationToken ct = default)
        {
            var database = _connectionMultiplexer.GetDatabase();
            // Static lambda + state tuple to avoid closures
            return RedisResiliencePipeline.ExecuteAsync(
                static (state, _) => new ValueTask<bool>(state.db.SetRemoveAsync(state.key, state.value)),
                (db: database, key, value),
                ct);
        }

        public static readonly FrozenSet<Type> RedisExceptions = new HashSet<Type>()
        {
            typeof(RedisConnectionException),
            typeof(SocketException),
            typeof(RedisTimeoutException),
        }.ToFrozenSet();

        public static readonly ResiliencePipeline RedisResiliencePipeline =
            new ResiliencePipelineBuilder()
                .AddRetry(new RetryStrategyOptions
                {
                    ShouldHandle = static args =>
                    {
                        if (args.Outcome.Exception is not { } exception)
                            return PredicateResult.False();

                        var exceptionType = exception.GetType();
                        return ValueTask.FromResult(
                            exceptionType == typeof(RedisConnectionException) ||
                            exceptionType == typeof(SocketException) ||
                            exceptionType == typeof(RedisTimeoutException));
                    },
                    BackoffType = DelayBackoffType.Exponential,
                    UseJitter = true,
                    Delay = TimeSpan.FromMilliseconds(100),
                    MaxRetryAttempts = 2,
                    Name = "redis-retry"
                }).Build();
    }
}
