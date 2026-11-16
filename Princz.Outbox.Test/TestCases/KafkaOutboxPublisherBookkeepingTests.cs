using Confluent.Kafka;
using Princz.Outbox.Transport.Kafka;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

/// <summary>
/// Stands in for the publisher's producer without a broker: keeps each delivery handler until the test reports it, and can
/// hold a Produce call or make it fail. The real producer it wraps (pointed at a closed port) is only disposed.
/// </summary>
public sealed class ManualProducer(IProducer<byte[]?, byte[]> inner) : IProducer<byte[]?, byte[]>
{
    private readonly List<Action<DeliveryReport<byte[]?, byte[]>>> _handlers = [];

    /// <summary>When set, Produce signals <see cref="Producing"/> and waits here (at most 30 seconds).</summary>
    public ManualResetEventSlim? Hold { get; set; }
    public ManualResetEventSlim Producing { get; } = new();
    /// <summary>Makes the next Produce calls throw, as librdkafka refusing a message.</summary>
    public bool Refuse { get; set; }

    public int Produced
    {
        get { lock (_handlers) return _handlers.Count; }
    }

    public Action<DeliveryReport<byte[]?, byte[]>> Handler(int index)
    {
        lock (_handlers) return _handlers[index];
    }

    /// <summary>
    /// Runs the delivery handler of the <paramref name="index"/>th produced message on a new thread, as librdkafka's poll
    /// thread does; returns that thread's id.
    /// </summary>
    public int Report(int index)
    {
        var handler = Handler(index);
        var id = 0;
        var thread = new Thread(() =>
        {
            id = Environment.CurrentManagedThreadId;
            handler(new DeliveryReport<byte[]?, byte[]> { Error = new Error(ErrorCode.NoError) });
        });
        thread.Start();
        thread.Join();
        return id;
    }

    public void Produce(TopicPartition topicPartition, Message<byte[]?, byte[]> message, Action<DeliveryReport<byte[]?, byte[]>>? deliveryHandler = null)
    {
        if (Hold is { } hold)
        {
            Producing.Set();
            hold.Wait(TimeSpan.FromSeconds(30));
        }
        if (Refuse) throw new KafkaException(new Error(ErrorCode.Local_Fail, "refused by the test"));
        lock (_handlers) _handlers.Add(deliveryHandler!);
    }

