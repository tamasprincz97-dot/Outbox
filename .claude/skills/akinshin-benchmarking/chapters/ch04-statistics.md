# Chapter 4: Statistics for Performance Engineers

## Core Idea
A benchmark produces a sample from a usually non-normal, often multimodal, right-skewed distribution. You must describe that distribution properly, compare samples with honest tests and thresholds, choose the number of iterations adaptively, and defend yourself (and readers) against the many ways numbers lie.

## Frameworks Introduced
- **Three parts**: Descriptive Statistics → Performance Analysis → How to Lie with Benchmarking.
- **Basic sample plots**: timeline, rug, histogram, density, density waterfall. Also the **box plot** (Tukey) and the **frequency trail** (Gregg: a density plot plus a rug so outliers stay visible, stackable as a waterfall).
- **Five-number summary**: {Min, Q1, Median, Q3, Max}.
- **Outlier taxonomy**:
  - Upper outliers: *random noise* (unwanted) or *true effects* (wanted).
  - Lower outliers: *errors* (a failed request returns instantly) or *fast paths* (cache hits).
- **Real distribution model**: "multimodal distribution + random noise + outliers".
- **Modal value (mvalue)** (Gregg): Σ|hᵢ − hᵢ₋₁| / max bin height. 2 means unimodal; 4 means a perfect bimodal.
- **Four comparison outcomes**: x is faster; y is faster; no significant difference; samples too small to tell.
- **Hypotheses**: H0/H1. The author prefers "Negative/Positive" ("Nothing interesting / Actually something").
  - Type I error (false positive) is of *higher importance*.
  - Type II error (false negative) is of *lower importance*.
- **Tests**:
  - Heuristic: Range test, Tukey test, Three-sigma test. Low Type I, high Type II.
  - Honest: Welch's t-test, Mann–Whitney U.
  - Variants: two-sided, one-sided, equivalence test / TOST.
- **Regression models**: linear, quadratic, polynomial; curve fitting; asymptotic analysis.
- **Adaptive benchmarking** = **Optional Stopping** (sequential analysis) + **Pilot Experiments**.
- **How to Lie with Benchmarking**: lie with small samples, percents, ratios, plots (playing with scales, highlighting the data, hiding the data), and data dredging. Two delivery modes: *Direct* (wrong conclusions stated) and *Indirect* (presentation misleads intuition; more effective). Antidote: engage Kahneman's System 2. Two goals: self-defense from others and from yourself.

## Key Concepts
- **IQR**: Q3 − Q1. **Tukey fences**: Q1 − 1.5·IQR and Q3 + 1.5·IQR.
- **Standard error**: s/√n. **Margin of error**: t*·s/√n. **CI**: x̄ ± margin.
- **Skewness**: mean((x−x̄)³)/s³. Right skew (mean > median) is typical for performance data.
- **Kurtosis**: mean((x−x̄)⁴)/s⁴. Normal = 3; excess kurtosis = kurtosis − 3. Check which one a tool reports.
- **p-value**: uniformly distributed when H0 is exactly true, so α equals the Type I error rate.
- **α**: the significance level. Use 0.01 or 0.001 in benchmarking and never raise it.
- **Optional stopping**: stop iterating once target metrics converge.
- **Pilot experiment**: tunes benchmark parameters (invocations per iteration) before the real measurements.
- **p-hacking / data dredging**: reporting only the "interesting" results out of many tests.

## Mental Models
- **Check for multimodality before using the mean.** In a multimodal distribution, the mean, StdDev, skewness and kurtosis are meaningless, but percentiles still work.
- **Analyze three views of the data**: the full sample (p95, p99, p99.9), the sample without outliers (stable mean and StdDev), and the outliers themselves (wanted outliers are real behavior).
- **Treat iterations as having diminishing returns**: going from n₁ to n₂ shrinks the standard error by √(n₂/n₁). 4× the iterations buys 2× the accuracy; 100→200 gives −41%; 5100→5200 gives −1%.
- **Compare with a threshold, not "any difference".** Use a relative threshold (e.g. 1% of baseline) or an absolute one (e.g. 15 ms). Equivalence/TOST reduces Type I errors.
- **Read a CI as a long-run coverage guarantee**, not "the true mean is in or near this interval".

