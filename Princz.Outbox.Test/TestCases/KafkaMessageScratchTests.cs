using Princz.Outbox.Transport.Kafka;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

/// <summary>The Confluent publisher's per-thread payload array: the alternate array is kept only when the option is on.</summary>
public sealed class KafkaMessageScratchTests
{
    private static readonly byte[] Slab = new byte[32 * 1024];

    private static OutboxStoredMessage Message(int length) => new(OutboxMessageIds.New(), 1, Slab.AsMemory(0, length), 0,
        OutboxContentFormat.Json, OutboxContentEncoding.None);

    private static byte[] Fill(KafkaMessageScratch scratch, int length, bool reuseAlternate) =>
        scratch.Fill(Message(length), keyByCorrelationId: false, [1], [2], contentEncoding: null,
            reuseAlternatePayload: reuseAlternate).Value;

    [Fact]
    public void Alternating_lengths_reuse_the_first_array_when_on()
    {
        var scratch = new KafkaMessageScratch();
        var first = Fill(scratch, 512, reuseAlternate: true);
        Fill(scratch, 2048, reuseAlternate: true);
        Assert.Same(first, Fill(scratch, 512, reuseAlternate: true));
    }

    [Fact]
    public void A_small_alternate_survives_a_large_array_when_on()
    {
        var scratch = new KafkaMessageScratch();
        var first = Fill(scratch, 512, reuseAlternate: true);
        Fill(scratch, 32 * 1024, reuseAlternate: true);
        Fill(scratch, 1024, reuseAlternate: true);
        Assert.Same(first, Fill(scratch, 512, reuseAlternate: true));
    }

    [Fact]
    public void Alternating_lengths_allocate_a_new_array_when_off()
    {
        var scratch = new KafkaMessageScratch();
        var first = Fill(scratch, 512, reuseAlternate: false);
        Fill(scratch, 2048, reuseAlternate: false);
        var third = Fill(scratch, 512, reuseAlternate: false);
        Assert.NotSame(first, third);
        Assert.Equal(512, third.Length);
    }

    [Fact]
    public void Off_ignores_an_alternate_kept_by_an_earlier_publisher_on_the_thread()
    {
        var scratch = new KafkaMessageScratch();
        var first = Fill(scratch, 512, reuseAlternate: true);
        Fill(scratch, 2048, reuseAlternate: true);
        Assert.NotSame(first, Fill(scratch, 512, reuseAlternate: false));
    }
}
