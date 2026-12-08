# Goldfish review, round 5: the Stage 1 plan (2026-12-08)

**Target:** [`protopromise-stage1-plan-2026-12-07.md`](protopromise-stage1-plan-2026-12-07.md) (full file, 523 lines, with the
round 3 and round 4 fixes applied and not yet committed), and the guide's "Stage 1 measure the shipped-path pairs"
section

**Reviewers:** `implementation_readiness`, `codebase_details` (both implementation-readiness standard), `design_critic`
(feature-spec standard), `zoom_out` (zoom-out standard). All four completed, each in a fresh context, on Opus 5.5.

The design reviewer re-derived the box lifetime and concurrency against the v10 sources and found no defect, for the
third round running. Every command, flag, JSON path, link and anchor checked out against the code and the guide. No
Blocker.

The round is not clean, with five Majors. All five are edge cases in the run procedure: a run that drops, crashes or
fails to finish, and two values that are not fixed before the runs. This is round 5, the cap.

## Major

| # | Raised by | Plan lines | Discrepancy | Decision |
| --- | --- | --- | --- | --- |
| 1 | implementation_readiness, codebase_details | 387-388 | Rule 2 requires `rented` ≥ `--messages`. A paced run that drops a group before commit (`BenchmarkReport.cs:69`, `ProducerLoad.cs:105`) never publishes it, so one dropping candidate run fails rule 2 and the transport falls back. That overrides the 2-of-5 screen rule and misfiles a Dekaf time problem as "rule 2 only" | PROPOSE FIX: compare `rented` with `report.admittedMessages`; drops are judged by the screen alone |
| 2 | design_critic | 354-356, 387-396, 437-439 | A candidate run that crashes counts as failing rule 2. That points to pool retuning, leaves rule 3 incomputable for Dekaf, and lets the other transports adopt a builder that all three share | PROPOSE FIX: a candidate run with no report, whose paired baseline completed, is its own outcome. It stops adoption for every transport until the cause is found. Rule 3 is computed only over a complete set of five pairs |
| 3 | design_critic, implementation_readiness | 312-322, 354-356, 434 | Baseline reruns have no cap. Totals runs have no failure rule: the lane exits on an unconfirmed message or a timeout and leaves a partial `samples.json`, possibly with no row for the deciding cell | PROPOSE FIX: a run is complete when the process exits 0 and, for totals, `samples.json` has five rows for the deciding cell. An incomplete baseline or A/A run is rerun up to three attempts, after which the transport is inconclusive and falls back. An incomplete candidate totals run fails rule 1 |
| 4 | zoom_out, design_critic, implementation_readiness (Nit) | 239-241, 374-376, 430 | Whether NATS batch publishing is in scope is not fixed before the runs, so it can be decided after the per-message results are in. Inconclusive or crashed batch results have no rule | PROPOSE FIX: add "NATS batch publishing in scope: yes/no" to `stage1-gates.md`. If yes, an inconclusive or failed batch comparison makes NATS fall back, and rule 1 is judged in per-message mode only. If no, NATS adoption covers batch mode untested, with a row in the risk table |
| 5 | codebase_details, implementation_readiness (Nit) | 239-245, 412-431 | `stage1-gates.md` has no branch and no row in the file table. Committing it to `perf/protopromise-stage1` moves the candidate head after the baseline is cut, so the recorded SHA is stale | PROPOSE FIX: the gates file lives on the docs branch as `docs/performance/protopromise-stage1-gates-<date>.md`, outside the measured builds; add it to the table as created by the owner. Set `OUTBOX_BENCHMARK_SOURCE_COMMIT` so each report records its build |

## Nits

| Finding | Raised by | Decision |
| --- | --- | --- |
| A mixed outcome needs a commit reverting the attributes of the transports not adopted before merging | design_critic | PROPOSE FIX |
| The profile trigger reads rule 2 from a time run that the early stop skipped; the profile and the wide run feed no Stage 1 verdict | design_critic, zoom_out | PROPOSE FIX: move both to section 6 as inputs to the later work; keep their commands |
| The micro section restates about 25 lines of code that exists, for a Stage 2 decision | zoom_out | PROPOSE FIX: shrink to about three lines |
| No step starts the services | implementation_readiness | PROPOSE FIX: `docker compose -f benchmarks/compose.yml up -d --wait pg rabbit kafka nats` before step 2.2 |
| `gc.gen1` ≥ 1 does not say "any" or "all" runs | implementation_readiness | PROPOSE FIX: "at least one candidate run at the chosen rate" |
| The two implementation-review documents on the branch are not in the file table | codebase_details | PROPOSE FIX: say review documents are outside the implementation allowlist |

## Contested or escalated

None.

## Loop status

The cap is reached. Rounds 3, 4 and 5 were all not clean, so the loop has not converged. The trend:

| Round | Blocker | Major | Where |
| --- | --- | --- | --- |
| 3 | 1 | 9 | Gate commands and verdict rules unusable |
| 4 | 0 | 8 | Gate outcomes with no decision |
| 5 | 0 | 5 | Run failures and pre-registration edge cases |

The design in section 2 has drawn no finding in three rounds. The owner decides whether to accept the plan with the
round 5 fixes applied, to continue past the cap, or to return it to drafting.

## Owner decision (2026-12-08)

Accepted at the cap. The owner chose to apply all eleven round 5 fixes and accept the plan without a sixth round.
All five Majors and six Nits are applied in `protopromise-stage1-plan-2026-12-07.md`, and section 7 maps each one to
where it landed. The fixes were not re-reviewed. The review loop is closed after 5 rounds (accepted at cap).
