# Chapter 7: Infrastructure and Deployment Models
*Database Performance at Scale, pages 150–174*

## Core Idea
Hardware sets a ceiling no database engineering can break: balance storage, CPU, memory and network to the target load, put the money into storage (locally attached NVMe) first, and treat every abstraction layer (network disks, virtualized disks, containers, Kubernetes, serverless) as a latency cost to measure and mitigate.

## Frameworks and Mechanisms

### The four bottleneck resources
Storage, CPU (cores), memory (RAM), network interfaces. Each can limit internal database latency (from when the node receives a request until it responds).

**Know the read and write paths** to see which resource you are bound by:
- Write-optimized databases write to memory but still persist for crash recovery. Cassandra example: a write succeeds only after both the commit log (write-ahead log on disk) and the memtable (in memory) accept it.
- Reads: check the cache; on a miss, read from disk, deserialize, respond.
- Network: writes replicate to other replicas; reads pick replicas and may talk to other nodes. Strong consistency needs a majority, so one slow replica drives up tail latency.

### Achieving balance
A distributed system cannot be faster than its slowest component. Do not pair the fastest network with few CPUs for 1 million OPS, and do not buy top hardware for 10K OPS.

### Realistic expectations
End-to-end latency can be wrecked outside the database: multi-hop packet routing (hundreds of milliseconds), driver settings that send requests to a remote datacenter, consistency levels that need remote-DC responses, a poor client-server network, protocol overhead, client-side bottlenecks.

### Storage
Measured as sequential bandwidth and random IOPS; as a buyer, also weigh the technology and the size.
- **Disk types**: locally attached NVMe SSD on PCIe is the standard when latency is critical (lower latency than SATA). SATA is acceptable if the workload is not very latency-sensitive. Avoid network-attached disks if you expect single-digit-millisecond latency: every request pays an extra hop to the storage server. Persistent (network) disks only for throughput-only work such as loading a data warehouse, and even then not recommended (subpar performance, instability). HDDs only for HDD-friendly workloads (write-mostly, 98 percent writes, few random reads), with a separate disk for the commit log.
- **Device comparison**: ScyllaDB's published benchmarks (diskplorer) load two NVMes (AWS i3.2xlarge, Im4gn.4xlarge with Nitro SSDs), a GCP 2TB SSD persistent disk and a Toshiba HDD with database-like access patterns; they plot bandwidth and latency per device.
- **Disk setup**: databases replicate internally, so RAID with mirroring or parity (RAID-5) mostly adds cost and slows I/O. Some hardware RAIDs perform poorly with async or direct I/O; expose the disks directly to the OS instead. RAID-0 (striping) raises IOPS and bandwidth; use identical disks (same type and capacity). A disk failure loses the whole array, but database replication covers it. Shared storage servers suffer from other tenants; ask for a high-performance pool. Pass disks straight through from the hypervisor, not virtualized.
- **Disk size**: raw data × RF + near-term growth + space for compaction (LSM), commit log, repairs, backups and other temporary space amplification, minus the compression savings. Questions: ingestion rate per hour or day; retention or TTL eviction; steady or bursty growth (bursty needs more headroom). Model growth from users or endpoints, richer data models, higher sampling rates (for example every five seconds instead of every minute). Size for where you will be after the planning horizon; on-premises lead time follows budget cycles and supply-chain delays. Every database has an ideal memory-to-storage ratio; ask the vendor.
- **Raw devices** (database does I/O without a filesystem): possible speedup, but error-prone (corruption, data loss), complex (manageability depends on vendor tooling) and lock-in (cannot mount or inspect usage with OS tools; hard to go back).
- **Over time**: disks wear; compare vendor durability estimates. Run `fstrim` (often weekly) to discard unused blocks; it is an OS process that needs no database action and can help I/O significantly.
- **Tiered storage**: different data needs different latency, and old data often cannot be deleted. Alternatives are a lower RF, cheaper disks, or manual rotation. Example: MongoDB tier tags on shards with automatic balancer migration; Atlas Online Archive moves historical data to cloud storage.
- **Tip**: if you invest in only one resource, invest in storage; it is still the slowest component.

