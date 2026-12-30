# Chapter 6: Definitive Signs, What to Collect, FAQ
*.NET Memory Performance Analysis, lines 1397–1671*

## Core Idea
Three GCStats patterns are unambiguous perf problems (long suspension, random long pauses, mostly full blocking GCs), still to be prioritised against your perf goal. When escalating, send the runtime FileVersion, environment, your diagnostics and a top-level GC trace. A full blocking GC only removes what nothing holds.

## Frameworks and Mechanisms

### Definitive signs (1397–1441)
Prioritise even these: very long GC pauses that do not affect your metrics are not where to spend time.

**Suspension is too long.**
- Columns: Suspend Msec and Pause Msec.
- Normal: way less than 1ms per suspension. 10s or 100s of ms: definitive problem.
- Debug it if most of the GC pause is suspension, especially consistently, and total GC pause is too much. Mock: GC 10 suspend 150 of pause 180; GC 11 suspend 190 of 200.
- Procedure: stop trigger on suspension with a ThreadTime (or Default) kernel trace (Ch 5).

**Random long GC pauses.**
- Columns: Suspend Msec, Pause Msec, Promoted MB.
- A GC promotes no more than usual yet takes much longer. Mock: GCs 10–12 promote 2.0, 2.1, 2.2 MB with suspend 0.01; pauses 5, 200, 6 ms. Something went wrong during GC 11.
- The same cause can also produce a long suspension in that GC.
- Procedure: StopOnGCOverMSec trace, CPU Stacks over the GC's time range, all processes (Ch 5).

**Most GCs are full blocking.**
- Columns: Trigger Reason, Gen, Pause Msec.
- Full blocking GCs take long on a large heap. "We shouldn't be doing full blocking GCs all the time, period." Under high memory load their purpose is to reduce the heap so load is no longer high; GC has mechanisms such as provisional mode (high memory load plus heavy pinning) to avoid more full blocking GCs than necessary.
- Most common cause: induced full blocking GCs, trivial to see. Mock: GCs 10–12, Trigger Reason Induced, Gen 2NI, pauses 1000, 1100, 1000 ms.
- Procedure: GCTriggered stacks to find the inducing code (Ch 5).

### What to provide when asking for help (1443–1518)
**Runtime file version.** Version-to-public-name mapping is hard, so give the dll's FileVersion: branch name (.NET Framework) or commit (.NET Core).
- Windows PowerShell: `(Get-Item C:\Windows\Microsoft.NET\Framework64\v4.0.30319\clr.dll).VersionInfo.FileVersion` (e.g. `4.8.4250.0 built by: NET48REL1LAST_C`), same for coreclr.dll (`... @Commit: <sha>`).
- Linux: `strings <dotnet>/shared/Microsoft.NETCore.App/<ver>/libcoreclr.so | grep "@(#)"`.
- windbg: `lmvm coreclr` shows FileVersion; windbg can load Linux core dumps.
- ETW: `KernelTraceControl/ImageID/FileVersion` event; it may be absent, so give the version anyway.

**Environment.** OS; machine cores and memory; standalone or container, with container memory/CPU limits; GC configs as env vars or app/runtime config (e.g. Server GC changes memory usage a lot).

**Diagnostics already performed** and the conclusions.

**Perf data.**
- A top-level GC trace first, unless your diagnostics show it is unnecessary.
- Often a trace with CPU samples, to look at GC work in detail: `PerfView /nogui /KernelEvents=Process+Thread+ImageLoad+Profile /ClrEvents:GC+Stack /clrEventLevel=Informational /BufferSize:3000 /CircularMB:3000 /MaxCollectSec:600 collect gc-with-cpu.etl` (10 minutes; not enough info to decode managed frames, fine for GC work).
- More traces may be requested based on the first ones.
- Dumps are generally poor for perf; share them if they are all you have and access is granted.
- Counters are for monitoring and usually insufficient for diagnosis; expect to be asked for a GC trace.

### FAQ #1: regression after upgrading .NET with unchanged code (1522–1544)
- Not necessarily GC. GC reacts to allocations and survival; your process runs library code too, and between major versions libraries change hugely along with the runtime.
- If full blocking GCs happen (induced, on your behalf, or natural), the heap is at its smallest; a larger heap means you or libraries hold more memory. Check for **2N** GCs in a top-level GC trace (2NI = induced).
- No 2N GCs, or not a heap-size regression: start by checking whether allocations increased (Ch 5 allocation measurement). If survival changed, collect top-level GC traces on old and new versions, compare categories, then follow the symptom procedures.
- Since .NET 6 the GC/runtime interface is kept backward compatible: best, use a standalone GC dll so only GC changes; next best, replace only coreclr.dll to separate runtime from library changes. At System.Private.CoreLib "the bets are off".

