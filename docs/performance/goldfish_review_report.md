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

## Round 8

Both reviewers completed on the 823-line revision. The round was not clean. The fixes below address the runbook. No benchmark or test was started.

| Finding | Reviewer and severity | Original scope and rationale | Resolution |
| --- | --- | --- | --- |
| codebase_details-8-1 · implementation_readiness-8-1 | Codebase Details, Blocker. Implementation Readiness, Major. | Lines 85, 128–188 and 244 could lose an attempt before Docker readiness or binary inventory finished. | Applied. Reserve and record the attempt before preflight. Record readiness, endpoint and inventory failures on the existing attempt and preserve the original pair. |
| codebase_details-8-2 | Codebase Details, Blocker | Line 671 described E12 as shipped retention, although E12 substitutes its own timer, cadence and retention. | Applied. State the actual 30/10-second purge cadence and 60/300-second retention values, and identify the library retention implementation separately from E12's policy. |
| codebase_details-8-3 | Codebase Details, Major | Lines 629–669 allowed a timed invocation to reuse the preview label without validating the selected server. | Applied. Require the exact container ID, configured pinned image and mapped loopback port before either timed command. The preview has its own mode and label. |
| codebase_details-8-4 | Codebase Details, Major | Lines 274–291 relied on a manual historical EF hash check. | Applied. The loop checks both application and EF provider hashes, file counts and the relative-path inventory outside the EF provider before timing. |
| implementation_readiness-8-2 | Implementation Readiness, Major | Lines 248–269, 364 and 674 could build into outputs shared with another session. | Applied. Use the private variant and an isolated artifacts path for correctness commands. Label the original Shipping probe as workstation-local evidence and have a fresh reproduction reference the private variant. |
| implementation_readiness-8-3 | Implementation Readiness, Major | Lines 272 and 295 borrowed Shipping smoke fragments from different cohorts. | Applied. Capture one bulk response, save SQL and RabbitMQ baseline evidence, resolve one exact message ID, and wait for its replay outcome before checking shipment, marker, queue and counter evidence. |
| implementation_readiness-8-4 | Implementation Readiness, Major | Lines 293–294 did not give the current-source EF build pairing or invocation. | Applied. Specify the exact control patch, private binaries, hold cap fixed within each pair, and alternate builds across five rounds. |
| implementation_readiness-8-5 · codebase_details-8-5 | Implementation Readiness, Major. Codebase Details, Nit. | Lines 329–359 lacked the selected-contrast confirmation schedule and the two CSVs name their join columns differently. | Applied. Define the 1,500/s confirmation and 3,000/s challenge, both mate keys, and exact CSV joins. |
| implementation_readiness-8-6 | Implementation Readiness, Major | Lines 535–579 lacked a stable last tie-break and direct fallback and confirmation commands. | Applied. Use variant order as the final tie and one shared arm command for the 750/s fallback and alternating pair schedules. |
| implementation_readiness-8-7 | Implementation Readiness, Major if used for staging | Lines 815–823 were an inventory without exact staging boundaries. | Applied. Point to the three existing commits for exact scope and record that the completed integration supersedes this checklist. |
| implementation_readiness-8-8 | Implementation Readiness, Nit | Lines 504–528 rebaselined the archived fixture hash on each invocation. | Applied. Save the original on first copy and check it on subsequent invocations, including confirmation. |

Static validation parsed all 31 PowerShell examples. The next fresh round must review the revised document before either clean round counts toward convergence.

## Round 9

Both reviewers read the 987-line revision and the full shared reading list. The round was not clean.

