# Cheatsheet — .NET 11 Performance

## Upgrade triage: hand-optimizations .NET 11 makes redundant
| Workaround in your code | What .NET 11 does now | Action |
|---|---|---|
| `Unsafe.Add` / `MemoryMarshal` / pointer loops only to dodge bounds checks | Drops checks for recognized guard shapes, constant-index runs, tail slices, `!=` loops (stride ±1) | Rewrite safe, verify asm (ch04, ch19) |
| Array special-case before `foreach` over an `IEnumerable<T>` field | Conditional escape analysis stack-allocates the enumerator | Delete; confirm with MemoryDiagnoser (ch02) |
| Boxing workarounds (`T?` `is IFormattable`, `ThrowIfNull` on struct `T`) | Box removed | Delete (ch02) |
| Caching generic-virtual-method calls outside loops | GVM lookup CSE'd and hoisted (0.53x) | Delete (ch07) |
| Flattening async helpers / dropping `await` to save `Task`s | Runtime async fuses awaits (opt-in) | Keep idiomatic; opt in and measure (ch03) |
| Home-grown `TimeZoneInfo` / `DateTime.Now` offset caches | Runtime caches per-year transitions (~0.4x) | Delete after verifying (ch10) |
| Hand-vectorized `Sum`/`Min`/`Max` over primitive arrays | `Enumerable` uses SIMD + deferred overflow checks | Call LINQ (ch13) |
| Manual range tricks `(uint)(x - 3) <= 2` | Equality chains fold to one unsigned compare | Write `x == 3 \|\| x == 4 \|\| x == 5` (ch05) |
| AES key-wrap native handle caching (Windows/Apple) | One native cipher reused (2.497 ms to 111.3 μs) | Delete (ch18) |
| `Task.WhenAny(t, Task.Delay(x))` timeouts | CA2027 flags the leaked timer | `await t.WaitAsync(x)` (ch08) |
| `volatile` on fields already guarded by `lock`/`Interlocked` (Arm64) | Emits needless fences | Remove (ch08) |

## Decision rules
- **Bounds check survived** (`CORINFO_HELP_RNGCHKFAIL` in asm): change the guard shape first — `(uint)i < (uint)s.Length`, `(uint)(i+k) < (uint)s.Length`, `s.Length >= N` — then `Slice`; `Unsafe` is the last resort (ch04).
- **Loop condition**: prefer `i < n`; `i != n` clones only with stride ±1 (ch04).
- **Tail read**: `if (s.Length >= N) BinaryPrimitives.ReadX(s.Slice(s.Length - N))` compiles to guard + one load (ch04).
- **Leaf class on a hot path**: `sealed` gives exact-type devirtualization without depending on PGO guards (ch02).
- **Object must stay on the stack**: never return or store it; any escape puts it back on the heap (ch02).
- **Async chain with deep helpers or exceptions crossing frames**: try `runtime-async=on`; depth-30 throw 51.3 μs to 10.7 μs. Some shapes still regress (1.30x), so A/B with `[RuntimeAsyncMethodGeneration(false)]` (ch03).
- **Task vs ValueTask**: decide by API semantics, not allocation; runtime async covers many sync-completion cases (ch03).
- **SIMD**: write portable `Vector128/256/512` + `ConditionalSelect`; drop to `Avx512F`/`AdvSimd` only for a specific instruction (ch06).
- **Regex on a hot path**: `[GeneratedRegex]` or `Compiled`; new prefix analyses only apply there (40–90x). Choose between them on startup/AOT, not match speed (ch12).
- **Custom sort order**: `span.Sort(new ReadonlyStructComparer())` — no box, inlined compare (0.30x, 88 B to 0) (ch12).
- **Set operations**: pass concrete collections with the same comparer so `UnionWith`/`SetEquals` fast paths fire (ch13).
- **Struct `Dictionary` key**: use the default comparer; a custom comparer drops to the virtual-call path (ch13).
- **Outer join**: `FullJoin` (.NET 11), `LeftJoin`/`RightJoin` (.NET 10+); hand-rolled was 16x slower (ch13).
- **ASN.1 hot path**: `ValueAsnReader` (240 B to 0, ~2.5x) (ch18).
- **Observable metrics callback**: return `T`/`Measurement<T>`, not `IEnumerable` (72 B to 0) (ch17).
- **Native AOT**: call local `Process` APIs only, so the trimmer drops remote-machine code (ch17).
- **JSON**: stay on the default encoder; only it gets the vectorized escape search (30.83 μs to 7.875 μs) (ch16).

## Opt-in switches (exact spelling)
| Feature | Switch |
|---|---|
| Runtime async | `<Features>$(Features);runtime-async=on</Features>` (no `LangVersion=preview` needed) |
| C# 15 updated memory-safety rules | `<LangVersion>preview</LangVersion>` + `<Features>$(Features);updated-memory-safety-rules</Features>`; `AllowUnsafeBlocks` still needed to write `unsafe` |
| MAUI back to Mono | `<UseMonoRuntime>true</UseMonoRuntime>` |
| Dual-stack connect racing | `Socket.ConnectAsync(SocketType.Stream, ProtocolType.Tcp, saea, ConnectAlgorithm.Parallel)`; `Default` keeps sequential; not shown as HttpClient default |
| Cross-runtime benchmark | `dotnet run -c Release -f net10.0 --filter "*" --runtimes net10.0 net11.0` |

## Tells & smells
| You see | It means | Do |
|---|---|---|
| `CORINFO_HELP_RNGCHKFAIL` in asm | a bounds check survived | fix guard shape (ch04) |
| `call [rax+..]` (indirect) | no devirtualization | `sealed`, check PGO (ch02) |
| `Allocated` > 0 for a temp object | it escapes | find the store/return (ch02) |
| Code size up, Mean down | cloning traded bytes for branches | accept (ch04) |
| Same Mean, Allocated now 0 | stack-allocation win | shows up in GC, keep (ch01) |
| Ratios differ between machines | hardware-specific win | compare ratios within one run only (ch01) |
| Branch in asm for an inlined unpredictable helper inside a loop | JIT cannot if-convert in loops | measure; `NoInlining` stopgap (ch09) |

## Free wins on upgrade (no code change; re-baseline)
BigInteger ~0.5x time (huge `ToString` 0.058x) · UTF-8 encode/decode 2–3.5x on Arm64 · indented JSON reads ~20% · Linux SslStream 16% per 16 KB TLS 1.3 round trip · `new Uri(...)` 1.4–2x · `ConditionalWeakTable` gen0 with 1M entries 10.7 ms to 0.31 ms · `MemoryCache.Get` 75.83 to 51.76 ns at 32 threads · ProcessSize Native AOT exe 1,599,488 to 1,326,080 bytes.
