using Princz.Messaging;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

public sealed class RecordedSqlPoolTests
{
    internal const string RetentionMode = "recorded-sql-retention";

    // Run in a process of its own to measure live retention, not allocations during a burst.
    internal static int MeasureRetention()
    {
        FillAndReturn(new RecordedSqlPool(), 16); // Warm the command and parameter types.
        var before = GC.GetTotalMemory(forceFullCollection: true);
        var pool = new RecordedSqlPool();
        FillAndReturn(pool, 10_000);
        var afterBurst = GC.GetTotalMemory(forceFullCollection: true);
        for (var i = 0; i < 1_000; i++) FillAndReturn(pool, 16);
        var afterSmallGroups = GC.GetTotalMemory(forceFullCollection: true);
        GC.KeepAlive(pool);
        Console.WriteLine($"Retained after 10,000 statements: {afterBurst - before} B; after 1,000 groups of 16: {afterSmallGroups - before} B.");
        Assert.InRange(afterBurst - before, 0, 300_000);
        Assert.InRange(afterSmallGroups - before, 0, 300_000);
        return 0;
    }

    private static void FillAndReturn(RecordedSqlPool pool, int count)
    {
        const string sql = "INSERT INTO jobs VALUES ($1, $2, $3)";
        var shape = pool.ShapeOf("INSERT INTO jobs VALUES (", sql.Length, 3);
        for (var i = 0; i < count; i++)
        {
            var command = shape.Rent();
            command.Command.CommandText = sql;
            command.Set(0, i);
            command.Set(1, "payload");
            command.Set(2, Guid.NewGuid());
            pool.Used.Add(command);
        }
        pool.Return(reusable: true);
    }

    [Fact]
    public void LargeGroup_KeepsOnlyBoundedCommands_WithoutTheirValues()
    {
        var pool = new RecordedSqlPool();
        var shape = pool.ShapeOf("INSERT INTO jobs VALUES (", 30, 3);
        var commands = new HashSet<RecordedSqlPool.Pooled>();
        for (var i = 0; i < 10_000; i++)
        {
            var command = shape.Rent();
            command.Set(0, i);
            command.Set(1, "payload");
            command.Set(2, Guid.NewGuid());
            Assert.True(commands.Add(command));
            pool.Used.Add(command);
        }

        pool.Return(reusable: true);

        Assert.Empty(pool.Used);
        Assert.Equal(16, pool.Used.Capacity);
        for (var i = 0; i < 256; i++)
        {
            var command = shape.Rent();
            Assert.True(commands.Remove(command));
            Assert.Null(command.Command.Parameters[1].Value);
            pool.Used.Add(command);
        }
        var extra = shape.Rent();
        Assert.DoesNotContain(extra, commands);
        Assert.Empty(extra.Command.Parameters);
        pool.Used.Add(extra);

        // A provider error discards the in-use commands, even when the shape is still reusable.
        pool.Return(reusable: false);
        Assert.Empty(pool.Used);
        Assert.Empty(shape.Rent().Command.Parameters);
    }
}
