# Chapter 5: JIT: Inlining and Constant Folding
<!-- source: performance-improvements-in-net-10.md lines 1768-2221 -->

## Core Idea
Inlining is the gateway optimization: its real payoff is not the saved call but what the caller's context unlocks afterwards (constant folding, dead-code elimination, null/bounds-check removal, stack allocation). .NET 10 inlines more kinds of methods, gives the inliner a bigger budget, and folds more null checks, so small helper methods with `try/finally`, generic-virtual calls or `??` defaults now cost nothing extra.

## Frameworks Introduced
- **Inlining methods with `try/finally`**: methods containing `try/finally` are no longer blocked from inlining.
  - When it applies: small helpers wrapping `Monitor.Enter/Exit`, `using`-style cleanup, `lock`-like patterns.
  - How: the JIT can now clone EH regions into the caller (PRs #112968, #113023, #113497, #112998).
  - Limits: methods with `try/catch` are still generally not inlined.
- **Removal of non-throwing `try/catch` and `try/fault`**: if the JIT proves the `try` body cannot throw, it deletes the handler and all EH frame ceremony.
  - When it applies: `try` bodies of pure arithmetic, or calls that inline down to non-throwing code.
  - How: after inlining exposes the callee bodies, the JIT checks every node in the `try` for possible exceptions (#110273, #110464).
  - Limits: `checked` arithmetic, calls that stay as calls, or anything that may throw keeps the region. Empty `finally` removal existed before; #108003 re-runs the check late, after other optimizations may have emptied a `finally`.
- **Inlining methods that call generic virtual methods (GVM)**: a method that calls `virtual void M<T>()` used to be un-inlineable itself; now it can be inlined (#116773).
  - Limits: the GVM call itself still goes through `VirtualDispatchHelpers.VirtualFunctionPointer` lookup; only the wrapper disappears.
- **Inlining boosts**: heuristics that raise a candidate's inlining score.
  - New boosts: methods that return a small, fixed-length `new T[n]` (#114806), so the caller may stack-allocate it via escape analysis; methods that box (#110596), so the caller may avoid the box.
- **Inlining budget**: the per-method cap on how much code may be inlined into one compilation, more than doubled (#114191, #118641).
  - Why: the old budget could be exhausted by large top-level inlinees before reaching the tiny, critical leaf helpers.
- **Locals limit**: the hardcoded "stop inlining after 512 tracked locals" rule is replaced by a large percentage of the JIT's tracked-locals limit, which nearly doubles it by default (#118515).
- **JIT constant folding**: compute expressions at JIT time using facts the C# compiler cannot know.
  - When it applies: `static readonly` fields, `IntPtr.Size`, `Vector128<T>.Count`, `Environment.ProcessorCount`, and values that become constant after inlining.
  - How: fold after inlining, then dead-code-eliminate the branches that became constant.
- **Null-check folding** (.NET 10): the JIT tracks non-null facts through `??=`, `cmove` selects and conditional (phi) merges of known non-null values (#111985, #108420).
- **SIMD comparison folding**: more vector comparison operations with constant inputs fold at JIT time (#117099, #117572).

## Key Concepts
- **Inlining**: replacing a call with a copy of the callee's body, specialized to the caller's arguments.
- **Knock-on benefits**: optimizations that only become possible after inlining (folding `Divide(10, 5)` to `2`, removing `null` checks, stack allocation).
- **I-cache pressure**: the cost side of inlining; N inlined copies of a method compete for the instruction cache where one shared body would not.
- **Inlining boost**: an observation about a callee (returns small array, boxes) that raises its chance of being inlined.
- **Inlining budget**: the per-compilation limit on inlined code, also there to bound JIT time.
- **EH region / funclet**: the code the JIT emits for `try`/`catch`/`finally`; it adds frame setup and blocks some optimizations.
- **Constant folding**: evaluating operations on constants at compile time; the JIT does it again after inlining with run-time constants.
- **Phi (merge) node**: the point where two values join after `cond ? a : b`; .NET 10 can prove the merged value non-null when both inputs are.

## Mental Models
- Think of inlining as "copy the callee into the caller so the caller's constants flow into it". The call overhead is a minor part of the win.
- Use small helpers freely, including helpers with `try/finally`. In .NET 10 they inline and get specialized at each call site.
- Treat `static readonly` values and `Environment.ProcessorCount` as JIT constants in tier-1 code. Branches on them get folded away.
- Think of `try/catch` around non-throwing code as free in .NET 10. A `try/catch` in a helper still blocks that helper from inlining, though.

## Anti-patterns
- **Hand-inlining small `try/finally` helpers for speed**: no longer needed. The JIT now inlines them.
- **Extracting a `try/finally` body into a separate method to make the caller inlineable**: unnecessary in .NET 10. Keep the code readable.
- **Removing a defensive `try/catch` around trivial arithmetic "for performance"**: .NET 10 removes it when the body cannot throw.
- **Duplicating `null` checks manually or using `!` tricks to avoid the second check in `AsSpan()`**: the JIT folds the redundant check after `s ??= ""`.
- **Assuming `try/catch` helpers inline**: they still do not. If a hot helper needs catching, keep the `catch` in the caller and the helper body exception-free.
- **Marking everything `[MethodImpl(AggressiveInlining)]`**: inlining copies code and costs I-cache. The larger default budget already covers small hot leaf methods better.

## Code Examples
```csharp
// A method with try/finally: not inlined on .NET 9, inlined on .NET 10
[Benchmark]
public int Test()
{
    M(_o);
    return 42;
}

private static void M(object o)
{
    Monitor.Enter(o);
    try
    {
    }
    finally
    {
        Monitor.Exit(o);
    }
}
```
- **What it demonstrates**: .NET 9 emits `call Tests.M(System.Object)` (21 B). .NET 10 emits `M`'s full body inline in `Test` (86 B), including the `Monitor` fast-path calls.

```csharp
// try/catch around code that cannot throw
[Benchmark]
[Arguments(42)]
public int Test(int i)
{
    try
    {
        i++;
    }
    catch
    {
        Console.WriteLine("Exception caught");
    }

    return i;
}
```
- **What it demonstrates**: .NET 9 builds an EH frame plus a `catch` funclet (79 B). .NET 10 emits `lea eax,[rsi+1]; ret` (4 B). This still works when the `try` calls methods that inline into non-throwing code.

```csharp
// Two non-null sources merged: null check folds to constant true
public bool Test(bool condition)
{
    string tmp = condition ? GetString1() : GetString2();
    return tmp is not null;
}

private static string GetString1() => "Hello";
private static string GetString2() => "World";
```
- **What it demonstrates**: .NET 10 (#108420) proves both branches non-null after inlining. The method becomes `mov eax,1; ret` (37 B to 6 B).

## Reference Tables
Code size per method, x64, from `[DisassemblyDiagnoser]`:

| Scenario | .NET 9 | .NET 10 | What changed |
| --- | --- | --- | --- |
| Caller of `try/finally` helper `M` | 21 B (call) | 86 B (inlined) | Helper body now inlined (bigger is expected) |
| `try { i++; } catch { ... }` | 79 B | 4 B | EH region removed |
| Caller of method that calls `Base.M<object>()` (GVM) | 17 B (call) | 57 B (inlined) | Wrapper inlined; GVM call goes through `VirtualFunctionPointer` |
| `s ??= ""; return s.AsSpan();` | 41 B | 25 B | Second `null` check (in `AsSpan`) folded |
| `(cond ? "Hello" : "World") is not null` | 37 B | 6 B | Whole expression folded to `true` |

Constant folding inputs the JIT treats as constants (tier-1):

| Source | Example | Effect |
| --- | --- | --- |
| `static readonly` field | `static readonly bool s_enabled` | Branch folded away |
| `IntPtr.Size`, `Vector128<T>.Count` | Width checks in vector code | Dead paths for other widths removed |
| `Environment.ProcessorCount` | `j * Environment.ProcessorCount` | `i + M2(6)` became `lea eax,[rsi+60]` (0x60 = 96 on a 16-core machine) |
| Inlined literal returns | `GetString() ?? throw new Exception()` | `null` check and `throw` removed |

## Worked Example
**Null-default then span.** The code:

```csharp
public ReadOnlySpan<char> Test(string s)
{
    s ??= "";
    return s.AsSpan();
}
```

`AsSpan` starts with `if (text is null) return default;`.

- **.NET 9 (41 B)**: loads the address of `""` into `rax`, then `test rsi,rsi` / `cmove rsi,rax` for the `??=`. Then it runs a second `test rsi,rsi` / `jne`, which is `AsSpan`'s own `null` check, with a `default` span return path (`xor eax,eax; xor edx,edx`).
- **.NET 10 (25 B)**: after the `cmove`, the JIT knows `rsi` is either the original non-null `s` or the non-null `""` literal. It folds `AsSpan`'s check (#111985). Result: `test`, `cmove`, `lea rax,[rsi+0C]`, `mov edx,[rsi+8]`, `ret`. No branch remains.
- **Lesson**: write the idiomatic `s ??= ""` plus `AsSpan()`. Do not hand-roll `MemoryMarshal` tricks to dodge the inner check.

## Key Takeaways
1. Write small helpers with `try/finally` (locks, cleanup) without worrying about inlining. .NET 10 inlines them. Keep `catch` blocks out of hot helpers, because `try/catch` still blocks inlining.
2. Do not delete a `try/catch` around trivially non-throwing code for performance. The .NET 10 JIT removes it, but only when it can prove the body cannot throw (no `checked`, no remaining calls).
3. Rely on `static readonly` fields and `Environment.ProcessorCount` as JIT-time constants for feature switches and sizing. Branches on them disappear in tier-1 code.
4. Prefer idiomatic `??`, `??=` and `is not null` over manual check-avoidance tricks. .NET 10 folds redundant null checks across inlined helpers and conditional merges.
5. Methods that return small fixed-size arrays or box values are now preferred inline candidates. Combine this with escape analysis (Ch 2) to get stack allocation without code changes.
6. Expect larger code size in hot callers after upgrading. More inlining is the intended trade-off, so judge it by `Mean`, not by code size alone.
7. Verify with `[DisassemblyDiagnoser]` and compare `--runtimes net9.0 net10.0`. Code size and the presence of `call` instructions show whether inlining happened.

## Connects To
- **Ch 1**: `[DisassemblyDiagnoser]` and multi-runtime runs are how you verify inlining and folding.
- **Ch 2**: escape analysis and stack allocation depend on inlining; the new "returns small array" and boxing boosts feed it.
- **Ch 3**: constant folding and inlining often unlock bounds-check elimination.
- **Ch 6**: related JIT work, including dead-branch elimination, CSE and bit tests, that also runs after inlining.
- **Ch 7**: Native AOT uses the same JIT at build time, so these optimizations apply to AOT too.
- **`MethodImplOptions.AggressiveInlining`**: https://learn.microsoft.com/dotnet/api/system.runtime.compilerservices.methodimploptions

## Key PRs
- `dotnet/runtime#112968`, `#113023`, `#113497`, `#112998`: allow inlining of methods containing `try/finally`.
- `dotnet/runtime#110273`, `#110464`: remove `try/catch` and `try/fault` when the `try` cannot throw.
- `dotnet/runtime#108003`: late re-check for empty `finally` removal.
- `dotnet/runtime#116773`: methods that call generic virtual methods can be inlined.
- `dotnet/runtime#114806`: inlining boost for methods returning small fixed-length arrays. `#110596`: boost for boxing.
- `dotnet/runtime#114191`, `#118641`: inlining budget more than doubled.
- `dotnet/runtime#118515`: inliner locals limit tied to the JIT's tracked-locals limit instead of a hardcoded 512.
- `dotnet/runtime#111985`, `#108420`: fold more `null` checks (after `??=`, and across conditional merges).
- `dotnet/runtime#117099`, `#117572`: more SIMD comparisons participate in constant folding.
