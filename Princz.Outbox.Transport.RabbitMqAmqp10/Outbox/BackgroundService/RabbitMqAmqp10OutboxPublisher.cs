using CommunityToolkit.Diagnostics;
using System.Buffers;
using System.Collections.Concurrent;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using RabbitMQ.AMQP.Client;
using RabbitMQ.AMQP.Client.Impl;
using Princz.Outbox.Threading;

namespace Princz.Outbox.Transport.RabbitMqAmqp10;

/// <summary>
/// Publishes stored wire bytes to RabbitMQ over AMQP 1.0 and completes each publish with the broker's outcome for that
/// message. The publisher owns its connection: it opens it from the settings it is given, replaces it when it can no
/// longer open a link on it, and closes it at dispose. The caller owns the topology.
/// </summary>
/// <remarks>
/// Each routing key has a sender link of its own, so a target that grants no credit does not hold back the others.
/// ponytail: a working link is never closed while its connection is open, and the client's one session has 1024 link
/// handles; switch to one anonymous link with a per-message <c>to</c> address
/// for a host with hundreds of routing keys. That link would also get a missing exchange as a typed outcome per message,
/// where an open that fails gives only text; it gives up the separate credit of each target.
/// <para>
/// Each message is durable and carries message-id (the outside id, else the row id), subject and the annotation <c>x-basic-type</c> (the type id),
/// creation-time (the time in the id, left out when it is past the last <see cref="DateTime"/>), content-type and
/// content-encoding from the row's stored format and encoding,
/// correlation-id (only for a row with a stored correlation id) and the application property <c>traceparent</c> (only for a
/// row enqueued under a recorded Activity). An AMQP 0.9.1 reader sees the properties the AMQP 0.9.1 publisher sends.
/// </para>
/// <para>
/// Outcomes: accepted is <see cref="OutboxPublishStatus.Published"/>. Released on an open link (no queue took it) is
/// <see cref="OutboxPublishStatus.Failed"/>, or published for a type with <see cref="MessageTypeHelper.AllowNoSubscribers{T}"/>
/// on a named exchange; <see cref="CreateAsync(ConnectionSettings, RabbitMqAmqp10OutboxPublisherOptions, CancellationToken)"/>
/// refuses such a type whose address is a queue. A queue that reports itself unavailable is
/// <see cref="OutboxPublishStatus.Unavailable"/>, which the dispatcher charges as that status describes. A
/// full queue (overflow reject-publish) is <see cref="OutboxPublishStatus.Failed"/> and names the
/// queue. Anything while the connection or the link is not open is an <see cref="OutboxPublishStatus.Outage"/>, except the
/// broker's answer that the message is over its size limit (see below). When the connection goes down the publisher closes
/// its links; the client recovers the connection, the next send on each link
/// opens a new one, and publishing then works again on the same publisher. Other rejections are <see cref="OutboxPublishStatus.Failed"/> with the broker's error code and
/// description.
/// </para>
/// <para>
/// A target that does not exist, was deleted under its link or is closed to the user is an
/// <see cref="OutboxPublishStatus.Outage"/> when it is the publisher's only target, and
/// <see cref="OutboxPublishStatus.Unavailable"/> with <c>RoutingKeyForType</c>, where it is one type's own. The dead link
/// is dropped, and a publish opens a new one once the target exists; a failed open is tried again after a second. An
/// exchange deleted under its link releases one message first. The client can also refuse a send itself, with the old
/// error of a link the broker detached or whose session ended: that message was not sent, so it is
/// <see cref="OutboxPublishStatus.Interrupted"/> and never charged as its own failure. A message alone that the client refused
/// on a sender opened before it is sent once more on a new link; refused again, it is
/// <see cref="OutboxPublishStatus.Unavailable"/>.
/// </para>
/// <para>
/// With <c>WireFormats</c>, a registered type is sent in its MassTransit or Wolverine format. The format can replace the
/// content type and add application properties, and its type name, when it has one, replaces the type id in the subject and
/// <c>x-basic-type</c>. When the format names the destination, a released message (while the link is open) and a target
/// recognized as missing, deleted or closed to the user (while the connection is open) are the message's own
/// <see cref="OutboxPublishStatus.Failed"/>, with the format's <c>RetryMissingDestinationAfter</c>.
/// </para>
/// <para>
/// A send that passed its deadline stays with the client until the broker answers it. With <c>128</c> of them on a link,
/// further publishes there are not handed to the client. They are an <see cref="OutboxPublishStatus.Outage"/> when the
/// link's target is the publisher's only one, and <see cref="OutboxPublishStatus.Unavailable"/> with
/// <c>RoutingKeyForType</c> or <c>WireFormats</c>, so batches that also hold other destinations go on. The sends in
/// flight at that moment can pass their deadline too, so the client can hold 127 plus that many.
/// </para>
/// <para>
/// A link error (a message over the broker's size limit, for one) cannot name its culprit and reaches every message in
/// flight, so each of them is <see cref="OutboxPublishStatus.Interrupted"/> and the link is dropped; the next send opens a
/// new one. The dispatcher republishes each through <see cref="PublishAloneAsync"/>, where the error is the message's own.
/// The broker's answer that a message is over its size limit is about the message, so it is
/// <see cref="OutboxPublishStatus.Interrupted"/> (<see cref="OutboxPublishStatus.Rejected"/> alone) also when another send has
/// closed the connection meanwhile to replace the session that this answer ended. A send that passed its deadline is not
/// in flight for <see cref="PublishAloneAsync"/>, and a link error reaches it and a message alone alike: a message alone sent
/// while such a send was still with the client on the same connection reports a link error as an
/// <see cref="OutboxPublishStatus.Outage"/>, never as its own.
/// </para>
/// <para>
/// RabbitMQ 4.4 answers a message over its max_message_size by ending the session, which RabbitMQ.AMQP.Client 1.6.0
/// shares between all links of a connection and never replaces. The next open on that connection fails, and the
/// publisher then closes the connection and opens a new one, at most once per <see cref="RetryOpenAfter"/>. A shared
/// publish that meets the ended session within that second was not sent and is <see cref="OutboxPublishStatus.Interrupted"/>,
/// so the dispatcher sends it alone. A message sent alone replaces an ended session at once, also within that second: the
/// dispatcher ends its round at an outage, and every round would then end the same way. The session is shared by every
/// link, so a message alone on another link meets it as a refusal of the client and is sent once more, which opens a link
/// and replaces the session. Sent alone on the new connection, the large message is
/// <see cref="OutboxPublishStatus.Rejected"/> and ends that session too. <c>MaxMessageBytes</c> keeps such a message from
/// being sent and dead-letters it, which saves both replacements; its default fits a broker with the default limit.
/// </para>
/// <para>This publisher allocates per message: the client builds and encodes a message object for each send.</para>
/// </remarks>
public sealed class RabbitMqAmqp10OutboxPublisher : IOutboxPublisher, IAsyncDisposable, IOutboxWireFormatsPublisher
{
    /// <summary>One sender link of the client, with what this publisher knows about it.</summary>
    private sealed class Sender(IPublisher publisher, IConnection connection)
    {
        internal IPublisher Publisher => publisher;
        // The connection the link was opened on; its outcomes are classified against it.
        internal IConnection Connection => connection;
        // Sends that passed their deadline and have no outcome yet: the client still holds each of them.
        internal int Abandoned;
        // Closed because its connection went down: what its sends meet is an outage, also once the connection is back.
        internal volatile bool ConnectionLost;
    }

