using System.Buffers;
using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.CompilerServices;
using Dekaf;
using Dekaf.Errors;
using Dekaf.Producer;
using Dekaf.Protocol;
using Dekaf.Serialization;
using Princz.Outbox.Threading;

namespace Princz.Outbox.Transport.KafkaDekaf;

/// <summary>
/// Publishes stored wire bytes to Kafka through Dekaf, a Kafka client written in C#, and reports each message's outcome
/// from the client's delivery handler. It sends what <c>KafkaOutboxPublisher</c> of the Confluent package sends, so a
/// consumer reads either one's messages.
/// </summary>
/// <remarks>
/// The publisher owns its producer, built by Dekaf's <see cref="ProducerBuilder{TKey,TValue}"/> with the caller's
/// configuration. Before that configuration it sets a delivery timeout of 20 seconds, a maximum block of 10 seconds, a
/// buffer of 64 MiB, no topic auto-creation and, with <see cref="KafkaDekafOutboxPublisherOptions.KeyByCorrelationId"/>,
/// librdkafka's placement of keys; after it, <c>acks=all</c> and idempotence, which the caller cannot turn off. Nothing
/// connects in the constructor: the first publish starts the producer, and until a broker answers every publish is an
/// <see cref="OutboxPublishStatus.Outage"/>.
/// <para>
/// Each message goes to its topic with a null key, unless <see cref="KafkaDekafOutboxPublisherOptions.KeyByCorrelationId"/>
/// is set. The value is the stored content, which the client copies into its batch before the publish call returns, and
/// the timestamp (CreateTime) is the send time. Headers: see <see cref="KafkaDekafOutboxHeaders"/>.
/// </para>
/// <para>
/// A publish completes when the client reports the delivery. A cancellation before that is
/// <see cref="OutboxPublishStatus.Unavailable"/>: the record may be with the client and may still be delivered, so the
/// dispatcher can send it again (at least once). Canceled earlier, while the producer starts or while an isolated retry
/// waits for its turn, the message was never sent and is <see cref="OutboxPublishStatus.NotSent"/>. A topic that could not
/// be found is remembered: for a second every
/// publish to it reports the same result at once, then one publish asks again.
/// </para>
/// <para>
/// A single publish uses the client's awaited produce call, which the client sends at once. A batch and an isolated
/// retry use its call with a delivery handler, which allocates nothing per record, and then flush: with a linger of 0
/// the client leaves a partial batch open while an earlier one is in flight and sends it on a periodic pass only, which
/// would hold a batch whose every record waits in it for tens of milliseconds (Dekaf 1.29.0,
/// <c>RecordAccumulator.ShouldDeferPartialBatchSeal</c>). In those two paths the hand-over itself cannot be canceled,
/// because the client may still read the message while it waits for topic metadata or buffer room; it ends after the
/// maximum block at the latest, so such a publish can pass its deadline by that long.
/// ponytail: the awaited call starts a span of Dekaf's own when the host listens to the "Dekaf" activity source, and then
/// adds a second <c>traceparent</c> header after the stored one; the handler call adds none. Do not listen to that
/// source if consumers continue the stored trace from the last <c>traceparent</c>.
/// </para>
/// <para>
/// The broker rejects a whole record batch, and the client gives that error to every record in it, so such a record is
/// <see cref="OutboxPublishStatus.Interrupted"/> and the dispatcher retries it through <see cref="PublishAloneAsync"/>,
/// on a second producer that sends one record at a time. A record over a size limit is the exception: the client splits
/// its batch and fails only that record, which is <see cref="OutboxPublishStatus.Rejected"/>.
/// ponytail: Dekaf 1.29.0's builder cannot raise the client's request size limit of 1 MiB, so a message over
/// <see cref="KafkaDekafOutboxPublisherOptions.MaxMessageBytes"/> is rejected here whatever the topic allows; use the
/// Confluent publisher for those until the builder can.
/// ponytail: a <c>transactional.id</c> in the caller's configuration cannot be seen here and is not supported.
/// </para>
/// </remarks>
public sealed class KafkaDekafOutboxPublisher : IOutboxBatchPublisher, IAsyncDisposable, IOutboxWireFormatsPublisher
{
    /// <summary>One topic, with the last failure to find it.</summary>
    internal sealed class Topic(string name)
    {
        internal string Name => name;
        // Null: the topic was found, or nothing was sent to it yet.
        internal Unreachable? Failed;
        // 1 while one send finds out whether a topic that failed is back.
        internal int Probing;
    }

