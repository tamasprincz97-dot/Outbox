# Chapter 6: System models
*Understanding Distributed Systems, 2nd ed., pages 73–77*

## Core Idea
A system model states exactly what processes, links and timing can and cannot do, so you can reason about an algorithm's correctness apart from the technology underneath. The default for the rest of the book is fair-loss links, crash-recovery processes and partial synchrony. Every model is a simplification, so ask how an algorithm built on it could break in practice.

## Frameworks and Mechanisms

**Coordination as the goal (Part II introduction).** A distributed application should give its users the illusion that they are talking to one coherent node. A perfect illusion is not always possible or desirable, but some coordination is always needed. Part II builds it in this order: system models (ch 6), failure detection (ch 7), time and order (ch 8), leader election (ch 9), replication with the CAP and PACELC trade-off between consistency and availability or performance (ch 10), weaker models such as strong eventual consistency and causal consistency (ch 11), ACID transactions across partitions or services (ch 12), and long-running non-blocking atomic transactions that give up isolation, as used in microservices (ch 13). To get deeper than a book can go, make reading papers a habit.

**Link models** (from weakest to strongest):
- **Fair-loss link**: messages can be lost and duplicated, but if the sender keeps retransmitting, the message eventually arrives.
- **Reliable link**: each message is delivered exactly once, with no loss or duplication. You build it on a fair-loss link by deduplicating at the receiver.
- **Authenticated reliable link**: a reliable link where the receiver can also authenticate the sender.
TCP implements reliable transmission (and more), and TLS implements authentication (and more), both on top of fair-loss links.

**Process failure models:**
- **Arbitrary-fault ("Byzantine")**: a process can deviate from its algorithm in any way, through bugs or malice. A system under this model can tolerate up to one third of its processes being faulty and still be correct. It is used for safety-critical systems (aircraft engines, nuclear plants) and for systems where no single entity controls all the processes (Bitcoin). The book does not cover it further.
- **Crash-recovery**: a process follows its algorithm, but can crash and restart at any time and loses its in-memory state. This is the book's default.
- **Crash-stop**: a process follows its algorithm and never comes back after a crash. It models unrecoverable hardware faults and makes algorithms simpler.

**Timing models:**
- **Synchronous**: a message or an operation never takes longer than a known bound. This is unrealistic, because networks can be very slow and processes stall on garbage collection or page faults.
- **Asynchronous**: a message or an operation can take an unbounded time. Many problems cannot be solved under this model, because algorithms can get stuck with no progress. It is still simpler to reason about and to implement.
- **Partially synchronous**: the system is synchronous most of the time. This is usually representative enough of real systems.

## Key Concepts
- **System model**: the set of assumptions about processes, links and timing used to reason about algorithms.
- **Fair-loss link**: lossy and duplicating, but retransmission eventually gets through.
- **Reliable link**: exactly-once delivery, built from a fair-loss link plus receiver-side deduplication.
- **Byzantine fault**: arbitrary deviation from the algorithm, including malicious behaviour.
- **Crash-recovery**: crash and restart with in-memory state lost.
- **Partial synchrony**: timing bounds that hold most of the time but not always.

## Thresholds and Numbers
| Item | Value | Page |
|---|---|---|
| Byzantine fault tolerance bound | up to 1 | 76 |

The fraction is printed over two lines as "up to 1" and "3 of faulty processes", meaning up to 1/3 of the processes can be faulty.

## Anti-patterns
- **Assuming synchronous timing**: network delays and GC or page-fault pauses have no fixed bound.
- **Taking a model as reality**: models leave out real-world nuance. Ask how an algorithm that relies on one can break.
- **Assuming in-memory state survives a crash**: under crash-recovery it does not. Persist anything that must survive.

## Key Takeaways
1. Design for fair-loss links, crash-recovery processes and partial synchrony unless you have a reason not to.
2. Get exactly-once delivery by retransmitting and deduplicating at the receiver.
3. Under crash-recovery, assume in-memory state can be lost at any time.
4. Use Byzantine models only when components can be malicious or no single party controls them all.

## Connects To
- **Ch 2, 3**: TCP and TLS are the concrete reliable and authenticated links.
- **Ch 5**: idempotency keys are receiver-side deduplication at the API level.
- **Ch 7**: partial synchrony is why timeout-based failure detection works at all.
- **Ch 8**: Lamport clocks assume crash-stop and need persisted state for crash-recovery.
