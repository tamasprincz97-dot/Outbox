# Chapter 19: Memory Safety and Unsafe Evolution (C# 15 preview)
<!-- source: performance-improvements-in-net-11.md lines 1700-1786; related/dotnet-designs-memory-safety.md; related/csharplang-unsafe-evolution.md (Summary, Motivation, Breaking changes, Detailed Design, unsafe expressions, answered questions); related/csharp-15-whats-new.md "Memory safety"; learn.microsoft.com compiler-options/language "Enable the updated memory safety rules" -->

## Core Idea
C# 15 (preview, .NET 11 SDK) moves `unsafe` from "a pointer type exists here" to "unmanaged memory is accessed here", and makes `unsafe` on a member a contract that pushes the audit obligation to callers. Paired with a JIT that now removes most bounds checks (Ch 4), the practical message is: shrink unsafe regions to the dereference, and rewrite pointer/`Unsafe.Add` loops that only existed to dodge bounds checks back into safe C#, then measure.

## Frameworks Introduced
- **Pointer relaxations** (C# 15 preview; apply with `LangVersion=preview` whether or not the assembly opts in to the updated rules)
  - No `unsafe` context needed for: declaring pointer types, `&` address-of, `fixed`, converting `stackalloc` to a pointer, `sizeof` on any unmanaged type, declaring fixed-size buffers, function pointers other than invocation.
  - Still requires `unsafe`: `*p`, `p->member`, `p[i]`, function pointer invocation, element access on a fixed-size buffer, calls to *requires-unsafe* members, and `stackalloc` under the tightening rule below.
- **Requires-unsafe members** (updated memory safety rules; opt-in via the `updated-memory-safety-rules` feature)
  - How: `unsafe` on a method/property/event/constructor/field marks it *requires-unsafe*; every caller must be in an `unsafe` context. The compiler emits `RequiresUnsafeAttribute` on it and `MemorySafetyRulesAttribute` (version `15`) on the module. Both are compiler-synthesized; applying them in source is an error.
  - `unsafe` on a member no longer makes its body an `unsafe` context; use explicit `unsafe { }` blocks or `unsafe(...)` inside.
  - `unsafe` on a type, delegate, static constructor, or destructor is an error (no meaning). `unsafe` on a lambda is an error.
  - An override or interface implementation cannot add `unsafe` if the base member is safe.
  - Converting a requires-unsafe member to a delegate needs an `unsafe` context; delegate types cannot be requires-unsafe.
  - Properties: put `unsafe`/`safe` on the property or on individual accessors, not both; event accessors cannot be marked separately.
  - An `unsafe` constructor's initializer may call a requires-unsafe `base`/`this` constructor. Types with a requires-unsafe parameterless constructor do not satisfy `new()`/`struct` in declarations, and only satisfy it inside `unsafe` in expressions.
  - Limits: enforcement is errors, not warnings; no region-level opt-in (no `#nullable`-style directives); no exemption for source generators. A warnings-only middle opt-in level was approved in principle but is not part of the first preview.
- **`safe` contextual keyword**
  - Required on `extern` members and on instance fields of types with `[StructLayout(LayoutKind.Explicit)]`, a nonzero `Pack` or `Size`, or `[ExtendedLayout]` (put it on the auto-property/field-like event if the field is synthesized). Choose `safe` or `unsafe` explicitly.
  - Allowed (as a no-op) anywhere `unsafe` could mark a declaration requires-unsafe, mainly so `LibraryImport` partials work regardless of generated shape.
  - Marks "not requires-unsafe" only; there is no `safe` block or expression. Needs `AllowUnsafeBlocks`, like `unsafe`.
- **`unsafe(expression)`**
  - When it applies: you need an unsafe context for one expression, or where a block cannot appear: field initializers, `this(...)`/`base(...)` initializers, `catch ... when (...)` filters, `await` operands.
  - How: like `checked(expr)`; the context ends at the closing parenthesis. Type and value are those of the inner expression. Needs `LangVersion=preview` and `AllowUnsafeBlocks`.
- **`await` in `unsafe` contexts**: allowed, so `unsafe { await DoUnsafeAsync(); }` works without spilling the task. Still an error inside a `fixed` statement (pinning cannot span a suspension). Pointers kept live across `await` are your responsibility.
- **`stackalloc` tightening** (updated rules only): a `stackalloc` is unsafe when it (1) converts to `Span<T>`/`ReadOnlySpan<T>`, (2) has no initializer, and (3) is in a member with `[SkipLocalsInit]`, because the span would expose uninitialized memory behind a "safe" type. Assigning `stackalloc` to a pointer is always safe.
- **Compat mode for legacy assemblies**: a member from an assembly not using the updated rules is requires-unsafe if a pointer or function pointer appears in its parameter or return types (nested too, e.g. `int*[]`). This also holds for callers that have not opted in, so bumping `LangVersion` alone never makes calling pointer APIs "safe".
- **Runtime unsafe-code audit** (`dotnet/runtime#127429`, `#114757`, `#121270`)
  - How: library code that walked buffers with pointers, byrefs, or `Unsafe.Add` to avoid bounds checks was rewritten in safe C#. Where the safe version was slower, the JIT was fixed first. `Enumerable.Sum` replaced `MemoryMarshal.GetReference` + `Vector.LoadUnsafe` + `Unsafe.Add` with `Vector.Create(span)`, `span.Slice(...)`, and a `foreach` tail, and got faster.

## Key Concepts
- **Unsafe context**: code region (block, member body under old rules, or `unsafe(...)`) where unmanaged-memory access and requires-unsafe calls are allowed.
- **Requires-unsafe** (formerly caller-unsafe): member whose callers must be in an unsafe context; the audit obligation moves to the call site.
- **Audit obligation**: the human duty to verify soundness; `unsafe` on a body localizes it, `unsafe` on a signature exports it.
- **Updated vs legacy memory safety rules**: per-assembly opt-in recorded by `MemorySafetyRulesAttribute`.
- **`RequiresUnsafeAttribute`**: metadata marker the compiler synthesizes for requires-unsafe members; ignored on legacy-rules assemblies.
- **Compat mode**: pointer-in-signature members from legacy assemblies are treated as requires-unsafe.
- **`safe` modifier**: explicit "this boundary is sound" on `extern`/layout-sensitive fields.
- **`unsafe(expression)`**: single-expression unsafe context.
- **`// SAFETY:` comment**: convention used in the spec to record why an `unsafe` region discharges its obligations.

## Mental Models
- Think of a pointer as a number until you dereference it: creating, pinning, and passing pointers is plumbing; `*p`, `p->x`, `p[i]` are the risk.
- Use `unsafe` inside a member when the member fully validates and discharges the risk (callers stay safe). Use `unsafe` on the signature only when callers must uphold a precondition you cannot check.
- Use `unsafe(expr)` instead of a block when only one call or dereference is unsafe; smaller regions make audits and `// SAFETY:` justifications precise.
- Think of unsafe code written to avoid bounds checks as a snapshot of an older JIT. Re-measure it on .NET 11 in safe form before keeping it.

## Anti-patterns
- **Pointer / `Unsafe.Add` / `MemoryMarshal.GetReference` loops whose only purpose is skipping bounds checks**: .NET 11's JIT often makes the safe version equal or faster; keep unsafe for interop and proven gaps.
- **`unsafe` on a whole class or method "to make it compile"**: under the updated rules it is an error on types and a public contract on members that breaks every caller.
- **Flipping `updated-memory-safety-rules` on a large codebase in one step**: violations are errors with no region opt-out. Reshape code first (relaxations work without the flag), then flip.
- **Slapping `safe` on an `extern` without reviewing it**: the compiler cannot check the calling convention or buffer contracts; `safe` is your signed audit.
- **`[SkipLocalsInit]` + `Span<T> s = stackalloc T[n];` with no initializer**: becomes an error under the updated rules; add an initializer, or put it in an `unsafe` block with a `// SAFETY:` justification.
- **Assuming an original-model caller enforces your requires-unsafe markers**: it cannot read them; a requires-unsafe member without pointers in its signature is callable from safe code there.

## Code Examples
```csharp
// Under the proposed rules:
void M()
{
    int i = 1;
    int* ptr = &i; // Allowed: creating a pointer is not itself unsafe
    unsafe
    {
        Console.WriteLine(*ptr); // Dereference of memory not managed by the runtime. This is unsafe.
        ref int intRef = Unsafe.AsRef(ptr); // Conversion of memory not managed by the runtime to a `ref`. This is unsafe.
    }
}

namespace System.Runtime.CompilerServices
{
    public static class Unsafe
    {
        unsafe public static ref T AsRef<T>(void* source) { /* ... */ } // `unsafe` marks the member as *requires-unsafe*.
    }
}
```
- **What it demonstrates**: pointer creation is safe; dereference and calls to requires-unsafe `Unsafe` APIs need an unsafe context.

```csharp
class Header
{
    // A field initializer can't contain an unsafe block, but it can contain an unsafe expression.
    static readonly int Signature = unsafe(ReadSignature());

    static unsafe int ReadSignature()
    {
        int rawValue = 0x1234;
        int* pointer = &rawValue;
        return *pointer;
    }
}
```
```csharp
// With unsafe expressions: inline and minimal scope
try
{
    await DoWork();
}
// SAFETY: Discharges obligations because reasons
catch (Exception e) when (unsafe(NowUnsafeCall(e)))
{
}
```
- **What it demonstrates**: `unsafe(expr)` in positions where a block cannot go, keeping the region minimal.

## Reference Tables
**Opting in (project file)**
| Setting | Effect |
| --- | --- |
| `<LangVersion>preview</LangVersion>` | New syntax (`safe`, `unsafe(expr)`) and pointer relaxations |
| `<Features>$(Features);updated-memory-safety-rules</Features>` | Updated rules: requires-unsafe obligations, errors, `MemorySafetyRulesAttribute` emitted |
| `<AllowUnsafeBlocks>true</AllowUnsafeBlocks>` | Independent; required to write `unsafe`/`safe`/`unsafe(expr)`. With updated rules but without it, calling requires-unsafe APIs is an error you cannot satisfy |

File-based apps: `#:property Features=$(Features);updated-memory-safety-rules` and `#:property LangVersion=preview`. A stable `MemorySafetyRules` SDK property (e.g. `<MemorySafetyRules>2</MemorySafetyRules>`) is planned but not implemented.

**Cross-assembly enforcement**
| Caller | Callee | Result |
| --- | --- | --- |
| Updated | Updated | Callee `unsafe` markers travel in metadata; wrap each requires-unsafe call in `unsafe` |
| Updated | Legacy | Compat mode: any callee member with a pointer in its signature needs `unsafe` at the call site |
| Legacy | Updated | Old pointer rules only; pointer-free requires-unsafe members are callable from safe code |

## Worked Example
Migrating a helper that reads through a pointer.

1. Today (C# 14): `static unsafe int First(int[] a) { fixed (int* p = a) return *p; }`. `unsafe` on the method makes the whole body an unsafe context; callers are unaffected (no pointer in the signature).
2. Set `LangVersion=preview`, keep `AllowUnsafeBlocks`. Relaxations apply: `fixed` and `int* p` are fine anywhere. Reshape before opting in. Validate input, drop `unsafe` from the signature, and wrap only the dereference: `if (a.Length == 0) throw ...; fixed (int* p = a) return unsafe(*p);` with a `// SAFETY: a.Length > 0, p pinned` comment.
3. Add `updated-memory-safety-rules`. Had you left `unsafe` on the signature, `First` would become requires-unsafe (all callers break) and its body would no longer be an unsafe context (`*p` errors). After step 2 it compiles cleanly; the module gets `MemorySafetyRulesAttribute`.
4. Ask whether the pointer is needed at all: `return a[0];` is fully safe. On .NET 11 the JIT removes redundant bounds checks in many more shapes (Ch 4). Benchmark both versions with `[DisassemblyDiagnoser]`; keep the safe one unless the gap is real, and file a repro on dotnet/runtime if it is.

Runtime precedent: `Enumerable.Sum` (#127429) took the step-4 route, swapping `MemoryMarshal.GetReference`/`Vector.LoadUnsafe`/`Unsafe.Add` for `Vector.Create(span)`, `span.Slice`, and `foreach`, and got faster.

## Key Takeaways
1. Rewrite bounds-check-avoidance unsafe code in safe C# and re-measure on .NET 11; keep `unsafe` for interop and measured gaps.
2. Try `LangVersion=preview` first: it relaxes pointer plumbing with no breaking enforcement, so you can move `unsafe` down to the dereference.
3. Enable `updated-memory-safety-rules` only after reshaping. Then `unsafe` on a member is a caller contract, its body is not unsafe, and violations are errors.
4. Mark every `extern` and every explicit-layout / `Pack` / `Size` / `[ExtendedLayout]` field `safe` or `unsafe` deliberately.
5. Prefer `unsafe(expr)` plus a `// SAFETY:` comment over broad blocks.
6. Expect BCL helpers like `Unsafe`, `Marshal`, and `MemoryMarshal` to require unsafe contexts as the runtime annotates them (planned, check per API). Calls to pointer-signature members of legacy-rules assemblies already need one via compat mode.
7. Steer AI code generation and build tooling toward safe code only; the design treats the compiler and analyzers as the final authority on safety.

## Connects To
- **Ch 4**: bounds-check elimination that removes the performance reason for most unsafe code; many of those JIT fixes came from this audit.
- **Ch 6**: `Vector.Create(span)` and safe vector loads replacing `Vector.LoadUnsafe` + `Unsafe.Add`.
- **Ch 11**: spans and slicing as the safe high-performance model.
- **Ch 13**: `Enumerable.Sum` rewrite (#127429).
- **Ch 20**: `await` now allowed in `unsafe` contexts; never inside `fixed`.
- **Memory Safety in .NET (design)**: https://github.com/dotnet/designs/blob/main/accepted/2025/memory-safety/memory-safety.md
- **Unsafe evolution spec**: https://github.com/dotnet/csharplang/blob/main/proposals/unsafe-evolution.md (champion: dotnet/csharplang#9704)
- **C# 15 what's new, memory safety**: https://learn.microsoft.com/dotnet/csharp/whats-new/csharp-15#memory-safety
- **Unsafe code best practices**: https://learn.microsoft.com/dotnet/standard/unsafe-code/best-practices

## Key PRs
- `dotnet/runtime#127429` — `Enumerable.Sum` vectorized path rewritten without `Unsafe`/`MemoryMarshal`; faster.
- `dotnet/runtime#114757` — unsafe pointer header-name accessor replaced by generic `ReadOnlySpan<T>` version, no perf loss.
- `dotnet/runtime#121270` — unsafe code removed from `Uri` parsing; measurably faster.
- `dotnet/runtime#41418` — tracks making `Unsafe` and similar types require an unsafe context.
- `dotnet/runtime#94941` — improving capability and performance of safe code.
- `dotnet/csharplang#9704` — unsafe evolution champion issue.
