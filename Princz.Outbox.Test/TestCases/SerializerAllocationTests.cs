using System.Text.Json;
using Princz.Outbox.Serialization.MessagePack;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

/// <summary>
/// The array overloads feed the EF writers (the unit of work and the interceptor), whose column is a byte[]: a warm call
/// allocates that array and nothing else, for every built-in serializer.
/// </summary>
public sealed class SerializerAllocationTests
{
    private const int Calls = 100;

    public static TheoryData<string> Serializers => new([.. PayloadFormatTests.All.Select(format => format.Name), "Json", "MessagePack+Lz4"]);

    /// <summary>Flat on purpose: System.Text.Json allocates its own write stack (312 B) per call for a collection member.</summary>
    public sealed record FlatEvent(Guid OutboxMessageId, string Text, int Count, decimal Total, DateTimeOffset At) : IOutboxEvent;

    // The absolute bound holds for optimized code only.
#if DEBUG
    [Theory(Skip = "Allocation bound is measured on Release builds only.")]
#else
    [Theory]
#endif
    [MemberData(nameof(Serializers))]
    public void ArrayOverloads_AllocateOnlyTheRow(string name)
    {
        switch (name)
        {
            case "Json":
                AssertOnlyTheRow(name, new SystemTextJsonOutboxSerializer(new JsonSerializerOptions(JsonSerializerDefaults.Web)),
                    new FlatEvent(OutboxMessageIds.New(), new string('x', 300), 7, 12.34m, DateTimeOffset.UnixEpoch));
                break;
            case "MessagePack+Lz4":
                // A threshold of 0 compresses every row, so the LZ4 path is the one measured.
                AssertOnlyTheRow(name, new MessagePackOutboxSerializer(useLz4: true, lz4MinBytes: 0), PayloadFormats.Order(7));
                break;
            default:
                AssertOnlyTheRow(name, PayloadFormats.Create(name), PayloadFormats.Order(7));
                break;
        }
    }

    private static void AssertOnlyTheRow<T>(string name, IOutboxSerializer serializer, T message) where T : class
    {
        foreach (var byRuntimeType in new[] { false, true })
        {
            var length = 0;
            for (var i = 0; i < 20; i++) length = Serialize(serializer, message, byRuntimeType).Length;
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < Calls; i++) length = Serialize(serializer, message, byRuntimeType).Length;
            var perCall = (GC.GetAllocatedBytesForCurrentThread() - before) / (double)Calls;

            // A byte[] is a 24 B header plus its length rounded up to 8; the smallest other object is 24 B.
            var row = 24 + ((length + 7) & ~7);
            Assert.True(perCall >= row && perCall < row + 24,
                $"{name} ({(byRuntimeType ? "object, Type" : "T")}) allocated {perCall:F1} B per call for a {length} B row ({row} B).");
        }
    }

    private static byte[] Serialize<T>(IOutboxSerializer serializer, T message, bool byRuntimeType) where T : class =>
        byRuntimeType ? serializer.Serialize(message, typeof(T)).Content : serializer.Serialize(message).Content;
}
