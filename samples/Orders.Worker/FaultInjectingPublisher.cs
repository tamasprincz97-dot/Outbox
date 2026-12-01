using System.Text.Json;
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
/// Every other message goes to the inner publisher unchanged, and allocates nothing here: the customer is read from the
/// stored JSON with a <see cref="Utf8JsonReader"/>, and the inner call's task is handed back as it is. A publisher reports
/// outcomes and throws only for bugs and cancellation. <c>SAMPLE_FAULT_INJECTION=off</c> registers the inner publisher alone.
/// </summary>
public sealed partial class FaultInjectingPublisher(IOutboxBatchPublisher inner, ILogger<FaultInjectingPublisher> logger)
    : IOutboxBatchPublisher, IAsyncDisposable
{
    private readonly HashSet<Guid> _replayed = [];

    public ValueTask<OutboxPublishResult> PublishAsync(OutboxStoredMessage message, CancellationToken ct = default) =>
        Fault(message) is { } fault ? new(fault) : inner.PublishAsync(message, ct);

    public ValueTask<OutboxPublishResult> PublishAloneAsync(OutboxStoredMessage message, CancellationToken ct = default) =>
        Fault(message) is { } fault ? new(fault) : inner.PublishAloneAsync(message, ct);

    public ValueTask PublishBatchAsync(IReadOnlyList<OutboxStoredMessage> messages, Memory<OutboxPublishResult> results,
        int maxInFlight, CancellationToken ct = default)
    {
        // Answer the faulted messages here and mark the rest NotSent, what an entry the inner publisher never reaches reports
        // anyway. The usual batch has no faulted message and goes to the inner batch path whole.
        var faulted = false;
        for (int i = 0; i < messages.Count; i++)
        {
            var fault = Fault(messages[i]);
            results.Span[i] = fault ?? OutboxPublishResult.NotSent;
            faulted |= fault is not null;
        }
        return faulted ? PublishRestAsync(messages, results, maxInFlight, ct) : inner.PublishBatchAsync(messages, results, maxInFlight, ct);
    }

    // Hands the messages still NotSent to the inner batch path and puts their results back in order. Only a batch with a
    // poison or flaky order gets here, so the lists are made per call.
    private async ValueTask PublishRestAsync(IReadOnlyList<OutboxStoredMessage> messages, Memory<OutboxPublishResult> results,
        int maxInFlight, CancellationToken ct)
    {
        var passed = new List<OutboxStoredMessage>(messages.Count);
        var positions = new List<int>(messages.Count);
        for (int i = 0; i < messages.Count; i++)
            if (results.Span[i].Status == OutboxPublishStatus.NotSent) { passed.Add(messages[i]); positions.Add(i); }
        if (passed.Count == 0) return;
        var innerResults = new OutboxPublishResult[passed.Count];
        innerResults.AsSpan().Fill(OutboxPublishResult.NotSent);
        await inner.PublishBatchAsync(passed, innerResults, maxInFlight, ct);
        for (int i = 0; i < passed.Count; i++) results.Span[positions[i]] = innerResults[i];
    }

    private OutboxPublishResult? Fault(OutboxStoredMessage message)
    {
        if (message.TypeId != OrderPlaced.TypeId || NamedCustomer(message) is not { } customer) return null;
        if (customer.StartsWith("poison", StringComparison.Ordinal))
        {
            // Rejected once already: an operator replayed it, so let it through. ponytail: forgets on restart.
            lock (_replayed)
                if (!_replayed.Add(message.Id)) return null;
            LogRejected(logger, message.Id, customer);
            return OutboxPublishResult.Rejected($"customer {customer} is on the sample's reject list");
        }
        if (message.RetryCount < 2)
        {
            LogFailed(logger, message.Id, customer, message.RetryCount + 1);
            return OutboxPublishResult.Failed("the sample's flaky rule", retryAfter: TimeSpan.FromSeconds(1));
        }
        return null;
    }

    /// <summary>
    /// The order's customer when a rule names it (<c>poison*</c> or <c>flaky*</c>), otherwise null; only a named customer
    /// becomes a string. ponytail: reads the Web-default JSON the sample stores (a top-level, camelCase <c>customer</c>), so a row of
    /// another format or encoding passes through unfaulted; decode it with the store's serializer if the sample stores one.
    /// </summary>
    private static string? NamedCustomer(OutboxStoredMessage message)
    {
        if (message.Format != OutboxContentFormat.Json || message.Encoding != OutboxContentEncoding.None) return null;
        var reader = new Utf8JsonReader(message.Content.Span);
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) return null;
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            var isCustomer = reader.ValueTextEquals("customer"u8);
            if (!reader.Read()) return null;
            if (!isCustomer) { reader.Skip(); continue; }
            if (reader.TokenType != JsonTokenType.String) return null;
            if (reader.ValueIsEscaped) return reader.GetString() is { } escaped && IsNamed(escaped) ? escaped : null;
            return reader.ValueSpan.StartsWith("poison"u8) || reader.ValueSpan.StartsWith("flaky"u8) ? reader.GetString() : null;
        }
        return null;
    }

    private static bool IsNamed(string customer) =>
        customer.StartsWith("poison", StringComparison.Ordinal) || customer.StartsWith("flaky", StringComparison.Ordinal);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Rejecting {MessageId} for {Customer}: it goes to the dead letters")]
    private static partial void LogRejected(ILogger logger, Guid messageId, string customer);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Failing {MessageId} for {Customer}, attempt {Attempt}")]
    private static partial void LogFailed(ILogger logger, Guid messageId, string customer, int attempt);

    public ValueTask DisposeAsync() => inner is IAsyncDisposable disposable ? disposable.DisposeAsync() : ValueTask.CompletedTask;
}
