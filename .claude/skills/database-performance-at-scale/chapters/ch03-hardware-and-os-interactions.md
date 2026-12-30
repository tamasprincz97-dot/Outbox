# Chapter 3: Database Internals: Hardware and Operating System Interactions
*Database Performance at Scale, pages 63–86*

## Core Idea
A database's latency and throughput depend on how it uses cores, memory, storage and the network: shared-nothing per-core design avoids lock costs, application-controlled caching and asynchronous direct I/O replace general-purpose kernel guesses, and the disk and NIC must be driven at the concurrency that keeps them busy without queueing. Much of the material comes from Seastar/ScyllaDB.

## Frameworks and Mechanisms

**Share nothing across cores.** Core clock speeds plateaued; performance grows by core count, so coordination across cores dominates. Coarse-grained locking makes threads wait; fine-grained locking is hard to program and costs even without contention. Cores are connected by what is effectively a network (dual bidirectional ring on Intel Xeon). Shared-nothing: shard requests onto cores, one application thread per core, communicate by explicit message passing, not shared memory. Cross-core sharing must be explicit (e.g., forward a request to the core owning the session state). The database should minimize cross-core communication and provide non-blocking primitives when it is needed. An NVMe request takes about 20 μs, enough for tens of thousands of instructions: treat the SSD like a networked device rather than with a blocking synchronous API.

**Futures-promises.** A future is a yet-undetermined result, a promise its provider; think of a single-use FIFO of length one (promise produces, future consumes). Optimized implementations for fine-grained non-blocking tasks must require no locking, not allocate memory, and support continuations. Benefit: no OS per-thread cost, near-full CPU use. Cost: user-space CPU scheduling and usually voluntary preemption, which is prone to phantom jams in producer-consumer patterns. Relevant because databases are often CPU-bound (in-memory engines, aggregates) and even I/O-dominated queries spend CPU on parsing and on collecting, converting and sending results.

**Execution stages (top-down CPU analysis).** Four components:
- *Frontend*: fetch/decode; latency limits (instruction cache misses) or bandwidth limits (decoders cannot keep up; fit hot path into the decoded μop cache (DSB) or loop stream detector (LSD)).
- *Bad speculation*: slots wasted on mispredicted branches.
- *Backend*: execution ports busy or cache misses; core bound (data dependency, too few units) or memory bound (cache levels, memory latency/bandwidth).
- *Retiring*: committed μops. 100 percent retiring means maximum IPC; the only further gain is fewer instructions.
Database requests often carry much logic and little data (transport, parsing, cache lookup, memtable apply), so they are frontend/instruction-cache bound. Trimming hot-path instructions has limited potential (code "freezes" at a minimum). Staged Event-Driven Architecture (SEDA) splits processing into a graph of stages, decoupling logic from event and thread scheduling, and tends to gain more.

**Memory allocation.** Two subsystems: allocation and cache control.
- *Log-structured / linear allocation*: known from filesystems that write sequentially to a circular log and handle updates the same way; they must reclaim obsolete log blocks, naively by rereading and rewriting the log and skipping obsolete blocks. The memory version advances a next-free pointer; fast allocation, cheap FIFO or whole-space deallocation (stack is the extreme case). As a general allocator it fragments; reclamation requires moving entries and patching references, infeasible for malloc and hard when pointers go to libraries you do not control (e.g., glibc); C++ move constructors help.
- *Pool (slab) allocation*: per-size regions of fixed chunks; allocate from a free slot, free by returning the slot to the slab's free list. No search for space, less fragmentation. Many general-purpose allocators use pools for small allocations, sometimes per thread to eliminate locking and improve CPU cache use.
- Choice: log-structured handles fragmentation of small sub-pools better; pools load the CPU less because nothing compacts.

