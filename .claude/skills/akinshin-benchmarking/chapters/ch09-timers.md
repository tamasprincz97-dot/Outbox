# Chapter 9: Hardware and Software Timers

## Core Idea
Every measurement passes through a timer chain: hardware counter → OS API → .NET API. Each layer has its own resolution, latency and failure modes. Know the nominal vs actual numbers of the clock you use, and design measurements so the timer error is negligible.

## Frameworks Introduced
- **Hardware timer** = Tick generator + Tick counter + Tick counter API.
- **Quantizing error**: ±1 tick per timestamp, so an interval has ±2 ticks of error. Two equal measured intervals may differ in reality, and a larger measured interval may be shorter in reality.
- **Nominal vs actual**: frequency, resolution and granularity each have a declared (nominal) value and a real (actual) one. Always ask which one a number means.
- **Accuracy ≈ Latency + Resolution** when latency isn't negligible. Example: HPET Stopwatch resolution 70 ns + latency 700 ns ≈ 770 ns.
- **TSC generations**: Variant → Constant → Invariant.
- **Windows API groups**: System timer, System ticks, High-resolution timer.
- **Five timestamping pitfalls**: Small Resolution, Counter Overflow, Time Components and Total Properties, Changes in Current Time, Sequential Reads.
- **History of Magic Numbers**: NTSC subcarrier 3.579545 MHz; the 4× crystal is 14.31818 MHz → HPET 14.31818 MHz, ACPI PM 3.579545 MHz, PIT 1.193182 MHz, 8088 CPU 4.77 MHz.

## Key Concepts
- **Nominal resolution**: duration of one tick (1/nominal frequency).
- **Actual resolution (granularity)**: the minimum positive difference between two measurements.
- **Timestamp latency**: the cost of one API call (access time, timer overhead).
- **Precision**: random error (spread). It can't be finer than the nominal resolution.
- **Accuracy**: systematic error vs the true value. It can't be finer than precision or actual resolution.
- **Max frequency offset**: deviation in ppm (70 ppm ≈ ±0.0035%); usually negligible.
- **Invariant TSC**: a constant rate in all P/C/T states; safe as a clock source.
- **Current Timer Interval (CTI)**: the Windows system timer period (0.5–15.625 ms), which drives DateTime and Sleep.

## Reference Tables

**Hardware timers**

| Timer | Frequency | Notes |
|---|---|---|
| TSC | ≈ nominal CPU frequency | `RDTSC` is not serializing: use `CPUID`, `LFENCE;RDTSC` or `RDTSCP`. About 24–25 cycles on Haswell/Skylake. Variant TSC breaks under frequency scaling and gives unsynchronized cores (negative `ping` times). Check `Coreinfo` (`TSC-INVARIANT`) or `/proc/cpuinfo` (`constant_tsc nonstop_tsc`) |
| HPET | 14.31818 MHz | Huge latency. Windows: `bcdedit /set useplatformclock true` (or `/deletevalue`; check with `/enum`). Linux: `/sys/devices/system/clocksource/clocksource0/` |
| ACPI PM | 3.579545 MHz | Huge latency |

**.NET APIs** (Ivy Bridge i7-3615QM examples; treat the version-specific rows as historical)

| API | Typical actual resolution | Latency |
|---|---|---|
| `DateTime.UtcNow`, Windows (Framework / Core 1.x) | = CTI: 0.5–15.625 ms | 6–7 ns |
| `DateTime.UtcNow`, Windows, Core 2.x (precise) | 0.4–0.5 µs | 18–19 ns |
| `DateTime.UtcNow`, Linux, Core 2.x | 0.1 µs | 26–30 ns |
| `DateTime.UtcNow`, macOS | 1 µs | 36–40 ns |
| `Environment.TickCount`, Windows | 15.625 ms (deltas 0/15/16) | 2–3 ns |
| `Environment.TickCount`, Linux / macOS | 4 ms / 1 ms | 8–80 ns |
| `Stopwatch`, Windows TSC (QPC = TSC/1024) | 400–500 ns | 15–25 ns |
| `Stopwatch`, Linux/macOS .NET Core, TSC | 70–80 ns | 30–40 ns |
| `Stopwatch`, any OS on HPET/ACPI PM | 1.8–1.9 µs | 900–950 ns |
| `Stopwatch`, macOS .NET Core 2.0.x (regression) | 1 µs | 90–100 ns |

