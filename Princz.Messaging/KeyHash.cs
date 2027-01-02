using System.Buffers.Binary;

namespace Princz.Messaging;

/// <summary>What stands for the key of a message: 32-bit FNV-1a over the schema, a zero unit and the key. It allocates nothing.</summary>
/// <remarks>It may never change. PostgreSQL locks this number for all instances, and two releases with different ones would not wait for each
/// other. The hash code of a string is no use for that: each process has its own.</remarks>
internal static class KeyHash
{
    private const uint OffsetBasis = 2166136261u;
    private const uint Prime = 16777619u;

    /// <summary>The part that is the same for every key of a host.</summary>
    internal static uint Seed(string schema) => Append(Append(OffsetBasis, schema), "\0");

    internal static int Of(uint seed, Guid key)
    {
        Span<byte> bytes = stackalloc byte[16];
        key.TryWriteBytes(bytes, bigEndian: true, out _);
        return unchecked((int)Append(seed, bytes));
    }

    internal static int Of(uint seed, int key)
    {
        Span<byte> bytes = stackalloc byte[sizeof(int)];
        BinaryPrimitives.WriteInt32BigEndian(bytes, key);
        return unchecked((int)Append(seed, bytes));
    }

    internal static int Of(uint seed, long key)
    {
        Span<byte> bytes = stackalloc byte[sizeof(long)];
        BinaryPrimitives.WriteInt64BigEndian(bytes, key);
        return unchecked((int)Append(seed, bytes));
    }

    internal static int Of(uint seed, string key) => unchecked((int)Append(seed, key));

    private static uint Append(uint hash, ReadOnlySpan<byte> bytes)
    {
        foreach (var value in bytes) hash = unchecked((hash ^ value) * Prime);
        return hash;
    }

    // The low byte of each unit first.
    private static uint Append(uint hash, string text)
    {
        foreach (var unit in text)
        {
            hash = unchecked((hash ^ (byte)unit) * Prime);
            hash = unchecked((hash ^ (uint)(unit >> 8)) * Prime);
        }
        return hash;
    }
}
