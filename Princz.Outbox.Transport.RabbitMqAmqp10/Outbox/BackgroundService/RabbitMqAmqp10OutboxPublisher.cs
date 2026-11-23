using CommunityToolkit.Diagnostics;
using System.Buffers;
using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using DotNext.Threading;
using RabbitMQ.AMQP.Client;

namespace Princz.Outbox.Transport.RabbitMqAmqp10;

/// <summary>
/// Publishes stored wire bytes to RabbitMQ over AMQP 1.0 and completes each publish with the broker's outcome for that
/// message. The caller owns the connection and the topology: the publisher opens and closes sender links only, and never
/// closes the connection.
/// </summary>
/// <remarks>
/// Each routing key has a sender link of its own, so a target that grants no credit does not hold back the others.
/// ponytail: a working link is never closed while the publisher lives, and the client's one session has 1024 link handles,
/// which the host's consumers on the connection share; switch to one anonymous link with a per-message <c>to</c> address
/// for a host with hundreds of routing keys. That link would also get a missing exchange as a typed outcome per message,
/// where an open that fails gives only text; it gives up the separate credit of each target.
/// <para>
/// Each message is durable and carries message-id (the row id), subject and the annotation <c>x-basic-type</c> (the type id),
/// creation-time (the time in the id), content-type and content-encoding from the row's stored format and encoding,
/// correlation-id (only for a row with a stored correlation id) and the application property <c>traceparent</c> (only for a
/// row enqueued under a recorded Activity). An AMQP 0.9.1 reader sees the properties the AMQP 0.9.1 publisher sends.
/// </para>
/// <para>
/// Outcomes: accepted is <see cref="OutboxPublishStatus.Published"/>. Released (no binding) and a queue that reports itself
/// unavailable are <see cref="OutboxPublishStatus.Unavailable"/>, which the dispatcher charges only when another message of
/// the batch was published. A full queue (overflow reject-publish) is <see cref="OutboxPublishStatus.Failed"/> and names the
/// queue. Anything while the connection or the link is not open is an <see cref="OutboxPublishStatus.Outage"/>; after a
/// dropped connection the client recovers the connection and the links by itself, and publishing then works again on the
/// same publisher. Other rejections are <see cref="OutboxPublishStatus.Failed"/> with the broker's error code and
/// description.
/// </para>
/// <para>
/// A target that does not exist, was deleted under its link or is closed to the user is an
/// <see cref="OutboxPublishStatus.Outage"/> when it is the publisher's only target, and
/// <see cref="OutboxPublishStatus.Unavailable"/> with <c>RoutingKeyForType</c>, where it is one type's own. The dead link
/// is dropped, and a publish opens a new one once the target exists; a failed open is tried again after a second. An
/// exchange deleted under its link releases one message first. The client can also refuse a send itself, with the old
/// error of a link the broker detached: that message was not sent, so it is <see cref="OutboxPublishStatus.Interrupted"/>
/// (<see cref="OutboxPublishStatus.Unavailable"/> when sent alone) and never charged as its own failure.
/// </para>
/// <para>
/// A send that passed its deadline stays with the client until the broker answers it. With <c>128</c> of them on a link,
/// further publishes there are an <see cref="OutboxPublishStatus.Outage"/> and are not handed to the client. The sends in
/// flight at that moment can pass their deadline too, so the client can hold 127 plus that many.
/// </para>
/// <para>
/// A link error (a message over the broker's size limit, for one) cannot name its culprit and reaches every message in
/// flight, so each of them is <see cref="OutboxPublishStatus.Interrupted"/> and the link is dropped; the next send opens a
/// new one. The dispatcher republishes each through <see cref="PublishAloneAsync"/>, where the error is the message's own.
/// </para>
/// <para>
/// Known limit, seen with RabbitMQ 4.4 and RabbitMQ.AMQP.Client 1.4.1: the broker answers a message over its
/// max_message_size by ending the session, which this client shares between all links of a connection and never
/// replaces. No link can be opened on that connection afterwards, so every publish is an
/// <see cref="OutboxPublishStatus.Outage"/> until the host replaces the connection and the publisher, and the same row
/// would end the next session too. <c>MaxMessageBytes</c> keeps such a message from being sent and dead-letters it; its
/// default fits a broker with the default limit.
/// </para>
/// <para>This publisher allocates per message: the client builds and encodes a message object for each send.</para>
/// </remarks>
public sealed class RabbitMqAmqp10OutboxPublisher : IOutboxPublisher, IAsyncDisposable, IOutboxWireFormatsPublisher
{
    /// <summary>One sender link of the client, with what this publisher knows about it.</summary>
    private sealed class Sender(IPublisher publisher)
    {
        internal IPublisher Publisher => publisher;
        // Sends that passed their deadline and have no outcome yet: the client still holds each of them.
        internal int Abandoned;
        // When a send first found the sender not open under an open connection (Environment.TickCount64); 0 otherwise.
        internal long NotOpenSince;
    }

