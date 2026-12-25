using CommunityToolkit.Diagnostics;
using System.Buffers;
using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.CompilerServices;
using Confluent.Kafka;

namespace Princz.Outbox.Transport.Kafka;

/// <summary>Where and how <see cref="KafkaOutboxPublisher"/> sends. The same semantics as the RabbitMQ publisher's options.</summary>
public sealed class KafkaOutboxPublisherOptions
{
    /// <summary>The topic every message goes to unless <see cref="TopicForType"/> names another. Required, not empty.</summary>
    public string Topic { get; set; } = string.Empty;
    /// <summary>Optional MassTransit and Wolverine wire formats. A format topic overrides this publisher's topic selection.</summary>
    public OutboxWireFormats? WireFormats { get; set; }
    /// <summary>
    /// Optional topic per message type id. The result is cached. Concurrent first sends can call the selector more than
    /// once for the same type, so it must be deterministic and free of side effects. Null (or no map) means <see cref="Topic"/>.
    /// </summary>
    public Func<int, string?>? TopicForType { get; set; }
    /// <summary>Overrides the content type of every message, which otherwise comes from the row's stored format.</summary>
    public string? ContentType { get; set; }
    /// <summary>Maps custom formats (1000 and above) to a content type. Known formats map through <see cref="OutboxContentTypes"/>
    /// without it; an unmapped format is sent as application/octet-stream.</summary>
    public IOutboxSerializer? Serializer { get; set; }
    /// <summary>
    /// Sends a row that has a correlation id with that id as the Kafka key (the text of the
    /// <see cref="KafkaOutboxHeaders.CorrelationId"/> header), so rows that share a correlation id go to one partition.
    /// A row without one keeps a null key. Off by default. Publishes run concurrently and a retry comes later, so a shared
    /// partition does not by itself order the rows.
    /// </summary>
    public bool KeyByCorrelationId { get; set; }
    /// <summary>
    /// Keeps a second payload array per publishing thread. Confluent sends a whole array, so each message is copied into an
    /// array of exactly its length; the thread keeps the last one (up to 1 MiB) and, when this is on, also the one it replaced
    /// if that one is 16 KiB or less. On by default.
    /// <para>
    /// It helps when payload lengths alternate between two values or come in runs that return to an earlier length: such a
    /// message reuses the kept array instead of allocating one. It does nothing for one fixed length, for lengths that jitter
    /// (each one new), or when both alternating lengths are over 16 KiB (the smaller one must be 16 KiB or less to be kept).
    /// The cost is one more array of at most 16 KiB per publishing thread, held as long as the thread lives. The array is per
    /// thread and shared by every Confluent publisher on it; a publisher with this off never uses it.
    /// </para>
    /// </summary>
    public bool ReuseAlternatePayloadArray { get; set; } = true;
    /// <summary>
    /// Receives every error the producer raises: a broker that cannot be reached, failed authentication or TLS, all brokers
    /// down, and fatal errors (<see cref="Error.IsFatal"/>) before the producer is replaced. It runs on the producer's poll
    /// thread and must return quickly without calling or waiting on the publisher; an exception it throws is ignored.
    /// The publisher registers librdkafka's error callback to
    /// notice fatal errors, which stops librdkafka from logging these errors itself, so pass this to log them.
    /// </summary>
    public Action<Error>? OnError { get; set; }
}

/// <summary>The header names <see cref="KafkaOutboxPublisher"/> writes. Every value is UTF-8 text.</summary>
public static class KafkaOutboxHeaders
{
    /// <summary>The row id, as a Guid in "D" format. Consumers deduplicate on it: delivery is at least once.</summary>
    public const string MessageId = "message-id";
    /// <summary>The type name of the message's wire format when that has one, else the message type id as invariant decimal text.</summary>
    public const string Type = "type";
    /// <summary>The content type of the stored format (see <see cref="OutboxContentTypes"/>), or the configured override.</summary>
    public const string ContentType = "content-type";
    /// <summary>The stored encoding (see <see cref="OutboxContentTypes.ContentEncoding"/>); absent for a row with no encoding.</summary>
    public const string ContentEncoding = "content-encoding";
    /// <summary>The row's correlation id, as a Guid in "D" format; absent when the row has none.</summary>
    public const string CorrelationId = "correlation-id";
    /// <summary>The W3C traceparent recorded when the row was enqueued, forwarded verbatim; absent when none was recorded.</summary>
    public const string TraceParent = "traceparent";
}

