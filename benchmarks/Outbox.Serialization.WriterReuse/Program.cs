using CommunityToolkit.Diagnostics;
using System.Buffers;
using System.Diagnostics;
using System.Reflection;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.ObjectPool;
using Princz.Outbox;

var argsByName = new Dictionary<string, string>(StringComparer.Ordinal);
for (var i = 0; i < args.Length; i += 2)
{
    if (i + 1 == args.Length || !args[i].StartsWith("--", StringComparison.Ordinal))
        ThrowHelper.ThrowArgumentException("Arguments must be --name value pairs.");
    argsByName.Add(args[i], args[i + 1]);
}
string Required(string name) => argsByName.TryGetValue(name, out var value) ? value : ThrowHelper.ThrowArgumentException<string>($"Missing {name}");

var label = Required("--label");
var optionsMode = Required("--options");
var characterCount = int.Parse(Required("--chars"));
if (characterCount is not (512 or 8192 or 131072)) ThrowHelper.ThrowArgumentException("Unexpected payload size.");
var outputPath = Path.GetFullPath(Required("--output"));
var expectedAssemblyHash = Required("--expected-assembly-sha256");
var serializerAssembly = typeof(SystemTextJsonOutboxSerializer).Assembly;
var objectPoolAssembly = typeof(DefaultObjectPool<>).Assembly;
var actualAssemblyHash = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(serializerAssembly.Location)));
if (!actualAssemblyHash.Equals(expectedAssemblyHash, StringComparison.OrdinalIgnoreCase))
    ThrowHelper.ThrowInvalidOperationException($"Loaded assembly hash mismatch: {actualAssemblyHash}");

const int warmupCount = 1000;
const int measuredCount = 10000;
const int roundCount = 3;
var payload = new ProbeEvent
{
    Id = Guid.Parse("a1b2c3d4-e5f6-7890-abcd-ef1234567890"),
    Text = new string('x', characterCount),
    Number = 42
};
var jsonOptions = optionsMode switch
{
    "reflection" => new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase },
    "generated" => new JsonSerializerOptions
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        TypeInfoResolver = ProbeJsonContext.Default
    },
    _ => ThrowHelper.ThrowArgumentException<JsonSerializerOptions>("--options must be reflection or generated")
};
var serializer = new SystemTextJsonOutboxSerializer(jsonOptions);
var destination = new ArrayBufferWriter<byte>();
var retainedBeforeWarmup = CollectRetained();

for (var i = 0; i < warmupCount; i++) SerializeOnce();
VerifyRoundtrip();
var serializedByteCount = destination.WrittenCount;
var serializedHash = Convert.ToHexStringLower(SHA256.HashData(destination.WrittenSpan));
var retainedAfterWarmup = CollectRetained();
var rounds = new List<RoundResult>(roundCount);
for (var round = 0; round < roundCount; round++)
{
    var threadBefore = GC.GetAllocatedBytesForCurrentThread();
    var processBefore = GC.GetTotalAllocatedBytes(precise: true);
    var started = Stopwatch.GetTimestamp();
    for (var i = 0; i < measuredCount; i++) SerializeOnce();
    var elapsed = Stopwatch.GetElapsedTime(started);
    var threadAllocated = GC.GetAllocatedBytesForCurrentThread() - threadBefore;
    var processAllocated = GC.GetTotalAllocatedBytes(precise: true) - processBefore;
    // Verification and result-object construction stay outside allocation counters.
    VerifyRoundtrip();
    if (destination.WrittenCount != serializedByteCount ||
        Convert.ToHexStringLower(SHA256.HashData(destination.WrittenSpan)) != serializedHash)
        ThrowHelper.ThrowInvalidOperationException("Output changed between rounds.");
    rounds.Add(new RoundResult(round + 1, measuredCount, threadAllocated,
        (double)threadAllocated / measuredCount, processAllocated,
        (double)processAllocated / measuredCount, elapsed.TotalMilliseconds));
}
var retainedAfterMeasurement = CollectRetained();
GC.KeepAlive(serializer);
GC.KeepAlive(jsonOptions);
GC.KeepAlive(payload);
GC.KeepAlive(destination);

