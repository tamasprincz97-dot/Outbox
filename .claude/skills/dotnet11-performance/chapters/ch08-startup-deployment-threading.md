# Chapter 8: Startup, Deployment and Threading
<!-- source: performance-improvements-in-net-11.md lines 4036-4184; dotnet-maui-moves-to-coreclr-in-dotnet-11.md (full) -->

## Core Idea
.NET 11 removes per-asset and per-reflection costs from startup (host TPA build, R2R-compilable comparers, source-generated `EventSource` metadata), makes CoreCLR the runtime for .NET MAUI on mobile, and trims synchronization overhead (`Monitor` condition variables, redundant `volatile`, thread-pool dispatch). The one code-level action: replace `Task.WhenAny(task, Task.Delay(t))` timeouts with `Task.WaitAsync`, now flagged by CA2027.

## Frameworks Introduced
- **Cheaper host dependency resolution** (`dotnet/runtime#123568`, `#123919`, `#125251`)
  - When it applies: every app launch; cost scaled with number of assets in `.deps.json`.
  - How: skip servicing-directory checks unless that directory is actually probed; stop re-comparing the servicing name and copying each asset while building the TPA list; normalize path separators once at parse time.
- **R2R-compilable default comparers** (`dotnet/runtime#126204`)
  - When it applies: first use of `Comparer<T>.Default` / `EqualityComparer<T>.Default`.
  - How: previously a reflection-based helper produced a comparer type unknown at R2R build time, so its constructor and operations could fall back to interpretation. Now specialized helpers are precompiled and the needed comparer types are included in the R2R image.
- **Source-generated `EventSource` metadata** (`dotnet/runtime#121180`)
  - How: an internal source generator computes event metadata and provider GUIDs at framework build time for the framework's own `EventSource`s, including core runtime tracing. No reflection on first use.
  - Limits: internal to the framework; your own `EventSource` types are not covered by this change.
- **NativeAOT `AllocHeap` small blocks on Windows** (`dotnet/runtime#122822`)
  - How: use ordinary `new`/`delete` instead of reserving a 64 KB virtual region per block when only 4 KB was needed. Lower native startup footprint.
- **.NET MAUI on CoreCLR** (MAUI blog, .NET 11 Preview 4)
  - When it applies: MAUI apps targeting `net11.0-android`, `net11.0-ios`, `net11.0-maccatalyst` (and tvOS); Release and Debug.
  - How: same runtime as ASP.NET Core and desktop: same JIT, GC, diagnostics, bug fixes. Brings tiered JIT, R2R (default partial R2R), packaged PGO profiles, and a common base for NativeAOT.
  - Limits: Blazor WebAssembly stays on Mono. Not supported on CoreCLR in .NET 11: Android x86, Android API 23 and lower, embedding APIs; Android arm32 under review. Community reports show startup and app-size regressions in some larger Android apps (`dotnet/android#10588`, `#10914`). Debugger and Hot Reload on these platforms are young.
  - Opt back: `<UseMonoRuntime>true</UseMonoRuntime>`; available through .NET 11 servicing.
- **`Monitor` condition variable on the lock** (`dotnet/runtime#129083`)
  - When it applies: `Monitor.Wait` / `Pulse` / `PulseAll` (e.g. producer-consumer on `lock`).
  - How: waiter bookkeeping is stored directly on the lock instead of looked up through a `ConditionalWeakTable`. 0.84x time on ping-pong.
- **Redundant `volatile` removal in libraries** (`dotnet/runtime#125274`)
  - How: drop `volatile` from fields already protected by locks, `Interlocked`, or one-time init. Free on x86/x64 (strong memory model) except lost optimization freedom; on Arm it removes real memory fences.
- **Runtime hash-table synchronization** (`#125259`, `#124822`, `#129640`)
  - How: `HashMap` uses acquire/release instead of full barriers; read-mostly VM tables like `EEHashTable` use epoch-based reclamation so readers need not enter cooperative GC mode; byte-at-a-time hash replaced by xxHash reading 4 bytes at a time.
- **Thread-pool small work-item dispatch** (`dotnet/runtime#122726`)
  - How: fewer fences and shared-state updates, check in with the hill-climbing controller once per batch, less semaphore spinning, request another worker only when queued work needs it. Fewer workers woken just as the queue empties.
- **CA2027: `Task.Delay` in `WhenAny` timeout** (`dotnet/sdk#51452`)
  - When it applies: `await Task.WhenAny(someTask, Task.Delay(timeout))` used as a timeout.
  - How: analyzer flags the pattern and recommends `Task.WaitAsync` (available since .NET 6).

