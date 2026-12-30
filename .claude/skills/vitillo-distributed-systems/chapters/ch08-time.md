# Chapter 8: Time
*Understanding Distributed Systems, 2nd ed., pages 81–87*

## Core Idea
A distributed system has no shared global clock, and wall clocks drift and jump, so physical timestamps cannot reliably order events across processes. Logical clocks order events by causality instead. A Lamport clock gives a total order that agrees with causality. A vector clock can also detect concurrency.

## Frameworks and Mechanisms

**Physical clocks.** Quartz clocks are cheap but inaccurate. Their **drift** (running faster or slower) depends on manufacturing and temperature. **Skew** is the difference between two clocks at a given moment. Clocks are synced periodically with more accurate sources, such as atomic clocks, through **NTP**. The NTP client estimates its skew from a server timestamp corrected for the estimated network latency, then adjusts its clock. The adjustment makes the clock **jump** forward or backward. As a result, a later operation can get an earlier timestamp.

**Monotonic clock.** Counts seconds since an arbitrary point (for example boot) and only moves forward. It is unaffected by jumps. Use it to measure elapsed time on one node. It is useless for comparing timestamps from different nodes.

**Happened-before.** Within a single-threaded process, one operation always comes before another, and the first can affect the second. Sending a message creates a **synchronization point**: everything the sender did before sending happened before everything the receiver does after receiving.

**Lamport clock.** Each process keeps a counter:
1. Start at 0.
2. Increment by 1 before executing an operation.
3. On send, increment by 1 and attach the counter to the message.
4. On receive, set the counter to max(local, received), then increment by 1.
Guarantee: if O1 happened-before O2, then ts(O1) < ts(O2). The converse does not hold. A lower timestamp does not imply causality, and unrelated operations can share a timestamp. To get a **strict total order**, break ties by an arbitrary process order, for example the process ID. The clock assumes crash-stop. For crash-recovery, persist the counter, for example on disk.

**Vector clock.** Each process keeps an array with one counter per process (a dictionary in practice):
1. All counters start at 0.
2. On an operation, increment your own entry by 1.
3. On send, increment your own entry and attach a copy of the array.
4. On receive, take the element-wise max of the two arrays, then increment your own entry.
Comparison, which gives a **partial order**: T1 happened-before T2 if every counter in T1 is less than or equal to the matching counter in T2 and at least one is strictly less. If neither happened-before the other, the operations are **concurrent**. Guarantee: a smaller timestamp implies happened-before. Cost: storage on each process grows linearly with the number of processes, which hurts with many clients. Dotted version vectors address this.

**When physical clocks are good enough.** Timestamping logs that are used only for debugging.

## Key Concepts
- **Clock drift**: the rate at which a clock runs fast or slow.
- **Clock skew**: the difference between two clocks at one moment.
- **NTP**: a protocol that syncs a clock against a server, corrected for estimated latency. It can make the clock jump.
- **Monotonic clock**: a forward-only elapsed-time counter, meaningful only on its own node.
- **Logical clock**: measures time in operations, not wall time.
- **Happened-before**: a causal order created by sequence within a process and by message passing.
- **Total order / partial order**: in a total order every pair is comparable. In a partial order some pairs are not.

## Thresholds and Numbers
| Item | Value | Page |
|---|---|---|
| Atomic clock accuracy | accurate to 1 second in 3 million | 82 |
| Lamport clock initial value | The counter is initialized with 0. | 83 |
| Lamport and vector clock increment | by 1 | 83 |
| Vector clock storage per process | grows linearly with the number of processes | 86 |

The atomic clock line continues on the next line as "years".

## Worked Example
**Figure 8.1 (Lamport, three processes).** Operation D happened before F, and their timestamps are 4 and 5, which agrees with causality. A and E are unrelated and both have timestamp 1. If you break ties by process ID (1, 2, 3), E orders after A. E's timestamp is lower than C's, but E did not happen before C, so a Lamport order does not show causality.
**Figure 8.2 (vector clocks, P1 to P3).** Each process holds [C_P1, C_P2, C_P3]. B's vector is less than or equal to C's in every entry and strictly less in at least one, so B happened before C. E and C cannot be compared, so they are concurrent.

## Anti-patterns
- **Ordering events across nodes by wall-clock timestamps**: drift, skew and NTP jumps make the order wrong. A later operation can carry an earlier timestamp.
- **Measuring durations with the wall clock**: jumps corrupt the result. Use the monotonic clock.
- **Comparing monotonic timestamps across nodes**: they have no shared origin.
- **Reading causality from Lamport timestamps**: a lower timestamp does not mean happened-before. Use vector clocks when you need it.
- **Vector clocks with very many participants**: the size grows linearly with them. Consider dotted version vectors.

## Key Takeaways
1. Use the monotonic clock for timeouts and elapsed time, and never the wall clock.
2. Order cross-process events with logical clocks, not physical timestamps.
3. Use a Lamport clock with process-ID tie-breaking for a total order that agrees with causality.
4. Use a vector clock when you must detect concurrent updates, and budget for its linear size.
5. Persist logical clock state if processes can crash and recover.

## Connects To
- **Ch 4**: DNS TTLs are one use of time.
- **Ch 7**: timeouts are another, and they need a monotonic clock.
- **Ch 6**: the Lamport clock's crash-stop assumption and how to adapt it to crash-recovery.
- **Later chapters**: practical uses of logical clocks come later in the book.
