using Princz.Outbox; namespace Contracts;
public sealed record OrderPlaced(Guid OutboxMessageId, long OrderId, string Note) : IOutboxEvent; public sealed record ShipmentRequested(long OrderId);