## Key Concepts
- **TPA list**: trusted platform assemblies; host-built list telling CoreCLR which assemblies resolve by simple name.
- **ReadyToRun (R2R)**: precompiled native code in the assembly that avoids JIT at startup; code not covered falls back to JIT or interpretation.
- **Partial R2R**: precompile only startup-relevant methods (MAUI default in .NET 11) to balance startup against package size.
- **Packaged PGO profile**: shipped profile data that guides which code to precompile and how to optimize it.
- **Condition variable**: per-lock object tracking `Monitor.Wait` waiters for `Pulse`.
- **Memory fence**: instruction that prevents CPU reordering; needed for `volatile` on Arm, mostly free on x86/x64.
- **Epoch-based reclamation**: readers mark an epoch; old data is freed only after all readers from older epochs leave. Lets readers skip heavier protection.
- **`Task.WaitAsync`**: returns a task that completes when the original completes, or faults with `TimeoutException`/cancellation, and cleans up its timer.

## Mental Models
- Think of startup as host (deps.json to TPA) then runtime (types, R2R vs JIT) then framework init (comparers, EventSource). .NET 11 trims each stage without code changes.
- Use `Task.WaitAsync(timeout)` whenever you mean "wait for X, but not longer than T". `WhenAny` + `Delay` leaves a live timer behind on every fast completion.
- Think of `volatile` as cheap on x86/x64 and not cheap on Arm64. If a field is already guarded by a lock or `Interlocked`, `volatile` only costs fences.
- Treat the MAUI CoreCLR switch as a platform migration, not a free upgrade: measure startup and package size against the .NET 10 Mono baseline per app.

## Anti-patterns
- **`Task.WhenAny(task, Task.Delay(timeout))` as a timeout**: each call leaves a pending `Timer` alive until it expires; on hot paths with long timeouts, thousands of timers pile up, raise memory, and slow other timer operations. Use `task.WaitAsync(timeout)`.
- **Redundant `volatile` on lock- or `Interlocked`-protected fields**: emits extra fences on Arm and blocks JIT reordering everywhere.
- **Assuming MAUI on CoreCLR is universally faster**: larger Android apps have regressed in startup or size. Measure on physical devices first.
- **Hand-written reflection-free comparer caches only to dodge startup interpretation**: `Comparer<T>.Default` / `EqualityComparer<T>.Default` are now R2R-precompiled.
- **Relying on Mono-specific APIs or dynamic code generation in MAUI libraries without testing**: CoreCLR differs; validate third-party libraries that use reflection or codegen.

## Code Examples
```csharp
// Flagged by CA2027: leaks a pending Timer whenever someTask wins
Task someTask = ...;
if (await Task.WhenAny(someTask, Task.Delay(timeout)) != someTask) // oops!
{
    throw new TimeoutException();
}

// Fix: same semantics, timer cleaned up, throws TimeoutException on expiry
await someTask.WaitAsync(timeout);
```
- **What it demonstrates**: the CA2027 timeout leak and its replacement.

```xml
<!-- Opt a .NET 11 MAUI app (Android, iOS, Mac Catalyst) back to Mono -->
<PropertyGroup>
  <UseMonoRuntime>true</UseMonoRuntime>
</PropertyGroup>
```
- **What it demonstrates**: the temporary escape hatch if CoreCLR blocks a release; supported through .NET 11 servicing.

## Reference Tables

| Method | Runtime | Mean | Ratio |
| --- | --- | --- | --- |
| PingPong_MonitorWaitPulse | .NET 10.0 | 4.194 μs | 1.00 |
| PingPong_MonitorWaitPulse | .NET 11.0 | 3.517 μs | 0.84 |

MAUI on CoreCLR, .NET 11:

| Item | Status |
| --- | --- |
| Android, iOS, Mac Catalyst, tvOS | CoreCLR default (Release and Debug) |
| Blazor WebAssembly | Stays on Mono |
| Android x86, Android API <= 23, embedding APIs | Not supported on CoreCLR |
| Android arm32 | Under review |
| Opt back | `<UseMonoRuntime>true</UseMonoRuntime>`, through .NET 11 servicing |
| Diagnostics | `dotnet-trace`, `dotnet-counters` work on device; `dotnet-dump` under consideration |
| Startup infra | Default partial R2R (`dotnet/maui#33388`), packaged PGO profiles (`dotnet/maui#33387`) |