| Finding | Reviewer and severity | Original scope and rationale | Resolution |
| --- | --- | --- | --- |
| codebase_details-9-1 | Codebase Details, Blocker | Lines 595–628 relied on the local codec edits for `--json-bytes`. The committed Python driver and DLL at `96b6d60` only support `--chars`. | Applied. Bind the component executable and Python driver to the same clean published `f6ce56e` revision and retain the binary inventory. Keep the current-branch E2E pair separate. |
| implementation_readiness-9-1 · codebase_details-9-2 | Both, Major | Lines 292–338 ran the replay reset before the operator could save the baseline. A fresh process can lack the duplicate counter key. | Applied. Separate the preparation and reset commands, require saved baseline evidence, and define the missing key as zero for that fresh process. |
| implementation_readiness-9-2 · codebase_details-9-3 | Both, Major | Lines 462–485 scheduled both storage and tuning despite instructing the operator to select one. | Applied. Validate the selected kind and run only its block. |
| implementation_readiness-9-3 | Implementation Readiness, Major | Lines 375–398 left the source selection and runner path implicit. The runbook's original baseline lacked the savepoint patch. | Applied. Pin both variants to `96b6d60`, require an absolute runner path and verified single-method control delta. |
| implementation_readiness-9-4 | Implementation Readiness, Major for cross-environment comparisons | Lines 531–553 did not distinguish stock PostgreSQL and the logical fixture's effective settings. | Applied. Compare wake modes within the same logical fixture and explicitly scope the stock results to their own server configuration. |
| codebase_details-9-4 | Codebase Details, Major | Lines 734–751 varied Kafka cadence 0 and 1 with a one-record poll, in which both commit every record. | Applied. Treat those cells as an A/A offset-frequency control. |
| codebase_details-9-5 | Codebase Details, Major | Lines 773 and 848 described E12 p99 without accounting for late receipts excluded after the pre-settlement snapshot. | Applied. Label the metric as pre-settlement observed receipts and require complete measured-cohort coverage for a whole-cohort claim. |

Static validation parsed all 32 PowerShell examples on the revised document. The paired run schedules remain unexecuted.

## Round 10

Both reviewers read the full 1,015-line revision and the shared reading list. The round was not clean.

| Finding | Reviewer and severity | Original scope and rationale | Resolution |
| --- | --- | --- | --- |
| codebase_details-10-1 · implementation_readiness-10-1 | Codebase Details, Blocker. Implementation Readiness, Major. | Line 801 implied a measurement-end receipt cutoff. E12 filters commit timestamps to the window and reads the live receipt ledger during early settlement, excluding receipts that arrive after that read. | Applied. Describe the observed subset, including possible post-window receipts. A complete-cohort comparison requires evidence not emitted by E12's standard artifacts. |
| codebase_details-10-2 | Codebase Details, secondary clarification | Line 876 divided server WAL sampled across bracketing LSN reads by commits inside the measurement window. | Applied. Label the per-event measure approximate and retain matched numerator and foreign-activity requirements. |

The readiness reviewer verified the corrected E12 language against the implementation. All 32 PowerShell examples passed syntax parsing. The timing recipes themselves remain unexecuted.

## Round 11 and compaction checkpoint

Both reviewers completed the 1,015-line revision and the full shared reading list. The round was not clean. The user requested a compaction handoff. The findings below are recorded for resolution after that checkpoint.

| Finding | Reviewer and severity | Original scope and rationale | Proposed repair |
| --- | --- | --- | --- |
| codebase_details-11-1 | Codebase Details, Major | Lines 55–83 and 198–235 capture a build inventory and detect within-arm changes, but never compare each arm with the build inventory. The matrix runner hashes once before executing multiple arms. | Canonicalize inventories by relative path and SHA-256. Match every direct arm to its variant's build manifest. Verify the matrix binary inventory for each arm or require an isolated immutable artifact and record matching before/after hashes for each paired invocation. A mismatch invalidates the pair. |
| implementation_readiness-11-1 | Implementation Readiness, Major | Lines 659–689 and 747–759 permit a fully reconciled pace failure to count as a valid Kafka or codec pair, without ruling out a confirmed matched-load p99 ranking. | Require both arms to pass the pace screen in each of five valid confirmation pairs before making that ranking. Record misses and their admitted-cohort latency without promoting them to confirmed same-load comparisons. |
| implementation_readiness-11-2 | Implementation Readiness, Major for isolated partition attribution | Lines 869–876 disclose a 30-second purge cadence for plain tables versus 10 seconds for partitioned tables. The proposed outcomes can still be read as isolated partition effects. | State that these metrics compare layout and retention policy together. Reserve an isolated partition effect for a matched-cadence comparison. |
| implementation_readiness-11-3 | Implementation Readiness, Nit | Lines 895–899 and 959–975 tell a different terminal to sample the fresh trace attempt before launch, but leave the path and directory creation to the later block. | Allocate and share the same absolute attempt directory in the controller before either process starts. Require the first timestamped PostgreSQL sample before launching the trace. |
| codebase_details-11-2 | Codebase Details, scope-limited readiness | Line 801 correctly limits p99 to the observed receipt subset. A complete cohort needs per-ID event times beyond the aggregate E12 artifacts. | Keep the current subset boundary and defer the complete-cohort comparison until the additional capture exists. |

