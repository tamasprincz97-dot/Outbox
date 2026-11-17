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
            OutboxMessageIds.New(), 1, i == badOffsetAt ? Content.Length + 1 : i * 16, 16, OutboxContentEncoding.None, "00-trace"))];

    // The insert parameters in their declared order: id, type, format, encoding, correlation, traceparent, content.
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
        var large = buffer.Bind(null!, null!, Rows(64), Content, OutboxContentFormat.Raw, end: true).BatchCommands.Cast<NpgsqlBatchCommand>().Take(64).ToArray();
        Assert.Equal("00-trace", ((NpgsqlParameter<string?>)large[63].Parameters[5]).TypedValue);
        Assert.True(buffer.TryReset());
        AssertReleased(large);

        buffer.Bind(null!, null!, Rows(1), Content, OutboxContentFormat.Raw, end: true);
        Assert.True(buffer.TryReset());
        Assert.Equal(64, buffer.Cached);
        AssertReleased(large);
    }

    [Fact]
    public void TryReset_AfterABindThatFailedMidway_ReleasesTheInsertsItFilled()
    {
        var buffer = new NpgsqlBatchWriteBuffer(OutboxLayoutSql.Single);
        var inserts = buffer.Bind(null!, null!, Rows(8), Content, OutboxContentFormat.Raw, end: true).BatchCommands.Cast<NpgsqlBatchCommand>().Take(8).ToArray();
        buffer.TryReset();
        // Row 5's slice is out of range, so the bind throws after filling rows 0 to 4.
        Assert.Throws<ArgumentOutOfRangeException>(() => buffer.Bind(null!, null!, Rows(8, badOffsetAt: 5), Content, OutboxContentFormat.Raw, end: true));
        Assert.Equal("00-trace", ((NpgsqlParameter<string?>)inserts[4].Parameters[5]).TypedValue);
        buffer.TryReset();
        AssertReleased(inserts);
    }
}