    /// <summary>A start or a topic lookup that failed, kept for <see cref="RetryAfter"/>.</summary>
    internal sealed class Unreachable(OutboxPublishResult result)
    {
        internal OutboxPublishResult Result => result;
        internal long At { get; } = Environment.TickCount64;
        internal bool IsRecent => Environment.TickCount64 - At < (long)RetryAfter.TotalMilliseconds;
    }

    /// <summary>For tests: the awaited call that sends one record.</summary>
    internal delegate ValueTask<RecordMetadata> Produce(IKafkaProducer<byte[], ReadOnlyMemory<byte>> producer, string topic, byte[]? key,
        ReadOnlyMemory<byte> value, Headers headers, CancellationToken ct);

    /// <summary>For tests: the call that hands a record to the client with a delivery handler.</summary>
    internal delegate ValueTask Fire(IKafkaProducer<byte[], ReadOnlyMemory<byte>> producer, string topic, byte[]? key,
        ReadOnlyMemory<byte> value, Headers headers, Action<RecordMetadata, Exception?> handler);

    // Nothing was sent, so a dispatcher still running during host shutdown must not charge the message.
    private static readonly OutboxPublishResult Disposed = OutboxPublishResult.Outage("The publisher is disposed.");
    // Bounds disposal while records are in flight: their reports come within the delivery timeout, which the caller sets.
    private static readonly TimeSpan DefaultDrainTimeout = TimeSpan.FromSeconds(30);
    // Below the default PublishBatchTimeout (30 s) and at least the client's request timeout (15 s). Dekaf's own default is
    // two minutes, which keeps a record with the client long after the dispatcher gave up on it and sent the row again.
    internal static readonly TimeSpan DefaultDeliveryTimeout = TimeSpan.FromSeconds(20);
    // How long a send may wait for topic metadata or buffer room, and the start for a broker. Dekaf's default is a minute.
    internal static readonly TimeSpan DefaultMaxBlock = TimeSpan.FromSeconds(10);
    // Dekaf sizes the buffer from the memory of the process when nothing is set; a fixed size keeps a host's footprint known.
    internal const ulong DefaultBufferMemory = 64UL * 1024 * 1024;
    // ponytail: a fixed second. A start or a topic lookup that fails takes the maximum block, so the sends waiting behind
    // it share its result and one send at a time tries again.
    internal static readonly TimeSpan RetryAfter = TimeSpan.FromSeconds(1);

    private readonly Action<ProducerBuilder<byte[], ReadOnlyMemory<byte>>> _configure;
    private readonly Produce _produce;
    private readonly Fire _fire;
#pragma warning disable CA2213 // Disposed in DisposeCoreAsync, which the analyzer does not follow from DisposeAsync.
    private readonly IKafkaProducer<byte[], ReadOnlyMemory<byte>> _producer;
#pragma warning restore CA2213
    private readonly Topic _topic;
    private readonly Func<int, string?>? _topicForType;
    private readonly OutboxWireFormats? _wireFormats;
    OutboxWireFormats? IOutboxWireFormatsPublisher.WireFormats => _wireFormats;
    private readonly OutboxWireCache<KafkaDekafWireFormat>? _wires;
    // Resolved once per type id; types that share a topic share its state.
    private readonly ConcurrentDictionary<int, Topic> _topicsByType = new();
    private readonly ConcurrentDictionary<string, Topic> _topics = new(StringComparer.Ordinal);
    private readonly string? _contentType;
    private readonly IOutboxSerializer? _serializer;
    private readonly bool _keyByCorrelationId;
    private readonly int _maxMessageBytes;
    private readonly TimeSpan _drainTimeout;
    private readonly Lock _poolGate = new();
    private readonly Stack<KafkaDekafDeliveryWaiter> _free = new();
    private readonly Stack<KafkaDekafRecordHeaders> _freeHeaders = new();
    // Every waiter this publisher made, so disposal can settle one the client never reported.
    // ponytail: never shrinks. It holds as many waiters as were ever in flight at once, about 600 B each with their
    // header arrays; cap the idle ones if a host shows a burst whose leftovers matter.
    private readonly List<KafkaDekafDeliveryWaiter> _waiters = [];
#pragma warning disable CA2213 // Never waited through a handle, so they hold nothing to release, and a caller may still wait on one at disposal.
    private readonly SemaphoreSlim _starting = new(1, 1);
    // On the isolated publisher: held from before a record is handed over until the client has reported it.
    private readonly SemaphoreSlim _alone = new(1, 1);
#pragma warning restore CA2213
    private readonly TaskCompletionSource _drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Unreachable? _startFailed;
    private KafkaDekafOutboxPublisher? _isolatedPublisher;
    private Task? _disposeTask;
    private int _inFlight;
    private bool _started;
    private bool _disposed;

