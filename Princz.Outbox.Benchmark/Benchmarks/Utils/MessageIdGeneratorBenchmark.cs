using BenchmarkDotNet.Attributes;
using Princz.Outbox.Outbox.OutboxMessage.GenerateOutboxMessageId;

namespace Princz.Outbox.Benchmark.Utils
{
    /// <summary>
    /// The registered generator (Cysharp) against the unregistered ByteAether one, through the same interface the writers use.
    /// The writers always pass a timestamp, so that overload is the one that matters.
    /// </summary>
    [MemoryDiagnoser]
    [HideColumns("Job", "RatioSD")]
    public class MessageIdGeneratorBenchmark
    {
        private readonly IOutboxMessageIdGenerator _cysharp = new CysharpUlidMessageIdGenerator();
        private readonly IOutboxMessageIdGenerator _byteAether = new ByteAetherUlidMessageIdGenerator();
        private readonly DateTimeOffset _now = DateTimeOffset.UtcNow;

        [Benchmark(Baseline = true)]
        public Guid CysharpWithTimestamp() => _cysharp.GenerateNewMessageId(_now);

        [Benchmark]
        public Guid ByteAetherWithTimestamp() => _byteAether.GenerateNewMessageId(_now);

        [Benchmark]
        public Guid CysharpNow() => _cysharp.GenerateNewMessageId();

        [Benchmark]
        public Guid ByteAetherNow() => _byteAether.GenerateNewMessageId();
    }
}