### CPU
More cores generally mean more performance; essential for shard-per-core designs (more cores, more shards, better distribution). Size from vendor guidance plus benchmarks; do not run production near CPU limits; include background work (Cassandra-style weekly repair, which coordinates across the cluster) and node failures in sizing. A vCPU is one logical core or thread: usually one hyperthread of an x86 core, or one core on ARM. Do not overcommit CPU (other guests steal CPU time).

### Memory
In-memory databases need the whole dataset in RAM; all databases cache (indexes, data caches, memtables, tables pinned to memory). Latency-sensitive workloads need large memory for high cache hit rates; larger payloads need more memory; cold reads hurt latency. Insufficient memory shows up as erratic behavior or crashes. Vendor-specific ratios:
- ScyllaDB: up to 100GB of data per 1GB of RAM (32GB RAM ≈ 3TB); at least 8GB per CPU core in production (each shard has its own cache). 8GB per vCPU is the usual cloud ratio for NoSQL/Big Data instances.
- Cassandra-like: part of memory goes to SSTable components to speed up cold reads.
- Aerospike: all indexes in RAM.
- MongoDB: on average 1GB RAM per 100K assets.

### Network
Cluster traffic (liveness checks, replication, topology changes) competes with application traffic. ScyllaDB recommends at least 10Gbps (streaming, repair and gossip are network-heavy), on top of the workload's own throughput needs. **CPU pinning for interrupts**: many hardware interrupts (high softirq) stall the database's CPUs, so route network interrupts to CPUs the database does not use. Check client network capacity: under-provisioned application clients are a common mistake. Put application servers as close as possible to the database. Multi-region strong consistency or replication costs latency plus cross-region transfer fees, and a slow cross-region link can make the database apply backpressure on writes until replication catches up.

### Cloud
Most cloud mistakes are a wrong instance or storage type at cluster setup. Cloud NVMe is tied to the instance lifecycle and is often cheaper than network disks that hold data long-term; compare the costs. Pick compute-heavy or storage-dense instance types by workload. The same instance type can come with different CPU generations, and a slow one bottlenecks the cluster. Noisy neighbors happen; diagnosis may need the cloud vendor. Use vendor-recommended instance types and benchmark your workload on them. Placement: inter-zone and inter-region traffic is billed. A single AZ saves money but risks a cluster-wide outage; multi-AZ costs replication traffic. Some drivers can route to same-AZ replicas to cut cost; co-locate clients in the same zones.

### DBaaS
It depends on how much attention the database needs, team expertise, time to tinker, and the provider's performance expertise. Ask: security certifications; observability and metric export; tunables; private network peering; support and SLAs; deployment options and their cost against self-hosting; data export; migration options and effort.

### Serverless
Near-instant scaling, pay for what you consume. It helps with variable traffic, sudden "catastrophic success", new projects of unknown size, and justifying spend. Risks: cost overruns and unpredictable cost at sustained high OPS (for example DynamoDB for write-heavy work); compatibility with existing components (queues, analytics); fewer tunables, harder troubleshooting that depends on the vendor; no visibility into shared tenancy (shared or dedicated pricing tiers).

### Containers and Kubernetes
Use them unless you have a reason not to, but expect a penalty: an extra abstraction layer, weaker resource isolation, more context switches, cgroups, virtualized networking, and above all disabled bare-metal optimizations. ScyllaDB measurement: 69 percent lower peak throughput at first; about 10 percent with static resource partitioning plus CPU pinning and interrupt isolation (mostly network virtualization); 3 percent with host networking.
- Containers: direct storage access; host OS network; enough resources, not overcommitted.
- Kubernetes: compare the deployment options on performance; dedicated nodes with affinities; `hostNetworking` plus vendor kernel parameters (for example `fs.aio-max-nr` for async I/O events); Guaranteed QoS class pods; use an operator (for example ScyllaDB Operator).

## Key Concepts
- **Internal database latency**: from receipt of a request by a node until its response.
- **End-to-end (round-trip) latency**: from the client's send until it gets the response.
- **Commit log / memtable**: Cassandra's on-disk write-ahead log and in-memory write structure.
- **Persistent disk**: durable network storage attached to a VM like a physical disk.
- **Raw device**: storage the database drives without a filesystem.
- **vCPU**: one logical core or hyperthread.
- **CPU steal time**: CPU time taken from your guest by others on an overcommitted host.
- **Tiered storage**: database-managed placement of data on storage tiers by criteria.

