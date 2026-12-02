using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using BenchmarkDotNet.Attributes;

namespace Princz.Outbox.Benchmark.Micro;

/// <summary>
/// Hardware counters and interleaved A/B for the micro classes on Linux, where BenchmarkDotNet's
/// <c>HardwareCounters</c> (ETW) is not available. Every arm of a case lives in this one process and they run in
/// alternating blocks (the order shuffled per block from a fixed seed), so the process's speed mode and the host's drift
/// fall on every arm alike; each block reads user-mode instructions retired, cycles and branch misses of the benchmark
/// thread through <c>perf_event_open</c>, beside wall time and the process's allocated bytes.
/// </summary>
/// <remarks>
/// <para>
/// Run: <c>dotnet Princz.Outbox.Benchmark.dll counters --filter P0 [--blocks 40] [--block-ms 40] [--flowing] [--time-only]</c>,
/// one CSV row per arm and block on stdout. <c>--time-only</c> runs without <c>perf_event_open</c> (a VM that exposes no
/// PMU, or another OS) and writes 0 for the counters: the interleaving alone still cancels the process's speed mode and
/// the host's drift, which is what makes time readable on a shared VM (ci/micro-measure.sh runs every micro class so). <c>benchmarks/Outbox.Micro/counters.py</c> pairs each arm with <c>Control</c>
/// block by block and reports the median ratio and its spread.
/// </para>
/// <para>
/// Arms whose name contains <c>FlowingContext</c> set ProtoPromise's process-wide, one-way switch, so a normal process
/// leaves them out; <c>--flowing</c> runs only them and <c>Control</c>, which then shows what the switch costs the BCL
/// code beside it. The counters follow the benchmark thread only: in P04 the methods resume on the completer thread, and
/// both threads spin, so P04's instruction counts are a partial, timing-dependent reading. Allocation is the process's.
/// </para>
/// <para>
/// A class in <see cref="SetupPerTurn"/> starts a thread in its setup that spins for as long as the instance lives (P04's
/// completer). With every arm set up at once, all those threads would spin together and take the cores from the arm being
/// measured, so such an arm is set up before each of its turns (warm-up, calibration, block) and cleaned up after it.
/// </para>
/// </remarks>
internal static class CounterRunner
{
    private static readonly string[] SetupPerTurn = ["P04_CrossThreadCompletion"];

    private const string Header = "class,case,arm,block,ns,instructions,cycles,branch_misses,bytes,multiplexed";

    internal static int Run(string[] args)
    {
        var filter = Option(args, "--filter") ?? "P0";
        var blocks = int.Parse(Option(args, "--blocks") ?? "40", CultureInfo.InvariantCulture);
        var blockMs = double.Parse(Option(args, "--block-ms") ?? "40", CultureInfo.InvariantCulture);
        var warmupMs = double.Parse(Option(args, "--warmup-ms") ?? "1500", CultureInfo.InvariantCulture);
        var flowing = args.Contains("--flowing");
        var timeOnly = args.Contains("--time-only");

        using var counters = timeOnly ? null : PerfCounters.Open();
        Console.Out.WriteLine(Header);
        var types = typeof(MicroBenchmark).Assembly.GetTypes()
            .Where(t => t.IsSubclassOf(typeof(MicroBenchmark)) && !t.IsAbstract && t.Name.StartsWith(filter, StringComparison.Ordinal))
            .OrderBy(t => t.Name, StringComparer.Ordinal);
        var failed = 0;
        foreach (var type in types)
        {
            foreach (var parameters in Cases(type))
            {
                try { RunCase(type, parameters, counters, blocks, blockMs, warmupMs, flowing); }
                catch (Exception ex)
                {
                    failed++;
                    Console.Error.WriteLine($"{type.Name} {Describe(parameters)}: {ex.GetBaseException().Message}");
                }
            }
        }
        return failed == 0 ? 0 : 1;
    }

