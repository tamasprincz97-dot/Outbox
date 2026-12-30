using System.Reflection;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace Princz.Outbox.Test.TestUtils;

/// <summary>
/// A RabbitMQ broker as the publisher sees it, with the faults of docs/design/2026-12-29-step-6-isolation.md: a queue that
/// confirms nothing, a channel that a queue holds, a connection that stands still, and a broker that is silent altogether. Like the
/// real one it stops reading a connection once one channel has more than 32 unanswered messages for one queue.
/// </summary>
internal sealed class ScriptedRabbitMq
{
    internal const int SoftLimit = 32;
    private readonly Lock _gate = new();
    private readonly List<Connection> _connections = [];
    private readonly HashSet<string> _hung = new(StringComparer.Ordinal);

    /// <summary>The queue of a routing key; by default its own name.</summary>
    internal Func<string, string> QueueOf { get; set; } = static key => key;
    /// <summary>The first message to a queue that hangs holds its channel, as with a channel that never sent there.</summary>
    internal bool HungQueuesHoldTheChannel { get; set; }
    /// <summary>Nothing is answered on any connection.</summary>
    internal bool Silent { get; set; }

    internal Connection[] Connections { get { lock (_gate) return [.. _connections]; } }
    /// <summary>Every message that arrived, the check messages left out.</summary>
    internal List<Sent> Sends { get; } = [];
    internal Sent[] SentTo(string key) { lock (_gate) return [.. Sends.Where(s => s.Key == key)]; }

    internal sealed record Sent(Connection On, Channel Through, string Key, Guid Id, ulong Tag);

    internal Task<IConnection> ConnectAsync(CancellationToken ct)
    {
        var connection = new Connection(this);
        lock (_gate) _connections.Add(connection);
        return Task.FromResult(connection.Proxy);
    }

    internal void Hang(params string[] queues) { lock (_gate) _hung.UnionWith(queues); }

    /// <summary>The queue works again: it confirms what it holds, on every connection that is still open.</summary>
    internal void Heal(string queue)
    {
        Channel[] channels;
        lock (_gate)
        {
            _hung.Remove(queue);
            channels = [.. _connections.SelectMany(static c => c.Channels)];
            foreach (var channel in channels) channel.Held = false;
            foreach (var connection in _connections) connection.Still = false;
        }
        foreach (var channel in channels) channel.Answer();
    }

    private static T Proxied<T, TProxy>(Func<MethodInfo, object?[], object?> invoke) where T : class where TProxy : DispatchProxy
    {
        var proxy = DispatchProxy.Create<T, TProxy>();
        ((Forwarding)(object)proxy).Handler = invoke;
        return proxy;
    }

    public class Forwarding : DispatchProxy
    {
        internal Func<MethodInfo, object?[], object?> Handler = null!;
        protected override object? Invoke(MethodInfo? method, object?[]? args) => Handler(method!, args ?? []);
    }

    internal sealed class Connection
    {
        private readonly ScriptedRabbitMq _broker;
        private readonly List<Delegate> _shutdown = [], _blocked = [], _unblocked = [];

        internal Connection(ScriptedRabbitMq broker)
        {
            _broker = broker;
            Proxy = Proxied<IConnection, Forwarding>(Invoke);
        }

        internal IConnection Proxy { get; }
        internal List<Channel> Channels { get; } = [];
        internal volatile bool Open = true;
        /// <summary>The broker has stopped reading this connection.</summary>
        internal volatile bool Still;

        internal async Task BlockAsync(string reason)
        {
            foreach (var handler in _blocked.ToArray()) await ((AsyncEventHandler<ConnectionBlockedEventArgs>)handler)(this, new ConnectionBlockedEventArgs(reason));
        }

        private object? Invoke(MethodInfo method, object?[] args)
        {
            switch (method.Name)
            {
                case "get_IsOpen": return Open;
                case "CreateChannelAsync": return CreateAsync((CancellationToken)args[^1]!);
                case "CloseAsync": return CloseAsync();
                case "DisposeAsync": return new ValueTask(CloseAsync());
                case "add_ConnectionShutdownAsync": _shutdown.Add((Delegate)args[0]!); return null;
                case "add_ConnectionBlockedAsync": _blocked.Add((Delegate)args[0]!); return null;
                case "add_ConnectionUnblockedAsync": _unblocked.Add((Delegate)args[0]!); return null;
            }
            return method.Name.StartsWith("remove_", StringComparison.Ordinal) ? null : throw new NotSupportedException(method.Name);
        }

        private async Task<IChannel> CreateAsync(CancellationToken ct)
        {
            if (!Open) throw new InvalidOperationException("The connection is closed.");
            if (Still) await Task.Delay(Timeout.Infinite, ct);
            var channel = new Channel(_broker, this);
            lock (_broker._gate) Channels.Add(channel);
            return channel.Proxy;
        }

        private async Task CloseAsync()
        {
            if (!Open) return;
            Open = false;
            Channel[] channels;
            lock (_broker._gate) channels = [.. Channels];
            foreach (var channel in channels) await channel.ShutDownAsync(new ShutdownEventArgs(ShutdownInitiator.Application, 200, "closed"));
        }
    }