var result = new
{
    label,
    measuredAtUtc = DateTimeOffset.UtcNow,
    runtime = RuntimeInformation.FrameworkDescription,
    os = RuntimeInformation.OSDescription,
    architecture = RuntimeInformation.ProcessArchitecture.ToString(),
    processorCount = Environment.ProcessorCount,
    serverGc = GCSettings.IsServerGC,
    serializerAssemblyPath = serializerAssembly.Location,
    serializerAssemblySha256 = actualAssemblyHash,
    serializerAssemblyVersion = serializerAssembly.GetName().Version?.ToString(),
    objectPoolAssemblyPath = objectPoolAssembly.Location,
    objectPoolAssemblySha256 = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(objectPoolAssembly.Location))),
    objectPoolAssemblyVersion = objectPoolAssembly.GetName().Version?.ToString(),
    objectPoolFileVersion = FileVersionInfo.GetVersionInfo(objectPoolAssembly.Location).FileVersion,
    harnessAssemblySha256 = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(Assembly.GetExecutingAssembly().Location))),
    optionsMode,
    payloadCharacterCount = characterCount,
    payloadShape = "Guid Id, ASCII string Text, int Number; same event reused",
    serializedByteCount,
    serializedSha256 = serializedHash,
    destinationCapacity = destination.Capacity,
    warmupCount,
    rounds,
    roundtripVerified = true,
    allocationScope = "Actual SystemTextJsonOutboxSerializer.Serialize<T>(T, IBufferWriter<byte>); synchronous warm loop with one pre-grown reusable ArrayBufferWriter<byte>.ResetWrittenCount(); event/options/output reused; excludes output growth, setup, deserialization checks and result writing. Thread allocations are primary; process-wide values can include runtime activity.",
    retainedBeforeWarmup,
    retainedAfterWarmup,
    retainedAfterMeasurement,
    retainedScope = "Process-wide live managed bytes after full collections. Includes event string, reusable output capacity, warmed JSON metadata, any writer pool, harness/runtime state. Differences do not attribute exact per-message or serializer-only retained memory. Same objects remain rooted at each sample.",
    timingScope = "Elapsed milliseconds only document this short run; no throughput or speed claim. Payload represents ASCII rather than a diverse production workload."
};
Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
File.WriteAllText(outputPath, JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true }));
Console.WriteLine($"{label}: {optionsMode}, {characterCount} chars, {string.Join(", ", rounds.Select(r => r.ThreadBytesPerMessage))} thread B/message; roundtrip passed");

void SerializeOnce()
{
    destination.ResetWrittenCount();
    // This calls the real method in the hash-checked baseline/candidate assembly.
    serializer.Serialize(payload, destination);
}

void VerifyRoundtrip()
{
    var recovered = (ProbeEvent?)serializer.Deserialize(destination.WrittenSpan, typeof(ProbeEvent), serializer.Format, OutboxContentEncoding.None);
    if (recovered is null || recovered.Id != payload.Id || recovered.Text != payload.Text || recovered.Number != payload.Number)
        ThrowHelper.ThrowInvalidOperationException("Actual serializer roundtrip failed.");
}

RetainedSample CollectRetained()
{
    GC.Collect();
    GC.WaitForPendingFinalizers();
    GC.Collect();
    var liveBytes = GC.GetTotalMemory(forceFullCollection: true);
    var info = GC.GetGCMemoryInfo();
    GC.KeepAlive(serializer);
    GC.KeepAlive(jsonOptions);
    GC.KeepAlive(payload);
    GC.KeepAlive(destination);
    return new RetainedSample(liveBytes, info.HeapSizeBytes, info.FragmentedBytes);
}

public sealed class ProbeEvent
{
    public Guid Id { get; set; }
    public string Text { get; set; } = "";
    public int Number { get; set; }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(ProbeEvent))]
internal partial class ProbeJsonContext : JsonSerializerContext;

internal sealed record RoundResult(int Round, int Messages, long ThreadAllocatedBytes,
    double ThreadBytesPerMessage, long ProcessAllocatedBytes, double ProcessBytesPerMessage,
    double ElapsedMilliseconds);
internal sealed record RetainedSample(long LiveManagedBytes, long HeapSizeBytes, long FragmentedBytes);
