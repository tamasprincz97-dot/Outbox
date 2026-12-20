using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using ByteAether.Ulid;
using Ulid = ByteAether.Ulid.Ulid;

namespace Princz.Outbox;

/// <summary>
/// Creates and reads event ids. Every outbox id is time-ordered: a ULID (<see cref="New()"/>) or a UUIDv7
/// (<see cref="Guid.CreateVersion7()"/>). Both carry the Unix time in milliseconds in their first 48 bits, which are the first
/// 12 hex digits of the PostgreSQL uuid, so ids sort by creation time and rows land at the end of the primary-key index.
/// SQL reads the same time with <c>outbox.message_time(id)</c>.
/// </summary>
public static class OutboxMessageIds
{
    // Non-monotonic: ids made in the same millisecond need not sort among themselves, which saves the shared counter.
    private static readonly Ulid.GenerationOptions Options = new()
    {
        Monotonicity = Ulid.GenerationOptions.MonotonicityOptions.NonMonotonic,
        InitialRandomSource = new PseudoRandomProvider()
    };

    /// <summary>The oldest id time any writer accepts.</summary>
    public static readonly DateTimeOffset MinTimestamp = new(2020, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private const long MinUnixMilliseconds = 1_577_836_800_000; // MinTimestamp
    private const long UnixEpochMilliseconds = 62_135_596_800_000; // 1970-01-01 in milliseconds since 0001-01-01
    private const long MaxUnixMilliseconds = 253_402_300_799_999; // DateTimeOffset.MaxValue
    private const long MinUnixMillisecondsOfDateTime = -UnixEpochMilliseconds; // DateTimeOffset.MinValue

    // The timestamp occupies the first two GUID fields: a 32-bit field followed by a 16-bit field.
    private const int GuidSize = 16;
    private const int LowTimestampBits = 16;
    [InlineArray(GuidSize)]
    private struct GuidBytes
    {
#pragma warning disable S1144 // This field defines the inline array's element type.
        private byte _first;
#pragma warning restore S1144
    }

    /// <summary>A new ULID for the current time.</summary>
    public static Guid New() => Ulid.New(Options);

    /// <summary>A new ULID carrying <paramref name="timestamp"/> (millisecond precision), e.g. for seeding or tests.</summary>
    public static Guid New(DateTimeOffset timestamp) => Ulid.New(timestamp, Options);

    /// <summary>The time in <paramref name="id"/>'s first 48 bits. Allocation-free.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The bits encode a time after year 9999 (not a time-ordered id).</exception>
    public static DateTimeOffset GetTimestamp(Guid id) => DateTimeOffset.FromUnixTimeMilliseconds(GetUnixMilliseconds(id));

    /// <summary>The Unix time in milliseconds in <paramref name="id"/>'s first 48 bits. Allocation-free; never throws.</summary>
    [SkipLocalsInit]
    public static long GetUnixMilliseconds(Guid id)
    {
        // TryWriteBytes writes all 16 bytes before anything reads them, so zeroing the buffer first is wasted. SkipInit only
        // satisfies the compiler; the attribute is what stops the method's prologue from zeroing its locals.
        Unsafe.SkipInit(out GuidBytes buffer);
        Span<byte> bytes = buffer;
        id.TryWriteBytes(bytes);
        // The default GUID byte representation writes its first two fields in little-endian order.
        return ((long)BinaryPrimitives.ReadUInt32LittleEndian(bytes) << LowTimestampBits)
            | BinaryPrimitives.ReadUInt16LittleEndian(bytes[sizeof(uint)..]);
    }

    /// <summary>
    /// Rejects an id whose time is before max(<see cref="MinTimestamp"/>, <paramref name="now"/> - <paramref name="maxAge"/>) or
    /// after <paramref name="now"/> + <paramref name="maxClockSkew"/>. A random (v4) id fails this with probability above 99%.
    /// Every writer enforces this range before it stores a message; a storage of your own must do the same. Without a maximum
    /// age a unit of work keeps the upper bound of its last clock reading and calls this only for an id outside the range it
    /// knows, so after the clock steps backwards it still accepts ids up to the earlier bound.
    /// </summary>
    /// <exception cref="ArgumentException">The id's time is outside that range.</exception>
    public static void EnsureTimeOrdered(Guid id, DateTimeOffset now, TimeSpan maxClockSkew, TimeSpan? maxAge = null)
    {
        // On ticks rather than DateTimeOffset values: no range checks, and an absurd skew or age widens the range instead of throwing.
        var ms = GetUnixMilliseconds(id);
        var nowTicks = now.UtcTicks;
        var floor = MinUnixMilliseconds;
        if (maxAge is { } age) floor = Math.Max(floor, (nowTicks - age.Ticks) / TimeSpan.TicksPerMillisecond - UnixEpochMilliseconds);
        // A skew past long.MaxValue ticks would wrap; saturate it.
        var upperTicks = maxClockSkew.Ticks > long.MaxValue - nowTicks ? long.MaxValue : nowTicks + maxClockSkew.Ticks;
        var upper = upperTicks / TimeSpan.TicksPerMillisecond - UnixEpochMilliseconds;
        if (ms < floor || ms > upper)
            Throw(id, ms, floor, upper);

#pragma warning disable CA2208, S3928 // Every public writer takes the event as its "message" argument, and callers read that name.
        static void Throw(Guid id, long ms, long floor, long upper) => throw new ArgumentException(
            $"Outbox message id {id} carries the time {ms} ms since 1970, outside [{AsTime(floor):O}, {AsTime(upper):O}]. " +
            "Ids must be time-ordered: a ULID (OutboxMessageIds.New()) or a UUIDv7 (Guid.CreateVersion7()) made now.", "message");
#pragma warning restore CA2208, S3928
        static DateTimeOffset AsTime(long ms) => DateTimeOffset.FromUnixTimeMilliseconds(Math.Clamp(ms, MinUnixMillisecondsOfDateTime, MaxUnixMilliseconds));
    }
}
