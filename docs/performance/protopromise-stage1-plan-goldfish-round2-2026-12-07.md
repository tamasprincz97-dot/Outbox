# Goldfish review, round 2: the Stage 1 plan (2026-12-07)

**Target:** [`protopromise-stage1-plan-2026-12-07.md`](protopromise-stage1-plan-2026-12-07.md) (full file, as of 4f08221)

**Reviewers:** `implementation_readiness`, `codebase_details` (both implementation-readiness standard), `design_critic`
(feature-spec standard), `zoom_out` (zoom-out standard). All four completed, each in a fresh context.

All four confirmed the builder design in section 2 against the v10 sources:

- the box rent and return order;
- `Capture` returning null or `Default`;
- `_box` assigned before the state machine is copied;
- `Run` and `RunInternal`;
- the `ThrowAsync` mirror;
- the `GetStatus` pre-check;
- the 32 B and 40 B wrapper paths;
- the burst arithmetic.

No Blocker. The round is not clean: the Majors are about whether the gates can decide. Duplicates are merged below. The
plan was revised in the same commit, and its section 7 maps each finding to its change.

## Major findings

| # | Raised by | Scope | Discrepancy | Decision |
| --- | --- | --- | --- | --- |
| 1 | all four | time gate, adopt rule 3 | `Outbox.EndToEnd` records no GC counts or pause time (`BenchmarkReport.cs:136` has only `serverGc`) | PROPOSE FIX: a `gc` section at the `boxPools` snapshot points |
| 2 | all four | totals, adopt rule 1 | Each publisher-lane row has 3 payloads × 2 batch sizes (`PublisherComparison.cs:149-150, 226-257`); no deciding cell. At `BatchSize` 1 the BCL slot hits | PROPOSE FIX: `BatchSize` 100 at 8,192 B decides; others diagnostic; exact env values |
| 3 | implementation_readiness, codebase_details, design_critic | adopt rules | A/A noise, pair count and aggregation, "sustained", and the run length are undefined | PROPOSE FIX: the full command, five pairs, the median rule with sign agreement, and `sustainableScreen` as the criterion |
| 4 | implementation_readiness, design_critic | baseline | The harness references `BoxPoolDiagnostics`, which `main` lacks | PROPOSE FIX: the baseline is the candidate commit with the three attributes reverted |
| 5 | design_critic | correctness tests | The BCL twin has no counters and recycles on any read, so differential assertions on counters cannot hold | PROPOSE FIX: split into differential and shared-pool-only lists |
| 6 | codebase_details, implementation_readiness (Nit), zoom_out (Nit) | tests | A compiler-generated key cannot be named, and a pool with no rents has no record | PROPOSE FIX: look up by `+<Method>d__`; a missing record counts as zeros |
| 7 | codebase_details, implementation_readiness (Nit), zoom_out (Nit), design_critic (Nit) | P07 | `DeliverySource` (`NewIdeaBenchmarks.cs`) has no async option; no `Task` body; a TCS per operation hides the absolute 40 B | PROPOSE FIX: add the flag and the file; add a `Task` twin; expectations as differences from a source-only arm |
| 8 | codebase_details | section 5 | The harness was named as a directory, and the snapshot points were not pinned | PROPOSE FIX: `Program.cs` and `BenchmarkReport.cs`, with the JSON shape |
| 9 | design_critic | starting state | The worktree already held the in-progress implementation | PROPOSE FIX: the existing files are the starting point. The implementation began in parallel with this round; recorded in section 5 |

## Nits

All were taken as PROPOSE FIX:

- The risk table's claim that only `Reap` consumes these methods is reworded to list every consumer.
- `MoveNext` must run on the field, not on a local copy.
- The runtime header goes on the adapted files only, and `ManualResetValueTaskSourceCore.cs` is dropped from the notice.
- The pack item uses `None Update`.
- The scope check names `LoggerExternalScopeProvider`.
- Targeted pragmas are allowed.
- This page supersedes the parent plan's sections 4 and 5 for Stage 1.
- The wide-concurrency run is an `Outbox.EndToEnd` run that reads `boxPools`.
- The member names for the `MoveNextAction` field, the pool constructor and the registration point are given.
- The new P01 and P04 arms get typed `ValueTask<int>[]` fields.
- The existing benchmark notice is the format to follow.

## Contested or escalated

None.

## Next

A third round on the revised text decides whether the plan has converged. Two consecutive clean rounds are needed, and
the cap is five rounds.