    /// <summary>An open that failed, kept for <see cref="RetryOpenAfter"/>.</summary>
    private sealed class FailedOpen(OutboxPublishResult result, Exception error, bool targetGone, bool sessionEnded,
        IConnection connection)
    {
        internal OutboxPublishResult Result => result;
        // The connection the open was tried on.
        internal IConnection Connection => connection;
        internal Exception Error => error;
        internal bool TargetGone => targetGone;
        // Failed under an open connection without naming a fault of the link: only a new connection opens links again.
        internal bool SessionEnded => sessionEnded;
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
    private static readonly string StalledText =
        $"The broker has not answered {MaxAbandonedSends} sends that passed their deadline; nothing more is sent on this link until it does.";
    private static readonly OutboxPublishResult Stalled = OutboxPublishResult.Outage(StalledText);
    private static readonly OutboxPublishResult StalledLink = OutboxPublishResult.Unavailable(StalledText);

    private readonly Func<CancellationToken, Task<IConnection>> _connect;
    // Set once the publisher is built, before anything reads it; replaced as a whole. A replacement that could not
    // connect leaves the old connection here, retired, and the next open replaces it first, whatever state it reports.
    private IConnection _connection = null!;
    // One replacement at a time; disposal waits for it.
    private readonly SemaphoreSlim _replacing = new(1, 1);
    // When the last replacement began (Environment.TickCount64); 0 before the first.
    private long _replacedAt;
    // The connection the last replacement began to close, set before it lists the links. Together with _connection it
    // says which connections are retired (see Retired).
    private IConnection? _retiring;
    // The close of _retiring that a replacement started last; read and written only under _replacing.
    private Task _retiringClose = Task.CompletedTask;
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
    private readonly Link _defaultLink;
    // By routing key.
    private readonly ConcurrentDictionary<string, Link> _links = new(StringComparer.Ordinal);
    // Resolved once per type id.
    private readonly ConcurrentDictionary<int, Link> _linksByType = new();
    private readonly System.Threading.Lock _gate = new();
    private readonly TaskCompletionSource _drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    // Sends in flight, counted with interlocked operations, as in the AMQP 0.9.1 publisher: a send counts itself in, then
    // reads _gated; whoever sets _gated (under _gate) then reads _active. Both steps are full fences, so at least one side
    // sees the other: either the send backs out, or the isolation or disposal counts it and its Leave completes _quiet or
    // _drained.
    private int _active;
    // 1 while a message is published alone or once the publisher is disposed; written under _gate.
    private int _gated;
    // The rest under _gate. A message is published alone: no other one may begin to.
    private bool _isolating;
    // Made only when somebody waits, so a message alone that waits for nobody allocates nothing here.
    private TaskCompletionSource? _isolationEnded;
    private TaskCompletionSource? _quiet;
    private volatile bool _disposed;
    private Task? _disposeTask;

    private RabbitMqAmqp10OutboxPublisher(Func<CancellationToken, Task<IConnection>> connect,
        RabbitMqAmqp10OutboxPublisherOptions options, Func<IPublisher, IMessage, Task<PublishResult>> send)
    {
        _connect = connect;
        _send = send;
        _exchange = options.Exchange;
        _routingKeyForType = options.RoutingKeyForType;
        _contentType = options.ContentType;
        _serializer = options.Serializer;
        _idFormat = options.IdFormat;
        _queueFullRetryDelay = options.QueueFullRetryDelay;
        _deliveryDelayForType = options.DeliveryDelayForType;
        _maxMessageBytes = options.MaxMessageBytes ?? int.MaxValue;
        _wires = options.WireFormats is { } formats ? new(formats, static format => new Amqp10WireFormat(format)) : null;
        _defaultLink = _links.GetOrAdd(options.RoutingKey, static (key, exchange) => new Link(exchange, key), _exchange);
    }

    /// <summary>
    /// Opens a connection from <paramref name="settings"/> that the publisher owns, and opens the link of
    /// <c>options.RoutingKey</c> on it, so a missing exchange fails here and not at the first publish.
    /// </summary>
    /// <remarks>
    /// After the open, one management request (information on a queue named <c>princz-outbox-link-check</c>, usually
    /// answered "not found") makes sure that a detach the broker sent right after its attach has been read.
    /// </remarks>
    /// <exception cref="ArgumentException">The exchange and the routing key are both empty, or the content type is blank.</exception>
    /// <exception cref="InvalidOperationException">A type with <see cref="MessageTypeHelper.AllowNoSubscribers{T}"/> would be
    /// sent to a queue.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><c>MaxMessageBytes</c> or <c>QueueFullRetryDelay</c> is negative.</exception>
    /// <exception cref="PublisherException">The link could not be opened; the connection is closed again.</exception>
    public static ValueTask<RabbitMqAmqp10OutboxPublisher> CreateAsync(ConnectionSettings settings,
        RabbitMqAmqp10OutboxPublisherOptions options, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return CreateAsync(token => AmqpConnection.CreateAsync(settings, null, token), options, null, ct);
    }

    /// <summary>
    /// For tests: <paramref name="connect"/> opens each connection the publisher owns, and <paramref name="send"/>
    /// replaces the call into the client.
    /// </summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    internal static async ValueTask<RabbitMqAmqp10OutboxPublisher> CreateAsync(Func<CancellationToken, Task<IConnection>> connect,
        RabbitMqAmqp10OutboxPublisherOptions options, Func<IPublisher, IMessage, Task<PublishResult>>? send = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(connect);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(options.Exchange);
        ArgumentNullException.ThrowIfNull(options.RoutingKey);
        if (options.Exchange.Length == 0 && options.RoutingKey.Length == 0)
            ThrowHelper.ThrowArgumentException(nameof(options), "Set an exchange, a routing key, or both: with no exchange the routing key is the queue name.");
        if (options.ContentType is not null) ArgumentException.ThrowIfNullOrWhiteSpace(options.ContentType);
        // A negative limit would dead-letter every message, and a negative delay is not a delay.
        if (options.MaxMessageBytes is { } maxMessageBytes) ArgumentOutOfRangeException.ThrowIfNegative(maxMessageBytes);
        if (options.QueueFullRetryDelay is { } queueFullRetryDelay) ArgumentOutOfRangeException.ThrowIfLessThan(queueFullRetryDelay, TimeSpan.Zero);
        MessageTypeHelper.RefuseNoSubscribersToAQueue(options.Exchange, options.WireFormats);
        // The client ignores the token of a publish; the deadline is kept by this publisher.
        send ??= static (link, message) => link.PublishAsync(message, CancellationToken.None);
        // Built before connecting, so an option it refuses opens nothing.
        var publisher = new RabbitMqAmqp10OutboxPublisher(connect, options, send);
        publisher._connection = await connect(ct);
        publisher._connection.ChangeState += publisher.OnConnectionStateChanged;
        Exception? error;
        try
        {
            var (sender, failed) = await publisher.OpenAsync(publisher._defaultLink, alone: false, ct);
            error = sender is null ? failed?.Error : await RefusedAfterAttachAsync(sender, ct);
        }
        catch
        {
            await CloseQuietlyAsync(publisher.Connection);
            throw;
        }
        if (error is null) return publisher;
        await CloseQuietlyAsync(publisher.Connection);
        ExceptionDispatchInfo.Throw(error);
        return publisher;
    }

