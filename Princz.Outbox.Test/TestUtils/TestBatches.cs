namespace Princz.Outbox.Test.TestUtils;

/// <summary>What a publisher test hands to a publisher: the rows of a batch and the results it fills in.</summary>
internal static class TestBatches
{
    /// <summary>What the dispatcher presets: a message the publisher never sends keeps it.</summary>
    internal static OutboxPublishResult[] Unset(int count) => Enumerable.Repeat(OutboxPublishResult.NotSent, count).ToArray();

    /// <summary>Adds one message of <paramref name="length"/> bytes, each <paramref name="value"/>, to a leased batch.</summary>
    internal static void Fill(OutboxMessageBatch batch, int length, byte value)
    {
        batch.ReservePayload(length).Span.Fill(value);
        batch.Add(OutboxMessageIds.New(), 1, length, 0, OutboxContentFormat.Raw, OutboxContentEncoding.None);
    }
}
