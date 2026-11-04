# JSON writer reuse allocation probe

This .NET 10 executable calls the actual library's
`SystemTextJsonOutboxSerializer.Serialize<T>(T, IBufferWriter<byte>)`. It does not
copy the serializer implementation. It references the same centrally pinned
`Microsoft.Extensions.ObjectPool` package as the library. The default
project reference uses the current library; `BaselineAssemblyPath` selects an
actual preserved DLL. Every invocation checks the loaded DLL's SHA256.

Each fresh process measures one combination: reflection or source-generated
options, and a 512/8192/131072-character ASCII string alongside a Guid and int.
It reuses the event, options, serializer, and one grown `ArrayBufferWriter<byte>`
with `ResetWrittenCount()`. After 1000 warmup calls, three rounds each measure
10000 calls. Actual deserialization roundtrips and serialized-output hashes are
checked outside allocation counters.

## Reproduce

Preserve the actual baseline `Princz.Outbox.dll` before rebuilding the candidate.
Keep its source/build provenance and SHA256. Do not infer which source a DLL
contains from its filename. Use absolute baseline and artifact paths.

From the repository root, build the two harnesses into separate ignored output
directories. A baseline directory must exist and contain the preserved DLL:

```bash
probe="$PWD/benchmarks/Outbox.Serialization.WriterReuse/Outbox.Serialization.WriterReuse.csproj"
results="$PWD/artifacts/json-writer-reuse"
baseline="$results/baseline/Princz.Outbox.dll"

dotnet build "$probe" -c Release -p:RunAnalyzers=false \
  -p:BaselineAssemblyPath="$baseline" --artifacts-path "$results/build-baseline"
dotnet build "$probe" -c Release -p:RunAnalyzers=false \
  --artifacts-path "$results/build-candidate"
```

Once competing tests/builds/benchmarks have stopped, run all cells sequentially.
Each `dotnet` invocation is a fresh process. SHA256 is computed from the actual
DLL copied beside the harness, then independently verified inside that process:

```bash
for label in baseline candidate; do
  app="$results/build-$label/bin/Outbox.Serialization.WriterReuse/release"
  dll_hash=$(sha256sum "$app/Princz.Outbox.dll" | cut -d' ' -f1)
  for options in reflection generated; do
    for chars in 512 8192 131072; do
      dotnet "$app/Outbox.Serialization.WriterReuse.dll" \
        --label "$label" --options "$options" --chars "$chars" \
        --expected-assembly-sha256 "$dll_hash" \
        --output "$results/results/$label-$options-$chars.json"
    done
  done
done
```

Archive source snapshots, DLLs and their SHA256 values, build logs, and result
JSON under `artifacts/json-writer-reuse`. Those raw artifacts are ignored by Git.
Do not commit generated binaries or measurement output here.

## Interpretation

Thread allocation is the primary warm-loop metric. Process-wide allocation can
include runtime activity. Setup, output growth, and roundtrip checks are excluded;
this is not total producer allocation. Other serialization overloads and custom
converters are not measured. Warmup is a fixed count; later runtime initialization
can still appear in the first measured round. Keep all three raw values alongside
their median rather than subtracting those allocations or claiming that every
call in every round allocated nothing.

Retained samples are process-wide live managed memory after full collections.
They include the event string, output capacity, warmed JSON metadata, any writer
pool, and harness/runtime state. They do not attribute exact serializer-only or
per-message retained memory. An allocation reduction can retain a writer/pool.

Elapsed milliseconds document these short runs; they do not establish a
production throughput improvement. ASCII messages do not cover all production
payloads. Compare the exact binary hashes, runtime, options, output length/hash,
and warmup/iteration counts recorded in each JSON result. ObjectPool's actual
loaded assembly path, SHA256 and file version are also recorded; compare the
same package version rather than resolving it from a different shared runtime.
