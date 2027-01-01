using System.Buffers.Binary;

namespace Princz.Outbox.Test.TestUtils;

/// <summary>Counts what PostgreSQL clients send through a <see cref="PausableTcpProxy"/>, without TLS. 'P' is a Parse; 'S' is a Sync, one for each
/// round trip of the extended protocol; 'Q' is a simple query.</summary>
internal sealed class PostgresFrames
{
    private readonly long[] _counts = new long[256];

    public long this[char type] => Interlocked.Read(ref _counts[type]);

    public Connection ForConnection() => new(_counts);

    /// <summary>A message can begin and end anywhere in what one read returns.</summary>
    internal sealed class Connection(long[] counts)
    {
        private readonly byte[] _head = new byte[5];
        private int _have;
        private long _skip;
        // The messages before the log-in have no letter.
        private bool _starting = true;

        public void Read(ReadOnlySpan<byte> bytes)
        {
            while (bytes.Length > 0)
            {
                if (_skip > 0)
                {
                    var skipped = (int)Math.Min(_skip, bytes.Length);
                    _skip -= skipped;
                    bytes = bytes[skipped..];
                    continue;
                }
                var size = _starting ? 4 : 5;
                _head[_have++] = bytes[0];
                bytes = bytes[1..];
                if (_have < size) continue;
                _have = 0;
                var length = BinaryPrimitives.ReadInt32BigEndian(_head.AsSpan(size - 4));
                _skip = length - 4;
                if (!_starting) Interlocked.Increment(ref counts[_head[0]]);
                // The requests for TLS and GSS have 8 bytes, and the real one follows them.
                else _starting = length == 8;
            }
        }
    }
}
