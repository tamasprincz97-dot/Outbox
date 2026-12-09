using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading.Tasks.Sources;
using BenchmarkDotNet.Attributes;
using Outbox.Net11RuntimeAsync;
using Princz.Outbox.Threading;

namespace Princz.Outbox.Benchmark.Micro;

/// <summary>
/// Lane C of the .NET 11 runtime-async plan (docs/performance/net11-runtime-async-plan-2026-12-09.md): publisher-shaped
/// <c>ValueTask&lt;int&gt;</c> methods awaiting an acknowledgement, each case in three variants. <c>Bcl</c> carries
/// <see cref="PoolingAsyncValueTaskMethodBuilder{TResult}"/>, <c>Shared</c> <see cref="SharedPoolValueTaskMethodBuilder{TResult}"/>,
/// both with the publishers' <c>[RuntimeAsyncMethodGeneration(OutboxAsyncLowering.PublisherRuntimeAsync)]</c>, so they are
/// lowered as the arm lowers the three publishers; <c>Plain</c> has no attribute and follows the project's runtime-async
/// switch, like every library method without a builder. The benchmark methods have no attribute either, so under runtime
/// async a case is awaited by a runtime-async caller.
/// </summary>
/// <remarks>
/// <para>
/// One invocation awaits a case <see cref="N"/> times in one async loop (<c>OperationsPerInvoke</c> = <see cref="N"/>).
/// Run with the in-process emit toolchain (<c>--inProcess</c>): BenchmarkDotNet 0.15.8 has no .NET 11 moniker.
/// </para>
/// <para>
/// M2 to M6 await an <see cref="AckSource"/> that a dedicated completer thread completes, P04's spin handshake: the source
/// raises its flag only once the awaiting method has registered its continuation, so every await suspends. The completer
/// runs the continuation inline, so after the first resume the loop runs on the completer thread, as the dispatcher's
/// continuation runs on a client's I/O thread. <see cref="DeliverySource"/> itself has no completer and cannot tell when
/// its continuation is registered, so this class has its own source.
/// </para>
/// </remarks>
public class RuntimeAsyncBenchmarks : MicroBenchmark
{
    /// <summary>Awaits per invocation.</summary>
    public const int N = 1000;

    /// <summary>M4: calls started before the first is awaited, the default publish parallelism.</summary>
    private const int InFlight = 16;

    private static readonly InvalidOperationException Failure = new("M5: the publish failed after its acknowledgement");
    private static readonly AsyncLocal<int> Local = new();
    private static readonly Activity Batch = StartBatch();

    private AckSource[] _sources = [];
    private readonly ValueTask<int>[] _pending = new ValueTask<int>[InFlight];
    private Thread? _completer;
    private volatile bool _stop;

    [GlobalSetup]
    public void Setup()
    {
        _sources = [.. Enumerable.Range(0, InFlight).Select(_ => new AckSource())];
        _stop = false;
        _completer = new Thread(CompleteArmed) { IsBackground = true, Name = "RuntimeAsyncBenchmarks completer" };
        _completer.Start();
        Console.WriteLine($"// RuntimeAsyncBenchmarks {System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription} lowering {Lowerings()}");
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        _stop = true;
        _completer?.Join();
    }

    /// <summary>The lowering of every async method of this class: stateMachine, runtimeAsync.</summary>
    internal static string Lowerings() => JsonSerializer.Serialize(
        typeof(RuntimeAsyncBenchmarks).GetMethods(BindingFlags.DeclaredOnly | BindingFlags.Public | BindingFlags.NonPublic
                | BindingFlags.Static | BindingFlags.Instance)
            .Select(m => (m.Name, Lowering: ArmCheck.Lowering(m)))
            .Where(m => m.Lowering != "none")
            .OrderBy(m => m.Name, StringComparer.Ordinal)
            .ToDictionary(m => m.Name, m => m.Lowering));

    // Completes each source whose method has registered its continuation; the continuation runs here, inline.
    private void CompleteArmed()
    {
        var spin = new SpinWait();
        while (!_stop)
        {
            var any = false;
            foreach (var source in _sources)
            {
                if (!source.Armed) continue;
                source.Armed = false;
                source.Complete();
                any = true;
            }

            if (any) spin.Reset();
            else spin.SpinOnce(sleep1Threshold: -1);
        }
    }

    // ---- M1: an already completed ValueTask<T>: synchronous completion.

