using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Exporters;
using BenchmarkDotNet.Running;
using Princz.Outbox.Benchmark.Benchmarks.Outbox.OutboxMessageDbService;

namespace Princz.Outbox.Benchmark
{
    internal static class Program
    {
        static void Main(string[] args)
        {
            // Uncomment this for debugging the benchmarks.
            var baseConfig = new DebugInProcessConfig();
            //var baseConfig = DefaultConfig.Instance;

            var config = baseConfig
                // MemoryDiagnoser should not be added here for all benchmarks,
                // because it performs an extra execution cycle which may be overkill for long running benchmarks.
                .AddExporter(AsciiDocExporter.Default);

            BenchmarkRunner.Run<InsertOutboxMessageBatch>(config);

            // Please don't replace this runner call with a selected concrete benchmark,
            // but create a new entry in launchsettings.json and use that to run the project.
            //BenchmarkSwitcher
            //    .FromAssembly(typeof(Program).Assembly)
            //    .Run(args, config);
        }
    }
}
