using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Princz.Messaging;
using Princz.Messaging.Testing;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

/// <summary><see cref="HandlerTest"/>: what a test of a handler sees, and that it is refused where production refuses it.</summary>
public sealed class HandlerTestTests
{
    [Message("handler-test.placed.v1")]
    public sealed record Placed(Guid OrderId, string Customer);

    [Message("handler-test.shipped.v1")]
    public sealed record Shipped(Guid OrderId, int Number = 0);

    public sealed record Nameless(int Number);

    /// <summary>The handler of the design document.</summary>
    public sealed class ShipOrder : IHandle<Placed>
    {
        public ValueTask HandleAsync(Placed message, MessageContext context, CancellationToken ct)
        {
            context.Execute($"INSERT INTO shipments (message_id, order_id) VALUES ({context.MessageId}, {message.OrderId})");
            context.Publish(new Shipped(message.OrderId));
            return ValueTask.CompletedTask;
        }
    }

    private sealed class Handler(Func<MessageContext, CancellationToken, Task> handle) : IHandle<Placed>
    {
        internal Handler(Action<MessageContext> handle) : this((context, _) =>
        {
            handle(context);
            return Task.CompletedTask;
        }) { }

        public ValueTask HandleAsync(Placed message, MessageContext context, CancellationToken ct) => new(handle(context, ct));
    }

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private static readonly Placed Order = new(Guid.NewGuid(), "O'Hara");

    private static Task<HandlerTestResult> RunAsync(Action<MessageContext> handle) => new HandlerTest().RunAsync(new Handler(handle), Order);

    private static object?[] Values(RecordedStatement statement) => [.. statement.Parameters.Select(parameter => parameter.Value)];

    [Fact]
    public async Task Handler_IsTested_InOneLine()
    {
        var result = await new HandlerTest().RunAsync(new ShipOrder(), Order);

        var statement = Assert.Single(result.Statements);
        Assert.Equal("INSERT INTO shipments (message_id, order_id) VALUES ($1, $2)", statement.Sql);
        Assert.Equal([new HandlerTest().MessageId, Order.OrderId], Values(statement));
        Assert.False(statement.ExactlyOne);
        Assert.Equal(new Shipped(Order.OrderId), Assert.Single(result.Events).Read<Shipped>());
    }

    [Fact]
    public async Task MessageId_CanBeSet()
    {
        var id = Guid.NewGuid();
        var seen = Guid.Empty;
        await new HandlerTest { MessageId = id }.RunAsync(new Handler(context => seen = context.MessageId), Order);
        Assert.Equal(id, seen);
    }

    [Fact]
    public async Task Values_KeepTheirTypes_AndNeverBecomeText()
    {
        const string Quoted = "'; DROP TABLE orders; --";
        int? none = null;
        var result = await RunAsync(context => context.Execute($"UPDATE orders SET note = {Quoted}, tag = 'it''s ' || {(string?)null}, size = {none} WHERE id = {7L}"));

        var statement = Assert.Single(result.Statements);
        Assert.Equal("UPDATE orders SET note = $1, tag = 'it''s ' || $2, size = $3 WHERE id = $4", statement.Sql);
        Assert.Equal([new(typeof(string), Quoted), new(typeof(string), null), new(typeof(int?), null), new(typeof(long), 7L)], statement.Parameters);
    }

    [Fact]
    public async Task ValueInAString_IsRefused()
    {
        var error = await Assert.ThrowsAsync<ArgumentException>(() => RunAsync(context => context.Execute($"SELECT 'note {Order.Customer}'")));
        Assert.Contains("in braces", error.Message, StringComparison.Ordinal);
    }