**Cache control.** Kernel page cache (read/write, mmap): decades of tuned algorithms, guidance via madvise(2)/fadvise(2), but general-purpose guesses evict wrong pages, misorder I/O and read ahead unneeded data. I/O-level caching also forces conversion from on-disk format to in-memory representation (IMR) on every use (byte order at least). Object-level caching avoids that CPU waste but moves everything to the application: cross-core sync, coherence, invalidation, a collection able to hold millions to billions of small objects, and a different I/O approach.

**Four Linux file access methods.**
- *read/write*: copy from page cache; miss blocks the thread; writes usually just dirty the page cache for later writeback.
- *mmap*: map page cache into the address space; hits run at memory speed with no kernel; a miss page-faults and sleeps the thread.
- *Direct I/O (O_DIRECT)*: for when the application wants to schedule I/O itself. Same read/write syscalls, but the disk is accessed directly instead of the cache, so the calling thread is put to sleep unconditionally; the disk controller copies data directly to userspace, bypassing the kernel.
- *AIO/DIO*: asynchronous direct I/O; the thread submits with io_submit(2) and is not blocked, the I/O runs in parallel with the thread, and io_getevents(2) waits for and collects completions. Page cache bypassed; the controller copies to userspace. io_uring provides the same with fewer kernel calls, better cancellation and no surprise blocking; prefer it over legacy AIO.

| Characteristic | R/W | mmap | DIO | AIO/DIO |
|---|---|---|---|---|
| Cache control | Kernel | Kernel | User | User |
| Copying | Yes | No | No | No |
| MMU activity | Low | High | None | None |
| I/O scheduling | Kernel | Kernel | Mixed | User |
| Thread scheduling | Kernel | Kernel | Kernel | User |
| I/O alignment | Automatic | Automatic | Manual | Manual |
| Application complexity | Low | Low | Moderate | High |

Trade-offs:
- *Copying/MMU*: mmap wins when data is mostly cached (storage:RAM near 1:1); when storage far exceeds RAM every fault evicts a page, page tables churn, and page tables cost 0.2 percent of mapped size (100:1 means 20 percent of memory).
- *I/O scheduling*: kernel control causes write storms that hurt read latency and cannot tell important from background I/O. Bypassing makes the problem solvable, not solved.
- *Thread scheduling*: with kernel caching the app cannot predict hit rate, so it runs threads far above core count (about storage concurrency x small factor); with high hit rate they contend for cores. DIO lets the app adjust; AIO/DIO fully decouples threads from outstanding I/O.
- *Alignment*: block size typically 512 or 4096 bytes; the kernel often over-aligns to 4096; DIO can issue 512-byte reads, saving bandwidth on small items.
- *Complexity*: AIO/DIO needs your own cache algorithms, callbacks/coroutines, and reduces reuse of libraries.

**Filesystem vs raw disk.** Raw devices put block allocation, reclamation and crash integrity on the application. Filesystems are mature; performance difference is not drastic. XFS and Ext4 are good; fallocate(2) preallocates and enables extents, bringing file QoS close to raw devices. Appending writes need care so metadata (file size) updates do not dominate, but handle disk overwrite issues naturally; in-place updates at random offsets and sizes are something disks may not tolerate, even raw. In the cloud, local drives are ephemeral, so replication is mandatory.

