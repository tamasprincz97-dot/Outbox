using System.Runtime.InteropServices;
using System.Text.Json;
using Interop.Contracts;
using MassTransit;
using Microsoft.Extensions.DependencyInjection;

// A plain MassTransit 8.5 consumer that does not reference Princz.Outbox. It is built once and kept (see ../README.md).
// Every message it consumes is written as one JSON line to the output file: the ids, addresses and headers it sees, and the
// message as it was read.
if (args.Length != 6)
{
    Console.Error.WriteLine("usage: Interop.Consumer <host> <port> <virtual-host> <user> <password> <output.jsonl>");
    return 2;
}

var services = new ServiceCollection();
services.AddSingleton(new Recorder(args[5]));
services.AddMassTransit(x =>
{
    x.AddConsumer<ConcreteConsumer>();
    x.AddConsumer<InterfaceConsumer>();
    x.AddConsumer<InboxConsumer>();
    x.AddInMemoryInboxOutbox();
    x.UsingRabbitMq((context, cfg) =>
    {
        cfg.Host(args[0], ushort.Parse(args[1]), args[2], h =>
        {
            h.Username(args[3]);
            h.Password(args[4]);
        });
        cfg.UseRawJsonDeserializer();
        cfg.ReceiveEndpoint("interop-order-placed", e => e.ConfigureConsumer<ConcreteConsumer>(context));
        cfg.ReceiveEndpoint("interop-order-placed-interface", e => e.ConfigureConsumer<InterfaceConsumer>(context));
        cfg.ReceiveEndpoint("interop-order-placed-inbox", e =>
        {
            e.UseInMemoryInboxOutbox(context);
            e.ConfigureConsumer<InboxConsumer>(context);
        });
    });
});

await using var provider = services.BuildServiceProvider();
var bus = provider.GetRequiredService<IBusControl>();
var stop = new TaskCompletionSource();
using var term = PosixSignalRegistration.Create(PosixSignal.SIGTERM, c => { c.Cancel = true; stop.TrySetResult(); });
using var interrupt = PosixSignalRegistration.Create(PosixSignal.SIGINT, c => { c.Cancel = true; stop.TrySetResult(); });
await bus.StartAsync();
Console.WriteLine("ready");
await stop.Task;
await bus.StopAsync();
return 0;

sealed class ConcreteConsumer(Recorder recorder) : IConsumer<OrderPlaced>
{
    public Task Consume(ConsumeContext<OrderPlaced> context) => recorder.Write("interop-order-placed", context, context.Message.Number);
}

sealed class InterfaceConsumer(Recorder recorder) : IConsumer<IOrderPlaced>
{
    public Task Consume(ConsumeContext<IOrderPlaced> context) => recorder.Write("interop-order-placed-interface", context, context.Message.Number);
}

sealed class InboxConsumer(Recorder recorder) : IConsumer<OrderPlaced>
{
    public Task Consume(ConsumeContext<OrderPlaced> context) => recorder.Write("interop-order-placed-inbox", context, context.Message.Number);
}

sealed class Recorder(string path)
{
    private readonly Lock _lock = new();

    public Task Write<T>(string endpoint, ConsumeContext<T> context, string number) where T : class
    {
        var host = context.Host;
        var line = JsonSerializer.Serialize(new
        {
            endpoint,
            number,
            messageId = context.MessageId,
            requestId = context.RequestId,
            correlationId = context.CorrelationId,
            conversationId = context.ConversationId,
            initiatorId = context.InitiatorId,
            sourceAddress = context.SourceAddress,
            destinationAddress = context.DestinationAddress,
            responseAddress = context.ResponseAddress,
            faultAddress = context.FaultAddress,
            sentTime = context.SentTime,
            expirationTime = context.ExpirationTime,
            supportedMessageTypes = context.SupportedMessageTypes,
            host = host is null ? null : new
            {
                host.MachineName,
                host.ProcessName,
                host.ProcessId,
                host.Assembly,
                host.AssemblyVersion,
                host.FrameworkVersion,
                host.MassTransitVersion,
                host.OperatingSystemVersion,
            },
            headers = context.Headers.GetAll().Select(h => new { name = h.Key, type = h.Value?.GetType().Name, value = h.Value?.ToString() }),
            message = (object)context.Message,
        });
        lock (_lock) File.AppendAllText(path, line + "\n");
        return Task.CompletedTask;
    }
}