    public void Produce(string topic, Message<byte[]?, byte[]> message, Action<DeliveryReport<byte[]?, byte[]>>? deliveryHandler = null) =>
        Produce(new TopicPartition(topic, Partition.Any), message, deliveryHandler);
    public Task<DeliveryResult<byte[]?, byte[]>> ProduceAsync(string topic, Message<byte[]?, byte[]> message, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();
    public Task<DeliveryResult<byte[]?, byte[]>> ProduceAsync(TopicPartition topicPartition, Message<byte[]?, byte[]> message, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();
    public int Poll(TimeSpan timeout) => 0;
    public int Flush(TimeSpan timeout) => 0;
    public void Flush(CancellationToken cancellationToken = default) { }
    public void InitTransactions(TimeSpan timeout) => throw new NotSupportedException();
    public void BeginTransaction() => throw new NotSupportedException();
    public void CommitTransaction(TimeSpan timeout) => throw new NotSupportedException();
    public void CommitTransaction() => throw new NotSupportedException();
    public void AbortTransaction(TimeSpan timeout) => throw new NotSupportedException();
    public void AbortTransaction() => throw new NotSupportedException();
    public void SendOffsetsToTransaction(IEnumerable<TopicPartitionOffset> offsets, IConsumerGroupMetadata groupMetadata, TimeSpan timeout) =>
        throw new NotSupportedException();
    public Handle Handle => inner.Handle;
    public string Name => inner.Name;
    public int AddBrokers(string brokers) => inner.AddBrokers(brokers);
    public void SetSaslCredentials(string username, string password) => inner.SetSaslCredentials(username, password);
    public void Dispose() => inner.Dispose();
}

/// <summary>The Kafka publisher's waiter and in-flight bookkeeping, with the delivery reports driven by the test. No broker.</summary>
public sealed class KafkaOutboxPublisherBookkeepingTests
{
    private static (KafkaOutboxPublisher Publisher, ManualProducer Producer) Create()
    {
        ManualProducer? producer = null;
        var publisher = new KafkaOutboxPublisher(new ProducerConfig { BootstrapServers = "127.0.0.1:1" },
            new KafkaOutboxPublisherOptions { Topic = "outbox-manual" }, inner => producer = new ManualProducer(inner),
            drainTimeout: TimeSpan.FromSeconds(20));
        return (publisher, producer!);
    }

    [Fact]
    public async Task PublishAsync_ReportOnThePollThread_ContinuesOnAnotherThread_AndTheWaiterIsReused()
    {
        var (publisher, producer) = Create();
        await using var _ = publisher;
        var observed = Observe(publisher.PublishAsync(KafkaPublisherFixture.Message()));

        var reporter = producer.Report(0);

        var (result, continuedOn) = await observed;
        Assert.Equal(OutboxPublishStatus.Published, result.Status);
        // The waiter is the publish: its continuation must not run caller code on librdkafka's poll thread.
        Assert.NotEqual(reporter, continuedOn);
        // Awaited once, the waiter went back to the pool: the next message is produced with the same handler.
        var next = publisher.PublishAsync(KafkaPublisherFixture.Message());
        Assert.Same(producer.Handler(0), producer.Handler(1));
        producer.Report(1);
        Assert.Equal(OutboxPublishStatus.Published, (await next).Status);

        static async Task<(OutboxPublishResult, int)> Observe(ValueTask<OutboxPublishResult> publish)
        {
            var result = await publish;
            return (result, Environment.CurrentManagedThreadId);
        }
    }

    [Fact]
    public async Task PublishAsync_CanceledBeforeTheCall_ReturnsACanceledTask_AndProducesNothing()
    {
        var (publisher, producer) = Create();
        await using var _ = publisher;
        using var canceled = new CancellationTokenSource();
        await canceled.CancelAsync();

        var publish = publisher.PublishAsync(KafkaPublisherFixture.Message(), canceled.Token);

        Assert.True(publish.IsCanceled);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(publish.AsTask);
        Assert.Equal(0, producer.Produced);
    }

    [Fact]
    public async Task InFlight_ReportsInAnyOrder_EachPublishCompletes_AndDisposalDrains()
    {
        var (publisher, producer) = Create();
        var publishes = Enumerable.Range(0, 4).Select(_ => publisher.PublishAsync(KafkaPublisherFixture.Message()).AsTask()).ToArray();

        // Middle, first, last, then the one moved into the middle: each removal swaps another waiter into the freed slot.
        foreach (var index in new[] { 1, 0, 3, 2 })
        {
            producer.Report(index);
            Assert.Equal(OutboxPublishStatus.Published, (await publishes[index]).Status);
        }

        // Nothing is left in flight, so disposal does not wait out its 20-second drain.
        var disposal = publisher.DisposeAsync().AsTask();
        Assert.Same(disposal, await Task.WhenAny(disposal, Task.Delay(TimeSpan.FromSeconds(10))));
    }

    [Fact]
    public async Task Dispose_WaitsForAProduceCallInProgress_ThatCountsItselfOutWithoutTheLock()
    {
        var (publisher, producer) = Create();
        using var hold = new ManualResetEventSlim();
        producer.Hold = hold;
        producer.Refuse = true;
        var publish = Task.Run(() => publisher.PublishAsync(KafkaPublisherFixture.Message()).AsTask());
        Assert.True(producer.Producing.Wait(TimeSpan.FromSeconds(10)));

        var disposal = publisher.DisposeAsync().AsTask();
        // Nothing reached librdkafka yet, but the producer must not be disposed under a running Produce call.
        await Task.Delay(200);
        Assert.False(disposal.IsCompleted);

        hold.Set();
        // The refusal counts the message out of the in-flight list; the count of running calls is the last thing disposal waits on.
        Assert.Equal(OutboxPublishStatus.Failed, (await publish).Status);
        Assert.Same(disposal, await Task.WhenAny(disposal, Task.Delay(TimeSpan.FromSeconds(10))));
        Assert.Equal(OutboxPublishStatus.Outage, (await publisher.PublishAsync(KafkaPublisherFixture.Message())).Status);
    }
}
