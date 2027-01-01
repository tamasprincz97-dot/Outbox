using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using Microsoft.Extensions.Logging;
using Npgsql;
using Princz.Messaging;
using Princz.Outbox.Test.TestUtils;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

// IHandlerFilter around IHandle<T>.
public sealed partial class GroupProcessorTests
{
    private static readonly AsyncLocal<string?> Ambient = new();

    [Fact]
    public async Task Filters_RunInTheirOrder_AndTheHandlerSeesWhatTheySet()
    {
        var steps = new ConcurrentQueue<string>();
        await using var source = Source();
        using var processor = Processor(source, (work, context) =>
        {
            steps.Enqueue($"handler {work.Number} {Ambient.Value}");
            Record(work, context);
        });
        _route.Filters = TestFilter.Around("q",
            async (message, context, next) =>
            {
                Ambient.Value = $"{((Work)message).Number}-{context.HandlerType.Name}-{context.MessageId == context.Recording!.MessageId}-{context.Transaction is null}";
                steps.Enqueue("outer");
                await next.InvokeAsync();
                steps.Enqueue("outer done");
            },
            async (_, _, next) =>
            {
                steps.Enqueue("inner");
                await Task.Yield();
                await next.InvokeAsync();
                steps.Enqueue("inner done");
            });
        var group = Group(2);

        await processor.ProcessAsync(group, default);

        Assert.Equal(["outer", "inner", "handler 0 0-Handler-True-True", "inner done", "outer done", "outer", "inner", "handler 1 1-Handler-True-True", "inner done", "outer done"], steps);
        AssertSettled(group, Settlement.Acknowledge, Settlement.Acknowledge);
        await AssertStoredAsync(group, 0, 1);
    }

    // Otherwise what the handler began would be committed and its message acknowledged.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ErrorThatAFilterCatches_StillFailsItsMessage_AndNoOther(bool replaces)
    {
        var seen = new ConcurrentQueue<Type>();
        var log = new FilterLog();
        await using var source = Source();
        using var processor = Processor(source, (work, context, _) =>
        {
            Record(work, context);
            return work.Number == 1 ? throw new FormatException() : default;
        }, logger: log);
        _route.Filters = TestFilter.Around("q",
            async (_, _, next) =>
            {
                try { await next.InvokeAsync(); }
                catch (Exception e)
                {
                    seen.Enqueue(e.GetType());
                    throw;
                }
            },
            async (_, _, next) =>
            {
                try { await next.InvokeAsync(); }
                catch (FormatException) when (!replaces) { }
                catch (FormatException e) { throw new NotSupportedException("other", e); }
            });
        var group = Group(3);

        await processor.ProcessAsync(group, default);

        AssertSettled(group, Settlement.Acknowledge, Settlement.Reject, Settlement.Acknowledge);
        await AssertStoredAsync(group, 0, 2);
        Assert.Equal([typeof(FormatException)], seen);
        Assert.IsType<FormatException>(Assert.Single(log.Errors));
    }

    // A healthy message must not use up its attempts while the database is away.
    [Fact]
    public async Task OutageThatAFilterCatches_StillReturnsTheGroupUncounted()
    {
        await using var source = Source();
        using var processor = Processor(source, (_, _, _) => throw new NpgsqlException("lost", new IOException()), new() { Outage = TimeSpan.Zero });
        _route.Filters = TestFilter.Around("q", async (_, _, next) =>
        {
            try { await next.InvokeAsync(); }
            catch (NpgsqlException e) { throw new InvalidOperationException(e.Message); }
        });
        var group = Group(2);

        await processor.ProcessAsync(group, default);

        AssertSettled(group, Settlement.Return, Settlement.Return);
        Assert.Equal(0, await StoredMarkersAsync(group));
    }

    [Theory]
    [InlineData("twice", "once")]
    [InlineData("never", "Skip")]
    [InlineData("not awaited", "Await")]
    [InlineData("next after Skip", "skipped")]
    [InlineData("Skip after next", "Skip")]
    [InlineData("Skip twice", "Skip")]
    public async Task MisuseInAFilter_FailsItsMessage_AndSaysWhy(string misuse, string advice)
    {
        var log = new FilterLog();
        await using var source = Source();
        using var processor = Processor(source, async (work, context, _) =>
        {
            // One that is not awaited must have ended before the next message gets the context.
            if (work.Number == 1) await Task.Delay(50);
            Record(work, context);
        }, logger: log);
        _route.Filters = TestFilter.Around("q", async (message, context, next) =>
        {
            if (((Work)message).Number != 1) await next.InvokeAsync();
            else
            {
                // Caught, and it fails all the same.
                try { await MisuseAsync(context, next); }
                catch (InvalidOperationException) { }
            }
        });
        var group = Group(3);

        await processor.ProcessAsync(group, default);

        AssertSettled(group, Settlement.Acknowledge, Settlement.Reject, Settlement.Acknowledge);
        await AssertStoredAsync(group, 0, 2);
        Assert.Contains(advice, Assert.IsType<InvalidOperationException>(Assert.Single(log.Errors)).Message, StringComparison.Ordinal);

        async ValueTask MisuseAsync(FilterContext context, HandlerNext next)
        {
            switch (misuse)
            {
                case "twice": await next.InvokeAsync(); await next.InvokeAsync(); break;
                case "not awaited": _ = next.InvokeAsync().AsTask(); break;
                case "next after Skip": context.Skip("no"); await next.InvokeAsync(); break;
                case "Skip after next": await next.InvokeAsync(); context.Skip("no"); break;
                case "Skip twice": context.Skip("no"); context.Skip("no"); break;
            }
        }
    }

