using System.Text;
using System.Text.Json;
using MassTransit;
using MassTransit.Serialization;
using MassTransit.Context;

var rnd = new Random(7);
string[] names = ["Wireless Mouse", "USB-C Cable 2m", "Mechanical Keyboard", "27in Monitor", "Laptop Stand", "Webcam HD", "Desk Lamp", "Headset Pro", "Docking Station", "SSD 1TB"];
OrderSubmitted Make(int items) => new(Guid.NewGuid(), Guid.NewGuid(), "ORD-2026-000123", "EUR", 149.90m, items, DateTimeOffset.UtcNow, "HU", "Budapest",
    Enumerable.Range(0, items).Select(i => new Line($"SKU-{rnd.Next(100000, 999999)}", names[rnd.Next(names.Length)], rnd.Next(1, 5), Math.Round((decimal)rnd.NextDouble() * 200, 2), Guid.NewGuid())).ToList());
Directory.CreateDirectory("out");
// envelope alone: 0 lines
foreach (var items in new[] { 0, 5, 20, 40, 80 })
{
    var msg = Make(items);
    var ctx = new MessageSendContext<OrderSubmitted>(msg);
    ctx.MessageId = Guid.NewGuid(); ctx.CorrelationId = Guid.NewGuid(); ctx.ConversationId = Guid.NewGuid();
    ctx.SourceAddress = new Uri("rabbitmq://rabbit.internal/billing-service_OrderSvc_bus_abcdefgh");
    ctx.DestinationAddress = new Uri("rabbitmq://rabbit.internal/Contracts:OrderSubmitted");
    ctx.Headers.Set("MT-Activity-Id", "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01");
    var env = SystemTextJsonMessageSerializer.Instance.GetMessageBody(ctx).GetBytes();
    var bare = JsonSerializer.SerializeToUtf8Bytes(msg, new JsonSerializerOptions(JsonSerializerDefaults.Web));
    File.WriteAllBytes($"out/bare-{items}.json", bare); File.WriteAllBytes($"out/env-{items}.json", env);
    Console.WriteLine($"items={items} bare={bare.Length} envelope(indented)={env.Length}");
}
public record Line(string Sku, string Name, int Qty, decimal Price, Guid LineId);
public record OrderSubmitted(Guid OrderId, Guid CustomerId, string OrderNumber, string Currency, decimal Total, int LineCount, DateTimeOffset SubmittedAt, string Country, string City, List<Line> Lines);