    // RabbitMQ.AMQP.Client 1.6.0 keeps the native link here and exposes neither its state nor the broker's attach. Read
    // only; a client without the field skips the check (RabbitMqAmqp10OutboxPublisherTests pins it for 1.6.0).
#pragma warning disable S3011 // The only way to the link's state; nothing is written through it.
    internal static readonly FieldInfo? NativeSenderLink =
        typeof(AmqpPublisher).GetField("_senderLink", BindingFlags.Instance | BindingFlags.NonPublic);
#pragma warning restore S3011

    /// <summary>
    /// The error of a link that the broker answered with an attach and then refused, or null when the link is attached.
    /// </summary>
    /// <remarks>
    /// RabbitMQ refuses a link to a missing exchange with an attach that has no target, followed by a detach. The client
    /// completes the open on the attach and checks the link's state once, so an open whose detach has not been read by then
    /// succeeds, and the first publish fails instead. The broker writes the detach before anything it sends later, so after a
    /// management request on the same connection has been answered the detach has been read. Only the first open pays the
    /// round trip; a later open that meets this race fails at its first send, which the outcomes already classify.
    /// </remarks>
    private static async ValueTask<Exception?> RefusedAfterAttachAsync(Sender sender, CancellationToken ct)
    {
        // A publisher of a test double has no native link.
        if (sender.Publisher is not AmqpPublisher client || NativeSenderLink?.GetValue(client) is not global::Amqp.Link link) return null;
        if (link.LinkState == global::Amqp.LinkState.Attached)
        {
            // Any answer will do, a missing queue's included; the request only orders the reads. Only the caller's cancellation
            // ends the open: the client's own request timeout (1.6.0) also ends in an OperationCanceledException, of a linked
            // token, and is swallowed like any other failed request.
            try { await sender.Connection.Management().GetQueueInfoAsync(OrderingProbeQueue, ct); }
            catch (Exception) when (!ct.IsCancellationRequested) { }
        }
        if (link.LinkState == global::Amqp.LinkState.Attached) return null;
        // The client's own text for an open it saw fail, so the failure reads the same either way.
        return new PublisherException(
            $"{sender.Publisher} Failed to create sender link. Link state is not attached, error: {link.Error?.ToString() ?? "unknown"}");
    }

