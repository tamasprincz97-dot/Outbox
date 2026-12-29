using MassTransit;

namespace Interop.Contracts;

/// <summary>Marker of every event here. MassTransit lists it among the message types but declares no exchange for it.</summary>
[ExcludeFromTopology]
public interface IIntegrationEvent
{
    Guid CorrelationId { get; }
}

/// <summary>What a consumer of the interface reads.</summary>
public interface IOrderPlaced : IIntegrationEvent
{
    Guid OrderId { get; }
    string Number { get; }
    decimal Total { get; }
}

public enum OrderStatus { Placed = 1, Paid = 2 }

public interface IAddress
{
    string City { get; }
}

/// <summary>Has a member that <see cref="IAddress"/> does not have.</summary>
public sealed class Address : IAddress
{
    public string City { get; init; } = "";
    public string Street { get; init; } = "";
}

public interface IOrderLine
{
    string Sku { get; }
}

/// <summary>Has members that <see cref="IOrderLine"/> does not have.</summary>
public sealed class OrderLine : IOrderLine
{
    public string Sku { get; init; } = "";
    public int Quantity { get; init; }
    public decimal Price { get; init; }
}

public sealed class Customer
{
    public string Name { get; init; } = "";
    public int? LoyaltyLevel { get; init; }
}

/// <summary>One message with the common property types. <see cref="Number"/> names the case that sent it.</summary>
public sealed class OrderPlaced : IOrderPlaced
{
    public Guid CorrelationId { get; init; }
    public Guid OrderId { get; init; }
    public string Number { get; init; } = "";
    public decimal Total { get; init; }
    public int Count { get; init; }
    public long Sequence { get; init; }
    public double Weight { get; init; }
    public float Ratio { get; init; }
    public bool Express { get; init; }
    public int? Coupon { get; init; }
    public int? Priority { get; init; }
    public OrderStatus Status { get; init; }
    public DateTime PlacedAt { get; init; }
    public DateTimeOffset PromisedAt { get; init; }
    public DateOnly DeliveryDate { get; init; }
    public TimeSpan Window { get; init; }
    public string[] Tags { get; init; } = [];
    public Dictionary<string, decimal> Taxes { get; init; } = [];
    public Customer Customer { get; init; } = new();
    public IAddress ShippingAddress { get; init; } = new Address();
    public IReadOnlyList<IOrderLine> Lines { get; init; } = [];
}
