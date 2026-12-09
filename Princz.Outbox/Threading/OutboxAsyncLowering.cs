// How the compiler lowers the async methods that carry an [AsyncMethodBuilder] attribute, set by the OutboxRuntimeAsync
// build switch (Directory.Build.targets; docs/performance/net11-runtime-async-plan-2026-12-09.md). Compiled into
// Princz.Outbox and linked into Princz.Outbox.Abstractions and benchmarks/Outbox.Comparisons, with
// RuntimeAsyncMethodGenerationAttribute.cs; the other assemblies see Princz.Outbox's copies through InternalsVisibleTo, so
// no assembly sees two (CS0436).

namespace Princz.Outbox;

/// <summary>
/// The arguments of <c>[RuntimeAsyncMethodGeneration]</c>: <see langword="true"/> lowers the method as runtime async,
/// <see langword="false"/> keeps the classic state machine and with it the method's builder. A <see langword="true"/>
/// argument makes the method runtime async even when the project has not turned runtime async on.
/// </summary>
internal static class OutboxAsyncLowering
{
#if OUTBOX_POOLED_RUNTIME_ASYNC
    /// <summary>Every pooled method except the three publishers: runtime async (OutboxRuntimeAsync=all).</summary>
    internal const bool PooledRuntimeAsync = true;
#else
    /// <summary>Every pooled method except the three publishers: classic state machine, builder kept.</summary>
    internal const bool PooledRuntimeAsync = false;
#endif

#if OUTBOX_PUBLISHER_RUNTIME_ASYNC
    /// <summary>The three shared-pool publishers: runtime async (OutboxRuntimeAsync=all or keepPooledButPublishers).</summary>
    internal const bool PublisherRuntimeAsync = true;
#else
    /// <summary>The three shared-pool publishers: classic state machine, builder kept.</summary>
    internal const bool PublisherRuntimeAsync = false;
#endif
}