MAUI migration validation checklist:

| Step | Check |
| --- | --- |
| 1 | Build and publish in Release targeting .NET 11 |
| 2 | Measure cold and warm startup on physical devices |
| 3 | Compare APK/AAB or IPA size against the .NET 10 build |
| 4 | Run full app flow: navigation, data loading, platform integrations |
| 5 | Check Hot Reload in the dev loop |
| 6 | Validate third-party libraries using reflection, dynamic codegen, or Mono-specific APIs |

## Worked Example
Measuring `Monitor.Wait`/`PulseAll` cost with BenchmarkDotNet:

- Setup: `[GlobalSetup]` starts a background responder thread that loops under `lock (_gate)`, waits while `_ping` is unchanged, copies it to `_pong`, and calls `Monitor.PulseAll`. `[GlobalCleanup]` sets `_stop`, pulses, and joins.
- Benchmark: `[Benchmark(OperationsPerInvoke = 2_000)]` takes the lock, then 2,000 times increments `_ping`, `PulseAll`s, and `Monitor.Wait`s until `_pong` matches. `OperationsPerInvoke` reports per-round-trip time.
- .NET 10: each `Wait`/`Pulse` resolved the lock's condition variable through a `ConditionalWeakTable` lookup.
- .NET 11 (`#129083`): the condition variable is stored on the lock itself. Mean per round trip 4.194 μs to 3.517 μs (0.84x).
- Lesson: for cross-thread primitives, keep the partner thread in setup/cleanup and use `OperationsPerInvoke` so thread start-up is not in the measurement.

## Key Takeaways
1. Upgrading to .NET 11 alone speeds host startup (fewer allocations building the TPA list) and avoids interpreted comparer and EventSource init. No code change needed.
2. Fix every CA2027 hit: replace `Task.WhenAny(t, Task.Delay(x))` timeouts with `t.WaitAsync(x)`.
3. Audit your own `volatile` fields if you target Arm64: remove it where a lock, `Interlocked`, or one-time init already provides ordering.
4. `Monitor.Wait`/`Pulse` and small thread-pool work items are cheaper; no need to swap to custom primitives for these reasons.
5. For MAUI: CoreCLR is the default on Android, iOS, Mac Catalyst. Measure cold/warm startup and package size against .NET 10 before shipping; keep `UseMonoRuntime` as a fallback.
6. Use `dotnet-trace` and `dotnet-counters` on mobile devices now that MAUI runs on CoreCLR.

## Connects To
- **Ch 1**: `OperationsPerInvoke`, `[GlobalSetup]`/`[GlobalCleanup]` for multi-threaded benchmarks.
- **Ch 3**: runtime async and other `Task` improvements beyond CA2027.
- **Ch 7**: tiering, PGO, OSR; `ConditionalWeakTable` dependent handles (also removed from the `Monitor` path here).
- **Ch 13**: `Comparer<T>.Default` / `EqualityComparer<T>.Default` used by collections and LINQ.
- **Ch 17**: `EventSource`, `dotnet-trace`, `dotnet-counters`.
- **Ch 20**: how `async`/`await` and `Task` work, for why leaked `Task.Delay` timers matter.
- **MAUI runtimes and compilation**: https://learn.microsoft.com/dotnet/maui/deployment/runtimes-compilation
- **`Task.WaitAsync`**: https://learn.microsoft.com/dotnet/api/system.threading.tasks.task.waitasync

## Key PRs
- `dotnet/runtime#123568` / `#123919` / `#125251` — cheaper `.deps.json` parsing and TPA list build.
- `dotnet/runtime#126204` — R2R-precompiled `Comparer<T>.Default` / `EqualityComparer<T>.Default`.
- `dotnet/runtime#121180` — source-generated framework `EventSource` metadata.
- `dotnet/runtime#122822` — NativeAOT `AllocHeap` small blocks via `new`/`delete` on Windows.
- `dotnet/maui#33388` / `#33387` — default partial R2R and packaged PGO profiles for MAUI.
- `dotnet/runtime#129083` — `Monitor` condition variable stored on the lock.
- `dotnet/runtime#125274` — remove redundant `volatile` in libraries (fewer Arm fences).
- `dotnet/runtime#124822` / `#129640` — epoch-based reclamation and xxHash for VM hash tables.
- `dotnet/runtime#122726` — lower thread-pool overhead for small work items.
- `dotnet/sdk#51452` — CA2027 analyzer for `Task.Delay` timeout leaks.
