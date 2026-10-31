using BenchmarkDotNet.Attributes;
using MassTransit;

namespace Princz.Outbox.Benchmark.Utils
{
    [MemoryDiagnoser]
    [GcServer(true)]
    [HideColumns("Job", "StdDev", "RatioSD")]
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

        [Benchmark]
        public Guid NewIdGuid()
        {
            return MassTransit.NewId.NextGuid();
        }

        [Benchmark]
        public NewId NewId()
        {
            return MassTransit.NewId.Next();
        }
    }
}