/// <summary>Publishes stored wire bytes to Kafka and reports each message's outcome from its delivery report.</summary>
/// <remarks>
/// The publisher owns a Confluent producer built from a copy of the caller's <see cref="ProducerConfig"/>. It sets
/// <c>acks=all</c> and <c>enable.idempotence=true</c> when the caller left them unset, so a published message is on every
/// in-sync replica and internal retries neither duplicate nor reorder it. It sets <c>message.timeout.ms</c> to 20 seconds
/// when the caller set neither it nor <c>delivery.timeout.ms</c>, and <c>linger.ms</c> to 0 when the caller set neither it nor
/// <c>queue.buffering.max.ms</c> (librdkafka's default is 5 ms; the dispatcher already sends whole batches). It always sets the client's delivery reports on,
/// its background poll on and <c>dotnet.producer.delivery.report.fields=none</c>, because it reads only the report's error.
/// <para>
/// Each message goes to its topic with a null key, unless <see cref="KafkaOutboxPublisherOptions.KeyByCorrelationId"/> is
/// set, so the default partitioner spreads messages over partitions and only a
/// one-partition topic keeps their order. The value is the stored content, copied, and the timestamp (CreateTime) is the
/// send time, so a row that waited in the outbox meets the broker's timestamp limits and retention like a fresh one; the
/// enqueue time is in the message id. Headers: see <see cref="KafkaOutboxHeaders"/>.
/// </para>
/// <para>
/// The dispatcher retries an interrupted record through <see cref="PublishAloneAsync"/>. The publisher creates the
/// separate single-record-batch producer on its first isolated retry.
/// </para>
/// <para>
/// A publish completes when librdkafka reports the delivery. A cancellation while waiting reports
/// <see cref="OutboxPublishStatus.Unavailable"/>: the message stays queued in the producer and may still be delivered, so the
/// dispatcher can send it again (at-least-once). Keep <c>message.timeout.ms</c> below <c>OutboxOptions.PublishBatchTimeout</c>
/// (the 20-second default is below its 30 seconds), so a stalled broker surfaces as a timed-out delivery before the deadline
/// and the producer does not keep a queued copy for each time the dispatcher sends the row again. After a fatal producer error every publish reports
/// <see cref="OutboxPublishStatus.Outage"/> until nothing of the old producer is in flight; the next publish then replaces it.
/// </para>
/// </remarks>
public sealed class KafkaOutboxPublisher : IOutboxBatchPublisher, IAsyncDisposable, IOutboxWireFormatsPublisher
{
    /// <summary>One producer and the fatal error it raised, so a late error of a replaced producer cannot mark its successor.</summary>
    private sealed class Generation
    {
        internal Generation(IEnumerable<KeyValuePair<string, string>> config, Func<IProducer<byte[]?, byte[]>, IProducer<byte[]?, byte[]>>? wrap,
            Action<Error>? onError)
        {
            var producer = new ProducerBuilder<byte[]?, byte[]>(config)
                .SetErrorHandler((_, error) =>
                {
                    if (error.IsFatal) Fatal ??= error;
                    // Registering this handler turned off librdkafka's own logging of the error, so the caller gets it instead.
                    onError?.Invoke(error);
                })
                .Build();
            Producer = wrap is null ? producer : wrap(producer);
        }

        internal IProducer<byte[]?, byte[]> Producer { get; }
        // Written on the poll thread; once set, this producer sends nothing more.
        internal volatile Error? Fatal;
    }