    internal sealed class Channel
    {
        private readonly ScriptedRabbitMq _broker;
        private readonly Connection _connection;
        private readonly List<Delegate> _acks = [], _nacks = [], _returns = [], _shutdown = [];
        private readonly SortedDictionary<ulong, string> _unanswered = [];
        private readonly List<TaskCompletionSource> _questions = [];
        private ulong _next = 1;

        internal Channel(ScriptedRabbitMq broker, Connection connection)
        {
            (_broker, _connection) = (broker, connection);
            Proxy = Proxied<IChannel, Forwarding>(Invoke);
        }

        internal IChannel Proxy { get; }
        internal volatile bool Open = true;
        internal volatile bool Held;
        internal int MostUnanswered { get; private set; }
        /// <summary>The client takes no message until this completes.</summary>
        internal volatile TaskCompletionSource? Full;

        private object? Invoke(MethodInfo method, object?[] args)
        {
            switch (method.Name)
            {
                case "get_IsOpen": return Open;
                case "get_IsClosed": return !Open;
                case "GetNextPublishSequenceNumberAsync": return new ValueTask<ulong>(_next);
                case "BasicQosAsync": return AskAsync();
                case "BasicPublishAsync": return PublishAsync(args);
                case "CloseAsync": return ShutDownAsync(new ShutdownEventArgs(ShutdownInitiator.Application, 200, "closed"));
                case "DisposeAsync": return new ValueTask(ShutDownAsync(new ShutdownEventArgs(ShutdownInitiator.Application, 200, "closed")));
                case "add_BasicAcksAsync": _acks.Add((Delegate)args[0]!); return null;
                case "add_BasicNacksAsync": _nacks.Add((Delegate)args[0]!); return null;
                case "add_BasicReturnAsync": _returns.Add((Delegate)args[0]!); return null;
                case "add_ChannelShutdownAsync": _shutdown.Add((Delegate)args[0]!); return null;
            }
            throw new NotSupportedException(method.Name);
        }

        private bool Reads => Open && !Held && !_connection.Still && !_broker.Silent;

        private Task AskAsync()
        {
            lock (_broker._gate)
            {
                if (Reads) return Task.CompletedTask;
                var question = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _questions.Add(question);
                return question.Task;
            }
        }

        private async ValueTask PublishAsync(object?[] args)
        {
            if (Full is { } full) await full.Task.WaitAsync((CancellationToken)args[^1]!);
            var key = args[1] is CachedString cached ? cached.Value : (string)args[1]!;
            var check = key.StartsWith("princz.outbox.check.", StringComparison.Ordinal);
            lock (_broker._gate)
            {
                if (!Open) throw new InvalidOperationException("The channel is closed.");
                var tag = _next++;
                if (!check) _broker.Sends.Add(new Sent(_connection, this, key, Guid.Parse(((IReadOnlyBasicProperties)args[3]!).MessageId!), tag));
                _unanswered.Add(tag, check ? "" : _broker.QueueOf(key));
                MostUnanswered = Math.Max(MostUnanswered, _unanswered.Count);
                if (_broker._hung.Contains(_unanswered[tag]))
                {
                    if (_broker.HungQueuesHoldTheChannel) Held = true;
                    if (_unanswered.Values.Count(queue => queue == _unanswered[tag]) > SoftLimit) _connection.Still = true;
                }
            }
            Answer();
        }

        /// <summary>Confirms, on another thread as the client does, what a working queue holds; a channel or connection that is held stays silent.</summary>
        internal void Answer()
        {
            ulong[] tags;
            TaskCompletionSource[] questions;
            lock (_broker._gate)
            {
                if (!Reads) return;
                tags = [.. _unanswered.Where(each => !_broker._hung.Contains(each.Value)).Select(static each => each.Key)];
                foreach (var tag in tags) _unanswered.Remove(tag);
                questions = [.. _questions];
                _questions.Clear();
            }
            foreach (var question in questions) question.TrySetResult();
            if (tags.Length == 0) return;
            _ = Task.Run(async () =>
            {
                foreach (var tag in tags)
                    foreach (var handler in _acks.ToArray()) await ((AsyncEventHandler<BasicAckEventArgs>)handler)(this, new BasicAckEventArgs(tag, multiple: false));
            });
        }

        /// <summary>Confirms one number, whatever the broker holds.</summary>
        internal async Task AckAsync(ulong tag)
        {
            foreach (var handler in _acks.ToArray()) await ((AsyncEventHandler<BasicAckEventArgs>)handler)(this, new BasicAckEventArgs(tag, multiple: false));
        }

        internal async Task ShutDownAsync(ShutdownEventArgs reason)
        {
            TaskCompletionSource[] questions;
            lock (_broker._gate)
            {
                if (!Open) return;
                Open = false;
                questions = [.. _questions];
                _questions.Clear();
            }
            foreach (var question in questions) question.TrySetException(new RabbitMQ.Client.Exceptions.OperationInterruptedException(reason));
            foreach (var handler in _shutdown.ToArray()) await ((AsyncEventHandler<ShutdownEventArgs>)handler)(this, reason);
        }
    }
}
