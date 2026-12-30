# Chapter 4: Database Internals: Algorithmic Optimizations
*Database Performance at Scale, pages 87–97*

## Core Idea
Some algorithm choices are so fundamental that changing them later means rewriting the engine or migrating data, so they belong in the architecture stage. In-memory collections deserve the same care as on-disk ones: B-trees and B+-trees can beat binary trees in RAM because of branch prediction and scan behavior, but they bring memory-overhead and key-management pitfalls. The worked case, told by the engineer who led it, is using the B-tree family in cache implementations and other in-memory structures, notably ScyllaDB's B-tree for rows inside a partition.

## Frameworks and Mechanisms

**Binary vs B-tree in memory.** Cardinality is the maximum number of children per node; cardinality two is a binary tree, higher is the B-tree family. Common belief: binary trees for RAM, B-trees for disk, because disk I/O is block-based and RAM allows random access at any granularity. Plain hash tables or red-black trees are the usual default for key lookup; B-trees are often better in memory for two reasons:
1. *Cache locality*: a binary-tree search visits up to logN elements likely dispersed in memory. A B-tree search alternates intra-node search and descent; descent is like a binary tree, but intra-node search touches adjacent keys and uses CPU caches much better.
2. *Branch prediction*: CPU cores pipeline instructions in stages (a "conveyor"); a mispredicted conditional branch flushes it. Binary search jumps left or right on each comparison without letting the CPU learn a preferred direction, so the pipeline is flushed often.

**Linear search on steroids.** Make the intra-node search linear (walk the key array forward): the only branch is "should you move forward", which predicts well. A trick (Eytzinger layout) turns binary search into linear without more comparisons, but suits read-mostly collections because insertion is tricky and has worse complexity than sorted arrays; it is used in ScyllaDB and widely in the Tarantool in-memory database.
Comparison count does not drop with arity: binary tree log2N on average; k-ary tree logkN levels times log2k per node with binary search, still at least log2N. To reduce it, compare several keys at once: with small enough keys, SIMD can compare up to 64 keys in one go. A SIMD compare may be slower than cmp and needs extra instructions for the mask, but linear SIMD search (e.g., x86 AVX) wins on short enough arrays, and B-tree nodes can be that short. The benchmark compared linear, binary and SIMD linear search on many random arrays dispersed in memory with random keys, normalized by array length; the text gives no numeric results (they are only in Figure 4-3).

**B+-tree scanning.** Two key kinds: real keys in leaves, separation keys in inner nodes to choose the branch. Costs more memory than a B-tree for the same keys. A scan (sorted iteration) of a classic B-tree, recursive or state-machine, walks up and down non-uniformly, visits every node, and visits inner nodes in a cache-unfriendly way despite B-trees being called cache-friendly. A B+-tree scan only loops through leaves and, with some effort, becomes a linear scan over a linked list of arrays.

**Per-key memory overhead.** Binary tree: three pointers per key (left, right, parent). B-tree: per node one parent pointer and k key pointers (even for empty slots), plus k+1 child pointers for inner nodes. For many keys, overhead per key blurs as keys share pointers. At the start of growth, when keys reach k+1 and the first leaf overflows, node count jumps three times (one new leaf plus one inner node to link the two). Mitigation, "linear root": the leaf root grows on demand, doubling each step like a C++ std::vector, and may overgrow capacity k to some extent. For a 4-ary B-tree with 50 percent initial overgrowth, the classical algorithm's first split spike is at five keys. Large trees use less memory per key as they fill, but real overhead is likely larger because balancing leaves nodes underfilled (shown on a randomly filled 4-ary B-tree).

**Single-key corner case (ScyllaDB-specific).** Rows inside a partition live in a B-tree; a schema with one row per partition is common there. A binary tree with one element is just a direct pointer (plus two nil children); a B-tree always costs a root node and an extra pointer fetch, and the linear root optimization does not help. Fix: reuse the root pointer to point directly to the single key.

**Separation-key modes in a B+-tree.** A separation key must be >= all keys in its left subtree and <= all keys in its right subtree; it may or may not equal an actual key.
- *Light mode*: separation keys independent of real keys. Insertion and removal are slightly faster, but separation keys are copies; for strings or (ScyllaDB) partition/clustering keys, copying costs resources and risks out-of-memory.
- *Strict mode*: separation keys must coincide with real keys, so they can be references, avoiding copies. Costs: more complex insert and especially removal (find and update the referencing separation key), and when real keys move in memory (ScyllaDB moves keys for defragmentation) references must be updated. Each real key is referenced by at most one separation key.

**B-tree compaction limits.** Squashing adjacent underfilled nodes is possible but of little use: underfilled nodes let inserts proceed without rebalancing (saving CPU), each node holds at least half its capacity so two adjacent nodes cannot merge, and even across three adjacent nodes fewer than 5 percent of leaves and fewer than 1 percent of inner nodes are squashable.

## Key Concepts
- **Cardinality (tree)**: maximum number of child nodes per node.
- **Branch misprediction**: wrong guess by the CPU pipeline at a conditional branch, flushing it.
- **B+-tree**: B-tree with real keys only in leaves and separation keys in inner nodes.
- **Separation key**: inner-node key that selects the branch during descent.
- **Light vs strict separation**: separation keys as independent copies vs references to real keys.

## Thresholds and Numbers
| Item | Value | Page |
|---|---|---|
| Binary tree elements visited per search | logN | 88 |
| Binary tree comparisons | log2N | 90 |
| Keys per SIMD compare | up to 64 keys | 91 |
| k-ary tree levels | logkN | 90 |
| Comparisons per node (binary search) | log2k | 90 |
| Binary tree overhead per key | three pointers | 93 |
| Inner-node child pointers | k+1 pointers | 93 |
| Node count jump at first leaf overflow | jumps three times | 93 |
| Measured tree shape | 4-ary B-tree with 50 percent initial | 93 |
| Classical first split spike (4-ary) | five keys | 93 |
| References per real key (strict mode) | at most one separation key | 94 |
| Squashable leaves | less than 5 percent | 96 |
| Squashable inner nodes | less than 1 percent | 96 |

## Anti-patterns
- **Defaulting to binary/red-black trees for in-memory sets**: branch mispredictions on every level.
- **Light separation keys with large keys**: copies cost memory and risk OOM.
- **Generic B-tree for a dominant single-key case**: extra root node and pointer fetch per access.
- **Expecting B-tree compaction to reclaim memory**: almost nothing is squashable.

## Key Takeaways
1. Fix storage and collection algorithms at architecture time; they are expensive to change.
2. Judge in-memory structures by CPU behavior (branch prediction, cache) not just comparison count: linear or SIMD intra-node search on short nodes beats binary search.
3. Use B+-trees when range scans matter; they touch only leaves.
4. Measure per-key overhead at small sizes and special-case dominant corner cases.
5. As a user, know which algorithmic optimizations your database focuses on; it explains its behavior under different contexts.

## Connects To
- **Ch 3**: branch speculation and object-level caching that needs collections for millions of objects; memory defragmentation that moves keys.
- **Ch 2**: B-tree (read-optimized) vs LSM (write-optimized) engine choice.