    // The pool gives the texts of one shape the same commands, and both calls of a line another text for them.
    [Fact]
    public async Task RepeatedStatements_KeepTheirOwnTextsAndValues()
    {
        var result = await RunAsync(context =>
        {
            for (var i = 1; i <= 2; i++)
            {
                context.Execute($"UPDATE stock SET a = {i} + 0 WHERE id = {i * 10}");
                context.ExecuteOne($"UPDATE stock SET a = {i} + 0 WHERE id = {i * 100}");
                context.ExecuteOne($"UPDATE stock SET a = {i} + 1 WHERE id = {i * 1000}");
            }
        });

        const string First = "UPDATE stock SET a = $1 + 0 WHERE id = $2", Second = "UPDATE stock SET a = $1 + 1 WHERE id = $2";
        Assert.Equal([First, First, Second, First, First, Second], result.Statements.Select(statement => statement.Sql));
        Assert.Equal([false, true, true, false, true, true], result.Statements.Select(statement => statement.ExactlyOne));
        Assert.Equal([10, 100, 1000, 20, 200, 2000], result.Statements.Select(statement => Values(statement)[1]));
    }

    [Fact]
    public async Task Collections_AreCopied()
    {
        int[] array = [1, 2];
        List<string> list = ["a"];
        byte[] bytes = [1];
        var result = await RunAsync(context => context.Execute($"SELECT {array}, {list}, {(ReadOnlyMemory<byte>)bytes}, {bytes.AsMemory()}"));
        (array[0], list[0], bytes[0]) = (9, "z", 9);

        var values = Values(result.Statements[0]);
        Assert.Equal([1, 2], Assert.IsType<int[]>(values[0]));
        Assert.Equal(["a"], Assert.IsType<List<string>>(values[1]));
        Assert.Equal([1], Assert.IsType<ReadOnlyMemory<byte>>(values[2]).ToArray());
        Assert.Equal([1], Assert.IsType<Memory<byte>>(values[3]).ToArray());
    }

    [Theory]
    [InlineData("COMMIT")]
    [InlineData("rollback")]
    [InlineData("BEGIN")]
    [InlineData("SAVEPOINT a")]
    [InlineData("SET LOCAL lock_timeout = 1")]
    [InlineData("CALL ship()")]
    [InlineData("/* late */ COMMIT")]
    public async Task TransactionControl_IsRefused(string sql)
    {
        var error = await Assert.ThrowsAsync<ArgumentException>(() => RunAsync(context => ExecuteText(context, sql)));
        Assert.Contains("INSERT, UPDATE, DELETE, MERGE, SELECT or WITH", error.Message, StringComparison.Ordinal);
    }

    private static void ExecuteText(MessageContext context, string sql)
    {
        var text = new RecordedSql(sql.Length, 0, context);
        text.AppendLiteral(sql);
        context.Execute(ref text);
    }

    [Fact]
    public async Task RefusedStatement_ThatTheHandlerCatches_IsNotRecorded()
    {
        var result = await RunAsync(context =>
        {
            Assert.Throws<ArgumentException>(() => context.Execute($"COMMIT"));
            context.Execute($"SELECT 1");
        });
        Assert.Equal("SELECT 1", Assert.Single(result.Statements).Sql);
    }

