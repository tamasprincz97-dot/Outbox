# Chapter 7: CPU-Bound Benchmarks

## Core Idea
For CPU-bound microbenchmarks, small source changes can move results by multiples because of JIT decisions (registers, inlining, intrinsics) and CPU mechanics (instruction-level parallelism, branch prediction, floating-point behavior). Explain results by reading native code. "There are no incorrect benchmarks; there are only incorrect interpretations of the benchmark results."

## Frameworks Introduced
- **Case-study format**: Source code → Results → Explanation → Discussion. The explanation usually comes from IL or ASM.
- **Performance space** (repeated): source × environment × input. Every case study flips its result on some other environment or input.
- **Six topics**: Registers and Stack, Inlining, Instruction-Level Parallelism, Branch Prediction, Arithmetic, Intrinsics.
- **Inlining trade-off**:
  - Benefits: no call overhead; enables folding and DCE; can improve register allocation.
  - Costs: code growth (instruction cache pressure); can block a better inline; can worsen register allocation.
  - Blockers: `NoInlining`, big methods, try/catch, virtual calls (mostly), recursion, `starg` on LegacyJIT-x86.
  - `AggressiveInlining` is a request, not a guarantee.
- **Instruction cost = latency vs reciprocal throughput**: the real cost lies between the two depending on dependencies (MOVQ 1 / 0.33; DIV r8 23 / 6).
- **Branch predictor model**: think of a creature that remembers the last outcome of each condition. A correct guess lets ILP continue; a mispredict discards speculative work.
- **IEEE 754, Sanglard interpretation**: the exponent selects a *window* between consecutive powers of two; the mantissa is the *offset* inside it.
- **Implicit vs explicit intrinsics**: the JIT substitutes them (`[Intrinsic]`, pattern recognition), or you call them yourself (`System.Runtime.Intrinsics`, .NET Core 3.0+).

## Reference Tables

| Case | Result | Lesson |
|---|---|---|
| Struct promotion | 3-byte struct in registers, 8-byte not: 1.44× slower | RyuJIT 2.x promotes only ≤4 primitive fields, ≤32 B. Keep the original layout when extracting a benchmark |
| Local variables | `new S(100).Value` 25% slower than using a local | A cosmetic refactor changes IL and therefore speed |
| Try-catch | try/catch around a loop: 2.5× slower (local spilled to the stack) | Explain with JIT quirks; don't optimize by them |
| Number of calls | 3 extra `new X()` made a loop 3× slower (x87 → stack) | If a call costs more than itself, read the whole method's ASM |
| Call overhead | Virtual 2.06× slower than an inlinable call | Inlining matters for few-ns hot methods |
| Register allocation | AggressiveInlining on a *never-called* method: 3× slower | Don't sprinkle AggressiveInlining |
| Cooperative opts | Inline + fold + DCE: 0 ns vs 1.5 ns | Powerful but fragile |
| starg | Writing to an argument blocked inlining on x86 | Use InliningDiagnoser or ETW to see why |
| Parallel execution | Div1 = Div2 time; Div5 1.67× | An added statement can look "free" due to ILP |
| Data dependencies | 8 increments on 8 variables 3× faster than on 1 | There is no single "duration of an increment" |
| Dependency graph | Manual 4× unroll of a sum: 82 → 52 ns | FP add isn't associative, so the CPU can't reorder it |
| Extremely short loops | Same loop 2× slower when `cmp/jl` crosses a 64 B boundary (CPI 0.666 vs 0.333) | Code alignment corrupts nanobenchmarks; unroll (BDN UnrollFactor 16) |
| Sorted vs unsorted | Branchy count 6.45× slower on unsorted data; branchless equal | Input data is part of the space |
| Number of conditions | `a&&b&&c` fastest on zeros (0.45×), slowest on random (3.15×) | The winner flips with the data |
| Minimum | Ternary 3× slower on random data under .NET JITs; Mono emits `cmov` | A C# `if` doesn't guarantee a branch |
| Patterns | 000…1: 1.05×, 001001: 1.27×, 0101: 1.64×, random: 5.04× | Predictors learn regular patterns |
| Denormals | `res *= 0.96` decaying: 10× (up to 100×) slower | Operand values change speed |
| Math.Abs | Core 2.0: negatives 3× slower (non-inlined helper); fixed in 2.1 | Use throw helpers |
| double.ToString | 4649 → 222 ns (Grisu3, Core 2.1) | Basic APIs change between versions |
| Integer division | `n*0xAAAAAAAB>>33`: helps LegacyJIT-x86 (5.6 → 1.3 ns), already done by x64 JITs, 4× slower on Mono-x86 | Hand tricks can lose |
| Math.Round | `[Intrinsic]` → `vroundsd` 0.49 ns vs a copy at 3.44 ns | A copied BCL method loses its intrinsic |
| Rotate bits | `(v>>c)\|(v<<(64-c))` → `ror` on RyuJIT | Pattern recognition is brittle |
| Vector4 | RyuJIT single `vmulps` (~0 ns) vs 1.71 ns hand-written | Prefer System.Numerics types |
| Runtime.Intrinsics | AVX2 0.44×, SSE4.1 0.76× of the manual version | `IsSupported` paths are hardware-specific |

