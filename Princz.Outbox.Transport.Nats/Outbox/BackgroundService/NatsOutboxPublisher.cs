using CommunityToolkit.Diagnostics;
using System.Buffers;
using System.Collections.Concurrent;
using System.Text;
using System.Runtime.CompilerServices;
using NATS.Client.Core;
using NATS.Client.JetStream;
using NATS.Client.JetStream.Models;
using Princz.Outbox.Threading;

namespace Princz.Outbox.Transport.Nats;

/// <summary>
/// Publishes stored wire bytes to a NATS JetStream stream and completes when the stream has acknowledged each message
/// (a PubAck). The caller owns the connection and the stream: the publisher creates neither and never disposes the
/// connection.
/// </summary>
/// <remarks>
/// Each message is a core NATS request to its subject with the stored bytes as the payload and the headers named in
/// <see cref="NatsOutboxHeaders"/>; the reply is the stream's PubAck. The client copies payload and headers into its own
/// buffers before the call returns, so a message's content is not read after its publish completed.
/// <para>
/// Outcomes: a PubAck, also one that reports a duplicate, is <see cref="OutboxPublishStatus.Published"/>. A message larger
/// than the stream's max_msg_size (err_code 10054) or the server's max_payload is <see cref="OutboxPublishStatus.Rejected"/>.
/// A 503-class PubAck error (insufficient storage, memory or resources, JetStream unavailable or disabled), a connection that is reconnecting or has
/// failed when the publish starts, and a send that fails while the connection is not open (disposed included) are an
/// <see cref="OutboxPublishStatus.Outage"/>; a reconnecting connection is not waited for, because the batch would hold its row
/// locks until the reconnect or the deadline. A connection that never connected connects on the first publish. A subject
/// that no stream captures, a store that refused the message (10077: a stream or subject limit with DiscardNew), a
/// duplicate id still being stored (10158: an earlier send of the row is in flight), an ack timeout and a blocked writer
/// are <see cref="OutboxPublishStatus.Unavailable"/>, which
/// the dispatcher charges as that status describes. Other PubAck errors, an unreadable reply
/// and a reply from a responder that is not JetStream are <see cref="OutboxPublishStatus.Failed"/>. So is an error before the
/// send, when <see cref="NatsOutboxPublisherOptions.SubjectForType"/> or the serializer's content type throws, the subject is
/// not usable, or the serializer's content type has a letter that the connection's header encoding cannot hold: it belongs
/// to that message, also on a connection that has not connected yet.
/// </para>
/// <para>
/// A PubAck error belongs to its own message and nothing a message does closes the connection, so this publisher never
/// reports <see cref="OutboxPublishStatus.Interrupted"/> and keeps the default <see cref="IOutboxPublisher.PublishAloneAsync"/>.
/// </para>
/// <para>
/// When an <c>ActivityListener</c> listens to the "NATS.Net" activity source, the client writes its own send span over the
/// <see cref="NatsOutboxHeaders.TraceParent"/> header.
/// </para>
/// </remarks>
public sealed class NatsOutboxPublisher : IOutboxBatchPublisher, IAsyncDisposable, IOutboxWireFormatsPublisher
{
    // Nothing was sent, so a dispatcher still running during host shutdown must not charge the message.
    private static readonly OutboxPublishResult Disposed = OutboxPublishResult.Outage("The publisher is disposed.");
    private static readonly OutboxPublishResult Disconnected = OutboxPublishResult.Outage("The NATS connection is not open.");
    private static readonly OutboxPublishResult NoAck = OutboxPublishResult.Failed("The NATS reply carried no PubAck.");
    // JetStream API error codes (err_code), named as nats-server names them.
    private const int StreamMessageExceedsMaximum = 10054, StreamDuplicateMessageConflict = 10158, StreamStoreFailed = 10077,
        StorageResourcesExceeded = 10047, MemoryResourcesExceeded = 10028, InsufficientResources = 10023,
        ClusterNotAvailable = 10008, NotEnabled = 10076, NotEnabledForAccount = 10039;
    private const int ServiceUnavailable = 503;
    // What the client (NATS.Client.Core 3.3.2, SubjectValidator) refuses in a subject, besides an empty one. Check it again
    // when the package is updated.
    private const string SubjectWhitespace = " \t\r\n";
    // The longest wait Task.WaitAsync accepts, which the client's reply timeout uses.
    private static readonly TimeSpan MaxAckTimeout = TimeSpan.FromMilliseconds(uint.MaxValue - 1);

