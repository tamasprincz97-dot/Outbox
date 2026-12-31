using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.Logging.Abstractions;
using Princz.Messaging;
using Princz.Messaging.RabbitMq;
using Princz.Outbox.Test.TestUtils;
using RabbitMQ.Client;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

/// <summary>
/// The moments of a <see cref="RabbitMqSession"/> that a real broker cannot be made to hit: a loss while a body is copied, a delivery during
/// the end, and a loss in the middle of the answers. The rest is in <see cref="RabbitMqReceiverTests"/>.
/// </summary>
public sealed class RabbitMqSessionTests
{
    private sealed record Job(int Number);

    private sealed class Handler : IHandle<Job>
    {
        public ValueTask HandleAsync(Job message, MessageContext context, CancellationToken ct) => throw new InvalidOperationException("Nothing runs here.");
    }

    private readonly CountingArrayPool _bodies = new();
    private readonly List<string> _answers = [];
    private readonly RabbitMqSession _session;
    // Runs when the session has sent an answer.
    private Action? _answered;

    public RabbitMqSessionTests()
    {
        var json = (JsonTypeInfo<Job>)JsonSerializerOptions.Default.GetTypeInfo(typeof(Job));
        var receiver = new RabbitMqReceiver(new ConnectionFactory(), new RabbitMqReceiverOptions { Queue = new RabbitMqQueue("jobs") },
            new Dictionary<string, HandlerRoute> { ["job"] = new HandlerRoute<Job>(new Handler(), json) },
            () => throw new InvalidOperationException("Nothing runs here."), TimeProvider.System, NullLogger.Instance, _bodies);
        _session = new RabbitMqSession(Proxied<IConnection>(), Proxied<IChannel>(), receiver);
    }

    private T Proxied<T>() where T : class
    {
        var proxy = DispatchProxy.Create<T, ScriptedRabbitMq.Forwarding>();
        ((ScriptedRabbitMq.Forwarding)(object)proxy).Handler = (method, args) =>
        {
            if (method.Name is "BasicAckAsync" or "BasicNackAsync" or "BasicRejectAsync")
            {
                _answers.Add($"{method.Name[..^5]} {string.Join(' ', args.SkipLast(1))}");
                _answered?.Invoke();
            }
            return method.ReturnType == typeof(Task) ? Task.CompletedTask : method.ReturnType == typeof(bool) ? true
                : method.ReturnType == typeof(void) || method.ReturnType == typeof(ValueTask) ? method.ReturnType == typeof(void) ? null : default(ValueTask)
                : throw new NotSupportedException(method.Name);
        };
        return proxy;
    }

    private Task DeliverAsync(ulong tag) => _session.HandleBasicDeliverAsync("consumer", tag, false, "job", "",
        new BasicProperties { MessageId = Guid.NewGuid().ToString(), Type = "job" }, "{}"u8.ToArray());

    [Fact]
    public async Task ChannelLostWhileABodyIsCopied_GivesItsArrayBack()
    {
        await DeliverAsync(1);
        _bodies.Lent = () => _session.Lose(null);

        await DeliverAsync(2);

        // The first one waits for a worker.
        Assert.Equal((1, 0), (_bodies.Held, _bodies.WrongReturns));
        Assert.Empty(_answers);
    }

    [Fact]
    public async Task DeliveryDuringTheEnd_KeepsNoArray_AndGoesBackUncounted()
    {
        await DeliverAsync(1);
        Assert.True(_session.TryTake());
        using var abort = new CancellationTokenSource();
        var end = _session.EndAsync(TimeSpan.Zero, abort.Token);

        await DeliverAsync(2);
        var held = _bodies.Held;
        await abort.CancelAsync();
        await end;

        Assert.Equal((1, 0), (held, _bodies.WrongReturns));
        Assert.Equal(["BasicNack 2 True True"], _answers);
    }

    [Fact]
    public async Task ChannelLostBetweenARejectAndAnAcknowledgement_IsNotWrittenToAgain()
    {
        var group = new List<Delivery>
        {
            new RabbitMqDelivery { Session = _session, Tag = 1, Settlement = Settlement.Reject },
            new RabbitMqDelivery { Session = _session, Tag = 2, Settlement = Settlement.Acknowledge },
        };
        Assert.True(_session.TryTake() && _session.TryTake());
        _answered = () => _session.Lose(null);

        await _session.SettleAsync(group, 0, 2);

        Assert.Equal(["BasicReject 1 True"], _answers);
    }
}