## Key Concepts
- **Struct promotion**: the JIT keeps struct fields in registers.
- **Cooperative optimizations**: inlining unlocks folding and DCE.
- **ILP**: out-of-order execution and pipelining run several instructions from one thread at once.
- **CPI**: cycles per instruction.
- **cmov**: branchless conditional move.
- **Denormal (subnormal)**: exponent 0, very slow; also a timing side channel.
- **FP nondeterminism**: ECMA-335 allows higher internal precision (x87 80-bit), so `Sum(0.1f,0.2f)` compares equal in Debug and unequal in Release.
- **Instruction sets**: LegacyJIT-x86 uses x87, LegacyJIT-x64 SSE, RyuJIT AVX.

## Code Examples
```csharp
// Throw-helper pattern (Math.Abs fix in .NET Core 2.1): keeps the hot method small and inlinable
[MethodImpl(MethodImplOptions.AggressiveInlining)]
public static int Abs(int value)
{
    if (value < 0) { value = -value; if (value < 0) ThrowAbsOverflow(); }
    return value;
}
[StackTraceHidden] static void ThrowAbsOverflow() => throw new OverflowException();
```
- **What it demonstrates**: moving `throw` out so the JIT can inline the caller.

## Worked Example
**Branch prediction, sorted vs unsorted.**
- Benchmark: count the elements ≥ 128 in a byte array. Data: the same values, sorted vs shuffled.
- Result: the branchy `if (x >= 128) counter++` is 6.45× slower on shuffled data. A branchless `counter += x >> 7` runs at the same speed on both.
- Explanation: with sorted data the predictor guesses right almost every time; with random data it misses about 50% of the time and throws away speculative work.
- Discussion: a benchmark run only on sorted (or only random, or only constant) data answers a different question than production asks. Test the best case (constant), the worst case (random) and real data. On Mono, the ternary version compiles to `cmov`, so the picture changes again, which is why you benchmark per runtime.

## Key Takeaways
1. When a tiny source edit causes a big timing change, read the native code (DisassemblyDiagnoser).
2. In hand-written harnesses, give each candidate `NoInlining` (or call through delegates) and unroll nanosecond operations.
3. Feed branchy code several input patterns.
4. Benchmark on every target runtime, JIT and CPU; rankings flip.
5. Prefer intrinsic-backed APIs (Math, System.Numerics, System.Runtime.Intrinsics) over copies and bit hacks.
6. Re-check quirk-dependent results after every runtime update.
7. Watch value ranges in FP loops (denormals) and never compare floats with `==` across configurations.
8. To measure latency rather than throughput, make the operations dependent (one accumulator).
9. 256-bit AVX needs warm-up: about 56k cycles at about 4.5× slower (Agner Fog).

## Connects To
- **ch02**: unrolling, DCE, folding, BCE, inlining pitfalls.
- **ch06**: DisassemblyDiagnoser, InliningDiagnoser, VTune.
- **ch08**: memory-bound counterparts.
