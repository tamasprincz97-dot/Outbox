# Patterns & Techniques: Pro .NET Benchmarking

## Sterile Run
**When to use**: Every measurement.
**How**: Release build, no debugger, run from a terminal, close apps, AC power with the High performance plan, exclude the work directory from antivirus.
**Trade-offs**: Less like production; pair it with telemetry (Ch 2, 3).

## JIT-Proof Harness
**When to use**: A hand-written benchmark without BenchmarkDotNet.
**How**: Keep loop counts and inputs in fields; consume results into a cheap sink; use `NoInlining` on every candidate; use a consistent loop style; give each benchmark its own process; unroll nanosecond operations manually.
**Trade-offs**: Lots of boilerplate; prefer BDN (Ch 2, 7).

## Overhead Subtraction
**When to use**: Operation cost is comparable to the loop cost.
**How**: Time an empty loop with the same shape and subtract it (BDN subtracts an empty method with the same signature).
**Trade-offs**: Results near zero are untrustworthy; BDN warns about them (Ch 2, 6).

## Warm-up to Steady State
**When to use**: Measuring warmed performance.
**How**: Iterate until times stop decreasing and start fluctuating. Usually 4–5 iterations, 10 to be safe, more for big apps.
**Trade-offs**: Hides cold-start cost; measure that separately in fresh processes (Ch 2, 5).

## Pilot Experiment
**When to use**: Choosing invocations per iteration.
**How**: Start at 1 and double until the iteration lasts ≥ 100 ms (1 s is better).
**Trade-offs**: Costs some time up front; never compute the count from one noisy call (Ch 4).

## Optional Stopping on Convergent Metrics
**When to use**: Deciding the iteration count.
**How**: Stop when, e.g., standard error < target. Cap at about 100 iterations, then inspect the distribution.
**Trade-offs**: Never stop on p-values (that inflates Type I errors) (Ch 4).

## Distribution-First Analysis
**When to use**: Reading any result.
**How**: Plot a histogram or density; check the mvalue; split into full / without outliers / outliers; report mean, median, StdDev, quantiles, n.
**Trade-offs**: Multimodality detection needs n ≥ 30–40 (Ch 4).

## Threshold Comparison
**When to use**: A vs B, or before vs after.
**How**: Welch or Mann–Whitney plus a relative or absolute threshold (equivalence/TOST), α ≤ 0.01, repeated on several samples, Holm–Bonferroni for many tests.
**Trade-offs**: A higher threshold misses small effects (Ch 4).

## Input-Space Sweep
**When to use**: Code with branches or memory access.
**How**: Best case (constant), worst case (random, new line on every access), realistic data; working sets at L1/L2/L3/beyond; include non-power-of-two sizes.
**Trade-offs**: More benchmarks to run; rankings may flip, which is the point (Ch 7, 8).

## Cache-Fair Warm Setup
**When to use**: A warmed-up test that must not run on an artificially hot cache.
**How**: Pre-allocate states totalling ≥ 10× the CPU cache and visit them through a random index list.
**Trade-offs**: Memory cost (Ch 5).

## Ultimate GC Collect
**When to use**: Between measurements of allocating code.
**How**: `GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();`
**Trade-offs**: Within an iteration, GC is real cost; don't exclude it (Ch 8).

## Throw Helper
**When to use**: A hot method containing a `throw`.
**How**: Move the throw into a separate, non-inlined method that always throws.
**Trade-offs**: None significant (Ch 7).

## Branchless Rewrite
**When to use**: An unpredictable branch on random data.
**How**: Use arithmetic (`counter += x >> 7`) or a pattern the JIT turns into `cmov`.
**Trade-offs**: Can be slower on predictable data; benchmark per runtime (Ch 7).

## Break the Dependency Chain
**When to use**: Serial reductions (`sum +=`).
**How**: Unroll into several independent accumulators.
**Trade-offs**: FP results change (no associativity) (Ch 7).

## Padding Against False Sharing
**When to use**: Per-thread counters.
**How**: Space them more than 64 B apart (array stride or padding fields).
**Trade-offs**: Memory; layout can still shift (Ch 8).

## Performance-Driven Development
**When to use**: Planned optimizations, risky features, refactors.
**How**: Goals → isolated parameterized test → explore the space → asserts before changes → "play with status" (comment out / inject Sleep).
**Trade-offs**: Expensive; use selectively (Ch 5).

## Two-Revision Upgrade Check
**When to use**: Runtime or library upgrades.
**How**: Builds differing in one component, dozens of suite runs, rank by delta (variance first), manual review of the top tests.
**Trade-offs**: About 1 in 100 flagged tests is real (Ch 5).

## Automated Investigation
**When to use**: A red performance test.
**How**: Auto-report (commits, authors, history), auto-bisect (log₂N), before/after profiler snapshots, stage-by-stage comparison.
**Trade-offs**: Infrastructure investment (Ch 5).
