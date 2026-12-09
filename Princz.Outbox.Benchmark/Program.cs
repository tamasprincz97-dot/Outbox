using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Exporters;
using BenchmarkDotNet.Running;

namespace Princz.Outbox.Benchmark;

internal static class Program
{
    // Pick benchmarks with --filter, e.g. --filter *DataAccessModes*. Pass --debug-in-process to step through one.
    // Exits 1 when a benchmark failed, so CI's Dry run (tests.yml) catches a broken benchmark.
    static int Main(string[] args)
    {
        // Interleave arms in one process. Hardware counters require Linux; --time-only is portable.
        if (args.Length > 0 && args[0] == "counters") return Micro.CounterRunner.Run(args[1..]);

        if (args.Length > 0 && args[0] == "uuid-order") return Utils.UuidOrderProbe.RunAsync(args[1..]).GetAwaiter().GetResult();

        // The .NET 11 runtime-async lane C: how this build lowered its async methods, then exit.
        if (args is ["arm-check"])
        {
            Console.WriteLine($"{{\"arm\":{(global::Outbox.Net11RuntimeAsync.ArmCheck.Json(indented: false))},\"cases\":{Micro.RuntimeAsyncBenchmarks.Lowerings()}}}");
            return 0;
        }

        if (args.Length == 1 && args[0] == "async-lock-check")
        {
            Micro.PooledFifoAsyncLock.CheckAsync().GetAwaiter().GetResult();
            return 0;
        }

        BenchmarkRun.Read(args);
        var debug = args.Contains("--debug-in-process");
        IConfig baseConfig = debug ? new DebugInProcessConfig() : DefaultConfig.Instance;
        var config = baseConfig.AddExporter(AsciiDocExporter.Default);

        var summaries = BenchmarkSwitcher
            .FromAssembly(typeof(Program).Assembly)
            .Run(args.Where(a => a != "--debug-in-process").ToArray(), config);
        return summaries.Any(s => s.HasCriticalValidationErrors || s.Reports.Any(r => !r.Success)) ? 1 : 0;
    }
}
