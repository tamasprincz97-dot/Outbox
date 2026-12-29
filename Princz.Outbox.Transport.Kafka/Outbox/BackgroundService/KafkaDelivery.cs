using CommunityToolkit.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Tasks.Sources;
using Confluent.Kafka;

namespace Princz.Outbox.Transport.Kafka;

/// <summary>
/// The wait for one message's delivery report. Owned by the sender until it has read the result and by the producer until the
/// report has run; only when both have let go may the next send reuse it, so a late report never reaches a new message.
/// </summary>
internal sealed class KafkaDeliveryWaiter : IValueTaskSource<OutboxPublishResult>
{
    private static readonly OutboxPublishResult Canceled =
        OutboxPublishResult.Unavailable("The publish was canceled before Kafka reported the delivery; the message may still arrive.");
    private static readonly OutboxPublishResult Shutdown =
        OutboxPublishResult.Unavailable("The producer shut down before Kafka reported the delivery; the message may still arrive.");

    private KafkaOutboxPublisher? _owner;
    private readonly bool _isolated;
    private readonly bool _manyDestinations;
    private ManualResetValueTaskSourceCore<OutboxPublishResult> _core = new() { RunContinuationsAsynchronously = true };
    private CancellationTokenRegistration _cancellation;
    // The waiter and the producer each hold a share; the last one to let go gives the waiter back.
    private const int WaiterAndProducer = 2;
    private int _owners;
    private int _settled;

    /// <summary>This waiter's index in its publisher's in-flight list, or -1 when not in it. Read and written under the publisher's lock.</summary>
    internal int Slot = -1;
    internal KafkaWireFormat? FormatDestination { get; set; }

    internal KafkaDeliveryWaiter(KafkaOutboxPublisher owner, bool isolated, bool manyDestinations)
    {
        _owner = owner;
        _isolated = isolated;
        _manyDestinations = manyDestinations;
        OnReport = Report;
    }

    /// <summary>The delivery handler given to Produce, made once per waiter. It runs on the producer's poll thread.</summary>
    internal Action<DeliveryReport<byte[]?, byte[]>> OnReport { get; }

    internal void Arm()
    {
        _core.Reset();
        _settled = 0;
        _owners = WaiterAndProducer;
    }

    /// <summary>True once the report or a cancellation has decided the result, so waiting returns at once.</summary>
    internal bool IsSettled => Volatile.Read(ref _settled) != 0;

    /// <summary>Await exactly once, after a successful Produce. A cancellation ends the wait with <see cref="OutboxPublishStatus.Unavailable"/>.</summary>
    internal ValueTask<OutboxPublishResult> WaitAsync(CancellationToken ct)
    {
        // The producer keeps its share until the report comes; a waiter already settled has nothing left to cancel.
        if (ct.CanBeCanceled && !IsSettled)
            // ! The state is this waiter, passed in the same call.
            _cancellation = ct.UnsafeRegister(static (state, _) => ((KafkaDeliveryWaiter)state!).TrySet(Canceled), this);
        return new ValueTask<OutboxPublishResult>(this, _core.Version);
    }

    /// <summary>Produce failed, so no report will come and nobody will wait: give back both shares.</summary>
    internal void Disarm()
    {
        Release();
        Release();
    }

    private void Report(DeliveryReport<byte[]?, byte[]> report)
    {
        // Counted out before the result is visible, so a caller that has its result never finds this message still in flight.
        // ! Only Abandon clears the owner, after the poll thread that reports has stopped.
        _owner!.Leave(this);
        TrySet(KafkaOutboxPublisher.Classify(report.Error, reported: true, isolated: _isolated, destination: FormatDestination,
            manyDestinations: _manyDestinations));
        Release();
    }

    // The poll thread has stopped, so this takes the producer's share of the waiter.
    internal void Abandon()
    {
        // Confluent can retain the callback handle when a report is dropped. Do not let it retain the publisher too.
        _owner = null;
        TrySet(Shutdown);
        Release();
    }

    private void TrySet(OutboxPublishResult result)
    {
        if (Interlocked.Exchange(ref _settled, 1) == 0) _core.SetResult(result);
    }

    private void Release()
    {
        if (Interlocked.Decrement(ref _owners) != 0) return;
        FormatDestination = null;
        if (_owner is { } owner) owner.Recycle(this);
        else _core.Reset(); // Release any continuation still rooted by a dropped Confluent callback.
    }

