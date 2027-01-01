# Messaging handover — 2027-01-01

## Start here

This branch completes the small review fixes and initial memory work that followed PR 126. Use the [consolidated implementation plan](design/2027-01-01-messaging-next-implementation-plan.md) for the full review disposition, architecture and remaining experiments. The [messaging design](design/2026-12-30-messaging-library.md) and [performance guide](performance/messaging-performance-guide-2026-12-31.md) carry the current contracts.

| Ref | At handover | State |
|---|---|---|
| `main` | `0d754986` | Scheduling/cancellation, EF, tracing, compression and HandlerTest are built. |
| [PR 126](https://github.com/tamasprincz97-dot/Outbox/pull/126) | `1dc8dc71` | `Send` and `Faulted<T>`, open. Six application CI jobs passed; Npgsql 11 failed one test because it assumed ordering of same-millisecond ULID row IDs. |
| [PR 127](https://github.com/tamasprincz97-dot/Outbox/pull/127) | `16c29c80` | Documentation only, open, targeted at PR 126. |
| [PR 128](https://github.com/tamasprincz97-dot/Outbox/pull/128) | Follow-up branch below, targeted at PR 126 | Full seven-job CI matrix on the combined change set. See the [current checks](https://github.com/tamasprincz97-dot/Outbox/pull/128/checks) for the exact revision and result. |
| `fix/messaging-review-and-memory-2027-01-01` | This branch, based on `1dc8dc71` | Contains the four follow-up commits and this handover. |

Fetch the branch

```bash
git fetch origin main fix/messaging-review-and-memory-2027-01-01
git switch --track origin/fix/messaging-review-and-memory-2027-01-01
```

Before rebasing or merging, check whether `main`, PR 126 or PR 127 moved. The handover branch is cumulative; the changes are divided into commits so they can be integrated separately. Merging and publishing remain owner decisions.

## Implemented changes

| Commit | Scope | Suggested integration |
|---|---|---|
| `04108dc5` | Correct lost-fault logging and canonical reason parsing, verify faults by original ID, receiver allocation gates with fault publication on/off, warn about unsupported queue capability at startup and once per unsupported queue (maximum 256 names). | PR 126. |
| `8d87a1be` | Correct transactional Schedule/Cancel error attribution, clear a remembered failure after a successful operation, add recovery tests, update monitoring and release blocked recovery handlers after a failed wait. Incorporates `063d91a8`. | PR after PR 126 integration. |
| `bd0439eb` | Isolate the moving Array writer allocation test in a child with fixed JIT settings, 200 warmups per provider, 51 fixed interleaved samples per arm, backend PID checks and same-connection control. The original `<500 B` movement threshold stays. | Independent test correction. |
| `cfad8bde` | GC-2: at most 256 idle commands per recorded SQL shape; trim `Used` capacity to 16 when it exceeds 4,096. Tests cover reuse, cleared references, error discard and bounded retention. | Independent memory correction. |

The original PR 126 fault tests now assert both count and original message IDs. The failed [Npgsql 11 check](https://github.com/tamasprincz97-dot/Outbox/actions/runs/53194822610/job/164728289591) recorded 4,696 passes and one failure in `FaultThatIsRefused_WaitsOrIsGivenUp_AndNeverRepeatsTheHandler` (42501). The expected reasons were both stored, in opposite row order. `OutboxMessageIds.New()` generates non-monotonic ULIDs, so the former order assertion was incorrect.

### Owner decisions and invariants

- Keep `FaultReason.ConnectionLost` for public and wire compatibility. It also covers a failed last attempt whose fault could not be stored. Unknown canonical names map to `Unknown`; numeric, combined and other noncanonical strings also map to `Unknown`.
- Leave unsupported queue rows recoverable, without spending retries or publishing to the subscribers. Compatible dispatchers may later send them. The diagnostic cache holds at most 256 names; counts continue after that limit.
- Keep the existing default automatic preparation, pool configuration, isolation settings and receiver allocation limits. Changes to these need their own evidence.
- **Unresolved scheduling corner:** a successful schedule/cancel proves the transaction has recovered, so it clears the earlier error. If a handler directly rolls back to a savepoint after a scheduling deployment error, executes only its own SQL and then swallows a new SQL error, the runtime cannot observe that rollback through the context. The same 25P02 can describe an unrecovered scheduling error or the later handler error. Advise letting scheduling deployment exceptions escape. Resolve deliberately if this needs support; preserve uncounted retries for the genuine deployment failure. Avoid adding healthy-path round trips simply to guess error provenance.
- GC-2 bounds idle commands per shape and the used-list capacity. Distinct SQL shapes and the separate recorded batch still have their own memory lifetimes. Measure those before proposing a global cache or another pool.

## Verification completed

Release, WSL Ubuntu 24.04, disposable Docker-backed PostgreSQL and RabbitMQ; no staging or production data.

| Selection | Result |
|---|---:|
| Broad default Npgsql 10 regression before final queue-warning/CI-order additions | 213 passed |
| Expanded Split/orders Npgsql 10 regression including both writer layouts, scheduling and queue/isolation tests | 266 passed |
| Final default Npgsql 10 selection including fault order assertion, transaction, startup, registration, wire formats, queue/isolation and allocation tests | 240 passed |
| Final focused Npgsql 11 test run against library assemblies built with Npgsql 10.0.3 | 49 passed |
| Isolated GC-2 retention probe, three processes | 3/3 passed, 254,560 B retained after the burst and after 1,000 groups of 16 |

The final default Npgsql 10 detailed run recorded 937/938 B per message for group 16, faults off/on, and 2,114/2,099 B for one-message groups, faults off/on. Limits are 1,300 and 2,400 B respectively. The recorded processor alone measured 108 B/grouped message and 816 B/single message. In both SQL layouts the same-connection, A/A control and moving Array writer medians were 2,232 B each, with zero median difference. The GC-2 pool-only target is at most 300,000 B; it was met in all three measured processes, with 45,440 B headroom. These measurements establish the specified allocation and retained-memory contracts for their workloads. No timing or throughput decision was made.

The final local build succeeded with warnings. No claim is made about zero new warnings without a baseline comparison. [PR 128 checks](https://github.com/tamasprincz97-dot/Outbox/pull/128/checks) run the full GitHub Actions matrix on the follow-up branch. Recheck the head and CI after integration or subsequent code changes. The user-facing PR 126 description should remove the old replay-return and zero-warnings claims. The current published library does not yet include Messaging packages.

### Reproduce the checks

The focused final default filter was:

```bash
filter='FullyQualifiedName~RecordedSqlPoolTests|FullyQualifiedName~FaultThatIsRefused_WaitsOrIsGivenUp|FullyQualifiedName~ReplayedLastAttempts_WhileNoFaultCanBeStored|FullyQualifiedName~ReasonOfANewerSender|FullyQualifiedName~TransactionHandlerTests|FullyQualifiedName~ArrayWriter_CommitOnAnotherConnection|FullyQualifiedName~WarmReceiver_StaysInsideItsAllocationGate|FullyQualifiedName~WarmGroup_AllocatesLittleForEachMessage|FullyQualifiedName~OutboxQueueTests|FullyQualifiedName~OutboxIsolationTests|FullyQualifiedName~MessagingStartTests|FullyQualifiedName~MessagingRegistrationTests|FullyQualifiedName~OutboxWireFormatsTests'
dotnet test Princz.Outbox.Test -c Release --filter "$filter" --logger 'console;verbosity=detailed'
OUTBOX_TEST_LAYOUT=Split OUTBOX_TEST_SCHEMA=orders dotnet test Princz.Outbox.Test -c Release --filter "$filter"
```

The broader selection used for Split/orders:

```bash
filter='FullyQualifiedName~RecordedSqlPoolTests|FullyQualifiedName~GroupProcessorTests|FullyQualifiedName~TransactionHandlerTests|FullyQualifiedName~ArrayWriter_CommitOnAnotherConnection|FullyQualifiedName~WarmReceiver_StaysInsideItsAllocationGate|FullyQualifiedName~ScheduledMessagesTests|FullyQualifiedName~EachMessageTwice_OnTwoHosts_HasItsEffectsOnce|FullyQualifiedName~OutboxQueueTests|FullyQualifiedName~OutboxIsolationTests'
OUTBOX_TEST_LAYOUT=Split OUTBOX_TEST_SCHEMA=orders dotnet test Princz.Outbox.Test -c Release --filter "$filter"
```

Npgsql 11 focused verification (the script builds libraries against the floor and only rebuilds the tests against Npgsql 11):

```bash
filter='FullyQualifiedName~FaultThatIsRefused_WaitsOrIsGivenUp|FullyQualifiedName~ReasonOfANewerSender|FullyQualifiedName~ReplayedLastAttempts_WhileNoFaultCanBeStored|FullyQualifiedName~WarmReceiver_StaysInsideItsAllocationGate|FullyQualifiedName~WarmGroup_AllocatesLittleForEachMessage|FullyQualifiedName~ArrayWriter_CommitOnAnotherConnection|FullyQualifiedName~TransactionHandlerTests.Schedule|FullyQualifiedName~WarmMessage_IsThreeRoundTrips|FullyQualifiedName~RecordedSqlPoolTests|FullyQualifiedName~OutboxQueueTests'
bash ci/test-npgsql-11.sh "$filter"
```

GC-2 standalone retention check (build the test assembly in Release first):

```bash
for i in 1 2 3; do
  DOTNET_TieredCompilation=0 dotnet exec Princz.Outbox.Test/bin/Release/net10.0/Princz.Outbox.Test.dll recorded-sql-retention || exit
done
```

Use the full matrix on the integrated revision, including PostgreSQL 18, RabbitMQ 4.3/4.4, both layouts, Npgsql 11, MassTransit floor and package build. Keep the existing worker, fault and commit invariants. Testcontainers creates and drops disposable data. While a benchmark or harness is running on a machine, queue builds, tests and source changes because resource sharing and benchmark rebuilds affect results. Timing requires quiet Linux or tuned WSL2 with retained preflight, interleaved old/new arms, at least five samples and a preregistered rule. A missed condition leaves the default in place. Recovery ends at the last consumer business commit, with final identity-set checks.

## Next steps

1. Integrate the PR 126 fix commit and PR 127 documentation, correct the PR description and run full CI at the combined head.
2. Integrate the scheduling, allocation-test and GC-2 commits independently after deciding their base. Keep the savepoint limitation documented.
3. Finish the real recovery cases still missing from PR 127's findings: killed process at last attempt and spare, connection loss, repeated clean stops throughout a 60-second outage, partitioned outbox, real queue hang and actual legacy dispatcher upgrade. Do not infer this coverage from an allocation test.
4. Qualify MEA-3 and the product comparison harness before performance adoption. Verify the current Server GC control, planted loss/duplicate/rollback checks, actual Messaging arms, raw allocation values and last business-commit measurements.
5. Implement **filters first**. Compose the chain once, direct invoke when unused (0 B overhead). Preserve inner handler failure even if a filter catches it; fail a second `next` invocation. Specify observable intentional suppression before implementation.
6. Implement **key ordering** with one key per recorded group, one decode, bounded carried work and honest local ordering semantics. Sixteen messages updating the same row previously required 31 batches and handler runs; target at most 16 while preserving one group for 16 independent keys. Design hot-key overflow, prefetch fairness, retry order and stop/reconnect ownership first.
7. Implement **group handlers** with correct per-message attribution and buffer ownership through `LeftBehind` completion. Afterward implement a simulated broker harness around real PostgreSQL and shared real/simulated settlement tests, plus MassTransit migration proof.
8. GC-3 claimed batch byte probe, current-base inbox purge/dispatch experiments, scheduling and metadata allocation profiling may proceed independently with their original invariants. Recurring intervals, sagas and request/reply follow the design plan. A request inside its own uncommitted handler cannot be awaited. Custom receiver, Kafka and NATS product receivers come after the measured core path.

**Immediate first new feature:** filters. **Immediate memory experiment after GC-2:** qualify whether GC-3 is warranted, including the second-worker locked-row risk. Keep package rehearsal and migration planning moving without publishing until the owner approves release.
