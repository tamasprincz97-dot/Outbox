// Dumps GC AllocationTick samples from a .nettrace as aggregated stacks: bytes, events, type, frames (leaf first).
using Microsoft.Diagnostics.Tracing;
using Microsoft.Diagnostics.Tracing.Etlx;
using Microsoft.Diagnostics.Tracing.Parsers.Clr;

var input = args[0];
var output = args[1];
var etlx = TraceLog.CreateFromEventPipeDataFile(input, Path.ChangeExtension(output, ".etlx"));
using var log = new TraceLog(etlx);
var agg = new Dictionary<(string Type, string Frames), (long Bytes, long Count)>();
double first = double.MaxValue, last = 0;
long gcs = 0, counterIntervals = 0;
double counterAlloc = 0;
foreach (var e in log.Events)
{
    if (e is GCStartTraceData) gcs++;
    if (e.EventName == "EventCounters")
    {
        var payload = e.PayloadNames.Length > 0 ? e.PayloadValue(0) : null;
        if (Environment.GetEnvironmentVariable("ANALYZER_DEBUG") == "1" && counterIntervals == 0)
            Console.WriteLine($"{e.ProviderName} {payload?.GetType()} {payload}");
        if (payload is IDictionary<string, object> outer && outer.TryGetValue("Payload", out var inner)) payload = inner;
        if (payload is IDictionary<string, object> p && p.TryGetValue("Name", out var n) && (string)n == "alloc-rate")
        {
            counterAlloc += Convert.ToDouble(p["Increment"]);
            counterIntervals++;
        }
    }
    if (e is not GCAllocationTickTraceData tick) continue;
    first = Math.Min(first, e.TimeStampRelativeMSec);
    last = Math.Max(last, e.TimeStampRelativeMSec);
    var frames = new List<string>();
    for (var s = e.CallStack(); s is not null; s = s.Caller)
    {
        var m = s.CodeAddress.FullMethodName;
        if (string.IsNullOrEmpty(m)) m = "?!" + (s.CodeAddress.ModuleName ?? "?");
        frames.Add(m.Replace('\t', ' '));
    }
    var key = (tick.TypeName ?? "?", string.Join("\t", frames));
    agg.TryGetValue(key, out var v);
    agg[key] = (v.Bytes + tick.AllocationAmount64, v.Count + 1);
}
using var w = new StreamWriter(output);
w.WriteLine($"#window_ms\t{last - first:F0}\tgc_starts\t{gcs}\tcounter_alloc_bytes\t{counterAlloc:F0}\tcounter_intervals\t{counterIntervals}");
foreach (var (k, v) in agg.OrderByDescending(p => p.Value.Bytes))
    w.WriteLine($"{v.Bytes}\t{v.Count}\t{k.Type}\t{k.Frames}");
Console.WriteLine($"{input}: {agg.Values.Sum(v => v.Bytes)} sampled bytes, {agg.Values.Sum(v => v.Count)} events, {agg.Count} distinct stacks, window {last - first:F0} ms, alloc-rate counter sum {counterAlloc:F0} over {counterIntervals} intervals");