    [Benchmark(OperationsPerInvoke = N)]
    public async Task<int> M1_Bcl()
    {
        var total = 0;
        for (var i = 0; i < N; i++) total += await CaseM1Bcl(i);
        return total;
    }

    [Benchmark(OperationsPerInvoke = N)]
    public async Task<int> M1_Shared()
    {
        var total = 0;
        for (var i = 0; i < N; i++) total += await CaseM1Shared(i);
        return total;
    }

    [Benchmark(OperationsPerInvoke = N)]
    public async Task<int> M1_Plain()
    {
        var total = 0;
        for (var i = 0; i < N; i++) total += await CaseM1Plain(i);
        return total;
    }

    // ---- M2: an IValueTaskSource<T> completed by the completer thread: the publisher's shape.

    [Benchmark(OperationsPerInvoke = N)]
    public async Task<int> M2_Bcl()
    {
        var source = _sources[0];
        var total = 0;
        for (var i = 0; i < N; i++) total += await CaseM2Bcl(source);
        return Expect(total, N);
    }

    [Benchmark(OperationsPerInvoke = N)]
    public async Task<int> M2_Shared()
    {
        var source = _sources[0];
        var total = 0;
        for (var i = 0; i < N; i++) total += await CaseM2Shared(source);
        return Expect(total, N);
    }

    [Benchmark(OperationsPerInvoke = N)]
    public async Task<int> M2_Plain()
    {
        var source = _sources[0];
        var total = 0;
        for (var i = 0; i < N; i++) total += await CaseM2Plain(source);
        return Expect(total, N);
    }

    // ---- M3: M2 through two and through four awaited async ValueTask<T> layers of the same variant.

    [Benchmark(OperationsPerInvoke = N)]
    public async Task<int> M3x2_Bcl()
    {
        var source = _sources[0];
        var total = 0;
        for (var i = 0; i < N; i++) total += await LayerBcl(source, 1);
        return Expect(total, N);
    }

    [Benchmark(OperationsPerInvoke = N)]
    public async Task<int> M3x2_Shared()
    {
        var source = _sources[0];
        var total = 0;
        for (var i = 0; i < N; i++) total += await LayerShared(source, 1);
        return Expect(total, N);
    }

    [Benchmark(OperationsPerInvoke = N)]
    public async Task<int> M3x2_Plain()
    {
        var source = _sources[0];
        var total = 0;
        for (var i = 0; i < N; i++) total += await LayerPlain(source, 1);
        return Expect(total, N);
    }

    [Benchmark(OperationsPerInvoke = N)]
    public async Task<int> M3x4_Bcl()
    {
        var source = _sources[0];
        var total = 0;
        for (var i = 0; i < N; i++) total += await LayerBcl(source, 3);
        return Expect(total, N);
    }

    [Benchmark(OperationsPerInvoke = N)]
    public async Task<int> M3x4_Shared()
    {
        var source = _sources[0];
        var total = 0;
        for (var i = 0; i < N; i++) total += await LayerShared(source, 3);
        return Expect(total, N);
    }

    [Benchmark(OperationsPerInvoke = N)]
    public async Task<int> M3x4_Plain()
    {
        var source = _sources[0];
        var total = 0;
        for (var i = 0; i < N; i++) total += await LayerPlain(source, 3);
        return Expect(total, N);
    }

    // ---- M4: sixteen calls started, their ValueTasks stored, then awaited: publish parallelism 16.

    [Benchmark(OperationsPerInvoke = N)]
    public async Task<int> M4_Bcl()
    {
        var pending = _pending;
        var total = 0;
        for (var done = 0; done < N; done += InFlight)
        {
            var count = Math.Min(InFlight, N - done);
            for (var i = 0; i < count; i++) pending[i] = CaseM2Bcl(_sources[i]);
            for (var i = 0; i < count; i++) total += await pending[i];
        }

        return Expect(total, N);
    }

    [Benchmark(OperationsPerInvoke = N)]
    public async Task<int> M4_Shared()
    {
        var pending = _pending;
        var total = 0;
        for (var done = 0; done < N; done += InFlight)
        {
            var count = Math.Min(InFlight, N - done);
            for (var i = 0; i < count; i++) pending[i] = CaseM2Shared(_sources[i]);
            for (var i = 0; i < count; i++) total += await pending[i];
        }

        return Expect(total, N);
    }