Two successive clean rounds have yet to be established. Resume with these pending findings, re-resolve the latest full file, and use fresh reviewers. [Compaction handoff](SESSION-SUMMARY-2026-12-04-merge-review.md)

### Round 11 resolutions (2026-12-06)

| Finding | Resolution |
| --- | --- |
| codebase_details-11-1 | Applied. The build step writes a canonical `build-inventory.csv` (relative path and SHA-256) next to each snapshot and marks the snapshot read-only. `Invoke-PinnedArm` compares each arm's starting inventory with it and marks a mismatch `invalid-artifact`; only the retained EF binaries skip this with `-Historical`, because they carry their own fixed inventory check. After every matrix series, `Assert-MatrixInventories` compares each invocation's `manifest.json` inventory with the build inventory, and `Assert-BuildInventory` checks the snapshot afterwards. |
| implementation_readiness-11-1 | Applied. A confirmed same-load p99 ranking (codec, Kafka setting, Kafka client) needs both arms to pass the pace screen in each of the five valid pairs. A pace miss stays a valid pace result with its admitted-cohort latency recorded, and the ranking steps down a rate or stays open. |
| implementation_readiness-11-2 | Applied. Plain-versus-partitioned E12 results are reported as layout and retention policy together; the cadence is hard-coded in the harness, so an isolated partition effect needs a code change. |
| implementation_readiness-11-3 | Applied. The controller allocates the attempt directory, publishes its absolute path in `current-pause-attempt.txt`, and waits for the first timestamped sample before the traced block runs. |
| codebase_details-11-2 | No change. The observed-subset boundary stays; the complete-cohort comparison waits for extra capture. |

All 34 PowerShell fences parse. Round 12 starts with fresh reviewers against the 1,081-line revision.

## Round 12

Fresh reviewers read the 1,081-line revision and the shared reading list. Both confirmed the round-11 fixes against `run-matrix.ps1` and the E12 source. The round was not clean.

| Finding | Reviewer and severity | Problem | Resolution |
| --- | --- | --- | --- |
| codebase_details-12-1 · implementation_readiness-12-1 | Both, Major | `-PlanOnly` and early-preflight manifests have `binary = $null` and sit under the same fixed output roots as timed runs, so `Assert-MatrixInventories` would invalidate valid evidence. | Applied. Plan-only manifests are skipped; a timed manifest without `binary` is reported as `failed-preflight`, not an artifact mismatch. |
| codebase_details-12-2 · implementation_readiness-12-2 | Both, Major / Minor | The current-source EF block puts two builds under one `$efRoot`. | Applied. The block checks each variant's directories against its own build, and the general rule requires one build per checked root. |
| codebase_details-12-3 | Codebase Details, Major | `run-matrix.ps1` throws when an arm fails to reconcile; inside a loop this stops the mate and later rounds. The replacement-control `$LASTEXITCODE` check was dead. | Applied. `Invoke-MatrixLogged` records a failed invocation in `failed-matrix-invocations.csv` and continues; the EF and storage/tuning loops use it. The dead check is removed. |
| implementation_readiness-12-3 | Implementation Readiness, Minor | The per-arm inventory rule did not cover E12, the codec driver or the FIFO micro builds. | Applied. The rule is scoped to E2E harness arms; the other binaries are re-hashed after their series against the inventory saved at build. |
| implementation_readiness-12-4 | Implementation Readiness, Nit | "Proves it was not changed between arms" overclaims. | Applied. It now says the checks detect a persistent change; a change undone between arms is not observable. |
| codebase_details-12-4 | Codebase Details, Nit | The pause diagnostic hand-rolled its inventory check without comparing path sets. | Applied. It uses `Get-PinnedArmInventory` and `Compare-Object -Property path,sha256`. |

All 35 PowerShell fences parse. The new helpers were exercised on a temporary directory: plan-only and preflight manifests are skipped, a matching run passes, a changed file is detected, and a failed invocation is logged while the loop continues. Round 13 starts with fresh reviewers against the 1,112-line revision.

## Round 13

Fresh reviewers read the 1,112-line revision. Both confirmed the round-12 fixes against `run-matrix.ps1`, including `Invoke-MatrixLogged` scoping and the plan-only skip. The round was not clean.