    [Fact]
    public async Task NextOfAnEarlierMessage_IsRefused_AndChangesNothingForThisOne()
    {
        HandlerNext? kept = null;
        await using var source = Source();
        using var processor = Processor(source, Record);
        _route.Filters = TestFilter.Around("q", async (_, _, next) =>
        {
            if (kept is { } earlier) await Assert.ThrowsAsync<InvalidOperationException>(async () => await earlier.InvokeAsync());
            else kept = next;
            await next.InvokeAsync();
        });
        var group = Group(2);

        await processor.ProcessAsync(group, default);

        AssertSettled(group, Settlement.Acknowledge, Settlement.Acknowledge);
        Assert.Equal([0, 1], _calls);
        await AssertStoredAsync(group, 0, 1);
    }

    [Fact]
    public async Task SkippedMessage_IsDoneWithoutItsHandler_AndCountedOnce()
    {
        var queue = $"filters-{Guid.NewGuid()}";
        long counted = 0;
        using var listener = new MeterListener
        {
            InstrumentPublished = static (instrument, l) => { if (instrument.Name == "inbox.messages_skipped") l.EnableMeasurementEvents(instrument); },
        };
        listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
        {
            foreach (var tag in tags)
                if (tag is { Key: "messaging.destination.name", Value: string name } && name == queue) Interlocked.Add(ref counted, value);
        });
        listener.Start();
        var log = new FilterLog();
        await using var source = Source();
        using var processor = Logged(source, log);
        _route.Filters = TestFilter.Around(queue, (message, context, next) =>
        {
            if (((Work)message).Number != 1) return next.InvokeAsync();
            // What a filter records is committed with the marker.
            Record((Work)message, context.Recording!);
            context.Skip("not ours");
            return default;
        });
        var group = Group(3);
        group.Add(Copy(group[1]));

        await processor.ProcessAsync(group, default);

        AssertSettled(group, Settlement.Acknowledge, Settlement.Acknowledge, Settlement.Acknowledge, Settlement.Acknowledge);
        Assert.Equal([0, 2], _calls);
        await AssertStoredAsync(group[..3], 0, 1, 2);
        Assert.Equal(1, counted);
        Assert.Contains("not ours", Assert.Single(log.Lines), StringComparison.Ordinal);

        List<Delivery> again = [Copy(group[1])];
        await processor.ProcessAsync(again, default);
        Assert.True(again[0].Duplicate);
        Assert.Equal(1, counted);
        await AssertStoredAsync(group[..3], 0, 1, 2);
    }

    // What the filter recorded is refused by the database, so nothing was skipped.
    [Fact]
    public async Task SkipThatCannotBeCommitted_IsAFailure_AndNotCounted()
    {
        var log = new FilterLog();
        await using var source = Source();
        using var processor = Logged(source, log);
        _route.Filters = TestFilter.Around("q", (_, context, _) =>
        {
            context.Recording!.Execute($"INSERT INTO group_effects VALUES ({context.MessageId}, {-1}, {null as string})");
            context.Skip("not ours");
            return default;
        });
        var group = Group(1);

        await processor.ProcessAsync(group, default);

        AssertSettled(group, Settlement.Reject);
        Assert.DoesNotContain(log.Lines, line => line.Contains("not ours", StringComparison.Ordinal));
    }

    [Fact]
    public async Task UnreadableMessage_NeverReachesAFilter()
    {
        var reached = 0;
        await using var source = Source();
        using var processor = Processor(source, Record);
        _route.Filters = TestFilter.Around("q", (_, _, next) =>
        {
            reached++;
            return next.InvokeAsync();
        });
        var group = Group(1);
        group[0].Body = "{"u8.ToArray();

        await processor.ProcessAsync(group, default);

        AssertSettled(group, Settlement.DeadLetter);
        Assert.Equal(0, reached);
    }

    private sealed class PassingFilter : IHandlerFilter
    {
        public ValueTask InvokeAsync<T>(T message, FilterContext context, HandlerNext next, CancellationToken ct) => next.InvokeAsync();
    }

    // A filter that does not wait costs no memory. Both arms here, so that the version of Npgsql does not matter.
    [Fact]
    public async Task FilterThatOnlyGoesOn_AllocatesNothingForAMessage()
    {
        await using var source = Source(maxAutoPrepare: 20);
        using var processor = Processor(source, static (work, context) => Record(work, context), count: false);
        var without = await MeasureAsync();
        _route.Filters = new("q", [(typeof(PassingFilter), new PassingFilter())]);
        var with = await MeasureAsync();
        output.WriteLine($"{without:F0} B without a filter, {with:F0} B with one");
        Assert.InRange(with - without, double.MinValue, 24);

        async Task<double> MeasureAsync()
        {
            var lowest = double.MaxValue;
            for (var sample = 0; sample < 6; sample++)
            {
                var groups = Enumerable.Range(0, 100).Select(_ => Group(16)).ToArray();
                var before = GC.GetTotalAllocatedBytes(precise: true);
                foreach (var group in groups) await processor.ProcessAsync(group, default);
                lowest = Math.Min(lowest, (GC.GetTotalAllocatedBytes(precise: true) - before) / 1_600d);
            }
            return lowest;
        }
    }

    private GroupProcessor Logged(NpgsqlDataSource source, ILogger logger) => Processor(source, (work, context, _) =>
    {
        Record(work, context);
        return default;
    }, logger: logger);

    private sealed class FilterLog : ILogger
    {
        public ConcurrentQueue<string> Lines { get; } = new();

        public ConcurrentQueue<Exception> Errors { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            Lines.Enqueue(formatter(state, exception));
            if (exception is not null) Errors.Enqueue(exception);
        }
    }
}
