using CommunityToolkit.Diagnostics;
using System.Text;
using System.Threading.Tasks.Sources;
using Dekaf.Producer;
using Dekaf.Serialization;

namespace Princz.Outbox.Transport.KafkaDekaf;

/// <summary>The headers of one record in flight and the arrays their values are written into, reused for the next record.</summary>
/// <remarks>
/// The client can still read the value arrays while a send waits for buffer room (Dekaf 1.29.0, <c>PendingAppend</c>
/// holds the header snapshot until the record is appended), and after a canceled send nobody knows when it stops. So a
/// set of headers is written again only after the client delivered its record; after any other end it is dropped, and
/// the next record gets a new one. The type and content texts are shared arrays nobody writes to.
/// <para>
/// A mutable value, kept inline in its waiter and in the single send's pool, so it costs no object of its own. Fill it
/// through a reference to where it lives: a copy would forget a trace buffer it grew. <c>default</c> holds no arrays;
/// make one with <c>new()</c>.
/// </para>
/// </remarks>
internal struct KafkaDekafRecordHeaders
{
    private const int GuidTextLength = 36;
    private readonly Headers _headers = new(capacity: 6);
    private readonly byte[] _id = new byte[GuidTextLength];
    private readonly byte[] _correlationId = new byte[GuidTextLength];
    private byte[] _traceParent = [];

    public KafkaDekafRecordHeaders() { }

    /// <summary>Writes the headers of <paramref name="stored"/> and returns them with the record's key (null for none).</summary>
    internal Headers Fill(in OutboxStoredMessage stored, bool keyByCorrelationId, byte[] type, byte[] contentType, byte[]? contentEncoding,
        out byte[]? key, KafkaDekafWireFormat? wire = null)
    {
        _headers.Clear();
        // First, because a reader takes the last header of a name, and that must be the library's. Arrays of their own: rows with
        // application headers are the exception.
        var headers = stored.ReadHeaders();
        for (var i = 0; i < headers.Count; i++)
            _headers.Add(new Header(headers[i].Key, Encoding.UTF8.GetBytes(OutboxWireText.HeaderText(headers[i].Value))));
        stored.WireId.TryFormat(_id, out _, "D");
        _headers.Add(new Header(KafkaDekafOutboxHeaders.MessageId, _id));
        _headers.Add(new Header(KafkaDekafOutboxHeaders.Type, type));
        _headers.Add(new Header(KafkaDekafOutboxHeaders.ContentType, contentType));
        if (contentEncoding is not null) _headers.Add(new Header(KafkaDekafOutboxHeaders.ContentEncoding, contentEncoding));
        key = null;
        if (stored.CorrelationId is { } correlationId)
        {
            correlationId.TryFormat(_correlationId, out _, "D");
            _headers.Add(new Header(KafkaDekafOutboxHeaders.CorrelationId, _correlationId));
            // The key is the correlation header's bytes; the client copies it like the value.
            if (keyByCorrelationId) key = _correlationId;
        }
        var traceParent = stored.TraceParent.Span;
        if (!traceParent.IsEmpty)
        {
            // A W3C traceparent has one length, so the array is made once.
            if (_traceParent.Length < traceParent.Length) _traceParent = new byte[traceParent.Length];
            traceParent.CopyTo(_traceParent);
            _headers.Add(new Header(KafkaDekafOutboxHeaders.TraceParent, _traceParent.AsMemory(0, traceParent.Length)));
        }
        if (wire is not null)
        {
            foreach (var header in wire.Headers)
            {
                ReadOnlyMemory<byte> value = header.Value switch
                {
                    OutboxWireValue.Constant => header.Constant,
                    OutboxWireValue.MessageId => _id,
                    OutboxWireValue.CorrelationId => stored.CorrelationId is null ? default : _correlationId,
                    OutboxWireValue.TraceParent => _traceParent.AsMemory(0, traceParent.Length),
                    _ => OutboxWireText.StoredId(header.Value, stored) is { } id ? Encoding.UTF8.GetBytes(id) : default(ReadOnlyMemory<byte>),
                };
                if (!value.IsEmpty) _headers.Add(new Header(header.Name, value));
            }
        }
        // No timestamp is set, so the record carries the send time: the id's time would make a backlogged row break the
        // broker's message.timestamp.before.max.ms and age out of retention as soon as it is appended.
        return _headers;
    }
}

