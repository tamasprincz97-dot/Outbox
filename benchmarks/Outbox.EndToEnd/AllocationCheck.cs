using System.Runtime;

namespace Outbox.EndToEnd;

internal static partial class Program
{
    // Every array of the control ends here. Without it, .NET 10 may put an array on the stack, and the counter rightly shows 0.
    private static byte[]? s_allocated;

    /// <summary>
    /// The control of the allocation counter (Q22): several threads allocate a known amount between two readings of
    /// <see cref="GC.GetTotalAllocatedBytes"/>, with a collection in every round, because the counter goes wrong when the server GC
    /// changes its number of heaps. Set DOTNET_GCDynamicAdaptationMode=0, as the runs that judge allocation do.
    /// </summary>
    private static int CheckAllocations()
    {
        const int rounds = 10, threads = 8, arrays = 20_000, length = 1_000;
        // An array's header and length take 24 bytes on a 64-bit runtime.
        const long known = (long)threads * arrays * (length + 24);
        double low = double.MaxValue, high = 0;
        for (var round = 0; round < rounds; round++)
        {
            var before = GC.GetTotalAllocatedBytes(true);
            var workers = Enumerable.Range(0, threads).Select(_ => new Thread(static () =>
            {
                for (var i = 0; i < arrays; i++) Volatile.Write(ref s_allocated, new byte[length]);
            })).ToArray();
            foreach (var worker in workers) worker.Start();
            foreach (var worker in workers) worker.Join();
            GC.Collect();
            var ratio = (double)(GC.GetTotalAllocatedBytes(true) - before) / known;
            low = Math.Min(low, ratio);
            high = Math.Max(high, ratio);
        }

        var mode = Environment.GetEnvironmentVariable("DOTNET_GCDynamicAdaptationMode") ?? "not set";
        Console.WriteLine(FormattableString.Invariant(
            $"The allocation counter saw {low:P2} to {high:P2} of the known amount over {rounds} rounds (server GC {GCSettings.IsServerGC}, DOTNET_GCDynamicAdaptationMode {mode})."));
        return low >= 1 && high <= 1.01 ? 0 : 1;
    }
}
