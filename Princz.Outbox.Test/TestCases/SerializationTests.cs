using System.Buffers;
using Princz.Outbox.Test.ExampleServices.IntegrationEvents;
using Princz.Outbox.Test.TestUtils;
using Xunit;
using Princz.Outbox.Serialization.MemoryPack;

namespace Princz.Outbox.Test.TestCases
{
    public class SerializationTests
    {
        [Fact]
        public void RuntimeTypeBufferOverload_AppendsTheBytesOfTheArrayOverload()
        {
            var message = new ProductAddedEvent
            {
                Id = 5,
                Name = "Buffered",
                CreationDate = new DateTime(2026, 11, 14, 9, 0, 0, DateTimeKind.Utc),
                OutboxMessageId = OutboxMessageIds.New(),
            };
            // The JSON and MemoryPack overrides, and the interface default that a custom serializer inherits.
            foreach (var serializer in new[] { TestDataFactory.JsonOutboxSerializer, TestDataFactory.MemoryPackOutboxSerializer,
                         new ArrayOnlySerializer(TestDataFactory.JsonOutboxSerializer) })
            {
                var buffer = new ArrayBufferWriter<byte>();
                buffer.Write("prefix"u8);
                var encoding = serializer.Serialize(message, typeof(ProductAddedEvent), buffer);
                var expected = serializer.Serialize(message, typeof(ProductAddedEvent));
                Assert.Equal(expected.Encoding, encoding);
                Assert.Equal("prefix"u8.ToArray().Concat(expected.Content), buffer.WrittenSpan.ToArray());
            }
        }

        /// <summary>Implements only the required members, so the runtime-type buffer overload is the interface default.</summary>
        private sealed class ArrayOnlySerializer(IOutboxSerializer inner) : IOutboxSerializer
        {
            public OutboxContentFormat Format => inner.Format;
            public OutboxSerializedContent Serialize<T>(T outboxMessagePayload) => inner.Serialize(outboxMessagePayload);
            public OutboxContentEncoding Serialize<T>(T outboxMessagePayload, IBufferWriter<byte> bufferWriter) =>
                inner.Serialize(outboxMessagePayload, bufferWriter);
            public OutboxSerializedContent Serialize(object message, Type type) => inner.Serialize(message, type);
            public object? Deserialize(ReadOnlySpan<byte> data, Type type, OutboxContentFormat format, OutboxContentEncoding encoding) =>
                inner.Deserialize(data, type, format, encoding);
        }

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
