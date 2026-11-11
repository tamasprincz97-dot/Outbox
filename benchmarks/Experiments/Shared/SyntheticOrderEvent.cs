using MemoryPack;
using MessagePack;
using Princz.Outbox.Outbox.Interface;

namespace Outbox.Experiments.Shared;

/// <summary>
/// A synthetic but realistic business event for payload-size work: an order with ten lines, two addresses, totals, a note,
/// tags and metadata. About 7 KB as System.Text.Json. Values vary per message (seeded), so compression sees real text,
/// not one repeated value.
/// </summary>
[MemoryPackable, MessagePackObject]
public sealed partial record OrderPlaced : IOutboxEvent
{
    [Key(0)] public Guid OutboxMessageId { get; init; }
    [Key(1)] public Guid OrderId { get; init; }
    [Key(2)] public Guid CustomerId { get; init; }
    [Key(3)] public string OrderNumber { get; init; } = "";
    [Key(4)] public DateTimeOffset PlacedAt { get; init; }
    [Key(5)] public string Currency { get; init; } = "";
    [Key(6)] public OrderStatus Status { get; init; }
    [Key(7)] public Address ShippingAddress { get; init; } = new();
    [Key(8)] public Address BillingAddress { get; init; } = new();
    [Key(9)] public OrderLine[] Lines { get; init; } = [];
    [Key(10)] public OrderTotals Totals { get; init; } = new();
    [Key(11)] public string? CustomerNote { get; init; }
    [Key(12)] public string[] Tags { get; init; } = [];
    [Key(13)] public OrderMetadata Metadata { get; init; } = new();
}

public enum OrderStatus { Placed, Paid, Shipped }

/// <summary>The typical small event: a state change with a few ids and short strings, about 0.4 KB as JSON.</summary>
[MemoryPackable, MessagePackObject]
public sealed partial record OrderStatusChanged : IOutboxEvent
{
    [Key(0)] public Guid OutboxMessageId { get; init; }
    [Key(1)] public Guid OrderId { get; init; }
    [Key(2)] public OrderStatus OldStatus { get; init; }
    [Key(3)] public OrderStatus NewStatus { get; init; }
    [Key(4)] public DateTimeOffset ChangedAt { get; init; }
    [Key(5)] public string ChangedBy { get; init; } = "";
    [Key(6)] public string? Reason { get; init; }
    [Key(7)] public string CorrelationKey { get; init; } = "";
}

[MemoryPackable, MessagePackObject]
public sealed partial record Address
{
    [Key(0)] public string Name { get; init; } = "";
    [Key(1)] public string Street { get; init; } = "";
    [Key(2)] public string City { get; init; } = "";
    [Key(3)] public string PostalCode { get; init; } = "";
    [Key(4)] public string CountryCode { get; init; } = "";
    [Key(5)] public string Phone { get; init; } = "";
    [Key(6)] public string Email { get; init; } = "";
}

[MemoryPackable, MessagePackObject]
public sealed partial record OrderLine
{
    [Key(0)] public Guid LineId { get; init; }
    [Key(1)] public Guid ProductId { get; init; }
    [Key(2)] public string Sku { get; init; } = "";
    [Key(3)] public string ProductName { get; init; } = "";
    [Key(4)] public string Description { get; init; } = "";
    [Key(5)] public int Quantity { get; init; }
    [Key(6)] public decimal UnitPrice { get; init; }
    [Key(7)] public decimal DiscountPercent { get; init; }
    [Key(8)] public decimal TaxRate { get; init; }
    [Key(9)] public decimal LineTotal { get; init; }
    [Key(10)] public Dictionary<string, string> Attributes { get; init; } = [];
}

[MemoryPackable, MessagePackObject]
public sealed partial record OrderTotals
{
    [Key(0)] public decimal Subtotal { get; init; }
    [Key(1)] public decimal Discount { get; init; }
    [Key(2)] public decimal Tax { get; init; }
    [Key(3)] public decimal Shipping { get; init; }
    [Key(4)] public decimal Total { get; init; }
}

[MemoryPackable, MessagePackObject]
public sealed partial record OrderMetadata
{
    [Key(0)] public string Channel { get; init; } = "";
    [Key(1)] public string Source { get; init; } = "";
    [Key(2)] public Guid? SalesRepId { get; init; }
    [Key(3)] public string? CampaignCode { get; init; }
    [Key(4)] public string UserAgent { get; init; } = "";
    [Key(5)] public string IpAddress { get; init; } = "";
}

