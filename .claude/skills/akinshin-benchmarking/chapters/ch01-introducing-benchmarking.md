# Chapter 1: Introducing Benchmarking

## Core Idea
A benchmark is an experiment whose result is a **distribution** over a performance space (code × environment × input), not a single number. Plan the investigation, know why you are measuring, and always find the bottleneck before trusting or acting on a result.

## Frameworks Introduced
- **Performance Investigation Plan (5 steps)**: (1) Define problems and goals, (2) Pick metrics, (3) Select approaches and tools, (4) Perform an experiment to get the results, (5) Complete the analysis and draw conclusions.
  - When to use: every investigation. It contains all five steps whether you name them or not, and skipping step 1 leads to random optimization.
  - How: write the goal down and keep it visible. Choose metrics that match the goal (latency and throughput can move in opposite directions). State the target conditions: load level, threading, concurrency, RAM. Pick the summary statistic (mean, median, p95). Collect each metric several times.
- **Benchmarking Goals**: Performance analysis (comparing libraries or algorithms, tuning parameters, checking the impact of a change, proof of concept, regression analysis), Benchmarks as a marketing tool, Scientific interest, Benchmarking for fun ("performance golf").
- **"Black marketing" tricks** (recognize them, never use them): Yellow headers, Unreproducible research, Selected measurements, Specific environment, Selected scenarios.
- **Benchmark Requirements**: **Repeatability** (the most important), **Verifiability and Portability**, **Non-Invading Principle** (minimize the observer effect), **Acceptable Level of Precision**, **Honesty**.
- **Performance Space / Performance Model**: SourceCode × Environment × InputData → Distribution. An investigation infers the shape of this space from a few sampled points.
- **The Bad, the Ugly and the Good**:
  - *Bad*: the results are unreliable or unclear, because the benchmark measures something other than what you intended.
  - *Ugly*: the results are hard to verify but may be correct.
  - *Good*: the source code is trustworthy, the results are correct, and the conclusions are explained and verified.
- **The Bottlenecks Rule** (Federico Lois, Pareto applied recursively): 20% of code consumes 80% of the resource; 4% consumes 64%; 0.8% consumes 51.2%.

## Key Concepts
- **Performance distribution**: the full set of measured values. It is never one number.
- **Observer effect**: the act of measuring changes what you measure. A tracing profiler can double the run time.
- **Bottleneck**: the limiting factor of the benchmark. You cannot explain a result without it.
- **Latency vs throughput**: the duration of one invocation vs the number of invocations per second.
- **Repeatability**: repeated runs give results close enough to each other.
- **Hot method**: a method that is called frequently or consumes a significant share of time.
- **Iterative metrics**: start with a coarse metric (latency), then follow the cause (GC, then allocated bytes per second, then the count of `int[]` allocations).

## Mental Models
- **Match the tool to the duration**: about 10 s, a physical stopwatch is fine. About 100 ms, use a timestamping API. About 100 µs, use a high-resolution timestamp. About 100 ns, repeat the operation many times per measurement.
- **Use the combined approach**: monitoring finds the slow scenario, profiling finds the hot methods, benchmarks pick the fastest implementation, and CI performance tests keep it that way.
- **Think of every surprising number as a methodology bug until proven otherwise.** Have a credible theory for every result.
- **Treat asymptotics as limiting behavior only.** O(N) can lose to O(N²) at small N because of constants, caches and GC.

## Anti-patterns
- **"The profiler shows A beats B, so use A everywhere"**: A may only win for the input pattern you tested. Explain why it wins, then test other data patterns.
- **Ad hoc timestamp logging to find hotspots**: the logging I/O becomes the bottleneck (90% of the time spent writing logs). Use a sampling profiler.
- **"Language X is faster than Y"**: languages have no performance. Only a toolchain, environment and input do.
- **Looking only at the mean**: six distributions can all have mean 100 (uniform, normal, bimodal with nothing at 100, trimodal) and behave nothing alike.
- **Optimizing a method that takes 0.01% of the time**: profile first.
- **Extrapolating** from one environment, input or runtime to the general case.

## Worked Example
**Rider "Find Usages" regression.** An integration test's duration went from about 10 s to about 20 s. The cause was copy-pasted code that doubled the work.
1. *Goal*: restore the old duration.
2. *Metric*: wall-clock time of the scenario.
3. *Tool*: the effect is 2× on a 10-second scale, so the author confirmed the fix with a wristwatch stopwatch.
4. *Experiment*: run before and after the fix a few times.
5. *Conclusion*: the regression is gone.

Lesson: the precision you need depends on the size of the effect. You do not need nanosecond tooling to see a 10-second change. You do need it, and much more care, to see a 5% change in a 50 ns method.

**Input design.** When building input sets, cover memory access patterns (sequential, random, regular) and branch patterns (always true, random, alternating), because CPU caches and branch predictors make the same code behave differently on each one (see ch07, ch08).

## Key Takeaways
1. Write the problem and the goal down before measuring.
2. Choose metrics and a summary statistic that serve the goal, and measure several times.
3. Results belong to one point of the performance space. Report the environment and the input, and don't generalize.
4. Always find and name the bottleneck. Without it you can't validate the benchmark or know what to optimize.
5. Repeatability comes first. A result you can't reproduce is worthless.
6. Publish strange results honestly, along with the explanation or the lack of one.

## Connects To
- **ch02**: concrete ways benchmarks become "Bad".
- **ch03**: the Environment axis of the performance space.
- **ch04**: why the mean alone lies, and how to describe distributions.
- **ch05**: turning one-off benchmarks into continuous performance testing.
