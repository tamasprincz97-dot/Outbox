using Npgsql;
using Princz.Messaging;
using Princz.Outbox.Test.TestUtils;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

// IHandlerFilter around IHandleInTransaction<T>.
public sealed partial class TransactionHandlerTests
{
    [Fact]
    public async Task Filter_WorksInTheTransactionOfTheHandler_AndASkippedMessageIsDone()
    {
        await using var source = Source();
        using var processor = Processor(source, (_, context, _) =>
        {
            context.Publish(new JobDone(context.MessageId));
            return default;
        });
        _route.Filters = TestFilter.Around("q", async (message, context, next) =>
        {
            Assert.Null(context.Recording);
            await SqlAsync(context.Transaction!, $"INSERT INTO tx_effects VALUES ('{context.MessageId}', 1)");
            if (((Job)message).Number == 0) await next.InvokeAsync();
            else context.Skip("not ours");
        });
        var group = Group(2);

        await processor.ProcessAsync(group, default);

        AssertSettled(group, Settlement.Acknowledge, Settlement.Acknowledge);
        Assert.Equal([0], _calls);
        Assert.Equal((1, 1, 1), await StoredAsync(group[0]));
        Assert.Equal((1, 1, 0), await StoredAsync(group[1]));
    }

    [Fact]
    public async Task ErrorThatAFilterCatches_RollsBackTheFilterAndTheHandler()
    {
        await using var source = Source();
        using var processor = Processor(source, async (job, context, ct) =>
        {
            await WriteAsync(job, context, ct);
            throw new FormatException();
        });
        _route.Filters = TestFilter.Around("q", async (_, context, next) =>
        {
            await SqlAsync(context.Transaction!, $"INSERT INTO tx_effects VALUES ('{context.MessageId}', 1)");
            try { await next.InvokeAsync(); }
            catch (FormatException) { }
        });
        var group = Group(1);

        await processor.ProcessAsync(group, default);

        AssertSettled(group, Settlement.Reject);
        await AssertStoredAsync(group, 0);
    }

    // It is tried again, and the filter with it.
    [Fact]
    public async Task DeadlockThatAFilterReplaces_IsStillTriedAgain()
    {
        await using var source = Source();
        using var processor = Processor(source, (job, context, ct) => _calls.Count == 1
            ? throw new PostgresException("deadlock", "ERROR", "ERROR", PostgresErrorCodes.DeadlockDetected) : WriteAsync(job, context, ct));
        _route.Filters = TestFilter.Around("q", async (_, _, next) =>
        {
            try { await next.InvokeAsync(); }
            catch (PostgresException e) { throw new NotSupportedException(e.Message); }
        });
        var group = Group(1);

        await processor.ProcessAsync(group, default);

        AssertSettled(group, Settlement.Acknowledge);
        Assert.Equal(2, _calls.Count);
        await AssertStoredAsync(group, 1);
    }
}
