using System.Collections.Immutable;
using System.Globalization;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Diagnosers;
using BenchmarkDotNet.Exporters.Json;
using BenchmarkDotNet.Order;
using BenchmarkDotNet.Running;

namespace Princz.Outbox.Benchmark.Micro;

/// <summary>
/// Base of the micro-optimization A/B benchmarks (the items are <c>ITEMS</c> in benchmarks/Outbox.Micro/micro.py; the audit
/// of 2026-11-16 that first listed them was removed). One class is one item: its name starts with the item's id (M02, N01),
/// its <c>Control</c> method is the code before the change and every other benchmark method is a candidate, except a
/// second control <c>Control&lt;Suffix&gt;</c>, against which the candidates named <c>…&lt;Suffix&gt;</c> are judged.
/// benchmarks/Outbox.Micro/micro.py pairs them and writes the verdicts.
/// </summary>
/// <remarks>
/// <see cref="Round"/> repeats every case OUTBOX_MICRO_ROUNDS times (default 1). BenchmarkDotNet runs the cases of one
/// parameter set next to each other, each in its own process, so a round measures control and candidates within seconds of
/// each other and cancels drift of the host that is slower than a round. It does not cancel the process itself: each case
/// is its own process, and a process can land in its own speed mode (code layout, tiering) that the other arms of the round
/// do not share. The report judges the per-round ratio, as gates.py does, and flags arms whose rounds disagree.
/// Most cases loop over <see cref="Rows"/> elements, so one operation is one batch and takes microseconds, not a nanosecond.
/// An arm named <c>ControlAgain</c> runs the same code as <c>Control</c>: micro.py reads it as an A/A calibration of the
/// host, not as a candidate.
/// </remarks>
[Config(typeof(MicroConfig))]
public abstract class MicroBenchmark
{
    /// <summary>
    /// The large-batch case, and the size the audit's memory figures use. The dispatcher's default BatchSize is 100 and its
    /// MaxBatchSize 1000, so a layout item whose decision may depend on the size needs a <c>Count</c> parameter of 100 and
    /// 1024 to show that its ratio holds at the default.
    /// </summary>
    protected const int Rows = 1024;

    /// <summary>
    /// How often a case of a few nanoseconds repeats its body in one invocation, with <c>OperationsPerInvoke</c> set to it,
    /// so one invocation takes microseconds while the reported time stays per operation.
    /// </summary>
    protected const int Repeats = 64;

    public static IEnumerable<int> Rounds =>
        Enumerable.Range(1, int.Parse(Environment.GetEnvironmentVariable("OUTBOX_MICRO_ROUNDS") ?? "1", CultureInfo.InvariantCulture));

    [ParamsSource(nameof(Rounds))]
    public int Round { get; set; }

    /// <summary>Time-ordered ids from one seed, so every process measures the same input.</summary>
    protected static Guid[] Ids(int count, int seed = 17893)
    {
        var random = new Random(seed);
        var start = new DateTimeOffset(2026, 11, 16, 0, 0, 0, TimeSpan.Zero);
        var ids = new Guid[count];
        Span<byte> bytes = stackalloc byte[16];
        for (var i = 0; i < count; i++)
        {
            random.NextBytes(bytes);
            // A UUIDv7 shape: 48 bits of time in the uuid's first six bytes, the rest random.
            var ms = start.ToUnixTimeMilliseconds() + i;
            ids[i] = new Guid((int)(ms >> 16), (short)ms, (short)(0x7000 | (bytes[0] << 4 & 0x0FFF)), bytes[8..].ToArray());
        }
        return ids;
    }

    /// <summary>Stored messages with ids from <see cref="Ids"/> and random payloads, every third one already retried.</summary>
    protected static OutboxStoredMessage[] Messages(int count, int payloadBytes = 64)
    {
        var ids = Ids(count);
        var random = new Random(71);
        var messages = new OutboxStoredMessage[count];
        for (var i = 0; i < count; i++)
        {
            var body = new byte[payloadBytes];
            random.NextBytes(body);
            messages[i] = new OutboxStoredMessage(ids[i], 1 + i % 8, body, i % 3, OutboxContentFormat.Raw, OutboxContentEncoding.None);
        }
        return messages;
    }

    private sealed class MicroConfig : ManualConfig
    {
        public MicroConfig()
        {
            AddDiagnoser(MemoryDiagnoser.Default);
            AddExporter(JsonExporter.Full);
            Orderer = new TurningOrderer();
        }
    }

    /// <summary>Turns the order of the arms with the round, so neither arm is always the one measured first.</summary>
    private sealed class TurningOrderer : DefaultOrderer
    {
        public override IEnumerable<BenchmarkCase> GetExecutionOrder(ImmutableArray<BenchmarkCase> benchmarksCase,
            IEnumerable<BenchmarkLogicalGroupRule>? order = null)
        {
            foreach (var set in base.GetExecutionOrder(benchmarksCase, order).GroupBy(c => c.Parameters.DisplayInfo))
            {
                var round = set.First().Parameters.Items.FirstOrDefault(p => p.Name == nameof(Round))?.Value as int? ?? 1;
                foreach (var benchmark in round % 2 == 1 ? set : set.Reverse()) yield return benchmark;
            }
        }
    }
}