    /// <summary>An open that failed, kept for <see cref="RetryOpenAfter"/>.</summary>
    private sealed class FailedOpen(OutboxPublishResult result, Exception error, bool targetGone)
    {
        internal OutboxPublishResult Result => result;
        internal Exception Error => error;
        internal bool TargetGone => targetGone;
        internal long At { get; } = Environment.TickCount64;
    }

#pragma warning disable CA1001 // The semaphore is never waited through a handle, so it holds nothing to release.
    private sealed class Link(string exchange, string routingKey)
#pragma warning restore CA1001
    {
        // Null: closed or dead, opened again by the next send.
        internal Sender? Current;
        // Null: the last open worked, or there was none.
        internal FailedOpen? Failed;
        internal readonly SemaphoreSlim Opening = new(1, 1);
        internal string Exchange => exchange;
        internal string RoutingKey => routingKey;
    }

    // ponytail: a fixed second. An open that fails costs a round trip (five seconds when the broker does not answer) and
    // every send waiting for that link would pay it in turn; make it an option if a host needs another value.
    internal static readonly TimeSpan RetryOpenAfter = TimeSpan.FromSeconds(1);
    // As many as RabbitMQ.Client queues on a blocked channel. The client holds an abandoned send, its encoded body
    // included, until the broker answers, and has no bound of its own.
    // ponytail: an outcome that never arrives takes one of these for the life of its link.
    internal const int MaxAbandonedSends = 128;

    // Nothing was sent, so a dispatcher still running during host shutdown must not charge the message.
    private static readonly OutboxPublishResult Disposed = OutboxPublishResult.Outage("The publisher is disposed.");
    private static readonly OutboxPublishResult Stalled = OutboxPublishResult.Outage(
        $"The broker has not answered {MaxAbandonedSends} sends that passed their deadline; nothing more is sent on this link until it does.");

    private readonly IConnection _connection;
    private readonly Func<IPublisher, IMessage, Task<PublishResult>> _send;
    private readonly string _exchange;
    private readonly OutboxWireCache<Amqp10WireFormat>? _wires;
    OutboxWireFormats? IOutboxWireFormatsPublisher.WireFormats => _wires?.Formats;
    // Format addresses have their own links even when one matches the publisher's own address.
    private readonly ConcurrentDictionary<(string Exchange, string Key), Link> _formatLinks = new();
    private readonly Func<int, string?>? _routingKeyForType;
    private readonly string? _contentType;
    private readonly IOutboxSerializer? _serializer;
    private readonly RabbitMqAmqp10IdFormat _idFormat;
    private readonly TimeSpan? _queueFullRetryDelay;
    private readonly Func<int, TimeSpan?>? _deliveryDelayForType;
    // The delay of each type id in milliseconds, 0 for none, resolved once per type id.
    private readonly ConcurrentDictionary<int, long> _deliveryDelays = new();
    // int.MaxValue for no limit: no content is longer.
    private readonly int _maxMessageBytes;
    private readonly long _senderRecoveryGraceMilliseconds;
    private readonly Link _defaultLink;
    // By routing key.
    private readonly ConcurrentDictionary<string, Link> _links = new(StringComparer.Ordinal);
    // Resolved once per type id.
    private readonly ConcurrentDictionary<int, Link> _linksByType = new();
    // Ordinary sends hold it shared.
    private readonly AsyncReaderWriterLock _isolation = new();
    private readonly System.Threading.Lock _gate = new();
    private volatile bool _disposed;
    private Task? _disposeTask;