    [Benchmark(OperationsPerInvoke = N)]
    public async Task<int> M4_Plain()
    {
        var pending = _pending;
        var total = 0;
        for (var done = 0; done < N; done += InFlight)
        {
            var count = Math.Min(InFlight, N - done);
            for (var i = 0; i < count; i++) pending[i] = CaseM2Plain(_sources[i]);
            for (var i = 0; i < count; i++) total += await pending[i];
        }

        return Expect(total, N);
    }

    // ---- M5: M2 that throws after resuming, caught by the caller.

    [Benchmark(OperationsPerInvoke = N)]
    public async Task<int> M5_Bcl()
    {
        var source = _sources[0];
        var caught = 0;
        for (var i = 0; i < N; i++)
        {
            try { await CaseM5Bcl(source); }
            catch (InvalidOperationException) { caught++; }
        }

        return Expect(caught, N);
    }

    [Benchmark(OperationsPerInvoke = N)]
    public async Task<int> M5_Shared()
    {
        var source = _sources[0];
        var caught = 0;
        for (var i = 0; i < N; i++)
        {
            try { await CaseM5Shared(source); }
            catch (InvalidOperationException) { caught++; }
        }

        return Expect(caught, N);
    }

    [Benchmark(OperationsPerInvoke = N)]
    public async Task<int> M5_Plain()
    {
        var source = _sources[0];
        var caught = 0;
        for (var i = 0; i < N; i++)
        {
            try { await CaseM5Plain(source); }
            catch (InvalidOperationException) { caught++; }
        }

        return Expect(caught, N);
    }

    // ---- M6: M2 with an AsyncLocal<T> and Activity.Current set before and read after the resume. The case throws when
    // either did not flow into its continuation; the caller throws when the case's values leaked back into it.

    [Benchmark(OperationsPerInvoke = N)]
    public async Task<int> M6_Bcl()
    {
        var source = _sources[0];
        Local.Value = -1;
        Activity.Current = null;
        var total = 0;
        for (var i = 0; i < N; i++)
        {
            total += await CaseM6Bcl(source, i);
            CheckCallerContext();
        }

        return Expect(total, N);
    }

    [Benchmark(OperationsPerInvoke = N)]
    public async Task<int> M6_Shared()
    {
        var source = _sources[0];
        Local.Value = -1;
        Activity.Current = null;
        var total = 0;
        for (var i = 0; i < N; i++)
        {
            total += await CaseM6Shared(source, i);
            CheckCallerContext();
        }

        return Expect(total, N);
    }

    [Benchmark(OperationsPerInvoke = N)]
    public async Task<int> M6_Plain()
    {
        var source = _sources[0];
        Local.Value = -1;
        Activity.Current = null;
        var total = 0;
        for (var i = 0; i < N; i++)
        {
            total += await CaseM6Plain(source, i);
            CheckCallerContext();
        }

        return Expect(total, N);
    }

    // Activity.Current only takes a started activity; starting one makes it current, so the previous one is put back.
    private static Activity StartBatch()
    {
        var previous = Activity.Current;
        var batch = new Activity("RuntimeAsyncBenchmarks.M6").Start();
        Activity.Current = previous;
        return batch;
    }

    private static int Expect(int actual, int expected) => actual == expected ? actual
        : throw new InvalidOperationException($"RuntimeAsyncBenchmarks: {actual} outcomes, expected {expected}. The case skipped work.");

    private static void CheckCallerContext()
    {
        if (Local.Value != -1 || Activity.Current is not null)
            throw new InvalidOperationException($"M6: the case's context leaked into its caller (AsyncLocal {Local.Value}, Activity {Activity.Current?.OperationName}).");
    }

    private static void CheckCaseContext(int value)
    {
        if (Local.Value != value || !ReferenceEquals(Activity.Current, Batch))
            throw new InvalidOperationException($"M6: the context did not flow across the resume (AsyncLocal {Local.Value}, expected {value}; Activity {Activity.Current?.OperationName}).");
    }

    // ---- The cases. Bcl and Shared: the publishers' builder and lowering; Plain: neither attribute.

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    [RuntimeAsyncMethodGeneration(OutboxAsyncLowering.PublisherRuntimeAsync)]
    private static async ValueTask<int> CaseM1Bcl(int value) => await new ValueTask<int>(value);

    [AsyncMethodBuilder(typeof(SharedPoolValueTaskMethodBuilder<>))]
    [RuntimeAsyncMethodGeneration(OutboxAsyncLowering.PublisherRuntimeAsync)]
    private static async ValueTask<int> CaseM1Shared(int value) => await new ValueTask<int>(value);

