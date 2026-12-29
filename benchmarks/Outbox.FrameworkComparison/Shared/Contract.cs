using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Outbox.FrameworkComparison;

/// <summary>The event of every arm: a plain class that knows neither this library nor a framework.</summary>
public sealed record OrderPlaced
{
    public Guid OrderId { get; init; }
    public long Sequence { get; init; }
    public decimal Amount { get; init; }
    public DateTimeOffset PlacedAt { get; init; }
    public string Customer { get; init; } = "";
    public string Text { get; init; } = "";

    /// <summary>What the producer writes to its ledger before it publishes, and the consumer computes from what it received.</summary>
    public string Fingerprint() => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Create(CultureInfo.InvariantCulture,
        $"{OrderId}|{Sequence}|{Amount}|{PlacedAt:O}|{Customer}|{Text}"))));

    public static OrderPlaced Create(long sequence, int textBytes) => new()
    {
        OrderId = Guid.CreateVersion7(), Sequence = sequence, Amount = sequence % 1000 + 0.50m, PlacedAt = DateTimeOffset.UtcNow,
        Customer = $"Kov\u00e1cs \"{sequence}\"",
        // The same text for the same number, and not one that compresses to nothing.
        Text = new string(new Random((int)sequence).GetItems<char>("abcdefghijklmnopqrstuvwxyz0123456789 ", textBytes))
    };
}

/// <summary>The application headers of every event, as the producer sets them and as the consumer must see them.</summary>
public static class EventHeaders
{
    public const string Tenant = "tenant", Attempt = "x-attempt";

    public static Dictionary<string, object> Of(long sequence) => new() { [Tenant] = $"north-{sequence % 7}", [Attempt] = sequence % 5 };

    public static string Text(object? tenant, object? attempt) =>
        string.Create(CultureInfo.InvariantCulture, $"{Tenant}={tenant};{Attempt}={attempt}");
}