    [Fact]
    public async Task Events_KeepTheirOrder_WithEverythingThatTheCallSet()
    {
        var (own, outside, correlation, tenant) = (OutboxMessageIds.New(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        List<Guid> ids = [];
        var result = await RunAsync(context =>
        {
            ids.Add(context.Publish(new Shipped(Order.OrderId, 1)));
            ids.Add(context.Publish(Order, new()
            {
                EventId = own, MessageId = outside, CorrelationId = correlation,
                Headers = new Dictionary<string, object> { ["tenant"] = tenant, ["attempt"] = 1L },
            }));
            ids.Add(context.Publish<object>(new Shipped(Order.OrderId, 3)));
        });

        Assert.Equal(own, ids[1]);
        Assert.Equal(ids, result.Events.Select(recorded => recorded.Id));
        Assert.Equal([ids[0], outside, ids[2]], result.Events.Select(recorded => recorded.MessageId));
        Assert.Equal([null, correlation, null], result.Events.Select(recorded => recorded.CorrelationId));
        Assert.Equal([typeof(Shipped), typeof(Placed), typeof(Shipped)], result.Events.Select(recorded => recorded.Type));
        Assert.Equal(["handler-test.shipped.v1", "handler-test.placed.v1", "handler-test.shipped.v1"], result.Events.Select(recorded => recorded.Name));
        Assert.Equal($$"""{"orderId":"{{Order.OrderId}}","number":1}""", Encoding.UTF8.GetString(result.Events[0].Content.Span));
        Assert.Equal(Order, result.Events[1].Read<Placed>());
        Assert.Equal(3, result.Events[2].Read<Shipped>().Number);
        Assert.Throws<InvalidCastException>(() => result.Events[2].Read<Placed>());
        Assert.Empty(result.Events[0].Headers);
        Assert.Equal(new Dictionary<string, object> { ["tenant"] = tenant.ToString(), ["attempt"] = 1L }, result.Events[1].Headers.ToDictionary());
    }

    [Fact]
    public async Task EventWithoutANameOrAnId_IsRefused()
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => RunAsync(context => context.Publish(new Nameless(1))));
        Assert.Contains("is not registered", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Exception_LeavesUnchanged_AndNothingOfTheRunStays()
    {
        var test = new HandlerTest();
        var failure = new InvalidOperationException("No stock.");
        Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(() => test.RunAsync(new Handler(async (context, _) =>
        {
            context.Execute($"DELETE FROM stock");
            context.Publish(new Shipped(Order.OrderId));
            await Task.Yield();
            throw failure;
        }), Order)));

        var next = await test.RunAsync(new Handler(static context => context.Execute($"SELECT 1")), Order);
        Assert.Equal("SELECT 1", Assert.Single(next.Statements).Sql);
        Assert.Empty(next.Events);
    }

    [Fact]
    public async Task Token_ReachesTheHandler_AndItsCancellationIsTheResult()
    {
        using var stop = new CancellationTokenSource();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var run = new HandlerTest().RunAsync(new Handler(async (context, ct) =>
        {
            context.Execute($"DELETE FROM stock");
            started.SetResult();
            await Task.Delay(Timeout.Infinite, ct);
        }), Order, stop.Token);
        await started.Task;
        await stop.CancelAsync();
        Assert.Equal(stop.Token, (await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run)).CancellationToken);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Context_IsClosed_WhenTheHandlerHasEnded(bool fails)
    {
        MessageContext? escaped = null;
        var run = RunAsync(context =>
        {
            escaped = context;
            context.Execute($"SELECT 1");
            if (fails) throw new InvalidOperationException("No stock.");
        });
        var result = fails ? null : await run;
        if (fails) await Assert.ThrowsAsync<InvalidOperationException>(() => run);

        Closed(() => escaped!.Execute($"SELECT 2"));
        Closed(() => escaped!.Publish(new Shipped(Order.OrderId)));
        Closed(() => _ = escaped!.MessageId);
        if (result is null) return;
        Assert.Single(result.Statements);
        Assert.Empty(result.Events);
    }

    private static void Closed(Action use) =>
        Assert.Contains("context is closed", Assert.Throws<InvalidOperationException>(use).Message, StringComparison.Ordinal);

    // An id of a later time than the clock's would be stored in a partition that does not exist yet.
    [Fact]
    public async Task Time_IsTheClockOfTheEventIds()
    {
        var later = DateTimeOffset.UtcNow.AddYears(1);
        var handler = new Handler(context => context.Publish(new Shipped(Order.OrderId), new() { EventId = Guid.CreateVersion7(later) }));
        await Assert.ThrowsAsync<ArgumentException>(() => new HandlerTest().RunAsync(handler, Order));
        Assert.Single((await new HandlerTest { Time = new Clock(later) }.RunAsync(handler, Order)).Events);

        await using var services = new ServiceCollection().AddSingleton<TimeProvider>(new Clock(later)).AddSingleton(handler).BuildServiceProvider();
        Assert.Single((await new HandlerTest().RunAsync<Handler, Placed>(services, Order)).Events);
    }

    public sealed class Scoped : IDisposable
    {
        internal bool Disposed { get; private set; }

        public void Dispose() => Disposed = true;
    }

    public sealed class UsesScoped(Scoped scoped, List<Scoped> seen) : IHandle<Placed>
    {
        public ValueTask HandleAsync(Placed message, MessageContext context, CancellationToken ct)
        {
            Assert.False(scoped.Disposed);
            seen.Add(scoped);
            context.Publish(new Shipped(message.OrderId));
            return ValueTask.CompletedTask;
        }
    }

    [Fact]
    public async Task HandlerOfAContainer_GetsANewScope_AndTheSerializerOfTheContainer()
    {
        List<Scoped> seen = [];
        await using var services = new ServiceCollection().AddScoped<Scoped>().AddScoped<UsesScoped>().AddSingleton(seen)
            .AddSystemTextJsonSerializer(new JsonSerializerOptions()).BuildServiceProvider(validateScopes: true);
        var test = new HandlerTest();
        await test.RunAsync<UsesScoped, Placed>(services, Order);
        Assert.True(Assert.Single(seen).Disposed);

        var result = await test.RunAsync<UsesScoped, Placed>(services, Order);
        Assert.NotSame(seen[0], seen[1]);
        Assert.Contains("\"OrderId\"", Encoding.UTF8.GetString(result.Events[0].Content.Span), StringComparison.Ordinal);
    }

    [Fact]
    public async Task HandlerOfAContainer_MustHandleTheMessage()
    {
        await using var services = new ServiceCollection().AddScoped<ShipOrder>().BuildServiceProvider();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => new HandlerTest().RunAsync<ShipOrder, Shipped>(services, new(Order.OrderId)));
        Assert.Contains("IHandle<Shipped>", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ScheduledMessages_AreSeparateFromTheEventsAndTheStatements()
    {
        var due = new DateTimeOffset(2030, 1, 2, 3, 4, 5, TimeSpan.FromHours(2));
        var (id, other) = (Guid.Empty, Guid.NewGuid());
        var result = await RunAsync(context =>
        {
            context.Publish(new Shipped(Order.OrderId, 1));
            id = context.Schedule(new Shipped(Order.OrderId, 2), due, new() { Headers = new Dictionary<string, object>(StringComparer.Ordinal) { ["tenant"] = "a" } });
            context.Execute($"DELETE FROM carts WHERE order_id = {Order.OrderId}");
            context.CancelScheduled(other);
        });

        Assert.Single(result.Statements);
        Assert.Equal(1, Assert.Single(result.Events).Read<Shipped>().Number);
        var scheduled = Assert.Single(result.Scheduled);
        Assert.Equal((due, id, id), (scheduled.DueAt, scheduled.Event.Id, scheduled.Event.MessageId));
        Assert.Equal(new Shipped(Order.OrderId, 2), scheduled.Event.Read<Shipped>());
        Assert.Equal("a", scheduled.Event.Headers["tenant"]);
        Assert.Equal([other], result.Cancelled);
    }

    public sealed class Locks : IHandleInTransaction<Placed>
    {
        public ValueTask HandleAsync(Placed message, TransactionContext context, CancellationToken ct) => throw new InvalidOperationException("It ran.");
    }

    [Fact]
    public async Task HandlerInATransaction_IsRefused_BecauseItNeedsPostgreSql()
    {
        await using var services = new ServiceCollection().AddScoped<Locks>().BuildServiceProvider();
        var errors = new[]
        {
            await Assert.ThrowsAsync<NotSupportedException>(() => new HandlerTest().RunAsync(new Locks(), Order)),
            await Assert.ThrowsAsync<NotSupportedException>(() => new HandlerTest().RunAsync<Locks, Placed>(services, Order)),
        };
        Assert.All(errors, error => Assert.Contains("needs a real PostgreSQL", error.Message, StringComparison.Ordinal));
    }

    [Fact]
    public async Task RecordedEvent_HasWireNameForFaultedMessage()
    {
        new OutboxWireFormats().Named(typeof(Faulted<Placed>), MessagingNames.Of(typeof(Faulted<Placed>)));
        var fault = new Faulted<Placed>
        {
            FaultedMessageId = Guid.NewGuid(),
            Message = Order,
            Queue = "orders.ship",
            Reason = FaultReason.Failed,
            Attempts = 6,
            FaultedAt = DateTimeOffset.UtcNow,
        };
        var result = await RunAsync(context => context.Publish(fault));
        var recorded = Assert.Single(result.Events);
        Assert.Equal("handler-test.placed.v1.faulted", recorded.Name);
        Assert.Equal(fault.FaultedMessageId, recorded.Read<Faulted<Placed>>().FaultedMessageId);
    }
}
