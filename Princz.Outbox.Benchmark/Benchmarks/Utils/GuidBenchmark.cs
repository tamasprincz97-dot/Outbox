using BenchmarkDotNet.Attributes;
using MassTransit;

namespace Princz.Outbox.Benchmark.Utils;

[MemoryDiagnoser]
[GcServer(true)]
[HideColumns("Job", "RatioSD")]
public class GuidBenchmark
{

    [Benchmark]
    public Guid CysharpUlidGuid()
    {
        return Ulid.NewUlid().ToGuid();
    }

    [Benchmark]
    public Ulid CysharpUlid()
    {
        return Ulid.NewUlid();
    }

    [Benchmark]
    public Guid MicrosoftGuid()
    {
        return Guid.NewGuid();
    }

    [Benchmark]
    public Guid MicrosoftGuidVersion7()
    {
        return Guid.CreateVersion7();
    }

    [Benchmark]
    public ByteAether.Ulid.Ulid ByteAetherUlid()
    {
        return ByteAether.Ulid.Ulid.New();
    }

    [Benchmark]
    public Guid ByteAetherUlidGuid()
    {
        return ByteAether.Ulid.Ulid.New();
    }

    // The generator the library ships (ByteAether, non-monotonic).
    [Benchmark]
    public Guid Shipped() => OutboxMessageIds.New();

    [Benchmark]
    public Guid NewIdGuid()
    {
        return MassTransit.NewId.NextGuid();
    }

    // Void with a field, so BenchmarkDotNet's generated project never names the NewId type: a project that also gets the
    // NewId package (WolverineFx brings it) has two copies of it (CS0433).
    private MassTransit.NewId _newId;

    [Benchmark]
    public void NewId()
    {
        _newId = MassTransit.NewId.Next();
    }
}
