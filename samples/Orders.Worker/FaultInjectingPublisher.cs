using Princz.Outbox;
using Samples.Contracts;

namespace Samples.Orders.Worker;

/// <summary>
/// A custom <see cref="IOutboxBatchPublisher"/> that wraps the real one, so the sample can show what the dispatcher does
/// with each <see cref="OutboxPublishResult"/> without breaking the broker. It decides by the order's customer name:
/// <list type="bullet">
/// <item><c>poison*</c>: <see cref="OutboxPublishResult.Rejected"/>, dead-lettered at once (no retry). Replay it with
/// <c>POST /admin/outbox/dead-letters/{id}/replay</c>; the rule rejects each message once per process, so the replayed
/// row is published normally.</item>
/// <item><c>flaky*</c>: <see cref="OutboxPublishResult.Failed"/> with a <c>RetryAfter</c> for the first two attempts, then
/// published. A failure spends an attempt; <c>RetryAfter</c> replaces the configured delay.</item>
/// </list>
/// Every other message goes to the inner publisher unchanged. A publisher reports outcomes and throws only for bugs and
/// cancellation. ponytail: decided by deserializing each OrderPlaced, fine for a sample, a real publisher never decodes.
/// </summary>
public sealed class FaultInjectingPublisher(IOutboxBatchPublisher inner, IOutboxSerializer serializer, ILogger<FaultInjectingPublisher> logger)
    : IOutboxBatchPublisher, IAsyncDisposable
{
    private readonly HashSet<Guid> _replayed = [];

    public async ValueTask<OutboxPublishResult> PublishAsync(OutboxStoredMessage message, CancellationToken ct = default) =>
        Fault(message) ?? await inner.PublishAsync(message, ct);

    public async ValueTask<OutboxPublishResult> PublishAloneAsync(OutboxStoredMessage message, CancellationToken ct = default) =>
        Fault(message) ?? await inner.PublishAloneAsync(message, ct);

    public async ValueTask PublishBatchAsync(IReadOnlyList<OutboxStoredMessage> messages, Memory<OutboxPublishResult> results,
        int maxInFlight, CancellationToken ct = default)
    {
        // Answer the faulted messages here and hand the rest to the inner batch path, then put the results back in order.
        var passed = new List<OutboxStoredMessage>(messages.Count);
        var positions = new List<int>(messages.Count);
        for (int i = 0; i < messages.Count; i++)
        {
            if (Fault(messages[i]) is { } fault) results.Span[i] = fault;
            else { passed.Add(messages[i]); positions.Add(i); }
        }
        if (passed.Count == 0) return;
        var innerResults = new OutboxPublishResult[passed.Count];
        await inner.PublishBatchAsync(passed, innerResults, maxInFlight, ct);
        for (int i = 0; i < passed.Count; i++) results.Span[positions[i]] = innerResults[i];
    }

    private OutboxPublishResult? Fault(OutboxStoredMessage message)
    {
        if (message.TypeId != OrderPlaced.TypeId) return null;
        var customer = ((OrderPlaced)serializer.DeserializeMemory(message.Content, typeof(OrderPlaced), message.Format, message.Encoding)!).Customer;
        if (customer.StartsWith("poison", StringComparison.Ordinal))
        {
            // Rejected once already: an operator replayed it, so let it through. ponytail: forgets on restart.
            lock (_replayed)
                if (!_replayed.Add(message.Id)) return null;
            logger.LogWarning("Rejecting {MessageId} for {Customer}: it goes to the dead letters", message.Id, customer);
            return OutboxPublishResult.Rejected($"customer {customer} is on the sample's reject list");
        }
        if (customer.StartsWith("flaky", StringComparison.Ordinal) && message.RetryCount < 2)
        {
            logger.LogWarning("Failing {MessageId} for {Customer}, attempt {Attempt}", message.Id, customer, message.RetryCount + 1);
            return OutboxPublishResult.Failed("the sample's flaky rule", retryAfter: TimeSpan.FromSeconds(1));
        }
        return null;
    }

    public ValueTask DisposeAsync() => inner is IAsyncDisposable disposable ? disposable.DisposeAsync() : ValueTask.CompletedTask;
}
