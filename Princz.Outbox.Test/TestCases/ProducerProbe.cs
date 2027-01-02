using System.Diagnostics;
using Npgsql;
using NpgsqlTypes;
using Princz.Messaging;
using Princz.Outbox.Persistence.Npgsql;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using Xunit;
using Xunit.Abstractions;

namespace Princz.Outbox.Test.TestCases;

public sealed class ProducerProbe(TestDbInDockerFixture fixture, ITestOutputHelper output) : TestDbTestBase(fixture)
{
    public sealed record Placed(Guid Order, int Number);

    private async Task Arm(string name, Func<Task> op, int n = 400)
    {
        if (Environment.GetEnvironmentVariable("ARMS") is { Length: > 0 } arms && !System.Text.RegularExpressions.Regex.IsMatch(name, arms)) return;
        var until = Stopwatch.GetTimestamp();
        while (Stopwatch.GetElapsedTime(until) < TimeSpan.FromMilliseconds(1200))
        {
            for (var i = 0; i < 300; i++) await op();
            await Task.Delay(120);
        }
        var found = new double[3];
        for (var r = 0; r < 3; r++)
        {
            for (var i = 0; i < 50; i++) await op();
            var before = GC.GetTotalAllocatedBytes(true);
            for (var i = 0; i < n; i++) await op();
            found[r] = (GC.GetTotalAllocatedBytes(true) - before) / (double)n;
        }
        Array.Sort(found);
        var line = $"{name,-46} {found[1],8:F0} B  ({found[0]:F0} .. {found[2]:F0})";
        output.WriteLine(line);
        File.AppendAllText(Environment.GetEnvironmentVariable("PROBE_OUT") ?? "/dev/null", line + "\n");
    }

    private Task Sync(string name, Action op) => Arm(name, () => { op(); return Task.CompletedTask; }, 4000);

    [Fact]
    public async Task Measure()
    {
        MessageTypeHelper.Add(9_931, typeof(Placed));
        OutboxQueues.Add("billing.requests", "stock.requests");
        var writer = new NpgsqlOutboxWriter(NpgsqlOutboxWriterTests.Serializer, TimeProvider.System, null, TestLayout.Current, schema: TestSchema.Current);
        var message = new Placed(Guid.NewGuid(), 7);
        var id = Guid.NewGuid();
        KeyValuePair<string, object>[] one = [new("tenant", "north")];
        KeyValuePair<string, object>[] three = [new("tenant", "north"), new("attempt", 7L), new("trace-note", "a short text of forty characters or so..")];
        var h1 = new OutboxPublishOptions { Headers = one };
        var h3 = new OutboxPublishOptions { Headers = three };
        var big = new OutboxPublishOptions { Headers = [new("tenant", new string('t', 12_000))] };
        var due = DateTimeOffset.UtcNow.AddHours(1);

        using var batch = new NpgsqlRecordedBatch(writer, 1);
        var recorded = new MessageContext(batch, new RecordedSqlPool());
        Task Recorded(string name, Action op) => Sync("recorded " + name, () => { recorded.Open(id); op(); recorded.Close(); batch.Clear(); });
        await Recorded("nothing", () => { });
        await Recorded("Publish", () => recorded.Publish(message));
        await Recorded("Publish 1 header", () => recorded.Publish(message, h1));
        await Recorded("Publish 3 headers", () => recorded.Publish(message, h3));
        await Recorded("Publish 12 KB header", () => recorded.Publish(message, big));
        await Recorded("Send", () => recorded.Send(message, "billing.requests"));
        await Recorded("Send to two queues, each", () => { recorded.Send(message, "billing.requests"); recorded.Send(message, "stock.requests"); });
        await Recorded("Send 3 headers", () => recorded.Send(message, "billing.requests", h3));
        await Recorded("Schedule", () => recorded.Schedule(message, due));
        await Recorded("Schedule 3 headers", () => recorded.Schedule(message, due, h3));
        await Recorded("Cancel", () => recorded.CancelScheduled(id));

        await using var source = NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(TestDbContextFactory.ConnectionString) { MaxAutoPrepare = 50, AutoPrepareMinUsages = 2 }.ConnectionString);
        await using var connection = await source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        var inTransaction = new TransactionContext(writer, [], null);
        Task Tx(string name, Action op) => Sync("transaction " + name, () =>
        {
            inTransaction.Open(id, connection, transaction);
            op();
            inTransaction.Close();
            if (inTransaction.TakeEvents() is { } events) writer.ReturnBuffer(events);
        });
        await Tx("Publish", () => inTransaction.Publish(message));
        await Tx("Publish 3 headers", () => inTransaction.Publish(message, h3));
        await Tx("Send", () => inTransaction.Send(message, "billing.requests"));
        await Tx("Send 3 headers", () => inTransaction.Send(message, "billing.requests", h3));

