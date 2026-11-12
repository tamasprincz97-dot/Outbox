using System.Globalization;
using BenchmarkDotNet.Attributes;
using Princz.Outbox.Outbox.BackgroundService;

namespace Princz.Outbox.Benchmark.Outbox;

/// <summary>
/// The time limits of one batch (read, publish, save). <see cref="FreshSources"/> is what the dispatcher did until
/// 2026-11-12: three sources per batch, two of them linked to the host token. <see cref="ReusedLimit"/> is what it does now.
/// Both run with a host token that can be canceled, as a worker's is.
/// </summary>
[MemoryDiagnoser]
public class BatchTimeLimitBenchmark
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan Grace = TimeSpan.FromSeconds(5);
    private readonly CancellationTokenSource _host = new();
    private readonly OutboxPhaseDeadline _deadline = new();

    [Benchmark(Baseline = true)]
    public bool FreshSources()
    {
        var ct = _host.Token;
        bool canceled;
        using (var read = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            read.CancelAfter(Limit);
            canceled = read.Token.IsCancellationRequested;
        }
        using var publish = CancellationTokenSource.CreateLinkedTokenSource(ct);
        publish.CancelAfter(Limit);
        canceled |= publish.Token.IsCancellationRequested;
        using var save = new CancellationTokenSource(Limit);
        using var hostStop = ct.Register(static state => ((CancellationTokenSource)state!).CancelAfter(Grace), save);
        return canceled | save.Token.IsCancellationRequested;
    }

    [Benchmark]
    public bool ReusedLimit()
    {
        var ct = _host.Token;
        var canceled = _deadline.Start(Limit, ct).IsCancellationRequested;
        _deadline.Stop();
        canceled |= _deadline.Start(Limit, ct).IsCancellationRequested;
        _deadline.Stop();
        canceled |= _deadline.Start(Limit, ct, Grace).IsCancellationRequested;
        _deadline.Stop();
        return canceled;
    }
}

/// <summary>
/// The AMQP type property of a message. The runtime keeps the strings of 0 to 299, so a small type id never allocated;
/// a larger one allocated a string per message until the publisher cached it per type id.
/// </summary>
[MemoryDiagnoser]
public class AmqpTypeNameBenchmark
{
    [Params(1, 9102)]
    public int TypeId { get; set; }

    [Benchmark(Baseline = true)]
    public string StringPerMessage() => TypeId.ToString(CultureInfo.InvariantCulture);

    [Benchmark]
    public string CachedPerTypeId() => RabbitMqOutboxPublisher.TypeName(TypeId);
}
