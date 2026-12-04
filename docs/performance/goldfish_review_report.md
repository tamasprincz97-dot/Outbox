# Goldfish Annotated Review Report

Target is `docs/performance/e2e-local-validation-2026-12-04.md`, full file. Standards and personas use the installed EGM 0.2.0 bundle. Implementation Readiness and Codebase Details both use the Implementation Readiness standard. The shared reading list is the E2E README, matrix runner, and local results report. Reviewers read independently in fresh contexts.

## Round 1

Both reviewers completed. The reviewed revision was 307 lines. The round was not clean. Related findings are grouped below, preserving their reported severities and original line references.

| Finding | Reviewer and severity | Original scope and rationale | Resolution |
| --- | --- | --- | --- |
| codebase_details-1-1 | Codebase Details, Blocker | Line 11 described the 98% cutoff as scheduled offers. `BenchmarkReport.CountWindow` uses `Observation.OfferedAt`. | Applied. State that 98% of planned events must actually be offered during the window, alongside the admitted-commit and entry checks. |
| codebase_details-1-2 | Codebase Details, Blocker | Line 235 claimed a count of retry attempts. E12 counts successful nonempty retry-claim batch samples and records p99. Its fake publisher does not count every attempt. | Applied. Label the reported retry-claim metrics and retained dead letters. |
| implementation_readiness-1-1 · codebase_details-1-3 | Both, Major | Lines 149–157 previewed a WAL arm on the stock endpoint, whose runner rejects endpoint overrides. A WAL watcher can signal readiness on failure, and the slot exists only while attached. | Applied. Mark the stock plan as preview-only. Provide a matched direct loop and a dedicated logical PostgreSQL configuration. Require `CREATEDB`/replication capability and an active temporary slot during measurement without fallback. |
| implementation_readiness-1-2 · codebase_details-1-5 | Both, Major | Lines 156, 223–242, 248–259 left endpoint overrides active for later work. E12 takes a complete connection string and retains failed outcomes up to a time limit that settlement can cross. A successful process exit has weaker checks than arm eligibility. | Applied. Scope and restore direct overrides, add the dedicated connection string, shorten the failure window, and state expiry and durable-ledger disqualification conditions. |
| implementation_readiness-1-3 | Implementation Readiness, Major | Lines 119–125 and 188–219 left selection, tie, pair-failure, and confirmation criteria implicit. A matched 3,000/s screen cannot establish max capacity by itself. | Applied. Define shortlist, cross-rate screen, five valid pairs, worst-half p99, tie handling, and Kafka same-option comparisons. |
| implementation_readiness-1-4 | Implementation Readiness, Major | Lines 18–49, 101, 289–297 reused one output and lacked exact control provenance. `-NoBuild` records the execution checkout separately. | Applied. Use fresh variant directories, source commit, diff and source inputs, and full output hashes. Define the EF and FIFO control edits explicitly. |
| implementation_readiness-1-5 · codebase_details-1-6 | Both, Major | Lines 73–80 did not provide a fixture for same-order events, reversed overlap and same-ID replay. The bulk endpoint creates different orders. | Applied. Link the successfully executed Shipping probe and exact command, describe its assertions and preserve a separate broker settlement check. |
| implementation_readiness-1-6 · codebase_details-1-4 | Both, Major | Lines 155–170 claimed stored-size evidence without a capture point. The E2E harness removes its database. | Applied. Link runnable SQL-contract tests for both cutoff branches and document the separate fixture capture with pre/post per-ID sizes and outcomes. Fixture-specific storage claims remain conditional on that separate extension. |
| implementation_readiness-1-7 · codebase_details-1-7 | Both, Major | Lines 51–67 and 125 permitted interrupted artifacts to be overwritten and referenced pair CSVs for lanes that do not emit them. Lines 217–219 implied partition counts existed in clean JSON. | Applied. Reserve separate attempt directories and write before launch and on exit. Specify evidence files by lane and require sampled Kafka trace companions for partition evidence. |
| implementation_readiness-1-8 · codebase_details-1-8 | Both, Major | Lines 299–307 were ambiguous as a staging allowlist and called a new tracing source a modified file. | Applied. Mark the section as inventory pending integration review and name the production tracing dependency paths. |
| implementation_readiness-1-9 | Implementation Readiness, Nit | Lines 248–281 lacked an exact control selector and saved database settings and clock bounds. | Applied. Bind to a successful manifest case and binary hash, persist settings, clock comparison, and gap analysis. Document admitted rows and clock meanings. |

