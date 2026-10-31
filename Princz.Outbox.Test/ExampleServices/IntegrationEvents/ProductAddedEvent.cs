using Princz.Outbox.Outbox.Interface;
using MemoryPack;

namespace Princz.Outbox.Test.ExampleServices.IntegrationEvents
{
    [MemoryPackable]
    public sealed partial record ProductAddedEvent : IOutboxEvent
    {
        public int Id { get; init; }

        public required string Name { get; init; }

        public required DateTime CreationDate { get; init; }

        public Guid OutboxMessageId { get; init; }
    }
}
