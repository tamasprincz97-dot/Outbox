# Chapter 15: Locks on Memory Structures
*PostgreSQL 14 Internals, pages 240–247*

## Core Idea
Shared memory structures are protected by cheap short-term locks — spinlocks without any instrumentation and lightweight locks (lwlocks) with wait events but no queue — and the only way to see where time goes is to sample `pg_stat_activity` wait events over time.

## Mechanisms

### Spinlocks
- The simplest lock: protects particular memory cells for a few CPU cycles. Built on atomic CPU instructions such as compare-and-swap.
- Exclusive mode only. A process that finds it taken busy-waits ("spins") repeating the instruction; if it still fails after a set interval, it pauses and starts another loop.
- Worth it only when conflicts are rare, so a retry succeeds within a few instructions.
- No deadlock detection, no instrumentation, no user-visible names; correctness is the developers' responsibility.

### Lightweight locks (lwlocks)
- Held for the time needed to process a data structure (a hash table, a list of pointers); usually short, longer when protecting I/O.
- Two modes: exclusive (modification) and shared (read-only).
- **No queue**: when several processes wait, one of them gets the lock more or less at random. Under high concurrency this causes unpleasant effects.
- No deadlock checks, but they are instrumented: waits are visible as `LWLock` wait events named after the lock or its tranche.

### Buffer cache locks
- **BufferMapping** lwlock: protects the hash table that maps pages to buffers; shared for lookup, exclusive for changes. Very hot, so it is a **tranche of 128** locks, each guarding a part of the hash table (16 locks since 8.2, 128 since 9.5; possibly still not enough on modern many-core machines).
- **Buffer header spinlock**: protects the buffer header. Some operations, such as incrementing the usage count, use atomic instructions without any lock.
- **BufferContent** lwlock (in the buffer header): taken to read a page, usually only while tuple pointers are read; afterwards the buffer pin is enough protection. Taken exclusively to modify the page.
- **Buffer pin**: protection that keeps a buffer in use after the content lock is released; waits on pins appear as the `BufferPin` wait type.
- **BufferIO**: set during a read from or write to disk; an attribute used as a lock, telling other processes wanting the page to wait for the I/O to finish.
- **Buffer strategy spinlock**: one common spinlock protecting the free-buffer pointer and the clock hand of eviction.

### WAL buffer locks
- **WALBufMapping** lwlock: a single lock for the WAL buffer hash table, because WAL cache is small (usually 1/32 of the buffer cache) and access is ordered.
- **WALWrite** lwlock: one process at a time writes WAL pages to disk.
- **Insert position spinlock**: space reservation in a WAL page is strictly ordered and protected by this spinlock on the insertion pointer.
- **WALInsert** tranche of 8 lwlocks: after reserving space, a process takes any one of them to fill the reserved space, so several processes copy records in parallel.

### Wait events
- `log_lock_waits` (off) logs every heavyweight lock wait longer than `deadlock_timeout` (1s), reported when the deadlock check completes.
- `pg_stat_activity.wait_event_type` / `wait_event` (since 9.6) show what any process, backend or background, is waiting for right now.
- Wait types: lock-related `Lock` (heavyweight), `LWLock`, `BufferPin`; other events `IO`, `Client` (waiting for data from the client), `IPC` (data from another process), `Extension`; usually-normal idle waits `Activity` (background process main loop) and `Timeout`.
- Only waits instrumented in the source appear. An empty wait event does not mean the process is not waiting; that time is unaccounted for.

### Sampling
- `pg_stat_activity` shows only the current state; nothing is accumulated. Collect wait data by sampling at regular intervals.
- Sampling is stochastic: the shorter a wait relative to the sampling interval, the lower its chance of being caught. Longer intervals need more samples; higher sampling rates cost more overhead. Sampling is nearly useless for short-lived sessions.
- No built-in sampler; use the `pg_wait_sampling` extension (must be in `shared_preload_libraries`, restart, then `CREATE EXTENSION`). It keeps a history ring buffer and a cumulative per-process profile in `pg_wait_sampling_profile`.
- Default `pg_wait_sampling.profile_period` = 10ms, i.e. 100 samples per second: divide `count` by 100 to estimate seconds.