Resolution applied to the runbook. No commit was made. A subsequent fresh review determines whether these changes settle each finding.

## Round 2

Both reviewers completed. The reviewed revision was 416 lines. The round was not clean.

| Finding | Reviewer and severity | Original scope and rationale | Resolution |
| --- | --- | --- | --- |
| codebase_details-2-1 · implementation_readiness-2-4 | Codebase Details, Blocker. Implementation Readiness, Major. | Lines 240–251 asked for no fallback. `OutboxBackgroundService` schedules poll wakes in every mode and dispatch telemetry does not record wake origin. | Applied. Require sampled slot activity for the arm and no watcher failure warnings. Describe fallback accurately. |
| implementation_readiness-2-1 · codebase_details-2-5 | Both, Major | Lines 160–162 and 282 lacked zero/one finalist and shared-rate dispositions and a Kafka ranking metric. | Applied. Specify the lower-rate grid, tie orders, valid paired and isolated outcomes, and exact Kafka confirmation cohort and pair criteria. |
| implementation_readiness-2-2 · codebase_details-2-2 | Both, Major | Lines 345–368 required only the application hash and blocked only the database override while reading stock service logs. | Applied. Check the full relative-path binary inventory, stock PostgreSQL and RabbitMQ, container identities and saved usable trace/report. |
| implementation_readiness-2-3 · codebase_details-2-6 | Both, Major | Lines 114–121 described a live duplicate check without actually replaying an ID. The scratch project references the original checkout. | Applied. Link the exact disposable-row replay, define SQL and queue checks, read the Shipping metric delta, and document the source prerequisite. |
| implementation_readiness-2-5 | Implementation Readiness, Major | Lines 253–275 described same-event confirmation but always used the same `r1` filename, codec order and rate. | Applied. Separate screen from confirmation. Use stable fixture hash, common-rate selection, explicit duration, alternating order and fresh stems. |
| implementation_readiness-2-6 | Implementation Readiness, Major | Lines 282 and 311–313 left Kafka same-rate selection and producer-shape confirmation open. | Applied with the RabbitMQ/Kafka selection item above. |
| implementation_readiness-2-7 | Implementation Readiness, Major | Lines 208–210 lacked exact direct commands for six 1 KiB timing cells. | Applied. Supply the direct layout/completion loop, keep fixture capture separate. |
| codebase_details-2-3 · implementation_readiness-2-8 | Codebase Details, Major. Implementation Readiness, Nit. | Lines 317–339 omitted failed producer commits and offered-rate comparability. E12 clears prior results under reused paths and needs a retention elapsed bound. | Applied. Add fresh output and timestamped logs, commit failures and achieved rate gates and uncontaminated WAL. |
| codebase_details-2-4 | Codebase Details, Major | Lines 398–406 appeared to promise cold/canceled allocations from a warmed counter runner. | Applied. Capture current counter CSV/log/status per case and specify the required separate diagnostics as follow-up. |

Parent verification also caught that PowerShell/.NET can leave an empty environment variable when given a null value. The scoped connection helper explicitly removes a variable that was absent before the call and restores populated values.

## Round 3

Both reviewers completed. The reviewed revision was 484 lines. The round was not clean.