**SSD behavior and the I/O Scheduler.** Disk speed is two-dimensional: IOPS and bytes/s, varying with request mix, queuing, concurrency, caching and age. Balance overwhelming against underutilizing: a full disk cannot prioritize latency-sensitive requests. An I/O Scheduler keeps enough concurrency inside the disk for maximum bandwidth but not so much that requests queue internally longer than needed (estimate capacity with Little's Law). ScyllaDB example: single-digit-ms queries alongside terabytes of compaction, streaming and decommission. Diskplorer graph of read latency vs small-read intensity (IOPS) and large-write intensity (bandwidth) on the NVMe disk of an AWS EC2 i3en.3xlarge marks the area where latency stays below 1 millisecond. That drive showed near half-duplex behavior: raising read intensity several times needs about the same reduction in write intensity.

**Networking.** Linux stack is mature; IRQ processing is billed to whatever process runs, so top can show 99+% CPU when 60 percent is packet processing. Limits for network-intensive apps: kernel-space stack (context switches, copies), time sharing (interrupts), heavy threading (locks, contention at high core counts). Remedies: user-space TCP; DPDK with poll mode instead of interrupts (fewer than 80 CPU cycles per packet); or IRQ binding: pin NIC IRQs (soft-IRQ follows) to dedicated cores or hyper-threads; on tens to hundreds of cores, use several network cores across NUMA nodes and receive packet steering.

## Key Concepts
- **Shared-nothing**: one thread per core, sharded data, message passing instead of shared memory.
- **Future/promise**: consumer and producer ends of a single-use one-slot queue, with continuations.
- **Phantom jam**: producer-consumer stall pattern under voluntary preemption.
- **SEDA**: request processing as a graph of stages to fix instruction-cache pressure.
- **Slab**: one or more contiguous memory pages of pre-allocated chunks.
- **IMR**: in-memory representation, differing from on-disk format.
- **I/O Scheduler**: component maximizing disk bandwidth while bounding latency for sensitive classes.
- **IRQ / soft-IRQ**: Linux two-step packet processing; bind both to chosen cores.

## Thresholds and Numbers
| Item | Value | Page |
|---|---|---|
| NVMe request time | about 20 μseconds | 64 |
| Max-IPC condition | 100 percent | 68 |
| mmap favorable storage:RAM | 1:1 | 77 |
| x86 page table cost | 0.2 percent of the size of the mapped files | 77 |
| Page tables at 100:1 | 20 percent of memory | 77 |
| Storage block size | 512 or 4096 bytes | 78 |
| Diskplorer "interesting area" | below 1 millisecond | 81 |
| Measured drive | AWS EC2 i3en.3xlarge | 81 |
| Kernel over-alignment | 4096 | 79 |
| Packet processing hidden in CPU | 60 percent | 83 |
| DPDK per packet | fewer than 80 CPU cycles per packet | 84 |

## Diagnostics and Procedures
- Classify CPU stalls with top-down analysis (frontend, bad speculation, backend, retiring) before optimizing.
- Measure disk read latency vs read IOPS and write bandwidth with Diskplorer (fio under the hood) to find the sweet spot and half-duplex behavior.
- Check whether "busy" process CPU is really IRQ/packet processing; bind NIC IRQs to dedicated cores.
- Compute page-table overhead for mmap: 0.2 percent x storage:RAM ratio.

## Anti-patterns
- **Locks shared across cores on the hot path**: contention or primitive overhead dominates.
- **Synchronous blocking API to NVMe**: wastes tens of thousands of instructions per request.
- **mmap with storage far larger than RAM**: page-table churn and memory overhead.
- **Kernel-controlled I/O scheduling for mixed foreground/background**: write storms and background I/O hurt latency.
- **Saturating the disk queue**: the disk can no longer favor latency-sensitive requests.
- **Random-offset in-place updates**: disks may not tolerate the pattern.

## Key Takeaways
1. Prefer designs where each core owns its data and talks to others by messages.
2. If the application knows its access pattern, own the cache and the I/O schedule (DIO/AIO, io_uring), accepting the complexity.
3. Drive disks at the concurrency that saturates bandwidth without internal queueing, and prioritize latency-sensitive I/O.
4. Use XFS or Ext4 with fallocate; favor appends over random in-place updates.
5. Account for network IRQ cost; pin it to dedicated cores at high packet rates.

## Connects To
- **Ch 1**: maintenance load (compaction, backups) competing with user I/O.
- **Ch 2**: item size, cache misses and write-heavy storage needs.
- **Ch 4**: in-memory collections chosen to hold millions of cached objects, and branch misprediction.