## Key Concepts
- **Spinlock**: exclusive busy-wait lock on atomic instructions; no instrumentation.
- **Lightweight lock (lwlock)**: shared/exclusive lock on a memory structure; instrumented, no fair queue.
- **Tranche**: a group of lwlocks protecting parts of one structure (BufferMapping x128, WALInsert x8).
- **Buffer pin**: keeps a buffer in use so the content lock can be released early; waits show as `BufferPin`.
- **Unaccounted-for wait time**: waiting that is not instrumented and shows as no wait event.
- **Waits profile**: accumulated count of sampled wait events per process.

## Parameters and Defaults
| Parameter | Default (PG14) | What it controls |
|---|---|---|
| `log_lock_waits` | off | Log heavyweight lock waits longer than `deadlock_timeout` |
| `deadlock_timeout` | 1s | Threshold used by `log_lock_waits` |
| `shared_preload_libraries` | not stated | Must include `pg_wait_sampling` to load the sampler |
| `pg_wait_sampling.profile_period` | 10ms | Profile sampling interval (100 samples/s) |

## Diagnostics
- Current waits of all processes:
  ```sql
  SELECT backend_type, wait_event_type AS event_type, wait_event
  FROM pg_stat_activity;
  ```
  Background processes in `Activity` are idle; a client backend with an empty wait is running (or in uninstrumented waiting).
- Waits profile of a process:
  ```sql
  ALTER SYSTEM SET shared_preload_libraries = 'pg_wait_sampling';
  -- restart, then:
  CREATE EXTENSION pg_wait_sampling;
  SELECT pid, event_type, event, count
  FROM pg_wait_sampling_profile WHERE pid = 36367
  ORDER BY count DESC LIMIT 4;
  ```
  `count / 100` approximates seconds at the default period. A high `LWLock` entry names the contended lock or tranche (e.g. `WALWrite`, `BufferMapping`).

## Worked Example
A 60-second `pgbench` run profiled with `pg_wait_sampling`: top waits `IO / WALSync` 3478, `IO / WALWrite` 52, `Client / ClientRead` 30, `IO / DataFileRead` 2 — the time goes into flushing WAL. `WALSync` is instrumented only since v12; on older versions this wait would be invisible. With the file system slowed to 0.1 s per I/O (slowfs): `IO / WALWrite` 3603, `LWLock / WALWrite` 2095, `IO / WALSync` 22, `IO / DataFileExtend` 19. Now processes also queue on the `WALWrite` lwlock that serializes WAL writing. That lock was taken in the first run too, but its waits were shorter than the sampling interval and barely showed up: short waits need long sampling.

## Anti-patterns
- **Reading a single `pg_stat_activity` snapshot as a profile**: it has no history; sample over time.
- **Treating an empty wait event as "not waiting"**: the wait may simply be uninstrumented.
- **Profiling short waits with few samples or short-lived sessions**: they are missed by stochastic sampling.

## Applies to Queue Tables
Inference from the chapter, not the author's claim.
- An outbox commits many small transactions; expect `IO / WALSync` and `LWLock / WALWrite` to dominate the waits profile when commit throughput is the limit, rather than `Lock` waits.
- Distinguish claim contention (`Lock / transactionid` or `Lock / tuple`) from memory contention (`LWLock / BufferMapping`, `LWLock / WALInsert`) by sampling the dispatcher and producer backends under load.
- `pg_wait_sampling` needs a restart and a preload entry; set it up on the benchmark server before a measurement run, and run long enough that short waits accumulate counts.

## Key Takeaways
1. Spinlocks are invisible; lwlocks are visible as `LWLock` wait events but grant waiters in random order.
2. BufferMapping (128 locks) and WALInsert (8 locks) are tranches to reduce contention; WALWrite and WALBufMapping are single locks.
3. Use `pg_stat_activity` for the current wait and `pg_wait_sampling_profile` for accumulated waits; divide counts by 100 at the default period.
4. Turn on `log_lock_waits` to log heavyweight waits beyond `deadlock_timeout`.
5. Short waits need long sampling; uninstrumented waits never appear.

## Connects To
- **Ch 12**: heavyweight locks that appear as `Lock` waits.
- **Ch 13**: `deadlock_timeout` and the deadlock check behind `log_lock_waits`.
- **Ch 14**: `extend` lock waits during concurrent inserts.
