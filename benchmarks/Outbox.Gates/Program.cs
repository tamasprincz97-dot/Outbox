using BenchmarkDotNet.Columns;
using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Diagnosers;
using BenchmarkDotNet.Exporters.Json;
using BenchmarkDotNet.Jobs;
using BenchmarkDotNet.Running;

namespace Outbox.Gates;

internal static class Program
{
    /// <summary>
    /// Old and new library in one BenchmarkDotNet session. With OUTBOX_GATES_BASE_ROOT (a checkout of the base commit outside this
    /// repository folder) every benchmark runs as two jobs, "base" built against that checkout and "head" against this one, and
    /// the table gets a Ratio column and a Mann-Whitney column. Without it only "head" runs, which is enough for a dry run.
    /// Read the ratio, not the absolute time: both jobs see the same machine in the same quarter of an hour.
    /// OUTBOX_GATES_JOB (dry, short, default) picks the job both are made from, because --job would add a third job instead;
    /// OUTBOX_GATES_LAUNCHES (default 3) and OUTBOX_GATES_THRESHOLD (default 3%) set the launches and the equivalence margin.
    /// </summary>
    private static int Main(string[] args)
    {
        var launches = int.Parse(Environment.GetEnvironmentVariable("OUTBOX_GATES_LAUNCHES") ?? "3");
        var threshold = Environment.GetEnvironmentVariable("OUTBOX_GATES_THRESHOLD") ?? "3%";
        var template = (Environment.GetEnvironmentVariable("OUTBOX_GATES_JOB") ?? "default").ToLowerInvariant() switch { "dry" => Job.Dry, "short" => Job.ShortRun, "default" => Job.Default.WithLaunchCount(launches), var other => throw new ArgumentException($"OUTBOX_GATES_JOB takes dry, short or default, not {other}.") };
        var head = template.WithId("head");
        // The Job column already says base or head; Arguments would repeat it as the path of the base checkout.
        var config = DefaultConfig.Instance.AddDiagnoser(MemoryDiagnoser.Default).AddExporter(JsonExporter.Full).HideColumns("Arguments");
        if (Environment.GetEnvironmentVariable("OUTBOX_GATES_BASE_ROOT") is { Length: > 0 } baseRoot)
        {
            var root = Path.GetFullPath(baseRoot).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (!File.Exists(Path.Combine(root, "Princz.Outbox", "Princz.Outbox.csproj"))) throw new ArgumentException($"OUTBOX_GATES_BASE_ROOT has no library project: {root}");
            config = config
                .AddJob(template.WithMsBuildArguments($"/p:OutboxLibraryRoot={root}").WithId("base").AsBaseline())
                .AddJob(head)
                .AddColumn(StatisticalTestColumn.Create(threshold));
        }
        else config = config.AddJob(head);
        var summaries = BenchmarkSwitcher.FromAssembly(typeof(Program).Assembly).Run(args, config);
        return summaries.Any(s => s.HasCriticalValidationErrors || s.Reports.Any(r => !r.Success)) ? 1 : 0;
    }
}