/// <summary>
/// One record handed to the client with a delivery handler: its headers, the handler, and the wait for its outcome.
/// Owned by the sender until it has read the result and by the client until the handler has run; only when both have
/// let go may the next send reuse it, so a late outcome never reaches a new message.
/// </summary>
/// <remarks>
/// The client has no state argument for a delivery handler, so each waiter carries a delegate of its own.
/// </remarks>
internal sealed class KafkaDekafDeliveryWaiter : IValueTaskSource<OutboxPublishResult>
{
    internal static readonly OutboxPublishResult Canceled =
        OutboxPublishResult.Unavailable("The publish was canceled before Kafka reported the delivery; the message may still arrive.");
    private static readonly OutboxPublishResult Shutdown =
        OutboxPublishResult.Unavailable("The producer shut down before Kafka reported the delivery; the message may still arrive.");

    private readonly KafkaDekafOutboxPublisher _owner;
    private KafkaDekafRecordHeaders _headers = new();
    private ManualResetValueTaskSourceCore<OutboxPublishResult> _core = new() { RunContinuationsAsynchronously = true };
    private CancellationTokenRegistration _cancellation;
    // The waiter and the client each hold a share; the last one to let go gives the waiter back.
    private const int WaiterAndClient = 2;
    private int _owners;
    private int _settled;
    private int _reported;
    // Set when a delivery failed: the headers the client saw are not written again.
    private bool _renewHeaders;

    internal KafkaDekafDeliveryWaiter(KafkaDekafOutboxPublisher owner)
    {
        _owner = owner;
        OnReport = Report;
    }

    /// <summary>The delivery handler given to the client, made once per waiter. It runs on a thread of the client and must not block.</summary>
    internal Action<RecordMetadata, Exception?> OnReport { get; }

    /// <summary>The topic of the record in flight, and whether this send finds out if a topic that failed is back.</summary>
    internal KafkaDekafOutboxPublisher.Topic? Topic;
    internal bool Probe;
    internal KafkaDekafWireFormat? FormatDestination { get; private set; }

    internal void Arm(KafkaDekafOutboxPublisher.Topic topic, bool probe, KafkaDekafWireFormat? destination = null)
    {
        _core.Reset();
        _settled = 0;
        _reported = 0;
        _owners = WaiterAndClient;
        Topic = topic;
        Probe = probe;
        FormatDestination = destination;
        if (!_renewHeaders) return;
        _renewHeaders = false;
        _headers = new KafkaDekafRecordHeaders();
    }

    /// <summary>The headers of the record this waiter is armed for, in place; valid until the waiter is reused.</summary>
    internal ref KafkaDekafRecordHeaders Headers => ref _headers;

    internal bool IsolatedOwner => _owner.Isolated;

    internal bool ManyDestinationsOwner => _owner.ManyDestinations;

    /// <summary>True once the outcome or a cancellation has decided the result, so waiting returns at once.</summary>
    internal bool IsSettled => Volatile.Read(ref _settled) != 0;

    /// <summary>Await exactly once, after the client took the record. A cancellation ends the wait with <see cref="OutboxPublishStatus.Unavailable"/>.</summary>
    internal ValueTask<OutboxPublishResult> WaitAsync(CancellationToken ct)
    {
        // The client keeps its share until it reports; a waiter already settled has nothing left to cancel.
        if (ct.CanBeCanceled && !IsSettled)
            // ! The state is this waiter, passed in the same call.
            _cancellation = ct.UnsafeRegister(static (state, _) => ((KafkaDekafDeliveryWaiter)state!).TrySet(Canceled), this);
        return new ValueTask<OutboxPublishResult>(this, _core.Version);
    }

    /// <summary>The client's delivery handler: the outcome of the record.</summary>
    private void Report(RecordMetadata metadata, Exception? error) =>
        Settle(error, KafkaDekafOutboxPublisher.Classify(error, _owner.Isolated, FormatDestination, _owner.ManyDestinations));

    /// <summary>Decides the result and gives back the client's share: from the handler, or for a hand-over that failed outside it.</summary>
    internal void Settle(Exception? error, OutboxPublishResult result)
    {
        // The client calls once per record. A second call must not count twice here; after a reuse it cannot be told apart.
        if (Interlocked.Exchange(ref _reported, 1) != 0) return;
        if (error is not null) _renewHeaders = true;
        // Counted out before the result is visible, so a caller that has its result never finds this record still in flight.
        _owner.Leave(this, error);
        TrySet(result);
        Release();
    }

    /// <summary>The sender will not read the result: gives back its share, so the client's report alone returns the waiter.</summary>
    internal void Forget() => Release();

    /// <summary>After the producer is disposed: a record it never reported gets its result here, and the client's share of the waiter.</summary>
    internal void AbandonIfInFlight()
    {
        // A waiter in the pool has no share left; one in flight that was reported has given the client's back.
        if (Volatile.Read(ref _owners) == 0 || Interlocked.Exchange(ref _reported, 1) != 0) return;
        _renewHeaders = true;
        _owner.Leave(this, error: null);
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
        _owner.Recycle(this);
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
