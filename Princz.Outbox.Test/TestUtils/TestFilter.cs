using Princz.Messaging;

namespace Princz.Outbox.Test.TestUtils;

/// <summary>A filter from a lambda.</summary>
internal sealed class TestFilter(Func<object, FilterContext, HandlerNext, ValueTask> invoke) : IHandlerFilter
{
    public ValueTask InvokeAsync<T>(T message, FilterContext context, HandlerNext next, CancellationToken ct) => invoke(message!, context, next);

    internal static HandlerFilters Around(string queue, params Func<object, FilterContext, HandlerNext, ValueTask>[] filters) =>
        new(queue, [.. filters.Select(filter => (typeof(TestFilter), (IHandlerFilter?)new TestFilter(filter)))]);
}
