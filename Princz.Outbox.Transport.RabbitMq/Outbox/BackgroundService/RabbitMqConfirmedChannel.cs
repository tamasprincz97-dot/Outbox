using System.Numerics;
using System.Runtime.CompilerServices;
using System.Threading.Tasks.Sources;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using RabbitMQ.Client.Exceptions;

namespace Princz.Outbox.Transport.RabbitMq;

/// <summary>
/// A channel with publisher confirmations whose sends wait for their own confirm. The client's per-message tracking
/// allocates a completion source, a dictionary node and a sequence-number header for every send; here tracking is off (the
/// client then adds no header), each send borrows a reusable waiter keyed by its sequence number, and one multiple-ack
/// settles a whole range.
/// </summary>
/// <remarks>
/// Failures keep the client's exception types: a nack is a <see cref="PublishException"/>, an unroutable mandatory send a
/// <see cref="PublishReturnException"/> and a closed channel an <see cref="OperationInterruptedException"/>, except a 404 with a
/// wire format's message in flight, which is a <see cref="RabbitMqFormatDestinationException"/>.
/// </remarks>
// The send lock is never disposed. SemaphoreSlim.Dispose does not wake a queued sender (it would wait until its token fires),
// and a late publish would throw ObjectDisposedException instead of reporting the closed channel. Without AvailableWaitHandle
// the semaphore holds no kernel handle, so leaving it to the GC releases nothing.
#pragma warning disable CA1001 // See above: the send lock is deliberately not disposed.
internal sealed class RabbitMqConfirmedChannel
#pragma warning restore CA1001
{
    private readonly System.Threading.Lock _gate = new();
    internal const int InitialPendingSlots = 64;
    // Unconfirmed sends by the low bits of their sequence number, which are consecutive on a channel. A slot holding another
    // number is not this one's: every lookup checks the waiter's own number. Arm grows the ring when a slot is taken by a
    // send still waited for, and moves a send whose sender stopped waiting to _late. A send is set aside only after its
    // deadline, so the ring grows by the numbers sent within one deadline and then stops, however long the destination
    // stays silent.
    // ponytail: the ring only grows, to the largest window seen; it never shrinks.
    private ConfirmWaiter?[] _pending = new ConfirmWaiter?[InitialPendingSlots];
    // Abandoned sends that Arm met in the ring, by sequence number, until the broker answers them or the channel shuts down.
    // Made when first needed; while it is empty, a lookup that misses the ring costs one more check.
    private Dictionary<ulong, ConfirmWaiter>? _late;
    private readonly Stack<ConfirmWaiter> _free = new();
    // Reading the next sequence number and sending must not interleave with another send on this channel.
    // ponytail: one send at a time per channel; the client serializes frame writes per connection anyway.
    // A queued sender leaves on its own token (OperationCanceledException). Release hands the lock to the oldest waiter and runs
    // its continuation asynchronously. A release without a hold throws SemaphoreFullException, so every path pairs exactly.
    private readonly SemaphoreSlim _send = new(1, 1);
    private ShutdownEventArgs? _closed;
    // The close was a 404 with a wire format's message in flight: a later send on this channel is interrupted, not an outage.
    private bool _closedByFormat;
    // Every sequence number up to here has been settled by a multiple-ack, so the next one starts after it.
    private ulong _settledThrough;
    // Fixed for the publisher that owns this channel: its ZeroCopyBody option.
    private readonly bool _zeroCopy;
    // Unanswered sends by destination, under _gate. A quorum queue without a majority answers nothing, and past 32 unanswered
    // messages for one queue on one channel (quorum_commands_soft_limit) RabbitMQ stops reading the whole connection. A
    // destination that has a send past its sender's deadline is held below that: at most MaxUnanswered unanswered sends of
    // its own, and none more once the channel holds MaxAbandoned such sends, which leaves room for one window of the
    // dispatcher (PublishParallelism 16) when two routing keys lead to one queue. A destination without such a send is never
    // refused, so a busy healthy one keeps its rate. A late answer lowers the counts, and the destination comes back.
    // Known limit: a destination is an exchange and routing key, not a queue; the publisher does not know the bindings.
    // Several keys bound to one hanging queue each start without such a send, so together they can pass 32: 16 past
    // their deadline on one key, a window of 16 on a second key, then one more on a third. On three RabbitMQ 4.4 nodes,
    // three keys with 16 each stopped the connection within about 3 s, healthy queue included, until the majority was
    // back. Refusing every destination without an answer would hold back a healthy new one as long as the queue hangs.
    // Isolation by queue or by connection belongs to a later step.
    // ponytail: entries are never removed, one per destination the channel has sent to.
    private readonly Dictionary<(string Exchange, string RoutingKey), Destination> _destinations = [];
    private int _abandoned;
    // All unanswered sends of the channel, for the publisher that isolates destinations: it holds every channel below 32, because
    // it does not know which destinations share a queue.
    private int _unanswered;
    // The last question to the broker on this channel; at most one is open.
    private Task? _question;
    internal const int MaxUnanswered = 31;
    internal const int MaxAbandoned = 16;

    // The publish number of a message with an outside id, as a signed 64-bit integer: the client refuses an unsigned one.
    internal const string SequenceHeader = "MT-Outbox-Seq";
    private static readonly Action<ILogger, string?, ulong?, string, string, Exception?> LogUnmatchedReturn =
        LoggerMessage.Define<string?, ulong?, string, string>(LogLevel.Warning, new EventId(2, "RabbitMqUnmatchedReturn"),
            "RabbitMQ returned a message (message-id {MessageId}, publish number {Sequence}) to exchange '{Exchange}' with routing key '{RoutingKey}' that fits no message in flight; it is counted in outbox.unmatched_returns.");
    private readonly ILogger _logger;

    internal RabbitMqConfirmedChannel(IChannel channel, bool zeroCopy, ILogger? logger = null)
    {
        Channel = channel;
        _logger = logger ?? NullLogger.Instance;
        _zeroCopy = zeroCopy;
        channel.BasicAcksAsync += OnAckAsync;
        channel.BasicNacksAsync += OnNackAsync;
        channel.BasicReturnAsync += OnReturnAsync;
        channel.ChannelShutdownAsync += OnShutdownAsync;
    }

    internal IChannel Channel { get; }

    /// <summary>
    /// False once the channel has shut down, even after connection recovery reopens it: the reopened channel numbers its
    /// publishes from 1 again, and this object's confirm state belongs to the old numbering. The publisher replaces it.
    /// </summary>
    internal bool IsOpen => Volatile.Read(ref _closed) is null && Channel.IsOpen;

    /// <summary>Sends the broker has not answered, those whose sender stopped waiting included.</summary>
    internal int Unanswered => Volatile.Read(ref _unanswered);
    internal int Abandoned => Volatile.Read(ref _abandoned);

    /// <summary>For tests: the size of the ring of unconfirmed sends.</summary>
    internal int PendingSlots => Volatile.Read(ref _pending).Length;

    internal static CreateChannelOptions Options => new(publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: false);

    /// <summary>
    /// Held while sending. A caller that sends a run of messages itself takes it once, reads the channel's next sequence
    /// number once and gives each message the following number through <see cref="Arm"/>: nothing else sends meanwhile.
    /// </summary>
    internal SemaphoreSlim SendLock => _send;

    /// <summary>
    /// Hands an armed message to the client. With zero-copy on and a leased message, the client reads the batch's memory
    /// until the body is on the wire and then releases the hold; from the call on, the client owns that hold, also when the
    /// call throws. Otherwise the client copies the body before the returned send completes. A MassTransit envelope is the
    /// waiter's own buffer and is always copied.
    /// </summary>
    internal ValueTask PublishAsync(CachedString exchange, CachedString routingKey, ConfirmWaiter waiter, in OutboxStoredMessage message,
        CancellationToken ct)
    {
        // Without the flag only for a type with AllowNoSubscribers on a named exchange: to a queue (the default exchange) the
        // broker would confirm a message to a queue that does not exist, so there the flag stays.
        var mandatory = exchange.Value.Length == 0 || !MessageTypeHelper.AllowsNoSubscribers(message.TypeId);
        // ponytail: an envelope never takes the zero-copy path; pass an IMemoryOwner over the waiter's buffer if the copy shows up.
        if (waiter.HasEnvelope) return Channel.BasicPublishAsync(exchange, routingKey, mandatory, waiter.Properties, waiter.Envelope, ct);
        // Taken last, so nothing can throw between the hold and the call that takes it over.
        var owner = _zeroCopy ? message.ContentLease?.Retain() : null;
        return owner is null
            ? Channel.BasicPublishAsync(exchange, routingKey, mandatory, waiter.Properties, message.Content, ct)
            : Channel.BasicPublishAsync(exchange, routingKey, mandatory, waiter.Properties, message.Content, owner, ct);
    }

    /// <summary>
    /// Completes when the broker confirms this message. The properties must stay valid until then, and so must the memory
    /// unless the client holds it through the message's lease.
    /// </summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    internal async ValueTask SendAsync(CachedString exchange, CachedString routingKey, string contentType, string? contentEncoding,
        string type, RabbitMqWireFormat? wire, OutboxStoredMessage message, CancellationToken ct)
    {
        ConfirmWaiter waiter;
        await _send.WaitAsync(ct);
        try
        {
            var sequence = await Channel.GetNextPublishSequenceNumberAsync(ct);
            waiter = Arm(sequence, exchange, routingKey, message, contentType, contentEncoding, type, wire);
            try { await PublishAsync(exchange, routingKey, waiter, message, ct); }
            catch
            {
                Disarm(waiter);
                throw;
            }
        }
        finally { _send.Release(); }

        await waiter.WaitAsync(ct);
    }

    /// <summary>
    /// Sends on the calling thread when nothing on the way has to wait: the send lock is free, and the client reads the
    /// sequence number and takes the frames without suspending, which is the usual case. The message is then out and the
    /// returned waiter armed; the caller waits on it once. Null when a step had to wait: <paramref name="rest"/> is then the
    /// remainder of the send, confirm included, as <see cref="SendAsync"/> does it. A failure before that throws, with
    /// nothing armed and the lock released.
    /// </summary>
    internal ConfirmWaiter? TrySend(CachedString exchange, CachedString routingKey, string contentType, string? contentEncoding,
        string type, RabbitMqWireFormat? wire, in OutboxStoredMessage message, CancellationToken ct, out ValueTask rest)
    {
        rest = default;
        // Never waits, so it takes no token (as DotNext's TryAcquire did); the steps below observe ct.
        if (!_send.Wait(0, CancellationToken.None))
        {
            rest = SendAsync(exchange, routingKey, contentType, contentEncoding, type, wire, message, ct);
            return null;
        }
        ConfirmWaiter? waiter = null;
        try
        {
            var sequence = Channel.GetNextPublishSequenceNumberAsync(ct);
            if (!sequence.IsCompletedSuccessfully)
            {
                rest = FinishSendAsync(sequence, default, null, exchange, routingKey, contentType, contentEncoding, type, wire, message, ct);
                return null;
            }
#pragma warning disable SS034, VSTHRD002 // Completed successfully (checked above), so reading the result neither waits nor throws.
            waiter = Arm(sequence.Result, exchange, routingKey, message, contentType, contentEncoding, type, wire);
#pragma warning restore SS034, VSTHRD002
            var publishing = PublishAsync(exchange, routingKey, waiter, message, ct);
            if (!publishing.IsCompletedSuccessfully)
            {
                rest = FinishSendAsync(default, publishing, waiter, exchange, routingKey, contentType, contentEncoding, type, wire, message, ct);
                return null;
            }
#pragma warning disable VSTHRD002 // Completed successfully (checked above): this only gives a pooled send back.
            publishing.GetAwaiter().GetResult();
#pragma warning restore VSTHRD002
        }
        catch
        {
            if (waiter is not null) Disarm(waiter);
            _send.Release();
            throw;
        }
        _send.Release();
        return waiter;
    }

    /// <summary>
    /// The rest of a send that <see cref="TrySend"/> began and that has to wait: from the sequence-number read when
    /// <paramref name="waiter"/> is null, otherwise from the publish. It holds the send lock until the frames are out.
    /// </summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask FinishSendAsync(ValueTask<ulong> sequence, ValueTask publishing, ConfirmWaiter? waiter, CachedString exchange,
        CachedString routingKey, string contentType, string? contentEncoding, string type, RabbitMqWireFormat? wire, OutboxStoredMessage message,
        CancellationToken ct)
    {
        try
        {
            if (waiter is null)
            {
                waiter = Arm(await sequence, exchange, routingKey, message, contentType, contentEncoding, type, wire);
                publishing = PublishAsync(exchange, routingKey, waiter, message, ct);
            }
            await publishing;
        }
        catch
        {
            if (waiter is not null) Disarm(waiter);
            throw;
        }
        finally { _send.Release(); }

        await waiter.WaitAsync(ct);
    }

    /// <summary>
    /// The first half of <see cref="SendAsync"/> for a send that the publisher watches: completes once the client has the message,
    /// and the caller then awaits the returned waiter once. Null, with nothing sent, when the channel already has
    /// <see cref="MaxUnanswered"/> messages without an answer.
    /// </summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    internal async ValueTask<ConfirmWaiter?> HandOverAsync(CachedString exchange, CachedString routingKey, string contentType, string? contentEncoding,
        string type, RabbitMqWireFormat? wire, OutboxStoredMessage message, RabbitMqWatch watch, CancellationToken ct)
    {
        await _send.WaitAsync(ct);
        try
        {
            // Only a holder of the lock adds to the count.
            if (Unanswered >= MaxUnanswered) return null;
            var sequence = await Channel.GetNextPublishSequenceNumberAsync(ct);
            var waiter = Arm(sequence, exchange, routingKey, message, contentType, contentEncoding, type, wire, watch);
            try { await PublishAsync(exchange, routingKey, waiter, message, ct); }
            catch
            {
                Disarm(waiter);
                throw;
            }
            // The limit counts from here. Not reused meanwhile, though it may be answered: the sender still holds its share.
            Volatile.Write(ref waiter.HandedOverAt, System.Diagnostics.Stopwatch.GetTimestamp());
            return waiter;
        }
        finally { _send.Release(); }
    }

    /// <summary>
    /// The watched sends that have passed their limit without an answer and were not returned here before, by sequence number,
    /// which names a send for good; its waiter is reused. Null when there is none.
    /// </summary>
    internal List<ulong>? TakeOverdue()
    {
        if (Unanswered == 0) return null;
        List<ulong>? overdue = null;
        lock (_gate)
        {
            foreach (var waiter in Unsettled())
            {
                if (waiter is not { Judged: false, Abandoned: false, Watch: { } watch }) continue;
                var since = Volatile.Read(ref waiter.HandedOverAt);
                if (since == 0 || System.Diagnostics.Stopwatch.GetElapsedTime(since) < watch.Limit.Timeout) continue;
                waiter.Judged = true;
                (overdue ??= []).Add(waiter.Sequence);
            }
        }
        return overdue;
    }

    /// <summary>Ends the wait of one send with <paramref name="verdict"/>, unless the broker has answered it.</summary>
    /// <param name="sequence">The send.</param>
    /// <param name="verdict">What its publish reports.</param>
    /// <param name="mayKeepWaiting">The broker answers on this channel, so a send may go on waiting (<see cref="OutboxSendLimit.KeepsWaiting"/>).</param>
    internal void Decide(ulong sequence, RabbitMqVerdictException verdict, bool mayKeepWaiting = false)
    {
        lock (_gate)
        {
            if (Find(sequence) is not { Abandoned: false, Watch: { } watch } waiter || (mayKeepWaiting && watch.Limit.KeepsWaiting)) return;
            if (waiter.TrySet(verdict)) AbandonLocked(waiter);
        }
    }

    /// <summary>
    /// Adds the destinations of the watched sends that still wait for an answer. Not those of abandoned ones: they were added when
    /// their wait ended, or were reported silent, and may have answered elsewhere since.
    /// </summary>
    internal void AddDestinations(System.Collections.Concurrent.ConcurrentDictionary<string, byte> names)
    {
        lock (_gate)
        {
            foreach (var waiter in Unsettled())
                if (waiter is { Abandoned: false, Watch: { } watch }) names.TryAdd(watch.Destination, 0);
        }
    }

    /// <summary>Ends the wait of every send here with <paramref name="verdict"/>, because nothing more is expected from this channel.</summary>
    internal void DecideAll(RabbitMqVerdictException verdict)
    {
        lock (_gate)
        {
            foreach (var waiter in Unsettled())
                if (!waiter.Abandoned && waiter.TrySet(verdict)) AbandonLocked(waiter);
        }
    }

    /// <summary>
    /// Whether the broker still works on this channel: it answers a <c>basic.qos</c>, which changes nothing here, because the
    /// channel has no consumer. A channel whose queue process holds it gives no answer. A question is never canceled, so a late answer
    /// still finds the client waiting for it.
    /// </summary>
    internal async Task<bool> AnswersAsync(TimeSpan patience)
    {
        Task question;
        lock (_gate)
        {
            if (_question is not { IsCompleted: false })
            {
                _question = Channel.BasicQosAsync(0, 1, false, CancellationToken.None);
                // A fault nobody waits for any more is read here.
                _ = _question.ContinueWith(static task => _ = task.Exception, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
            question = _question;
        }
        try
        {
            await question.WaitAsync(patience);
            return true;
        }
        catch (TimeoutException) { return false; }
        // A close is an answer too: its handler has settled every send of the channel.
        catch (OperationInterruptedException) { return true; }
        catch (ObjectDisposedException) { return true; }
    }

    /// <summary>
    /// Registers the waiter of the message about to be sent as <paramref name="sequence"/>, under <see cref="SendLock"/>. Send
    /// with its <see cref="ConfirmWaiter.Properties"/>, then either await it once or, when the send failed, <see cref="Disarm"/> it.
    /// Throws <see cref="RabbitMqDestinationStalledException"/>, with nothing armed, when the destination must wait for the
    /// broker's answers first (<see cref="_destinations"/>).
    /// </summary>
    internal ConfirmWaiter Arm(ulong sequence, CachedString exchange, CachedString routingKey, in OutboxStoredMessage message, string contentType,
        string? contentEncoding, string type, RabbitMqWireFormat? wire, RabbitMqWatch? watch = null)
    {
        lock (_gate)
        {
            if (_closed is { } reason)
                throw _closedByFormat ? new RabbitMqFormatDestinationException(reason, ownMessage: false) : new OperationInterruptedException(reason);
            var key = (exchange.Value, routingKey.Value);
            if (!_destinations.TryGetValue(key, out var target)) _destinations.Add(key, target = new Destination(exchange.Value, routingKey.Value));
            // A watched destination without an answer is paused, and its channel replaced, before these limits matter.
            if (watch is null && target.Abandoned > 0 && (target.Unanswered >= MaxUnanswered || _abandoned >= MaxAbandoned))
                throw new RabbitMqDestinationStalledException(target.Stalled);
            var waiter = _free.TryPop(out var reused) ? reused : new ConfirmWaiter(this);
            waiter.Arm(sequence, message, contentType, contentEncoding, type, wire);
            waiter.Target = target;
            waiter.Abandoned = false;
            waiter.Watch = watch;
            waiter.HandedOverAt = 0;
            waiter.Judged = false;
            target.Unanswered++;
            _unanswered++;
            while (true)
            {
                ref var slot = ref _pending[sequence & (ulong)(_pending.Length - 1)];
                if (slot is null)
                {
                    slot = waiter;
                    return waiter;
                }
                // Nobody waits for it, and the broker may still answer it: set aside, so the ring does not grow for it.
                if (slot.Abandoned)
                {
                    (_late ??= []).Add(slot.Sequence, slot);
                    slot = waiter;
                    return waiter;
                }
                _pending = Grown(_pending);
            }
        }
    }

    /// <summary>The send failed, so nobody will wait: give back both the window's and the sender's share.</summary>
    internal void Disarm(ConfirmWaiter waiter)
    {
        bool removed;
        lock (_gate) removed = TryRemove(waiter.Sequence, out _);
        if (removed) waiter.Release();
        waiter.Release();
    }

    /// <summary>Takes the waiter of <paramref name="sequence"/> out of the ring, if it is there. Under <see cref="_gate"/>.</summary>
    private bool TryRemove(ulong sequence, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out ConfirmWaiter? waiter)
    {
        ref var slot = ref _pending[sequence & (ulong)(_pending.Length - 1)];
        waiter = slot;
        if (waiter is not null && waiter.Sequence == sequence) slot = null;
        else if (_late is not { Count: > 0 } || !_late.Remove(sequence, out waiter))
        {
            waiter = null;
            return false;
        }
        if (waiter.Target is { } target)
        {
            target.Unanswered--;
            _unanswered--;
            if (waiter.Abandoned)
            {
                target.Abandoned--;
                _abandoned--;
            }
        }
        return true;
    }

    /// <summary>The sender of <paramref name="waiter"/> stopped waiting: while the broker has not answered it, it counts as abandoned.</summary>
    private void Abandon(ConfirmWaiter waiter)
    {
        lock (_gate)
        {
            // The sender's wait ends only after this callback, so the waiter has not been reused: still in the ring means unanswered.
            if (waiter.Abandoned || _pending[waiter.Sequence & (ulong)(_pending.Length - 1)] != waiter) return;
            AbandonLocked(waiter);
        }
    }

    private void AbandonLocked(ConfirmWaiter waiter)
    {
        if (waiter.Target is not { } target) return;
        waiter.Abandoned = true;
        target.Abandoned++;
        _abandoned++;
    }

    /// <summary>A ring twice the size, or larger until every pending number has a slot of its own.</summary>
    private static ConfirmWaiter?[] Grown(ConfirmWaiter?[] pending)
    {
        for (var length = pending.Length * 2; ; length *= 2)
        {
            var grown = new ConfirmWaiter?[length];
            var fits = true;
            foreach (var waiter in pending)
            {
                if (waiter is null) continue;
                ref var slot = ref grown[waiter.Sequence & (ulong)(length - 1)];
                if (slot is not null)
                {
                    fits = false;
                    break;
                }
                slot = waiter;
            }
            if (fits) return grown;
        }
    }

    internal void Recycle(ConfirmWaiter waiter)
    {
        lock (_gate) _free.Push(waiter);
    }

    private Task OnAckAsync(object sender, BasicAckEventArgs ack)
    {
        Settle(ack.DeliveryTag, ack.Multiple, nack: false);
        return Task.CompletedTask;
    }

    private Task OnNackAsync(object sender, BasicNackEventArgs nack)
    {
        Settle(nack.DeliveryTag, nack.Multiple, nack: true);
        return Task.CompletedTask;
    }

    private void Settle(ulong tag, bool multiple, bool nack)
    {
        lock (_gate)
        {
            if (!multiple)
            {
                if (TryRemove(tag, out var single)) Finish(single, nack);
                // Keeps the next multiple-ack's walk short after a run of in-order single acks.
                if (tag == _settledThrough + 1) _settledThrough = tag;
                return;
            }

            // Confirms arrive in order, so a multiple-ack covers every pending sequence number up to its tag. Each number is
            // visited by one multiple-ack at most; numbers already settled singly or disarmed are simply absent.
            if (tag <= _settledThrough) return;
            if (tag - _settledThrough <= (ulong)_pending.Length)
            {
                for (var sequence = _settledThrough + 1; sequence <= tag; sequence++)
                {
                    if (TryRemove(sequence, out var waiter)) Finish(waiter, nack);
                }
            }
            else
            {
                // A long range, past a send answered late: the waiters are fewer than the numbers.
                foreach (var waiter in _pending)
                {
                    if (waiter is not null && waiter.Sequence > _settledThrough && waiter.Sequence <= tag && TryRemove(waiter.Sequence, out var settled))
                        Finish(settled, nack);
                }
                if (_late is { Count: > 0 })
                {
                    // Removing while enumerating is allowed for a Dictionary.
                    foreach (var sequence in _late.Keys)
                    {
                        if (sequence > _settledThrough && sequence <= tag && TryRemove(sequence, out var settled)) Finish(settled, nack);
                    }
                }
            }
            _settledThrough = tag;
        }
    }

    private static void Finish(ConfirmWaiter waiter, bool nack)
    {
        // Its publish has returned, so this answer changes nothing about the row; it says that the destination answers.
        // Without a time it was still in the client's hands when its channel was replaced.
        if (waiter is { Abandoned: true, HandedOverAt: not 0, Watch: { } watch }) watch.Limit.AnsweredLate(System.Diagnostics.Stopwatch.GetElapsedTime(waiter.HandedOverAt));
        waiter.TrySet(nack ? new PublishException(waiter.Sequence, isReturn: false) : waiter.Returned);
        waiter.Release();
    }

    /// <summary>
    /// The broker sends basic.return before the ack of the same message, so the waiter is still pending here, and a message
    /// that is not marked becomes published. An outside id need not be unique, so its message carries its publish number:
    /// the number together with the id names it. The number alone never decides, because a header can be an old copy. An
    /// ordinary message is found by its row id, which a retry shares with an earlier try that passed its deadline
    /// unanswered: the return marks the try still waited for, never an abandoned one, whose ack would otherwise leave the
    /// retry Published. A late return of the earlier try can then mark the retry, which costs a retry and not the message.
    /// </summary>
    /// <remarks>
    /// Never throws: the client would swallow the exception, and the ack that follows would publish the message. So a return
    /// that fits no message is counted and logged, and when its number names a waiting message with an outside id, that
    /// message is not published either: it is tried again.
    /// </remarks>
    private Task OnReturnAsync(object sender, BasicReturnEventArgs returned)
    {
        Guid? id = Guid.TryParse(returned.BasicProperties.MessageId, out var parsed) ? parsed : null;
        // Any other type is no number.
        ulong? sequence = returned.BasicProperties.Headers is { } headers && headers.TryGetValue(SequenceHeader, out var value)
            && value is long and > 0 ? (ulong)(long)value : null;
        lock (_gate)
        {
            var numbered = sequence is { } number && Find(number) is { HasOutsideId: true } named ? named : null;
            var fits = numbered is not null && numbered.WireId == id ? numbered : FindOrdinary(id);
            // An abandoned one has nobody to tell, but its return is explained.
            if (fits is not null)
            {
                // The exchange and routing key go into the text, which the row stores: they name the missing binding.
                fits.Returned = new PublishReturnException(fits.Sequence,
                    $"The broker returned an unroutable mandatory message (exchange '{returned.Exchange}', routing key '{returned.RoutingKey}').",
                    returned.Exchange, returned.RoutingKey, returned.ReplyCode, returned.ReplyText);
                return Task.CompletedTask;
            }
            if (numbered is not null) numbered.Returned = new RabbitMqUnmatchedReturnException();
        }
        // Outside the lock: a listener or a logger runs code of the application, which may throw.
        try
        {
            OutboxInstrumentation.UnmatchedReturns.Add(1);
            LogUnmatchedReturn(_logger, returned.BasicProperties.MessageId, sequence, returned.Exchange, returned.RoutingKey, null);
        }
        catch (Exception) { /* see the remarks */ }
        return Task.CompletedTask;
    }

    /// <summary>The unanswered send with this publish number, which stays pending. Under <see cref="_gate"/>.</summary>
    private ConfirmWaiter? Find(ulong sequence) =>
        _pending[sequence & (ulong)(_pending.Length - 1)] is { } waiter && waiter.Sequence == sequence ? waiter : _late?.GetValueOrDefault(sequence);

    /// <summary>The unanswered send without an outside id of this row, one still waited for first. Under <see cref="_gate"/>.</summary>
    private ConfirmWaiter? FindOrdinary(Guid? id)
    {
        ConfirmWaiter? abandoned = null;
        foreach (var waiter in Unsettled())
        {
            if (waiter.HasOutsideId || waiter.WireId != id) continue;
            if (!waiter.Abandoned) return waiter;
            abandoned = waiter;
        }
        return abandoned;
    }

    private Task OnShutdownAsync(object sender, ShutdownEventArgs reason)
    {
        lock (_gate)
        {
            _closed = reason;
            // A 404 names no message. With a wire format's message in flight, the format's exchange may be the missing one: the
            // message owns the close when it is the only one in flight, and otherwise every message is republished alone.
            int inFlight = 0, formatted = 0;
            if (reason.ReplyCode == Constants.NotFound)
            {
                foreach (var waiter in Unsettled())
                {
                    inFlight++;
                    // A queue goes through the default exchange, which cannot be missing.
                    if (waiter.Wire?.ExchangeName is { Length: > 0 }) formatted++;
                }
            }
            _closedByFormat = formatted > 0;
            foreach (var waiter in Unsettled())
            {
                waiter.TrySet(_closedByFormat ? new RabbitMqFormatDestinationException(reason, ownMessage: inFlight == 1) : new OperationInterruptedException(reason));
                waiter.Release();
            }
            Array.Clear(_pending);
            _late?.Clear();
            _unanswered = 0;
        }
        return Task.CompletedTask;
    }

    /// <summary>Every waiter the broker has not answered, in the ring and set aside. Under <see cref="_gate"/>.</summary>
    private IEnumerable<ConfirmWaiter> Unsettled()
    {
        foreach (var waiter in _pending)
        {
            if (waiter is not null) yield return waiter;
        }
        if (_late is null) yield break;
        foreach (var waiter in _late.Values) yield return waiter;
    }

    /// <summary>One exchange and routing key of this channel, with its counts under <see cref="_gate"/>.</summary>
    internal sealed class Destination(string exchange, string routingKey)
    {
        internal int Unanswered;
        internal int Abandoned;
        // Made once per destination: the dispatcher logs an uncharged reason once, so it names no count.
        internal readonly string Stalled = $"RabbitMQ has not answered messages sent to exchange '{exchange}' with routing key '{routingKey}' on " +
            "this channel, some of them past their deadline, as a quorum queue without a majority does. More are sent there once it answers.";
    }

    /// <summary>
    /// Owned by the sender until it has read the result and by the channel until a confirm, nack or shutdown settles its
    /// sequence number. Only when both have let go may the next send reuse it, so a late confirm never reaches a new message.
    /// </summary>
    /// <remarks>
    /// The result is set on the thread pool, with the waiter as the work item: not on the client's reader thread under the
    /// channel's lock, and without a queued callback object per send. That completion holds a third share until it has run.
    /// A send that went out without suspending hands the waiter to its caller as the publish result
    /// (<see cref="WaitAsync(RabbitMqOutboxPublisher, CancellationToken)"/>), so the per-message path has no state machine.
    /// </remarks>
    internal sealed class ConfirmWaiter(RabbitMqConfirmedChannel owner)
        : IValueTaskSource, IValueTaskSource<OutboxPublishResult>, IThreadPoolWorkItem
    {
        private readonly RabbitMqConfirmedChannel _owner = owner;
#pragma warning disable S3459 // A mutable struct that starts from its default value; its own methods write it.
        private ManualResetValueTaskSourceCore<bool> _core;
#pragma warning restore S3459
        private CancellationTokenRegistration _cancellation;
        // The waiter and the channel each hold a share; the last one to let go recycles it.
        private const int WaiterAndChannel = 2;
        private int _owners;
        private int _settled;
        private Exception? _error;
        private const int FastSend = 1, Completing = 2;
        private int _completion;
        private RabbitMqOutboxPublisher? _publisher;
        private OutboxPublishResult _result;
        private byte[]? _traceParent;
        // The MassTransit envelope of this send, in a buffer the waiter keeps: it is rewritten only when the waiter is reused,
        // after the confirm, so the client has long copied it. Length 0: this send has no envelope.
        // ponytail: grow-only, so a waiter keeps its largest envelope; the waiters are bounded by the in-flight window.
        private byte[]? _envelope;
        private int _envelopeLength;

        internal ulong Sequence { get; private set; }
        /// <summary>The id on the wire: the outside id when there is one, else the row id.</summary>
        internal Guid WireId { get; private set; }
        /// <summary>The wire id is not the row id, so other messages can have the same one.</summary>
        internal bool HasOutsideId { get; private set; }
        internal Exception? Returned;
        // The send's destination, and whether its sender stopped waiting before the broker answered; under the channel's gate.
        internal Destination? Target;
        internal bool Abandoned;
        // Only for a publisher that isolates destinations: the limit of this send, when the client had taken it over (0: not yet),
        // and whether its silence is being looked into; under the channel's gate, but for the time.
        internal RabbitMqWatch? Watch;
        internal long HandedOverAt;
        internal bool Judged;

        /// <summary>
        /// Reused with the waiter, including the header dictionary the client gives it on its first send (empty: with
        /// tracking off the client adds no sequence-number header). The client is done with it once the send has been
        /// confirmed, which is before the waiter can be reused.
        /// </summary>
        internal BasicProperties Properties { get; } = new() { Persistent = true };

        /// <summary>The send's wire format, null for the publisher's own; read when its failure is classified.</summary>
        internal RabbitMqWireFormat? Wire { get; private set; }

        internal void Arm(ulong sequence, in OutboxStoredMessage message, string contentType, string? contentEncoding, string type,
            RabbitMqWireFormat? wire)
        {
            _core.Reset();
            Sequence = sequence;
            var id = message.WireId;
            WireId = id;
            HasOutsideId = id != message.Id;
            Properties.ContentType = contentType;
            // Null clears the previous message's value on the reused properties.
            Properties.ContentEncoding = contentEncoding;
            // A fresh string per message: the client, a logger or a tracing listener may keep it after the confirm.
            Properties.MessageId = id.ToString("D");
            Properties.Type = type;
            // The enqueue time carried by the row id, in seconds: a struct on the reused properties, so no allocation.
            Properties.Timestamp = new AmqpTimestamp(OutboxMessageIds.GetUnixMilliseconds(message.Id) / TimeSpan.MillisecondsPerSecond);
            // One string per correlated message, like the message id: correlation ids are mostly unique, so a shared
            // string pool would miss and only add a lock. Null clears the previous message's value.
            Properties.CorrelationId = message.CorrelationId?.ToString("D");
            Properties.Headers?.Clear();
            // First, so the library's own headers win over anything a row holds.
            if (!message.Metadata.IsEmpty) AddApplicationHeaders(message.ReadHeaders());
            var traceParent = message.TraceParent.Span;
            byte[]? header = null;
            if (!traceParent.IsEmpty)
            {
                // RabbitMQ encodes byte arrays as AMQP long strings. Reuse the canonical-size buffer with this waiter.
                header = traceParent.Length == TraceParentUtf8.Version00Length
                    ? _traceParent ??= new byte[TraceParentUtf8.Version00Length]
                    : new byte[traceParent.Length];
                traceParent.CopyTo(header);
                (Properties.Headers ??= new Dictionary<string, object?>(1, StringComparer.Ordinal))["traceparent"] = header;
            }
            Wire = wire;
            _envelopeLength = 0;
            if (wire?.Envelope is { } envelope)
            {
                var length = envelope.GetLength(message);
                if (_envelope is null || _envelope.Length < length) _envelope = new byte[BitOperations.RoundUpToPowerOf2((uint)Math.Max(length, 256))];
                envelope.Write(message, _envelope.AsSpan(0, length));
                _envelopeLength = length;
            }
            if (wire is not null)
            {
                foreach (var extra in wire.Headers)
                {
                    // The strings and the trace buffer are the ones already on the properties: the client encodes both as long strings.
                    object? value = extra.Value switch
                    {
                        OutboxWireValue.Constant => extra.Constant,
                        OutboxWireValue.MessageId => Properties.MessageId,
                        OutboxWireValue.CorrelationId => Properties.CorrelationId,
                        OutboxWireValue.TraceParent => header,
                        _ => OutboxWireText.StoredId(extra.Value, message),
                    };
                    if (value is not null) (Properties.Headers ??= new Dictionary<string, object?>(4, StringComparer.Ordinal))[extra.Name] = value;
                }
            }
            // Written last, so no other header can take its name (OnReturnAsync).
            if (HasOutsideId) (Properties.Headers ??= new Dictionary<string, object?>(4, StringComparer.Ordinal))[SequenceHeader] = (long)sequence;
            Returned = null;
            _settled = 0;
            _completion = 0;
            _result = default;
            _owners = WaiterAndChannel;
        }

        private void AddApplicationHeaders(IReadOnlyList<KeyValuePair<string, object>> headers)
        {
            for (var i = 0; i < headers.Count; i++)
                (Properties.Headers ??= new Dictionary<string, object?>(headers.Count, StringComparer.Ordinal))[headers[i].Key] = OutboxWireText.HeaderValue(headers[i].Value);
        }

        /// <summary>
        /// True once a confirm, a nack, a shutdown or a cancellation has decided the result and it has been set, so waiting
        /// returns at once. Only the waiter's sender asks, so its version cannot change meanwhile.
        /// </summary>
        internal bool IsSettled => _core.GetStatus(_core.Version) != ValueTaskSourceStatus.Pending;

        internal ValueTask WaitAsync(CancellationToken ct)
        {
            RegisterCancellation(ct);
            return new ValueTask(this, _core.Version);
        }

        /// <summary>
        /// Connects a send that has finished writing to its confirm. If confirmation already took ownership of completion,
        /// finish through the same wrapper as a suspended send.
        /// </summary>
        internal ValueTask<OutboxPublishResult> WaitAsync(RabbitMqOutboxPublisher publisher, CancellationToken ct)
        {
            _publisher = publisher;
            if (Interlocked.CompareExchange(ref _completion, FastSend, 0) != 0)
            {
                _publisher = null;
                return publisher.EndSendAsync(WaitAsync(ct), Wire);
            }

            RegisterCancellation(ct);
            return new ValueTask<OutboxPublishResult>(this, _core.Version);
        }

        private void RegisterCancellation(CancellationToken ct)
        {
            // A cancellation ends the wait at once; the channel keeps its share until the broker settles the sequence number.
            // A waiter already decided has nothing left to cancel.
            if (ct.CanBeCanceled && Volatile.Read(ref _settled) == 0)
            {
                _cancellation = ct.UnsafeRegister(static (state, token) =>
                {
                    // ! The state is this waiter, passed in the same call.
                    var waiter = (ConfirmWaiter)state!;
                    if (waiter.TrySet(new OperationCanceledException(token))) waiter._owner.Abandon(waiter);
                }, this);
            }
        }

        /// <summary>Decides the result once; the first caller wins, and only it gets true. The result is set on the thread pool.</summary>
        internal bool TrySet(Exception? error)
        {
            if (Interlocked.Exchange(ref _settled, 1) != 0) return false;
            _error = error;
            // Whoever decides holds a share, so the count is above zero here; the completion's share ends in Execute.
            Interlocked.Increment(ref _owners);
            ThreadPool.UnsafeQueueUserWorkItem(this, preferLocal: false);
            return true;
        }

        void IThreadPoolWorkItem.Execute()
        {
            var error = _error;
            _error = null;
            if (Interlocked.Exchange(ref _completion, Completing) == FastSend)
            {
                // ! The fast send stores the publisher before it sets FastSend.
                var publisher = _publisher!;
                _publisher = null;
                try
                {
                    if (error is null)
                    {
                        publisher.Found(Wire);
                        _result = OutboxPublishResult.Published;
                    }
                    else if (publisher.TryClassify(error, Wire, out _result)) error = null;
                }
                catch (Exception ex) { error = ex; }
                finally { publisher.Leave(); }
            }

            // A waiting continuation runs here, on this pool thread.
            try
            {
                if (error is null) _core.SetResult(true);
                else _core.SetException(error);
            }
            finally { Release(); }
        }

        internal bool HasEnvelope => _envelopeLength != 0;

        internal ReadOnlyMemory<byte> Envelope => _envelope.AsMemory(0, _envelopeLength);

        internal void Release()
        {
            if (Interlocked.Decrement(ref _owners) == 0) _owner.Recycle(this);
        }

        public void GetResult(short token)
        {
            try { _core.GetResult(token); }
            finally { EndWait(); }
        }

        OutboxPublishResult IValueTaskSource<OutboxPublishResult>.GetResult(short token)
        {
            try
            {
                _core.GetResult(token);
                return _result;
            }
            finally { EndWait(); }
        }

        private void EndWait()
        {
            // Waits for a running cancellation callback, so it cannot settle the waiter's next use.
            _cancellation.Dispose();
            _cancellation = default;
            Release();
        }

        public ValueTaskSourceStatus GetStatus(short token) => _core.GetStatus(token);

        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags) =>
            _core.OnCompleted(continuation, state, token, flags);
    }
}

/// <summary>What a watched send carries: its limit, and the dispatcher's name of its destination.</summary>
internal readonly record struct RabbitMqWatch(OutboxSendLimit Limit, string Destination);

/// <summary>A send that was not made because the broker has not answered earlier ones to the same destination on its channel.</summary>
// Internal and with one constructor, like RabbitMqFormatDestinationException: only this assembly throws and catches it.
#pragma warning disable CA1032, CA1064, S3871
internal sealed class RabbitMqDestinationStalledException(string message) : Exception(message);

/// <summary>Ends the wait of a watched send that the broker did not answer in time, with the result its publish reports.</summary>
internal sealed class RabbitMqVerdictException(OutboxPublishResult result) : Exception("The broker gave no answer in time.")
{
    public OutboxPublishResult Result { get; } = result;
}

/// <summary>The broker returned a message that carries this message's publish number and another id, so its own fate is unknown.</summary>
internal sealed class RabbitMqUnmatchedReturnException()
    : Exception("RabbitMQ returned a message with this message's publish number and another message id, so it may not have been routed. It is sent again.");
#pragma warning restore CA1032, CA1064, S3871
