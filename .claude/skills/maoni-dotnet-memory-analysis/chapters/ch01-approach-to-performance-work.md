# Chapter 1: Approach to Performance Work
*.NET Memory Performance Analysis, lines 1–273*

## Core Idea
Decide what you optimise for, measure which factors contribute to that metric, and spend effort only where the measured impact is large.

## Frameworks and Mechanisms
- **Reading paths (20–50)**: perf-experienced readers start at Memory Fundamentals; one-off analyses start at "Know when to worry"; perf engineers new to .NET internalise GC Fundamentals, or with an urgent problem learn the tool and jump to the pause or heap-size symptoms.
- **Three perf goals (214–224)**: memory footprint (most instances per machine), throughput (most requests per time), tail latency (meet an SLA). With several, decide precedence.
- **GC is one part of the framework (226–228)**: after an upgrade, the framework may allocate or survive differently; OS or virtualisation changes also alter behaviour.
- **Don't guess, measure (230–240)**: plan measurement at product start. It must reflect production, support analysis when a metric is bad (not just detection), and measure the effect of fixes.
- **Measure enough to know where to focus (242–244)**: do not optimise only the thing a coworker mentioned.
- **Measure the impact of factors (246–264)**: record candidate factors (GC pauses and network IO via events) and compute, for requests near P95, `total GC pauses observed by those requests / total latency of those requests`. Factors for P95 can differ from P99 or P99.99.
- **Framework vs user code (266–272)**: an end product can budget memory for a known environment; a library cannot, so it must be frugal and may offer APIs that trade performance against usability.

## Key Concepts
- **Perf goal**: footprint, throughput or tail latency.
- **Impact**: the share of a perf metric attributable to one factor.

## Thresholds and Numbers
| Item | Value | Line |
|---|---|---|
| Example average request latency | < 3ms | 256 |
| Example P95 latency | around 70ms | 256 |
| GC impact meaning other factors are unaccounted for | 10% | 260 |
| End-product estimate | 128GB memory on the machine and plan to dedicate 20GB | 270 |

## Worked Example
Five requests; R1 overlaps a GC, R4 a network IO. Average under 3ms, P95 about 70ms. GC pauses inside near-P95 requests divided by their latency gives 10%: GC is minor at P95 and 90% comes from unmeasured factors.

## Anti-patterns
- **Assuming GC drives P95**: measure its impact first.
- **Detection without diagnosis data**: knowing requests/sec fell does not say why.

## Key Takeaways
1. State the perf goal and its precedence before measuring.
2. Instrument per-request latency plus factor events so impact is computable, per percentile.
3. As a library author, be frugal with memory.

## Connects To
- **Ch 3**: maps each goal to its GC metric.
- **Ch 6**: FAQ #1 expands "GC is one part of the framework".
