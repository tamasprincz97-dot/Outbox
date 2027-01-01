using System.Collections.Concurrent;

namespace Princz.Outbox.Test.TestUtils;

/// <summary>What a destination of the <see cref="ImitatedBroker"/> does with a message.</summary>
internal enum Way { Answers, Hangs, BrokerSilent, Missing, Full, TooLarge }

/// <summary>
/// A publisher with isolation that follows the contract of <see cref="IOutboxIsolatingPublisher"/> without a broker: each type is
/// a destination, and a test switches what a destination, or one message, does.
/// </summary>
internal sealed class ImitatedBroker : IOutboxIsolatingPublisher
{
    internal sealed record Sent(Guid Id, int TypeId, bool IsProbe, TimeSpan Limit, DateTime At, string? Queue);

    private static readonly TimeSpan Grace = TimeSpan.FromMilliseconds(50);
    private readonly ConcurrentDictionary<int, Way> _ways = new();
    private readonly ConcurrentDictionary<int, TimeSpan> _delays = new();

    /// <summary>One message that behaves differently from its destination.</summary>
    internal ConcurrentDictionary<Guid, Way> Messages { get; } = new();
    /// <summary>What a queue does with the messages that name it. Without an entry it answers, whatever the type does.</summary>
    internal ConcurrentDictionary<string, Way> Queues { get; } = new(StringComparer.Ordinal);
    public bool SendsToQueues { get; init; } = true;
    internal ConcurrentQueue<Sent> Sends { get; } = new();
    /// <summary>What the broker holds, once per copy; also confirmations that came too late.</summary>
    internal ConcurrentQueue<Guid> Taken { get; } = new();
    internal Way Everything { get; set; }

    internal void Set(int typeId, Way way, TimeSpan delay = default)
    {
        _delays[typeId] = delay;
        _ways[typeId] = way;
    }

    internal int SentTo(int typeId, bool probes) => Sends.Count(s => s.TypeId == typeId && s.IsProbe == probes);

    private Way WayOf(in OutboxStoredMessage message) => Everything != Way.Answers ? Everything
        : Messages.TryGetValue(message.Id, out var own) ? own
        : message.ReadQueue() is { } queue ? Queues.GetValueOrDefault(queue) : _ways.GetValueOrDefault(message.TypeId);

    public ValueTask<OutboxPublishResult> PublishAsync(OutboxStoredMessage message, CancellationToken ct = default) =>
        SendAsync(message, new OutboxSendLimit(Timeout.InfiniteTimeSpan), ct);

    public ValueTask<OutboxPublishResult> PublishWithinAsync(OutboxStoredMessage message, OutboxSendLimit limit, CancellationToken ct = default) =>
        SendAsync(message, limit, ct);

    private async ValueTask<OutboxPublishResult> SendAsync(OutboxStoredMessage message, OutboxSendLimit limit, CancellationToken ct)
    {
        Sends.Enqueue(new Sent(message.Id, message.TypeId, limit.IsProbe, limit.Timeout, DateTime.UtcNow, message.ReadQueue()));
        switch (WayOf(message))
        {
            case Way.Missing: return OutboxPublishResult.MissingDestination("no route");
            case Way.Full: return OutboxPublishResult.Failed("the queue is full");
            case Way.TooLarge: return OutboxPublishResult.Rejected("too large");
            case Way.BrokerSilent:
                await Task.Delay(limit.Timeout, ct);
                return OutboxPublishResult.Outage("no answer from the broker");
            case Way.Hangs:
                await Task.Delay(limit.Timeout, ct);
                if (limit.KeepsWaiting) await Task.Delay(Timeout.Infinite, ct);
                return OutboxPublishResult.NoAnswer;
        }
        var delay = _delays.GetValueOrDefault(message.TypeId);
        if (limit.Timeout != Timeout.InfiniteTimeSpan && delay > limit.Timeout + Grace)
        {
            await Task.Delay(limit.Timeout, ct);
            if (!limit.KeepsWaiting)
            {
                _ = AnswerLateAsync(message.Id, delay, limit);
                return OutboxPublishResult.NoAnswer;
            }
            delay -= limit.Timeout;
        }
        if (delay > TimeSpan.Zero) await Task.Delay(delay, ct);
        else await Task.Yield();
        Taken.Enqueue(message.Id);
        return OutboxPublishResult.Published;
    }

    private async Task AnswerLateAsync(Guid id, TimeSpan delay, OutboxSendLimit limit)
    {
        await Task.Delay(delay - limit.Timeout);
        Taken.Enqueue(id);
        limit.AnsweredLate(delay);
    }
}
