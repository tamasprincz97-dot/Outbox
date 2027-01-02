# Princz.Messaging — review disposition and implementation sequence

2027-01-01. Implementation status is recorded in section 10. The four follow-up commits are on `fix/messaging-review-and-memory-2027-01-01`, in [PR 128](https://github.com/tamasprincz97-dot/Outbox/pull/128) against PR 126. See the [handover](../handover-2027-01-01-messaging-review-and-memory.md) for integration order and [current checks](https://github.com/tamasprincz97-dot/Outbox/pull/128/checks) for the exact revision and CI result. The objective is MassTransit-like usability, maximum performance, low allocations, bounded memory and durable RabbitMQ/PostgreSQL processing. Decisions in this document are recommendations for the owner.

## 1. Decision and evidence baseline

**Complete Send/Faulted and the remaining M1b reliability and measurement work, then implement the rest of M2 in this order: filters, key ordering, group handlers, in-memory harness and migration proof.** Scheduling/cancellation exists already. Recurrence, saga state transitions and requests/replies follow. Core Outbox tuning should proceed as independent, narrowly measured changes.

| Source | Revision / status | Significance |
|---|---|---|
| `main` | `0d754986f6cf7f82154d44b69bf2e2c71ddaadac` | PR 124/125 included: EF, tracing, compressed messages, HandlerTest and scheduling built. |
| [PR 126](https://github.com/tamasprincz97-dot/Outbox/pull/126) | `1dc8dc711a2ea4979183c7494756d5dd8a65741c`, open | 71 changed files relative to main. Includes fixes of earlier findings 1–4. |
| [PR 127](https://github.com/tamasprincz97-dot/Outbox/pull/127) | `16c29c805a652006fd4e26c32147161a13a4e2ee`, open | Three documentation files relative to PR 126, no patch file or production changes. |
| Schedule correction | `063d91a8cb4fa3bf2298864953e5d0b2ed7cfc6e` on `wip/schedule-own-sql-error` (head `cafb1c45`) | Small correction and regression tests on PR 126 base. Needs independent PR after integration. |
| Historical performance branch | `92968cfe`, base `37772179` | December experiment code and results. Several findings predate subsequent main changes. |

Refs were fetched. The supplied workspace was an older detached revision, so a separate detached checkout of the current PR head was used. The handover, PR technical review, Hungarian technical audit, and relevant plan/performance/session material extracted from the archive were reconciled with source, tests and current design. Historical measurements were not reproduced in this assessment.

[PR 126 CI snapshot](https://github.com/tamasprincz97-dot/Outbox/actions/runs/53194822610): pack and both PostgreSQL 18 jobs passed; default and Split tests, Npgsql 11 and MassTransit floor jobs were still in progress at the initial check. All three Messaging projects currently have `IsPackable=false`, so pack passing does not prove Messaging package readiness.

## 2. PR closure — disposition of the review

Integrate the PR 127 documentation into PR 126, correct the descriptions, complete the small remaining corrections and physical recovery checks, and rerun final CI. Original findings 1–4 already have code fixes in PR 126. A merge decision remains with the owner.

| Review item | Disposition at 1dc8dc71 and action |
|---|---|
| C1 replay during fault-store outage | Fixed. Every `x-death` sets `IsReplayed`. Terminal replay failure during outage is dead-lettered and counted, with own-/foreign-queue broker tests and the group fast-path test. Keep selected behavior. |
| C1 foreign counts | `RabbitMqReceiver.ReadCount` uses `counted >= limit` and counts `min(x-delivery-count, x-acquired-count)` for redelivery. `ForeignDeliveryCount_TakesNoAttemptAway` injects 99 in both headers and asserts six handler calls. Add the intersection with actual replay, cross-queue headers and uncounted return. Do not blindly change arithmetic. |
| C2 queue validation | False positive. `RegistersNamedMessages=true` is only assigned by `HandlerTest`; production default false is strict, and even in tests `EnsureAllowed` validates name syntax. Normal and scheduled writer use the same flag, other paths default strict. UTF-8 frozen alternate lookup already exists. Existing EveryPublishingCall_StoresTheQueue and ARefusedQueue_IsAnErrorOfTheCall_AndTheTransactionStaysUsable cover relevant paths. Rename the confusing internal flag only if needed. |
| C3 post-commit fault | Runtime commit sets `Acknowledge`; `SettleFailedAsync` checks markers. `AcknowledgementLostAfterTheLastAttempt_TheSpareDeliveryFindsTheMarker` covers critical race. `TransactionEnded` describes application violating the runtime transaction contract, including possible manual commit. Document that compensation/replay after this reason requires data reconciliation. |
| C4 outage, unreadable, stop | Fault storage opens a new connection; `IsRefused` distinguishes permanent data refusal and deployment/transient faults (53100 class 53, rights class 42, missing partition 23514 without constraint). Unreadable and spare return without handler; group pauses via cancellation-aware `PauseAsync` before receiver settlement. Test real outage/repeated stop, no generic spin-loop rewrite. |
| C5 round ID | `FaultId` hashes length-prefixed original ID, queue and separate 64-bit round fields, retaining original UUIDv7 time. `RoundOf` filters current queue by span comparison. Same-round duplicates have intentionally stable ID. Manual replays preserving identical headers can remain indistinguishable. Document this and retention, test same-second changing count. Keep stable hash. |
| C6 old dispatcher | Current main v2 reader rejects newer metadata rather than publishing it. Published v0.2.0 tag predates `OutboxMetadata`; do not assume v3 compatibility. Test actual v0.2.0 and main v2 binaries. Deploy capable, registered dispatchers first, before writers send v3. |
| C6 faults OFF | `ProcessAsync` marks spare failure before route handling, `EndMessageAsync` returns DeadLetter with no target; existing test covers both settings. Keep. |
| P1 index pinning by unsupported queue rows | Real operational concern but permanent fresh-index wedge unproven. `CanSend` returns UnknownType; dispatcher releases or defers fresh rows depending on policy, due rows always deferred uncharged (60 s to 15 min). A small number of released fresh rows can hold FreshClaimBound below dead entries; the cited 610 vs 4 pages was from a different scheduler query. The implementation adds a startup warning when registered queues meet a publisher unable to send to any queue, plus bounded per-name diagnostics on the refusal path. Test aged unsupported backlog + healthy rows in both layouts. Preserve recoverable rows during upgrade. |
| P2 fault commits | Confirmed one buffer/connection/commit per fault. Profile 1%, 10%, 100% poison/outage workloads, Sync/commit counts and recovery. Group only if meaningful benefit, preserve per-ID durable settlement. |
| P3 struct and parsing | `Delivery` is mutable pooled reference object with subclass `RabbitMqDelivery`, shared by callback/session/group. A readonly struct would change ownership semantics. Queue lookup already span/frozen; x-death parse is on replay. Profile repeated v3 metadata parsing and format before change. |
| P4 fault body / memory | `WriteFault` uses original body/pooled writer, but may grow with original/decoded body. Test compressed and near-limit bodies, fault amplification and pool retention. Preserve exception privacy. |
| P5 allocation test | Existing writer test uses process-wide allocations, four warm-up rounds, nine samples/arm and independently sorted medians. Alternating backend PIDs and <500 B additional allocation are asserted. Fix sampling/isolation and warm-up, preserve limit, qualify against A/A and intended regression. |
| P6 EF and actual queue isolation | Transactional EF integration and Send isolation implementation exist. Simulated isolation and combined Send/Faulted tests exist. Verify real quorum queue hang of A while B receives same type; assert final commits, plus EF context/commit behavior. |
| U1 ConnectionLost | Documentation names both causes of spare, enum label still misleading. Owner decision 2027-01-01: keep `ConnectionLost` for API and wire compatibility. Retain the explanation that the underlying last-attempt error is unknown. |
| U2 static queues | Process-wide by design, as type IDs. Immutable snapshot protects reads. Multi-host registrations can mask missing registration. Document; DI-scope only for demonstrated isolation need with all existing writer/dispatcher APIs mapped. Avoid an unbounded queue-name log cache. |
| U3 `_outage` | Reset at group start, changed during sequential fault loop, distinct processor for abandoned work. No shared concurrent writer established in normal group path. Fix diagnostic cause issue below. Adding volatile alone is unnecessary. |
| U4 API | Automatic AllowNoSubscribers, nonrecursive fault wire names, combined Send/Faulted and compressed/source-generated JSON tests exist. Settle converter and public contract before package freeze. |
| Observability | Unsupported Queue maps into `outbox.unknown_type`, `QueueNotSent` logs only once per process. Give unsupported destination distinct bounded metric/reason and rate-limited diagnostic. Verify queue/span naming and correlation without listener-independent allocations. |
| PR 127 process | Request to apply patch is stale. PR 127 is docs-only, no patch file. Include permanent design/findings and correct old PR claims about replay, causes and warning count. Remove attribution footer from PR 127 description. |

### Confirmed remaining findings and corrections

1. **High — transactional ScheduleAsync classification.** `TransactionContext.WatchAsync` remembers every PostgreSQL exception, including 25P02 that only means an already aborted transaction. `GroupProcessor.Transaction.Decide` may classify a handler's own SQL mistake as an indefinitely uncounted deployment outage. Correction exists in `063d91a8`, covering handler-caught SQL error followed by Schedule/Cancel. Reapply on merged main. Also reproduce an actual scheduling deployment fault, application rollback to a savepoint, then a different user SQL error. Remembered errors must describe the active failed transaction state. Do not blindly clear a real deployment fault. Cover both operations/layouts, marker and retry behavior.
2. **Medium — `_outage` fast-path error attribution.** `GroupProcessor.Faults.EndMessageAsync` sets `_outage=true` after the first failed fault write, then `CountNotStored(..., failure)` logs subsequent handler errors. Retain the first storage exception for that group's fault loop, clear at `ProcessAsync` and `SettleLeftBehindAsync` starts and use for diagnostics. Keep original handler failure for semantic fault reason. Test two distinct terminal replay failures with one fault-store denial and assert both metrics and logged cause.
3. **Medium — FaultReason wire parser.** `Enum.TryParse` over `reader.GetString()` accepts numerical strings and some noncanonical spelling. Require exact canonical enum text (parse, confirm defined and compare the round-tripped name); numerical, whitespace and comma-combined strings become Unknown. This is the smaller fix on a cold path. Keep non-string invalid. Test escaped names, numeric strings, unknown future values, source-generated serialization, canonical names. Small fault-path saving, no healthy-path saving established.
4. **Medium — unsupported legacy publisher.** An explicitly requested queue cannot be silently published to an exchange. Maintain mandatory sends, confirm semantics, row deferral for unknown capabilities. Validate real legacy binary compatibility and document deployment order.
5. **Medium — SQL recording retention.** Current `RecordedSqlPool.Shape.Return` always pushes command on free stack; `Used.Clear()` retains largest backing list. Pool also accumulates SQL shapes/texts. Concrete memory priority independent of Send and fault correctness.

## 3. PR acceptance tests

Reuse existing infrastructure and fixtures. Assert original IDs, exactly one durable business effect per successful ID and downstream effect per unique fault ID, charged retry counts, DB/outbox/inbox state and final settlement. Physical duplicate publication with stable ID is allowed. Faults that cannot be recorded by contract need explicit DLQ and metric outcome.

| Scenario | Expected invariant |
|---|---|
| Kill process on last attempt before fault store; kill after fault commit but before settle | Real RecoveryHost barrier; spare executes no handler, fault recoverable with stable ID, count downstream effects. |
| Connection lost at spare and after commit; repeated clean shutdown, 60 s DB outage | No extra charged handler attempts on deliberate stop, marker protects already committed work, recover spare without marker, no stale session settlement; recovery ends at last business commit. |
| High foreign counts + replay and uncounted return, same-second distinct rounds | Bounded attempts, correct metric and IDs; document unchanged-header identity limits. |
| Missing partition, insufficient privilege, disk full and permanent data refusal | Actual partition in both layouts, distinguish classes, no indefinite handler execution. Include schedule/cancel under partitioned outbox. |
| Old dispatcher and v3 metadata; valid and unsupported destinations | Never misroute Send, never spend retries on unknown capability, healthy IDs progress and capable dispatcher catches up. |
| Real broker hanging destination | A hang in queue A does not block B of same type with isolation; recover all intended IDs, confirm/return and generation invariants. |
| Warm allocation gate with `PublishFaults()` OFF/ON | Existing group 1 and 16 gate, same workload/B per message limits, assert all committed IDs; separate fault-path profile. |

Already present: unknown reason, compressed + source-generated fault, combined Send/Faulted, spare with existing marker, independent foreign count and simulated isolation. Extend rather than duplicate. Target table-driven settlement invariants across original/replay/spare and failure/marker/outage cases. Mutation checks for inverted limit, replay condition removal, ack before commit and removed lost-fault counter should fail the relevant tests. No need for broad mutation scoring ahead of concrete recovery coverage. Start mutation checks on actual MessagingNames/MessagingBuilder/Faulted callers and test class filters; scope GroupProcessor separately with its PostgreSQL-based tests.

Finish complete CI matrix on final combined revision (SingleTable/Split, PG17/18, RabbitMQ 4.3/4.4 targeted edges, Npgsql 10/11, MassTransit floor, pack). Tests require disposable infrastructure and may drop/truncate schemas. Keep CI failures visible.

## 4. Performance and memory budget

Keep one implicit transaction per recorded group, pooled positional typed commands, reuse of delivery buffers, direct no-filter handler invoke, and no new per-row allocation for undirected dispatch. Preserve ack-after-durable-commit and producer/inbox atomicity over small speed gains.

| Workload / measurement | Historical evidence | Target |
|---|---|---|
| Receive/handle/commit/ack, 512 B, one insert + event, singleton, trace listener absent, Npgsql 10.0.3 | 2,028 B alone, 849 B in 16 | Existing 2,400 B and 1,300 B limits (headroom 372 / 451). |
| Same with Npgsql 11 | 1,988 B alone, 875 B grouped | Same thresholds. |
| Scoped handler plus message tracing | Scope +336 B and listener/trace +472 B separately recorded; 2,364 B scoped only, 2,500 B traced only by arithmetic. Combined 2,836 B is estimate from different programs. | Report actual isolated arms and combined. Original gate is singleton/no-listener; do not declare a failure by summation. MEA-3 proposed scoped allowance +400 B alone, +40 B group. Traced arm separate. |
| Handler-only group | Approx. 128 B/grouped message / 806 B alone for one/four inserts and event, excluding broker and decoded message | Tight regression screen with version-specific baselines; preserve existing full-receiver gate. |
| New recorded group | 1 client Sync; 16 same-row ExecuteOne messages produced 31 handler runs and batches | 1 Sync for 16 independent keys; at most 16 calls/batches for 16 same-key messages with ordering. |
| Transaction handler | 3 round trips with documented business statement pattern; PR 124 reports 2,778 → 1,427 B in its transaction experiment | Preserve protocol counts by operation; verify optional schedule/send/EF cases explicitly. |
| New feature absent | Existing baseline | 0 B delta unused filters/group handlers, ≤10 B unused ordering, <1 B dispatch delta for destination lookup if established by controlled measurement. |
| Receiver memory after overload/reconnect | GC-1 optional limits already built; historical fix reduced retained buffers 44 → 6 | Exercise copied/decoded bounds; distinguish broker/native, pool retention, abandoned handlers, committed heap, live heap and RSS. |
| Recorded SQL burst | 10,233,392 B after 10k recorded statements of three values; stays ~10 MB after 1,000 normal groups | GC-2 guide ≤300 KB kept after same case, healthy warm limits unchanged. |

Evidence from design §8 and performance guide §§3/5/7, plus supplied review reports. Do not combine costs from distinct workloads without measurement.

### Highest return sequence for allocation and bounded memory

**P0 — stabilize the allocation test and establish product baseline.** The `<500 B` writer test compares process-wide allocation for single commits. Isolate fixture in own process, warm both backend connections and tiered code, verify alternation, fixed interleaved rounds per arm, A/A control. Maintain exact test condition. The lowest PostgreSQL-read allocation sample counts only when separately confirmed. Do not use the first successful result as regression statistic. For MEA-3 the existing proposal is median of nine fixed rounds with tiered compilation disabled in that process, version-specific baseline + max(24 B, 3%), ten unchanged runs on two hosts and an undone optimization that fails all ten. Apply as written or preregister replacement before work. Keep broad gate. Add singleton/scoped/traced, identical headers, faults off/on, group 1/16 and 512 B/8 KiB samples.

**P1 — GC-2 recorded SQL retention.** Implement guide's initial cap of 256 unused commands per shape and skip retaining exceptionally large used lists (guide suggests capacity 4,096). Ensure parameters holding references are cleared before reuse and dropped commands cannot affect provider preparation/failed-batch attribution. Measure actual live retention after 100/1k/10k statements followed by 1,000 normal groups. Vary SQL shapes/parameter count; per-shape cap alone does not bound total memory. If shape/text cardinality retention remains substantial, bound only obsolete shapes after demonstrating it, keeping warm fixed SQL allocation-free. Test simultaneous commands of same shape, cancellation and move to new connection. No generalized object pool.

**P2 — GC-3 claim byte bounds.** Row limit can produce huge body buffers. First inject small effective maximum in test or measure disposable mixed-large-body workload to reproduce inability to claim, even with one large row. Always admit at least one valid message. Never use a CTE locking 100 candidates then keeping five, which the guide measured blocked a second worker from the remaining 95. Compare safe streaming/chunk approaches only if needed; retain current implementation if preregistered owner workload stays below 64 MiB (document size × concurrent batches). Measure peak retained managed bytes, actual payload bytes, locked rows, second-worker progress and no losses. Fix any independently demonstrated perpetual claim failure irrespective of an optional knob's performance.

**P3 — scheduler and routing allocation.** Measure `OutboxScheduleMover.CreateMove` (up to 500 IDs for one due message, reported ~8 KB/move), recorded and transactional Schedule/Cancel (command, parameters, body copy), Send v3 metadata writer (`new ArrayBufferWriter<byte>(256)`), and extra v3 parse passes. Start one change at a time: avoid allocating unused move IDs where SQL permits, reuse bounded writer if safe, and resolve destination once on hot dispatcher path only if profiles show meaningful cost. Detect large-buffer retention as well as allocated bytes. Use scheduler contention and mixed Send/Publish arms, producer/dispatcher allocation contracts and 100k due gate.

**P4 — fault path load and traced/scoped costs.** Measure before optimizing per-fault commits. If the 1% bad-message throughput gate or poison-burst recovery cannot hold, attempt bounded batch of faults per group, preserving per-message rejection/return outcomes after committed rows and individual fallback on bad members. Verify crash after commit, mixed error classes, no incorrect ack and identical fault IDs. For tracing measure actual listener-enabled path; preserve unsampled trace propagation decision and baseline. For large body use near-limit JSON, MessagePack, compressed inputs, ensure fault payload doesn't cause unbounded LOH retention. Avoid adding contexts/delegates to every successful message.

**P5 — evaluate core hotspots independently.** Trace dominant producer wait (connection acquisition, business SQL, outbox encode/write, commit return), dispatcher batch/read/write and consumer latency. A high estimated benefit alone is insufficient. PostgreSQL body read allocations require confirmed lowest sample and socket-wait variance evidence.

## 5. Core technical audit disposition and experiments

The archive's 2026-12-31 audit and master plan cover broader provider, transport and runtime work. Many M1b findings have been implemented since its base. Remaining priority by subject:

| Subject / audit IDs | Present state and next experiment | Priority |
|---|---|---|
| Receiver rent/reclaim, closed-channel ACK (M1b-01/02, FIX-5, GC-1) | Session releases unlisted deliveries; `AnswerAsync` guards open=0; receiver has budget/prefetch and session ownership. Keep and exercise reconnect/body ownership. Doubling prefetch doubles worst-case copied memory and affects fairness. | P0 recovery |
| Handler timeout, DI ownership (FIX-2/4/6, MSG-1) | Built; test abandoned handler cap, pool closure and memory across reconnect with retained scoped work. | Regression |
| Auto-prepare and pool sizing (DB-1/2, M1b-05) | Main has Max Auto Prepare=50 / min usages=2 for owned source and warning for external settings/undersized pool. Archive proposals for 64 and forced pool change are stale. Benchmark defaults before changing. | Quiet-host follow-up |
| Trace parser (M1b-10, MSG-5) | `TraceParentUtf8Tests` explicitly assert .NET ActivityContext parser parity including non-hyphen separators. Adding checks changes established contract. Decide W3C-strict input separately, preserve runtime-parity tests unless deliberate change. | Contract, conditional |
| Recorded/transaction groups and wire counts (MEA-4, D1/2, M1b-06/07/08/09) | Main supports one-message marker optimization, pooled commands, checked commit, EF and Sync/Query protocol tests. Measure group markers, SQL shape lookup and lock-timeout wrapper overhead before modifying. Keep checked commits on both drivers until native behavior and EF savepoints independently prove correctness. | GC-2; profile before lookup rewrite |
| E24 inbox purge (DB-01/02) | Timestamp cursor already production from #72 (`1fd90dc6`); SQL uses `processed_on_utc >= $3`, cutoff, `FOR UPDATE SKIP LOCKED` and returns deleted times. Retention tests cover equal times, insertion behind position, locked oldest, concurrent stores, cancellation. Older plan cannot be cherry-picked as if cursor missing. #72 records owner adoption despite two missed gates, a historical decision rather than repeatable timing proof. | Compare current cursor against proposed row/aggregate variant, age/ties/late writes; highest core DB experiment after GC correctness. |
| E24 timing | Shared WSL2 3,655 → 2,637 ms (6/6 large pilot; 27.9% arithmetic), buffer work and other workloads need assessment. | Lead only. Run present main vs candidate with a new prewritten rule, aged partial expiration both layouts; require no missed expired rows across passes, correct retained rows, WAL/buffer/live-claim figures. |
| Idea 23 grouped consumer SQL | Shared-host 6.64 → 5.10 ms worker p99, historical pilot. New Messaging recorded path already batches business SQL; this experiment changes another consumer path and needs equivalent work at fixed grouping. | Repeat current-base interleaved 60 s arms, >=5 samples and independent session. No default change from pilot. |
| Idea 27 recovery | Producer/consumer timing and offered/committed ID instrumentation prerequisite. | Use last business commit, verify lost/doubled effects, record broker backlog; run after harness qualifies. |
| CORE-02/03/04 pipeline, notifier and deadline | Verify chain candidate and actual notifications/pg_stats scans/tokens at current head; avoid reviving closed experiments. Notification coalescing changes sparse wake latency. | Profile independently; no policy default change. |
| CORE-01 RabbitMQ confirms | Preserve mandatory returns before confirm, sequence-range settlements, channel generation and body lifetime. Confirm waiter completion optimization only with inline continuation/lock contention evidence and failure tests. | Conditional |
| M1b-03/04 ACK coalescing/connection sharing | `RabbitMqSession` uses ordered outstanding list and grouped settlements. More coalescing may hold bodies/prefetch and delay ack on slow head; shared receiver connection increases correlated outage blast radius. | Profile actual frame counts, independent queue progress, pause/resume, memory and recovery first. Keep publisher connections independent. |
| Serializer, metadata, Zstd and EF (CORE-06/07, M2-01/02, DB-03) | Scalar paths and prepared statements have evolved. Review current producer and serializer allocations individually; preserve unknown dictionary/deployment vs damaged body classification, exact content bytes and ownership. | Schedule/Send first; targeted A/B for remaining cases. |
| PostgreSQL vacuum/custom plan/partitioning | Measurements for stale stats/dead tuples and actual plan stability needed. DeleteState was removed earlier; do not reopen as supported mode without migration evidence. | EXPLAIN (ANALYZE, BUFFERS), WAL and lock checks on disposable tables, aged mixed data. |
| Kafka, NATS, AMQP 1.0, runtime async (M7, NET11, CORE-07) | Distinct transport backlog for standalone Outbox; existing code and previous evaluations starting point. | Conditional experiments; defer new receivers to after M2–M5 product baseline. |

## 6. Core feature roadmap — small vertical increments

### Milestone A — close existing work (immediate)

- A1 PR 126: repair outage diagnostic, validate the converter and retain the existing wire name, add remaining real fault/Send tests and healthy allocation with faults off/on. PR 127 is docs-only and can follow existing integration path. Fix PR descriptions, run final CI.
- A2 PR 125 follow-up: apply schedule error correction, test savepoint gap, partitioned schedule and both layouts, verify monitoring/EGM. Keep current mover pacing and wire ID behavior.
- A3 independent from main: stabilize writer allocation test; GC-2; check packaging and measurement harness readiness. Reuse existing branches only after diff against main. Queue builds/tests and source edits while benchmarks are active on host/checkout.
- A4 package rehearsal: metadata and exact-version references for core Messaging, RabbitMQ and optional EF; correct pack script, clean external install/restore smoke project. Existing 16 Outbox packages must remain compatible. Owner approves publication after M2 and release gates.

### Milestone B — complete the M2 product

Implement one runtime-touching feature at a time, keeping independent docs/measurement work separate. Apply these additional acceptance constraints before writing code:

- Filters must preserve an inner handler failure even if a filter catches it; partial recorded statements must never commit. Permit next at most once and fail the message on a second invocation. A filter that explicitly suppresses next needs a documented, observable settlement outcome.
- Group handler views must remain valid while a left-behind handler is still using them. Retain the array with that handler; only release it when ownership ends. A group event needs explicit originating message identity for correlation/trace, or an explicitly defined group-level context. Retrying individually after group failure can repeat external effects; document the database-effect boundary.
- Build a simulated broker harness around the real GroupProcessor and real disposable PostgreSQL first. Reuse one settlement test suite against real and simulated brokers so RabbitMQ 4.3 behavior cannot drift. A second completely in-memory database implementation is unnecessary for initial release.

| Order | Feature / minimum implementation | Performance and correctness acceptance |
|---|---|---|
| B1 | Filters (MSG-10): opt-in pipeline at startup per concrete handler route, direct invocation when no filters. One continuation representation, existing contexts and cancellation. Filter post-handler action still before database commit. | 0 B unused, single next/short circuit/throw/cancel semantics explicitly defined, transaction/group rollback and retry ownership unchanged. Measure configured chain; avoid per-message closure/delegate. |
| B2 | `InOrderOf` (MSG-3/RMQ-9): decide key source, decode once, map to bounded lanes or existing workers; within lane flush before duplicate key enters a group. Keep carried message owned until processed or returned on clean stop. | At most N handler runs and N batches for N same key, one batch for 16 independent keys; ≤10 B unused as existing proposal. Test contention, retries, cross-host semantics and reconnect. Strict global ordering requires durable retry-order barrier surviving host loss. |
| B3 | Group handlers: same pipeline/recorded batch, reusable read-only group view, explicit per-member recording/failed statement attribution. If outcome indivisible, define bounded fallback/retry. | 0 B unused. Group intent maps to each inbox/event ID, no mutable view escape, duplicate and failed member semantics, measure 1/16/64, preserve single Sync where applicable. |
| B4 | In-memory harness: reuse route and settlement core as far as possible, own DI, virtual time where existing contracts support it, capture sent, published, scheduled, consumed and faulted messages; deterministic idle/deadline. | Routing, filter ordering, pending cancellation, scoped lifecycle and failure paths. Run matching integration tests for durability claims. |
| B5 | MassTransit migration and M0 guide clean stop: preserve queue identity, consumer marker ID and correct envelope handling, shared dedup retention, phased producer/consumer switch, reversible rollout. | Move both directions under load with original ID sets. More clean stops than configured retry limit with no unintended DLQ. Real MassTransit endpoint trial before compatibility claim. |

Before B2, decide whether ordering is best-effort process-local or durable across retry/restart/replicas. Single-active-consumer prevents multiple active consumers but cannot alone preserve same-key commit order across worker retries and reconnects. A strict promise requires a persisted or broker-supported barrier and failure policy; design/test before claiming it. Keep ordering opt-in. Prefer local per-key batch efficiency first, explicit strict semantics only with proof. Document the process-local guarantee and that failed messages can lose position. Waiting deliveries count against prefetch and receiver byte budget; bound every waiting lane, settle retained deliveries on stop and release lost-session bodies on reconnect. A hot key may fill broker prefetch and prevent other keys arriving; choose and document when to pause or return without spending retries. Evaluate the existing application-header route for key extraction before adding metadata v4.

### Milestone C — mature scheduler and recurring messages (M3)

Scheduling, cancellation, atomic paced promotion with fresh outbox row ID and stable wire ID already exist. Fix A2 and qualify existing pacing. Add repeat registration with deterministic occurrence identity (schedule ID + due instant), durable next occurrence/uniqueness after promotion, cancellation and restart semantics. Use database time and existing mover transaction. Choose whether missed occurrences catch up, coalesce or skip, and bound a catch-up storm. Start interval-based without an interface for a single implementation. A rolling deployment must not let old and new interval definitions overwrite each other repeatedly. Decide ownership/versioning and how a removed schedule is explicitly retired. A single generator holding the advisory lock does not need SKIP LOCKED to compete with another generator.

Scheduler gate: 100,000 messages due in one second with 500/s normal traffic, p99 normal send-to-business-commit <100 ms in 5/5 quiet-host samples and zero missing/doubled effects. Cancel-versus-promote races on two hosts need clear winner, one durable promotion plus stable ID or none after successful cancel. Keep paced move; direct dispatch requires existing 1.3x drain gate and equal correctness in five pairs (and final consumer commit reporting).

### Milestone D — sagas (M4)

First design, then small PostgreSQL state-machine API on existing handler/outbox. One table per saga type, PK, version/state and completion timestamp with minimal indexes. All paths lock inbox markers then sorted saga IDs. Retain tombstones beyond relevant inbox marker and late-message horizon. Atomic state, events and schedule/cancel transitions; define starter, duplicate, missing, timeout, completion and compensation contracts. Never compensate ambiguous committed transaction merely because fault observed. Read/write one state per group where semantics allow, reuse objects and arrays; choose jsonb/LZ4 based on server capability and measured WAL/TOAST/HOT update rate at 300 B–8 KiB. Evaluate fillfactor 100/90/80/70, choose highest meeting >=90% HOT at 1 KiB or document evidence for existing setting. Test 1,000 sagas, one hot key, concurrent hosts, kill during transition, duplicate timeouts, old versions. Require no lost/duplicated transition and no lock-order deadlocks.

### Milestone E — request/reply (M5)

Bounded client request registry, correlation/ReplyTo, cancellation, timeout, late and duplicate reply handling; use existing context/serialization. Specify reply durability before selecting Direct Reply-To. Direct Reply-To is best-effort and may lose response after business commit; durable reply requires outbox-backed destination and durable protocol. Start with bounded pending map and ordinary completion source; pooled slots/timer wheel come after allocation/CPU profile, with generation/cancellation race proof. Ensure late response cannot complete a reused request, pending entries cleared on timeout/stop, retries cannot duplicate business commits. Refuse an awaited request made through a handler transaction/context whose outgoing request will only be committed after that handler returns; it would wait for itself. Any explicit nontransactional request has a separate side-effect contract.

### Milestones F/G — optional optimization and transports

M6 own AMQP 0.9.1 receiver only after current RabbitMQ.Client path has quiet-host measurable advantage opportunity at 4–8 KiB. Fix prototype empty body and fragmented copy bugs first. Keep library receiver as default, frame/TLS/auth/heartbeats/close/reconnect safety, <=50 B/delivery and whole runtime <=500 B grouped / <=1,600 B alone plus all fault gates. This is high maintenance work. M7 Kafka and NATS follow: partition-owned durable offsets/fencing and retry/DLQ atomicity, bounded partition/pull memory, no charged outage deliveries, preserve origin ID and replay semantics. These do not precede the core RabbitMQ features.

## 7. Measurement qualification and decision rules

1. Verify existing framework comparison controls including planted loss, duplicate effect and rolled-back delivery, A/A, and known delay; fail session when controls fail. `RoleSettings` currently reports GC mode, and README describes planted controls. Inventory actual arm startup and missing controls; require all roles to report intended GC and comparable payload/topology/semantics before timing. Use same binaries/settings other than experiment.
2. Add/qualify end-to-end harness product arms at same group sizes (`guide-1` vs `messaging-1`, `guide-16` vs `messaging-16`), tuned MassTransit v8 and Wolverine v6/v7 where appropriate, three RabbitMQ nodes/quorum, PostgreSQL settings and Server GC as documented; 512 B/8 KiB/64 KiB, sparse/steady/high pressure. Keep transaction and recorded handler separate when claiming performance.
3. Current design gates: >=95% rate of guide at same group size, better at +1 ms DB/group 1; C20/C21 comparison criteria in existing plan; 10/s and 500/s open-loop p99 <=100 ms each run, 1% bad messages >=80% healthy rate. Record queueing from scheduled offer to last consumer business commit, including messages not offered successfully. Overload 10 minutes, agreed memory limit (512 MB proposal) and flat retained memory in second half; below 3% GC pause time, no positive retained-promotion trend. Check no missing, doubled or rolled-back effects before using any speed number.
4. Timing/throughput requires quiet Linux or tuned WSL2 with retained preflight, at least five interleaved samples per arm; retain old/new revisions, SDK, runtime, GC, broker/node topology, PostgreSQL, hardware, payload, load rates, commands, environment and raw samples. Allocated bytes and deterministic event counts usable on any host, except read allocation controlled for socket waits and batching-dependent counts which need comparable disk/group fullness. Never decide on desktop/CI/shared-host time results. Allocation runs isolate other workloads. Code, tests, builds and other runs are queued on machine while measuring.
5. Prewrite thresholds and stopping rule for each candidate. A missed condition means no advice/not adopted and current default holds. A missed rule does not establish no gain; a new attempt needs a new prespecified rule and owner decision. For recovery, last business commit for all healthy IDs is endpoint; empty outbox only says backlog left one component.

## 8. Owner decisions in dependency order

Two reviews of 2027-01-02 looked at the open rows. "Both reviews" in the last column means that both advise it; it holds unless the owner decides otherwise.

| Operation | Choices and trade-offs | Recommendation |
|---|---|---|
| Broker-terminal fault reason | Existing wire `ConnectionLost` documented but semantically broad. Rename to `LastAttemptNotRecorded` now; clearer but changes enum/wire. Compatibility alias adds small parser complexity if prerelease sender exists. | Owner decided on 2027-01-01 to keep `ConnectionLost` for compatibility; document both causes. |
| Queue creation (RMQ-3/9) | Broker policy `queue-leader-locator=balanced` is reversible without declaration change; hardcoded immutable argument requires new queue. An optional single-active-consumer setting can be added later without changing existing queues unless enabled; changing a default requires a migration decision. | Prefer leader policy and opt-in single-active-consumer with explicit order contract. Keep process-local key efficiency as default level of guarantee. Both reviews: a broker policy for the leader, and single active consumer never as a default. Measured since then: single active consumer does not keep two instances apart at a stop or a lost connection, so it is no basis for one message at a time for each key. |
| Outbox isolation (OUT-3) | Keep existing defaults, or 1 s destination timeout (extra connection, may pause slow healthy destinations), or two concurrent batches (+locks, ordering changes). | Keep current default pending real 30 s hang test: >=95% healthy offered messages commit during hang, zero lost in 5/5. Enable isolation opt-in. Decide concurrent batches separately. Both reviews: off until that test passes five of five times. |
| Pool capacity owned/external source | Keep startup warning; automatically grow owned pool reduces waiting but may exhaust server if many hosts, external source independent owner. | Keep warning and documented sizing/ownership. Measure connection wait first. Both reviews: warning only. |
| Prepared statements | Existing owned source 50/2 and external warning; 0 usable with noncompatible PgBouncer; 64 or larger speculative. | Keep 50/2 until quiet-host interleaved benefit and memory/plan-cache evidence. |
| Trace propagation while no listener | Preserve causal headers even if no listener; omit saves work but breaks correlation. Lazy propagation may allocate fewer per group but needs proof. | Preserve propagation semantics. Measure actual scoped/traced and no-listener paths separately. |
| Recurrence | Fixed intervals simpler and stable UTC; cron calendar scheduling adds parsing, timezone/DST and misfire semantics. | Both reviews: fixed UTC intervals first. After a downtime one occurrence runs, with the newest due time that was missed. The pair of schedule id and due time is unique in the database, so that two hosts create it once. |
| Transaction handler gate | WarmMessage_IsThreeRoundTrips_WithAndWithoutEvents already tests exactly three for its defined path; the documentation should be equally precise. Two-trip proposal depends on driver/workload and semantics. | Keep verified contract. Explore lower count separately with checked commit/EF correctness. |
| Scheduling API and polling | Existing Npgsql/context paths vs parity for EF Core/standalone and dedicated poll setting. Extra API/tuning increases public surface. | Add parity where concrete producer needs atomic scheduling; reuse current storage/mover and interval until independent need demonstrated. Both reviews: not before a real caller needs it. |
| First release | Preview packages incrementally, or wait for complete M2 migration proof. | Rehearse all three immediately, publish only after M2 acceptance and owner approval. M6/M7 are not prerequisites. Both reviews: after M2. A restore of two different versions gives the warning NU1608 and no error, so the clean install check treats it as one. |

## 9. Ordered implementation backlog

| Ticket | Branch base | Outcome | Depends on |
|---|---|---|---|
| 1 | PR 126 | correct outage diagnostic and converter; add allocation gate; retain `ConnectionLost` per owner decision; finish recovery tests, docs and CI | current head |
| 2 | main | repair flaky writer measurement, preserve <500 B | independent |
| 3 | merged #126 | schedule correction 063d91a8 + savepoint and partition reproduction | 1 |
| 4 | current main | GC-2 bounded retention; warm allocation gates | 2 (measurement method) |
| 5 | current main | harness qualification/MEA-3, current-base product baseline | 2, release candidate |
| 6 | merged main | M2 filters | 1/3/4, baseline |
| 7 | main after filters | key ordering and retry contract | owner decision, 6 |
| 8 | main after ordering | group handlers | 7 |
| 9 | current main, integrate after runtime PRs | in-memory harness, migration both ways, package rehearsal | 6–8 where APIs touched |
| 10 | main | GC-3 claim memory probe/targeted fix, E24 current cursor comparison, schedule/Send metadata and fault costs | separate from runtime feature PRs and benchmark activity |
| 11 | main | recurring schedule feature and pacing validation | 3, owner decision |
| 12 | main | saga design then implementation | 7/8 if batching needed, 11 for timeouts |
| 13 | main | bounded request/reply | transport/response durability decision |
| 14 | main | standalone transport tuning; optional M6/M7 receivers | measured opportunity, stable core |

The diagnostic/contract fixes and GC-2 are implemented in the follow-up branch. The first new feature should be filters, followed by ordering because 31 same-row batches is already a concrete inefficiency. Existing Send/Faulted/schedule contracts and Outbox path are controls.

## References for implementation

- [PR 126 pinned source tree](https://github.com/tamasprincz97-dot/Outbox/tree/1dc8dc711a2ea4979183c7494756d5dd8a65741c), particularly GroupProcessor.Faults.cs, GroupProcessor.Transaction.cs, GroupProcessor.cs, Faulted.cs, TransactionContext.cs, RabbitMqReceiver.cs, RabbitMqSession.cs, OutboxQueues.cs, OutboxEventId.cs, OutboxDispatcher.cs, RecordedSql.cs and corresponding tests named above.
- [PR 127 findings](https://github.com/tamasprincz97-dot/Outbox/blob/16c29c805a652006fd4e26c32147161a13a4e2ee/docs/design/2027-01-01-send-and-faulted-findings.md) and [fault design](https://github.com/tamasprincz97-dot/Outbox/blob/16c29c805a652006fd4e26c32147161a13a4e2ee/docs/design/2027-01-01-faulted-messages.md).
- [Messaging design](https://github.com/tamasprincz97-dot/Outbox/blob/1dc8dc71/docs/design/2026-12-30-messaging-library.md), [performance guide](https://github.com/tamasprincz97-dot/Outbox/blob/1dc8dc71/docs/performance/messaging-performance-guide-2026-12-31.md), [inbox purge decision](https://github.com/tamasprincz97-dot/Outbox/blob/0d754986/docs/performance/inbox-purge-2026-12-23.md), [schedule correction](https://github.com/tamasprincz97-dot/Outbox/commit/063d91a8cb4fa3bf2298864953e5d0b2ed7cfc6e), and [historical December performance plan](https://github.com/tamasprincz97-dot/Outbox/blob/92968cfe/docs/performance/next-steps-2026-12-23.md).
- Supplied handover and external reviews; archive 1-plan/Outbox-implementation-plan-2026-12-31-v2.md, 3-performance-reports/2026-12-31-performance-audit-summary.md and 4-guides-and-questions/2026-12-31-open-questions.md. Checked-in design and current code supersede stale implementation instructions in these materials.

The original assessment was source review and implementation planning. Section 10 now records subsequent implementation and focused verification; the full matrix, mutation and controlled timing benchmarks remain separate work. Proposed performance budgets and owner decisions require approval before corresponding experiments. Legacy binary upgrade, actual broker hang, savepoint attribution and live memory measurements remain outstanding verification work.


## 10. Feedback reconciliation and implementation handoff (2027-01-01)

Both feedback documents agree that PR 126 has no new demonstrated message-loss blocker after 1dc8dc71. The remaining small fixes are diagnostic and wire validation. Sections 2–9 incorporate the feedback, including filter failure and continuation rules, hot-key memory and fairness, group buffer lifetime and attribution, real-PostgreSQL simulated harness, versioned recurrence registration and avoidance of self-waiting requests.

The queue capability warning and bounded per-queue missing-destination diagnostics are now implemented. Diagnostic retention is limited to the first 256 distinct unsupported names. Keep recoverable rows available to compatible dispatchers; do not dead-letter an unsupported route solely because this host lacks support. Existing static queue registration means a startup warning must describe the process-wide scope clearly. Keep the existing pool-size warning and statement preparation defaults. Consumer timeout warning requires actual broker configuration, and opt-in immutable arguments can be added without affecting existing configurations. The owner confirmed retaining FaultReason.ConnectionLost for compatibility on 2027-01-01.

GC-2 implements bounded idle commands per SQL shape (256) and shrinks the used-command list after unusually large groups. The 300 KB retained-memory target applies to the single-shape 10,000-statement workload; total retention can grow with shape cardinality. A separate measurement must determine whether further cache pruning is worthwhile. The savepoint-related schedule attribution corner remains distinct: direct NpgsqlTransaction savepoint rollback is permitted and the context cannot automatically observe its successful execution. Do not infer the original cause of a 25P02 blindly. The correction ignores secondary 25P02 errors, and a successful scheduling or cancellation operation clears an earlier error after recovery. The savepoint case followed by a successful cancellation and then a handler-owned SQL failure has a regression test. A recovered-savepoint case followed exclusively by raw handler SQL still requires an attribution contract if needed; avoid a new RTT or transaction semantics change just to infer it.


### Implementation evidence

Local implementation branch: `fix/messaging-review-and-memory-2027-01-01`, based on `1dc8dc71`. The design constraints are also in the tracked `docs/design/2026-12-30-messaging-library.md`; GC-2 evidence is in `docs/performance/messaging-performance-guide-2026-12-31.md`.

- GC-2 isolated Release pool probe, tiered compilation disabled, .NET 10 on WSL: 254,560 B retained after 10,000 three-parameter commands of one SQL shape and 254,560 B after 1,000 groups of 16, in all three processes. Target was 300,000 B. This is pool-only live retention, not complete worker or process memory. The structural regression test checks idle-command count, clearing and oversized-list trimming.
- Initial broad default-layout verification after correcting isolated writer-probe type registration: 213 passed. This includes the new faults-enabled/off receiver allocation cases, existing warm group gates, the schedule/cancel classification correction, recovery test and both writer layouts. The expanded Split/orders selection passed all 266 tests, including startup warnings, queue diagnostics, savepoint recovery and the isolated writer control in both table layouts. The final default-layout selection after the order assertion correction passed all 240 tests, including MessagingStart, registration and wire-format checks.
- Writer measurement: isolated child with tiered compilation disabled, 200 warmups per provider, 51 fixed interleaved rounds per arm, backend PID alternation and same-connection control. Existing threshold remains <500 B additional movement cost, and the same-connection control must differ by <500 B. No latency or throughput adoption claim is made.


PR 126 description corrections for the final integration: a replayed terminal message whose fault cannot be stored is immediately dead-lettered and counted in `inbox.faults_not_stored`. An original message can use the spare delivery; the reason remains `ConnectionLost`, which includes an unrecorded last failure. The reported clean test-project build had 649 warnings and zero errors; do not claim zero warnings or zero newly introduced warnings without a baseline comparison. List only checks actually completed for the revision being integrated.

The original PR 126 Npgsql 11 CI job finished with 4,696 passed and one failed test, `FaultThatIsRefused_WaitsOrIsGivenUp_AndNeverRepeatsTheHandler` (42501). The error reported the correct two fault reasons in the opposite order. The query sorts new non-monotonic ULID row IDs, which explicitly need not sort among themselves within a millisecond. The test now checks the count and maps both reasons to the original message IDs. The other six application jobs passed on 1dc8dc71. The final implementation still needs remote CI of its own when submitted.


### Npgsql 10.0.3 final default-layout allocation results (bytes)

| Workload | Observed | Existing limit |
|---|---:|---:|
| Complete receiver, group 16, faults off | 937 B/msg | 1,300 B/msg |
| Complete receiver, group 16, faults enabled | 938 B/msg | 1,300 B/msg |
| Complete receiver, single, faults off | 2,114 B/msg | 2,400 B/msg |
| Complete receiver, single, faults enabled | 2,099 B/msg | 2,400 B/msg |
| Recorded group processor, group 16 | 108 B/msg | Existing warm-group gate passed |
| Recorded group processor, single | 816 B/msg | Existing warm-group gate passed |
| Array writer, SingleTable, A/A/moving medians | 2,232/2,232/2,232 B | Moving minus same <500 B |
| Array writer, Split, A/A/moving medians | 2,232/2,232/2,232 B | Moving minus same <500 B |

These are workload-specific allocation observations, not end-to-end production capacity results. The writer comparison uses 51 samples per arm; raw series are logged in the test output. Both same-connection controls differ by zero bytes at the median.


### Final follow-up branch

The Npgsql 11 script passed all 49 selected tests against the Npgsql 10.0.3 library build. It included the CI-failing fault test, receiver and recorded group allocation gates, isolated writer tests for both layouts, scheduling and transaction protocol cases, GC-2 and queue diagnostics. Local focused verification is complete; rerun the full CI matrix after integration. The relevant commits, in cherry-pick order, are `04108dc5` (PR 126 faults, diagnostics and receiver gates), `8d87a1be` (scheduling), `bd0439eb` (allocation test) and `cfad8bde` (GC-2). Detailed handover and the verification commands are tracked alongside this plan.
