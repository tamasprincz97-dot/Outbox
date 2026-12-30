# Cheatsheet — Pro .NET Memory Management (2nd Ed.)

## Symptom → first move
| You see | Probably | Do |
|---|---|---|
| Private bytes grow, `gc-heap-size` flat | Native leak (or a loader-heap leak) | PerfView OS Heap / VirtAlloc stacks; check the assembly count (Ch 4) |
| GC heap grows across compacting gen2 GCs | Managed leak | Take 2 gcdumps, diff, follow root paths (Ch 8) |
| GC heap grows, then drops after a gen2 GC | Not a leak | Leave it; don't "fix" with GC.Collect (Rule 7) |
| High `time-in-gc` with many gen2 GCs | Mid-life crisis, or finalizers | GCStats condemned reasons; Gen 2 Object Deaths (Rule 18) |
| `# Induced GC` > 0 | `GC.Collect` / `AddMemoryPressure` | GC/Triggered stacks or `dotnet-gcmon` (Rule 20) |
| Long pause but short GC | Slow EE suspension | Suspension > 1 ms → find the blocking thread (Rule 17) |
| LOH Frag % high, memory climbs | Large temporary arrays | ArrayPool; CompactOnce as a last resort (Rule 19) |
| Gen0 survivors stuck, demotion | Pinning | Pinning-at-GC stacks; move to POH (Rule 22) |
| OOM with free RAM | Address-space or commit exhaustion, fragmentation | 64-bit, pooling, VMMap; not GC.Collect (Ch 6) |
| Container OOM-killed | Heap above the 75% hard limit, or native memory | `GCHeapHardLimit*`, `GCConserveMemory`, DATAS (Ch 11) |

## Decision rules
- **Struct or class?** Struct for small, data-centric types on hot paths or in large collections, once measurement shows the area matters. Pass by `in`/`ref` when it is large; prefer `readonly struct`. Class when it is shared, polymorphic, or long-lived and mutated (Rule 8).
- **Where should the buffer live?** ≤ ~1 KB and synchronous → `stackalloc`. Bigger or frequent → `ArrayPool`. Long-lived and pinned → POH. Async → `Memory<T>`, because `Span<T>` is illegal across `await` (Rules 14–16).
- **String building?** 2–3 parts → `+`. Loops → `StringBuilder`. Hot path → interpolation handler or `String.Create` (368 B → 56 B).
- **Should you call GC.Collect?** Only after a rare batch churn, after warm-up, before benchmarks, in tests, or for a one-shot LOH compaction (Rule 20).
- **Finalizer?** No. Use `SafeHandle` plus `Dispose`; finalizers are ~40× slower to allocate and survive one extra GC (Rules 25–26).
- **Leak?** Only when memory grows *despite* compacting gen2 GCs (Rule 7).
- **Tune knobs?** Only after measuring (Rules 5–6). Fix allocations before you touch GC settings.

## GC mode chooser (Rule 23)
- Many processes on one box, containers with small limits, or a saturated machine → **Workstation** (concurrent unless you need batch throughput).
- Interactive UI → **Background Workstation** (the default).
- Dedicated server and latency matters → **Background Server** (ASP.NET default). If memory is tight → add **DATAS** (`GCDynamicAdaptationMode=1`; post-book note: on by default for Server GC since .NET 9) or `GCHeapCount`/`GCConserveMemory`.
- Throughput-only batch jobs → **non-concurrent Server**.
- One logical CPU → Workstation is forced.
- Temporary low-latency window → `SustainedLowLatency`, or `TryStartNoGCRegion` (Rule 24).

## Thresholds & defaults
| Item | Value |
|---|---|
| LOH threshold | ≥ 85,000 B (`GCLOHThreshold` can only raise it) |
| Minimum object | 24 B (64-bit) / 12 B (32-bit) |
| Cache line / page | 64 B / 4 KB; allocation granularity 64 KB on Windows |
| Card / brick (64-bit) | 256 B / 4 KB |
| Regions (.NET 7+) | basic 4 MB, large 32 MB; `DOTNET_GCName=clrgc.dll` reverts to segments |
| Allocation quantum | ~8 KB |
| AllocationTick sampling | every ~100 KB per heap |
| Container heap limit | 75% of the memory limit (min 20 MB) |
| High memory load | 90% (up to 97% on > 80 GB machines) |
| Provisional mode | gen2 > 50% of the heap and > 10% fragmented under high load |
| GCConserveMemory N | fragmentation cap (10 − N)/10; 7 gives 30% |
| Healthy GC cost | a few % of time; sustained > 10% CPU is alarming |
| Suspension | normally ≪ 1 ms; > 1 ms is suspicious |
| LOH compaction | ~100–200 ms per few hundred MB of survivors |
| Max object | 2 GB (`gcAllowVeryLargeObjects` lifts it for arrays) |
| Thread stack default | 1 MB (32-bit) / 4 MB (64-bit, Linux varies) |

## Tool picker
| Need | Tool |
|---|---|
| Live trends | `dotnet-counters monitor/collect` (System.Runtime) |
| GC events & stats | `dotnet-trace --profile gc-collect` → PerfView GCStats; `dotnet-gcmon` |
| Allocation sources | `dotnet-trace --profile gc-verbose`, PerfView GC Heap Alloc Stacks |
| Heap graph / leak diff | `dotnet-gcdump`, PerfView heap snapshot |
| Deep heap inspection | `dotnet-dump analyze` / WinDbg + SOS: `dumpheap -stat`, `gcroot`, `eeheap -gc`, `finalizequeue`, `gchandles` |
| Micro-benchmarks | BenchmarkDotNet with `[MemoryDiagnoser]` |
| Production-safe (Windows) | PerfView `/GCCollectOnly` (~200 MB/day); never `.NET Alloc` in prod |

## Tells & smells
- Averages without percentiles → misleading; bimodal data needs splitting (Ch 3).
- PerfMon "Gen 0 heap size" is the budget, not the size (Ch 5).
- `IsAlive` followed by `Target` → a race; use `TryGetTarget` (Ch 12).
- `foreach` over `IEnumerable<T>` that is really a `List<T>` → a boxed enumerator (Ch 6).
- Lambda capturing locals in a hot loop → a display-class allocation on every call (Ch 6).
- Assigning null to locals "to help the GC" is pointless in optimized code (Ch 8).
- An object or DateTime field silently switches a struct to Auto layout (Ch 13).
