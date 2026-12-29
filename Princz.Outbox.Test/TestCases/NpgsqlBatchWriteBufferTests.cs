using Npgsql;
using Princz.Outbox.Persistence.Npgsql;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

/// <summary>
/// The Batch writer's pooled buffer releases the payload slices and traceparents it bound when it goes back to its pool,
/// and only walks the inserts the last unit bound. No connection: Bind only stores the references it is given.
/// </summary>
public sealed class NpgsqlBatchWriteBufferTests
{
    private static readonly ReadOnlyMemory<byte> Content = new byte[1024 * 16];

    private static OutboxContentMetadata[] Rows(int count, int badOffsetAt = -1) =>
        [.. Enumerable.Range(0, count).Select(i => new OutboxContentMetadata(
            OutboxMessageIds.New(), 1, i == badOffsetAt ? Content.Length + 1 : i * 16, 16, OutboxContentEncoding.None, OutboxContentFormat.Raw, "00-trace"))];

    // The insert parameters in their declared order: id, type, format, encoding, correlation, traceparent, content, metadata.
    private static void AssertReleased(IEnumerable<NpgsqlBatchCommand> inserts)
    {
        foreach (var insert in inserts)
        {
            Assert.Null(((NpgsqlParameter<string?>)insert.Parameters[5]).TypedValue);
            Assert.True(((NpgsqlParameter<ReadOnlyMemory<byte>>)insert.Parameters[6]).TypedValue.IsEmpty);
        }
    }

    [Fact]
    public void TryReset_AfterALargeUnitAndThenASmallOne_LeavesEveryInsertReleased()
    {
        var buffer = new NpgsqlBatchWriteBuffer(OutboxLayoutSql.Single);
        // ! Bind never calls the connection or the transaction.
        var large = buffer.Bind(null!, null!, Rows(64), Content, end: true).BatchCommands.Cast<NpgsqlBatchCommand>().Take(64).ToArray();
        Assert.Equal("00-trace", ((NpgsqlParameter<string?>)large[63].Parameters[5]).TypedValue);
        Assert.True(buffer.TryReset());
        AssertReleased(large);

        buffer.Bind(null!, null!, Rows(1), Content, end: true);
        Assert.True(buffer.TryReset());
        Assert.Equal(64, buffer.Cached);
        AssertReleased(large);
    }

    /// <summary>
    /// A unit larger than the buffer keeps goes back to the pool trimmed to the kept size, so the next large unit builds
    /// only the inserts beyond it instead of all of them.
    /// </summary>
#if DEBUG
    [Fact(Skip = "Allocation bound is measured on Release builds only.")]
#else
    [Fact]
#endif
    public void LargeUnits_KeepTheirBufferTrimmed_AndBuildOnlyTheInsertsBeyondIt()
    {
        const int Messages = 2_000, Commits = 20;
        ReadOnlyMemory<byte> content = new byte[Messages * 16];
        var rows = Enumerable.Range(0, Messages).Select(i => new OutboxContentMetadata(
            OutboxMessageIds.New(), 1, i * 16, 16, OutboxContentEncoding.None, OutboxContentFormat.Raw, "00-trace")).ToArray();
        var pool = NpgsqlCommandPool.Create(() => new NpgsqlBatchWriteBuffer(OutboxLayoutSql.Single), 2);
        void Commit()
        {
            var buffer = pool.Get();
            // ! Bind never calls the connection or the transaction.
            buffer.Bind(null!, null!, rows, content, end: true);
            pool.Return(buffer);
        }
        Commit();

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < Commits; i++) Commit();
        var perMessage = (GC.GetAllocatedBytesForCurrentThread() - before) / (double)(Commits * Messages);

        var kept = pool.Get();
        Assert.True(kept.Cached <= 1024, $"The pooled buffer kept {kept.Cached} inserts.");
        Assert.True(perMessage < LargeUnitBound, $"A unit of {Messages} messages allocated {perMessage:F1} bytes per message.");
    }

    // Measured on .NET 10: 1,903.9 B per message with a fresh buffer per unit before the change, 855.0 B after. The rule set
    // before the change was a saving of at least 500 B per message on the second and later commits.
    private const double LargeUnitBound = 1_903.9 - 500;

    /// <summary>
    /// A unit of more than twice the kept size is not kept, so neither the insert list nor the batch's own command list keeps
    /// an array sized for it; one of up to twice the kept size is kept, trimmed.
    /// </summary>
    [Theory]
    [InlineData(2_048, true)]
    [InlineData(2_049, false)]
    public void TryReset_AfterAVeryLargeUnit_DropsTheBuffer(int messages, bool kept)
    {
        ReadOnlyMemory<byte> content = new byte[messages];
        var rows = Enumerable.Range(0, messages).Select(i => new OutboxContentMetadata(
            OutboxMessageIds.New(), 1, i, 1, OutboxContentEncoding.None, OutboxContentFormat.Raw, null)).ToArray();
        var buffer = new NpgsqlBatchWriteBuffer(OutboxLayoutSql.Single);
        buffer.Bind(null!, null!, rows, content, end: true);
        Assert.Equal(kept, buffer.TryReset());
        Assert.True(buffer.Cached <= 1024, $"The buffer kept {buffer.Cached} inserts.");
    }

    [Fact]
    public void TryReset_AfterABindThatFailedMidway_ReleasesTheInsertsItFilled()
    {
        var buffer = new NpgsqlBatchWriteBuffer(OutboxLayoutSql.Single);
        var inserts = buffer.Bind(null!, null!, Rows(8), Content, end: true).BatchCommands.Cast<NpgsqlBatchCommand>().Take(8).ToArray();
        buffer.TryReset();
        // Row 5's slice is out of range, so the bind throws after filling rows 0 to 4.
        Assert.Throws<ArgumentOutOfRangeException>(() => buffer.Bind(null!, null!, Rows(8, badOffsetAt: 5), Content, end: true));
        Assert.Equal("00-trace", ((NpgsqlParameter<string?>)inserts[4].Parameters[5]).TypedValue);
        buffer.TryReset();
        AssertReleased(inserts);
    }
}
