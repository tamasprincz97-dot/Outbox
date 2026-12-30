# Chapter 2: Common Benchmarking Pitfalls

## Core Idea
Most naive benchmarks are wrong for one of 15 recurring reasons: 8 general and 7 .NET/JIT-specific. Each pitfall has a known countermeasure. The chapter pairs every "bad benchmark" (N mistakes) with a "better benchmark" (at most N−1 mistakes).

## Frameworks Introduced
- **Author's rules** (the chapter's section headings):
  - Prefer Stopwatch over DateTime.
  - Use Release without an attached debugger, in a sterile environment.
  - Always analyze random errors.
  - Always look at your distribution.
  - Use different approaches for cold and warm states.
  - Do many invocations.
  - Always calculate your infrastructure overhead.
  - Measure methods that have a steady state.
  - Use variables instead of constants in loops.
  - Always use the results of your calculations.
  - Don't use constants in your benchmarks.
  - Use a consistent loop style.
  - Control inlining of the benchmarked methods.
  - Use a separate process for each benchmarked method.
- **Three questions before trusting a timestamp API**:
  1. What is its resolution?
  2. Can two successive timestamps differ by 0, by a huge amount, or by a negative amount?
  3. What does taking one timestamp cost (latency)?

## Reference Tables

| # | Pitfall | Why it fails | Fix |
|---|---|---|---|
| 1 | Inaccurate timestamping | `DateTime.Now` is affected by DST and NTP and has 15.625 ms resolution on Windows | `Stopwatch` (99% of cases) |
| 2 | Wrong execution | Debug build, attached debugger (F5 disables JIT optimization even in Release), IDE, background apps, power saver | Release build, run from a terminal, close other apps, laptop on AC and High performance |
| 3 | Natural noise | Other processes, scheduler, ASLR and memory layout, frequency scaling, temperature | Compare the difference against a calibrated error threshold |
| 4 | Tricky distributions | One I/O benchmark ranged from 265 ms to 19,029 ms | Many iterations; inspect the whole distribution |
| 5 | Cold start instead of warm steady state | JIT, assembly loading, cache warm-up, static constructors | Decide which state you are measuring. Warm: run warm-up iterations. Cold: new process (or reboot) for each measurement |
| 6 | Too few invocations | The operation is shorter than the timer resolution | Repeat it in an inner loop and divide by the count |
| 7 | Infrastructure overhead | The loop itself costs time | Measure an empty "idle" loop and subtract it |
| 8 | Unequal iterations | `List.Add` resizes occasionally, so the average depends on N | Measure Add+Remove pairs, or preallocate. Check stability at N, 2N, 5N, 12.3456N |
| 9 | Loop unrolling | LegacyJIT-x64 unrolls loops whose constant bound is divisible by 2, 3 or 4. 1,000,000,002 iterations ran 3× faster than 1,000,000,001 | Keep the iteration count in a field |
| 10 | Dead code elimination | An unused `Math.Sqrt` result is removed, giving 0 ms or negative times | Consume results with a cheap sink (accumulate into a field, or accumulate `.Length`, not string concatenation) |
| 11 | Constant folding | `Sqrt(14)` was folded to 0 ns while `Sqrt(13)` was not (91 ns), because of a size heuristic | Pass inputs through fields |
| 12 | Bound-check elimination | `i < a.Length` took about 65 ms vs about 175 ms for a constant `N` | Use a consistent loop style that matches production code |
| 13 | Inlining | Small method A was inlined and B (which throws) was not, so the comparison was unfair | `[MethodImpl(MethodImplOptions.NoInlining)]` on all candidates, or call through delegates |
| 14 | Conditional jitting | Two identical methods took 3362 vs 1119 ms on LegacyJIT-x86, because a Stopwatch static-constructor check changed register allocation | Separate process per benchmark; keep timing logic out of the measured method |
| 15 | Interface method dispatch | The dispatch stub is regenerated once a second implementation is loaded (241 vs 328 ms) | Separate process per benchmark (243 vs 242 ms) |

## Key Concepts
- **Cold start**: the first execution, including JIT, assembly loading and cache warm-up.
- **Steady state**: every iteration does identical work with no side effects, so the state before and after an iteration is the same.
- **Warm-up**: unmeasured iterations run until the steady state is reached.
- **Idle/overhead iterations**: the harness running an empty body, used to subtract overhead.
- **DCE, constant folding, BCE, loop unrolling, inlining**: compiler or JIT optimizations that silently change what is measured.
- **Conditional jitting**: a method's native code depends on what ran before it.
- **Sterile environment**: a machine with no competing workload.

## Code Examples
```csharp
private int N = 1000000001;                  // field, not const: blocks unrolling and folding
[MethodImpl(MethodImplOptions.NoInlining)]
double Target(double x) => Math.Sqrt(x);

double sink = 0;
var sw = Stopwatch.StartNew();
for (int i = 0; i < N; i++) sink += Target(i); // consume the result: blocks DCE
sw.Stop();
Console.WriteLine(sink);
double ms = sw.ElapsedTicks * 1.0 / Stopwatch.Frequency * 1000; // convert to double first
```
- **What it demonstrates**: countering unrolling, folding, DCE and unequal inlining in a hand-written harness. BenchmarkDotNet does all of this for you (ch06).

## Worked Example
**Noise-aware comparison.** Two methods are each measured a few times.
1. Measure the empty loop: 34 ms. Measure the target loop: 295 ms. The net cost is 261 ms.
2. Repeated runs show a min–max spread of about ±20%, so set error = 20% of the mean of the two measurements.
3. If |a − b| < error, report "no significant difference". Otherwise report the winner.
4. Limitation: a 20% threshold cannot detect a 7% difference. It is suitable only for 2–3× effects. Smaller effects need many iterations and real statistics (ch04).

**Warm-up check.** Over five iterations the times went 180 → about 70 ms, then fluctuated around 70. While each iteration is faster than the previous one, you are not warm yet.

## Key Takeaways
1. Use `Stopwatch` for intervals. Never use `DateTime.Now`.
2. Release, no debugger, terminal, quiet machine, AC power. Debug can be 10–100× slower.
3. Each iteration should last at least 1 s (100 ms if you're in a hurry). 10 ms is already error-prone.
4. 4–5 warm-up iterations are usually enough for simple code. Use 10 to be safe, and big apps may need hundreds.
5. Defeat the JIT: fields not constants, consume results, consistent loops, explicit inlining control.
6. One process per benchmark removes order effects (conditional jitting, dispatch stubs).
7. Naive benchmark error is typically 5–20%, and sometimes 200–500%.

## Connects To
- **ch06**: BenchmarkDotNet automates every fix in the table.
- **ch07**: the JIT mechanics behind pitfalls 9–15.
- **ch09**: the timer details behind pitfalls 1 and 6.
- **ch04**: proper statistics instead of a fixed 20% threshold.