public static class SyntheticOrders
{
    private static readonly string[] FirstNames = ["Anna", "Bence", "Csilla", "Dávid", "Eszter", "Ferenc", "Gábor", "Hanna", "István", "Judit", "Katalin", "László"];
    private static readonly string[] LastNames = ["Kovács", "Szabó", "Tóth", "Nagy", "Horváth", "Varga", "Kiss", "Molnár", "Németh", "Farkas"];
    private static readonly string[] Streets = ["Andrássy út", "Váci utca", "Rákóczi út", "Bartók Béla út", "Király utca", "Üllői út", "Thököly út"];
    private static readonly string[] Cities = ["Budapest", "Debrecen", "Szeged", "Pécs", "Győr", "Miskolc", "Wien", "Berlin", "München"];
    private static readonly string[] Countries = ["HU", "AT", "DE", "SK", "CZ"];
    private static readonly string[] Adjectives = ["Lightweight", "Waterproof", "Organic", "Ergonomic", "Wireless", "Recycled", "Premium", "Compact", "Heavy-duty", "Insulated"];
    private static readonly string[] Products = ["running jacket", "trail shoes", "cotton T-shirt", "office chair", "noise-cancelling headphones", "travel backpack", "steel water bottle", "wool socks", "yoga mat", "desk lamp", "laptop sleeve", "rain cover"];
    private static readonly string[] Phrases = ["Made from certified materials", "machine washable at 30 degrees", "two-year manufacturer warranty", "ships in recyclable packaging", "tested for everyday outdoor use", "available in five colours", "fits most standard sizes", "assembled in the EU", "compatible with the 2025 range", "includes a carrying pouch"];
    private static readonly string[] Colors = ["black", "navy", "olive", "red", "grey", "white", "sand"];
    private static readonly string[] Sizes = ["XS", "S", "M", "L", "XL", "XXL"];
    private static readonly string[] Materials = ["polyester", "cotton", "merino", "recycled nylon", "aluminium", "beech wood"];
    private static readonly string[] TagPool = ["new-customer", "express", "gift", "b2b", "loyalty-gold", "promo-autumn", "fragile", "split-shipment", "invoice-requested"];
    private static readonly string[] Channels = ["web", "mobile-app", "marketplace", "call-center"];
    private static readonly string[] Notes =
    [
        "Please leave the parcel at the reception desk if nobody answers the door. The building has a security guard between 8 and 18.",
        "This is a birthday present, please do not include the invoice in the box and use neutral packaging if possible.",
        "Deliver after 4 pm on weekdays. Call 15 minutes before arrival; the doorbell for flat 12 does not work at the moment.",
        "We need the goods for an event on Friday. If any item is out of stock, ship the rest immediately and the missing items later.",
    ];

    /// <summary>
    /// The realistic mix by message index: 60% <see cref="OrderStatusChanged"/> (~0.4 KB JSON), 30% a two-line
    /// <see cref="OrderPlaced"/> (~1.8 KB) and 10% a ten-line one (~7 KB).
    /// </summary>
    public static IOutboxEvent Mixed(int index) => (index * 2654435761u % 10) switch
    {
        < 6 => StatusChanged(index),
        < 9 => Create(index, lines: 2),
        _ => Create(index, lines: 10),
    };

    /// <summary>One small status-change event for message <paramref name="index"/>.</summary>
    public static OrderStatusChanged StatusChanged(int index)
    {
        var random = new Random(index * 7919 + 17);
        Span<byte> b = stackalloc byte[16];
        random.NextBytes(b);
        var old = (OrderStatus)random.Next(2);
        return new OrderStatusChanged
        {
            OutboxMessageId = Guid.CreateVersion7(),
            OrderId = new Guid(b),
            OldStatus = old,
            NewStatus = old + 1,
            ChangedAt = new DateTimeOffset(2026, 11, 10, 9, 0, 0, TimeSpan.Zero).AddSeconds(index),
            ChangedBy = random.Next(2) == 0 ? "payment-service" : $"user:{FirstNames[random.Next(FirstNames.Length)].ToLowerInvariant()}.{random.Next(1, 999)}",
            Reason = random.Next(3) == 0 ? "Payment confirmed by provider callback" : null,
            CorrelationKey = $"ORD-2026-{index:D7}",
        };
    }