    private const string LinkReplaced = "The AMQP link was replaced before it was clear whether the exchange still exists.";
    private const string ReleasedByClose = "The AMQP link was closed over another message before the broker answered.";
    private const string OrderingProbeQueue = "princz-outbox-link-check";

    /// <summary>For tests: the connection the publisher uses now.</summary>
    internal IConnection Connection => Volatile.Read(ref _connection);

    /// <summary>
    /// Closes <paramref name="failed"/> and opens a new connection in its place, unless it is no longer the current one or
    /// the last replacement began less than <see cref="RetryOpenAfter"/> ago. <paramref name="alone"/>: a message sent
    /// alone met a session that ended, and the limit does not apply. Closing it discards every sender the client
    /// keeps in it, the ones that failed opens left behind included. A connect that fails leaves the old connection
    /// current and retired: the client may still recover it by itself, its close cut short, so the next open replaces it
    /// first whatever state it reports. A retired connection that reports open again is closed (see
    /// <see cref="OnRetiredStateChanged"/>), as nothing else would close it. The close is awaited until
    /// <paramref name="ct"/> at most, once per connection, and not at all while the client recovers the connection.
    /// </summary>
    internal async ValueTask ReplaceConnectionAsync(IConnection failed, bool alone, CancellationToken ct)
    {
        if (Connection != failed || (!alone && ReplacedRecently())) return;
        try { await _replacing.WaitAsync(ct); }
        // The send that asked has passed its deadline; a later open asks again.
        catch (OperationCanceledException) { return; }
        try
        {
            if (_disposed || Connection != failed || (!alone && ReplacedRecently())) return;
            Volatile.Write(ref _replacedAt, Environment.TickCount64);
            // Before the links are listed, with a full fence: an open that publishes its sender after the list was made
            // reads this and does not use that sender (see OpenAsync).
            var stillClosing = Interlocked.Exchange(ref _retiring, failed) == failed && !_retiringClose.IsCompleted;
            var links = _links.Values.Concat(_formatLinks.Values).ToArray();
            // Its senders end with it; the sends in flight on them are classified against it.
            foreach (var link in links)
            {
                if (Volatile.Read(ref link.Current) is { } sender && sender.Connection == failed)
                {
                    // Before the clear, as in OnConnectionStateChanged: the close releases what the link holds, and those
                    // sends met the replacement, not a missing destination.
                    sender.ConnectionLost = true;
                    Interlocked.CompareExchange(ref link.Current, null, sender);
                }
            }
            failed.ChangeState -= OnConnectionStateChanged;
            // Once only, though a connection that could not be replaced is retired again by the next replacement.
            failed.ChangeState -= OnRetiredStateChanged;
            failed.ChangeState += OnRetiredStateChanged;
            // The client's close waits until its recovery ends, without a limit. A connection it is recovering is closed when it
            // reports open (OnRetiredStateChanged); otherwise the client gives up and closes it itself. A close that already
            // outlived the deadline of an earlier replacement is not waited for again, or a broker that answers new
            // connections would not get one until the client gives that close up.
            if (!stillClosing && failed.State != State.Reconnecting)
            {
                _retiringClose = CloseQuietlyAsync(failed);
                try { await _retiringClose.WaitAsync(ct); }
                // The deadline of the send that asked; the close goes on, and a later open connects without waiting for it.
                catch (OperationCanceledException) { return; }
            }
            IConnection replacement;
            try { replacement = await _connect(ct); }
            catch (Exception)
            {
                // The broker cannot be reached now: every open fails as an outage until a later replacement connects.
                return;
            }
            replacement.ChangeState += OnConnectionStateChanged;
            Volatile.Write(ref _connection, replacement);
            // Opens that failed on the old connection need not wait to be tried on the new one.
            foreach (var link in links) Volatile.Write(ref link.Failed, null);
        }
        finally { _replacing.Release(); }
    }

    /// <summary>
    /// Whether <paramref name="connection"/> is being replaced or has been: a send on it meets the replacement, whatever its
    /// state still reads.
    /// </summary>
    private bool Retired(IConnection connection) => connection != Connection || connection == Volatile.Read(ref _retiring);

    private const string RetiredText = "The AMQP connection was being replaced while the sender link opened on it.";
    private const string NotReplacedText = "The AMQP connection is being replaced, and no new connection is open yet.";
    private static readonly OutboxPublishResult NotReplaced = OutboxPublishResult.Outage(NotReplacedText);

    private bool ReplacedRecently() => Volatile.Read(ref _replacedAt) is var at and not 0
        && Environment.TickCount64 - at < (long)RetryOpenAfter.TotalMilliseconds;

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

