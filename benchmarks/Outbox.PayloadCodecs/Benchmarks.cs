using System.Buffers;
using BenchmarkDotNet.Attributes;
using Outbox.Experiments.Shared;
using Princz.Outbox.Outbox.Interface;

namespace Outbox.PayloadCodecs;

public static class Bench
{
    /// <summary>Messages per invocation; distinct so no value is served from a cache.</summary>
    public const int Messages = 64;
    public static readonly string[] Events = ["Small", "Medium", "Large"];
}

public class SerializerBenchmarks
{
    public static IEnumerable<string> SerializerNames => Serializers.Names;
    public static IEnumerable<string> EventNames => Bench.Events;

    [ParamsSource(nameof(SerializerNames))] public string Serializer { get; set; } = "";
    [ParamsSource(nameof(EventNames))] public string Event { get; set; } = "";

    private readonly ArrayBufferWriter<byte> _writer = new(1 << 16);
    private PayloadSerializer _serializer = null!;
    private IOutboxEvent[] _events = [];
    private byte[][] _bytes = [];
    private bool _small;

    [GlobalSetup]
    public void Setup()
    {
        _events = Data.Events(Event, 0, Bench.Messages);
        _small = _events[0] is OrderStatusChanged;
        _serializer = Serializers.Create(Serializer);
        _bytes = _serializer.SerializeChecked(_events);
    }

    [Benchmark(OperationsPerInvoke = Bench.Messages)]
    public int Serialize()
    {
        var total = 0;
        foreach (var e in _events)
        {
            _writer.ResetWrittenCount();
            _serializer.Serialize(_writer, e);
            total += _writer.WrittenCount;
        }
        return total;
    }

    [Benchmark(OperationsPerInvoke = Bench.Messages)]
    public IOutboxEvent Deserialize()
    {
        IOutboxEvent last = null!;
        foreach (var b in _bytes) last = _serializer.Deserialize(b, _small);
        return last;
    }
}

public class CompressorBenchmarks
{
    public static IEnumerable<string> InputNames => [Serializers.MpStd, Serializers.MemPackUtf8];
    public static IEnumerable<string> CompressorNames => Compressors.Names;
    public static IEnumerable<string> EventNames => Bench.Events;

    [ParamsSource(nameof(InputNames))] public string Input { get; set; } = "";
    [ParamsSource(nameof(CompressorNames))] public string Compressor { get; set; } = "";
    [ParamsSource(nameof(EventNames))] public string Event { get; set; } = "";

    private readonly byte[] _buffer = new byte[1 << 17];
    private Compressor _compressor = null!;
    private byte[][] _raw = [];
    private byte[][] _compressed = [];

    [GlobalSetup]
    public void Setup()
    {
        _raw = Serializers.Create(Input).SerializeChecked(Data.Events(Event, 0, Bench.Messages));
        _compressor = Compressors.Create(Compressor, () => Compressors.TrainDictionary(Input, Event));
        _compressed = _compressor.CompressChecked(_raw, $"{Input}/{Event}");
    }

    [Benchmark(OperationsPerInvoke = Bench.Messages)]
    public int Compress()
    {
        var total = 0;
        foreach (var r in _raw) total += _compressor.Compress(r, _buffer);
        return total;
    }

    [Benchmark(OperationsPerInvoke = Bench.Messages)]
    public int Decompress()
    {
        var total = 0;
        foreach (var c in _compressed) total += _compressor.Decompress(c, _buffer);
        return total;
    }
}