    private RabbitMqAmqp10OutboxPublisher(IConnection connection, RabbitMqAmqp10OutboxPublisherOptions options,
        Func<IPublisher, IMessage, Task<PublishResult>> send)
    {
        _connection = connection;
        _send = send;
        _exchange = options.Exchange;
        _routingKeyForType = options.RoutingKeyForType;
        _contentType = options.ContentType;
        _serializer = options.Serializer;
        _idFormat = options.IdFormat;
        _queueFullRetryDelay = options.QueueFullRetryDelay;
        _deliveryDelayForType = options.DeliveryDelayForType;
        _maxMessageBytes = options.MaxMessageBytes ?? int.MaxValue;
        _senderRecoveryGraceMilliseconds = (long)options.SenderRecoveryGrace.TotalMilliseconds;
        _wires = options.WireFormats is { } formats ? new(formats, static format => new Amqp10WireFormat(format)) : null;
        _defaultLink = _links.GetOrAdd(options.RoutingKey, static (key, exchange) => new Link(exchange, key), _exchange);
    }

    /// <summary>
    /// Creates a publisher over a caller-owned connection and opens the link of <c>options.RoutingKey</c>, so a missing
    /// exchange fails here and not at the first publish.
    /// </summary>
    /// <exception cref="ArgumentException">The exchange and the routing key are both empty, or the content type is blank.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><c>MaxMessageBytes</c> or <c>QueueFullRetryDelay</c> is negative.</exception>
    /// <exception cref="PublisherException">The link could not be opened.</exception>
    public static ValueTask<RabbitMqAmqp10OutboxPublisher> CreateAsync(IConnection connection,
        RabbitMqAmqp10OutboxPublisherOptions options, CancellationToken ct = default) =>
        // The client ignores the token of a publish; the deadline is kept by this publisher.
        CreateAsync(connection, options, static (link, message) => link.PublishAsync(message, CancellationToken.None), ct);