| Finding | Reviewer and severity | Original scope and rationale | Resolution |
| --- | --- | --- | --- |
| implementation_readiness-3-1 · codebase_details-3-2 | Both, Major | Lines 164–166 skipped possible lower confirmation rates and the second finalist's independently screened ceiling. | Applied. Confirm each finalist in descending eligible rate order, with backoff and separate shared-rate latency confirmation. |
| implementation_readiness-3-2 | Implementation Readiness, Major | Line 146 specified the current EF source delta but omitted concrete workload and pairing. | Applied. Name a separate current-workload follow-up with tracked EF, fixed 750/s, caps 1 and 16, five events per operation, and five 60-second paired rounds per cap. |
| implementation_readiness-3-3 | Implementation Readiness, Major | Line 211 proposed a BatchPublish by parallelism interaction, but toggles produce independent matrix lanes. | Applied. Provide a direct four-arm interaction with all remaining settings fixed. |
| implementation_readiness-3-4 | Implementation Readiness, Major | Lines 234–273 used a fixed sampler duration and could not distinguish the untraced measurement UTC window from setup and drain. | Applied. Sample until the last companion and join each WAL traced companion's UTC window and database to observed active slots. Report companion evidence separately from timing. |
| implementation_readiness-3-5 · codebase_details-3-4 | Both, Major | Lines 64–107, 218–345 allowed inherited endpoint overrides in the direct DLL workflow and could bind mismatched Docker evidence. | Applied. Reject broker overrides, require and check the matching scoped PostgreSQL endpoint for custom arms, verify port mappings, and record effective endpoints and service identity. |
| codebase_details-3-1 | Codebase Details, Major | Lines 370, 377 allowed retention evidence with caught purge/sampler failures. | Applied. Require positive purge observations, no failures, and usable timeseries coverage before interpreting maintenance or uncontaminated WAL. |
| codebase_details-3-3 | Codebase Details, Major | Line 182 pointed to the pair CSV for a worst-half decision. It supplies aggregate entry p99 only. | Applied. Join it to `summary.csv` using stable lane, rate, round and arm keys. |
| codebase_details-3-5 | Codebase Details, Major | Lines 403–409 checked image and container identity but could miss a container restart. | Applied. Compare the container start timestamp too and require a fresh matching control after a restart. |
| codebase_details-3-6 | Codebase Details, Major | Line 467 proposed `--no-collect` as the primary mode despite carryover risk documented by the counter runner. | Applied. Use the default between-arm collection primary lane. Keep any no-collect sensitivity separate and matched. |

## Round 4

Both reviewers completed. The reviewed revision was 547 lines. The round was not clean.

| Finding | Reviewer and severity | Original scope and rationale | Resolution |
| --- | --- | --- | --- |
| codebase_details-4-1 | Codebase Details, Blocker | Lines 407–430 showed partitioned E12 previews as ready for execution. The dry preview bypasses options resolution. The 135-second partition horizon was compared with the library's default five-minute cleanup interval, requiring a 605-second horizon even though E12 manually purged every 10 seconds. | Applied benchmark fix in `benchmarks/Experiments/e12-split-layout/Program.cs`. Use the same `CleanupInterval` for validation and manual purge. Isolated runtime smoke evidence is tracked separately. |
| codebase_details-4-2 | Codebase Details, Major | Line 437 allowed a mixed-numerator WAL comparison. `wal_bytes_per_msg` can use WAL records or the LSN difference. | Applied. Require record coverage in both arms or explicitly recompute both from the LSN delta. |
| implementation_readiness-4-1 · codebase_details-4-3 | Both, Major | Lines 404–405 let the consumer workload silently inherit different codecs, body sizes, workers, poll widths and windows. | Applied. Pin direct common flags, cadence/partition topology, durations, rates, alternation and advancement gate. |
| implementation_readiness-4-2 | Implementation Readiness, Major | Lines 373–402 could leave a cross-client result with Confluent always scheduled first. | Applied. Add exact same-settings alternating cross-client pairs or leave client ranking exploratory. |
| implementation_readiness-4-3 · codebase_details-4-4 | Both, Major | Lines 293–332 launched logical arms before the second-terminal sampler and did not clearly identify a safe retry. The resource name identifies the database, not the generated slot. | Applied. Separate readiness, sampler startup, arms and teardown; use unique owned resources; match the database column to the report resource. |
| implementation_readiness-4-4 | Implementation Readiness, Major | Lines 443–472 correctly rejected restarted services but lacked a replacement control command. | Applied. Add one exact uninstrumented arm against current stock services before tracing. |
| codebase_details-4-5 | Codebase Details, Major | Lines 149–161 opened the Shipping probe's benchmark PostgreSQL without ensuring the stock port was ready. | Applied. Start and wait for the dedicated benchmark service before the saved probe. |
| codebase_details-4-6 | Codebase Details, Major | Lines 67–114 could associate direct loopback measurements with a remotely selected Docker Engine or a stopped container. | Applied. Check the local Docker context and running state before trusting service identities. |
| codebase_details-4-7 | Codebase Details, observation | Line 430 could be read as a measured-window `dead_lettered` count, though the ledger is after drain. | Applied. Label the count whole-cell and defer a rate until cohort evidence exists. |

