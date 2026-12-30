# Chapter 22: Control planes and data planes
*Understanding Distributed Systems, 2nd ed., pages 227–233*

## Core Idea
Split the per-request critical path (data plane: available, fast, scales with requests) from metadata and configuration management (control plane: off the critical path, favors consistency). The split is only robust if the data plane is statically stable, keeps running on stale configuration, and cannot overload the much smaller control plane.

## Frameworks and Mechanisms

### The split
- Example: an API gateway's management endpoint for API keys gets far less traffic and needs consistency over availability, while request routing needs availability and performance over consistency. Split into a data plane serving requests and a control plane managing configuration.
- Same pattern elsewhere: the configuration holder in chain replication; the stream and partition managers in Azure Storage.
- **Data plane**: everything on the critical path of each request; must be highly available, fast, scale with requests.
- **Control plane**: manages metadata and configuration and coordinates complex, infrequent operations; less strict scaling; gives the data plane a consistent view, so favors consistency.
- An application can have several independent control planes (one scales the service, another manages its configuration).

### Hard dependencies and static stability
- A **hard dependency**: the data plane stops when the control plane is unavailable.
- Availability of a chain of dependent components is the product of their availabilities: 99.99% data plane times 99% control plane gives 98.99%. A system is at best as available as its least available hard dependency.
- **Static stability**: if the control plane is down, the data plane continues on stale configuration instead of stopping.

### Scale imbalance
The data plane can overload the control plane, for example when all data plane processes restart together and fetch configuration at once; a data plane that cannot reach the control plane at startup cannot come online.
- **Option 1: file store buffer**. The control plane periodically dumps its entire state to a scalable file store (S3, Azure Storage) whether it changed or not; the data plane reads it periodically. Naive and possibly cheap, but reliable; protects the control plane and lets the data plane run or start without it. Cost: higher propagation latency, weaker consistency. (A CQRS application.)
- **Option 2: push**. The data plane connects; the control plane pushes configuration when it changes. Because the control plane sets the pace, it slows down instead of falling over (it can still be overloaded by too many connections). Version changes and push only deltas to cut latency and load for large state.
- **Option 3: snapshot plus deltas**. Reintroduce a store holding a recent snapshot; new data plane instances read the snapshot at startup, then request only a small delta from the control plane. Defends against mass scale-out or restart.

### Control theory view
A controller monitors a dynamic system, compares it to the desired state, and applies corrective action while limiting instability. The control plane is the controller, the data plane the system. Without all three of **monitor, compare, act** there is no closed loop; monitoring is the most commonly missing piece. A closed loop is a prerequisite, not a guarantee.
- Chain replication: do not only push chain configuration; check it was applied in reasonable time, otherwise reboot or exclude stale nodes.
- CI/CD pipeline: do not release blindly; roll out incrementally while monitoring, stop on clear evidence of trouble, possibly roll back automatically.
- Standing question: what is missing to close the loop?

## Key Concepts
- **Data plane**: per-request critical path.
- **Control plane**: configuration and metadata manager off the critical path.
- **Hard dependency**: failure of the dependency stops the dependent.
- **Static stability**: keep operating on last known configuration.
- **Closed loop**: monitor, compare, act.

## Thresholds and Numbers
| Item | Value | Page |
|---|---|---|
| Data plane availability in example | 99.99% | 228 |
| Control plane availability in example | 99% | 228 |
| Combined availability | 98.99% | 228 |
| Formula | 0.9999 ⋅0.99 = 0.9899 | 229 |

## Anti-patterns
- **Data plane that blocks on the control plane**: system availability drops to the product.
- **Full-state pull by every data plane instance at startup**: thundering herd on the control plane.
- **Open-loop control planes**: pushing configuration or releases without verifying the effect.

## Key Takeaways
1. Make the data plane statically stable: cache and run on the last known configuration.
2. Put the smaller service in control of the pace: push from the control plane, or buffer through a file store.
3. Serve bulk startup reads from a snapshot store and send only deltas live.
4. Multiply availabilities of hard dependencies before accepting one.
5. For every control plane, name its monitor, compare and act steps.

## Connects To
- **Ch 17**: Azure Storage's control planes.
- **Ch 18**: sidecar meshes need a control plane.
- **Ch 20**: thundering herd and request storms.
- **Ch 21**: the API gateway as the motivating example.
- **Ch 10 (section 10.4)**: chain replication; **Ch 28**: resiliency mechanisms a control plane uses to defend itself.
