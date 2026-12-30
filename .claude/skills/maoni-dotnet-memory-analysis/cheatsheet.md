# Cheatsheet: .NET Memory Performance Analysis

## Decision rules
| Symptom or situation | Action | Why | Ch |
|---|---|---|---|
| Starting any perf work | Name the goal: footprint, throughput or tail latency | The goal picks the GC metric | 1, 3 |
| Latency SLA missed | Compute GC pause share of requests near the target percentile | GC may be a minor factor | 1 |
| % pause in GC < 5% under load | Work elsewhere | Well-behaved range; halving 3% gains little | 3 |
| GC pauses near a tail-latency incident | Correlate pause intervals with request timing in the affected window | Prioritize pauses with measured impact on the SLO | 3 |
| Footprint goal | Compare process private bytes with GC heap committed | Non-GC memory may dominate | 2, 3 |
| Many GCs | Measure allocations; read Trigger Reason | Frequency comes from what dies | 5 |
| Trigger Reason mostly AllocLarge | Cut LOH allocations | Each LOH budget exhaustion is a gen2 GC | 2, 5 |
| Trigger Reason Induced (2NI) | Find caller via GCTriggered stacks, remove it | Most common cause of mostly full blocking GCs | 5, 6 |
| Long pauses | Check gen2 PromotedMB trend for a leak first | A leak guarantees growing work | 5 |
| Blocking gen2 (2N) on big heap | Read Condemned Reasons and MemoryLoad before snapshotting | Usually memory load or gen2 fragmentation | 5 |
| Ephemeral promotion jumps | Find old-gen holders (Generational Aware, MarkOldGen); null references | Old objects keep young ones alive | 5 |
| Long GC, normal Promoted | Stop trigger, CPU Stacks for all processes | GC lacked CPU | 5 |
| Suspend Msec near Pause Msec | Stop on suspension, ThreadTime (or Default) kernel events | Long suspension is definitive | 5, 6 |
| Peak large, After normal | Accept, or cap gen0 with GCGen0MaxBudget | Too much gen0 allocation per GC | 5 |
| After large, low fragmentation | Leak investigation with heap snapshot diffs | Roots hold data | 5, 6 |
| After large, gen0 mostly fragmentation | GCHandle trace, Pinned Stacks | Long-lived scattered pins | 5 |
| Gen2 Frag % on BGC entry 70% or 80% | Set GCConserveMemory | BGC free list unused | 5 |
| Heap explainable but too big | Container limit, GCHeapHardLimit(Percent), lower GCHighMemPercent | GC reacts sooner | 5 |
| Regression after .NET upgrade | Check 2N GCs, then allocation volume, then diff traces | Libraries change more than GC | 6 |
| LOH Allocation Pause table not empty | Cut LOH allocations | Threads blocked by LOH allocation during BGC | 4 |
| Long BGC pause | Events view: which of the two suspensions is long, then CPU Stacks on that range | GCStats sums both pauses | 5 |
| MarkOldGen very unbalanced across Server GC heaps | Upgrade to .NET 5 or later | .NET 5 balances OldGen marking | 5 |
| Need committed bytes | Use Peak MB, or GetGCMemoryInfo | After omits the unused gen0 budget | 5 |
| Allocation stacks dominated by collection Resize | Set a larger initial capacity | Resize allocations disappear | 5 |

## Choices
| Choice | Pick the first when | Pick the second when | Ch |
|---|---|---|---|
| % pause vs % CPU time in GC | Default throughput monitoring (cheap) | Many BGCs on a CPU-saturated app | 3 |
| Events vs counters | Diagnosing (every GC) | Monitoring only (sampled) | 4, 6 |
| PerfView vs dotnet trace | Windows, machine-wide | Linux, one running process | 4 |
| Freeze on vs off in heap snapshot | Development, accurate picture | Production, no full blocking pause | 5 |
| ThreadTime vs Default kernel events | Need exact waits of SuspendEE | ThreadTime perturbs the app | 5 |
| Workstation vs Server GC | Process shares the machine | Dominant process with many threads | 2 |
| BGC vs full blocking for gen2 | Pause time matters (default) | Heap must shrink (high memory load) | 2 |

## Formulas
- GC impact of P95 = total GC pauses observed by those requests / total latency of those requests (Ch 1)
- % Pause time in GC = elapsed time paused by GC / total elapsed time (Ch 3)
- % CPU example: (100% x 10%) / (100% x 10% + 50% x 90%) = 18% (Ch 3)
- Allocation until next GC = NumHeaps x FinalYoungestDesired, e.g. 12 x 9,830,400 = 117 MB (Ch 5)
- After MB = Gen0 + Gen1 + Gen2 + LOH (Ch 5)
- SizeBefore = ObjSpaceBefore + FreeListSpaceBefore + FreeObjSpaceBefore; fragmentation = FreeListSpaceBefore + FreeObjSpaceBefore (Ch 5)
- GCConserveMemory ≈ (100% - desired frag%) / 10%; 70% → 3, 20% → 8 (Ch 5)
- Committed − post-GC heap ≈ gen0 budget; 32 heaps x 50 MB = 1.6 GB (Ch 2)

## Thresholds
- High memory load: 90% (< 80 GiB), between 90% and 97% (larger) (Ch 2)
- LOH: >= 85000 bytes (Ch 2)
- Bookkeeping: roughly 1% of heap (Ch 2)
- Healthy pause: < 5% (Ch 3)
- AllocationTick: about every 100KB (Ch 5)
- Max Dump K Objs: at least 10x default (250) (Ch 5)
- Gen2 frag on BGC entry: fine up to 15%; bad at 70% or 80% (Ch 5)
- Suspension: normally way under 1ms; 10s or 100s of ms is definitive (Ch 6)
- GCStats long-pause tables: > 200ms (Ch 4)

## Never
- Never read heap size on a timer; use GC entry/exit (Ch 2).
- Never call fragmentation a leak (Ch 2).
- Never diagnose a leak from one snapshot (Ch 5).
- Never treat "% Time in GC" as an average (Ch 6).
- Never diff runs of equal duration instead of equal work (Ch 4).
- Never set GCGen0MaxBudget casually (Ch 5).
- Never induce full blocking GCs routinely in production (Ch 2, Ch 6).
