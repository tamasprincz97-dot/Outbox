using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Interop.Capture;
using Interop.Contracts;
using MassTransit;
using Princz.Outbox;
using Princz.Outbox.Transport.RabbitMq;
using RabbitMQ.Client;

// Commands (see ../README.md and ../capture.sh). The broker comes from BROKER_HOST, BROKER_PORT, BROKER_USER, BROKER_PASS.
//   selfcheck
//   declare <virtual-host>
//   native <virtual-host> <stj|newtonsoft|raw> <consumer.jsonl> <out.txt>
//   library <virtual-host> <consumer.jsonl> <out.txt>
//   topology <exchanges.json> <bindings.json> <queues.json> <out.txt> [types-only]
switch (args.FirstOrDefault())
{
    case "selfcheck":
        Normalizer.SelfCheck();
        return 0;
    case "declare" when args.Length == 2:
        await Native.Declare(Broker.FromEnvironment(), args[1]);
        return 0;
    case "native" when args.Length == 5:
        await Native.Run(Broker.FromEnvironment(), args[1], args[2], args[3], args[4]);
        return 0;
    case "library" when args.Length == 4:
        await Library.Run(Broker.FromEnvironment(), args[1], args[2], args[3]);
        return 0;
    case "topology" when args.Length is 5 or 6:
        Topology.Write(args[1], args[2], args[3], args[4], typesOnly: args.Length == 6 && args[5] == "types-only");
        return 0;
    default:
        Console.Error.WriteLine("usage: see the comment at the top of Capture/Program.cs");
        return 2;
}

namespace Interop.Capture
{
    /// <summary>Values that stay the same in every run. GUIDs other than these are marked as changing.</summary>
    static class Fixed
    {
        public static readonly Guid CorrelationId = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");
        public static readonly Guid OrderId = Guid.Parse("11111111-2222-3333-4444-555555555555");
        public static readonly Guid HeaderGuid = Guid.Parse("99999999-8888-7777-6666-555555555555");
        public static readonly DateTimeOffset HeaderTime = new(2020, 1, 2, 3, 4, 5, 678, TimeSpan.FromHours(2));
        public static readonly string[] Guids = [CorrelationId.ToString(), OrderId.ToString(), HeaderGuid.ToString()];

        public const string ConcreteExchange = "Interop.Contracts:OrderPlaced";
        public const string InterfaceExchange = "Interop.Contracts:IOrderPlaced";
        public const string InterfaceUrn = "urn:message:Interop.Contracts:IOrderPlaced";
        public const string DeclareNumber = "declare";

        public static OrderPlaced Order(string number) => new()
        {
            CorrelationId = CorrelationId,
            OrderId = OrderId,
            Number = number,
            Total = 1234.50m,
            Count = 3,
            Sequence = 9007199254740993L,
            Weight = 2.75,
            Ratio = 0.1f,
            Express = true,
            Coupon = null,
            Priority = 2,
            Status = OrderStatus.Paid,
            PlacedAt = new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc).AddTicks(1234567),
            PromisedAt = new DateTimeOffset(2020, 1, 3, 10, 0, 0, TimeSpan.FromHours(2)),
            DeliveryDate = new DateOnly(2020, 1, 4),
            Window = TimeSpan.FromMinutes(90),
            Tags = ["gift", "fragile"],
            Taxes = new() { ["vat"] = 270.00m, ["eco"] = 0.5m },
            Customer = new Customer { Name = "Anna Kov\u00e1cs", LoyaltyLevel = null },
            ShippingAddress = new Address { City = "Budapest", Street = "F\u0151 utca 1" },
            Lines = [new OrderLine { Sku = "A-1", Quantity = 2, Price = 10.10m }, new OrderLine { Sku = "B-2", Quantity = 1, Price = 0.99m }],
        };

