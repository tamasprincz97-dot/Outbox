using System.Text.Json;
using System.Text.Json.Serialization;

namespace Samples.Contracts;

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(OrderPlaced))]
[JsonSerializable(typeof(OrderCancelled))]
[JsonSerializable(typeof(PaymentCaptured))]
[JsonSerializable(typeof(ShipmentReleased))]
public partial class SampleOutboxJsonContext : JsonSerializerContext;
