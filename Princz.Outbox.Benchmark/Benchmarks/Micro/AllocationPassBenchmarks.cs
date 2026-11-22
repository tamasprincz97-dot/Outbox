using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Threading.Tasks.Sources;
using BenchmarkDotNet.Attributes;
using ValueTaskSupplement;

namespace Princz.Outbox.Benchmark.Micro;

/// <summary>
/// N23: how WolverineOutboxPublisher waits for a pending send with a cancelable token. Control is the code before commit
/// 8c20985 (<c>send.AsTask().WaitAsync(ct)</c>); <c>WhenAny</c> is that commit's ValueTaskSupplement design, copied here;
/// <c>NoToken</c> awaits the send directly, the floor every arm pays. Wolverine 6.59.1 returns an <c>async ValueTask</c> from
/// the default builder, so the pending send is Task-backed, as here. One operation is <see cref="MicroBenchmark.Repeats"/>
/// sends; each send completes after the wait has started, as a publisher confirm does. The token is never canceled.
/// </summary>
public class N23_WolverineSendWait : MicroBenchmark
{
    private readonly CancellationTokenSource _cts = new();

    [Benchmark(Baseline = true, OperationsPerInvoke = Repeats)]
    public async Task Control()
    {
        for (var i = 0; i < Repeats; i++)
        {
            var send = new TaskCompletionSource();
            var wait = new ValueTask(send.Task).AsTask().WaitAsync(_cts.Token);
            send.SetResult();
            await wait;
        }
    }

    [Benchmark(OperationsPerInvoke = Repeats)]
    public async Task WhenAny()
    {
        for (var i = 0; i < Repeats; i++)
        {
            var send = new TaskCompletionSource();
            var wait = WhenAnyWait.WaitForSendAsync(new ValueTask(send.Task), _cts.Token);
            send.SetResult();
            await wait;
        }
    }

    [Benchmark(OperationsPerInvoke = Repeats)]
    public async Task NoToken()
    {
        for (var i = 0; i < Repeats; i++)
        {
            var send = new TaskCompletionSource();
            var wait = new ValueTask(send.Task);
            send.SetResult();
            await wait;
        }
    }

    /// <summary>The wait of commit 8c20985, as it was in WolverineOutboxPublisher.</summary>
    private static class WhenAnyWait
    {
        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
        internal static async ValueTask WaitForSendAsync(ValueTask send, CancellationToken ct)
        {
            var cancellation = new CancellationSignal();
            var registration = ct.UnsafeRegister(static state => ((CancellationSignal)state!).Complete(), cancellation);
            try
            {
                var (winner, failure, _) = await ValueTaskEx.WhenAny(ObserveSendAsync(send), cancellation.WaitAsync());
                if (winner == 1) ct.ThrowIfCancellationRequested();
                if (failure is not null) ExceptionDispatchInfo.Throw(failure);
            }
            finally
            {
                registration.Unregister();
            }
        }

        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
        private static async ValueTask<Exception?> ObserveSendAsync(ValueTask send)
        {
            try
            {
                await send;
                return null;
            }
            catch (Exception ex)
            {
                return ex;
            }
        }

        private sealed class CancellationSignal : IValueTaskSource<bool>
        {
            private ManualResetValueTaskSourceCore<bool> _core;

            internal ValueTask<bool> WaitAsync() => new(this, _core.Version);
            internal void Complete() => _core.SetResult(true);
            bool IValueTaskSource<bool>.GetResult(short token) => _core.GetResult(token);
            ValueTaskSourceStatus IValueTaskSource<bool>.GetStatus(short token) => _core.GetStatus(token);
            void IValueTaskSource<bool>.OnCompleted(Action<object?> continuation, object? state, short token,
                ValueTaskSourceOnCompletedFlags flags) => _core.OnCompleted(continuation, state, token, ValueTaskSourceOnCompletedFlags.None);
        }
    }
}

/// <summary>
/// N24: the Confluent publisher's per-thread payload array (KafkaMessageScratch). Confluent sends a whole array, so the copy
/// needs one of the message's exact length. Control keeps the last array (up to 1 MiB), as before commit 8c20985;
/// <c>Alternate</c> also keeps the array it replaced when that one is 16 KiB or less, as that commit does. One operation copies
/// <see cref="MicroBenchmark.Rows"/> payloads whose lengths follow <see cref="Stream"/>: one length, two alternating, three
/// rotating, or JSON-like jitter of 900 to 1,100 bytes from a fixed seed.
/// </summary>
public class N24_KafkaPayloadReuse : MicroBenchmark
{
    private const int MaxKeptPayload = 1 << 20;
    private const int MaxAlternatePayload = 16 * 1024;
    private readonly byte[] _slab = new byte[4096];
    private int[] _lengths = [];
    private byte[] _payload = [];
    private byte[] _alternate = [];

    [Params("Fixed", "Alternating", "Rotating", "Jitter")]
    public string Stream { get; set; } = "Fixed";

    [GlobalSetup]
    public void Setup()
    {
        var random = new Random(4211);
        random.NextBytes(_slab);
        _lengths = Stream switch
        {
            "Fixed" => [.. Enumerable.Repeat(1024, Rows)],
            "Alternating" => [.. Enumerable.Range(0, Rows).Select(i => i % 2 == 0 ? 512 : 2048)],
            "Rotating" => [.. Enumerable.Range(0, Rows).Select(i => (i % 3) switch { 0 => 512, 1 => 1024, _ => 2048 })],
            _ => [.. Enumerable.Range(0, Rows).Select(_ => random.Next(900, 1101))],
        };
    }

    [Benchmark(Baseline = true)]
    public int Control()
    {
        var sum = 0;
        foreach (var length in _lengths)
        {
            var payload = _payload.Length == length ? _payload : KeepLast(length);
            _slab.AsSpan(0, length).CopyTo(payload);
            sum += payload[length - 1];
        }
        return sum;
    }

    [Benchmark]
    public int Alternate()
    {
        var sum = 0;
        foreach (var length in _lengths)
        {
            var payload = _payload.Length == length ? _payload : KeepTwo(length);
            _slab.AsSpan(0, length).CopyTo(payload);
            sum += payload[length - 1];
        }
        return sum;
    }

    private byte[] KeepLast(int length)
    {
        var payload = GC.AllocateUninitializedArray<byte>(length);
        if (length <= MaxKeptPayload) _payload = payload;
        return payload;
    }

    private byte[] KeepTwo(int length)
    {
        if (_alternate.Length == length) return _alternate;
        var payload = GC.AllocateUninitializedArray<byte>(length);
        if (length <= MaxKeptPayload)
        {
            if (_payload.Length <= MaxAlternatePayload) _alternate = _payload;
            _payload = payload;
        }
        return payload;
    }
}