    private static void RunCase(Type type, IReadOnlyList<(PropertyInfo Property, object Value)> parameters,
        PerfCounters? counters, int blocks, double blockMs, double warmupMs, bool flowing)
    {
        var methods = type.GetMethods(BindingFlags.Public | BindingFlags.Instance)
            .Where(m => m.GetCustomAttribute<BenchmarkAttribute>() is not null)
            .Where(m => flowing
                ? m.Name == "Control" || m.Name.Contains("FlowingContext", StringComparison.Ordinal)
                : !m.Name.Contains("FlowingContext", StringComparison.Ordinal))
            .ToList();
        if (methods.Count < 2) return;

        // The switch first, so every arm, Control included, runs under it in a flowing process.
        var arms = methods.OrderBy(m => m.Name.Contains("FlowingContext", StringComparison.Ordinal) ? 0 : 1)
            .Select(m => Arm.Create(type, m, parameters)).ToList();
        try
        {
            // Warm up: tier every arm up (tiered compilation and PGO promote after 30 calls and a back-off delay).
            foreach (var arm in arms) arm.RunFor(warmupMs);
            foreach (var arm in arms) arm.RunFor(warmupMs / 3);
            foreach (var arm in arms) arm.Calibrate(blockMs);

            var random = new Random(4711);
            var order = Enumerable.Range(0, arms.Count).ToArray();
            var caseName = Describe(parameters);
            for (var block = 0; block < blocks; block++)
            {
                random.Shuffle(order);
                foreach (var index in order)
                {
                    var arm = arms[index];
                    var reading = arm.Measure(counters);
                    var ops = (double)arm.Invocations * arm.OperationsPerInvoke;
                    Console.Out.WriteLine(string.Join(',',
                        type.Name, caseName, arm.Name, block.ToString(CultureInfo.InvariantCulture),
                        F(reading.Nanoseconds / ops), F(reading.Instructions / ops), F(reading.Cycles / ops),
                        F(reading.BranchMisses / ops), F(reading.Bytes / ops), reading.Multiplexed ? "1" : "0"));
                }
            }
        }
        finally
        {
            foreach (var arm in arms) arm.Cleanup();
        }
    }

    private static string F(double value) => value.ToString("0.####", CultureInfo.InvariantCulture);

    private static string Describe(IReadOnlyList<(PropertyInfo Property, object Value)> parameters) =>
        parameters.Count == 0 ? "-" : string.Join(' ', parameters.Select(p => $"{p.Property.Name}={p.Value}"));

    private static string? Option(string[] args, string name)
    {
        var i = Array.IndexOf(args, name);
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
    }

    // The [Params] product of a class, Round left out (the blocks are the repetitions here).
    private static IEnumerable<IReadOnlyList<(PropertyInfo, object)>> Cases(Type type)
    {
        var dimensions = type.GetProperties()
            .Select(p => (Property: p, Values: p.GetCustomAttribute<ParamsAttribute>()?.Values))
            .Where(d => d.Values is not null && d.Property.Name != nameof(MicroBenchmark.Round))
            .ToList();
        IEnumerable<IReadOnlyList<(PropertyInfo, object)>> product = [[]];
        foreach (var (property, values) in dimensions)
        {
            product = product.SelectMany(prefix => values!.Select(v =>
                (IReadOnlyList<(PropertyInfo, object)>)[.. prefix, (property, v!)])).ToList();
        }
        return product;
    }

    private sealed class Arm
    {
        private readonly object _instance;
        private readonly Func<long> _invoke;
        private readonly MethodInfo? _setup;
        private readonly MethodInfo? _cleanup;
        private readonly bool _perTurn;
        private long _sink;

        private Arm(string name, object instance, Func<long> invoke, int operationsPerInvoke, MethodInfo? setup,
            MethodInfo? cleanup, bool perTurn)
        {
            Name = name;
            _instance = instance;
            _invoke = invoke;
            OperationsPerInvoke = operationsPerInvoke;
            _setup = setup;
            _cleanup = cleanup;
            _perTurn = perTurn;
        }

        internal string Name { get; }
        internal int OperationsPerInvoke { get; }
        internal long Invocations { get; private set; } = 1;