## Thresholds and Numbers
| Item | Value | Page |
|---|---|---|
| Balance example (high) | 1 million operations per second (OPS) | 152 |
| Balance example (low) | 10K OPS | 152 |
| Slow-disk incident cluster size | 18-node cluster | 152 |
| Multi-hop routing cost | hundreds of milliseconds | 153 |
| Avoid network disks if you expect | single-digit millisecond latencies | 154 |
| HDD-friendly workload | 98 percent writes | 155 |
| HDD benchmark tolerance | 15 percent margin rather than the normal 3 percent margin | 159 |
| Raw sizing example | 5TB Data X 3 RF = 15TB | 161 |
| Sampling-rate change example | every five seconds rather than every minute | 161 |
| fstrim cadence | frequently run weekly | 162 |
| Cassandra repair cadence | a weekly process | 164 |
| ScyllaDB data per RAM | for every 1GB of memory allocated to a node, you can store up to 100GB of data | 165 |
| ScyllaDB example | 32GB of memory, you can handle around 3TB | 165 |
| ScyllaDB RAM per core | at least 8GB of memory per CPU core | 165 |
| MongoDB RAM | 1GB of RAM per 100K assets | 165 |
| ScyllaDB min network | 10Gbps | 166 |
| Container penalty, naive (ScyllaDB) | 69 percent reduction in peak throughput | 172 |
| Static partitioning + pinning | 10 percent performance penalty | 172 |
| With host network | falls down to 3 percent | 172 |

## Diagnostics and Procedures
**Storage sizing**
1. Raw data × replication factor (5TB × 3 = 15TB).
2. Add projected growth over the planning horizon (rate; steady or bursty; TTL or retention).
3. Add headroom for compaction, commit log, repairs, backups and temporary amplification.
4. Subtract compression savings.
5. Check against the vendor's memory-to-storage ratio per node.

**When latency is high across the cluster**: look for one heterogeneous node (different disk, RAID with a network disk, older CPU generation), virtualized disks, CPU steal, high softirq, under-provisioned client network, cross-region driver routing.

## Worked Example
An 18-node cluster had elevated latency everywhere. All nodes used local NVMe except one, which had a software RAID mixing NVMe with a network-attached disk (added when storage ran low). (1) Storage I/O on that replica slowed; (2) other replicas waited longer on requests that needed its disk I/O; (3) queues formed on the replicas; (4) growing queues hurt replica performance; (5) the whole cluster ran at the speed of its slowest disk. Conclusion: keep nodes homogeneous; one slow component sets the speed of the cluster.

## Anti-patterns
- **Network-attached or persistent disks for latency-sensitive work**: an extra hop on every I/O, and instability.
- **RAID-5 or mirroring under a replicating database**: redundant and slow.
- **Mixed disk types in one node or a RAID-0 array**: variable performance; one slow node drags the cluster.
- **Virtualized disks**: pass them through instead.
- **Running production near CPU limits**, or sizing without repair and failure headroom.
- **Overcommitting CPU** in VMs or containers.
- **Single-AZ to save money**: the whole cluster depends on one zone.
- **Default container networking and shared resources** for a database.
- **Assuming NVMe is the expensive cloud option** without comparing costs.

## Key Takeaways
1. Spend first on storage: local NVMe for latency, RAID-0 of identical disks if one disk is not enough.
2. Keep the cluster homogeneous and balanced; the slowest node sets the pace.
3. Size disks for replicated data, growth and internal-operation headroom.
4. Get the vendor's memory-to-storage and memory-per-core ratios, and stay inside them.
5. Leave CPU headroom for background work and failures; never overcommit.
6. Pin network interrupts away from database cores; co-locate clients and database.
7. In containers or Kubernetes: host networking, direct storage, static resources, Guaranteed QoS, an operator.
8. Weigh serverless elasticity against cost at sustained high throughput and the loss of visibility.

## Connects To
- **Ch 2**: cold data reads undermine latency.
- **Ch 5**: driver settings and AZ-aware routing affect latency and cost.
- **Ch 8**: replication factor of three, multi-AZ and multi-region topology.
- **Ch 9**: benchmarking to size CPU and pick instance types.