    /// <summary>Both publish paths: they differ only in how they pass the gate, counted in or alone.</summary>
    [AsyncMethodBuilder(typeof(SharedPoolValueTaskMethodBuilder<>))]
    private async ValueTask<OutboxPublishResult> PublishCoreAsync(OutboxStoredMessage message, bool alone, CancellationToken ct)
    {
        // The client ignores a canceled token and would send the message anyway.
        ct.ThrowIfCancellationRequested();
        if (_disposed) return Disposed;
        Amqp10WireFormat? wire = null;
        if (_wires is not null && !_wires.TryGet(message, out wire, out var rejection)) return rejection;
        var length = wire?.Envelope?.GetLength(message) ?? message.Content.Length;
        if (length > _maxMessageBytes) return TooLarge(length);
        if (alone)
        {
            if (await IsolateAsync(ct) is { } refused) return refused;
        }
        else
        {
            while (!TryEnter(out var isolation))
            {
                if (isolation is null) return Disposed;
                // Held back until the deadline and never sent.
                if (!await WaitHeldBackAsync(isolation, ct)) return OutboxPublishResult.NotSent;
            }
        }
        // One state machine for the gate and the send: the leave in this finally covers every exit below.
        try
        {
            // Disposal began after this send counted itself in: it waits for this send, and nothing is sent once it began.
            if (_disposed) return Disposed;
            // First, so a delay that is a configuration error throws before anything is opened or sent.
            var deliverAt = DeliverAt(message.TypeId);
            var address = wire?.Address;
            var link = address is { } target
                ? _formatLinks.GetOrAdd(target, static a => new Link(a.Exchange, a.Key))
                : LinkFor(message.TypeId);
            var destination = address is null ? null : wire;
            // At most two passes, and only a message alone takes the second, when it has not opened a link yet.
            var opened = false;
            while (true)
            {
                var sender = Volatile.Read(ref link.Current);
                // A sender of a connection closed for good sends nothing more; the open below replaces the connection. A
                // sender not open under an open connection is dead too: the publisher closes its senders when the connection
                // drops, so it is one the client was left reattaching (opened as the connection dropped) or one the broker
                // detached.
                if (sender is not null && (sender.Connection.State == State.Closed
                    || (sender.Connection.State == State.Open && sender.Publisher.State != State.Open)))
                {
                    Drop(link, sender);
                    sender = null;
                }
                if (sender is null)
                {
                    opened = true;
                    (sender, var failed) = await OpenAsync(link, alone, ct);
                    if (sender is null)
                    {
                        // ! An open gives a sender or the failure, never neither.
                        var failure = failed!;
                        // Nothing was sent. As an outage it would end the dispatcher's round within a second of each
                        // replacement; sent alone, it replaces the ended session at once.
                        if (!alone && failure.SessionEnded) return OutboxPublishResult.Interrupted(failure.Result.Error);
                        if (destination is null || !failure.TargetGone) return failure.Result;
                        var error = failure.Result.Error ?? "The formatted AMQP destination is missing.";
                        return failure.Connection.State == State.Open ? destination.Missing(error) : OutboxPublishResult.Outage(error);
                    }
                }
                // By the configured routes: a publisher that has used only the hanging link so far may have others. A fresh
                // batch with only rows of that link still counts as an outage, until ChargeUnavailableAfter ends it.
                if (Volatile.Read(ref sender.Abandoned) >= MaxAbandonedSends) return OnlyTarget ? Stalled : StalledLink;
                // Read before the send: a send abandoned earlier can end with the link error that this message meets.
                var abandonedBeside = alone && AbandonedOn(sender.Connection);
                Task<PublishResult> pending;
                try { pending = Send(sender.Publisher, message, wire, deliverAt, length); }
                catch (Exception ex) { return Thrown(ex, link, sender, alone); }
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
                catch (Exception ex) { return Thrown(ex, link, sender, alone); }
                // A message alone that the client refused on a sender it still reports open, which the broker detached or
                // whose session a message on another link ended: it was not sent, and goes once more on a new link.
                if (alone && !opened && Amqp10Outcomes.Refused(result.Outcome))
                {
                    Drop(link, sender);
                    continue;
                }
                var outcome = Amqp10Outcomes.Classify(result.Outcome, alone, IsOpen(link, sender), OnlyTarget,
                    _queueFullRetryDelay, out var linkDead, destination, ConnectionOpen(sender), abandonedBeside,
                    noSubscribersAllowed: link.Exchange.Length != 0 && MessageTypeHelper.AllowsNoSubscribers(message.TypeId));
                // Published without a queue. RabbitMQ also releases the one message that finds its exchange deleted, and detaches
                // the link right after it, so once the broker has answered a later request the state of the link tells the two apart.
                if (result.Outcome.State == OutcomeState.Released && outcome.Status == OutboxPublishStatus.Published)
                {
                    if (await RefusedAfterAttachAsync(sender, ct) is { } gone)
                    {
                        linkDead = true;
                        var text = OutboxErrorText.Cap(gone.Message);
                        outcome = !Amqp10Outcomes.SaysTargetGone(text) ? OutboxPublishResult.Unavailable(text)
                            : destination?.Missing(text) ?? Amqp10Outcomes.TargetGone(text, OnlyTarget);
                    }
                    // Another message dropped the link meanwhile. Its close releases what is in flight and clears the client's
                    // link, so nothing shows any more whether the exchange was there. Read after the check, which that close can outrun.
                    else if (Volatile.Read(ref link.Current) != sender)
                        outcome = alone ? OutboxPublishResult.Unavailable(LinkReplaced) : OutboxPublishResult.Interrupted(LinkReplaced);
                }
                // Another message's error dropped the link, and the close released this message too. That looks like a message
                // no queue is bound for, which it may be: sent alone, it gets an answer of its own.
                else if (result.Outcome.State == OutcomeState.Released && outcome.Status != OutboxPublishStatus.Outage
                    && Volatile.Read(ref link.Current) != sender)
                    outcome = alone ? OutboxPublishResult.Unavailable(ReleasedByClose) : OutboxPublishResult.Interrupted(ReleasedByClose);
                // Every message that was in flight on the dead link gets here; the first one drops the link, and the next send
                // opens another.
                if (linkDead) Drop(link, sender);
                return outcome;
            }
        }
        finally
        {
            Leave();
            if (alone) EndIsolation();
        }
    }