        internal static Arm Create(Type type, MethodInfo method, IReadOnlyList<(PropertyInfo Property, object Value)> parameters)
        {
            var instance = Activator.CreateInstance(type)!;
            foreach (var (property, value) in parameters) property.SetValue(instance, value);
            if (type.GetProperty(nameof(MicroBenchmark.Round)) is { } round) round.SetValue(instance, 1);

            var all = type.GetMethods(BindingFlags.Public | BindingFlags.Instance);
            var setup = all.FirstOrDefault(m => m.GetCustomAttribute<GlobalSetupAttribute>() is { } a && a.Targets.Contains(method.Name))
                ?? all.FirstOrDefault(m => m.GetCustomAttribute<GlobalSetupAttribute>() is { } a && a.Targets.Length == 0);
            var perTurn = SetupPerTurn.Contains(type.Name);
            if (!perTurn) setup?.Invoke(instance, null);
            var cleanup = all.FirstOrDefault(m => m.GetCustomAttribute<GlobalCleanupAttribute>() is not null);

            var opi = method.GetCustomAttribute<BenchmarkAttribute>()!.OperationsPerInvoke;
            return new Arm(method.Name, instance, Invoker(instance, method), opi, setup, cleanup, perTurn);
        }

        // Per-turn setup: one unmeasured call after it, so the measured calls do not wait for a starting thread.
        private void Begin()
        {
            if (!_perTurn) return;
            _setup?.Invoke(_instance, null);
            _sink += _invoke();
        }

        private void End()
        {
            if (_perTurn) _cleanup?.Invoke(_instance, null);
        }

        private static Func<long> Invoker(object instance, MethodInfo method)
        {
            var returns = method.ReturnType;
            if (returns == typeof(Task<int>))
            {
                var f = method.CreateDelegate<Func<Task<int>>>(instance);
                return () => f().GetAwaiter().GetResult();
            }
            if (returns == typeof(int))
            {
                var f = method.CreateDelegate<Func<int>>(instance);
                return () => f();
            }
            if (returns == typeof(bool))
            {
                var f = method.CreateDelegate<Func<bool>>(instance);
                return () => f() ? 1 : 0;
            }
            if (returns == typeof(Task))
            {
                var f = method.CreateDelegate<Func<Task>>(instance);
                return () => { f().GetAwaiter().GetResult(); return 1; };
            }
            if (returns == typeof(void))
                throw new NotSupportedException($"{method.DeclaringType!.Name}.{method.Name} returns nothing.");
            // Any other result is stored in a static field of its own type, so the call cannot be dropped as dead and a
            // struct is not boxed. The same cost lands on every arm that returns that type.
            var generic = returns.IsGenericType && returns.GetGenericTypeDefinition() == typeof(Task<>)
                ? typeof(Arm).GetMethod(nameof(KeepTask), BindingFlags.NonPublic | BindingFlags.Static)!.MakeGenericMethod(returns.GetGenericArguments()[0])
                : typeof(Arm).GetMethod(nameof(Keep), BindingFlags.NonPublic | BindingFlags.Static)!.MakeGenericMethod(returns);
            return (Func<long>)generic.Invoke(null, [instance, method])!;
        }

        private static Func<long> Keep<T>(object instance, MethodInfo method)
        {
            var f = method.CreateDelegate<Func<T>>(instance);
            return () => { Last<T>.Value = f(); return 1; };
        }

        private static Func<long> KeepTask<T>(object instance, MethodInfo method)
        {
            var f = method.CreateDelegate<Func<Task<T>>>(instance);
            return () => { Last<T>.Value = f().GetAwaiter().GetResult(); return 1; };
        }

        private static class Last<T>
        {
            internal static T? Value;
        }

        internal void RunFor(double ms)
        {
            Begin();
            var watch = Stopwatch.StartNew();
            while (watch.Elapsed.TotalMilliseconds < ms) _sink += _invoke();
            End();
        }

        internal void Calibrate(double blockMs)
        {
            const int Probe = 64;
            Begin();
            var watch = Stopwatch.StartNew();
            for (var i = 0; i < Probe; i++) _sink += _invoke();
            var perCall = watch.Elapsed.TotalMilliseconds / Probe;
            End();
            Invocations = Math.Max(1, (long)(blockMs / perCall));
        }

