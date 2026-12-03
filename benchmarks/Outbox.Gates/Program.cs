using CommunityToolkit.Diagnostics;
using System.Collections.Immutable;
using System.Globalization;
using BenchmarkDotNet.Columns;
using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Diagnosers;
using BenchmarkDotNet.Exporters.Json;
using BenchmarkDotNet.Jobs;
using BenchmarkDotNet.Order;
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
    /// OUTBOX_GATES_ROUNDS (default 1) repeats every case as <see cref="DispatchBenchmarks.Round"/>. With more than one round
    /// and a base checkout, every case runs one launch (OUTBOX_GATES_LAUNCHES is ignored) and <see cref="RoundOrderer"/> runs
    /// base and head of one benchmark and round next to each other, so the report can judge the per-round ratio.
    /// </summary>
    private static int Main(string[] args)
    {
        // The stall arm is not a BenchmarkDotNet session: `stall --stall every|first|batch ...`, see StallArm.
        if (args is ["stall", .. var rest]) return StallArm.RunAsync(rest).GetAwaiter().GetResult();
        var rounds = int.Parse(Environment.GetEnvironmentVariable("OUTBOX_GATES_ROUNDS") ?? "1", CultureInfo.InvariantCulture);
        var baseRoot = Environment.GetEnvironmentVariable("OUTBOX_GATES_BASE_ROOT");
        var paired = rounds > 1 && !string.IsNullOrEmpty(baseRoot);
        var launches = paired ? 1 : int.Parse(Environment.GetEnvironmentVariable("OUTBOX_GATES_LAUNCHES") ?? "3");
        var threshold = Environment.GetEnvironmentVariable("OUTBOX_GATES_THRESHOLD") ?? "3%";
        var template = (Environment.GetEnvironmentVariable("OUTBOX_GATES_JOB") ?? "default").ToLowerInvariant() switch { "dry" => Job.Dry, "short" => Job.ShortRun, "default" => Job.Default.WithLaunchCount(launches), var other => ThrowHelper.ThrowArgumentException<Job>($"OUTBOX_GATES_JOB takes dry, short or default, not {other}.") };
        var head = template.WithId("head");
        // The Job column already says base or head; Arguments would repeat it as the path of the base checkout.
        var config = DefaultConfig.Instance.AddDiagnoser(MemoryDiagnoser.Default).AddExporter(JsonExporter.Full).HideColumns("Arguments");
        if (!string.IsNullOrEmpty(baseRoot))
        {
            var root = Path.GetFullPath(baseRoot).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (!File.Exists(Path.Combine(root, "Princz.Outbox", "Princz.Outbox.csproj"))) ThrowHelper.ThrowArgumentException($"OUTBOX_GATES_BASE_ROOT has no library project: {root}");
            config = config
                .AddJob(template.WithMsBuildArguments($"/p:OutboxLibraryRoot={root}").WithId("base").AsBaseline())
                .AddJob(head)
                .AddColumn(StatisticalTestColumn.Create(threshold));
            if (paired) config = config.WithOrderer(new RoundOrderer());
        }
        else config = config.AddJob(head);
        var summaries = BenchmarkSwitcher.FromAssembly(typeof(Program).Assembly).Run(args, config);
        return summaries.Any(s => s.HasCriticalValidationErrors || s.Reports.Any(r => !r.Success)) ? 1 : 0;
    }

    /// <summary>
    /// Runs the cases round by round, and within a round each benchmark's base and head next to each other: base first in odd
    /// rounds, head first in even ones. The default order runs every case of one job before the other's, so drift during the
    /// session would land on one job only.
    /// </summary>
    private sealed class RoundOrderer : DefaultOrderer
    {
        public override IEnumerable<BenchmarkCase> GetExecutionOrder(ImmutableArray<BenchmarkCase> benchmarksCase,
            IEnumerable<BenchmarkLogicalGroupRule>? order = null) =>
            base.GetExecutionOrder(benchmarksCase, order)
                .GroupBy(c => (Round: Round(c), Method: c.Descriptor.WorkloadMethod.Name, c.Parameters.DisplayInfo))
                .OrderBy(pair => pair.Key.Round)
                .SelectMany(pair => pair.OrderBy(c => (c.Job.Id == "base") == (pair.Key.Round % 2 == 1) ? 0 : 1));

        private static int Round(BenchmarkCase benchmark) =>
            benchmark.Parameters.Items.FirstOrDefault(p => p.Name == nameof(DispatchBenchmarks.Round))?.Value as int? ?? 1;
    }
}
