# Outbox reliability and performance implementation plan

> For agentic workers: use test-driven implementation task by task, with independent problem-domain workers under the dispatching-parallel-agents skill and one integrated final review.

**Goal:** Repair the five reviewed defects and improve the durable PostgreSQL pipeline using measured comparisons with the four named libraries.

**Architecture:** Transaction-bound inbox processing, context-bound pending events, one worker notification source, narrow payload-free indexes, and command/buffer ownership scoped to the data source and operation. Add selectable direct Npgsql storage and publisher contracts without changing the MassTransit wire message format.

**Tech stack:** .NET 10, EF Core 10, Npgsql, MassTransit 8.5.7, Testcontainers, BenchmarkDotNet.

**Spec:** `docs/superpowers/specs/2026-10-31-reliability-performance-design.md`.

**Constraints:** Keep durable transactions, meaningful failure tests, current producer compatibility where practical, isolated competitor schemas, actual competitor packages, and truthful benchmark boundaries. Initial implementation excluded publishing/push; the user subsequently authorized a new feature branch, commit, push and agent-review summary. Package publication, merge and deployment remain outside scope.

**Review focus:** Crash between inbox claim and handler; repeated/canceled SaveChanges and inherited async state; multiple wakeups and shutdown; large random payloads after real migrations; data-source isolation and pooled payload lifetime after faults.

- [x] Task 1 — Inbox processing sessions. Own Inbox consumer/repository/model files and inbox tests. Write and observe failing crash/rollback/concurrency tests, implement a transactional session and completed-state caching, rerun inbox tests. Coordinate migration schema changes with the integrating worker.
- [x] Task 2 — Pending event lifecycle. Own OutboxSaveChangesInterceptor and write tests. Write and observe failures for repeated async saves and context isolation; implement context-bound buffering and compatible ambient snapshot consumption; test failure/cancellation retry.
- [x] Task 3 — Worker scheduling. Own background-service/notifier files and worker tests. Prove repeated early signals, backlog drain and shutdown, then use a single notification path and post-commit signal integration.
- [x] Task 4 — Index and legacy pool repair. Own model/migration/SQL and OutboxDbMethods isolation tests. Prove random-payload and two-data-source failures, repair narrow indexes and ownership, and verify both fresh and upgrade migrations.
- [x] Task 5 — Supported high-performance contracts. Own repository/store, publisher, processor, write UoWs and lifecycle tests. Add atomic claim/read, actual affected counts, batch outcomes, lease ownership, safe reusable typed commands, safe buffer lifetimes, dead-letter APIs and useful metrics. Retain each optimization only with correctness coverage and measured rationale.
- [x] Task 6 — Comparison and tuning. Own an isolated comparison project and result documents. Inspect actual upstream code, use released packages for comparable durable storage and broker tests, measure allocation and latency/throughput across batches/payloads, compare default/optimized custom paths, and tune against measured bottlenecks. Clearly identify unmeasured cases and retained-memory limitations.
- [x] Task 7 — Integrate and verify. Run the full test suite and Release solution build, review all changed contracts/docs/migrations, obtain an independent whole-diff review, repair material findings with regressions, update README and results, and report actual wins/losses without a blanket zero-allocation claim.
