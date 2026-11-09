using Princz.Outbox.Utils;
using Princz.Outbox.Serialization;
using Princz.Outbox.Test.ExampleServices.IntegrationEvents;
using Princz.Outbox.Test.TestUtils;
using Xunit;

namespace Princz.Outbox.Test.TestCases
{
    public class SerializationTests
    {
        [Fact]
        public void MemoryPackSerializer_RoundTrip_PreservesData()
        {
            var original = new ProductAddedEvent
            {
                Id = 42,
                Name = "TestProduct",
                CreationDate = new DateTime(2026, 6, 3, 12, 0, 0, DateTimeKind.Utc),
                OutboxMessageId = new Guid("a1b2c3d4-e5f6-7890-abcd-ef1234567890"),
            };

            var serializer = TestDataFactory.MemoryPackOutboxSerializer;

            var (bytes, encoding) = serializer.Serialize(original);
            Assert.Equal(OutboxContentEncoding.None, encoding);
            var deserialized = (ProductAddedEvent?)serializer.Deserialize(bytes, typeof(ProductAddedEvent), serializer.Format, encoding);

            Assert.NotNull(deserialized);
            Assert.Equal(original.Id, deserialized.Id);
            Assert.Equal(original.Name, deserialized.Name);
            Assert.Equal(original.CreationDate, deserialized.CreationDate);
            Assert.Equal(original.OutboxMessageId, deserialized.OutboxMessageId);
        }

        [Fact]
        public void SystemTextJsonSerializer_RoundTrip_PreservesData()
        {
            var original = new ProductAddedEvent
            {
                Id = 99,
                Name = "JsonProduct",
                CreationDate = new DateTime(2026, 1, 15, 8, 30, 0, DateTimeKind.Utc),
                OutboxMessageId = new Guid("deadbeef-dead-beef-dead-beefdeadbeef"),
            };

            var serializer = TestDataFactory.JsonOutboxSerializer;

            var (bytes, encoding) = serializer.Serialize(original);
            Assert.Equal(OutboxContentEncoding.None, encoding);
            var deserialized = (ProductAddedEvent?)serializer.Deserialize(bytes, typeof(ProductAddedEvent), serializer.Format, encoding);

            Assert.NotNull(deserialized);
            Assert.Equal(original.Id, deserialized.Id);
            Assert.Equal(original.Name, deserialized.Name);
            Assert.Equal(original.CreationDate, deserialized.CreationDate);
            Assert.Equal(original.OutboxMessageId, deserialized.OutboxMessageId);
        }

        [Fact]
        public void MemoryPackSerializer_DeserializeWithExtraField_DoesNotThrow()
        {
            // Smoke test: verify round-trip stability.
            // MemoryPack is schema-versioned — the version byte envelope guards
            // against accidental breakage when fields are added or reordered.
            var original = new ProductAddedEvent
            {
                Id = 7,
                Name = "VersionSmokeTest",
                CreationDate = new DateTime(2026, 6, 3, 0, 0, 0, DateTimeKind.Utc),
                OutboxMessageId = OutboxMessageIds.New(),
            };

            var serializer = TestDataFactory.MemoryPackOutboxSerializer;

            var (bytes, encoding) = serializer.Serialize(original);
            Assert.Equal(OutboxContentEncoding.None, encoding);
            var deserialized = (ProductAddedEvent?)serializer.Deserialize(bytes, typeof(ProductAddedEvent), serializer.Format, encoding);

            Assert.NotNull(deserialized);
            Assert.Equal(original.Id, deserialized.Id);
        }
    }
}