    public OutboxPublishResult GetResult(short token)
    {
        try { return _core.GetResult(token); }
        finally
        {
            // Waits for a running cancellation callback, so it cannot settle the waiter's next use.
            _cancellation.Dispose();
            _cancellation = default;
            Release();
        }
    }

    public ValueTaskSourceStatus GetStatus(short token) => _core.GetStatus(token);

    public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags) =>
        _core.OnCompleted(continuation, state, token, flags);
}

/// <summary>
/// The message object one thread fills and produces, reused for every message of that thread. Confluent reads the message,
/// its headers and their values only inside Produce and librdkafka copies them there (MSG_F_COPY, headers_add); with the
/// report fields set to none it keeps no reference to the key or value. So nothing here may be awaited between
/// <see cref="Fill"/> and Produce, and everything is free again once Produce returns.
/// </summary>
internal sealed class KafkaMessageScratch
{
    [ThreadStatic] private static KafkaMessageScratch? t_current;
    // Confluent sends the whole array. Keep the last allocated scratch array up to 1 MiB, plus one small array
    // for mixed batches that repeatedly switch between two lengths (KafkaOutboxPublisherOptions.ReuseAlternatePayloadArray).
    private const int MaxKeptPayload = 1 << 20;
    private const int MaxAlternatePayload = 16 * 1024;

    private readonly Message<byte[]?, byte[]> _message = new();
    private readonly ValueHeader _id = new(KafkaOutboxHeaders.MessageId) { Value = new byte[36] };
    private readonly ValueHeader _type = new(KafkaOutboxHeaders.Type);
    private readonly ValueHeader _contentType = new(KafkaOutboxHeaders.ContentType);
    private readonly ValueHeader _contentEncoding = new(KafkaOutboxHeaders.ContentEncoding);
    private readonly ValueHeader _correlationId = new(KafkaOutboxHeaders.CorrelationId) { Value = new byte[36] };
    private readonly ValueHeader _traceParent = new(KafkaOutboxHeaders.TraceParent);
    // Confluent's Headers cannot be cleared, so there is one list per combination of the optional headers.
    private readonly Headers?[] _headerSets = new Headers?[8];
    // A worker thread outlives publishers. Weak keys let the per-thread lists disappear with the format.
    private ConditionalWeakTable<KafkaWireFormat, Headers?[]>? _formattedHeaderSets;
    // The optional headers a message carries: the index of its list in _headerSets.
    private const int HasContentEncoding = 1, HasCorrelationId = 2, HasTraceParent = 4;
    private byte[] _payload = [];
    private byte[] _alternatePayload = [];

    internal static KafkaMessageScratch Current => t_current ??= new KafkaMessageScratch();

    /// <summary>The scratch message carrying <paramref name="stored"/>; valid until this thread fills it again.</summary>
    /// <param name="reuseAlternatePayload">
    /// <see cref="KafkaOutboxPublisherOptions.ReuseAlternatePayloadArray"/> of the calling publisher. Passed per call because
    /// publishers with different settings share this thread's scratch.
    /// </param>
    internal Message<byte[]?, byte[]> Fill(in OutboxStoredMessage stored, bool keyByCorrelationId, byte[] type, byte[] contentType,
        byte[]? contentEncoding, KafkaWireFormat? wire = null, bool reuseAlternatePayload = true)
    {
        var content = stored.Content.Span;
        // Confluent takes only a whole array and sends its full length, so the copy needs an array of exactly this length.
        var payload = _payload.Length == content.Length ? _payload : GetOrAllocatePayload(content.Length, reuseAlternatePayload);
        content.CopyTo(payload);
        stored.WireId.TryFormat(_id.Value, out _, "D");
        _type.Value = type;
        _contentType.Value = contentType;
        var set = 0;
        if (contentEncoding is not null)
        {
            _contentEncoding.Value = contentEncoding;
            set |= HasContentEncoding;
        }
        if (stored.CorrelationId is { } correlationId)
        {
            correlationId.TryFormat(_correlationId.Value, out _, "D");
            set |= HasCorrelationId;
        }
        var traceParent = stored.TraceParent.Span;
        if (!traceParent.IsEmpty)
        {
            // A W3C traceparent has one length, so the array is made once per thread.
            if (_traceParent.Value.Length != traceParent.Length) _traceParent.Value = new byte[traceParent.Length];
            traceParent.CopyTo(_traceParent.Value);
            set |= HasTraceParent;
        }
        // Timestamp stays Timestamp.Default (the send time): the id time would make a backlogged row break the broker's
        // message.timestamp.before.max.ms and age out of retention as soon as it is appended.
        // The key is the correlation header's bytes: librdkafka copies it inside Produce like the value.
        _message.Key = keyByCorrelationId && (set & HasCorrelationId) != 0 ? _correlationId.Value : null;
        _message.Value = payload;
        var sets = wire is null ? _headerSets
            : (_formattedHeaderSets ??= new()).GetValue(wire, static _ => new Headers?[8]);
        _message.Headers = (stored.Metadata.IsEmpty ? null : OwnHeaders(set, wire, stored)) ?? (sets[set] ??= HeaderSet(set, wire));
        return _message;
    }

