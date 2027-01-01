using Princz.Messaging;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

// A filter that needs the scope of the handler.
public sealed partial class MessagingHostTests
{
    public sealed class EvenOnly(Seen seen, Unit unit) : IHandlerFilter
    {
        public async ValueTask InvokeAsync<T>(T message, FilterContext context, HandlerNext next, CancellationToken ct)
        {
            seen.Calls.Enqueue((this, unit));
            if (message is Placed { Number: var number } && number % 2 != 0) context.Skip("odd");
            else await next.InvokeAsync();
        }
    }

    public sealed class KeepPlaced(Seen seen, Unit unit) : IHandleInTransaction<Placed>
    {
        public ValueTask HandleAsync(Placed message, TransactionContext context, CancellationToken ct)
        {
            seen.Calls.Enqueue((this, unit));
            context.Publish(new Shipped(message.Order));
            return ValueTask.CompletedTask;
        }
    }

    [Fact]
    public async Task FilterWithAScope_RunsAroundEveryHandler_AndSharesItsServices()
    {
        using var host = Host(m => m.Use<EvenOnly>().AddHandler<ShipPlaced>().AddHandler<KeepPlaced>().AddHandler<TellCustomer>());
        await host.StartAsync();
        var orders = await PublishAsync(host, 10);

        // Each even order is shipped by one handler, which needs no scope itself, and kept by the other. Both tell the customer.
        await EffectsAsync("told", 10);
        await host.StopAsync();

        Guid[] even = [.. orders.Where((_, number) => number % 2 == 0).Order()];
        Assert.Equal(even, (await OrdersAsync("shipped")).Order());
        Assert.Equal(even, (await OrdersAsync("told")).Distinct().Order());
        // Two handlers of ten orders, and one of ten events.
        Assert.Equal(30, _seen.Calls.Count(call => call.Handler is EvenOnly));
        var kept = _seen.Calls.Where(call => call.Handler is KeepPlaced).ToArray();
        Assert.Equal(5, kept.Length);
        Assert.All(kept, call => Assert.Contains(_seen.Calls, other => other.Handler is EvenOnly && other.Unit == call.Unit));
    }
}