    /// <summary>
    /// Counts one send as in flight. False while a message is published alone (<paramref name="isolation"/> is what to
    /// wait for) and once the publisher is disposed (<paramref name="isolation"/> is null).
    /// </summary>
    private bool TryEnter(out Task? isolation)
    {
        while (true)
        {
            Interlocked.Increment(ref _active);
            if (Volatile.Read(ref _gated) == 0)
            {
                isolation = null;
                return true;
            }
            // Gated: back out, which may complete what the gate waits for.
            Leave();
            lock (_gate)
            {
                isolation = _disposed ? null : _isolating ? (_isolationEnded ??= NewSignal()).Task : null;
                if (_disposed || isolation is not null) return false;
            }
            // The isolation ended in between: try again.
        }
    }

    /// <summary>Ends what <see cref="TryEnter"/> or <see cref="IsolateAsync"/> counted.</summary>
    private void Leave()
    {
        // Nobody waits for the count while the gate is open, so the last send takes the lock only when it is closed.
        if (Interlocked.Decrement(ref _active) != 0 || Volatile.Read(ref _gated) == 0) return;
        lock (_gate)
        {
            // A send may have counted itself in meanwhile; it backs out or leaves through here too.
            if (Volatile.Read(ref _active) != 0) return;
            if (_disposed) _drained.TrySetResult();
            _quiet?.TrySetResult();
        }
    }

    /// <summary>
    /// Closes the gate for one message alone: waits for a message alone before it, then for every send in flight, and
    /// counts this one in. Null once it may send; otherwise what it reports, with the gate opened again.
    /// </summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<OutboxPublishResult?> IsolateAsync(CancellationToken ct)
    {
        Task? quiet;
        while (true)
        {
            Task other;
            lock (_gate)
            {
                if (_disposed) return Disposed;
                if (!_isolating)
                {
                    _isolating = true;
                    Interlocked.Exchange(ref _gated, 1);
                    quiet = Volatile.Read(ref _active) == 0 ? null : (_quiet = NewSignal()).Task;
                    break;
                }
                other = (_isolationEnded ??= NewSignal()).Task;
            }
            if (!await WaitHeldBackAsync(other, ct)) return OutboxPublishResult.NotSent;
        }
        var entered = false;
        try
        {
            if (quiet is not null && !await WaitHeldBackAsync(quiet, ct)) return OutboxPublishResult.NotSent;
            lock (_gate)
            {
                // Disposal may have started while nothing was in flight, and may be closing the links.
                if (_disposed) return Disposed;
                // The gate is closed, so no other send counts itself in for good.
                Interlocked.Increment(ref _active);
            }
            entered = true;
            return null;
        }
        finally
        {
            if (!entered) EndIsolation();
        }
    }

