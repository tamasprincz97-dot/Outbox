namespace Princz.Outbox.Inbox
{
    public interface IInboxRedisClient
    {
        ValueTask<bool> SetAddAsync(string key, string value, CancellationToken ct = default);
        ValueTask<bool> SetContainsAsync(string key, string value, CancellationToken ct = default);
        ValueTask<bool> SetRemoveAsync(string key, string value, CancellationToken ct = default);
    }
}
