# Cheatsheet — .NET 10 Performance

## Upgrade triage: hand-optimizations .NET 10 makes redundant (vs .NET 9)
| Workaround in your code | What .NET 10 does now | Action |
|---|---|---|
| `ValueStopwatch` structs | `Stopwatch.StartNew()` stack-allocated (40 B to 0) | Delete (ch13) |
| `if (arr.Length >= N) { fast } else { same code }` | Loop/write-sequence cloning | Delete (ch04) |
| Reordering `&&` conditions for bounds-check elimination | Order-independent assertion merging | Stop (ch03) |
| `Unsafe`/`MemoryMarshal` for `(x * K) >> 27` or `Log2(v)` table indexes | Range proven from bit math | Drop `Unsafe` (ch03) |
| Avoiding lambdas passed to small inlined helpers | Non-escaping delegates stack-allocated (88 B to 24 B) | Stop (ch02) |
| Refactoring `IEnumerable<T>` params to concrete types for BCL collections | Enumerator stack-allocated via PGO + escape analysis | Stop; verify MemoryDiagnoser (ch09) |
| Moving `try/finally` out of hot helpers | `try/finally` helpers now inline | Stop (ch05) |
| Removing `catch` around code that cannot throw | Non-throwing `try/catch` region deleted (79 B to 4 B) | Stop (ch05) |
| Custom `Channel<T>` cancellation wrappers | Canceled waiters removed immediately | Delete (ch07) |
| Manual bit tricks for char-set tests | `c is ' ' or '\t' or ...` emits `bt` | Write the pattern (ch06) |
| `GroupJoin`+`SelectMany`+`DefaultIfEmpty` | `LeftJoin`/`RightJoin` (~2x, ~45% less alloc) | Replace (ch09) |

## Behavior changes to check on upgrade
- `BufferedStream.WriteByte` no longer flushes the inner stream: add an explicit `Flush()` where you relied on it (ch11).
- `JsonDocument.Parse(...).RootElement` handed out leaks a pooled array: use `JsonElement.Parse` (ch13).
- GDV-based wins (enumerator stack allocation, conditional escape) need dynamic PGO: Native AOT and megamorphic sites keep allocating (ch04, ch09).
- `Count`/`IsMatch` beat `Matches().Count`/`Match` — CA1874/CA1875 now flag it (NonBacktracking: 665 MB to 0 B) (ch12).

## Decision rules
- **Hot helper needs `try/catch`**: move the `catch` to the caller; `try/catch` still blocks inlining (ch05).
- **Config-gated code**: `static readonly` fields fold as constants at tier 1 (ch05).
- **Struct with references returned**: return directly, not via `out` — return buffers are stack-only (81 B to 35 B, 4 barriers removed) (ch06).
- **Classes stored in `T[]` on hot write paths**: `sealed` drops the covariance `StelemRef` check (ch06).
- **Indexed loops**: prefer spans; span loops now clone (ch04).
- **Small fixed inputs**: `switch (span.Length) { case 2: ... }` removes all checks (ch03).
- **Private member access on a hot path**: `[UnsafeAccessor]` + `[UnsafeAccessorType]` (~3.6x, AOT-safe, name-bound) (ch08).
- **UTF-8 input**: `Guid.Parse(ReadOnlySpan<byte>)`, `Version.Parse(bytes)`, UTF-8 hex `Convert` — no transcoding (ch08, ch14).
- **Element-wise numeric loop**: `TensorPrimitives` (10–30x) (ch08).
- **Secure token from a non-power-of-2 alphabet**: `RandomNumberGenerator.GetItems` (23 µs to 0.85 µs) (ch08).
- **Static enum/small-int maps**: `ToFrozenDictionary` (dense keys ~0.9 ns lookups); call `GetAlternateLookup` once outside loops (ch10).
- **Repeated fixed-set search**: `static readonly SearchValues<T>`; single ASCII needle ignore-case via `SearchValues.Create([needle], OrdinalIgnoreCase)` (~3.6x) (ch12).
- **Untrusted regex input**: keep a timeout or NonBacktracking; auto-atomicity reduces but does not remove catastrophic backtracking (ch12).
- **Blocking pool threads on Tasks**: .NET 10 flushes the local queue (20,002 ms timeout to 4 ms), but still remove the blocking (ch07).
- **Acquire/release-only ordering**: `Volatile.ReadBarrier`/`WriteBarrier`; otherwise `lock` (ch07).
- **Large JSON binary blobs**: `WriteBase64StringSegment` in chunks (2.5x, flat working set) (ch13).
- **New pinning/weak handles**: `PinnedGCHandle<T>`/`WeakGCHandle<T>` (0.82x cost) (ch14).

## Tells & smells
| You see | It means | Do |
|---|---|---|
| `CORINFO_HELP_RNGCHKFAIL` | bounds check survived | only now consider `Unsafe` (ch03) |
| `CORINFO_HELP_NEWSFAST` / `Allocated` > 0 | heap allocation | check for escape / non-inlined callee (ch02) |
| `Allocated` shows `-` | escape analysis kicked in | do not add `stackalloc` (ch02) |
| Disassembly bigger, Mean smaller | cloning or inlining succeeded | accept (ch04, ch05) |
| `CORINFO_HELP_CHECKED_ASSIGN_REF` on stack-only data | barrier not elided | use direct struct return / `ref struct` (ch06) |
| CA2024 on `EndOfStream` in async code | possible sync-blocking I/O | `while (await r.ReadLineAsync() is string line)` (ch11) |
| CA1873 on a log call | expensive args evaluated before the level check | guard with `IsEnabled` (ch13) |

## Free wins on upgrade (no code change; re-baseline)
`DateTimeOffset` arithmetic 6x · `UInt128` division 50x · `BigInteger.TryWriteBytes` 5x · `dict["literal"]` ~2.4x · ConcurrentDictionary `Clear()` keeps capacity (0.36x alloc) · Linux/OpenSSL 3 digests ~20% · zip `Update` near the end 0.36x time · Channel timeouts: working set ~46 MB instead of >1.5 GB.