    private readonly INatsConnection _connection;
    private readonly string _subject;
    private readonly Func<int, string?>? _subjectForType;
    private readonly OutboxWireCache<NatsWireFormat>? _wires;
    OutboxWireFormats? IOutboxWireFormatsPublisher.WireFormats => _wires?.Formats;
    // Cached per type id; a hit allocates nothing.
    private readonly ConcurrentDictionary<int, string> _subjects = new();
    private readonly string? _contentType;
    private readonly IOutboxSerializer? _serializer;
    private readonly Encoding _headerEncoding;
    // MaxMsgs, Timeout and ThrowIfNoResponders are set, so the client uses this instance as it is instead of copying it per request.
    private readonly NatsSubOpts _replyOpts;
    // Header sets of finished sends; a set is reused only after the send that held it has completed.
    private readonly ConcurrentQueue<NatsHeaders> _headers = new();
    private readonly Lock _gate = new();
    private readonly TaskCompletionSource _drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    // Publishes and batches in flight, counted under _gate.
    private int _active;
    private bool _disposed;

    /// <summary>Creates a publisher over a caller-owned connection. It does not connect; the first publish does, if needed.</summary>
    /// <exception cref="ArgumentException">
    /// The subject is empty or contains whitespace, the content type is blank, or the content type or a type name or constant
    /// header of a wire format has a letter that the connection's <c>NatsOpts.HeaderEncoding</c> cannot hold.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">The ack timeout is not positive, or longer than about 49 days.</exception>
    public NatsOutboxPublisher(INatsConnection connection, NatsOutboxPublisherOptions options)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.Subject);
        // The client rejects such a subject on every publish, which would charge every message.
        if (options.Subject.AsSpan().IndexOfAny(SubjectWhitespace) >= 0)
            ThrowHelper.ThrowArgumentException(nameof(options), "A NATS subject cannot contain whitespace.");
        if (options.ContentType is not null) ArgumentException.ThrowIfNullOrWhiteSpace(options.ContentType);
        if (options.AckTimeout is { } ackTimeout)
        {
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(ackTimeout, TimeSpan.Zero);
            // The client checks this per request, which would charge every message.
            ArgumentOutOfRangeException.ThrowIfGreaterThan(ackTimeout, MaxAckTimeout);
        }
        _connection = connection;
        _subject = options.Subject;
        _subjectForType = options.SubjectForType;
        _wires = options.WireFormats is { } formats
            ? new(formats, OutboxWireTransport.Nats, static format => new NatsWireFormat(format)) : null;
        _contentType = options.ContentType;
        _serializer = options.Serializer;
        _headerEncoding = connection.Opts.HeaderEncoding;
        // The client writes a header text that its encoding cannot hold with '?' and no error, and the row would count as published.
        var texts = (_wires?.Formats.HeaderTexts(OutboxWireTransport.Nats) ?? []).Append(_contentType).OfType<string>();
        if (texts.FirstOrDefault(text => !Holds(text)) is { } lossy) ThrowHelper.ThrowArgumentException(nameof(options), Lossy(lossy));
        // Thrown no-responders tell a subject without a stream apart from an ack timeout, whatever RequestReplyMode says.
        _replyOpts = new NatsSubOpts { MaxMsgs = 1, Timeout = options.AckTimeout ?? connection.Opts.RequestTimeout, ThrowIfNoResponders = true };
    }

    /// <summary>Publishes <paramref name="message"/> and waits for its PubAck.</summary>
    /// <remarks>
    /// Throws <see cref="OperationCanceledException"/> when <paramref name="ct"/> is canceled: before the call nothing was
    /// sent; later the stream may have stored the message. Canceled while the connection is not open (waiting for the first
    /// connect, or dropped while waiting for the ack), it reports an <see cref="OutboxPublishStatus.Outage"/> instead. A
    /// disposed publisher reports an <see cref="OutboxPublishStatus.Outage"/> and sends nothing.
    /// </remarks>
    public ValueTask<OutboxPublishResult> PublishAsync(OutboxStoredMessage message, CancellationToken ct = default) =>
        SendAsync(message, counted: true, ct);

    /// <summary>
    /// Sends the batch as concurrent requests on the caller's connection, up to <paramref name="maxInFlight"/> waiting for
    /// their PubAcks, and writes each message's outcome to the same index of <paramref name="results"/>. When the limit is
    /// reached the oldest is awaited, so outcomes are written in order.
    /// </summary>
    /// <remarks>
    /// Throws <see cref="OperationCanceledException"/> only for a token canceled before the call. Canceled later, it starts
    /// nothing more, waits for every send it started and returns; messages never started keep the caller's value. A started
    /// send that had not settled is an <see cref="OutboxPublishStatus.Outage"/> when the connection is not open, otherwise
    /// <see cref="OutboxPublishStatus.Unavailable"/>, also when the client was still waiting for its writer and had not
    /// written it: the client does not say which. After the first
    /// <see cref="OutboxPublishStatus.Outage"/> it starts nothing more either. A disposed publisher reports an
    /// <see cref="OutboxPublishStatus.Outage"/> for every message.
    /// </remarks>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    public async ValueTask PublishBatchAsync(IReadOnlyList<OutboxStoredMessage> messages, Memory<OutboxPublishResult> results,
        int maxInFlight, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(messages);
        ArgumentOutOfRangeException.ThrowIfLessThan(results.Length, messages.Count);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxInFlight);
        ct.ThrowIfCancellationRequested();
        var count = messages.Count;
        if (count == 0) return;
        if (!TryEnter())
        {
            results.Span[..count].Fill(Disposed);
            return;
        }
        var window = Math.Min(maxInFlight, count);
        // Message i's send sits at i % window; that place is free again once the send before it there has been awaited.
        var sends = ArrayPool<ValueTask<OutboxPublishResult>>.Shared.Rent(window);
        int started = 0, settled = 0;
        var outage = false;
        try
        {
            while (true)
            {
                if (started < count && started - settled < window && !outage && !ct.IsCancellationRequested)
                {
#pragma warning disable CA2012 // kept to be awaited once, below, in starting order
                    sends[started % window] = SendAsync(messages[started], counted: false, ct);
#pragma warning restore CA2012
                    started++;
                    continue;
                }
                // Every started send is awaited before this returns, so none can read a message's content afterwards.
                if (settled == started) break;
                OutboxPublishResult result;
                try { result = await sends[settled % window]; }
                // ponytail: canceled on an open connection, so written (the stream may hold it) or still queued for the client's
                // writer; NATS.Net does not say which, so a queued one is charged as Unavailable is.
                // Upgrade if the client ever reports whether the write happened.
                catch (OperationCanceledException ex) { result = OutboxPublishResult.Unavailable(OutboxErrorText.Describe(ex)); }
                results.Span[settled++] = result;
                // No message can be sent now, so the rest stay unsent instead of each meeting the same outage.
                outage |= result.Status == OutboxPublishStatus.Outage;
            }
        }
        finally
        {
            sends.AsSpan(0, window).Clear();
            ArrayPool<ValueTask<OutboxPublishResult>>.Shared.Return(sends);
            Leave();
        }
    }

    /// <summary>
    /// One request and its PubAck. Throws only <see cref="OperationCanceledException"/> for a canceled <paramref name="ct"/>
    /// while the connection is open; every other failure is classified.
    /// </summary>
    /// <param name="counted">
    /// A single publish: checks the token, counts itself in flight and leaves on every exit, in this one state machine. A
    /// batch send is counted by its batch.
    /// </param>
    [AsyncMethodBuilder(typeof(SharedPoolValueTaskMethodBuilder<>))]
    private async ValueTask<OutboxPublishResult> SendAsync(OutboxStoredMessage message, bool counted, CancellationToken ct)
    {
        if (counted)
        {
            ct.ThrowIfCancellationRequested();
            if (!TryEnter()) return Disposed;
        }
        try
        {
            // The client would hold the publish until it reconnects or the deadline passes, and the batch its row locks with it.
            if (_connection.ConnectionState is NatsConnectionState.Reconnecting or NatsConnectionState.Failed) return Disconnected;
            NatsWireFormat? wire = null;
            if (_wires is not null && !_wires.TryGet(message, out wire, out var rejection)) return rejection;
            var headers = _headers.TryDequeue(out var reused) ? reused : new NatsHeaders();
            try
            {
                string subject;
                try
                {
                    // First, so the library's own headers win over anything a row holds.
                    if (!message.Metadata.IsEmpty) AddApplicationHeaders(headers, message.ReadHeaders());
                    FillHeaders(headers, message, ContentTypeOf(message), wire);
                    subject = wire?.Subject ?? SubjectFor(message.TypeId);
                }
                // Nothing here uses the connection, so the error is this message's own. Read as an outage on a connection that
                // has not connected yet, it would stop the batch before the message that connects it.
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    return OutboxPublishResult.Failed(OutboxErrorText.Describe(ex));
                }
                // The client copies payload and headers before this completes, also when it first waits for a reconnect.
                var reply = await _connection.RequestAsync(subject, message.Content, headers,
                    NatsRawSerializer<ReadOnlyMemory<byte>>.Default, NatsPubAckReader.Default, requestOpts: null,
                    _replyOpts, ct);
                return Classify(reply);
            }
            // Canceled while the connection is not open is an outage too: waiting for a connect, nothing was written.
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested
                                       || _connection.ConnectionState != NatsConnectionState.Open)
            {
                return Classify(ex, wire?.Subject is null ? null : wire);
            }
            finally
            {
                headers.Clear();
                _headers.Enqueue(headers);
            }
        }
        finally
        {
            if (counted) Leave();
        }
    }

    /// <summary>Throws, which is this message's own failure, for a header that NATS cannot carry unchanged.</summary>
    private void AddApplicationHeaders(NatsHeaders headers, IReadOnlyList<KeyValuePair<string, object>> stored)
    {
        for (var i = 0; i < stored.Count; i++)
        {
            var name = stored[i].Key;
            var text = OutboxWireText.HeaderText(stored[i].Value);
            foreach (var letter in name)
                if (letter is <= ' ' or ':' or > '~')
                    ThrowHelper.ThrowInvalidOperationException($"The header name '{name}' cannot be sent on NATS: it has a space, a colon or a letter outside ASCII.");
            // A header ends at the line break, and a reader takes the spaces around a value away.
            if (text.AsSpan().IndexOfAny('\r', '\n') >= 0 || text.AsSpan().Trim().Length != text.Length)
                ThrowHelper.ThrowInvalidOperationException($"The value of the header '{name}' cannot be sent on NATS unchanged: it has a line break, or a space at its start or end.");
            if (!Ascii.IsValid(text) && !Holds(text)) ThrowHelper.ThrowInvalidOperationException(Lossy(text));
            headers[name] = text;
        }
    }

    internal static void FillHeaders(NatsHeaders headers, in OutboxStoredMessage message, string contentType, NatsWireFormat? wire)
    {
        var id = message.Id.ToString("D");
        var correlation = message.CorrelationId?.ToString("D");
        var trace = message.TraceParent.IsEmpty ? null : Encoding.ASCII.GetString(message.TraceParent.Span);

        headers[NatsOutboxHeaders.MessageId] = id;
        var wireId = message.WireId;
        if (wireId != message.Id) headers[NatsOutboxHeaders.OutsideMessageId] = id = wireId.ToString("D");
        headers[NatsOutboxHeaders.Type] = wire?.TypeName ?? OutboxWireText.TypeName(message.TypeId);
        headers[NatsOutboxHeaders.ContentType] = contentType;
        if (OutboxContentTypes.ContentEncoding(message.Encoding) is { } encoding) headers[NatsOutboxHeaders.ContentEncoding] = encoding;
        if (correlation is not null) headers[NatsOutboxHeaders.CorrelationId] = correlation;
        if (trace is not null) headers[NatsOutboxHeaders.TraceParent] = trace;
        if (wire is null) return;

        foreach (var header in wire.Headers)
        {
            var value = header.Value switch
            {
                OutboxWireValue.Constant => header.Constant,
                OutboxWireValue.MessageId => id,
                OutboxWireValue.CorrelationId => correlation,
                OutboxWireValue.TraceParent => trace,
                _ => OutboxWireText.StoredId(header.Value, message),
            };
            if (value is not null) headers[header.Name] = value;
        }
    }

    internal static OutboxPublishResult Classify(in NatsMsg<PubAckResponse> reply)
    {
        if (reply.Error is { } error) return OutboxPublishResult.Failed(OutboxErrorText.Describe(error));
        if (reply.Data is not { } ack) return NoAck;
        // A successful PubAck includes both the stream and the stored sequence, also for a duplicate.
        if (ack.Error is not { } failure)
            return string.IsNullOrWhiteSpace(ack.Stream) || ack.Seq == 0 ? NoAck : OutboxPublishResult.Published;
        var text = $"JetStream refused the message: {failure.Code} (err_code {failure.ErrCode}) {failure.Description}";
        return failure.ErrCode switch
        {
            // The stream's max_msg_size: it never fits.
            StreamMessageExceedsMaximum => OutboxPublishResult.Rejected(text),
            // 10158: the server is still storing an earlier send of the same id, so the outcome is unknown, as with an ack
            // timeout. 10077: the store refused it (limits with DiscardNew), which a per-subject limit does for one subject
            // only. The dispatcher charges either as Unavailable.
            StreamDuplicateMessageConflict or StreamStoreFailed => OutboxPublishResult.Unavailable(text),
            // Insufficient storage, memory or resources, JetStream unavailable or disabled.
            StorageResourcesExceeded or MemoryResourcesExceeded or InsufficientResources or ClusterNotAvailable or NotEnabled
                or NotEnabledForAccount => OutboxPublishResult.Outage(text),
            _ when failure.Code == ServiceUnavailable => OutboxPublishResult.Outage(text),
            _ => OutboxPublishResult.Failed(text),
        };
    }

    private OutboxPublishResult Classify(Exception ex, NatsWireFormat? destination)
    {
        // The client refused this message alone (headers and payload above max_payload), and nothing was sent.
        if (ex is NatsPayloadTooLargeException) return OutboxPublishResult.Rejected(OutboxErrorText.Describe(ex));
        // No message can be sent, whatever happened to this one, so this must not charge it.
        if (_connection.ConnectionState != NatsConnectionState.Open) return OutboxPublishResult.Outage(OutboxErrorText.Describe(ex));
        if (ex is NatsNoRespondersException)
        {
            var text = OutboxErrorText.Describe("No JetStream stream captures the subject. ", ex);
            // With one subject no message can be sent: an outage, unless the dispatcher finds the broker reachable. With a
            // subject per type or wire formats, other subjects may have a stream: this message's destination is missing.
            return destination?.Missing(text) ?? (_subjectForType is null && _wires is null
                ? OutboxPublishResult.Unavailable(text) : OutboxPublishResult.MissingDestination(text));
        }
        return ex switch
        {
            // No ack in time (the stream may have stored it), or the writer stayed blocked (it was not sent).
            NatsNoReplyException or NatsTimeoutException or OperationCanceledException => OutboxPublishResult.Unavailable(OutboxErrorText.Describe(ex)),
            NatsConnectionFailedException or ObjectDisposedException or NatsServerException { IsAuthError: true } =>
                OutboxPublishResult.Outage(OutboxErrorText.Describe(ex)),
            _ => OutboxPublishResult.Failed(OutboxErrorText.Describe(ex)),
        };
    }

    // The option was checked by the constructor and the known content types are ASCII, so only a serializer's text can fail
    // here; the throw is this message's own failure (SendAsync). Ascii.IsValid keeps the usual case free of allocations.
    private string ContentTypeOf(in OutboxStoredMessage message)
    {
        var text = OutboxWireText.ContentType(_contentType, _serializer, message.Format);
        return ReferenceEquals(text, _contentType) || Ascii.IsValid(text) || Holds(text) ? text
            : ThrowHelper.ThrowInvalidOperationException<string>(Lossy(text));
    }

    // A strict encoding (EncoderFallback.ExceptionFallback) throws instead of writing '?': it cannot hold the text either.
    private bool Holds(string text)
    {
        try { return _headerEncoding.GetString(_headerEncoding.GetBytes(text)) == text; }
        catch (EncoderFallbackException) { return false; }
    }

    private string Lossy(string text) =>
        $"'{text}' cannot be sent in a NATS header with the connection's HeaderEncoding ({_headerEncoding.WebName}): the client would " +
        "send '?' in its place, or throw with a strict encoding. Use an ASCII name, or set NatsOpts.HeaderEncoding to an encoding " +
        "that holds it (UTF-8) on this connection and on the connection of every consumer.";

    // ! The lambda runs only when _subjectForType is set; the first branch takes null.
    private string SubjectFor(int typeId) => _subjectForType is null ? _subject
        : _subjects.GetOrAdd(typeId, static (id, self) => self._subjectForType!(id) is { } subject ? Usable(subject, id) : self._subject, this);

    /// <summary>Throws for a subject the client would refuse. Runs inside the factory above, so an unusable one is never cached.</summary>
    private static string Usable(string subject, int typeId) => subject.Length > 0 && subject.AsSpan().IndexOfAny(SubjectWhitespace) < 0 ? subject
        : ThrowHelper.ThrowInvalidOperationException<string>(
            $"{nameof(NatsOutboxPublisherOptions.SubjectForType)} returned '{subject}' for type id {typeId}; a NATS subject is not empty and has no whitespace.");

    /// <summary>Counts one publish, or one batch, as in flight. False once the publisher is disposed.</summary>
    private bool TryEnter()
    {
        lock (_gate)
        {
            if (_disposed) return false;
            _active++;
            return true;
        }
    }

    private void Leave()
    {
        lock (_gate)
        {
            if (--_active == 0 && _disposed) _drained.TrySetResult();
        }
    }

    /// <summary>
    /// Makes every later publish report an <see cref="OutboxPublishStatus.Outage"/> and completes when the publishes in
    /// flight have finished. Idempotent. The connection stays open: the caller owns it.
    /// </summary>
    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            _disposed = true;
            if (_active == 0) _drained.TrySetResult();
        }
        return new ValueTask(_drained.Task);
    }
}
