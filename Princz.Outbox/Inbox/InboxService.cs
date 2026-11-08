using RedLockNet;

namespace Princz.Outbox.Inbox
{
    [Obsolete("The Redis inbox layer adds no guarantee over the database transaction and is removed in 2.0.")]
    public sealed class InboxService : IInboxService
    {
        // All locks have an expiration in case the client crashes while holding it
        private static readonly TimeSpan expiry = TimeSpan.FromMinutes(2);

        // Maximum time that we spend trying to acquire the lock.
        // Short by design: if Redis is slow or unavailable we fail fast and let DB dedup
        // handle correctness rather than blocking the consumer for 30 seconds.
        private static readonly TimeSpan wait = TimeSpan.FromSeconds(2);

        // Trying to acquire lock every second
        private static readonly TimeSpan retry = TimeSpan.FromSeconds(1);

        private readonly IDistributedLockFactory _distributedLockFactory;
        private readonly IInboxRedisClient _redisClient;

        public InboxService(IDistributedLockFactory distributedLockFactory, IInboxRedisClient redisClient)
        {
            _redisClient = redisClient;
            _distributedLockFactory = distributedLockFactory;
        }

        public Task<IRedLock> LockMessageForProcessing(string messageId)
            => _distributedLockFactory.CreateLockAsync(messageId, expiry, wait, retry);

        public ValueTask<bool> IsMessageAlreadyProcessed(string type, string messageId, CancellationToken ct = default)
            => _redisClient.SetContainsAsync(type, messageId, ct);

        public ValueTask<bool> MarkMessageAsProcessed(string type, string messageId, CancellationToken ct = default)
            => _redisClient.SetAddAsync(type, messageId, ct);
    }
}