    /// <summary>One order for message <paramref name="index"/>; the same index always gives the same order.</summary>
    public static OrderPlaced Create(int index, int lines = 10)
    {
        var random = new Random(index * 7919 + 17);
        T Pick<T>(T[] items) => items[random.Next(items.Length)];
        Guid NewGuid() { Span<byte> b = stackalloc byte[16]; random.NextBytes(b); return new Guid(b); }
        decimal Money(int min, int max) => Math.Round(random.Next(min * 100, max * 100) / 100m, 2);
        Address NewAddress(string name) => new()
        {
            Name = name,
            Street = $"{Pick(Streets)} {random.Next(1, 180)}. {random.Next(1, 9)}/{random.Next(1, 40)}",
            City = Pick(Cities),
            PostalCode = random.Next(1000, 9999).ToString(),
            CountryCode = Pick(Countries),
            Phone = $"+36 {random.Next(20, 70)} {random.Next(100, 999)} {random.Next(1000, 9999)}",
            Email = $"{name.Split(' ')[0].ToLowerInvariant()}.{random.Next(1, 999)}@example.com",
        };

        var name = $"{Pick(FirstNames)} {Pick(LastNames)}";
        var orderLines = new OrderLine[lines];
        for (var i = 0; i < lines; i++)
        {
            var quantity = random.Next(1, 5);
            var price = Money(3, 400);
            var discount = random.Next(4) == 0 ? random.Next(5, 30) : 0;
            var tax = 27m;
            var total = Math.Round(quantity * price * (1 - discount / 100m) * (1 + tax / 100m), 2);
            orderLines[i] = new OrderLine
            {
                LineId = NewGuid(),
                ProductId = NewGuid(),
                Sku = $"SKU-{random.Next(10000, 99999)}-{Pick(Colors)[..3].ToUpperInvariant()}-{Pick(Sizes)}",
                ProductName = $"{Pick(Adjectives)} {Pick(Products)}",
                Description = $"{Pick(Phrases)}, {Pick(Phrases)}. {Pick(Phrases)}; {Pick(Phrases)}.",
                Quantity = quantity,
                UnitPrice = price,
                DiscountPercent = discount,
                TaxRate = tax,
                LineTotal = total,
                Attributes = new() { ["color"] = Pick(Colors), ["size"] = Pick(Sizes), ["material"] = Pick(Materials) },
            };
        }

        var subtotal = orderLines.Sum(l => l.Quantity * l.UnitPrice);
        var grand = orderLines.Sum(l => l.LineTotal);
        var net = Math.Round(grand / 1.27m, 2);
        var shipping = Money(0, 15);
        return new OrderPlaced
        {
            OutboxMessageId = Guid.CreateVersion7(),
            OrderId = NewGuid(),
            CustomerId = NewGuid(),
            OrderNumber = $"ORD-2026-{index:D7}",
            PlacedAt = new DateTimeOffset(2026, 11, 10, 9, 0, 0, TimeSpan.Zero).AddSeconds(index),
            Currency = "EUR",
            Status = OrderStatus.Placed,
            ShippingAddress = NewAddress(name),
            BillingAddress = random.Next(3) == 0 ? NewAddress(name) : NewAddress($"{Pick(FirstNames)} {Pick(LastNames)}"),
            Lines = orderLines,
            Totals = new OrderTotals { Subtotal = subtotal, Discount = Math.Round(subtotal - net, 2), Tax = Math.Round(grand - net, 2), Shipping = shipping, Total = grand + shipping },
            CustomerNote = random.Next(3) == 0 ? null : Pick(Notes),
            Tags = Enumerable.Range(0, random.Next(1, 5)).Select(_ => Pick(TagPool)).Distinct().ToArray(),
            Metadata = new OrderMetadata
            {
                Channel = Pick(Channels),
                Source = random.Next(2) == 0 ? "organic" : "newsletter",
                SalesRepId = random.Next(4) == 0 ? NewGuid() : null,
                CampaignCode = random.Next(3) == 0 ? $"AUTUMN-{random.Next(10, 99)}" : null,
                UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0 Safari/537.36",
                IpAddress = $"10.{random.Next(256)}.{random.Next(256)}.{random.Next(256)}",
            },
        };
    }
}
