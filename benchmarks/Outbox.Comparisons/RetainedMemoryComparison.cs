using System.Diagnostics;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace Outbox.Comparisons;

/// <summary>Separate-process diagnostic snapshots; collection occurs outside all throughput/latency measurements.</summary>
internal static class RetainedMemoryComparison
{
    internal static async Task Run(Adapter adapter, int iterations, string output)
    {
        var before = Snapshot();
        try
        {
            await adapter.Initialize();
            await Warm(adapter, iterations);
            var warm = Snapshot();
            GC.KeepAlive(adapter);
            await File.WriteAllTextAsync(Path.Combine(output, "retained-memory.json"), JsonSerializer.Serialize(new
            {
                Library = adapter.Name,
                CompletedAtUtc = DateTimeOffset.UtcNow,
                ProcessId = Environment.ProcessId,
                Runtime = RuntimeInformation.FrameworkDescription,
                OS = RuntimeInformation.OSDescription,
                ServerGC = GCSettings.IsServerGC,
                IterationsPerScenario = iterations,
                BeforeInitialization = before,
                AfterWarmup = warm,
                ManagedHeapIncreaseBytes = warm.ManagedHeapBytes - before.ManagedHeapBytes,
                PrivateMemoryIncreaseBytes = warm.PrivateMemoryBytes - before.PrivateMemoryBytes,
                WorkingSetIncreaseBytes = warm.WorkingSetBytes - before.WorkingSetBytes,
                Boundary = "One selected library in a fresh process, warm producer transactions for512B/8192B × batches1/100; live adapter and global/runtime caches retained",
                Limitations = "Forced full collection is a diagnostic snapshot only, outside throughput/latency runs. Includes runtime/JIT/provider/serializer/global pool caches; native and server resource attribution is unavailable. Process private memory and working set are host observations, not exact library sizes."
            }, new JsonSerializerOptions { WriteIndented = true }));
            Console.WriteLine($"{adapter.Name}: warm managed heap {warm.ManagedHeapBytes:N0} B; increase {warm.ManagedHeapBytes - before.ManagedHeapBytes:N0} B");
        }
        finally { await adapter.DisposeAsync(); }
    }
    private static async Task Warm(Adapter adapter, int iterations)
    {
        foreach (var bytes in new[] { 512, 8192 }) foreach (var count in new[] { 1, 100 })
        {
            await adapter.Reset(); var messages = Program.CreateMessages(count, bytes);
            for (var i = 0; i < iterations; i++) await adapter.Write(messages, true);
            await adapter.Verify(messages, iterations * count); await adapter.Reset();
        }
    }
    private static MemorySnapshot Snapshot()
    {
        var heap = GC.GetTotalMemory(true); using var process = Process.GetCurrentProcess(); process.Refresh();
        return new(heap, process.PrivateMemorySize64, process.WorkingSet64, GC.GetGCMemoryInfo().HeapSizeBytes, GC.GetGCMemoryInfo().FragmentedBytes);
    }
    private sealed record MemorySnapshot(long ManagedHeapBytes, long PrivateMemoryBytes, long WorkingSetBytes, long LastGCHeapSizeBytes, long FragmentedBytes);
}
