using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Threading.Tasks.Sources;
using BenchmarkDotNet.Attributes;
using Confluent.Kafka;
using Princz.Outbox.Transport.Kafka;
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
        [RuntimeAsyncMethodGeneration(OutboxAsyncLowering.PooledRuntimeAsync)]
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
        [RuntimeAsyncMethodGeneration(OutboxAsyncLowering.PooledRuntimeAsync)]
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
/// N24: the Confluent publisher's per-thread payload array. Confluent sends a whole array, so the copy needs one of the
/// message's exact length. <c>Alternate</c> calls the shipped <see cref="KafkaMessageScratch"/>, which keeps the last array
/// (up to 1 MiB) and the one it replaced when that one is 16 KiB or less (commit 8c20985); <c>AlternateOff</c> calls it with
/// <see cref="KafkaOutboxPublisherOptions.ReuseAlternatePayloadArray"/> off and should match Control. Control is the code before that
/// commit: it keeps the last array only, and does the same header work as the scratch for a message without encoding,
/// correlation id or traceparent. One operation fills <see cref="MicroBenchmark.Rows"/> messages whose lengths follow
/// <see cref="Stream"/>: one length, two alternating, three rotating, JSON-like jitter of 900 to 1,100 bytes, runs of 8 of
/// one length (<c>Burst</c>), 90% of one length and 10% spread over 16 others (<c>Skewed</c>), all from a fixed seed, or
/// 512, 32,768, 1,024 and 512 bytes repeated (<c>LargeBetween</c>): with the fix, <c>Alternate</c> keeps its 512 B array
/// across the 32 KiB message, which is above the 16 KiB alternate limit.
/// </summary>
public class N24_KafkaPayloadReuse : MicroBenchmark
{
    private const int MaxKeptPayload = 1 << 20;
    private readonly byte[] _slab = new byte[32768];
    private OutboxStoredMessage[] _messages = [];
    private byte[] _type = [];
    private byte[] _contentType = [];
    private byte[] _payload = [];
    private readonly Message<byte[]?, byte[]> _message = new();
    private readonly ControlHeader _id = new(KafkaOutboxHeaders.MessageId) { Value = new byte[36] };
    private readonly ControlHeader _typeHeader = new(KafkaOutboxHeaders.Type);
    private readonly ControlHeader _contentTypeHeader = new(KafkaOutboxHeaders.ContentType);
    private readonly Headers?[] _headerSets = new Headers?[8];

    [Params("Fixed", "Alternating", "Rotating", "Jitter", "Burst", "Skewed", "LargeBetween")]
    public string Stream { get; set; } = "Fixed";

    [GlobalSetup]
    public void Setup()
    {
        var random = new Random(4211);
        // The first 4 KiB only, so the seeded streams below draw the same lengths as before LargeBetween needed a larger slab.
        random.NextBytes(_slab.AsSpan(0, 4096));
        int[] lengths = Stream switch
        {
            "Fixed" => [.. Enumerable.Repeat(1024, Rows)],
            "Alternating" => [.. Enumerable.Range(0, Rows).Select(i => i % 2 == 0 ? 512 : 2048)],
            "Rotating" => [.. Enumerable.Range(0, Rows).Select(i => (i % 3) switch { 0 => 512, 1 => 1024, _ => 2048 })],
            "Jitter" => [.. Enumerable.Range(0, Rows).Select(_ => random.Next(900, 1101))],
            "Burst" => Burst(random),
            "Skewed" => [.. Enumerable.Range(0, Rows).Select(_ => random.Next(10) == 0 ? 600 + 100 * random.Next(16) : 1024)],
            "LargeBetween" => [.. Enumerable.Range(0, Rows).Select(i => (i % 4) switch { 1 => 32768, 2 => 1024, _ => 512 })],
            _ => throw new ArgumentOutOfRangeException(nameof(Stream), Stream, null),
        };
        var ids = Ids(Rows);
        _messages = [.. lengths.Select((length, i) =>
            new OutboxStoredMessage(ids[i], 9102, _slab.AsMemory(0, length), 0, OutboxContentFormat.Json, OutboxContentEncoding.None))];
        _type = OutboxWireText.TypeNameUtf8(9102);
        _contentType = OutboxWireText.Utf8(OutboxContentTypes.Json);
    }

    /// <summary>Runs of 8 messages; each run takes one of four lengths, never the previous run's.</summary>
    private static int[] Burst(Random random)
    {
        int[] choices = [512, 1024, 1536, 2048];
        var lengths = new int[Rows];
        var previous = -1;
        for (var run = 0; run < Rows; run += 8)
        {
            var pick = random.Next(previous < 0 ? choices.Length : choices.Length - 1);
            if (previous >= 0 && pick >= previous) pick++;
            previous = pick;
            lengths.AsSpan(run, Math.Min(8, Rows - run)).Fill(choices[pick]);
        }
        return lengths;
    }

    [Benchmark(Baseline = true)]
    public int Control()
    {
        var sum = 0;
        foreach (ref readonly var stored in _messages.AsSpan())
            sum += ControlFill(in stored).Value[^1];
        return sum;
    }

    /// <summary>Control's per-message work, not inlined so that it pays a call as <see cref="KafkaMessageScratch"/>'s Fill does.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private Message<byte[]?, byte[]> ControlFill(in OutboxStoredMessage stored)
    {
        var content = stored.Content.Span;
        var payload = _payload.Length == content.Length ? _payload : KeepLast(content.Length);
        content.CopyTo(payload);
        stored.Id.TryFormat(_id.Value, out _, "D");
        _typeHeader.Value = _type;
        _contentTypeHeader.Value = _contentType;
        _message.Key = null;
        _message.Value = payload;
        _message.Headers = _headerSets[0] ??= new Headers { _id, _typeHeader, _contentTypeHeader };
        return _message;
    }

    [Benchmark]
    public int Alternate()
    {
        var sum = 0;
        var scratch = KafkaMessageScratch.Current;
        foreach (ref readonly var stored in _messages.AsSpan())
        {
            var message = scratch.Fill(stored, keyByCorrelationId: false, _type, _contentType, contentEncoding: null);
            sum += message.Value[^1];
        }
        return sum;
    }

    /// <summary>The shipped scratch with <see cref="KafkaOutboxPublisherOptions.ReuseAlternatePayloadArray"/> off: should match Control.</summary>
    [Benchmark]
    public int AlternateOff()
    {
        var sum = 0;
        var scratch = KafkaMessageScratch.Current;
        foreach (ref readonly var stored in _messages.AsSpan())
        {
            var message = scratch.Fill(stored, keyByCorrelationId: false, _type, _contentType, contentEncoding: null,
                reuseAlternatePayload: false);
            sum += message.Value[^1];
        }
        return sum;
    }

    private byte[] KeepLast(int length)
    {
        var payload = GC.AllocateUninitializedArray<byte>(length);
        if (length <= MaxKeptPayload) _payload = payload;
        return payload;
    }

    /// <summary>The scratch's header with a settable value, which is private to the Kafka transport.</summary>
    private sealed class ControlHeader(string key) : IHeader
    {
        internal byte[] Value = [];
        public string Key => key;
        public byte[] GetValueBytes() => Value;
    }
}
