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

    private RabbitMqDelivery Keyed(ulong tag, int key = 7) => new() { Session = _session, Tag = tag, Key = key };

    private static ulong[] Tags(System.Threading.Channels.Channel<RabbitMqDelivery> buffer)
    {
        var tags = new List<ulong>();
        while (buffer.Reader.TryRead(out var delivery)) tags.Add(delivery.Tag);
        return [.. tags];
    }

    // What waits is dropped once when its session ends, so nobody would take a later one out again.
    [Theory]
    [InlineData("lost")]
    [InlineData("hands nothing out")]
    public void LostSession_RefusesToWait(string how)
    {
        var buffer = System.Threading.Channels.Channel.CreateUnbounded<RabbitMqDelivery>();
        var keys = new KeysInWork(buffer.Writer);
        RabbitMqDelivery first = Keyed(1), waits = Keyed(2), late = Keyed(3);
        Assert.Equal((true, false), (keys.TryBegin(first), keys.TryBegin(waits)));
        if (how == "lost") _session.Lose(null);
        else _session.StopHandingOut();

        // The session refuses it next.
        Assert.True(keys.TryBegin(late));
        Assert.False(_session.TryTake());
        keys.End(late);
        Assert.Equal([waits], keys.DropWaiting());

        keys.End(first);
        Assert.Equal(0, keys.Count);
        Assert.Empty(Tags(buffer));
    }

    [Fact]
    public void Key_GoesFromOneToTheNext_AndTheObjectsServeAgain()
    {
        var buffer = System.Threading.Channels.Channel.CreateUnbounded<RabbitMqDelivery>();
        var keys = new KeysInWork(buffer.Writer);
        RabbitMqDelivery[] all = [Keyed(1), Keyed(2), Keyed(3), Keyed(4), Keyed(5, key: 8)];
        Assert.Equal([true, false, false, false, true], all.Select(keys.TryBegin));
        Assert.Equal(2, keys.Count);
        // It has the key until its end, however often it is asked for.
        Assert.True(keys.TryBegin(all[0]));

        keys.End(all[0]);
        keys.End(all[0]);
        Assert.Equal([2], Tags(buffer));
        Assert.True(keys.TryBegin(all[1]));
        // A new message in the object of the first one comes behind those that wait.
        Assert.False(keys.TryBegin(all[0]));
        keys.End(all[1]);
        Assert.Equal([3], Tags(buffer));
        Assert.Equal([all[3], all[0]], keys.DropWaiting());
        Assert.Empty(keys.DropWaiting());

        // Dropped ones keep nothing of the others.
        Assert.False(keys.TryBegin(all[3]));
        keys.End(all[2]);
        Assert.Equal([4], Tags(buffer));
        keys.End(all[3]);
        keys.End(all[4]);
        Assert.Empty(Tags(buffer));
        Assert.Equal(0, keys.Count);
    }

    // The handler of a repeated delivery does not run, and its message must not stay in the pool.
    [Fact]
    public void Release_KeepsNothingOfAMessageWithAKey()
    {
        var route = new HandlerRoute<Job>(new Handler(), (JsonTypeInfo<Job>)JsonSerializerOptions.Default.GetTypeInfo(typeof(Job))) { KeyOf = _ => 7 };
        var receiver = new RabbitMqReceiver(new ConnectionFactory(), new RabbitMqReceiverOptions { Queue = new RabbitMqQueue("jobs") }, new Dictionary<string, HandlerRoute> { ["job"] = route },
            () => throw new InvalidOperationException("Nothing runs here."), TimeProvider.System, NullLogger.Instance, _bodies);
        var delivery = Keyed(1);
        (delivery.Message, delivery.KeyFailure) = (new Job(1), new InvalidOperationException());
        Assert.True(receiver.Keys!.TryBegin(delivery));
        Assert.Equal(1, receiver.Keys.Count);

        receiver.Release(delivery);

        Assert.Equal((null, null, 0), (delivery.Message, delivery.KeyFailure, receiver.Keys.Count));
    }
}
