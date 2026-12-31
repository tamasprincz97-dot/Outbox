// Prototype: receive and acknowledge over AMQP 0.9.1 without RabbitMQ.Client. No heartbeat, TLS, reconnect or channel errors.
using System.Buffers.Binary; using System.Buffers.Text; using System.Net.Sockets; using System.Text;
namespace Hot;
public delegate void OnDelivery(ulong tag, bool redelivered, Guid id, ReadOnlySpan<byte> type, ReadOnlySpan<byte> body);
public sealed class Raw(OnDelivery deliver)
{
    readonly Socket _s = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true }; byte[] _in = new byte[1 << 20]; int _from, _to; Task _loop = Task.CompletedTask; volatile bool _stopping;
    readonly Lock _lock = new(); byte[] _pending = new byte[1 << 16], _sending = new byte[1 << 16]; int _count; bool _busy;
    ulong _tag; bool _redelivered; long _size; Guid _id; readonly byte[] _type = new byte[256]; int _typeLength; byte[] _body = new byte[1 << 16]; int _have;
    sealed class W { public readonly MemoryStream M = new(); public W U8(int v) { M.WriteByte((byte)v); return this; } public W U16(int v) => U8(v >> 8).U8(v); public W U32(uint v) => U16((int)(v >> 16)).U16((int)(v & 0xffff)); public W Short(string s) { U8(s.Length); M.Write(Encoding.UTF8.GetBytes(s)); return this; } public W Long(byte[] b) { U32((uint)b.Length); M.Write(b); return this; } }
    async Task Method(int channel, int cls, int method, Action<W> args) { var w = new W().U16(cls).U16(method); args(w); var p = w.M.ToArray(); var f = new W().U8(1).U16(channel).U32((uint)p.Length); f.M.Write(p); f.U8(0xCE); await _s.SendAsync(f.M.ToArray()); }
    async Task Expect(int cls, int method) { while (!TryFrame(out var type, out var payload, out _) || type != 1 || BinaryPrimitives.ReadUInt16BigEndian(_in.AsSpan(payload)) != cls || BinaryPrimitives.ReadUInt16BigEndian(_in.AsSpan(payload + 2)) != method) if (!_partial) continue; else await Fill(); }
    bool _partial;
    async ValueTask Fill() { if (_from > 0) { _in.AsSpan(_from, _to - _from).CopyTo(_in); _to -= _from; _from = 0; } var n = await _s.ReceiveAsync(_in.AsMemory(_to)); if (n == 0) throw new IOException("closed"); _to += n; }
    bool TryFrame(out int type, out int payload, out int length)
    {
        type = payload = length = 0; _partial = true; if (_to - _from < 7) return false; length = (int)BinaryPrimitives.ReadUInt32BigEndian(_in.AsSpan(_from + 3)); if (_to - _from < 8 + length) return false;
        type = _in[_from]; payload = _from + 7; _from += 8 + length; _partial = false; return true;
    }
    public async Task StartAsync(int port, string queue, int prefetch)
    {
        await _s.ConnectAsync("127.0.0.1", port); await _s.SendAsync("AMQP\0\0\x09\x01"u8.ToArray()); await Expect(10, 10);
        await Method(0, 10, 11, w => w.U32(0).Short("PLAIN").Long("\0guest\0guest"u8.ToArray()).Short("en_US")); await Expect(10, 30);
        await Method(0, 10, 31, w => w.U16(16).U32(131072).U16(0)); await Method(0, 10, 40, w => w.Short("/").Short("").U8(0)); await Expect(10, 41);
        await Method(1, 20, 10, w => w.Short("")); await Expect(20, 11); await Method(1, 60, 10, w => w.U32(0).U16(prefetch).U8(0)); await Expect(60, 11);
        await Method(1, 60, 20, w => w.U16(0).Short(queue).Short("c").U8(0).U32(0)); _loop = Task.Run(ReadAsync);
    }
    async Task ReadAsync() { try { while (true) { while (TryFrame(out var type, out var at, out var length)) Frame(type, _in.AsSpan(at, length)); await Fill(); } } catch (Exception) when (_stopping) { } }
    static ReadOnlySpan<byte> Short(ref ReadOnlySpan<byte> s) { var r = s.Slice(1, s[0]); s = s[(1 + s[0])..]; return r; }
    void Frame(int type, ReadOnlySpan<byte> p)
    {
        if (type == 1) { if (p[1] != 60 || p[3] != 60) return; p = p[4..]; Short(ref p); _tag = BinaryPrimitives.ReadUInt64BigEndian(p); _redelivered = p[8] != 0; _have = 0; }
        else if (type == 2)
        {
            _size = (long)BinaryPrimitives.ReadUInt64BigEndian(p[4..]); var flags = BinaryPrimitives.ReadUInt16BigEndian(p[12..]); p = p[14..]; _id = default; _typeLength = 0;
            if ((flags & 1 << 15) != 0) Short(ref p); if ((flags & 1 << 14) != 0) Short(ref p); if ((flags & 1 << 13) != 0) p = p[(4 + (int)BinaryPrimitives.ReadUInt32BigEndian(p))..]; if ((flags & 1 << 12) != 0) p = p[1..]; if ((flags & 1 << 11) != 0) p = p[1..];
            if ((flags & 1 << 10) != 0) Short(ref p); if ((flags & 1 << 9) != 0) Short(ref p); if ((flags & 1 << 8) != 0) Short(ref p); if ((flags & 1 << 7) != 0) Utf8Parser.TryParse(Short(ref p), out _id, out int _); if ((flags & 1 << 6) != 0) p = p[8..]; if ((flags & 1 << 5) != 0) { var t = Short(ref p); t.CopyTo(_type); _typeLength = t.Length; }
        }
        else if (type == 3)
        {
            if (_have == 0 && p.Length == _size) { deliver(_tag, _redelivered, _id, _type.AsSpan(0, _typeLength), p); return; }
            if (_body.Length < _size) _body = new byte[_size]; p.CopyTo(_body.AsSpan(_have)); _have += p.Length; if (_have == _size) deliver(_tag, _redelivered, _id, _type.AsSpan(0, _typeLength), _body.AsSpan(0, _have));
        }
    }
    /// Adds an acknowledgement; Flush sends everything that waits in one write. Whoever finds no sender becomes the sender.
    public void Ack(ulong tag)
    {
        lock (_lock)
        {
            if (_pending.Length < _count + 21) Array.Resize(ref _pending, _pending.Length * 2); var b = _pending.AsSpan(_count, 21); b[0] = 1; BinaryPrimitives.WriteUInt16BigEndian(b[1..], 1); BinaryPrimitives.WriteUInt32BigEndian(b[3..], 13); BinaryPrimitives.WriteUInt16BigEndian(b[7..], 60); BinaryPrimitives.WriteUInt16BigEndian(b[9..], 80); BinaryPrimitives.WriteUInt64BigEndian(b[11..], tag); b[19] = 0; b[20] = 0xCE; _count += 21;
        }
    }
    public async ValueTask FlushAsync()
    {
        lock (_lock) { if (_busy) return; _busy = true; }
        while (true) { int n; lock (_lock) { if (_count == 0) { _busy = false; return; } (_pending, _sending) = (_sending, _pending); n = _count; _count = 0; } var sent = 0; while (sent < n) sent += await _s.SendAsync(_sending.AsMemory(sent, n - sent)); }
    }
    public async Task StopAsync() { await FlushAsync(); await Task.Delay(100); _stopping = true; _s.Dispose(); await _loop; }
}
