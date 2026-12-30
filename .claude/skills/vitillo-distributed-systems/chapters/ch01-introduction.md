# Chapter 1: Introduction
*Understanding Distributed Systems, 2nd ed., pages 19–27*

## Core Idea
A distributed system is a group of nodes that cooperate by exchanging messages over communication links. Building one means solving five recurring problems: communication, coordination, scalability, resiliency and maintainability. Each problem gets its own part of the book.

## Frameworks and Mechanisms

**Why distribute at all.** There are four reasons. The application is inherently distributed (the web). It needs high availability and must survive single-node failures (replication, as Dropbox does). The workload is too big for any single node (search traffic). Or a performance requirement is physically impossible from one place, such as low latency from a data center close to the user.

**The five challenges.**
- *Communication*: how messages are represented on the wire, what happens during outages or bit flips, how to stop snooping. Networking libraries do not remove these concerns, because abstractions leak and you need to understand the stack when they do (Part I).
- *Coordination*: getting nodes to work in unison while failures happen. The **two generals problem** shows the limit. Two generals must agree on an attack time, and their messengers can be captured. No number of confirmation rounds gives either side certainty, because the last messenger can always be lost (Part II).
- *Scalability*: performance is measured as **throughput** (requests per second) and **response time** (seconds from request to response). As load grows, the system reaches its **capacity**, the point where a resource runs out. Performance then plateaus or worsens, and under more load most operations fail or time out. **Goodput** is the part of the requests that is handled without errors and with low response times. **Scaling up** means buying better hardware, which eventually does not exist. **Scaling out** means adding commodity machines, which cloud providers made trivial (Part III).
- *Resiliency*: at scale, anything that can go wrong will go wrong. More components and more operations mean more failures. A failure in one poorly isolated component raises the chance that another fails. The countermeasures are redundancy, fault isolation and self-healing (Part IV).
- *Maintainability*: most of the cost of software comes after the initial build. Every change is a potential incident. You need unit, integration and end-to-end tests, safe releases, monitoring, and a way to change behaviour without a code change (feature flags, scaling through configuration). The team that builds a system should also operate it, because being on call shows where it falls short (Part V).

**Three views of the same system.** Physically, it is machines connected by network links. At run time, it is processes that talk through IPC such as HTTP. In the implementation, it is loosely coupled services that talk through APIs. Use whichever view fits the question.

**Ports and adapters architecture.** Business logic sits at the core and exposes interfaces. An **inbound adapter** (part of the service's API) turns IPC requests, for example HTTP, into calls on the service interface. An **outbound adapter** gives the business logic access to external services, for example a PostgreSQL adapter that implements a repository interface. The technical details depend on the business logic, not the other way round (the dependency inversion principle).

## Key Concepts
- **Node**: a physical machine (a phone) or a software process (a browser).
- **Availability**: uptime divided by total time (uptime plus downtime), usually written in "nines".
- **Capacity**: the maximum load a system can take before a resource is exhausted.
- **Goodput**: the throughput that is served without errors and with low response time.
- **Server / client**: the process that runs a service, and the process that sends requests to it. One process can be both.
- **Simplifying assumptions**: each service instance runs inside a single server process, and each process has a single thread.

## Thresholds and Numbers
| Item | Value | Page |
|---|---|---|
| 90% availability ("one nine") | 2.40 hours | 24 |
| 99% ("two nines") | 14.40 minutes | 24 |
| 99.9% ("three nines") | 1.44 minutes | 24 |
| 99.99% ("four nines") | 8.64 seconds | 24 |
| 99.999% ("five nines") | 864 milliseconds | 24 |
| Acceptable to users | Three nines | 24 |
| Highly available | anything above four | 24 |

Downtime is given per day.

## Anti-patterns
- **Assuming the networking library hides communication**: abstractions leak. You have to understand the layers below to troubleshoot.
- **Poor isolation between components**: one failure raises the chance of the next.
- **Relying on scaling up alone**: bigger hardware eventually does not exist.

## Key Takeaways
1. Treat failure as certain at scale and design for redundancy, isolation and self-healing.
2. Measure throughput and response time against load, and know where capacity ends and goodput collapses.
3. Prefer scaling out on commodity machines.
4. Keep business logic independent of IPC and storage details through ports and adapters.
5. Make behaviour changeable without code changes, and have the builders operate the system.

## Connects To
- **Ch 2–5**: the communication challenge (TCP, TLS, DNS, APIs).
- **Ch 6–8**: the coordination challenge, starting from system models, failure detection and time.
- **Ch 5**: the inbound adapter is the service's API.