    // Nothing was sent, so a dispatcher still running during host shutdown must not charge the message.
    private static readonly OutboxPublishResult Disposed = OutboxPublishResult.Outage("The publisher is disposed.");
    // Bounds disposal: a report comes only within message.timeout.ms (the caller may set minutes, and 0 means never).
    private static readonly TimeSpan DefaultDrainTimeout = TimeSpan.FromSeconds(30);
    // Below the default PublishBatchTimeout (30 s). librdkafka's own default is 5 minutes, which keeps a message queued long
    // after the dispatcher gave up on it and sent the row again.
    private const string DefaultMessageTimeoutMs = "20000";
    // ponytail: a fixed short sleep while librdkafka's queue is full; wake on this publisher's next report if it shows up in measurements.
    private static readonly TimeSpan QueueFullDelay = TimeSpan.FromMilliseconds(5);

#pragma warning disable ZA0101 // Only enumerated, once per producer built; freezing it would cost more than it saves.
    private readonly Dictionary<string, string> _config;
#pragma warning restore ZA0101
    private readonly Func<IProducer<byte[]?, byte[]>, IProducer<byte[]?, byte[]>>? _wrap;
    private readonly TopicPartition _topic;
    private readonly Func<int, string?>? _topicForType;
    private readonly OutboxWireFormats? _wireFormats;
    OutboxWireFormats? IOutboxWireFormatsPublisher.WireFormats => _wireFormats;
    private readonly OutboxWireCache<KafkaWireFormat>? _wires;
    // Resolved once per type id; a hit allocates nothing, and the partition object is reused because Produce would make one.
    private readonly ConcurrentDictionary<int, TopicPartition> _topics = new();
    private readonly string? _contentType;
    private readonly IOutboxSerializer? _serializer;
    private readonly bool _keyByCorrelationId;
    private readonly bool _reuseAlternatePayload;
    private readonly Action<Error>? _onError;
    private readonly TimeSpan _drainTimeout;
    private readonly bool _isolated;
    // TopicForType or wire formats can send messages elsewhere, so one missing topic is its own messages' trouble.
    private readonly bool _manyDestinations;
    private readonly Lock _gate = new();
    private readonly Lock _freeGate = new();
    private readonly Stack<KafkaDeliveryWaiter> _free = new();
    private readonly TaskCompletionSource _drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _producingStopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
    // Replaced under _gate after a fatal error.
    private Generation _generation;
    // Tracked under _gate from just before Produce until a report, a local refusal or shutdown. Each waiter holds its index
    // (KafkaDeliveryWaiter.Slot), so removal swaps the last entry in instead of hashing.
    private readonly List<KafkaDeliveryWaiter> _inFlight = new();
    // Counted in under _gate, counted out without it (interlocked); disposal fences its flag before reading this.
    private int _producing;
    private KafkaOutboxPublisher? _isolatedPublisher;
    private bool _disposed;
    private Task? _disposeTask;

    /// <summary>
    /// Builds the producer from a copy of <paramref name="config"/>; the caller's object is not changed or kept. A caller that
    /// sets <c>acks=1</c> must also set <c>enable.idempotence=false</c>. Broker acknowledgements are required and
    /// <c>transactional.id</c> is unsupported.
    /// </summary>
    /// <exception cref="ArgumentException">The topic is empty, the content type is blank, or Confluent rejects a setting.</exception>
    /// <exception cref="InvalidOperationException">librdkafka rejects the combination of settings.</exception>
    public KafkaOutboxPublisher(ProducerConfig config, KafkaOutboxPublisherOptions options) : this(config, options, wrap: null) { }

    /// <summary>The settings every producer of this publisher is built from: the caller's copy with the publisher's changes.</summary>
    internal IReadOnlyDictionary<string, string> Settings => _config;

    /// <summary>For tests: the fatal error the current producer raised, until a publish replaces the producer.</summary>
    internal Error? Fatal => _generation.Fatal;

