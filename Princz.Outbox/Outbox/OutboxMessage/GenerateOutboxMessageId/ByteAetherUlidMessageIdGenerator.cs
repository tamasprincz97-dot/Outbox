
using ByteAether.Ulid;
using System.Runtime.CompilerServices;
using static ByteAether.Ulid.Ulid;
using Ulid = ByteAether.Ulid.Ulid;

namespace Princz.Outbox.Outbox.OutboxMessage.GenerateOutboxMessageId
{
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
