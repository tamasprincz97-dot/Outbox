# Chapter 24: Common failure causes
*Understanding Distributed Systems, 2nd ed., pages 249–259*

## Core Idea
Scaling patterns (functional decomposition, partitioning, replication) multiply moving parts, so faults become certain; most catastrophic failures come from mundane causes (bad error handling, config changes, leaks, slow calls) rather than hardware, and the dangerous ones are those that spread. Prioritise by risk = probability x impact.

## Frameworks and Mechanisms
**Fault vs failure.** A failure is when the system no longer provides a service that meets its specification. A fault is a failure of an internal component or external dependency. Faults can be tolerated invisibly or turn into failures. Part IV's goal: detect, react to and repair faults fast, because the availability budget leaves no time for manual action.

**The catalogue of root causes**
- **Hardware faults**: disks, memory, PSUs, NICs, CPUs, whole data centers (power, disasters); can corrupt data. Mostly addressed with redundancy (Ch 25).
- **Incorrect error handling**: the majority of catastrophic failures in a 2014 study of five distributed data stores came from mishandled non-fatal errors: handlers that ignore errors, catch an overly generic exception and abort the process, or are half-written ("FIXME"/"TODO"). Simple tests would have caught most.
- **Configuration changes**: a leading root cause. Not only misconfigurations, also valid changes that enable rarely used features that do not work. Effects can be delayed: a value read lazily only takes effect hours or days later and escapes early detection. Rule: version-control, test and release config like code, validate preventively at change time (Ch 30).
- **Single points of failure (SPOF)**: a component whose failure takes the whole system down. Common ones: humans running manual multi-step procedures (automate instead), DNS (expired domains, a TLD going down), TLS certificates (expiry). Find them at design time by asking of every component "what if it fails?". Architect away with redundancy where possible; otherwise reduce the blast radius.
- **Network faults**: without a prompt response the client either keeps waiting or fails with a timeout. Slow network calls are the "silent killers": the client does not know if a response will come. This is a **gray failure**: too subtle to detect quickly or accurately, and able to bring a whole system down.
- **Resource leaks**: a very slow process is indistinguishable from a dead one. Memory leaks happen in GC languages too (stale references) and degrade through swapping and frequent GC before allocations fail. Thread pools leak when a pooled thread makes a blocking call with no timeout that never returns. Async does not save you: HTTP socket pools leak connections when requests have no timeout. Libraries consume the same resources and leak the same way.
- **Load pressure**: every system has a capacity. Organic growth allows scaling out; sudden floods do not. Sources: seasonality (time of day across countries), expensive or abusive requests (scrapers), malicious DDoS. Autoscaling handles some surges; others require rejecting requests (Ch 28).
- **Cascading failures**: when components depend on each other, a failure in one raises the failure probability in others; faults spread "virally".

**Metastable failure.** A feedback loop keeps the system degraded after the triggering fault is gone (see Worked Example). Breaking the loop needs a large corrective action such as temporarily blocking traffic to the replicas. Hard to mitigate once started; the best prevention is to stop faults spreading between components in the first place.

**Risk matrix.** Score = probability x impact. High likelihood and high impact: tackle head on. Low likelihood and low impact: can wait. Then reduce probability and/or impact.

## Key Concepts
- **Fault**: failure of an internal component or external dependency.
- **Failure**: the system no longer meets its specification for users.
- **SPOF**: a component whose failure brings the entire system down.
- **Blast radius**: the damage a failing component inflicts on the system.
- **Gray failure**: a fault too subtle to be detected quickly or accurately.
- **Metastable failure**: a failure sustained by a feedback loop after the original fault disappears.
- **Capacity**: the load limit a system can withstand.

## Thresholds and Numbers
| Item | Value | Page |
|---|---|---|
| Max daily downtime for two nines | 15 minutes a day | 249 |
| Max monthly downtime for three nines | 43 minutes per month | 249 |
| Replica load in cascading example | 50 transactions per second | 257 |
| Error-handling study year | 2014 | 252 |

## Worked Example
Two database replicas A and B behind a load balancer, each serving about 50 transactions per second. A network fault makes B unavailable; the LB removes it and A must serve twice its load. A struggles, clients time out and retry, adding more load, until A times out too and is removed. The original fault at B has cascaded to A. When B recovers and returns alone to the pool, it is flooded, overloads and is removed again: the load bounces between replicas even after the network fault is gone. Conclusion: this is metastable; only a big corrective action (block traffic) breaks it, so prevent spread up front.

## Anti-patterns
- **Ignoring errors or catching generic exceptions and aborting**: the top cause of catastrophic failures in the 2014 study.
- **Unreviewed, globally applied config changes**: leading cause of catastrophic failure; lazy reading hides bad values for hours or days.
- **Manual multi-step operational procedures**: humans become SPOFs; automate.
- **Network calls or blocking calls without timeouts**: leak threads and pooled sockets.
- **Relying on many instances to absorb slow or dead ones**: faults cascade between dependent components.

## Key Takeaways
1. Validate configuration when it changes, not when it is first read.
2. Test error-handling paths; they are where catastrophic failures hide.
3. Put a timeout on every network call to avoid thread and connection leaks.
4. Walk every component asking "what if it fails?"; remove the SPOF or shrink its blast radius.
5. Treat slow as failed: gray failures and leaks make processes useless long before they crash.
6. Stop fault propagation early; metastable loops are hard to break once started.
7. Spend effort by risk score, not by the mere possibility of a fault.

## Connects To
- **Ch 1**: availability and "nines" set how fast faults must be handled.
- **Ch 7**: failure detection and timeouts behind the network-fault discussion.
- **Ch 25**: redundancy for hardware faults and SPOFs.
- **Ch 27**: timeouts, retries and circuit breakers stop cascades from downstream.
- **Ch 28**: load shedding and rate limiting for load pressure.
- **Ch 29**: testing practices to catch error-handling bugs.
- **Ch 30**: safe release of code and configuration changes.