        inTransaction.Open(id, connection, transaction);
        var content = new ReadOnlyMemory<byte>(NpgsqlOutboxWriterTests.Serializer.Serialize(message).Content);
        // What Npgsql takes for the same statements with a command that is kept.
        await using var insert = new NpgsqlCommand(writer.Sql.Schedule.Insert, connection, transaction);
        var key = new NpgsqlParameter<Guid> { NpgsqlDbType = NpgsqlDbType.Uuid };
        insert.Parameters.Add(key);
        insert.Parameters.Add(new NpgsqlParameter<DateTime> { NpgsqlDbType = NpgsqlDbType.TimestampTz, TypedValue = due.UtcDateTime });
        insert.Parameters.Add(new NpgsqlParameter<int> { NpgsqlDbType = NpgsqlDbType.Integer, TypedValue = 9_931 });
        insert.Parameters.Add(new NpgsqlParameter<short> { NpgsqlDbType = NpgsqlDbType.Smallint, TypedValue = 1 });
        insert.Parameters.Add(new NpgsqlParameter<short> { NpgsqlDbType = NpgsqlDbType.Smallint, TypedValue = 0 });
        insert.Parameters.Add(new NpgsqlParameter<Guid?> { NpgsqlDbType = NpgsqlDbType.Uuid, TypedValue = null });
        insert.Parameters.Add(new NpgsqlParameter<string?> { NpgsqlDbType = NpgsqlDbType.Text, TypedValue = null });
        insert.Parameters.Add(new NpgsqlParameter<ReadOnlyMemory<byte>> { NpgsqlDbType = NpgsqlDbType.Bytea, TypedValue = content });
        insert.Parameters.Add(new NpgsqlParameter<string?> { NpgsqlDbType = NpgsqlDbType.Text, TypedValue = OutboxMetadata.Format(id) });
        await Arm("Npgsql alone, insert of a scheduled row", async () => { key.TypedValue = OutboxMessageIds.New(); await insert.ExecuteNonQueryAsync(); });
        await using var cancel = new NpgsqlCommand(writer.Sql.Schedule.Cancel, connection, transaction);
        var gone = new NpgsqlParameter<Guid> { NpgsqlDbType = NpgsqlDbType.Uuid };
        cancel.Parameters.Add(gone);
        await Arm("Npgsql alone, cancel", async () => { gone.TypedValue = id; await cancel.ExecuteNonQueryAsync(); });
        await Arm("transaction Schedule", async () => await inTransaction.ScheduleAsync(message, due));
        await Arm("transaction Schedule 3 headers", async () => await inTransaction.ScheduleAsync(message, due, h3));
        await Arm("transaction Cancel", async () => await inTransaction.CancelScheduledAsync(id));

        var outbox = new OutboxService(writer).For(connection, transaction);
        await using var row = new NpgsqlCommand(writer.Sql.Insert, connection, transaction);
        var fields = new NpgsqlBatchWriteBuffer.Insert(writer.Sql.Insert);
        NpgsqlParameter[] parameters = [fields.Id, fields.Type, fields.Format, fields.Encoding, fields.Correlation, fields.TraceParent, fields.Content, fields.Metadata];
        fields.Command.Parameters.Clear();
        foreach (var p in parameters) row.Parameters.Add(p);
        fields.Type.TypedValue = 9_931; fields.Format.TypedValue = 1; fields.Encoding.TypedValue = 0; fields.Content.TypedValue = content;
        fields.Correlation.TypedValue = null; fields.TraceParent.TypedValue = null; fields.Metadata.TypedValue = null;
        await row.PrepareAsync();
        await Arm("Npgsql alone, insert of one plain row", async () => { fields.Id.TypedValue = OutboxMessageIds.New(); await row.ExecuteNonQueryAsync(); });
        await Arm("IOutbox Insert", async () => await outbox.InsertAsync(message));
        await Arm("IOutbox Insert 3 headers", async () => await outbox.InsertAsync(message, h3));
        var queue = new OutboxPublishOptions { Queue = "billing.requests" };
        await Arm("IOutbox Insert to a queue, kept options", async () => await outbox.InsertAsync(message, queue));
        await Arm("IOutbox Schedule", async () => await outbox.ScheduleAsync(message, due));
        await Arm("IOutbox Schedule 3 headers", async () => await outbox.ScheduleAsync(message, due, h3));
        await Arm("IOutbox Cancel", async () => await outbox.CancelScheduledAsync(id));

        using var store = new NpgsqlPooledOutboxStore(source) { Schema = TestSchema.Current, Layout = TestLayout.Current };
        var mover = new OutboxScheduleMover(store);
        await Sync("mover CreateMove 500", () => mover.CreateMove(connection, transaction, 500).Dispose());
        await Sync("mover CreateMove 50", () => mover.CreateMove(connection, transaction, 50).Dispose());
        await transaction.RollbackAsync();

        await Sync("Collect 1 header", () => OutboxHeaders.Collect(one, null));
        await Sync("Collect 3 headers", () => OutboxHeaders.Collect(three, null));
        var c1 = OutboxHeaders.Collect(one, null);
        var c3 = OutboxHeaders.Collect(three, null);
        await Sync("Format 1 header", () => OutboxMetadata.Format(null, null, null, c1));
        await Sync("Format 3 headers", () => OutboxMetadata.Format(null, null, null, c3));
    }
}