    /// <summary>A list for this message alone, when its metadata holds headers or ids that become headers; null for an outside id
    /// only. The row's headers come first, because a reader takes the last header of a name, and that must be the library's.</summary>
    private Headers? OwnHeaders(int set, KafkaWireFormat? wire, in OutboxStoredMessage stored)
    {
        Headers? own = null;
        var headers = stored.ReadHeaders();
        for (var i = 0; i < headers.Count; i++)
            (own ??= []).Add(headers[i].Key, Encoding.UTF8.GetBytes(OutboxWireText.HeaderText(headers[i].Value)));
        if (wire is not null)
        {
            foreach (var header in wire.Headers)
            {
                if (header.Value is OutboxWireValue.ConversationId or OutboxWireValue.StoredConversationId or OutboxWireValue.InitiatorId
                    && OutboxWireText.StoredId(header.Value, stored) is { } id)
                    (own ??= []).Add(header.Name, Encoding.UTF8.GetBytes(id));
            }
        }
        if (own is null) return null;
        foreach (var header in HeaderSet(set, wire)) own.Add(header);
        return own;
    }

    // Only a length change gets here, so the flag costs nothing on the hit path.
    private byte[] GetOrAllocatePayload(int length, bool reuseAlternate)
    {
        if (reuseAlternate && _alternatePayload.Length == length) return _alternatePayload;

        var payload = GC.AllocateUninitializedArray<byte>(length);
        if (length <= MaxKeptPayload)
        {
            // Off keeps the last array only and lets go of an alternate an earlier publisher on this thread kept. On, an outgoing
            // array that is too large to keep leaves the alternate as it is.
            if (!reuseAlternate) _alternatePayload = [];
            else if (_payload.Length <= MaxAlternatePayload) _alternatePayload = _payload;
            _payload = payload;
        }
        return payload;
    }

    private Headers HeaderSet(int set, KafkaWireFormat? wire)
    {
        var headers = new Headers { _id, _type, _contentType };
        if ((set & HasContentEncoding) != 0) headers.Add(_contentEncoding);
        if ((set & HasCorrelationId) != 0) headers.Add(_correlationId);
        if ((set & HasTraceParent) != 0) headers.Add(_traceParent);
        if (wire is not null)
        {
            foreach (var header in wire.Headers)
            {
                switch (header.Value)
                {
                    case OutboxWireValue.Constant:
                        if (header.Constant is { } value) headers.Add(header.Name, value);
                        break;
                    case OutboxWireValue.MessageId:
                        headers.Add(new AliasedHeader(header.Name, _id));
                        break;
                    case OutboxWireValue.CorrelationId:
                        if ((set & HasCorrelationId) != 0) headers.Add(new AliasedHeader(header.Name, _correlationId));
                        break;
                    case OutboxWireValue.TraceParent:
                        if ((set & HasTraceParent) != 0) headers.Add(new AliasedHeader(header.Name, _traceParent));
                        break;
                    case OutboxWireValue.ConversationId or OutboxWireValue.StoredConversationId or OutboxWireValue.InitiatorId:
                        // Not the same for every message of the set: OwnHeaders adds them.
                        break;
                    default:
                        return ThrowHelper.ThrowArgumentOutOfRangeException<Headers>(nameof(wire));
                }
            }
        }
        return headers;
    }

    private sealed class AliasedHeader(string key, ValueHeader source) : IHeader
    {
        public string Key => key;
        public byte[] GetValueBytes() => source.Value;
    }

    /// <summary>A header whose value array is replaced or rewritten for each message. Values are always exact-length.</summary>
    private sealed class ValueHeader(string key) : IHeader
    {
        internal byte[] Value = [];
        public string Key => key;
        public byte[] GetValueBytes() => Value;
    }
}
