# Goldfish review, round 4: the Stage 1 plan (2026-12-08)

**Target:** [`protopromise-stage1-plan-2026-12-07.md`](protopromise-stage1-plan-2026-12-07.md) (full file, 485 lines, with the
round 3 fixes applied and not yet committed)

**Reviewers:** `implementation_readiness`, `codebase_details` (both implementation-readiness standard), `design_critic`
(feature-spec standard), `zoom_out` (zoom-out standard). All four completed, each in a fresh context, on Opus 5.5.

The round 3 fixes held: every command, flag, JSON path, row name and member checked out against the code on
`perf/protopromise-stage1`, including the uncommitted `micro.py` and test edits. No Blocker.

The round is not clean, with eight Majors. They are smaller than round 3's: each one is a gate outcome with no decision,
or a file or document the plan does not account for. Duplicates are merged below.

## Major

| # | Raised by | Plan lines | Discrepancy | Decision |
| --- | --- | --- | --- | --- |
| 1 | zoom_out, design_critic | 349-351, 373-374 | One candidate run failing `sustainableScreen` where its baseline passes blocks adoption, at a rate chosen at the screen's edge. With a 15-20% chance per run, one failure in five is about 67% likely for a no-effect candidate. This brings back the asymmetry round 3 removed | PROPOSE FIX: the screen regresses when at least 2 of 5 candidate runs fail where their paired baselines pass |
| 2 | design_critic, implementation_readiness (Nit) | 349-351, 374 | The step-down has no procedure. It does not say whether the A/A runs count, what happens to earlier runs, whether the rate is per transport, or where it stops. With no sustained rate there is no verdict | PROPOSE FIX: per transport; the A/A runs count as baseline runs. On any baseline failure, discard every run at that rate and restart the A/A pair and the five pairs at 500 less. Floor 1,500 messages/s; below it the time verdict is inconclusive and the transport falls back |
| 3 | design_critic, implementation_readiness (Nit) | 233-234, 359-370, 409 | "Improves" means "noise plus margin", but rule 1 means max(50, noise). No adopt rule reads "improves", so the margins the owner writes feed nothing | PROPOSE FIX: rule 1 is the only improvement test: the median saving is at least 50 B/message and above the noise, with all five positive. Rules 2 and 3 are regression tests only. `stage1-gates.md` records the 50 B threshold, the budget, the rate step and the floor |
| 4 | design_critic | 47, 376-378, 423 | Sections 1 and 6 start the Dekaf waiter only when "Dekaf alone fails". Section 3 starts it on any Dekaf failure, including a rule-2-only failure | PROPOSE FIX: one statement in section 3, referenced from sections 1 and 6. If Dekaf fails rule 1 or 3, the waiter is measured as a separate candidate after Stage 1, whatever the other transports do. A rule-2-only Dekaf failure falls back with no waiter |
| 5 | zoom_out | 376-378, 419 | If no transport is adopted, the builder, box, pool, notice and friend assembly would ship unused | PROPOSE FIX: "If no transport is adopted, do not merge `perf/protopromise-stage1`; record the verdicts on `main`" |
| 6 | implementation_readiness, codebase_details (Nit) | 331-341, 371-374 | A run that crashes or times out writes only `.incomplete.json`, and no rule covers it. The 180 s default `--run-timeout-seconds` overrides `--drain-timeout-seconds 1800` (`Program.cs:72`, `Settings.cs:150`) | PROPOSE FIX: a candidate run without a report, whose paired baseline completed, fails the screen and rule 2; a baseline run without a report is rerun. Add `--run-timeout-seconds 1800` |
| 7 | codebase_details | 405 | The file table leaves out `benchmarks/Outbox.Micro/test_micro.py`, which the implementation modifies | PROPOSE FIX: add the row |
| 8 | codebase_details | 274-278, 298, 315, 409-418 | The guide's "Stage 1 measure the shipped-path pairs" section (`protopromise-benchmarks-guide.md:104-132`) still treats the micro runs as a gate and names a `PooledBox` arm that does not exist | PROPOSE FIX: replace that guide section with a pointer to plan section 3. The plan says it replaces it, and that the guide supplies only the linked commands |

## Nits

| Finding | Raised by | Decision |
| --- | --- | --- |
| The gen2 sentence contradicts itself ("warm-up plus window", then the window only), and a gen2 collection is the wrong indicator: boxes reach gen2 by surviving gen1 | zoom_out, design_critic, implementation_readiness | PROPOSE FIX: the risk counts as exercised when candidate runs show `report.gc.gen1` ≥ 1; delete the warm-up clause; the risk row follows |
| The wide run is mandatory but feeds no decision | zoom_out | PROPOSE FIX: move it to "on demand": when a transport fails rule 2, or before any change to the cap or the lock |
| The baseline build is not a named artifact | implementation_readiness | PROPOSE FIX: branch `perf/protopromise-stage1-baseline`, one commit reverting the three attributes, in a sibling worktree outside the repository folder; both SHAs go in `stage1-gates.md` |
| The optional NATS `--batch-publish 1` pair's role is undefined | implementation_readiness | PROPOSE FIX: if run, it is a full comparison, and rules 2 and 3 must hold for it too |

## Contested or escalated

None.

## Next

Round 5 is the cap. If round 5 is not clean either, the owner decides: accept the plan with its open findings, continue
past the cap, or return the plan to drafting. Two consecutive clean rounds are no longer possible within the cap.