    /// <summary>Opens the gate that <see cref="IsolateAsync"/> closed, unless the publisher is disposed, and wakes who waits.</summary>
    private void EndIsolation()
    {
        TaskCompletionSource? ended;
        lock (_gate)
        {
            _isolating = false;
            _quiet = null;
            ended = _isolationEnded;
            _isolationEnded = null;
            Volatile.Write(ref _gated, _disposed ? 1 : 0);
        }
        ended?.TrySetResult();
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// Waits while a message is published alone, or for the sends in flight. False at the deadline: this message was never
    /// sent, so it is neither charged nor an outage.
    /// </summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private static async ValueTask<bool> WaitHeldBackAsync(Task other, CancellationToken ct)
    {
        try
        {
            await other.WaitAsync(ct);
            return true;
        }
        catch (OperationCanceledException) { return false; }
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

    /// <summary>
    /// Whether a send that passed its deadline is still with the client on a link of <paramref name="connection"/>. A link
    /// error, an ended session included, reaches every send in flight there, so a message alone may meet that send's error.
    /// </summary>
    private bool AbandonedOn(IConnection connection)
    {
        foreach (var (_, link) in _links)
        {
            if (Volatile.Read(ref link.Current) is { } sender && sender.Connection == connection && Volatile.Read(ref sender.Abandoned) > 0) return true;
        }
        foreach (var (_, link) in _formatLinks)
        {
            if (Volatile.Read(ref link.Current) is { } sender && sender.Connection == connection && Volatile.Read(ref sender.Abandoned) > 0) return true;
        }
        return false;
    }

    /// <summary>
    /// Whether every message goes to one target: no routing key per type and no wire formats. Otherwise a target that is gone
    /// leaves the others, so it is a missing destination and not an outage.
    /// </summary>
    private bool OnlyTarget => _routingKeyForType is null && _wires is null;

    /// <summary>
    /// Whether the sender's own connection and the sender report open. A sender this publisher dropped as dead counts as
    /// open: it was closed here after a link error, and the messages still in flight on it met that error, not an outage.
    /// A sender closed because its connection went down never counts as open, though the connection may be back by now,
    /// and neither does one whose connection is being replaced or has been (<see cref="Retired"/>).
    /// </summary>
    private bool IsOpen(Link link, Sender sender) => !sender.ConnectionLost && ConnectionOpen(sender)
        && (sender.Publisher.State == State.Open || Volatile.Read(ref link.Current) != sender);

    /// <summary>
    /// The result of a send that threw. A sender that another message's link error made this publisher drop is closed, so the
    /// client can throw for each message that had read it before: that error is not theirs, and the broker is not down.
    /// </summary>
    private OutboxPublishResult Thrown(Exception error, Link link, Sender sender, bool alone)
    {
        var open = IsOpen(link, sender);
        return open && !alone && Volatile.Read(ref link.Current) != sender
            ? OutboxPublishResult.Interrupted(OutboxErrorText.Describe(error))
            : Amqp10Outcomes.Classify(error, open);
    }

    /// <summary>Whether the sender's connection reports open and is not being replaced.</summary>
    private bool ConnectionOpen(Sender sender) => sender.Connection.State == State.Open && !Retired(sender.Connection);

    /// <summary>
    /// When the publisher's connection leaves <see cref="State.Open"/>, its senders are closed. The client then has none of
    /// them to reattach when it recovers the connection, and the next send on each link opens a new one: this publisher
    /// alone recovers its links. The sends in flight on them end as an outage.
    /// </summary>
    private void OnConnectionStateChanged(object changed, State previous, State current, Error? failureCause)
    {
        if (current == State.Open || !ReferenceEquals(changed, Connection)) return;
        foreach (var link in _links.Values.Concat(_formatLinks.Values))
        {
            if (Volatile.Read(ref link.Current) is not { } sender || sender.Connection != changed) continue;
            // Before the drop, so no send reads the sender as dropped for a link error.
            sender.ConnectionLost = true;
            // The close is not awaited: this runs on the client's thread, which the close would wait for.
            Drop(link, sender);
        }
    }

    /// <summary>
    /// A connection a replacement closed that reports open again: the client recovered it by itself after the close was
    /// cut short (a broker that stopped answering, then a cut). Nothing else holds it, so it is closed once more, with the
    /// senders the client reattached in it. A retired connection that is still the current one is replaced by the next
    /// open anyway. Not awaited, as in <see cref="OnConnectionStateChanged"/>.
    /// </summary>
    private static void OnRetiredStateChanged(object changed, State previous, State current, Error? failureCause)
    {
        if (current == State.Open && changed is IConnection connection) _ = CloseQuietlyAsync(connection);
    }

    /// <summary>Takes a dead sender out of its link, once, and closes it; the next send opens another.</summary>
    private static void Drop(Link link, Sender sender)
    {
        if (Interlocked.CompareExchange(ref link.Current, null, sender) == sender) _ = CloseQuietlyAsync(sender.Publisher);
    }

    /// <summary>
    /// The link's sender, opened unless another caller did so meanwhile, or why it cannot be opened. A failure is kept for
    /// <see cref="RetryOpenAfter"/>, so the sends that wait behind a failed open share its result and do not each try again.
    /// An open that failed on a connection the publisher then replaced is tried once more, on the new connection.
    /// <paramref name="alone"/>: for a message sent alone, an ended session is replaced at once (see
    /// <see cref="ReplaceConnectionAsync"/>), and another send's failure of that kind is not its answer.
    /// </summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<(Sender? Sender, FailedOpen? Failed)> OpenAsync(Link link, bool alone, CancellationToken ct)
    {
        if (RecentFailure(link, alone) is { } recent) return (null, recent);
        await link.Opening.WaitAsync(ct);
        try
        {
            if (Volatile.Read(ref link.Current) is { } opened) return (opened, null);
            if (RecentFailure(link, alone) is { } failed) return (null, failed);
            for (var attempt = 0; ; attempt++)
            {
                var connection = Connection;
                // A connection given up (by a replacement that could not connect, or by the client after a failed
                // recovery) opens nothing; it is replaced first. A retired one is given up whatever its state reads: the
                // client may recover it by itself, and every open on it would then end as retired.
                if (connection == Volatile.Read(ref _retiring) || connection.State == State.Closed)
                {
                    await ReplaceConnectionAsync(connection, alone: false, ct);
                    connection = Connection;
                }
                // Still retired: a replacement is running, or one could not connect less than RetryOpenAfter ago.
                if (connection == Volatile.Read(ref _retiring))
                {
                    ct.ThrowIfCancellationRequested();
                    return (null, new FailedOpen(NotReplaced, new InvalidOperationException(NotReplacedText), targetGone: false,
                        sessionEnded: false, connection));
                }
                try
                {
                    var builder = connection.PublisherBuilder();
                    // With no exchange the routing key is a queue name, and the message goes straight to that queue.
                    builder = link.Exchange.Length == 0 ? builder.Queue(link.RoutingKey)
                        : link.RoutingKey.Length == 0 ? builder.Exchange(link.Exchange)
                        : builder.Exchange(link.Exchange).Key(link.RoutingKey);
                    var sender = new Sender(await builder.BuildAsync(ct), connection);
                    Volatile.Write(ref link.Failed, null);
                    // Published with a full fence, then the retirement read: either the replacement lists this sender and
                    // marks it, or this open sees the retirement.
                    Interlocked.Exchange(ref link.Current, sender);
                    if (!Retired(connection)) return (sender, null);
                    // The connection is being replaced under this open: nothing is sent on this sender. It is taken out of the
                    // link but not closed here: the client registered it in the connection before the attach, so the
                    // replacement's close ends it, and a close of ours overlapping that one can make the client's close throw
                    // before it closes the connection.
                    sender.ConnectionLost = true;
                    Interlocked.CompareExchange(ref link.Current, null, sender);
                    // Already replaced: open once more, on the new connection. Still closing: nothing can be sent now.
                    if (attempt == 0 && Connection != connection) continue;
                    var retired = OutboxPublishResult.Outage(RetiredText);
                    return (null, new FailedOpen(retired, new InvalidOperationException(RetiredText), targetGone: false, sessionEnded: false, connection));
                }
                // No message was involved: the target is gone, the session has ended or the connection is down.
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    if (LeftBehind(ex, connection) is { } leftBehind) await CloseQuietlyAsync(leftBehind);
                    // Already replaced: the failure is the old connection's. Kept, it would hold back the link on the new one.
                    if (attempt == 0 && Connection != connection) continue;
                    // On a connection that is being replaced the text proves nothing about the target.
                    var targetGone = connection.State == State.Open && !Retired(connection) && Amqp10Outcomes.SaysTargetGone(ex.Message);
                    // An open that fails under an open connection and names no fault of its own link means that the session
                    // has ended (the client never replaces it) or does not answer: only a new connection opens links again.
                    var sessionEnded = connection.State == State.Open && !targetGone && Amqp10Outcomes.MayMeanTheSessionEnded(ex.Message);
                    var failure = new FailedOpen(OpenFailed(link, ex, targetGone), ex, targetGone, sessionEnded, connection);
                    Volatile.Write(ref link.Failed, failure);
                    if (!sessionEnded) return (null, failure);
                    // A message alone held to the limit would end the dispatcher's round as an outage, and every later round
                    // the same way. Only its first attempt skips the limit.
                    await ReplaceConnectionAsync(connection, alone && attempt == 0, ct);
                    if (attempt > 0 || Connection == connection) return (null, failure);
                }
            }
        }
        finally { link.Opening.Release(); }
    }

    private static FailedOpen? RecentFailure(Link link, bool alone) =>
        Volatile.Read(ref link.Failed) is { } failed && !(alone && failed.SessionEnded)
            && Environment.TickCount64 - failed.At < (long)RetryOpenAfter.TotalMilliseconds ? failed : null;

    /// <summary>
    /// What a failed open stands for. A target of several that does not exist is that target's own trouble; anything else
    /// (the only target, a session the broker ended, a connection that is down) means that no message can be sent.
    /// </summary>
    private OutboxPublishResult OpenFailed(Link link, Exception error, bool targetGone)
    {
        // The client gives no error code, only text: its whole exception, with the stack and the connection settings.
        var message = error.Message;
        string text;
        if (message.LastIndexOf("error: ", StringComparison.Ordinal) is >= 0 and var at)
        {
            var line = message.AsSpan(at + "error: ".Length);
            if (line.IndexOfAny('\r', '\n') is >= 0 and var end) line = line[..end];
            text = $"Failed to create sender link to exchange '{link.Exchange}', routing key '{link.RoutingKey}': {line}";
            text = OutboxErrorText.Cap(text);
        }
        else text = OutboxErrorText.Describe(error);
        return targetGone ? Amqp10Outcomes.TargetGone(text, OnlyTarget) : OutboxPublishResult.Outage(text);
    }

    /// <summary>
    /// The publisher that a failed open left in the connection, to be closed. The client registers it before it attaches
    /// the link and keeps it when the attach fails, and at the next recovery it would try to reattach every one of them,
    /// one after another. The failure's text carries the publisher's id, which is how it is found.
    /// A publisher whose attach was never answered (a session the broker ended, a timeout) cannot be found this way; the
    /// publisher then replaces the connection, which discards it.
    /// </summary>
    private static IPublisher? LeftBehind(Exception error, IConnection connection)
    {
        const string Key = "id=";
        const int GuidLength = 36;
        var message = error.Message.AsSpan();
        var at = message.IndexOf(Key, StringComparison.Ordinal);
        if (at < 0 || message.Length < at + Key.Length + GuidLength || !Guid.TryParse(message.Slice(at + Key.Length, GuidLength), out _)) return null;
        var id = message.Slice(at, Key.Length + GuidLength);
        foreach (var candidate in connection.Publishers)
        {
            if (candidate.ToString().AsSpan().Contains(id, StringComparison.Ordinal)) return candidate;
        }
        return null;
    }

    /// <summary>
    /// Closes a sender whose link the broker has already detached, or a connection that is given up; whatever it throws
    /// says nothing new.
    /// </summary>
    private static async Task CloseQuietlyAsync(ILifeCycle closable)
    {
        try { await closable.CloseAsync(); }
        catch (Exception)
        {
            // The link or the connection is already gone.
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
    /// ended, and closes the links and then the connection. Idempotent.
    /// </summary>
    public ValueTask DisposeAsync()
    {
        lock (_gate) return new ValueTask(_disposeTask ??= DisposeCoreAsync());
    }

    private async Task DisposeCoreAsync()
    {
        // Under _gate (DisposeAsync holds it up to the first await): new sends are refused at once, and the links are closed
        // only once every send that counted itself in has ended. Sends held back behind a message alone report disposed
        // when it ends, and send nothing.
        _disposed = true;
        Interlocked.Exchange(ref _gated, 1);
        if (Volatile.Read(ref _active) == 0) _drained.TrySetResult();
        await _drained.Task;
        List<Exception>? errors = null;
        var links = _links.Values.Concat(_formatLinks.Values);
        foreach (var link in links)
        {
            if (Interlocked.Exchange(ref link.Current, null) is not { } sender) continue;
            try { await sender.Publisher.CloseAsync(); }
            catch (Exception ex) { (errors ??= []).Add(ex); }
        }
        // A replacement still connecting finishes first, so the connection closed here is the last one opened.
        await _replacing.WaitAsync();
        try
        {
            var connection = Connection;
            connection.ChangeState -= OnConnectionStateChanged;
            try { await connection.CloseAsync(); }
            // A connection that is closed already, by the broker or by a failed replacement, has nothing left to close.
            catch (Exception ex) when (connection.State != State.Closed) { (errors ??= []).Add(ex); }
            catch (Exception)
            {
                // Closed already.
            }
        }
        finally { _replacing.Release(); }
        if (errors is not null) OutboxThrowHelper.ThrowAggregate(errors);
    }
}
