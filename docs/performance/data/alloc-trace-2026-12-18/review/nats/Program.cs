using NATS.Client.Core;
using NATS.Client.JetStream;
using NATS.Client.JetStream.Models;

using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(45));
var ct = stop.Token;
string name = "outbox_ack_review_" + Guid.NewGuid().ToString("N");
var subject = "outbox.e2e." + name;
await using var conn = new NatsConnection(new NatsOpts { Url = "nats://127.0.0.1:44222", Name = name });
var js = new NatsJSContext(conn);
await js.CreateStreamAsync(new StreamConfig(name, [subject]) { Storage = StreamConfigStorage.File, NumReplicas = 1 }, ct);
try
{
    var consumer = await js.CreateOrUpdateConsumerAsync(name, new ConsumerConfig("review") {
        AckPolicy = ConsumerConfigAckPolicy.Explicit, MaxAckPending = 100
    }, ct);
    int caught = 0;
    string? stack = null;
    AppDomain.CurrentDomain.FirstChanceException += (_, e) =>
    {
        if (e.Exception is NatsException ex && ex.Message.Contains("Can't deserialize System.Object"))
        {
            Interlocked.Increment(ref caught);
            stack ??= ex.StackTrace;
        }
    };
    const int count = 32;
    foreach (bool confirm in new[] { false, true, true, false })
    {
        int start = Volatile.Read(ref caught);
        for (int i = 0; i < count; ++i)
        {
            var ack = await js.PublishAsync(subject, new byte[512], cancellationToken: ct);
            ack.EnsureSuccess();
        }
        int afterPub = Volatile.Read(ref caught);
        int received = 0;
        await foreach (var delivery in consumer.ConsumeAsync<byte[]>(opts: new NatsJSConsumeOpts { MaxMsgs = count },
            cancellationToken: ct))
        {
            delivery.EnsureSuccess();
            await delivery.AckAsync(new AckOpts { DoubleAck = confirm }, ct);
            if (++received == count) break;
        }
        Console.WriteLine($"DoubleAck={confirm} deliveries={received} publish exceptions={afterPub-start} receive/ack exceptions={Volatile.Read(ref caught)-afterPub}");
        if (received != count) throw new InvalidOperationException();
    }
    Console.WriteLine(stack);
}
finally
{
    await js.DeleteStreamAsync(name, CancellationToken.None);
}
