# Outbox content buffer experiment

This standalone .NET 10 BenchmarkDotNet project measures **obtain + fill exactly the
requested bytes + consume + release**, at 4,608 / 17,408 / 51,200 bytes. It adds the
uncleared ArrayPool baseline missing from the supplied PQC comparison. It does not
measure cryptography, serialization, database I/O or an asynchronous RabbitMQ publish.

```powershell
dotnet run --project benchmarks/Outbox.Buffers -c Release -- `
  --job short --warmupCount 3 --iterationCount 5 --iterationTime 200 `
  --filter '*' --exporters json markdown --artifacts artifacts/buffer-benchmarks
```

The fill is in a non-inlined method; a non-inlined, non-optimized consumer observes
the result. BenchmarkDotNet records timing uncertainty, managed allocation and GC
observations. Owners are created once in setup. Their allocation and retained memory
are excluded from per-operation allocated bytes; a zero in that column therefore
does not mean no retained memory.

`ArrayPoolCleared` clears the **whole rented array**, which can be larger than the
requested length. The normal production payload path currently returns bytes without
clearing; descriptor arrays and reference-bearing parameters are cleared. Compare
equivalent clearing policies when evaluating payload security requirements. The
[ArrayPool return contract](https://learn.microsoft.com/dotnet/api/system.buffers.arraypool-1.return?view=net-10.0)
also requires returning each rent once and stopping all access after return.

`ReusedInlineOwner` embeds a fixed 51,200-byte field even for the smaller requests.
`ReusedManagedOwner` owns an exact-size array; both amortize allocation. InlineArray
removes the separate array object but does not remove the containing owner's GC heap
or lifetime. `MemoryPoolShared` includes its per-rent ownership wrapper.

`BoundedStackalloc` and `InlineLocalUninitialized` are synchronous experiments using
`SkipLocalsInit` and an explicit bound. They do not justify a 50 KiB production stack
allocation policy. A stack buffer cannot outlive its method or back an outstanding
async publish; [Microsoft's span/Memory ownership guidance](https://learn.microsoft.com/dotnet/standard/memory-and-spans/memory-t-usage-guidelines)
describes the async lease boundary.

The native rows use `NativeMemory.Alloc/Free`, the platform allocator, **not mimalloc**.
The user's supplied PQC mimalloc/NativeBuffer table is not relabeled as an Outbox
measurement. A production native owner would additionally need MemoryManager and
safe ownership/pinning integration; no such replacement is introduced here.

The production decision remains the owned ArrayPool batch until an end-to-end
alternative preserves variable-size ownership and improves the relevant workload.
Reusable managed worker buffers are the first alternative to consider for bounded
fixed-size slots. The [publisher comparison](../../docs/reviews/2026-10-31-library-comparison-results.md#publishers-final)
measures the larger transport/serialization boundary separately.

## Observed results, 2026-10-31

AMD Ryzen 9 9900X, Windows 11, .NET 10.0.10, BenchmarkDotNet 0.15.8, one process launch
per case, three warmups and five 200 ms measurements. These are local short-job
means, not portable timing guarantees. No test suite or other benchmark ran alongside.
The installed microbenchmarking skill contains its main checklist but its referenced
guides are absent; the saved executed BDN report provides the actual job/runtime and
diagnoser settings. The fill workload is deliberately simpler than copying a real
signature, so absolute timings must not be compared directly with the supplied PQC table.

| Obtain + fill + release | 4,608 bytes ns | 17,408 bytes ns | 51,200 bytes ns | Managed B/op |
| --- | ---: | ---: | ---: | ---: |
| ArrayPool uncleared, current policy | 26.95 | 97.95 | 276.46 | 0 |
| ArrayPool cleared on return | 56.76 | 194.96 | 501.94 | 0 |
| Reused managed array owner | 24.52 | 62.26 | 265.05 | 0 |
| Reused InlineArray owner | 24.87 | 92.52 | 271.11 | 0 |
| Bounded stackalloc, SkipLocalsInit | 25.27 | 92.60 | 269.41 | 0 |
| Uninitialized InlineArray local | 28.45 | 91.01 | 268.84 | 0 |
| Reused NativeMemory owner | 29.65 | 93.42 | 164.00 | 0 |
| NativeMemory allocate/free per call | 41.29 | 143.42 | 330.28 | 0 |
| MemoryPool.Shared | 23.45 | 99.48 | 283.37 | 24 |
| New managed array | 79.36 | 273.58 | 674.84 | size + 24 |

The native large-buffer cell merits investigation only if the real workload needs
it. One launch per method does not resolve address alignment, cache placement or
cross-process frequency effects. Per-call native allocation did not improve this
baseline. The InlineArray owner retains 50 KiB at all three sizes; a reusable array
retains the requested size. Small means across different cases should not be read as
a stable ranking when they differ by only a few nanoseconds.

Saved evidence: [complete timing/errors/GC report](results/ContentBufferBenchmarks-report-github.md),
[raw BenchmarkDotNet JSON](results/ContentBufferBenchmarks-report-full-compressed.json),
[CSV](results/ContentBufferBenchmarks-report.csv), and [source hashes](results/source-hashes.json).
