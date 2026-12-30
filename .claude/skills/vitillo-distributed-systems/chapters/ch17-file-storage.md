# Chapter 17: File storage
*Understanding Distributed Systems, 2nd ed., pages 181–185*

## Core Idea
Offload large static files to a managed file store and point the CDN at it. Azure Storage shows how such a store scales with strong consistency: a stream layer with chain replication, a range-partitioned index layer, a stateless front end, and control planes managing each.

## Frameworks and Mechanisms

### Why a managed file store
Local disks run out. Managed stores (AWS S3, Azure Blob Storage) are scalable, highly available and durable. A file can be readable by anyone with its URL, so the CDN can serve straight from the store, fully offloading static storage and serving.

### Azure Storage (AS) architecture
Strongly consistent from the start; supports file, queue and table abstractions (here only the blob store).
- **Topology**: storage clusters in many regions; each cluster is racks of nodes, each rack built with redundant networking and power.
- **Global namespace**: `https://ACCOUNT_NAME.blob.core.windows.net/FILE_NAME`. The AS DNS server maps the account name to a storage cluster; the cluster maps the file name to the responsible node.
- **Location service** (global control plane): creates accounts and assigns them to clusters, moves accounts between clusters for load. Creating an account in a region:
  1. pick a suitable cluster from load information;
  2. update that cluster's configuration to accept the account;
  3. create a DNS record mapping the account name to the cluster's public IP.

### Three layers in a storage cluster
- **Stream layer**: a distributed append-only file system. A stream is a sequence of **extents**; the extent is the unit of replication. Writes to an extent are replicated synchronously with chain replication.
  - **Stream manager** (control plane): assigns each new extent to a chain of storage servers, returns the server list to the client, which caches it and sends writes to the primary. It also replaces unavailable or faulty replicas and reconfigures their chains.
- **Partition layer**: translates file operations into stream operations.
  - **Partition manager** (control plane): owns the index of all files (account, file name, pointer to data as extents plus offset and length). It range-partitions the index, maps partitions to partition servers, load-balances them, splits hot partitions and merges cold ones.
  - Also replicates accounts asynchronously across clusters, used for load-balancing migrations and disaster recovery.
- **Front-end layer**: a stateless reverse proxy that authenticates requests and routes them to the right partition server using the partition manager's mapping.

## Key Concepts
- **Extent**: unit of replication inside a stream.
- **Stream**: append-only sequence of extents.
- **Location service / stream manager / partition manager**: the three control planes of AS.
- **Chain replication**: synchronous replication through an ordered chain of servers, writes entering at the primary.

## Thresholds and Numbers
| Item | Value | Page |
|---|---|---|
| Year AWS S3 began offering strong consistency | 2021 | 185 |

## Anti-patterns
- **Keeping large static files on application server disks**: capacity runs out and blocks horizontal scaling.

## Key Takeaways
1. Push files to a managed store and serve them through the CDN; keep app servers stateless.
2. Separate control planes (placement, partition maps) from the data path, as AS does at every layer.
3. Combine patterns: synchronous chain replication inside a cluster, asynchronous replication across clusters, range partitioning with split and merge for the index.
4. Let clients cache placement metadata (the extent's chain) to keep the control plane off the write path.

## Connects To
- **Ch 16**: range partitioning, split and merge of hot and cold partitions.
- **Ch 19**: synchronous versus asynchronous replication trade-offs.
- **Ch 22**: stream and partition managers are cited as control planes.
- **Ch 10 (section 10.4)**: chain replication.
