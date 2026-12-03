# JSON writer reuse — 2026-11-04

Status (2026-12-02): a dated record; the measurements below are unchanged. The library no longer rents its
`Utf8JsonWriter` from an object pool: `SystemTextJsonOutboxSerializer` keeps one parked writer per thread (N09,
`SystemTextJsonOutboxSerializer.cs:32-33`). The `Serialization.WriterReuse` harness probes that per-thread writer.

Follow-up implementation on PR #4's `codex/performance-options` working tree after the [stack/native allocator/library evaluation](stack-native-codec-evaluation-2026-11-04.md). That evaluation found no allocation advantage requiring a new native allocator or codec dependency. The existing JSON buffer-writing path had a smaller, directly measured opportunity: it constructed a Utf8JsonWriter for every message.

## Result

Actual-assembly measurements reduced median warmed buffer-writing allocation from **136 B/message to 0** at 512 / 8,192 / 131,072 text characters, with reflection and source-generated metadata. JSON bytes and round trips matched. This is a serializer-only result.

The `IBufferWriter<byte>` overload of [SystemTextJsonOutboxSerializer](../../Princz.Outbox/Serialization/SystemTextJsonOutboxSerializer.cs) now rents an exclusively owned writer from the existing Microsoft.Extensions.ObjectPool dependency. A finally block resets it to a private parking destination before return, releasing the caller's destination and backing memory after success or failure. Converter reentry and concurrent calls receive independent writers. A converter-disposed writer is rejected from the pool without masking the converter's original exception.

The compatibility, prepared, array, COPY and publish-after-commit Npgsql writers all call this buffer-writing overload. EF Core paths call the array-returning overloads, so this saving does not apply to those calls.

Writer options and successful JSON output are preserved. JsonSerializer flushes successful serialization before returning. Failure can leave partial output, and reset discards any unadvanced pending bytes; callers must discard a failed serialization result. The byte-array-returning overloads still allocate their returned arrays. Output-buffer growth, custom converter allocations, decoding, database and broker work remain outside the writer-reuse saving.

The pool is bounded by its standard retention policy. Warm serial calls can reuse one writer; initial creation and demand beyond retained capacity can allocate. Shared pooling introduces neither a thread-affinity requirement nor a thread-local destination reference. No native allocator, new package or stored-format change is introduced.

## Validation

The [focused tests](../../Princz.Outbox.Test/TestCases/SystemTextJsonWriterReuseTests.cs) cover configured naming/number/null behavior and exact bytes, large payloads, repeated appends to an existing destination, partial converter failures, a converter disposing its supplied writer, destination memory/advance failures, nested serialization, deterministic concurrent entry and destination/backing-array collection while the actual writer remains alive.

The final focused serializer tests passed **13/13**, and the six storage tests that failed in the first full attempt passed **6/6** in isolation using the same compiled assembly. The first full attempt was cancelled after stalling and reporting those failures; its log is retained. The clean full regression rerun then passed **232/232**, with zero failures or skipped tests, in 12.16 minutes. No production/test source changed between the stalled attempt, isolated checks and clean rerun; the latter used `--no-build --no-restore` against the same compiled assembly. The first stall's root cause was not established, so the failed/cancelled attempt remains part of the validation record.

The new [allocation harness](../../benchmarks/Outbox.Serialization.WriterReuse/README.md) invokes the real serializer assembly rather than a copied implementation. It verifies the loaded assembly's SHA256 and output/round-trip identity, uses prebuilt payloads and a grown reusable destination, and measures reflection and source-generated metadata independently in fresh processes.

The production/test build succeeded with analyzer warnings. Both isolated harness builds passed with zero warnings/errors. Full-run results: TRX; final serializer tests: TRX. The clean full command was:

```bash
dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release \
  --no-build --no-restore --blame-hang-timeout 3m --blame-hang-dump-type none \
  --logger 'console;verbosity=normal' \
  --logger 'trx;LogFileName=json-writer-regression-rerun.trx' \
  --results-directory artifacts/json-writer-reuse/validation
```

## Actual-assembly allocation comparison

.NET 10.0.14/Linux x64; actual old/new core DLLs in separate fresh processes. Each process warms 1,000 calls and measures three rounds of 10,000 calls for one prebuilt Guid/string/int event. Baseline and candidate processes alternate within each matched payload/options cell. Both load the same production-pinned Microsoft.Extensions.ObjectPool 10.0.1 asset. No builds or tests ran during measurement.

Median current-thread managed bytes per message:

| Text characters | Reflection baseline | Reflection reused writer | Generated baseline | Generated reused writer |
|---:|---:|---:|---:|---:|
| 512 | 136 | **0** | 136 | **0** |
| 8,192 | 136 | **0** | 136 | **0** |
| 131,072 | 136 | **0** | 136 | **0** |

All 12 processes completed, and every baseline/candidate output hash matched. Serialized lengths were 579 / 8,259 / 131,139 bytes. Actual Deserialize round trips passed outside allocation counters. All source-generated rounds were exactly 136 → 0 B/message. Reflection candidate first rounds recorded 96 or 12,432 bytes over 10,000 calls (0.0096 or 1.2432 B/message); both later rounds were zero in every cell. These first-round observations remain in the raw results rather than being discarded. This supports zero steady-state writer allocation in the measured shape, not zero startup or every-workload allocation.

Baseline core SHA256: `98ab0f676ac7e0a8aece549928e836c7b956f068d52c0bfd155756e16cbacc31`. Candidate core SHA256: `be96a675323d4eb7e51392dd678828d5ea5da54447ceddf4d7c7bdd513ad83c5`. Loaded ObjectPool DLL SHA256 in both: `d43e287e1a4270b8fcca0f24f2918bddd4ab28346d9fb5dfc1d2969ff58f3a20`. The harness verifies loaded binaries in-process and records its own hash, raw sample counters, runtime, output identity and retained-memory scope.

Raw result summary and provenance. Reproducible source and commands are [tracked with the benchmark](../../benchmarks/Outbox.Serialization.WriterReuse/README.md); generated binaries and raw measurements remain ignored artifacts.

## Measurement scope

Use warmed serializer-only allocation to judge this change. A zero result means no managed allocation was observed in this bounded warmed call shape, not that an entire outbox publication is allocation-free. Short timings on this cloud runner are diagnostic; no reliable throughput or competitor ranking follows from a small median difference. Retained whole-process heap/RSS includes runtime and metadata state and is not an exact writer-pool measurement.

Raw validation and measurement artifacts live under ignored `artifacts/json-writer-reuse/`. Their workspace links are not published PR artifacts; the tracked harness and this report provide the reviewable source and summarized results.
