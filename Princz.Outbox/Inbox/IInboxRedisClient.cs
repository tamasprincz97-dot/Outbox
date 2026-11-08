namespace Princz.Outbox.Inbox
{
    [Obsolete("The Redis inbox layer adds no guarantee over the database transaction and is removed in 2.0.")]
    public interface IInboxRedisClient
    {
        ValueTask<bool> SetAddAsync(string key, string value, CancellationToken ct = default);
        ValueTask<bool> SetContainsAsync(string key, string value, CancellationToken ct = default);
        ValueTask<bool> SetRemoveAsync(string key, string value, CancellationToken ct = default);
    }
}
