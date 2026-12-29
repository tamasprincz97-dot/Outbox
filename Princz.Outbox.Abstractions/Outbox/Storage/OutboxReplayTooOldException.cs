namespace Princz.Outbox;

/// <summary>
/// <see cref="IOutboxStore.ReplayAsync"/> refused a dead letter that is older than the replay window: a consumer may have deleted the
/// inbox row of its first delivery, and would then run its effect again. The dead letter is unchanged and stays stored.
/// </summary>
public sealed class OutboxReplayTooOldException(Guid messageId, TimeSpan replayWindow) : InvalidOperationException(
    $"Dead letter {messageId} is older than the replay window of {replayWindow.TotalDays:0.##} days (OutboxOptions.ReplayWindow), so a consumer may no longer recognise it as a duplicate. It was not replayed.")
{
    /// <summary>The id of the dead letter.</summary>
    public Guid MessageId { get; } = messageId;
}