    /// <summary>For tests: <paramref name="send"/> replaces the call into the client.</summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    internal static async ValueTask<RabbitMqAmqp10OutboxPublisher> CreateAsync(IConnection connection,
        RabbitMqAmqp10OutboxPublisherOptions options, Func<IPublisher, IMessage, Task<PublishResult>> send, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(options.Exchange);
        ArgumentNullException.ThrowIfNull(options.RoutingKey);
        if (options.Exchange.Length == 0 && options.RoutingKey.Length == 0)
            ThrowHelper.ThrowArgumentException(nameof(options), "Set an exchange, a routing key, or both: with no exchange the routing key is the queue name.");
        if (options.ContentType is not null) ArgumentException.ThrowIfNullOrWhiteSpace(options.ContentType);
        // A negative limit would dead-letter every message, and a negative delay is not a delay.
        if (options.MaxMessageBytes is { } maxMessageBytes) ArgumentOutOfRangeException.ThrowIfNegative(maxMessageBytes);
        if (options.QueueFullRetryDelay is { } queueFullRetryDelay) ArgumentOutOfRangeException.ThrowIfLessThan(queueFullRetryDelay, TimeSpan.Zero);
        var publisher = new RabbitMqAmqp10OutboxPublisher(connection, options, send);
        var link = publisher._defaultLink;
        if ((await publisher.OpenAsync(link, ct)).Failed is { } failed) ExceptionDispatchInfo.Throw(failed.Error);
        return publisher;
    }

    /// <summary>For tests: how many sender links are open.</summary>
    internal int LinkCount => _links.Count(static link => Volatile.Read(ref link.Value.Current) is not null)
        + _formatLinks.Count(static link => Volatile.Read(ref link.Value.Current) is not null);

    /// <summary>Publishes <paramref name="message"/> and completes with the broker's outcome for it.</summary>
    /// <remarks>
    /// Throws <see cref="OperationCanceledException"/> when <paramref name="ct"/> is canceled: before the call nothing was
    /// sent; later the client goes on with the send and the broker may accept the message. A publish held back by
    /// <see cref="PublishAloneAsync"/> until the deadline was never sent and reports <see cref="OutboxPublishStatus.NotSent"/>.
    /// A disposed publisher reports an <see cref="OutboxPublishStatus.Outage"/> and sends nothing. A message with more
    /// content bytes than <c>MaxMessageBytes</c> is <see cref="OutboxPublishStatus.Rejected"/> and not sent.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException"><c>DeliveryDelayForType</c> gave a negative delay for the message's type id.</exception>
    public ValueTask<OutboxPublishResult> PublishAsync(OutboxStoredMessage message, CancellationToken ct = default) =>
        PublishCoreAsync(message, alone: false, ct);

    /// <summary>Sends one message while nothing else of this publisher sends, on a link no other message can break.</summary>
    /// <remarks>
    /// It waits until every send in flight has ended and holds back new ones until it is done, so a link error here is this
    /// message's own: a message over the broker's size limit is <see cref="OutboxPublishStatus.Rejected"/>, any other link
    /// error <see cref="OutboxPublishStatus.Failed"/>. Held back until the deadline, it was never sent and reports
    /// <see cref="OutboxPublishStatus.NotSent"/>. Otherwise as <see cref="PublishAsync"/>.
    /// ponytail: isolation is publisher-wide. One link error interrupts every send in flight on that link, and each of
    /// those then retries alone, one after another, each waiting for all other sends to finish, so throughput drops to
    /// about one outcome round trip per interrupted message until they are done. Isolate per link if that shows up.
    /// </remarks>
    public ValueTask<OutboxPublishResult> PublishAloneAsync(OutboxStoredMessage message, CancellationToken ct = default) =>
        PublishCoreAsync(message, alone: true, ct);

    /// <summary>Both publish paths: they differ only in the lock they take, shared or alone.</summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<OutboxPublishResult> PublishCoreAsync(OutboxStoredMessage message, bool alone, CancellationToken ct)
    {
        // The client ignores a canceled token and would send the message anyway.
        ct.ThrowIfCancellationRequested();
        if (_disposed) return Disposed;
        Amqp10WireFormat? wire = null;
        if (_wires is not null && !_wires.TryGet(message, out wire, out var rejection)) return rejection;
        var length = wire?.Envelope?.GetLength(message) ?? message.Content.Length;
        if (length > _maxMessageBytes) return TooLarge(length);
        // Alone, callers are served in arrival order: a publish that arrives while this one waits is held back behind it.
        try { await (alone ? _isolation.EnterWriteLockAsync(ct) : _isolation.EnterReadLockAsync(ct)); }
        // Held back until the deadline and never sent.
        catch (OperationCanceledException) { return OutboxPublishResult.NotSent; }
        catch (ObjectDisposedException) { return Disposed; }
        // One state machine for the lock and the send: the release in this finally covers every exit below.
        try
        {
            // Disposal began while this send waited for the lock, and may have closed the links already.
            if (_disposed) return Disposed;
            // First, so a delay that is a configuration error throws before anything is opened or sent.
            var deliverAt = DeliverAt(message.TypeId);
            var address = wire?.Address;
            var link = address is { } target
                ? _formatLinks.GetOrAdd(target, static a => new Link(a.Exchange, a.Key))
                : LinkFor(message.TypeId);
            var destination = address is null ? null : wire;
            var sender = Volatile.Read(ref link.Current);
            if (sender is null)
            {
                (sender, var failed) = await OpenAsync(link, ct);
                if (sender is null)
                {
                    // ! An open gives a sender or the failure, never neither.
                    var failure = failed!;
                    if (destination is null || !failure.TargetGone) return failure.Result;
                    var error = failure.Result.Error ?? "The formatted AMQP destination is missing.";
                    return _connection.State == State.Open ? destination.Missing(error) : OutboxPublishResult.Outage(error);
                }
            }
            if (Volatile.Read(ref sender.Abandoned) >= MaxAbandonedSends) return Stalled;
            Task<PublishResult> pending;
            try { pending = Send(sender.Publisher, message, wire, deliverAt, length); }
            catch (Exception ex) { return Amqp10Outcomes.Classify(ex, IsOpen(link, sender)); }
            PublishResult result;
            try { result = await pending.WaitAsync(ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // The deadline is ours: the client goes on with the send, and keeps it queued while the broker grants no
                // credit. Its body is already encoded, so nothing of the batch is read after this. The send counts against
                // the sender until its outcome arrives. A fault it ends with is read here, so it is not an unobserved task
                // exception; .NET 10's WaitAsync happens to read it too, which is not documented.
                Interlocked.Increment(ref sender.Abandoned);
                _ = pending.ContinueWith(static (task, state) =>
                {
                    _ = task.Exception;
                    // ! The state is the sender given below.
                    Interlocked.Decrement(ref ((Sender)state!).Abandoned);
                }, sender, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                throw;
            }
            catch (Exception ex) { return Amqp10Outcomes.Classify(ex, IsOpen(link, sender)); }
            var outcome = Amqp10Outcomes.Classify(result.Outcome, alone, IsOpen(link, sender), OnlyTarget,
                _queueFullRetryDelay, out var linkDead, destination, _connection.State == State.Open);
            // Every message that was in flight on the dead link gets here; the first one drops the link, and the next send opens another.
            if (linkDead) Drop(link, sender);
            return outcome;
        }
        finally { _isolation.Release(); }
    }

    private Task<PublishResult> Send(IPublisher publisher, in OutboxStoredMessage message, Amqp10WireFormat? wire,
        long? deliverAt, int length)
    {
        var typeName = OutboxWireText.TypeName(message.TypeId);
        if (wire?.Envelope is not { } envelope)
            return _send(publisher, Amqp10Messages.Create(message, _contentType, _serializer, typeName, _idFormat, deliverAt, wire));

        var buffer = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            envelope.Write(message, buffer.AsSpan(0, length));
            return _send(publisher, Amqp10Messages.Create(message, _contentType, _serializer, typeName, _idFormat,
                deliverAt, wire, buffer.AsMemory(0, length)));
        }
        // The client encodes the complete message synchronously, including sends that must wait for credit.
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    /// <summary>Whether every plain message goes to one target.</summary>
    private bool OnlyTarget => _routingKeyForType is null;

    /// <summary>
    /// Whether the connection and the sender report open. A sender this publisher dropped as dead counts as open: it was
    /// closed here after a link error, and the messages still in flight on it met that error, not an outage.
    /// </summary>
    /// <remarks>
    /// After a connection recovery the client reattaches each sender, tries twice and then leaves it reconnecting for
    /// good, with the connection open. A sender seen like that for longer than the grace is dropped here, so the next send
    /// opens a new link.
    /// ponytail: the grace is 30 seconds. A client still reattaching after that (it takes about a second per sender, one
    /// after another) reopens the dropped sender, whose link then stays attached, unused, until the connection closes.
    /// </remarks>
    private bool IsOpen(Link link, Sender sender)
    {
        var connectionOpen = _connection.State == State.Open;
        // The grace counts only while the sender is not open under an open connection.
        if (!connectionOpen || sender.Publisher.State == State.Open)
        {
            if (Volatile.Read(ref sender.NotOpenSince) != 0) Volatile.Write(ref sender.NotOpenSince, 0);
            return connectionOpen;
        }
        if (Volatile.Read(ref link.Current) != sender) return true;
        var now = Environment.TickCount64;
        var since = Interlocked.CompareExchange(ref sender.NotOpenSince, now, 0);
        if (since != 0 && now - since >= _senderRecoveryGraceMilliseconds) Drop(link, sender);
        return false;
    }

    /// <summary>Takes a dead sender out of its link, once, and closes it; the next send opens another.</summary>
    private static void Drop(Link link, Sender sender)
    {
        if (Interlocked.CompareExchange(ref link.Current, null, sender) == sender) _ = CloseQuietlyAsync(sender.Publisher);
    }

    /// <summary>
    /// The link's sender, opened unless another caller did so meanwhile, or why it cannot be opened. A failure is kept for
    /// <see cref="RetryOpenAfter"/>, so the sends that wait behind a failed open share its result and do not each try again.
    /// </summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<(Sender? Sender, FailedOpen? Failed)> OpenAsync(Link link, CancellationToken ct)
    {
        if (RecentFailure(link) is { } recent) return (null, recent);
        await link.Opening.WaitAsync(ct);
        try
        {
            if (Volatile.Read(ref link.Current) is { } opened) return (opened, null);
            if (RecentFailure(link) is { } failed) return (null, failed);
            var builder = _connection.PublisherBuilder();
            // With no exchange the routing key is a queue name, and the message goes straight to that queue.
            builder = link.Exchange.Length == 0 ? builder.Queue(link.RoutingKey)
                : link.RoutingKey.Length == 0 ? builder.Exchange(link.Exchange)
                : builder.Exchange(link.Exchange).Key(link.RoutingKey);
            try
            {
                var sender = new Sender(await builder.BuildAsync(ct));
                Volatile.Write(ref link.Failed, null);
                Volatile.Write(ref link.Current, sender);
                return (sender, null);
            }
            // No message was involved: the target is gone, the session has ended or the connection is down.
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                if (LeftBehind(ex) is { } leftBehind) await CloseQuietlyAsync(leftBehind);
                var targetGone = _connection.State == State.Open && Amqp10Outcomes.SaysTargetGone(ex.Message);
                var failure = new FailedOpen(OpenFailed(link, ex, targetGone), ex, targetGone);
                Volatile.Write(ref link.Failed, failure);
                return (null, failure);
            }
        }
        finally { link.Opening.Release(); }
    }

    private static FailedOpen? RecentFailure(Link link) =>
        Volatile.Read(ref link.Failed) is { } failed && Environment.TickCount64 - failed.At < (long)RetryOpenAfter.TotalMilliseconds ? failed : null;

    /// <summary>
    /// What a failed open stands for. A target of several that does not exist is that target's own trouble; anything else
    /// (the only target, a session the broker ended, a connection that is down) means that no message can be sent.
    /// </summary>
    private OutboxPublishResult OpenFailed(Link link, Exception error, bool targetGone)
    {
        // The client gives no error code, only text: its whole exception, with the stack and the connection settings.
        var message = error.Message;
        var text = OutboxErrorText.Describe(error);
        if (message.LastIndexOf("error: ", StringComparison.Ordinal) is >= 0 and var at)
        {
            var line = message.AsSpan(at + "error: ".Length);
            if (line.IndexOfAny('\r', '\n') is >= 0 and var end) line = line[..end];
            text = $"Failed to create sender link to exchange '{link.Exchange}', routing key '{link.RoutingKey}': {line}";
            text = OutboxErrorText.Cap(text);
        }
        return targetGone ? Amqp10Outcomes.TargetGone(text, OnlyTarget) : OutboxPublishResult.Outage(text);
    }

    /// <summary>
    /// The publisher that a failed open left in the connection, to be closed. The client registers it before it attaches
    /// the link and keeps it when the attach fails, and at the next recovery it would try to reattach every one of them,
    /// one after another. The failure's text carries the publisher's id, which is how it is found.
    /// ponytail: a publisher whose attach was never answered (a session the broker ended, a timeout) cannot be closed
    /// through the client's public surface and stays until the host replaces the connection.
    /// </summary>
    private IPublisher? LeftBehind(Exception error)
    {
        const string Key = "id=";
        const int GuidLength = 36;
        var message = error.Message.AsSpan();
        var at = message.IndexOf(Key, StringComparison.Ordinal);
        if (at < 0 || message.Length < at + Key.Length + GuidLength || !Guid.TryParse(message.Slice(at + Key.Length, GuidLength), out _)) return null;
        var id = message.Slice(at, Key.Length + GuidLength);
        foreach (var candidate in _connection.Publishers)
        {
            if (candidate.ToString().AsSpan().Contains(id, StringComparison.Ordinal)) return candidate;
        }
        return null;
    }

    /// <summary>Closes a sender whose link the broker has already detached; whatever it throws says nothing new.</summary>
    private static async Task CloseQuietlyAsync(IPublisher sender)
    {
        try { await sender.CloseAsync(); }
        catch (Exception)
        {
            // The link is already gone.
        }
    }

    /// <summary>Dead-letters a message the broker would refuse by closing the link under every message in flight on it.</summary>
    private OutboxPublishResult TooLarge(int length) => OutboxPublishResult.Rejected(string.Create(
        CultureInfo.InvariantCulture, $"The message has {length} bytes; MaxMessageBytes is {_maxMessageBytes}."));

    /// <summary>When the queue may deliver a message of the type, in Unix milliseconds counted from now; null for at once.</summary>
    private long? DeliverAt(int typeId)
    {
        if (_deliveryDelayForType is null) return null;
        var delay = _deliveryDelays.GetOrAdd(typeId, static (id, self) => self.ResolveDeliveryDelay(id), this);
        return delay == 0 ? null : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + delay;
    }

    private long ResolveDeliveryDelay(int typeId)
    {
        if (_deliveryDelayForType?.Invoke(typeId) is not { } delay) return 0;
        ArgumentOutOfRangeException.ThrowIfLessThan(delay, TimeSpan.Zero);
        return (long)delay.TotalMilliseconds;
    }



    // ! The lambda runs only when _routingKeyForType is set; the first branch takes null.
    private Link LinkFor(int typeId) => _routingKeyForType is null ? _defaultLink
        : _linksByType.GetOrAdd(typeId, static (id, self) => self._routingKeyForType!(id) is { } key
            ? self._links.GetOrAdd(key, static (key, exchange) => new Link(exchange, key), self._exchange)
            : self._defaultLink, this);

    /// <summary>
    /// Makes every later publish report an <see cref="OutboxPublishStatus.Outage"/>, waits until the sends in flight have
    /// ended and closes the links. Idempotent. The connection stays open: the caller owns it.
    /// </summary>
    public ValueTask DisposeAsync()
    {
        lock (_gate) return new ValueTask(_disposeTask ??= DisposeCoreAsync());
    }

    private async Task DisposeCoreAsync()
    {
        _disposed = true;
        // Graceful: the lock refuses new callers at once and completes when every send that holds it or waits for it has
        // ended, so no send is in flight when the links are closed.
        await _isolation.DisposeAsync();
        List<Exception>? errors = null;
        var links = _links.Values.Concat(_formatLinks.Values);
        foreach (var link in links)
        {
            if (Interlocked.Exchange(ref link.Current, null) is not { } sender) continue;
            try { await sender.Publisher.CloseAsync(); }
            catch (Exception ex) { (errors ??= []).Add(ex); }
        }
        if (errors is not null) OutboxThrowHelper.ThrowAggregate(errors);
    }
}
