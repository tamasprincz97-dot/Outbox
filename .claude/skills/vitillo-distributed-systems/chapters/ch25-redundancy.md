# Chapter 25: Redundancy
*Understanding Distributed Systems, 2nd ed., pages 261–264*

## Core Idea
Redundancy (replicating functionality or state) is the first line of defense against failures, but it only raises availability when its added complexity costs less than it gives, health is detected reliably, the system can run degraded and can return to full redundancy, and the redundant parts do not fail for the same reason at the same time.

## Frameworks and Mechanisms
**Brooker's four prerequisites for redundancy that actually helps**
1. The complexity added by redundancy must not cost more availability than it adds.
2. The system must reliably detect which redundant components are healthy and which are not.
3. The system must be able to run in degraded mode.
4. The system must be able to return to fully redundant mode.

**Applied to a stateless service behind a load balancer.**
- (1) The LB adds failure modes (the LB itself can fail), but its scalability and availability benefits almost always outweigh the risk.
- (2) Health checks take faulty nodes out of the pool. Detection time is visible failure time: with ten servers and one unresponsive, 10% of requests fail until it is removed.
- (3) The remaining servers must have spare capacity to absorb the removed ones' load.
- (4) New servers must be added to replace removed ones, otherwise capacity eventually runs out.
- Stateful services must replicate state, which makes all four prerequisites much harder to meet.

**Correlation.** Redundancy helps only when failures are not correlated. A bad memory module crashes one server; a fiber cut or electrical storm takes out a whole data center regardless of server count. To raise availability, reduce correlation by spreading across failure domains.

**Failure-domain ladder**
- **Availability Zones (AZs)**: data centers within a region, cross-connected by high-speed links; far enough apart to avoid correlated failures (power cuts), close enough for low latency. Latency is low enough by design for synchronous replication without a significant penalty.
  - Stateless: instances in several AZs behind a shared LB; losing an AZ does not affect availability.
  - Stateful: replicate across AZs with a partially synchronous protocol (Raft) or a fully synchronous one (chain replication).
- **Regions**: duplicate the whole stack in multiple regions; route with **global DNS load balancing**; replicate state **asynchronously** because inter-region latency is high.
- Losing a whole region is extremely unlikely; need very good reasons before building for it. Multi-region presence is more often forced by legal compliance (e.g., European customers' data processed and stored within Europe).

## Key Concepts
- **Redundancy**: replication of functionality or state so others can take over when a node fails.
- **Degraded mode**: running with some redundant components removed, on the remaining capacity.
- **Correlated failures**: redundant nodes failing for the same reason at the same time.
- **Availability Zone**: one of several data centers in a region, isolated from the others' failures but close in latency.
- **Global DNS load balancing**: distributing traffic across regions via DNS.

## Thresholds and Numbers
| Item | Value | Page |
|---|---|---|
| Prerequisites for useful redundancy | four prerequisites | 261 |
| Failed requests with 1 of 10 servers unresponsive | 10% | 262 |

## Anti-patterns
- **Counting servers in one data center as redundancy**: a data-center outage is a correlated failure that takes all of them.
- **Slow health detection**: every second an unhealthy node stays in the pool is client-visible failure.
- **Removing unhealthy nodes without replacing them**: the pool shrinks until it cannot carry the load.
- **Building multi-region resilience by default**: region loss is extremely rare; justify it (compliance is the usual reason).
- **Synchronous replication across regions**: inter-region latency forces asynchronous replication.

## Key Takeaways
1. Check all four prerequisites before adding redundancy; complexity can cost more than it buys.
2. Invest in fast, reliable health detection; it bounds client-visible failure.
3. Provision headroom so the survivors can run degraded, and automate replacement.
4. Spread across AZs to decorrelate failures; synchronous replication is affordable there.
5. Go multi-region only with a reason, with async state replication and global DNS LB.

## Connects To
- **Ch 18**: health checks and load balancers used to mask node failures.
- **Ch 24**: hardware faults and SPOFs that redundancy addresses.
- **Ch 26**: failures that are too correlated for redundancy (poison pills, noisy neighbors) need fault isolation.
- **Part III**: replication as the scalability pattern and the replication protocols (Raft, chain replication).
