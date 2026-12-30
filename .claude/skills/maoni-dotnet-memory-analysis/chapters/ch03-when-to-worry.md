# Chapter 3: Know When to Worry
*.NET Memory Performance Analysis, lines 635–702*

## Core Idea
Application metrics say whether there is a problem; one GC metric chosen by perf goal, read around the problem time, says whether GC matters enough for memory analysis.

## Frameworks and Mechanisms
- **Application metrics (639–647)**: concurrent requests; average, max or P95 latency. They fluctuate with workload, so also measure contributing factors and a workload-variation metric: bytes allocated (it maps to code lines, unlike GCs).
- **Table 3 (655–661)**: Throughput → % Pause time in GC (maybe also % CPU time in GC); Tail latency → individual GC pauses; Memory footprint → GC heap size histogram.
- **When to worry (663–667)**: read GC metrics around the incident, not as a day average diluted by idle time. Small effect: work elsewhere.
- **Throughput (671–691)**: `% Pause time in GC = Elapsed time while threads are paused by the GC / Total elapsed time of the process`. % CPU time in GC also counts BGC CPU and needs CPU samples; monitor % pause first (cheap). 100% CPU during a Server GC is desired. Healthy: < 5% pause under active load.
- **Tail latency (693–697)**: correlate individual pauses with requests in the affected window and prioritize the events that contribute to the target percentile.
- **Footprint (699–701)**: if the GC heap is a small share of process memory, do not shrink it.

## Thresholds and Numbers
| Item | Value | Line |
|---|---|---|
| Pause example | 10s since the process started, and threads were paused due to the GC for 1s | 683 |
| % CPU time example | (100% * 10%) / (100% * 10% + 50% * 90%) = 18% | 687 |
| Well-behaved app | < 5% Pause time in GC | 691 |
| Not productive to concentrate on GC | 3% | 691 |
| P95 unaffected by 100ms GCs | around 50ms | 697 |

## Worked Example
Pause 10%, GC uses all 8 cores fully during pauses, user threads use 50% CPU otherwise, no BGC: % CPU time in GC = (100% x 10%) / (100% x 10% + 50% x 90%) = 18%, against 10% pause.

## Anti-patterns
- **Optimising GC at 3% pause**: halving it barely helps.
- **Chasing GC pauses without checking which requests they delayed**.

## Key Takeaways
1. Choose the GC metric by perf goal (Table 3).
2. Treat < 5% pause under load as healthy.
3. Check the GC heap's share of process memory before footprint work.

## Connects To
- **Ch 2**: total vs individual pause; GC heap vs process memory.
- **Ch 4**: collecting these metrics.
- **Ch 5**: what to do when GC matters.