        /// <summary>One header of each value type that the design supports.</summary>
        public static void SetHeaders(SendHeaders headers)
        {
            headers.Set("x-text", "text with \u00fc");
            headers.Set("x-long", 42L);
            headers.Set("x-double", 1.5);
            headers.Set("x-bool", true);
            headers.Set("x-guid", HeaderGuid);
            headers.Set("x-time", HeaderTime);
        }
    }

    sealed record Broker(string Host, int Port, string User, string Password)
    {
        public static Broker FromEnvironment() => new(Env("BROKER_HOST"), int.Parse(Env("BROKER_PORT"), CultureInfo.InvariantCulture),
            Env("BROKER_USER"), Env("BROKER_PASS"));

        private static string Env(string name) =>
            Environment.GetEnvironmentVariable(name) ?? throw new InvalidOperationException($"{name} is not set.");

        public ConnectionFactory Factory(string virtualHost) =>
            new() { HostName = Host, Port = Port, VirtualHost = virtualHost, UserName = User, Password = Password };

        public void Configure(IRabbitMqBusFactoryConfigurator cfg, string virtualHost) =>
            cfg.Host(Host, (ushort)Port, virtualHost, h =>
            {
                h.Username(User);
                h.Password(Password);
            });

        public Normalizer Normalizer() => Capture.Normalizer.ForThisHost([($"{Host}:{Port}", "<broker>")]);
    }

    sealed record Case(string Name, int ConsumerDeliveries, Func<Task> Send);

    static class Native
    {
        private static IBusControl Bus(Broker broker, string virtualHost, string serializer) =>
            MassTransit.Bus.Factory.CreateUsingRabbitMq(cfg =>
            {
                broker.Configure(cfg, virtualHost);
                switch (serializer)
                {
                    case "stj": break;
                    case "newtonsoft": cfg.UseNewtonsoftJsonSerializer(); break;
                    case "raw": cfg.UseRawJsonSerializer(); break;
                    default: throw new ArgumentException($"Unknown serializer {serializer}.");
                }
            });

        /// <summary>Lets the native producer declare its publish topology before any consumer runs. MassTransit declares it
        /// at the first publish of a type, so this publishes one message of each; the recorder ignores them.</summary>
        public static async Task Declare(Broker broker, string virtualHost)
        {
            var bus = Bus(broker, virtualHost, "stj");
            await bus.StartAsync();
            try
            {
                await bus.Publish(Fixed.Order(Fixed.DeclareNumber));
                await bus.Publish<IOrderPlaced>(Fixed.Order(Fixed.DeclareNumber));
            }
            finally
            {
                await bus.StopAsync();
            }
        }

        public static async Task Run(Broker broker, string virtualHost, string serializer, string consumerFile, string output)
        {
            var bus = Bus(broker, virtualHost, serializer);
            await bus.StartAsync();
            try
            {
                Case[] cases =
                [
                    new("publish-concrete", 3, () => bus.Publish(Fixed.Order("publish-concrete"))),
                    new("publish-interface", 1, () => bus.Publish<IOrderPlaced>(Fixed.Order("publish-interface"))),
                    new("publish-headers", 3, () => bus.Publish(Fixed.Order("publish-headers"), c => Fixed.SetHeaders(c.Headers))),
                ];
                await Recorder.Run(broker, virtualHost, cases, consumerFile, output,
                    $"Native MassTransit 8.5.12 producer, serializer {serializer}, virtual host {virtualHost}");
            }
            finally
            {
                await bus.StopAsync();
            }
        }
    }

    /// <summary>What Princz.Outbox sends today: its direct RabbitMQ publisher with the MassTransit wire formats.</summary>
    static class Library
    {
        private const int TypeId = 9001;

        public static async Task Run(Broker broker, string virtualHost, string consumerFile, string output)
        {
            MessageTypeHelper.Add(TypeId, typeof(OrderPlaced));
            // The serializer settings of the samples and the guide.
            var serializer = new SystemTextJsonOutboxSerializer(new JsonSerializerOptions(JsonSerializerDefaults.Web));
            await using var connection = await broker.Factory(virtualHost).CreateConnectionAsync();
            // The opt-in for MassTransit's own content (part 3.3), with the row that a producer with these options and headers stores.
            var native = SystemTextJsonOutboxSerializer.CreateMassTransit();
            const string Metadata = """{"v":2,"headers":{"x-bool":true,"x-double":1.5,"x-guid":"99999999-8888-7777-6666-555555555555","x-long":42,"x-text":"text with ü","x-time":"2020-01-02T03:04:05.678+02:00"}}""";
            var host = new Uri($"rabbitmq://{broker.Host}:{broker.Port}/{virtualHost.TrimStart('/')}");
            (string Name, int Deliveries, OutboxWireFormats Formats)[] variants =
            [
                ("library-envelope", 3, new OutboxWireFormats().MassTransit<OrderPlaced>(m => m.Publish())),
                ("library-raw-json", 3, new OutboxWireFormats().MassTransit<OrderPlaced>(m => m.Publish().RawJson())),
                ("library-interface", 1, new OutboxWireFormats().MassTransit<OrderPlaced>(m =>
                    m.Publish().EntityName(Fixed.InterfaceExchange).Urns(Fixed.InterfaceUrn))),
                ("native-content-envelope", 3, new OutboxWireFormats().MassTransit<OrderPlaced>(m => m.Publish().NativeContent(host, "orders"))),
                ("native-content-raw-json", 3, new OutboxWireFormats().MassTransit<OrderPlaced>(m => m.Publish().RawJson().NativeContent(host, "orders"))),
            ];
            var publishers = new List<RabbitMqOutboxPublisher>();
            try
            {
                var cases = new List<Case>();
                foreach (var (name, deliveries, formats) in variants)
                {
                    var publisher = await RabbitMqOutboxPublisher.CreateAsync(connection, new RabbitMqOutboxPublisherOptions { WireFormats = formats });
                    publishers.Add(publisher);
                    cases.Add(new Case(name, deliveries, async () =>
                    {
                        var isNative = name.StartsWith("native", StringComparison.Ordinal);
                        var content = (isNative ? native : serializer).Serialize(Fixed.Order(name)).Content;
                        var row = new OutboxStoredMessage(OutboxMessageIds.New(), TypeId, content, 0, OutboxContentFormat.Json, OutboxContentEncoding.None);
                        if (isNative) row = row with { CorrelationId = Fixed.CorrelationId, Metadata = Encoding.UTF8.GetBytes(Metadata) };
                        var result = await publisher.PublishAsync(row);
                        if (result.Status != OutboxPublishStatus.Published)
                            throw new InvalidOperationException($"{name}: {result.Status} {result.Error}");
                    }));
                }
                await Recorder.Run(broker, virtualHost, cases, consumerFile, output,
                    $"Princz.Outbox today: direct RabbitMQ publisher with MassTransit wire formats, virtual host {virtualHost}");
            }
            finally
            {
                foreach (var publisher in publishers) await publisher.DisposeAsync();
            }
        }
    }

    /// <summary>Reads each case's message from a queue of its own, and what the kept consumer wrote about it.</summary>
    static class Recorder
    {
        private static readonly TimeSpan Patience = TimeSpan.FromSeconds(15);
        private static readonly TimeSpan Quiet = TimeSpan.FromMilliseconds(500);
        private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
        private static readonly JsonSerializerOptions Relaxed = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

        public static async Task Run(Broker broker, string virtualHost, IReadOnlyList<Case> cases, string consumerFile, string output, string title)
        {
            var normalizer = broker.Normalizer();
            await using var connection = await broker.Factory(virtualHost).CreateConnectionAsync();
            await using var channel = await connection.CreateChannelAsync();
            // Exclusive, so it is gone before the topology is listed.
            var queue = (await channel.QueueDeclareAsync("", durable: false, exclusive: true, autoDelete: true)).QueueName;
            await channel.QueueBindAsync(queue, Fixed.ConcreteExchange, "");
            await channel.QueueBindAsync(queue, Fixed.InterfaceExchange, "");

            var text = new StringBuilder($"# {title}\n");
            var before = ConsumerLines(consumerFile).Length;
            var expected = 0;
            foreach (var c in cases)
            {
                await c.Send();
                expected += c.ConsumerDeliveries;
                text.Append($"\n## {c.Name}: on the wire\n\n");
                var messages = await ReadAll(channel, queue);
                if (messages.Count != 1) throw new InvalidOperationException($"{c.Name}: the recorder got {messages.Count} messages, expected 1.");
                Describe(messages[0], normalizer, text);
            }

            var order = cases.Select(c => c.Name).ToList();
            var records = (await WaitForConsumer(consumerFile, before, expected, order))
                .OrderBy(r => order.IndexOf((string)r["number"]!))
                .ThenBy(r => (string)r["endpoint"]!, StringComparer.Ordinal);
            text.Append($"\n## What the kept consumer received ({expected} deliveries)\n");
            foreach (var record in records)
            {
                // Seen with the library's raw JSON: no sent time on the wire, and the consumer shows null or a time far off,
                // which changes with the message id.
                if (!normalizer.IsNearNow((string?)record["sentTime"]))
                    record["sentTime"] = "<not the send time: null or far off, changes with the message id>";
                // Counts the deliveries on the consumer's channel, so it depends on what waited in the queue before.
                foreach (var header in record["headers"]!.AsArray())
                    if ((string?)header!["name"] == "RabbitMQ-DeliveryTag") header["value"] = "<delivery-tag>";
                text.Append('\n').Append(normalizer.Text(record.ToJsonString(Indented))).Append('\n');
            }
            File.WriteAllText(output, text.ToString());
        }

        private static async Task<List<BasicGetResult>> ReadAll(IChannel channel, string queue)
        {
            var messages = new List<BasicGetResult>();
            var deadline = DateTime.UtcNow + Patience;
            var quietUntil = DateTime.MaxValue;
            while (DateTime.UtcNow < deadline && DateTime.UtcNow < quietUntil)
            {
                if (await channel.BasicGetAsync(queue, autoAck: true) is { } message)
                {
                    messages.Add(message);
                    quietUntil = DateTime.UtcNow + Quiet;
                }
                else await Task.Delay(25);
            }
            return messages;
        }

        private static string[] ConsumerLines(string path) =>
            File.Exists(path) ? File.ReadAllLines(path).Where(l => l.Length > 0).ToArray() : [];

        /// <summary>The consumer's new records of these cases. Others, such as the messages of <c>declare</c> that wait in
        /// the queues of a used broker, are left out.</summary>
        private static async Task<List<JsonObject>> WaitForConsumer(string path, int before, int expected, List<string> cases)
        {
            List<JsonObject> Read() => ConsumerLines(path)[before..].Select(l => JsonNode.Parse(l)!.AsObject())
                .Where(r => cases.Contains((string)r["number"]!)).ToList();
            var deadline = DateTime.UtcNow + Patience;
            while (Read().Count < expected && DateTime.UtcNow < deadline) await Task.Delay(50);
            await Task.Delay(Quiet);
            var records = Read();
            if (records.Count != expected)
                throw new InvalidOperationException($"The kept consumer wrote {records.Count} records, expected {expected}. See {path} and its log.");
            return records;
        }

        private static void Describe(BasicGetResult m, Normalizer n, StringBuilder text)
        {
            var p = m.BasicProperties;
            text.Append($"exchange: {m.Exchange}\nrouting key: \"{m.RoutingKey}\"\nredelivered: {m.Redelivered}\nproperties:\n");
            void Property(string name, bool present, Func<string> value)
            {
                if (present) text.Append($"  {name}: {n.Text(value())}\n");
            }
            Property("content-type", p.IsContentTypePresent(), () => p.ContentType!);
            Property("content-encoding", p.IsContentEncodingPresent(), () => p.ContentEncoding!);
            Property("delivery-mode", p.IsDeliveryModePresent(), () => $"{(int)p.DeliveryMode} ({p.DeliveryMode})");
            Property("priority", p.IsPriorityPresent(), () => p.Priority.ToString(CultureInfo.InvariantCulture));
            Property("correlation-id", p.IsCorrelationIdPresent(), () => p.CorrelationId!);
            Property("reply-to", p.IsReplyToPresent(), () => p.ReplyTo!);
            Property("expiration", p.IsExpirationPresent(), () => p.Expiration!);
            Property("message-id", p.IsMessageIdPresent(), () => p.MessageId!);
            Property("timestamp", p.IsTimestampPresent(), () => n.Timestamp(p.Timestamp.UnixTime));
            Property("type", p.IsTypePresent(), () => p.Type!);
            Property("user-id", p.IsUserIdPresent(), () => p.UserId!);
            Property("app-id", p.IsAppIdPresent(), () => p.AppId!);
            Property("cluster-id", p.IsClusterIdPresent(), () => p.ClusterId!);
            text.Append("headers (name, AMQP field type, value):\n");
            if (p.Headers is null || p.Headers.Count == 0) text.Append("  (none)\n");
            else
                foreach (var (name, value) in p.Headers)
                {
                    var (type, shown) = Header(value, n);
                    if (name.Equals("MT-Host-ProcessId", StringComparison.OrdinalIgnoreCase)) shown = "<pid>";
                    text.Append($"  {name} ({type}): {n.Text(shown)}\n");
                }
            var body = Encoding.UTF8.GetString(m.Body.Span);
            text.Append("body, exactly as sent:\n").Append(n.Text(body)).Append("\nbody, indented:\n");
            try
            {
                text.Append(n.Text(JsonNode.Parse(body)!.ToJsonString(Indented))).Append('\n');
            }
            catch (JsonException)
            {
                text.Append("(not JSON)\n");
            }
        }

        /// <summary>The AMQP 0.9.1 field type of a header as RabbitMQ.Client 7 decodes it, and its value as text.</summary>
        private static (string Type, string Value) Header(object? value, Normalizer n) => value switch
        {
            null => ("void", "null"),
            byte[] b => ("longstr", JsonSerializer.Serialize(Encoding.UTF8.GetString(b), Relaxed)),
            bool b => ("bool", b ? "true" : "false"),
            sbyte v => ("byte", v.ToString(CultureInfo.InvariantCulture)),
            short v => ("short", v.ToString(CultureInfo.InvariantCulture)),
            int v => ("int", v.ToString(CultureInfo.InvariantCulture)),
            long v => ("long", v.ToString(CultureInfo.InvariantCulture)),
            float v => ("float", v.ToString("R", CultureInfo.InvariantCulture)),
            double v => ("double", v.ToString("R", CultureInfo.InvariantCulture)),
            decimal v => ("decimal", v.ToString(CultureInfo.InvariantCulture)),
            AmqpTimestamp t => ("timestamp", n.Timestamp(t.UnixTime)),
            IDictionary<string, object?> d => ("table", "{" + string.Join(", ", d.Select(e => $"{e.Key}: {Header(e.Value, n)}")) + "}"),
            IList<object?> l => ("array", "[" + string.Join(", ", l.Select(e => Header(e, n).ToString())) + "]"),
            _ => (value.GetType().Name, value.ToString() ?? ""),
        };
    }

    /// <summary>The exchanges, bindings and queues of one virtual host, from <c>rabbitmqctl ... --formatter json</c>.</summary>
    static class Topology
    {
        public static void Write(string exchangesFile, string bindingsFile, string queuesFile, string output, bool typesOnly)
        {
            var n = Normalizer.ForThisHost([]);
            static JsonArray Read(string file) => JsonNode.Parse(File.ReadAllText(file))!.AsArray();
            static string S(JsonNode? node) => node?.ToJsonString() ?? "null";
            static string Name(JsonNode? node) => (string?)node ?? "";
            bool IsType(string name) => name.Contains(':');

            var exchanges = Read(exchangesFile)
                .Where(e => Name(e!["name"]) is var name && name.Length > 0 && !name.StartsWith("amq.", StringComparison.Ordinal)
                    && (!typesOnly || IsType(name)))
                .Select(e => $"exchange {Name(e!["name"])} type={Name(e["type"])} durable={S(e["durable"])} auto_delete={S(e["auto_delete"])} internal={S(e["internal"])} arguments={S(e["arguments"])}");
            var bindings = Read(bindingsFile)
                .Where(b => Name(b!["source_name"]).Length > 0
                    && (!typesOnly || (IsType(Name(b["source_name"])) && IsType(Name(b["destination_name"])) && Name(b["destination_kind"]) == "exchange")))
                .Select(b => $"binding {Name(b!["source_name"])} -> {Name(b["destination_kind"])} {Name(b["destination_name"])} routing_key=\"{Name(b["routing_key"])}\" arguments={S(b["arguments"])}");
            var queues = typesOnly ? [] : Read(queuesFile)
                .Select(q => $"queue {Name(q!["name"])} durable={S(q["durable"])} auto_delete={S(q["auto_delete"])} exclusive={S(q["exclusive"])} messages={S(q["messages"])} arguments={S(q["arguments"])}");

            var lines = exchanges.Concat(bindings).Concat(queues).Select(n.Text).Order(StringComparer.Ordinal);
            File.WriteAllText(output, string.Join('\n', lines) + "\n");
        }
    }
}