    private static async ValueTask<int> CaseM1Plain(int value) => await new ValueTask<int>(value);

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    [RuntimeAsyncMethodGeneration(OutboxAsyncLowering.PublisherRuntimeAsync)]
    private static async ValueTask<int> CaseM2Bcl(AckSource source) => await source.WaitAsync();

    [AsyncMethodBuilder(typeof(SharedPoolValueTaskMethodBuilder<>))]
    [RuntimeAsyncMethodGeneration(OutboxAsyncLowering.PublisherRuntimeAsync)]
    private static async ValueTask<int> CaseM2Shared(AckSource source) => await source.WaitAsync();

    private static async ValueTask<int> CaseM2Plain(AckSource source) => await source.WaitAsync();

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    [RuntimeAsyncMethodGeneration(OutboxAsyncLowering.PublisherRuntimeAsync)]
    private static async ValueTask<int> LayerBcl(AckSource source, int depth) =>
        depth == 0 ? await CaseM2Bcl(source) : await LayerBcl(source, depth - 1);

    [AsyncMethodBuilder(typeof(SharedPoolValueTaskMethodBuilder<>))]
    [RuntimeAsyncMethodGeneration(OutboxAsyncLowering.PublisherRuntimeAsync)]
    private static async ValueTask<int> LayerShared(AckSource source, int depth) =>
        depth == 0 ? await CaseM2Shared(source) : await LayerShared(source, depth - 1);

    private static async ValueTask<int> LayerPlain(AckSource source, int depth) =>
        depth == 0 ? await CaseM2Plain(source) : await LayerPlain(source, depth - 1);

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    [RuntimeAsyncMethodGeneration(OutboxAsyncLowering.PublisherRuntimeAsync)]
    private static async ValueTask<int> CaseM5Bcl(AckSource source) => await source.WaitAsync() > 0 ? throw Failure : 0;

    [AsyncMethodBuilder(typeof(SharedPoolValueTaskMethodBuilder<>))]
    [RuntimeAsyncMethodGeneration(OutboxAsyncLowering.PublisherRuntimeAsync)]
    private static async ValueTask<int> CaseM5Shared(AckSource source) => await source.WaitAsync() > 0 ? throw Failure : 0;

    private static async ValueTask<int> CaseM5Plain(AckSource source) => await source.WaitAsync() > 0 ? throw Failure : 0;

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    [RuntimeAsyncMethodGeneration(OutboxAsyncLowering.PublisherRuntimeAsync)]
    private static async ValueTask<int> CaseM6Bcl(AckSource source, int value)
    {
        Local.Value = value;
        Activity.Current = Batch;
        var result = await source.WaitAsync();
        CheckCaseContext(value);
        return result;
    }

    [AsyncMethodBuilder(typeof(SharedPoolValueTaskMethodBuilder<>))]
    [RuntimeAsyncMethodGeneration(OutboxAsyncLowering.PublisherRuntimeAsync)]
    private static async ValueTask<int> CaseM6Shared(AckSource source, int value)
    {
        Local.Value = value;
        Activity.Current = Batch;
        var result = await source.WaitAsync();
        CheckCaseContext(value);
        return result;
    }

    private static async ValueTask<int> CaseM6Plain(AckSource source, int value)
    {
        Local.Value = value;
        Activity.Current = Batch;
        var result = await source.WaitAsync();
        CheckCaseContext(value);
        return result;
    }

    /// <summary>
    /// An acknowledgement: a reusable source whose <see cref="Armed"/> flag goes up once the awaiting method has registered
    /// its continuation, so the completer never completes it before the await suspends.
    /// </summary>
    internal sealed class AckSource : IValueTaskSource<int>
    {
        private ManualResetValueTaskSourceCore<int> _core;
        private volatile bool _armed;

        internal bool Armed
        {
            get => _armed;
            set => _armed = value;
        }

        internal ValueTask<int> WaitAsync() => new(this, _core.Version);

        internal void Complete() => _core.SetResult(1);

        public int GetResult(short token)
        {
            try { return _core.GetResult(token); }
            finally { _core.Reset(); }
        }

        public ValueTaskSourceStatus GetStatus(short token) => _core.GetStatus(token);

        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
        {
            _core.OnCompleted(continuation, state, token, flags);
            _armed = true;
        }
    }
}