## Anti-patterns
- **Mean-only**: {150,125,110,5000,115} has mean 1100 and median 125.
- **CLT misuse**: it fails at small n, more iterations don't make the raw data normal, and fewer than 100 samples won't show a normal distribution of means.
- **p-value misreading**: p < 0.05 doesn't prove H1 and p > 0.05 doesn't prove H0. With d = 7, s = 10, n = 20, about 30% of p-values were above 0.05 despite a real difference. Many p-values between 0.01 and 0.99 mean n is too small.
- **Stopping on p-values**: inflates Type I errors. A stopping metric must be a convergent series.
- **Big-O misreading**: it's an upper bound, not a duration. 50n vs n² ms means the O(n) algorithm loses for n < 50. `OrderBy().Take(1)` on .NET Core 2.1 hit quickselect's O(n²) worst case (8,853 µs vs 42 µs).
- **Small samples**: with n = 5, P(A < B in every column by chance) = 3.125%, and among 22 readers there's a 50.3% chance someone sees "proof".
- **Percents**: the result depends on the baseline (200→100 is −50% or +100%); percentages don't add (−40% then +50% → 90); a 98% vs 99% reduction is a 2× difference.
- **Ratios**: x = {200×5}, y = {100,100,100,100,10000} gives a ratio of means ≈ 0.1 but a mean of ratios ≈ 1.6. Report the ratio distribution (min, max, median, mean, s, n).
- **Plots**: a log scale hides a 10× gap; highlighting one box plot implies a conclusion; a density plot hides outliers; a box plot hides modes.
- **Arbitrary iteration counts** ("100 should be enough").

## Reference Tables

| Quantity | Rule |
|---|---|
| Initial sample | 15–30 (15: basic metrics; 30: most tests). A huge effect (5×) shows even in 1 run |
| Multimodality detection | unreliable for n < 30–40 |
| mvalue | < 2.8 unimodal; 2.8–3.2 unclear; 3.2–4.2 bimodal; > 4.2 multimodal |
| Bessel (n vs n−1) | negligible for n > 10–15 |
| Normal coverage | ±1s 68%, ±2s 95%, ±3s 99.7% |
| Separation | barely overlap if \|x̄−ȳ\| > 3sₓ+3s_y; heavy overlap if < sₓ+s_y |
| CI level | 99.9%. t* ≈ 3.6 for n > 30 (4.781 at n=10, 3.300 at n=1000) |
| Welch / Mann–Whitney | n ≥ 30–40 / n ≥ 5 per sample |
| Range test | unreliable for n ≤ 5 |
| Skewness/kurtosis | unreliable when n < 15 or multimodal |
| Min iteration time | ≥ 100 ms, 1 s for repeatability |
| Optional stopping cap | 100 iterations, then inspect the distribution |
| Tail latency | 300 requests: P(≥1 > p99) = 1−0.99³⁰⁰ ≈ 95%; for p99.9 ≈ 26% |

## Worked Example
**Adaptive histogram + multimodality detection** (BenchmarkDotNet since v0.10.14):
1. Remove outliers with Tukey's fences.
2. Bin width w = 3.5·s / (2·∛n), i.e. Scott's rule halved.
3. Start with one bin that holds everything.
4. Find a bin wider than w. If there is none, go to step 6.
5. Inside it, find the width-w window with the most points and center a new bin there (shift it to stay inside the parent). Split and repeat step 4.
6. Compute the mvalue and classify it with the thresholds above.

**Pilot experiment.** Start at 1 invocation and double until one iteration lasts at least the minimum iteration time. Don't compute the count as min-time ÷ single-call time, because the single call is too noisy. Don't use a while-until-time loop for measurements, because that creates unequal iterations. BenchmarkDotNet's sequence: Jitting 1 (1 op) → Jitting 2 (16 ops, unroll) → Pilot 1..N doubling.

**Holm–Bonferroni** for k tests: sort the p-values descending, rank them 1..k, multiply each by its rank, and compare to α (e.g. 0.009 → 0.063; 0.015 → 0.090).

**Finding the environment factors that cause clusters**:
1. Cluster the measurements (Jenks natural breaks).
2. Drop characteristics whose values span clusters.
3. Test the remaining ones.
4. Verify with new runs.

This has a low Type I error rate and a high Type II error rate. Too many candidate parameters guarantees a fake cluster (the "moon phase").

## Key Takeaways
1. Plot the distribution after the first run, after the last run, and whenever metrics look odd.
2. Report mean, median, StdDev, quantiles, n, and a multimodality warning. No single number suffices.
3. Exclude outliers for summary statistics, but always look at them.
4. Use Welch or Mann–Whitney with a threshold and α ≤ 0.01, and repeat tests on several samples.
5. Stop iterating on convergent metrics (e.g. "standard error < 2.5 s"), never on p-values.
6. Cross-validate regression models: k points always fit a polynomial of degree k−1. Fit a quadratic; if α₂ ≈ 0, the relationship is linear.
7. When reading any report, ask why this plot, this baseline and this sample size were chosen.

## Connects To
- **ch02**: random error and distributions in practice.
- **ch05**: thresholds, Type I/II trade-offs and anomaly detection in CI.
- **ch06**: BenchmarkDotNet implements these statistics.