| Finding | Reviewer and severity | Problem | Resolution |
| --- | --- | --- | --- |
| implementation_readiness-13-1 · codebase_details-13-1 | Both, Minor | The E12, codec and FIFO micro inventory rule existed only as prose: E12 had no build or inventory, codec and micro never re-checked, and micro captured its inventory after the lock check ran. | Applied. New `Assert-SavedInventory`; an E12 build step saves its inventory; micro captures before the first run; the codec, E12 and micro blocks end with the check. |
| implementation_readiness-13-2 · codebase_details-13-2 | Both, Nit / Minor | Only the EF block ran the inventory checks after a matrix series. | Applied. New `Assert-SeriesInventory <root>` for the `$base` build; every screen block, the follow-up loop and the replacement control end with it. |
| codebase_details-13-3 | Codebase Details, possible Minor | The manifest's `startedAt` went through a JSON date round trip and could differ from Docker's nine-digit text by a tick. | Applied. The pause diagnostic compares the live text with the raw `StartedAt` in the control's `docker-<service>.json`. |
| codebase_details-13-4 | Codebase Details, Nit | The replacement pause control is a timed call without `-PlanOnly`. | Applied. Labelled execution-only. |

All 35 PowerShell fences parse. Round 14 starts with fresh reviewers against the 1,154-line revision.

## Round 14

Fresh reviewers read the 1,154-line revision. Both confirmed the round-13 fixes against the code (E12 build output, saved inventories, raw `StartedAt`). The round was not clean; every finding was Minor or Nit.

| Finding | Reviewer and severity | Problem | Resolution |
| --- | --- | --- | --- |
| implementation_readiness-14-1 | Implementation Readiness, Minor | The screen blocks called the matrix directly, so a failed arm's throw skipped the next invocation and the closing inventory check. | Applied. All seven screen invocations run through `Invoke-MatrixLogged`. |
| codebase_details-14-1 | Codebase Details, Minor | `Assert-MatrixInventories` passed silently on a root holding only previews or failed preflights; the preview-only `05-wakeup` was in a post-execution check. | Applied. The check throws when no executed invocation was compared; `05-wakeup` is dropped from the post-execution check. |
| implementation_readiness-14-2 | Implementation Readiness, Minor | The E12 build named no revision and had no clean-checkout guard. | Applied. Pinned to `96b6d60` with the same `rev-parse`/`status --porcelain` guard as the codec block. E12 sources are unchanged between `96b6d60` and the working tree. |
| implementation_readiness-14-3 · codebase_details-14-2 | Both, Nit | The micro inventory is captured before the first run, not at build. | Applied. The text says so and asks to keep the build output untouched until the capture. |

All 35 PowerShell fences parse. Round 15 starts with fresh reviewers against the 1,175-line revision.

## Round 15

Fresh reviewers read the 1,175-line revision. Both confirmed the round-14 fixes (`Invoke-MatrixLogged` scoping and the seven wrapped invocations, the E12 pin and guard, the micro wording). Both raised the same regression that the round-14 zero-compared throw introduced. No Blocker or Major.

| Finding | Reviewer and severity | Problem | Resolution |
| --- | --- | --- | --- |
| implementation_readiness-15-1 · codebase_details-15-1 | Both, Minor | One failed-preflight root stopped the closing check, so later roots and the snapshot went unchecked. | Applied. `Test-MatrixInventories` returns a status per manifest without throwing. `Assert-SeriesInventory` takes several roots, warns about each `failed-preflight`, always checks the snapshot, and throws once at the end for any `invalid-artifact`, a changed snapshot, or no executed invocation. The EF block checks both variants and then throws once. |
| implementation_readiness-15-2 · codebase_details-15-1 | Both, Minor | The closing checks threw on preview-only roots, although the runbook says to keep `-PlanOnly` during preparation. | Applied. A setup flag `$executing = $false` guards every closing check; the operator sets it to `$true` together with removing `-PlanOnly`. The "skipped" wording is corrected. |

All 35 PowerShell fences parse. The new check was exercised on a temporary directory: a failed preflight in one root still checks the next root, a preview-only series fails, and a mismatched run fails with its path. Two consecutive clean rounds are not yet established; the findings of rounds 13 to 15 were Minor or Nit and mostly concerned the inventory guard added in round 11.