## Round 5

Both reviewers completed. The reviewed revision was 652 lines. The round was not clean.

| Finding | Reviewer and severity | Original scope and rationale | Resolution |
| --- | --- | --- | --- |
| implementation_readiness-5-1 | Implementation Readiness, Major | Lines 64–140, 386–407, 443–460 and 464–495 did not distinguish a parsed durable result from process success or spell out replacement pairs. | Applied. The direct ledger validates the completed report, records a distinct `reconciled` status and separate `sustainableScreen` verdict, and preserves invalid attempts. Define fresh replacement-pair IDs and require five valid pairs. |
| implementation_readiness-5-2 | Implementation Readiness, Major | Lines 412–415 and 446–460 used same-rate fallback rather than a shared rate-and-variant point. | Applied. Match both axes and define the fallback and tie rules. |
| implementation_readiness-5-3 | Implementation Readiness, Major | Lines 37–59, 124–130 and 189–208 could omit untracked build inputs and identified direct variants by application hash only. | Applied. Document build-input scope and list the full untracked manifest. Require reconstructible isolated variants for repeatability. Record a complete relative-path inventory and invalidate changed artifacts. |
| implementation_readiness-5-4 | Implementation Readiness, Major | Lines 7–8, 64–140 and 537–539 lacked a shared reservation after a known timing collision. | Applied. Publish the reusable Windows lease, process preflight and timing contamination handling. Existing timed runs used process preflight and sequential scheduling. |
| implementation_readiness-5-5 | Implementation Readiness, Major | Lines 628–642 omitted the per-variant schedule; the review also asked whether `--time-only` suppresses allocation. | Applied an alternating two-build schedule with runnable output names. Contest the conditional allocation concern: `CounterRunner.cs` lines 18–19, 294–307 show `--time-only` disables hardware counters and process allocations are measured separately. |
| codebase_details-5-1 | Codebase Details, Major | Lines 375–383 could run codec broker timing against an inherited RabbitMQ endpoint or before the stock broker was ready. | Applied. Check the local engine, stock loopback binding, readiness and failed override. |
| codebase_details-5-2 | Codebase Details, Major | Lines 537–596 did not replace controls after dependency changes and could accept a trace with missing clock/log evidence. | Applied. Replace on artifact or service mismatch and validate settings, parse clocks at beginning and end, and check both Docker log commands. |
| codebase_details-5-3 | Codebase Details, Nit | Lines 386–404 needed to distinguish raw fixture bytes from its canonical text hash. | Applied. Explain both size gates and hash boundaries. |

Five-round cap reached with the fixes above applied. Continued fresh verification under the user's instruction to continue without stopping until ready. The convergence criterion is two consecutive clean rounds.

## Round 6

Both reviewers completed. The reviewed revision was 745 lines. The round was not clean.