        internal Reading Measure(PerfCounters? counters)
        {
            Begin();
            var bytes = GC.GetTotalAllocatedBytes(precise: true);
            counters?.Start();
            var start = Stopwatch.GetTimestamp();
            for (var i = 0L; i < Invocations; i++) _sink += _invoke();
            var elapsed = Stopwatch.GetElapsedTime(start);
            var (instructions, cycles, branchMisses, multiplexed) = counters?.Stop() ?? default;
            bytes = GC.GetTotalAllocatedBytes(precise: true) - bytes;
            End();
            return new Reading(elapsed.TotalNanoseconds, instructions, cycles, branchMisses, bytes, multiplexed);
        }

        internal void Cleanup()
        {
            GC.KeepAlive(_sink);
            if (!_perTurn) _cleanup?.Invoke(_instance, null);
        }
    }

    private readonly record struct Reading(double Nanoseconds, double Instructions, double Cycles, double BranchMisses, double Bytes, bool Multiplexed);

    /// <summary>A perf_event group on the calling thread: instructions (leader), cycles, branch misses; user mode only.</summary>
    private sealed class PerfCounters : IDisposable
    {
        private const long PerfEventOpen = 298; // x86-64
        private const uint PerfTypeHardware = 0;
        private const ulong Cycles = 0, Instructions = 1, BranchMisses = 5;
        private const ulong FormatTotalTimeEnabled = 1, FormatTotalTimeRunning = 2, FormatGroup = 8;
        private const ulong Disabled = 1UL << 0, ExcludeKernel = 1UL << 5, ExcludeHv = 1UL << 6;
        private const ulong IocEnable = 0x2400, IocDisable = 0x2401, IocReset = 0x2403, IocFlagGroup = 1;

        private readonly int[] _fds;

        private PerfCounters(int[] fds) => _fds = fds;

        internal static PerfCounters Open()
        {
            if (!OperatingSystem.IsLinux() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
                throw new PlatformNotSupportedException("The counter runner needs Linux on x86-64 (perf_event_open).");
            var leader = OpenOne(Instructions, -1, Disabled);
            var cycles = OpenOne(Cycles, leader, 0);
            var misses = OpenOne(BranchMisses, leader, 0);
            return new PerfCounters([leader, cycles, misses]);
        }

        private static unsafe int OpenOne(ulong config, int groupFd, ulong flags)
        {
            var attr = stackalloc byte[128];
            new Span<byte>(attr, 128).Clear();
            *(uint*)(attr + 0) = PerfTypeHardware;
            *(uint*)(attr + 4) = 128;
            *(ulong*)(attr + 8) = config;
            *(ulong*)(attr + 32) = FormatGroup | FormatTotalTimeEnabled | FormatTotalTimeRunning;
            *(ulong*)(attr + 40) = flags | ExcludeKernel | ExcludeHv;
            // pid 0, cpu -1: this thread, on any processor.
            var fd = (int)syscall(PerfEventOpen, (nint)attr, 0, -1, groupFd, 0);
            if (fd < 0)
                throw new InvalidOperationException($"perf_event_open failed (errno {Marshal.GetLastPInvokeError()}); check /proc/sys/kernel/perf_event_paranoid and that the VM exposes a PMU.");
            return fd;
        }

        internal void Start()
        {
            _ = ioctl(_fds[0], IocReset, IocFlagGroup);
            _ = ioctl(_fds[0], IocEnable, IocFlagGroup);
        }

        internal unsafe (double Instructions, double Cycles, double BranchMisses, bool Multiplexed) Stop()
        {
            _ = ioctl(_fds[0], IocDisable, IocFlagGroup);
            var values = stackalloc ulong[6]; // nr, time enabled, time running, three values
            if (read(_fds[0], values, 6 * sizeof(ulong)) != 6 * sizeof(ulong))
                throw new InvalidOperationException("Reading the perf_event group failed.");
            return (values[3], values[4], values[5], values[1] != values[2]);
        }

        public void Dispose()
        {
            foreach (var fd in _fds) _ = close(fd);
        }

        [DllImport("libc", SetLastError = true)]
        private static extern long syscall(long number, nint attr, int pid, int cpu, int groupFd, ulong flags);

        [DllImport("libc", SetLastError = true)]
        private static extern int ioctl(int fd, ulong request, ulong arg);

        [DllImport("libc", SetLastError = true)]
        private static extern unsafe nint read(int fd, void* buffer, nint count);

        [DllImport("libc", SetLastError = true)]
        private static extern int close(int fd);
    }
}
