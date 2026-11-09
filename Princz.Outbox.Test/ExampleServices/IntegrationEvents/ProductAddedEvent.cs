using Princz.Outbox.Outbox.Interface;
using MemoryPack;

namespace Princz.Outbox.Test.ExampleServices.IntegrationEvents
{
    // Wire contract: no required members, new members only at the end (see the README).
    [MemoryPackable]
    public sealed partial record ProductAddedEvent : OutboxEvent
    {
        public int Id { get; init; }

        public string Name { get; init; } = "";

        public DateTime CreationDate { get; init; }
    }
}