| Finding | Reviewer and severity | Original scope and rationale | Resolution |
| --- | --- | --- | --- |
| codebase_details-6-1 | Codebase Details, Major | Direct stock services have no Compose health checks. Started and port-published does not give a ready database or broker. | Applied. Wait for PostgreSQL and bounded broker-specific readiness before direct benchmarking. |
| codebase_details-6-2 | Codebase Details, Major | Separately executing multi-stage blocks under a child-scope lease wrapper lost setup variables. | Applied. Acquire and release one file lease in the controller shell. Keep setup and arm state in that shell. |
| codebase_details-6-3 | Codebase Details, Major | Positive purge count without overlapping producer-commit samples cannot justify a maintenance insert p99. | Applied. Require positive sample counts and finite metrics and report both sample sizes. |
| implementation_readiness-6-1 | Implementation Readiness, Major | Tuning/Storage readiness left the matched baseline, prominence rule and rates ambiguous. | Applied. Use the confirmed Windows topology, explicit main-effect storage levels, fixed 1,500/s and challenged 3,000/s, and prespecified advancement criteria. |
| implementation_readiness-6-2 | Implementation Readiness, Major | Partial codec output could look complete when the Python process failed later. | Applied. Check native status and validate the run manifest, total records and five samples per cell. |
| implementation_readiness-6-3 | Implementation Readiness, Major | The same-event fixture could be changed or removed before the confirmation. | Applied. Archive it under the run root before screening and use that copy for all same-event arms. |
| implementation_readiness-6-4 | Implementation Readiness, Nit | The fallback left the second finalist ambiguous after a lone pass at the target rate. | Applied. Keep the 3,000/s passer and fill from the lowest worst-half p99 among eligible remaining 1,500/s configurations. |

Runtime follow-through: the exercised pause recipe produced a complete EventPipe trace, UTC bounds, 100 PostgreSQL samples and dispatcher batches. The earlier long gap did not recur. E12 required a second harness-only correction after the first real smoke. Screening exposed a PostgreSQL predicate-pushdown failure in the SingleTable expired-partition metric. The metric now materializes its attached bounds before testing expiration. A private rebuild and dedicated PostgreSQL rerun passed both `L1-U-P` and `S-U-P` with one observed purge each and complete ledger reconciliation. This was readiness smoke, not partition throughput evidence.

## Round 7 and compaction checkpoint

Both reviewers completed on the 787-line revision. The round was not clean. Both review findings and their follow-up edits are preserved here. The user then requested a compaction handoff and commits, so two consecutive clean rounds have not been established.

| Finding | Reviewer and severity | Original scope and rationale | Resolution |
| --- | --- | --- | --- |
| implementation_readiness-7-1 | Implementation Readiness, Major | E12 preview setup did not give equivalent Windows timed startup or bind the connection to the owned Docker instance. | Applied. The PowerShell setup uses a unique dedicated instance, verified port, health check, and explicit handling of setting mismatches. The two-layout smoke already passed independently in the corresponding setup. |
| implementation_readiness-7-2 · codebase_details-7-4 | Implementation Readiness, Major. Codebase Details, Nit. | The active-wait samples had to overlap the exact traced replay. The shown steps could be read as sampling an older directory. | Applied. Require the fresh traced replay, a first sample before launch, exact same-attempt evidence, and explicit UTC alignment. The executed replay collected 100 matching PostgreSQL samples. |
| implementation_readiness-7-3 | Implementation Readiness, Nit | The per-client Kafka control/candidate confirmation did not name exactly how many variants to retain or at which shared passing rate. | Applied. Retain one per client using the highest shared passing rate, then worst-half p99 and deterministic ties. |
| codebase_details-7-1 | Codebase Details, Major | A settled primary Shipping queue alone can also reflect an error or skipped route. The single-row reset had to use an exact ID from the selected bulk response. | Applied. Require no new fault/skip queues or correlated consumer errors and select the exact order/message pair. The earlier synthetic Shipping probe is reported separately. |
| codebase_details-7-2 | Codebase Details, Nit | The WAL slot observation needed to account for Docker PostgreSQL versus host UTC. | Applied. Bracket remote clock samples and match the database name. The sampler emits a heartbeat when no slot exists yet. |
| codebase_details-7-3 | Codebase Details, Nit | No post-commit handler entries could make burst drain rate undefined. | Applied. Report no observed post-producer drain and leave its rate unavailable. |

Status: review paused at the compaction/commit checkpoint. Runtime validation is complete for the scoped local arms. A new review round must re-resolve the latest full file before testing for convergence.
