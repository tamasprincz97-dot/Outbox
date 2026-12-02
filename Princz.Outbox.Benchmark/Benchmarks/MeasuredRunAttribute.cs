using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Jobs;

namespace Princz.Outbox.Benchmark;

/// <summary>
/// Warm-up, iteration and invocation counts for a measured run, which <c>--job Dry</c> leaves out. BenchmarkDotNet applies
/// <c>[WarmupCount]</c>, <c>[IterationCount]</c> and <c>[InvocationCount]</c> to every job, the Dry job too, so CI's dry run
/// (tests.yml) used to measure each database benchmark 3 + 15 times with 100 invocations instead of executing it once.
/// Several may stand on one class, or on a class and its base: each sets only the counts it names.
/// </summary>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = true, Inherited = true)]
public sealed class MeasuredRunAttribute : Attribute, IConfigSource
{
    public int WarmupCount { get; init; }

    public int IterationCount { get; init; }

    /// <summary>Invocations per iteration, with an unroll factor of 1, as <c>[InvocationCount]</c> sets it.</summary>
    public int InvocationCount { get; init; }

    // Read when BenchmarkDotNet collects the attributes, after Program has looked at the command line.
    public IConfig Config => BenchmarkRun.IsDry ? ManualConfig.CreateEmpty() : ManualConfig.CreateEmpty().AddJob(Job().AsMutator());

    private Job Job()
    {
        var job = new Job();
        if (WarmupCount > 0) job = job.WithWarmupCount(WarmupCount);
        if (IterationCount > 0) job = job.WithIterationCount(IterationCount);
        if (InvocationCount > 0) job = job.WithInvocationCount(InvocationCount).WithUnrollFactor(1);
        return job;
    }
}

/// <summary>What the command line asked of this run.</summary>
internal static class BenchmarkRun
{
    /// <summary>
    /// True when the run's job is Dry: <c>--job Dry</c>, <c>-j Dry</c>, or the value after <c>=</c> or <c>:</c>
    /// (<c>--job=Dry</c>, <c>-j:Dry</c>), option and value in any case.
    /// </summary>
    internal static bool IsDry { get; private set; }

    private static readonly string[] JobOptions = ["--job", "-j"];

    internal static void Read(IReadOnlyList<string> args)
    {
        for (var i = 0; i < args.Count; i++)
        {
            if (string.Equals(JobValue(args, i), "Dry", StringComparison.OrdinalIgnoreCase)) IsDry = true;
        }
    }

    private static string? JobValue(IReadOnlyList<string> args, int i)
    {
        var arg = args[i];
        foreach (var option in JobOptions)
        {
            if (string.Equals(arg, option, StringComparison.OrdinalIgnoreCase)) return i + 1 < args.Count ? args[i + 1] : null;
            if (arg.Length > option.Length && arg[option.Length] is '=' or ':'
                && arg.StartsWith(option, StringComparison.OrdinalIgnoreCase))
            {
                return arg[(option.Length + 1)..];
            }
        }

        return null;
    }
}