    /// <summary>For tests: <paramref name="wrap"/> decorates every producer the publisher builds.</summary>
    internal KafkaOutboxPublisher(ProducerConfig config, KafkaOutboxPublisherOptions options,
        Func<IProducer<byte[]?, byte[]>, IProducer<byte[]?, byte[]>>? wrap, TimeSpan? drainTimeout = null, bool isolated = false)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.Topic);
        if (options.ContentType is not null) ArgumentException.ThrowIfNullOrWhiteSpace(options.ContentType);
        var settings = new Dictionary<string, string>(config, StringComparer.Ordinal);
        if (settings.ContainsKey("transactional.id"))
            ThrowHelper.ThrowArgumentException(nameof(config), "The outbox publisher does not support transactional.id.");
        if (DisablesAcknowledgements(settings, "acks") || DisablesAcknowledgements(settings, "request.required.acks"))
            ThrowHelper.ThrowArgumentException(nameof(config), "The outbox publisher requires broker acknowledgements (acks=all or acks=1).");
        if (!settings.ContainsKey("acks") && !settings.ContainsKey("request.required.acks")) settings["acks"] = "all";
        settings.TryAdd("enable.idempotence", "true");
        if (options.WireFormats is not null) settings.TryAdd("allow.auto.create.topics", "false");
        if (!settings.ContainsKey("delivery.timeout.ms")) settings.TryAdd("message.timeout.ms", DefaultMessageTimeoutMs);
        // librdkafka's 5 ms default holds every send for 5 ms; the dispatcher already hands over whole batches.
        if (!settings.ContainsKey("queue.buffering.max.ms")) settings.TryAdd("linger.ms", "0");
        // "none" still carries the error, which is all the publisher reads, and copies no key, value or headers back.
        settings[ConfigPropertyNames.Producer.DeliveryReportFields] = "none";
        // Without reports, or without the poll thread that serves them, no publish would ever complete.
        settings[ConfigPropertyNames.Producer.EnableDeliveryReports] = "true";
        settings[ConfigPropertyNames.Producer.EnableBackgroundPoll] = "true";
        if (isolated) settings["batch.num.messages"] = "1";
        _config = settings;
        _wrap = wrap;
        _topic = new TopicPartition(options.Topic, Partition.Any);
        _topicForType = options.TopicForType;
        _wireFormats = options.WireFormats;
        _wires = _wireFormats is { } formats
            ? new(formats, OutboxWireTransport.Kafka, static format => new KafkaWireFormat(format)) : null;
        _contentType = options.ContentType;
        _serializer = options.Serializer;
        _keyByCorrelationId = options.KeyByCorrelationId;
        _reuseAlternatePayload = options.ReuseAlternatePayloadArray;
        _onError = options.OnError;
        _drainTimeout = drainTimeout ?? DefaultDrainTimeout;
        _isolated = isolated;
        _manyDestinations = options.TopicForType is not null || options.WireFormats is not null;
        _generation = new Generation(settings, wrap, _onError);
    }

    private static bool DisablesAcknowledgements(Dictionary<string, string> settings, string key) =>
        settings.TryGetValue(key, out var value) && int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var acks) && acks == 0;

    /// <summary>Retries on a separate producer that sends at most one record per Kafka record batch.</summary>
    public ValueTask<OutboxPublishResult> PublishAloneAsync(OutboxStoredMessage message, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (Volatile.Read(ref _disposed)) return ValueTask.FromResult(Disposed);
        var publisher = Volatile.Read(ref _isolatedPublisher);
        if (publisher is null)
        {
            // Built off the lock: making a producer takes milliseconds, and every send and every report needs the lock.
            KafkaOutboxPublisher created;
            try
            {
                created = new KafkaOutboxPublisher(new ProducerConfig(_config), new KafkaOutboxPublisherOptions
                {
                    Topic = _topic.Topic, TopicForType = _topicForType is null ? null : id => TopicFor(id).Topic, ContentType = _contentType,
                    Serializer = _serializer, KeyByCorrelationId = _keyByCorrelationId, OnError = _onError,
                    WireFormats = _wireFormats, ReuseAlternatePayloadArray = _reuseAlternatePayload,
                }, _wrap, _drainTimeout, isolated: true);
            }
            catch (Exception ex) { return ValueTask.FromResult(OutboxPublishResult.Outage(OutboxErrorText.Describe(ex))); }
            lock (_gate) publisher = _disposed ? null : _isolatedPublisher ??= created;
            // Another first retry, or disposal, got there first.
            if (!ReferenceEquals(publisher, created)) _ = created.DisposeAsync().AsTask();
            if (publisher is null) return ValueTask.FromResult(Disposed);
        }
        return publisher.PublishAsync(message, ct);
    }

    /// <summary>
    /// Produces one message and completes with the outcome of its delivery report. A full producer queue is waited out, not
    /// reported; when <paramref name="ct"/> fires before the message was accepted, the result is <see cref="OutboxPublishStatus.NotSent"/>,
    /// and when it fires while the report is awaited, <see cref="OutboxPublishStatus.Unavailable"/> (the message may still arrive).
    /// librdkafka copies the content inside the Produce call, so nothing reads the message's memory after this call completes.
    /// </summary>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was canceled before the call; nothing was sent.</exception>
    public ValueTask<OutboxPublishResult> PublishAsync(OutboxStoredMessage message, CancellationToken ct = default)
    {
        // A canceled task, not a throw, as the async method this replaced returned.
        if (ct.IsCancellationRequested) return ValueTask.FromCanceled<OutboxPublishResult>(ct);
        var waiter = RentWaiter();
        var outcome = TryProduce(message, waiter, out var failure);
        // The waiter is the publish: no state machine per message. Its continuations run on the thread pool, never on the
        // poll thread that reports, and the caller awaits it once, as any ValueTask.
        if (outcome == Produced) return waiter.WaitAsync(ct);
        waiter.Disarm();
        return outcome == NotProduced ? new ValueTask<OutboxPublishResult>(failure) : PublishWhenRoomAsync(message, ct);
    }

    /// <summary>The rest of <see cref="PublishAsync"/> after librdkafka's queue was full: wait for room and produce again.</summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<OutboxPublishResult> PublishWhenRoomAsync(OutboxStoredMessage message, CancellationToken ct)
    {
        while (true)
        {
            if (!await WaitForRoomAsync(ct)) return OutboxPublishResult.NotSent;
            var waiter = RentWaiter();
            var outcome = TryProduce(message, waiter, out var failure);
            if (outcome == Produced) return await waiter.WaitAsync(ct);
            waiter.Disarm();
            if (outcome == NotProduced) return failure;
        }
    }

    /// <summary>
    /// Produces the batch back to back, at most <paramref name="maxInFlight"/> without a report read, and reads the reports in
    /// producing order. Every result is written by this call before it returns; a report that comes later changes nothing.
    /// </summary>
    /// <remarks>
    /// A message that Produce refuses gets its own result and the rest go on, unless the refusal is an outage: then the rest stay
    /// as the caller set them. At <paramref name="ct"/>, produced messages without a report are
    /// <see cref="OutboxPublishStatus.Unavailable"/> and the others are left unsent. librdkafka copies each message inside
    /// Produce, so no content is read after a Produce call returns.
    /// </remarks>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was canceled before the call; nothing was sent.</exception>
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
        if (Volatile.Read(ref _disposed))
        {
            results.Span[..count].Fill(Disposed);
            return;
        }
        // A null entry is a message Produce refused: its result is written and no report will come.
        var waiters = ArrayPool<KafkaDeliveryWaiter?>.Shared.Rent(count);
        // Messages [settled, sent) are produced and not read yet. Producing stops at the deadline and on an outage.
        int sent = 0, settled = 0;
        var stopped = false;
        try
        {
            while (true)
            {
                if (!stopped && sent < count && sent - settled < maxInFlight)
                {
                    if (ct.IsCancellationRequested)
                    {
                        stopped = true;
                        continue;
                    }
                    var waiter = RentWaiter();
                    var outcome = TryProduce(messages[sent], waiter, out var failure);
                    if (outcome == Produced)
                    {
                        waiters[sent++] = waiter;
                        continue;
                    }
                    waiter.Disarm();
                    if (outcome == NotProduced)
                    {
                        waiters[sent] = null;
                        results.Span[sent++] = failure;
                        stopped = failure.Status == OutboxPublishStatus.Outage;
                        continue;
                    }
                    // The queue is full: a report of this batch makes room; with none in flight, wait a moment and try again.
                    if (settled == sent)
                    {
                        stopped = !await WaitForRoomAsync(ct);
                        continue;
                    }
                }
                if (settled == sent) return;
                // With more to produce only the oldest is waited for; the ones behind it that are settled too are read with it.
                var draining = stopped || sent == count;
                do
                {
                    if (waiters[settled] is { } pending)
                    {
                        waiters[settled] = null;
                        var result = await pending.WaitAsync(ct);
                        results.Span[settled] = result;
                    }
                    settled++;
                }
                while (settled < sent && (draining || waiters[settled] is not { IsSettled: false }));
            }
        }
        finally
        {
            waiters.AsSpan(0, count).Clear();
            ArrayPool<KafkaDeliveryWaiter?>.Shared.Return(waiters);
        }
    }

    // How a Produce attempt ended: the report will settle the waiter, librdkafka's queue was full, or the result is known now.
    private const int Produced = 0, QueueFull = 1, NotProduced = 2;

    /// <summary>
    /// Produces <paramref name="message"/> with <paramref name="waiter"/> as its delivery handler. The message object is this
    /// thread's scratch, filled and produced without an await in between; librdkafka has copied it when Produce returns.
    /// </summary>
    private int TryProduce(in OutboxStoredMessage message, KafkaDeliveryWaiter waiter, out OutboxPublishResult failure)
    {
        KafkaWireFormat? wire = null;
        if (_wires is not null && !_wires.TryGet(message, out wire, out failure)) return NotProduced;
        waiter.FormatDestination = wire?.Topic is null ? null : wire;
        var producer = Enter(waiter, out failure);
        if (producer is null) return NotProduced;
        try
        {
            producer.Produce(wire?.Topic ?? TopicFor(message.TypeId), KafkaMessageScratch.Current.Fill(message, _keyByCorrelationId,
                wire?.TypeName ?? OutboxWireText.TypeNameUtf8(message.TypeId),
                OutboxWireText.ContentTypeUtf8(_contentType, _serializer, message.Format),
                OutboxWireText.ContentEncodingUtf8(message.Encoding), wire, _reuseAlternatePayload), waiter.OnReport);
            return Produced;
        }
        catch (KafkaException ex) when (ex.Error.Code == ErrorCode.Local_QueueFull)
        {
            Leave(waiter);
            return QueueFull;
        }
        catch (KafkaException ex)
        {
            Leave(waiter);
            failure = Classify(ex.Error, isolated: _isolated, destination: waiter.FormatDestination, manyDestinations: _manyDestinations);
            return NotProduced;
        }
        catch (Exception ex)
        {
            Leave(waiter);
            failure = OutboxPublishResult.Failed(OutboxErrorText.Describe(ex));
            return NotProduced;
        }
        finally
        {
            // Off the lock. The interlocked decrement is a full fence before the read of the flag; disposal fences the other way.
            if (Interlocked.Decrement(ref _producing) == 0 && Volatile.Read(ref _disposed)) _producingStopped.TrySetResult();
        }
    }

    /// <summary>
    /// Counts one message as in flight and returns the producer to send it with; null with the result when nothing may be sent.
    /// After a fatal error, the first call that finds nothing in flight replaces the producer: no report of the old one can
    /// still reach a waiter then.
    /// </summary>
    private IProducer<byte[]?, byte[]>? Enter(KafkaDeliveryWaiter waiter, out OutboxPublishResult failure)
    {
        IProducer<byte[]?, byte[]>? retired = null;
        try
        {
            lock (_gate)
            {
                if (_disposed)
                {
                    failure = Disposed;
                    return null;
                }
                if (_generation.Fatal is { } fatal)
                {
                    if (_inFlight.Count != 0 || Volatile.Read(ref _producing) != 0)
                    {
                        failure = OutboxPublishResult.Outage(Describe(fatal));
                        return null;
                    }
                    retired = _generation.Producer;
                    try { _generation = new Generation(_config, _wrap, _onError); }
                    catch (Exception ex)
                    {
                        failure = OutboxPublishResult.Outage(OutboxErrorText.Describe(ex));
                        return null;
                    }
                }
                waiter.Slot = _inFlight.Count;
                _inFlight.Add(waiter);
                Interlocked.Increment(ref _producing);
                failure = default;
                return _generation.Producer;
            }
        }
        // Off the lock: disposing waits for the old poll thread. A failed rebuild disposes it here and again later, which is a no-op.
        finally { retired?.Dispose(); }
    }

    /// <summary>Ends what <see cref="Enter"/> counted: the message's report arrived, or its Produce call failed.</summary>
    internal void Leave(KafkaDeliveryWaiter waiter)
    {
        lock (_gate)
        {
            var slot = waiter.Slot;
            // Already counted out: a second call must not move another waiter.
            if (slot < 0) return;
            var last = _inFlight[^1];
            _inFlight[last.Slot = slot] = last;
            _inFlight.RemoveAt(_inFlight.Count - 1);
            waiter.Slot = -1;
            if (_inFlight.Count == 0 && _disposed) _drained.TrySetResult();
        }
    }

    private KafkaDeliveryWaiter RentWaiter()
    {
        KafkaDeliveryWaiter? waiter;
        lock (_freeGate) _free.TryPop(out waiter);
        waiter ??= new KafkaDeliveryWaiter(this, _isolated, _manyDestinations);
        waiter.Arm();
        return waiter;
    }

    internal void Recycle(KafkaDeliveryWaiter waiter)
    {
        lock (_freeGate) _free.Push(waiter);
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private static async ValueTask<bool> WaitForRoomAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(QueueFullDelay, ct);
            return true;
        }
        catch (OperationCanceledException) { return false; }
    }

    // ! The lambda runs only when _topicForType is set; the first branch takes null.
    private TopicPartition TopicFor(int typeId) => _topicForType is null ? _topic
        : _topics.GetOrAdd(typeId, static (id, self) => self._topicForType!(id) is { } topic ? new TopicPartition(topic, Partition.Any) : self._topic, this);

    /// <summary>
    /// The outcome a refused Produce call's error, or with <paramref name="reported"/> a delivery report's, stands for. With
    /// <paramref name="manyDestinations"/> (TopicForType or wire formats are set), a topic that is missing or closed to this
    /// client is <see cref="OutboxPublishResult.DestinationMissing"/>: other messages may go to topics that work.
    /// </summary>
    internal static OutboxPublishResult Classify(Error error, bool reported = false, bool isolated = false,
        KafkaWireFormat? destination = null, bool manyDestinations = false)
    {
        if (!error.IsError) return OutboxPublishResult.Published;
        if (!error.IsFatal && destination is not null &&
            error.Code is ErrorCode.UnknownTopicOrPart or ErrorCode.Local_UnknownTopic or ErrorCode.Local_UnknownPartition)
        {
            return destination.Missing(Describe(error));
        }
        var status = error.IsFatal ? OutboxPublishStatus.Outage : error.Code switch
        {
            // The broker checks the record batch. Retry on the isolated producer before charging any of its records.
            ErrorCode.MsgSizeTooLarge when !reported || isolated => OutboxPublishStatus.Rejected,
            ErrorCode.MsgSizeTooLarge or ErrorCode.Local_InvalidDifferentRecord when !isolated => OutboxPublishStatus.Interrupted,
            // Without per-record errors the broker gives these to every record of the batch, so one bad record must not
            // dead-letter its neighbours.
            ErrorCode.InvalidMsg or ErrorCode.InvalidMsgSize when reported && !isolated => OutboxPublishStatus.Interrupted,
            // The message itself is wrong: sending it again cannot help.
            ErrorCode.InvalidMsg or ErrorCode.InvalidMsgSize or ErrorCode.InvalidRecord or ErrorCode.Local_BadMsg => OutboxPublishStatus.Rejected,
            // The broker or the path to it failed for this send; the dispatcher decides from the batch whether that is an outage.
            ErrorCode.Local_MsgTimedOut or ErrorCode.Local_TimedOutQueue or ErrorCode.Local_TimedOut or ErrorCode.Local_Transport
                or ErrorCode.Local_AllBrokersDown or ErrorCode.RequestTimedOut or ErrorCode.NotEnoughReplicas
                or ErrorCode.NotEnoughReplicasAfterAppend or ErrorCode.LeaderNotAvailable or ErrorCode.NotLeaderForPartition
                or ErrorCode.BrokerNotAvailable or ErrorCode.NetworkException or ErrorCode.KafkaStorageError
                // One topic is missing or closed to this client. TopicForType can name others that work, so as with an
                // unroutable RabbitMQ message the dispatcher charges it only when another message of the batch was published or it already
                // waits for a retry.
                or ErrorCode.UnknownTopicOrPart or ErrorCode.Local_UnknownTopic or ErrorCode.Local_UnknownPartition
                or ErrorCode.TopicAuthorizationFailed => OutboxPublishStatus.Unavailable,
            // Access, protocol or producer state: no message can be sent until someone fixes it.
            ErrorCode.ClusterAuthorizationFailed or ErrorCode.SaslAuthenticationFailed
                or ErrorCode.Local_Authentication or ErrorCode.Local_Ssl or ErrorCode.InvalidRequiredAcks or ErrorCode.UnsupportedVersion
                or ErrorCode.UnsupportedForMessageFormat or ErrorCode.UnsupportedCompressionType or ErrorCode.Local_PurgeQueue
                or ErrorCode.Local_PurgeInflight or ErrorCode.Local_Destroy or ErrorCode.Local_State
                // The idempotent producer's fatal codes, also when an error arrives without the fatal flag.
                or ErrorCode.Local_Fatal or ErrorCode.Local_GaplessGuarantee or ErrorCode.OutOfOrderSequenceNumber
                or ErrorCode.InvalidProducerEpoch or ErrorCode.UnknownProducerId or ErrorCode.ProducerFenced => OutboxPublishStatus.Outage,
            // InvalidTimestamp: the message carries the send time, so only a host clock out of the broker's bounds causes it.
            _ => OutboxPublishStatus.Failed,
        };
        return manyDestinations && status == OutboxPublishStatus.Unavailable && error.Code is ErrorCode.UnknownTopicOrPart
            or ErrorCode.Local_UnknownTopic or ErrorCode.Local_UnknownPartition or ErrorCode.TopicAuthorizationFailed
            ? OutboxPublishResult.MissingDestination(Describe(error))
            : new OutboxPublishResult(status, Describe(error));
    }

    /// <summary>What a failed delivery stores: <c>"Kafka error {code}: {reason}"</c>, capped like every stored error.</summary>
    internal static string Describe(Error error) => OutboxErrorText.Cap($"Kafka error {error.Code}: {error.Reason}");

    /// <summary>
    /// Reports <see cref="OutboxPublishStatus.Outage"/> for every later call, waits until every message in flight has its report
    /// (at most 30 seconds), then disposes the producer. Outstanding deliveries report
    /// <see cref="OutboxPublishStatus.Unavailable"/> because their outcome is unknown. Idempotent.
    /// </summary>
    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            if (_disposeTask is null)
            {
                _disposed = true;
                if (_inFlight.Count == 0) _drained.TrySetResult();
                // TryProduce counts itself out without the lock: a full fence between this flag and the read of the count, so
                // either this read sees zero or that decrement sees the flag.
                Interlocked.MemoryBarrier();
                if (Volatile.Read(ref _producing) == 0) _producingStopped.TrySetResult();
                // Off the lock: disposing the producer waits for its poll thread, which may be about to call Leave.
                _disposeTask = Task.Run(DisposeCoreAsync);
            }
            return new ValueTask(_disposeTask);
        }
    }

    private async Task DisposeCoreAsync()
    {
        var isolatedDisposal = _isolatedPublisher?.DisposeAsync() ?? ValueTask.CompletedTask;
        try
        {
            try { await _drained.Task.WaitAsync(_drainTimeout); }
            catch (TimeoutException) { }
            // Once synchronous Produce calls finish, only the poll thread can still own a delivery callback.
            await _producingStopped.Task;
            _generation.Producer.Dispose();
            foreach (var waiter in _inFlight) waiter.Abandon();
            _inFlight.Clear();
        }
        finally
        {
            await isolatedDisposal;
        }
    }
}