`Stopwatch.Frequency`: Windows with HPET = 14,318,180; Windows on TSC = TSC/1024 (about 2–4·10⁶); Mono = 10⁷; .NET Core on Unix = 10⁹. The book's printed list swaps the two Windows cases; its own worked example confirms HPET → 14.31818 MHz.

**OS APIs**
- **Windows system timer**: `GetSystemTimeAsFileTime` (100 ns units since 1601). Resolution = CTI: default 15.625 ms (64 Hz), minimum 0.5 ms. Any process can change it via `timeBeginPeriod` / `NtSetTimerResolution` (browsers request 1 ms). Inspect with `ClockRes` or `powercfg -energy duration 10`. `Thread.Sleep(1)` takes about 15.6 ms at the default and about 1.5 ms at 1 ms.
- **Windows ticks**: `GetTickCount` (32-bit, wraps at 49.7 days), `GetTickCount64`.
- **Windows QPC**: independent of UTC, DST and time zones. The fast path is a raw `rdtsc` (no syscall). History: XP cross-core issues; Vista HPET/ACPI PM; Win7 mostly TSC; Win8+ TSC. Precise wall time: `GetSystemTimePreciseAsFileTime` (Win8+).
- **Unix**: `clock_gettime` (1 ns granularity) via vDSO. Use `CLOCK_MONOTONIC` for benchmarking (`_RAW` isn't NTP-adjusted). macOS: `mach_absolute_time` × numer/denom; `clock_gettime` only from 10.12. `gettimeofday` (1 µs) is the fallback.

## Anti-patterns (the five pitfalls)
1. **Small Resolution**: error ≈ ±2× resolution per measurement. Even 1000 invocations at 2 µs leave ±4 ns per operation. Fix: many invocations per iteration.
2. **Counter Overflow**: `TickCount` (int) wraps after about 49d 17h, and doesn't start at 0 at boot (Windows debug builds start one hour before rollover). DateTime is safe until 9999; Stopwatch at 1 ns ticks is safe for about 292 years. Fix: avoid TickCount in long-running services.
3. **Time Components vs Totals**: `TimeSpan.Milliseconds` is a component (sleep 2500 ms → 500). Fix: `TotalMilliseconds`.
4. **Changes in Current Time**: NTP / timesyncd adjustments (sometimes both fighting), DST (1 h error with `Now`), time zone changes (Samoa skipped 30 December 2011), manual changes. Fix: UTC at minimum; Stopwatch for intervals.
5. **Sequential Reads**: back-to-back reads can differ by anything ≥ 0. On macOS Core 2.1 over 1e8 calls: about 92M zeros and a max of 12.3 ms. A single-shot measurement is methodologically wrong. A real AsyncIO bug read `ElapsedMilliseconds` twice in one expression and got −1. Fix: read once into a local.

## Worked Example
**Accuracy budget.** A 100 Hz timer measures a 1 s interval as 118–122 ticks: resolution 10 ms, precision about 40 ms, accuracy about 200 ms.

Now the HPET case. Stopwatch nominal resolution is 70 ns but latency is about 700 ns, so the accuracy of one interval is about 770 ns. To get ±1% error per operation you need iterations ≫ 77 µs, i.e. about 100 ms per iteration, which matches the ch02/ch04 minimum iteration time. Before trusting fine timings, check the clock source (`bcdedit /enum`, `current_clocksource`) and `Stopwatch.Frequency`.

## Key Takeaways
1. Use Stopwatch for intervals, `DateTime.UtcNow` for log timestamps, and TickCount only for cheap coarse values on Windows.
2. Make each iteration much longer than (resolution + latency).
3. Check the clock source: HPET makes Stopwatch about 2 µs resolution and about 1 µs latency.
4. Other apps change the Windows timer interval, which changes DateTime and Sleep behavior.
5. Don't use raw RDTSC in production measurements. If you must, serialize it and confirm the TSC is invariant.
6. Read elapsed time once; never compute an interval from two reads of a running stopwatch in one expression.

## Connects To
- **ch02**: pitfalls 1 and 6.
- **ch04**: how many iterations are needed to beat quantization noise.
- **ch03**: OS and hardware environment layers.