### FAQ #2: why isn't GC collecting these objects? (1546–1626)
- In a full blocking GC, GC does not decide lifetime; user roots do. Anything left is held by your code or libraries. An unfreed strong handle keeps its object; async pinned handles are strong handles.
- "Heap still big after induced or blocking gen2 GCs": first verify with a GC trace that the GC really happened (user errors occur). Then:
  - High fragmentation: pins GC cannot move. To include the LOH: `GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce; GC.Collect(2, GCCollectionMode.Forced, true, true);`. Still much free space: investigate what creates the pins (Ch 5 C4).
  - Low fragmentation: objects are held live: leak investigation (Ch 5 B1).
- "Heap only shrank on the last of several full blocking GCs": something held the objects until then; GC did not "work too slowly". One cause: finalizable objects holding other objects, whose finalizers had not run yet.
- "o is unused when I call GC.Collect, why isn't it collected?": JIT may extend a local's lifetime to the end of the method. Allocate it in a separate `[MethodImpl(MethodImplOptions.NoInlining)]` method, then `GC.Collect()`; the weak handle's Target becomes null.

### FAQ #3: why care about OS differences? (1628–1634)
Behaviour is not always identical. Example: on Linux, case-sensitive directory names made a directory-name comparison create new objects, 10x more allocations than on Windows. Some OS features or APIs differ. Capture perf data and compare.

### FAQ #4: "% time in GC" counter shows 99% (1636–1653)
- .NET Framework "% Time in GC": percentage since the last GC cycle, updated only at the end of every GC, last observed value, not an average. .NET Core: "% Time in GC since last GC".
- Sampled once every 10 minutes right after an expensive GC, it reads 99% for 10 minutes.
- A cumulative counter was requested (runtime issue 69324). Meanwhile: capture a top-level GC trace, or sample more often (more storage).

### FAQ #5: getting help efficiently (1655–1671)
- Summarise the problem in a few sentences: problem, root cause, workarounds, then an optional details section.
- Provide the info above. A dump is often unhelpful; one without access permission is useless.
- Sanity-check the trace: right scenario, useful info, requested events.
- Show the data and analysis you already did.

## Key Concepts
- **Suspend Msec**: thread suspension time, included in Pause Msec.
- **2N / 2NI**: full blocking gen2 GC / induced one.
- **Provisional mode**: GC mechanism for high memory load plus heavy pinning.
- **Standalone GC dll**: a GC shipped alone to isolate GC changes.
- **FileVersion**: runtime dll version resource with branch or commit.

## Thresholds and Numbers
| Item | Value | Line |
|---|---|---|
| Normal suspension | way less than 1ms | 1404 |
| Definitive long suspension | 10s or 100s of ms | 1404 |
| Long-suspension mock GC 10 suspend | 150 | 1412 |
| Long-suspension mock GC 11 pause | 200 | 1413 |
| Random long pause mock (GC 11) | 200 | 1424 |
| Induced full blocking mock pause | 1100 | 1438 |
| CPU-sample trace duration | /MaxCollectSec:600 | 1510 |
| GC/runtime interface compatible since | .NET 6 | 1544 |
| Linux allocation example | 10x more allocations | 1632 |
| Counter sampling example | once every 10 minutes | 1648 |

## Diagnostics and Procedures
1. Scan GCStats: Suspend Msec close to Pause Msec; Pause Msec spikes with flat Promoted MB; Gen column dominated by 2N/2NI.
2. 2NI: find the caller via GCTriggered stacks.
3. Before escalating: FileVersion, environment, GC configs, GCCollectOnly trace, CPU-sample trace; sanity-check the traces.
4. Upgrade regression: 2N present? allocation volume? diff old/new GC traces; isolate with standalone GC or swapped coreclr.dll.

## Worked Example
GCs 10–12 (1419–1427) promote about 2 MB each with 0.01 ms suspension; pauses 5, 200 and 6 ms. Equal work, a 40 times longer pause: something outside GC work hit GC 11. Debug with StopOnGCOverMSec and CPU Stacks across processes.

## Anti-patterns
- **Reading "% Time in GC" as an average**.
- **Blaming the GC for every upgrade regression**.
- **Sending only dumps or counters**.
- **Fighting fragmentation while holding async pinned handles**.

## Key Takeaways
1. Long suspension, flat-promotion pause spikes and mostly full blocking GCs are certain problems; fix them when they touch your metric.
2. Remove code that induces 2NI GCs.
3. Large heap after full blocking GCs: roots (low fragmentation) or pins (high fragmentation).
4. Report FileVersion and environment with every trace.

## Connects To
- **Ch 2**: roots, finalizers, pinning, the full blocking GC rule.
- **Ch 4**: GCStats columns and collection commands.
- **Ch 5**: procedures behind each sign.