    /// <summary>
    /// Builds the producer without connecting. <paramref name="configure"/> sets the bootstrap servers and anything else on
    /// Dekaf's builder (security, compression, linger, a logger factory). It runs here and again for the producer of
    /// <see cref="PublishAloneAsync"/>, which the first isolated retry builds: concurrent first retries can each build one
    /// (the extra ones are disposed), and a failed build is tried again. So it must not depend on being called once. Its
    /// choices win over the publisher's defaults except <c>acks</c> and idempotence.
    /// </summary>
    /// <exception cref="ArgumentException">The topic is empty, the content type is blank or the size limit is negative.</exception>
    /// <exception cref="InvalidOperationException">Dekaf rejects the configuration, for one with no bootstrap server or a
    /// delivery timeout below the request timeout plus the linger.</exception>
    public KafkaDekafOutboxPublisher(Action<ProducerBuilder<byte[], ReadOnlyMemory<byte>>> configure, KafkaDekafOutboxPublisherOptions options)
        : this(configure, options, produce: null) { }

    /// <summary>For tests: <paramref name="produce"/> and <paramref name="fire"/> replace the calls into the client.</summary>
    internal KafkaDekafOutboxPublisher(Action<ProducerBuilder<byte[], ReadOnlyMemory<byte>>> configure, KafkaDekafOutboxPublisherOptions options,
        Produce? produce, Fire? fire = null, TimeSpan? drainTimeout = null, bool isolated = false)
    {
        ArgumentNullException.ThrowIfNull(configure);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.Topic);
        if (options.ContentType is not null) ArgumentException.ThrowIfNullOrWhiteSpace(options.ContentType);
        // A negative limit would dead-letter every message.
        if (options.MaxMessageBytes is { } maxMessageBytes) ArgumentOutOfRangeException.ThrowIfNegative(maxMessageBytes);
        _configure = configure;
        // No partition and no timestamp: the client's partitioner places the record and stamps it with the send time.
        _produce = produce ?? (static (producer, topic, key, value, headers, ct) => producer.ProduceAsync(topic, key, value, headers, ct));
        _fire = fire ?? (static (producer, topic, key, value, headers, handler) =>
            producer.FireAsync(topic, key, value, headers, partition: null, timestamp: null, handler));
        _topic = _topics.GetOrAdd(options.Topic, static name => new Topic(name));
        _topicForType = options.TopicForType;
        _wireFormats = options.WireFormats;
        _wires = _wireFormats is { } formats
            ? new(formats, OutboxWireTransport.Kafka, static format => new KafkaDekafWireFormat(format)) : null;
        _contentType = options.ContentType;
        _serializer = options.Serializer;
        _keyByCorrelationId = options.KeyByCorrelationId;
        _maxMessageBytes = options.MaxMessageBytes ?? int.MaxValue;
        _drainTimeout = drainTimeout ?? DefaultDrainTimeout;
        Isolated = isolated;
        ManyDestinations = options.TopicForType is not null || options.WireFormats is not null;
        var builder = global::Dekaf.Kafka.CreateProducer<byte[], ReadOnlyMemory<byte>>()
            .WithDeliveryTimeout(DefaultDeliveryTimeout)
            .WithMaxBlock(DefaultMaxBlock)
            .WithBufferMemory(DefaultBufferMemory)
            // A typo in a topic name must not create a topic with the broker's defaults.
            .WithAllowAutoCreateTopics(false);
        // librdkafka's default placement (CRC32 of the key), so a correlation id stays on the partition the Confluent
        // publisher put it on; Dekaf's own default is Murmur2. Only with keys: for records without one this partitioner
        // picks a partition per record, where Dekaf's default stays on one until its batch is full.
        if (options.KeyByCorrelationId) builder.WithPartitioner(PartitionerType.ConsistentRandom);
        configure(builder);
        // A published message is on every in-sync replica, and the client's retries neither duplicate nor reorder it.
        _producer = builder.WithAcks(Acks.All).WithIdempotence(true).Build();
    }

    /// <summary>Whether this is the publisher of <see cref="PublishAloneAsync"/>: one record at a time, each failure its own.</summary>
    internal bool Isolated { get; }

    /// <summary>Whether TopicForType or wire formats can send messages elsewhere, so that one missing topic is its own messages' trouble.</summary>
    internal bool ManyDestinations { get; }

    /// <summary>For tests: how many records the client holds without having reported them.</summary>
    internal int InFlight => Volatile.Read(ref _inFlight);

    /// <summary>Retries on a separate producer that puts one record into a Kafka record batch, so a rejection is this record's own.</summary>
    public ValueTask<OutboxPublishResult> PublishAloneAsync(OutboxStoredMessage message, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (Volatile.Read(ref _disposed)) return ValueTask.FromResult(Disposed);
        var publisher = Volatile.Read(ref _isolatedPublisher);
        if (publisher is null)
        {
            KafkaDekafOutboxPublisher created;
            try
            {
                created = new KafkaDekafOutboxPublisher(_configure, new KafkaDekafOutboxPublisherOptions
                {
                    Topic = _topic.Name, TopicForType = _topicForType, ContentType = _contentType, Serializer = _serializer,
                    KeyByCorrelationId = _keyByCorrelationId, MaxMessageBytes = _maxMessageBytes, WireFormats = _wireFormats,
                }, _produce, _fire, _drainTimeout, isolated: true);
            }
            catch (Exception ex) { return ValueTask.FromResult(OutboxPublishResult.Outage(OutboxErrorText.Describe(ex))); }
            lock (_poolGate) publisher = Volatile.Read(ref _disposed) ? null : _isolatedPublisher ??= created;
            // Another first retry, or disposal, got there first.
            if (!ReferenceEquals(publisher, created)) _ = created.DisposeAsync().AsTask();
            if (publisher is null) return ValueTask.FromResult(Disposed);
        }
        return publisher.PublishAsync(message, ct);
    }

    /// <summary>
    /// Sends one message and completes with the outcome of its delivery. When <paramref name="ct"/> fires before the
    /// client has reported, the result is <see cref="OutboxPublishStatus.Unavailable"/> (the message may still arrive), or
    /// <see cref="OutboxPublishStatus.NotSent"/> while the message still waited for the producer to start or, on the isolated
    /// producer, for its turn.
    /// The client has copied the content when this call completes, so nothing reads the message's memory after it.
    /// </summary>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was canceled before the call; nothing was sent.</exception>
    [AsyncMethodBuilder(typeof(SharedPoolValueTaskMethodBuilder<>))]
    public async ValueTask<OutboxPublishResult> PublishAsync(OutboxStoredMessage message, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (Volatile.Read(ref _disposed)) return Disposed;
        if (!Volatile.Read(ref _started) && await StartAsync(ct) is { } notStarted) return notStarted;
        if (Isolated) return await PublishOneAtATimeAsync(message, ct);
        if (Admit(message, out var topic, out var probe, out var wire) is { } refused) return refused;
        var headers = RentHeaders();
        Exception? error = null;
        // Whether the client answered: only then does the end of this send say something about the topic.
        var answered = false;
        OutboxPublishResult result;
        try
        {
            ValueTask<RecordMetadata> pending;
            // The client refuses the call itself when it is disposed: nothing was sent.
            try
            {
                var filled = FillHeaders(ref headers, message, wire, out var key);
                pending = _produce(_producer, topic.Name, key, message.Content, filled, ct);
            }
            catch (ObjectDisposedException) { return Disposed; }
            await pending;
            answered = true;
            result = OutboxPublishResult.Published;
            // Written again only after a delivered record: the client has copied them, and nothing of it reads them later.
            ReturnHeaders(headers);
        }
        // The record may be with the client already, and its header arrays with it: they are not used again.
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { result = KafkaDekafDeliveryWaiter.Canceled; }
        catch (Exception ex)
        {
            answered = true;
            error = ex;
            result = Classify(ex, isolated: false, destination: FormatDestination(wire), ManyDestinations);
        }
        finally { Left(topic, probe, error, answered); }
        return result;
    }

    /// <summary>
    /// The isolated publisher's send: the next record is handed over only when the client has reported the one before it,
    /// also when that one's caller stopped waiting, so each record is alone in its Kafka record batch.
    /// </summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<OutboxPublishResult> PublishOneAtATimeAsync(OutboxStoredMessage message, CancellationToken ct)
    {
        try { await _alone.WaitAsync(ct); }
        // Held back until the deadline and never sent.
        catch (OperationCanceledException) { return OutboxPublishResult.NotSent; }
        if (TryFire(message, out var appended) is not { } waiter) return appended.Result;
        // Until this completes the client may still read the content and the headers. It takes no token.
        if (!appended.Pending.IsCompletedSuccessfully) await AppendedAsync(appended.Pending, waiter);
        if (!waiter.IsSettled) await FlushAsync(ct);
        return await waiter.WaitAsync(ct);
    }

    /// <summary>
    /// Hands the batch to the client in runs of at most <paramref name="maxInFlight"/>, flushes each run and reads its
    /// reports in sending order. Every result is written by this call before it returns; a report that comes later
    /// changes nothing.
    /// </summary>
    /// <remarks>
    /// A message the client refuses gets its own result and the rest go on, unless the refusal is an outage: then the rest
    /// stay as the caller set them. At <paramref name="ct"/>, messages the client holds without a report are
    /// <see cref="OutboxPublishStatus.Unavailable"/> and the others are left unsent. The client has copied each message when
    /// its hand-over completes, which this call awaits, so no content is read after it returns.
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
        if (!Volatile.Read(ref _started) && await StartAsync(ct) is { } notStarted)
        {
            // Not started at the deadline: the rows stay as the caller set them.
            if (notStarted.Status != OutboxPublishStatus.NotSent) results.Span[..count].Fill(notStarted);
            return;
        }
        // A null entry is a message the client refused: its result is written and no report will come.
        var waiters = ArrayPool<KafkaDekafDeliveryWaiter?>.Shared.Rent(count);
        // Messages [settled, sent) are with the client and not read yet. Sending stops at the deadline and on an outage.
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
                    var waiter = TryFire(messages[sent], out var appended);
                    waiters[sent] = waiter;
                    if (waiter is null)
                    {
                        results.Span[sent++] = appended.Result;
                        stopped = appended.Result.Status == OutboxPublishStatus.Outage;
                        continue;
                    }
                    sent++;
                    if (!appended.Pending.IsCompletedSuccessfully) await AppendedAsync(appended.Pending, waiter);
                    continue;
                }
                if (settled == sent) return;
                // Sends what was handed over now, where the client might leave it in an open batch, and waits for it.
                await FlushAsync(ct);
                // With more to send only the oldest is waited for; the ones behind it that are settled too are read with it.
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
            // Only after an exception is a record left here: nobody will read its result, so its waiter must not wait for that.
            for (var left = settled; left < sent; left++) waiters[left]?.Forget();
            waiters.AsSpan(0, count).Clear();
            ArrayPool<KafkaDekafDeliveryWaiter?>.Shared.Return(waiters);
        }
    }

    /// <summary>What a hand-over gave: the client's task until the record is appended (completed when it never took the
    /// record), or the result when no waiter carries one.</summary>
    private readonly struct Appended(ValueTask pending, OutboxPublishResult result)
    {
        internal ValueTask Pending => pending;
        internal OutboxPublishResult Result => result;
    }

    /// <summary>
    /// Hands <paramref name="message"/> to the client with a waiter as its delivery handler and returns that waiter; null
    /// with the result when nothing was handed over. The caller awaits <see cref="Appended.Pending"/> before it returns.
    /// </summary>
    private KafkaDekafDeliveryWaiter? TryFire(in OutboxStoredMessage message, out Appended appended)
    {
        if (Admit(message, out var topic, out var probe, out var wire) is { } refused) return NotFired(refused, out appended);
        var waiter = Rent(topic, probe, FormatDestination(wire));
        try
        {
            var headers = FillHeaders(ref waiter.Headers, message, wire, out var key);
            appended = new Appended(_fire(_producer, topic.Name, key, message.Content, headers, waiter.OnReport), default);
            return waiter;
        }
        // The client refused the call itself, which it does when it is disposed: nothing was sent and no report will come.
        // The waiter gets the result as from a report, so the caller reads it the usual way.
        catch (Exception ex)
        {
            waiter.Settle(ex, ex is ObjectDisposedException ? Disposed : Classify(ex, Isolated, waiter.FormatDestination, ManyDestinations));
            appended = default;
            return waiter;
        }
    }

    /// <summary>
    /// Counts one message in and returns null with its topic; otherwise the result of a message that is not sent, which is
    /// counted out again. With <paramref name="probe"/> this send finds out whether a topic that failed is back.
    /// </summary>
    private OutboxPublishResult? Admit(in OutboxStoredMessage message, out Topic topic, out bool probe, out KafkaDekafWireFormat? wire)
    {
        // Counted before the check, so disposal either sees this send or this send sees disposal.
        Interlocked.Increment(ref _inFlight);
        OutboxPublishResult? refused;
        wire = null;
        try
        {
            if (_wires is not null && !_wires.TryGet(message, out wire, out var rejection))
            {
                topic = _topic;
                probe = false;
                Left(topic, probe: false, reachedClient: false);
                return rejection;
            }
            topic = wire?.Topic is { } name ? _topics.GetOrAdd(name, static name => new Topic(name)) : TopicFor(message.TypeId);
            refused = Refusal(message, topic, FormatDestination(wire), out probe);
        }
        // The host's TopicForType threw. That is this message's own failure: counted out like any message that is not
        // sent, so the isolated producer's turn is given back and a batch goes on with its other messages.
        catch (Exception ex)
        {
            topic = _topic;
            probe = false;
            refused = OutboxPublishResult.Failed(OutboxErrorText.Describe(ex));
        }
        if (refused is not null) Left(topic, probe: false, reachedClient: false);
        return refused;
    }

    private OutboxPublishResult? Refusal(in OutboxStoredMessage message, Topic topic, KafkaDekafWireFormat? destination, out bool probe)
    {
        probe = false;
        if (Volatile.Read(ref _disposed)) return Disposed;
        if (message.Content.Length > _maxMessageBytes)
        {
            return OutboxPublishResult.Rejected(string.Create(CultureInfo.InvariantCulture,
                $"The message has {message.Content.Length} bytes; MaxMessageBytes is {_maxMessageBytes}."));
        }
        if (Volatile.Read(ref topic.Failed) is not { } failed) return null;
        // While the failure is fresh, and while another send asks again, every send shares it.
        if (failed.IsRecent || Interlocked.CompareExchange(ref topic.Probing, 1, 0) != 0)
            return destination is null ? failed.Result : destination.Missing(failed.Result.Error ?? "The formatted Kafka topic is missing.");
        probe = true;
        return null;
    }

    private static KafkaDekafWireFormat? FormatDestination(KafkaDekafWireFormat? wire) => wire?.Topic is null ? null : wire;

    private Headers FillHeaders(ref KafkaDekafRecordHeaders headers, in OutboxStoredMessage message, KafkaDekafWireFormat? wire,
        out byte[]? key) =>
        headers.Fill(message, _keyByCorrelationId, wire?.TypeName ?? OutboxWireText.TypeNameUtf8(message.TypeId),
            OutboxWireText.ContentTypeUtf8(_contentType, _serializer, message.Format), OutboxWireText.ContentEncodingUtf8(message.Encoding),
            out key, wire);

    /// <summary>
    /// Seals the client's open batches and waits until the batches it holds now have left it. Only a nudge and a wait: the
    /// outcomes come through the waiters, so a cancellation, a disposed client or any other failure of the flush ends it
    /// quietly.
    /// </summary>
    /// <remarks>
    /// ponytail: the flush is the producer's, not this batch's. Before it seals, the client waits until every record batch
    /// it holds has left it, on any partition and from any caller (Dekaf 1.29.0,
    /// <c>RecordAccumulator.WaitForPipelineBeforeSealAsync</c>). With several dispatch lanes on one publisher a batch
    /// therefore waits for the other lanes' sends, and a slow partition holds back batches for the others. Not measured:
    /// E17's <c>--lanes</c> and <c>--slow-neighbour</c> compare this path with a window of awaited sends. If the window
    /// wins, <see cref="PublishBatchAsync"/> becomes that window.
    /// </remarks>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask FlushAsync(CancellationToken ct)
    {
        try { await _producer.FlushAsync(ct); }
        catch (Exception)
        {
            // Nothing to report here: each record's outcome comes through its waiter.
        }
    }

    private static KafkaDekafDeliveryWaiter? NotFired(OutboxPublishResult result, out Appended appended)
    {
        appended = new Appended(default, result);
        return null;
    }

    /// <summary>Waits until the client has appended the record or given its failure to the handler. By its contract this never fails.</summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private static async ValueTask AppendedAsync(ValueTask pending, KafkaDekafDeliveryWaiter waiter)
    {
        try { await pending; }
        // Not expected: the client gives a failed append to the handler. Counted here once if it did not.
        catch (Exception ex) { waiter.Settle(ex, Classify(ex, waiter.IsolatedOwner, waiter.FormatDestination, waiter.ManyDestinationsOwner)); }
    }

    /// <summary>
    /// Starts the producer unless another caller did so meanwhile; null when it runs, otherwise why it does not. A failure
    /// is kept for <see cref="RetryAfter"/>, so the sends that wait behind a failed start share its result.
    /// </summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<OutboxPublishResult?> StartAsync(CancellationToken ct)
    {
        if (Volatile.Read(ref _startFailed) is { IsRecent: true } recent) return recent.Result;
        try { await _starting.WaitAsync(ct); }
        // Held back until the deadline and never sent.
        catch (OperationCanceledException) { return OutboxPublishResult.NotSent; }
        try
        {
            if (Volatile.Read(ref _started)) return null;
            if (Volatile.Read(ref _disposed)) return Disposed;
            if (Volatile.Read(ref _startFailed) is { IsRecent: true } failed) return failed.Result;
            try
            {
                await _producer.InitializeAsync(ct);
                Volatile.Write(ref _startFailed, null);
                Volatile.Write(ref _started, true);
                return null;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return OutboxPublishResult.NotSent; }
            // No broker answered within the maximum block, or the credentials were refused: no message can be sent.
            catch (Exception ex)
            {
                var failure = new Unreachable(Volatile.Read(ref _disposed) ? Disposed : OutboxPublishResult.Outage(OutboxErrorText.Describe(ex)));
                Volatile.Write(ref _startFailed, failure);
                return failure.Result;
            }
        }
        finally { _starting.Release(); }
    }

    /// <summary>Counts out a record the client reported through its waiter, and keeps what the outcome says about the topic.</summary>
    internal void Leave(KafkaDekafDeliveryWaiter waiter, Exception? error)
    {
        // ! A waiter in flight has the topic it was armed with.
        Left(waiter.Topic!, waiter.Probe, error);
    }

    /// <summary>
    /// Ends what <see cref="Admit"/> counted. A topic the client could not find is remembered with <paramref name="error"/>;
    /// any other end of a send that reached the client clears that.
    /// </summary>
    private void Left(Topic topic, bool probe, Exception? error = null, bool reachedClient = true)
    {
        if (IsTopicNotFound(error)) Volatile.Write(ref topic.Failed, new Unreachable(Classify(error, Isolated)));
        else if (reachedClient && Volatile.Read(ref topic.Failed) is not null) Volatile.Write(ref topic.Failed, null);
        if (probe) Volatile.Write(ref topic.Probing, 0);
        // The next record of the isolated publisher may go: this one is reported, or was never handed over.
        if (Isolated) _alone.Release();
        if (Interlocked.Decrement(ref _inFlight) == 0 && Volatile.Read(ref _disposed)) _drained.TrySetResult();
    }

    private KafkaDekafRecordHeaders RentHeaders()
    {
        lock (_poolGate) return _freeHeaders.TryPop(out var headers) ? headers : new KafkaDekafRecordHeaders();
    }

    private void ReturnHeaders(KafkaDekafRecordHeaders headers)
    {
        lock (_poolGate) _freeHeaders.Push(headers);
    }

    private KafkaDekafDeliveryWaiter Rent(Topic topic, bool probe, KafkaDekafWireFormat? destination)
    {
        KafkaDekafDeliveryWaiter? waiter;
        lock (_poolGate)
        {
            if (!_free.TryPop(out waiter))
            {
                waiter = new KafkaDekafDeliveryWaiter(this);
                _waiters.Add(waiter);
            }
        }
        waiter.Arm(topic, probe, destination);
        return waiter;
    }

    internal void Recycle(KafkaDekafDeliveryWaiter waiter)
    {
        lock (_poolGate) _free.Push(waiter);
    }

    // ! The lambda runs only when _topicForType is set; the first branch takes null.
    private Topic TopicFor(int typeId) => _topicForType is null ? _topic
        : _topicsByType.GetOrAdd(typeId, static (id, self) => self._topicForType!(id) is { } name
            ? self._topics.GetOrAdd(name, static name => new Topic(name)) : self._topic, this);

    /// <summary>
    /// Whether the client could not find the topic: with a delivery handler it reports a metadata timeout after the maximum
    /// block; a topic without partitions comes as a produce error with no code. Brokers that are all down for a topic not
    /// seen yet look the same.
    /// </summary>
    internal static bool IsTopicNotFound(Exception? error) => error is KafkaTimeoutException { TimeoutKind: TimeoutKind.Metadata }
        or ProduceException { ErrorCode: null, Kind: ProduceErrorKind.None };

    /// <summary>
    /// The outcome a delivery's error stands for; null is a delivered record. With <paramref name="isolated"/> the record was
    /// alone in its batch. With <paramref name="manyDestinations"/> (TopicForType or wire formats are set), the broker's answer
    /// that a topic is missing or closed to this client is <see cref="OutboxPublishResult.DestinationMissing"/>. A metadata
    /// timeout and a produce error without a code are not: brokers that are all down look the same.
    /// </summary>
    internal static OutboxPublishResult Classify(Exception? error, bool isolated, KafkaDekafWireFormat? destination = null,
        bool manyDestinations = false)
    {
        if (error is null) return OutboxPublishResult.Published;
        // ponytail: metadata timeout also means all brokers are down for an unseen topic. Keep the format's missing-topic
        // result until Dekaf provides a way to distinguish the two.
        if (destination is not null && IsTopicNotFound(error)) return destination.Missing(OutboxErrorText.Describe(error));
        var status = error switch
        {
            // The client splits a batch the broker found too large and fails only the record that is too large by itself,
            // and it refuses a record over its own request or buffer limit before it is sent.
            KafkaException { ErrorCode: ErrorCode.MessageTooLarge } => OutboxPublishStatus.Rejected,
            // No broker error: the retries ran into the delivery timeout, the buffer stayed full, or no metadata came.
            KafkaTimeoutException => OutboxPublishStatus.Unavailable,
            // Static credentials or the TLS handshake were refused: no message can be sent until someone fixes it.
            AuthenticationException => OutboxPublishStatus.Outage,
            // The process has no memory left for a batch; purging is not used here.
            ProduceException { Kind: ProduceErrorKind.ArenaAllocationFailed } => OutboxPublishStatus.Outage,
            ProduceException { Kind: ProduceErrorKind.Purged } => OutboxPublishStatus.Unavailable,
            // The topic has no partitions or its metadata never came.
            ProduceException { ErrorCode: null } => OutboxPublishStatus.Unavailable,
            // The producer was disposed with the record in flight: its outcome is unknown.
            ObjectDisposedException => OutboxPublishStatus.Unavailable,
            KafkaException { ErrorCode: { } code } => code switch
            {
                // The broker checks the record batch and the client gives its error to every record of the batch, so one
                // bad record must not dead-letter its neighbours: retry alone, and charge the record only then.
                ErrorCode.InvalidRecord or ErrorCode.CorruptMessage or ErrorCode.RecordListTooLarge =>
                    isolated ? OutboxPublishStatus.Rejected : OutboxPublishStatus.Interrupted,
                // The broker or the path to it failed for this send; the dispatcher decides from the batch whether that is
                // an outage. One topic that is missing or closed to this client is the same: TopicForType can name others.
                ErrorCode.RequestTimedOut or ErrorCode.NetworkException or ErrorCode.NotEnoughReplicas
                    or ErrorCode.NotEnoughReplicasAfterAppend or ErrorCode.LeaderNotAvailable or ErrorCode.NotLeaderOrFollower
                    or ErrorCode.KafkaStorageError or ErrorCode.ThrottlingQuotaExceeded or ErrorCode.UnknownTopicOrPartition
                    or ErrorCode.InvalidTopicException or ErrorCode.TopicAuthorizationFailed => OutboxPublishStatus.Unavailable,
                // Access, protocol or producer state: no message can be sent until someone fixes it.
                ErrorCode.ClusterAuthorizationFailed or ErrorCode.SaslAuthenticationFailed or ErrorCode.InvalidRequiredAcks
                    or ErrorCode.UnsupportedVersion or ErrorCode.UnsupportedForMessageFormat or ErrorCode.UnsupportedCompressionType
                    or ErrorCode.OutOfOrderSequenceNumber or ErrorCode.InvalidProducerEpoch or ErrorCode.UnknownProducerId
                    or ErrorCode.ProducerFenced => OutboxPublishStatus.Outage,
                // InvalidTimestamp: the record carries the send time, so only a host clock out of the broker's bounds causes it.
                _ => OutboxPublishStatus.Failed,
            },
            _ => OutboxPublishStatus.Failed,
        };
        return manyDestinations && status == OutboxPublishStatus.Unavailable && error is KafkaException
        {
            ErrorCode: ErrorCode.UnknownTopicOrPartition or ErrorCode.InvalidTopicException or ErrorCode.TopicAuthorizationFailed
        }
            ? OutboxPublishResult.MissingDestination(OutboxErrorText.Describe(error))
            : new OutboxPublishResult(status, OutboxErrorText.Describe(error));
    }

    /// <summary>
    /// Reports <see cref="OutboxPublishStatus.Outage"/> for every later call, waits until the client has reported every
    /// record in flight (at most 30 seconds), then disposes the producers, which fails what is left:
    /// <see cref="OutboxPublishStatus.Unavailable"/>, because its outcome is unknown. Idempotent.
    /// </summary>
    public ValueTask DisposeAsync()
    {
        lock (_poolGate)
        {
            if (_disposeTask is null)
            {
                Volatile.Write(ref _disposed, true);
                if (Volatile.Read(ref _inFlight) == 0) _drained.TrySetResult();
                // Off the lock: every send rents its waiter under it.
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
            // Fails the records still with the client through their handlers, and a start in progress.
            await _producer.DisposeAsync();
            KafkaDekafDeliveryWaiter[] waiters;
            lock (_poolGate) waiters = [.. _waiters];
            // A record the client never reported: nobody may wait for it forever.
            foreach (var waiter in waiters) waiter.AbandonIfInFlight();
        }
        finally
        {
            await isolatedDisposal;
        }
    }
}
