using CommunityToolkit.Diagnostics;
using System.Text.Json;
using Princz.Outbox;
using Princz.Outbox.Compression.Zstd;
using Princz.Outbox.Serialization.MemoryPack;
using Princz.Outbox.Serialization.MessagePack;
using Samples.Contracts;

namespace Samples.Billing.Service;

/// <summary>
/// Every stored payload format the library has, picked by <c>Billing:Serializer</c>. A process registers one serializer
/// (a second registration throws), and it must read every row still in the table: the MessagePack serializers read JSON rows
/// through their legacy fallback, and the zstd serializer passes plain rows to its inner serializer.
/// </summary>
public static class BillingSerializers
{
    public const string DictionaryFile = "billing-v1.zdict";

    public static void AddBillingSerializer(this IServiceCollection services, string name)
    {
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        switch (name)
        {
            case "json":
                services.AddSystemTextJsonSerializer(json, SampleOutboxJsonContext.Default);
                break;
            case "messagepack": // contractless: public POCOs need no attributes; plain MessagePack, reads JSON rows too
                services.AddRabbitMqOutboxSerializer(legacySerializer: LegacyJson());
                break;
            case "messagepack-lz4": // LZ4 per payload from 1 KiB up; worth it for repetitive text only
                services.AddRabbitMqOutboxSerializer(useLz4: true, legacySerializer: LegacyJson());
                break;
            case "messagepack-native": // .NET-only layout for Guid, decimal and DateTime: smaller, not portable
                services.AddMessagePackOutboxSerializer(resolver: MessagePackOutboxResolver.Native, legacySerializer: LegacyJson());
                break;
            case "memorypack": // needs [MemoryPackable] contracts; an older version cannot read a row with an added member (docs/guide.md)
                services.AddMemoryPackSerializer();
                break;
            case "zstd-memorypack": // MemoryPack, then zstd level 3 with the trained dictionary every reader must also have
                services.AddZstdDictionaryOutboxSerializer(new MemoryPackOutboxSerializer(), ReadDictionary());
                break;
            default:
                ThrowHelper.ThrowInvalidOperationException($"Billing:Serializer '{name}' is not one of json, messagepack, messagepack-lz4, messagepack-native, memorypack, zstd-memorypack.");
                break;
        }

        SystemTextJsonOutboxSerializer LegacyJson() =>
            SystemTextJsonOutboxSerializer.CreateSourceGenerated(json, SampleOutboxJsonContext.Default);
    }

    private static byte[] ReadDictionary() => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, DictionaryFile));

    /// <summary>
    /// <c>dotnet run -- train-dictionary [path]</c>: trains on plain MemoryPack payloads of the event mix. Train on real
    /// payloads in production (a few thousand), ship the file with every producer, dispatcher and consumer, and rotate by
    /// adding a new file as current and keeping the old one as previous.
    /// </summary>
    public static void TrainDictionary(string path)
    {
        var random = new Random(42);
        var samples = Enumerable.Range(0, 5000).Select(i => new PaymentCaptured
        {
            OrderId = Guid.CreateVersion7(),
            Amount = Math.Round((decimal)(random.NextDouble() * 500), 2),
            Currency = i % 5 == 0 ? "USD" : "EUR",
            CapturedAtUtc = DateTime.UtcNow.AddSeconds(-random.Next(86_400)),
        });
        var dictionary = ZstdOutboxDictionaries.Train(new MemoryPackOutboxSerializer(), samples, maxBytes: 4096);
        File.WriteAllBytes(path, dictionary);
        Console.WriteLine($"wrote {path}: {dictionary.Length} bytes, dictionary id {ZstdOutboxDictionaries.IdOf(dictionary)}");
    }
}
