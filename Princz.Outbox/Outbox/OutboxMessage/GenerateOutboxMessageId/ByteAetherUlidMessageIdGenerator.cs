
using ByteAether.Ulid;
using System.Runtime.CompilerServices;
using static ByteAether.Ulid.Ulid;
using Ulid = ByteAether.Ulid.Ulid;

namespace Princz.Outbox.Outbox.OutboxMessage.GenerateOutboxMessageId
{
    [Obsolete("Row ids are the event's OutboxMessageId, so the library no longer generates ids. Create them with Guid.CreateVersion7(). Removed in 2.0.")]
    public sealed class ByteAetherUlidMessageIdGenerator : IOutboxMessageIdGenerator
    {
        private static readonly GenerationOptions _generationOptions = new()
        {
            Monotonicity = GenerationOptions.MonotonicityOptions.NonMonotonic,
            InitialRandomSource = new PseudoRandomProvider()
        };

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Guid GenerateNewMessageId()
        {
            return Ulid.New(_generationOptions);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Guid GenerateNewMessageId(DateTimeOffset idTimestamp)
        {
            return Ulid.New(idTimestamp, _generationOptions);
        }
    }
}
