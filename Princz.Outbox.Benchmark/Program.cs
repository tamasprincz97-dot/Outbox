using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Exporters;
using BenchmarkDotNet.Running;

namespace Princz.Outbox.Benchmark
{
    internal static class Program
    {
        // Pick benchmarks with --filter, e.g. --filter *DataAccessModes*. Pass --debug-in-process to step through one.
        // Exits 1 when a benchmark failed, so CI's Dry run (tests.yml) catches a broken benchmark.
        static int Main(string[] args)
        {
            var debug = args.Contains("--debug-in-process");
            IConfig baseConfig = debug ? new DebugInProcessConfig() : DefaultConfig.Instance;
            var config = baseConfig.AddExporter(AsciiDocExporter.Default);

            var summaries = BenchmarkSwitcher
                .FromAssembly(typeof(Program).Assembly)
                .Run(args.Where(a => a != "--debug-in-process").ToArray(), config);
            return summaries.Any(s => s.HasCriticalValidationErrors || s.Reports.Any(r => !r.Success)) ? 1 : 0;
        }
    }
}
