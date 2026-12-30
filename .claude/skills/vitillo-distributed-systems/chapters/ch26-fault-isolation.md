# Chapter 26: Fault isolation
*Understanding Distributed Systems, 2nd ed., pages 265–269*

## Core Idea
Some failures are so correlated that redundancy cannot tolerate them (a bug triggered by one user's requests hits every DC and region). Partition the stack so a bad tenant can only damage its own partition; shuffle sharding and cellular architectures are the two strong forms.

## Frameworks and Mechanisms
**The problem.**
- **Poison pills**: malformed requests (deliberate or not) that crash the servers handling them because of a bug. If they can land anywhere, they affect all DCs and regions.
- **Noisy neighbor effect**: one user's requests need far more resources and degrade performance for everyone.
- In both cases the blast radius is the whole application.

**Bulkhead pattern (partitioning for fault isolation).** Partition the application stack by user so a user's requests can only affect its assigned partition. Named after ship hull compartments that contain a leak. Example: 6 stateless instances behind an LB in 3 partitions: a noisy or poisonous user impacts only 33 percent of users. More partitions, smaller blast radius. Cost: users unlucky enough to share the degraded partition are still hit.

**Shuffle sharding (stateless services).** Build virtual partitions from random but permanent subsets of instances, so two users rarely share the same partition.
- Number of virtual partitions of size r from n instances: n! / (r!(n-r)!). For 6 instances and size 2: 6!/(2!4!) = 15 partitions instead of 3 physical ones.
- Caveat: virtual partitions partially overlap.
- Combine with a load balancer that removes faulty instances and clients that retry failed requests; then a user sharing one instance with a bad user still succeeds via the other. Result: much better isolation than physical partitions alone.

**Cellular architecture.** Partition the entire stack, including dependencies (load balancers, compute, storage), into **cells**. Each cell is completely independent; a **gateway service** routes requests to the right cell. Partition by user, or by physical location, workload or any dimension that fits.
- Example: Azure Storage, where a cell is a storage cluster (stamp) and accounts are partitioned across clusters.
- **Capped cell size**: scale out by adding cells, not by growing existing ones. Because a cell has a maximum size, you can test and benchmark it thoroughly at that size and avoid hitting an unexpected brick wall later.

## Key Concepts
- **Poison pill**: a request that crashes the server handling it because of a bug.
- **Noisy neighbor**: a user whose resource-heavy requests degrade others.
- **Bulkhead pattern**: use of partitions to isolate faults to one partition.
- **Shuffle sharding**: assigning each user a random, permanent subset of instances as a virtual partition.
- **Cell**: a fully independent copy of the application stack serving a partition of users.
- **Gateway service**: routes each request to its cell.

## Thresholds and Numbers
| Item | Value | Page |
|---|---|---|
| Users impacted with 6 instances in 3 partitions | 33 | 266 |
| Combinations formula example | 6! | 267 |
| Virtual partitions of 2 from 6 instances | 15 | 267 |

## Worked Example
*The numbers are the book's; the remark that a retry reaches the other instance of the pair is filled in here (the book says only "LB + retries").*

Stateless service, 6 instances. Physical bulkheads: 3 partitions of 2, a poisonous user takes down one partition, 33 percent of users affected, including everyone sharing it. Shuffle sharding: each user gets a random permanent pair out of 15 possible pairs. Two users rarely get the identical pair; when they overlap in one instance, the LB ejects the crashed instance and the client's retry reaches the other instance in its pair. Conclusion: same hardware, far smaller blast radius.

## Anti-patterns
- **Relying on more DCs or regions against poison pills**: the bug is in the code, so every replica fails the same way.
- **Unbounded cell growth**: loses the ability to test at maximum size; add cells instead.
- **Shuffle sharding without LB ejection and client retry**: overlapping instances still hurt the users who share them.

## Key Takeaways
1. When failures are triggered by inputs or tenants, isolate rather than replicate.
2. Use bulkheads to cap the share of users any one tenant can hurt; more partitions, smaller radius.
3. For stateless services, use shuffle sharding plus LB health ejection plus client retries.
4. For whole-stack isolation, use cells behind a gateway, with a fixed maximum cell size you benchmark.
5. Choose the partition key (user, location, workload) by what makes sense for the application.

## Connects To
- **Ch 16**: partitioning from the scalability side.
- **Ch 17**: Azure Storage stamps as cells.
- **Ch 25**: redundancy handles uncorrelated faults; isolation handles correlated ones.
- **Ch 27**: client retries that make shuffle sharding work.
- **Ch 28**: constant work and pre-allocated slots fit cells with a fixed maximum size.
