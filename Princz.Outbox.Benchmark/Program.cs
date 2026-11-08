using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Exporters;
using BenchmarkDotNet.Running;

namespace Princz.Outbox.Benchmark
{
    internal static class Program
    {
        // Pick benchmarks with --filter, e.g. --filter *DataAccessModes*. Pass --debug-in-process to step through one.
        static void Main(string[] args)
        {
            var debug = args.Contains("--debug-in-process");
            IConfig baseConfig = debug ? new DebugInProcessConfig() : DefaultConfig.Instance;
            var config = baseConfig.AddExporter(AsciiDocExporter.Default);

            BenchmarkSwitcher
                .FromAssembly(typeof(Program).Assembly)
                .Run(args.Where(a => a != "--debug-in-process").ToArray(), config);
        }
    }
}
