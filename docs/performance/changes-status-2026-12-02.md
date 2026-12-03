# Status of the 2026-12-02 review rows

Where every high and medium row of the two reviews of 2026-12-02 stands after the work packages of that evening:
[results-review-2026-12-02.md](results-review-2026-12-02.md) (rows R1 to R33 = section 2, rows 1 to 33) and
[open-changes-2026-12-02.md](open-changes-2026-12-02.md) (rows S1 to S18 = section 2, rows 1 to 18). Low rows (R34 to
R53, S19 to S44) are not listed. Every package started from `1f58651`; package branches are not pushed and not yet
merged, so a sha below names a commit on its package branch. Plan ids are those of
[measurement-plan-2026-12-02.md](measurement-plan-2026-12-02.md); release-note entries are in
[release-notes.md](release-notes.md), section "Unreleased". Nothing was benchmarked: the shared VM proves only that a
harness starts.

Packages: WP1 ProtoPromise docs (`wp1-docs-protopromise`), WP2 gates and comparisons (`wp2-benchmark-harnesses`), WP3
experiments (`wp3-experiment-harnesses`), WP4 micro (`wp4-micro-benchmarks`), WP5 codecs (`wp5-codec-harness`), WP6 docs
(`wp6-docs`), WP7 library A (`wp7-library-checks`), WP8 library B (`wp8-inbox-tests`), WP9 packaging (`wp9-packaging`),
WP10 samples (`wp10-samples`), INT this integration (release notes, plan, this page).

## Review rows

| Row | Change | Priority | Status |
|---|---|---|---|
| R1 | P06 unit error (per queue of 16, not per send) | high | Done in WP1/`2846eaa` (results page, chart page, handover, guide). D1's release note restated per acquire in INT. The private chart page still needs republishing from the updated `.html`. |
| R2 | D1 in flight: K3 references, release-note figures, P06/N26 contradiction | high | Done: docs in WP1/`2846eaa`; N26 header and `micro.py` reason in WP4/`405e5b8`, `c9f636d`; K3 entries marked "superseded by D1, 2026-12-02" and the D1 note rewritten (N26 `Hold=Yield` quoted, K3's reversal named) in INT. N26 stays "informational". D1 option D on the chart page now matches the results page, and N26 `Hold=Yield` reads about 6% slower at 4 tasks, no difference shown at 8 (results page and chart page): done 2026-12-02 (follow-up). |
| R3 | Bring origin/main (v0.1.0, `74965ed`) into the branch | high | Already done before the packages: merge `afca613`; `74965ed` and `7eca285` are ancestors of `1f58651`. |
| R4 | Mark 0.1.0 released, open Unreleased | high | Done in INT: `git ls-remote --tags origin` shows `v0.1.0` at `7eca285`; retitled "# 0.1.0 (2026-12-02)", and "# Unreleased" holds every entry after `7eca285`. |
| R5 | Princz-delete gate arm for O3-complete | high | Done in WP2/`260dc5f` (required `Princz-delete` checks; MarkProcessed checks supporting; 8 KiB DeleteInline-vs-DeleteMessage supporting check). Run: plan A1 step 6. |
| R6 | B9 stall arm: `--stall batch`, `--publish-timeout`, `--concurrent-batches`, counts | high | Done in WP3/`b40de34`, fixed in `eca1fe2` (`stalledShare`) and `f12744c` (CS8602). Run: plan B9. |
| R7 | Results §5 (D3, D4, D6, D7, D8) after the D6 answer | medium | Done in WP1/`2846eaa`. D4's text names option B as the only candidate (D not tried), as its table does: done 2026-12-02 (follow-up). |
| R8 | Linux uncontended 0.69 is vm3 | medium | Done in WP1/`2846eaa`. |
| R9 | D4 groundwork: props conflict, flowing switch, A/A floor, D9 scope | medium | Done in WP2/`c8582a7` (order guard, README floor and D9 scope). Props part skipped: already resolved at `1f58651` (`Directory.Packages.props`:62). Run: plan B16. |
| R10 | End-to-end row with the shipped defaults (`PrinczDispatcher-p16-delete`) | medium | Done in WP2/`c8582a7`; required O3-endtoend row in `260dc5f`. |
| R11 | Storage-lane payload sizes from a variable | medium | Done in WP2/`c8582a7` (`OUTBOX_COMPARISON_STORAGE_PAYLOADS`). Run: plan A1 step 4. |
| R12 | E4 library-store arms | medium | Done in WP3/`b0a260f` (`lib-mark`, `lib-delete`, `lib-inline`). Run: plan A1 step 5. |
| R13 | E5 `--completion` | medium | Done in WP3/`b0a260f` (also E2, E3; the stall arm in `b40de34`). Run: plan B11. `remaining-runs.sh e5pin` runs both completion modes and both claims (eight sets): done 2026-12-02 (follow-up). |
| R14 | E5 three-arm autovacuum run | medium | Plan entry A10. |
| R15 | N09 alternating arms | medium | Done in WP4/`405e5b8` (`ControlAlternating`, `ThreadSlotAlternating`), `micro.py` pairing in `c9f636d`. Run: plan B14. `counters.py` does not know the second control (follow-up). |
| R16 | B10 micro class, named N27 | medium | Done in WP4/`405e5b8`, `c9f636d`; plan renamed in INT (B10). |
| R17 | BatchPublish "stall duplicates not measured" | medium | Done in WP6/`ac89b81` (XML, options.md); release-notes.md:384 corrected in place in INT. |
| R18 | Six citations of the deleted benchmark rules file | medium | Done in WP6/`ac89b81` (five citations to the new `benchmark-rules.md`); the plan's citation and CI row in INT. |
| R19 | Mark session-handoff-2026-12-02.md superseded | medium | Done in WP6/`ed95b57`. |
| R20 | Plan: "no file under benchmarks/ differs" is false | medium | Done in INT (plan conventions, dated correction: 36 files, 1,051+/62- to `1f58651`). |
| R21 | Missing guides and broken links | medium | Partly done: unmeasured-items-benchmark-guide.md brought over in WP6/`ed95b57`; the plan's B12 link replaced in INT; the release note at :227 says the Windows guide is on the owner's desktop only. Skipped: remaining-runs-windows-guide.md and desktop-host.ps1 are in no ref; owner decision (open-changes O7). `remaining-runs.sh` now points to the measurement plan (sections 4 and 2.1) and the unmeasured-items guide instead of the Windows guide: done 2026-12-02 (follow-up). |
| R22 | Record the MessagePack default change (LZ4 to plain) | medium | Done in INT, under 0.1.0 as "Changed (default) since 1.2.0-preview.1, recorded 2026-12-02" (the change shipped in 0.1.0; `a35dedb` had `useLz4 = true`, `21d0b89` false). Text from WP5, with the repeated-text counter-evidence added. |
| R23 | CodecComparison arms measure what their names say | medium | Done in WP5/`acc11f6`. Run: plan B20. |
| R24 | options.md "Direct RabbitMQ binary default" | medium | Done in WP6/`ac89b81`. |
| R25 | Dated status paragraphs on the 2026-11-04/05 pages | medium | Done in WP6/`8a41bd3`. |
| R26 | Prune remaining-ideas.md | medium | Done in WP6/`ed95b57`. |
| R27 | N26 production fast path (`Hold=Try`) | medium | Done in WP4/`405e5b8`; the D1 note says the try path is not measured (INT). Run: plan B15. |
| R28 | Allocation comparison on GitHub Actions | medium | Not done: needs the owner's sign-off on runner minutes (results O3, open-changes O4). |
| R29 | A2: name the 21.5k host, check the plateau first | medium | Plan entry A2 updated in INT (workstation premise, quiet-KVM 1.5x, plateau check first). Harness grid skipped until that check and D4 settle (WP2). |
| R30 | `micro.py` ITEMS statuses; README audit pointer | medium | Done in WP4/`c9f636d`. N22 set to "informational", not "applied" (its arms are not the pre-feature code). |
| R31 | Stall-duplicate docs: up to twice the parallelism | medium | Done in WP6/`ac89b81`. |
| R32 | ChurnFillFactorSql XML and fillfactor scope | medium | Done in WP6/`ac89b81`. |
| R33 | Row-lock 128 KiB with ConcurrentBatches above 1 | medium | Plan entry A12. |
| S1 | Exact sibling ranges and NuGet metadata for 0.1.1; ObjectPool pin | high | Done in WP9/`d1c4ccc`, `68f59b5` (exact `[0.1.1]`, shared metadata, README, snupkg, pack check, ObjectPool 10.0.0). License, LICENSE file and `RepositoryUrl`: owner decision. Authors kept as "Tamás Princz" (the 0.1.0 spelling); owner to confirm. Check: plan C9. The Zstd, MemoryPack and MessagePack READMEs (their nuget.org readme) no longer say no package is published: done 2026-12-02 (follow-up). |
| S2 | Merge origin/main into the branch | high | Already done before the packages (merge `afca613`, in `1f58651`). |
| S3 | Confluent Kafka `linger.ms=0` default | high | Done in WP7/`53766ab`, as the package said, before the measurement; owner decision O2 may revert it (the commit stands alone). options.md:235 changed, not :262 (the Dekaf row, still correct). Run: plan A9 (needs a `-linger5` row first). |
| S4 | `OutboxWireFormats.Merge` accepts a third registration | medium | Done in WP7/`a59c2ed`. |
| S5 | Start-up checks: missing type id, string enum converter | medium | Done in WP7/`a59c2ed` (missing id fails the start: breaking for late registration; enum converter warns). The zstd refusal test already existed. |
| S6 | InboxProcessor metric and cancellation tests | medium | Done in WP8/`c5fa51f`. |
| S7 | Npgsql warm-delivery allocation test without the Skip | medium | Done in WP8/`af71e56` (child process, tiering off, median 1,288 B, bound 1,600 B). |
| S8 | AMQP 1.0 `CreateAsync` for a missing exchange | medium | Done in WP8/`9268c26` (reproduced on Linux through a slow proxy; fix and tests). Windows check: plan C10. |
| S9 | Gates O3-complete/O3-endtoend judge MarkProcessed | medium | Done in WP2/`260dc5f`, `c8582a7` (same work as R5 and R10). Run: plan A1 step 6. |
| S10 | N09 alternating arm | medium | Done in WP4/`405e5b8` (same as R15). |
| S11 | EF Core inbox comparison row | medium | Done in WP2/`c8582a7` (`Princz-ef-repository`). Run: plan B17. |
| S12 | Sample-app arms and the one-message gap | medium | Switches done in WP10/`120c0d2`, `e3d9f52` (CommitWithInsert, pooled contexts, worker completion, README). Measurement: plan B19. The worker's appsettings keep MarkProcessed (smoke.sh and the benchmark need `processed_on_utc`). `benchmarks/Outbox.SampleApps/README.md` says `run.sh` sets no switch and that `CommitWithInsert` with the `Copy` writer stops Billing.Service at startup: done 2026-12-02 (follow-up). |
| S13 | One end-to-end lane pair under server GC, DATAS off | medium | Plan entry C8. |
| S14 | Bounded fresh claim | medium | Plan entries A11 (gates any code change) and B11 (`--claim after-last` added to the sets). No code changed. `remaining-runs.sh e5pin` runs `--claim after-last` beside the unbounded claim: done 2026-12-02 (follow-up). |
| S15 | Archive the branch-only tracker documents | medium | Done in WP6/`ed95b57` (under `docs/archive/`, not `docs/performance/archive/`; carried-over section in remaining-ideas.md). |
| S16 | Dangling link to the feature-gaps document | medium | Done in WP6/`ed95b57` (copied from `9ee4f31` to the cited path). |
| S17 | EF unit of work insert, UNNEST path unmeasured | medium | Plan entry B18. |
| S18 | Nested-worktree BDN warning in dedicated-host.md | medium | Done in WP6/`ed95b57`. |

## Owner decisions

None of these was taken by the packages. The recommendation is the one in the review row.

### Results review

| # | Decision | Recommendation |
|---|---|---|
| O1 | Name and provision the quiet Linux host; then N26 (C and the try case), the publishers lane rows and the `aa` floor, interleaved counters after D7, Ultra with `--pmc`, and the plan's VPS day | Re-create the EPYC reserved-cores VM per `benchmarks/Outbox.Micro/dedicated-host.md`, or bare metal with a PMU; then a Linux one-start script for those runs. Every time item of the plan waits on this. |
| O2 | B9: may one lane's timeout stop all lanes and back off the worker? | Run B9 once the stall arm exists (it does now): times on the VPS, counts on the workstation. Any change goes under Unreleased as a behaviour change. |
| O3 | Where micro rounds, the interleaved pass and the PMU probe run without Latchkey | (a) a `workflow_dispatch` GitHub job running `ci/micro-interleaved.sh --time-only` for allocation verdicts, or (b) micro only on the O1 host. Decide whether `counters.yml` and `ci/counters-*.sh` go, then correct release-notes.md:121-125 (0.1.0 section). |
| O4 | Completion mode for Split stores | Keep DeleteMessage everywhere, or make the guidance "Split with MarkProcessed"; either way add the S-D row to storage-layouts.md's E12 table, and 256 B and 64 KiB S-D/L1-D cells to the A6/A7 run. |
| O5 | K1: delete `OutboxDispatchConnections.Lanes`, or rerun E10 on Linux first | Deleting is defensible from the Windows sweep, but is now a breaking change to shipped API. If Lanes stays, switch the samples to Pooled and fix options.md:55. |
| O6 | State the production GC mode | If server GC, add `DOTNET_gcServer=1` runs of the promise/layers rows and P01 to the O1 plan (plan C8 has the lane pair). |
| O7 | Should A2 and A3 decide the `PublishParallelism` default (16)? | If yes, write a rule into A2 (for example p32 at least 1.2x p16 in both processes, p99.9 within 2x, A3 duplicates within 2x parallelism); if no, add the 1.48x Linux figure to options.md. |
| O8 | `ConcurrentBatches` default of 1 | Wait for B9 and B11, then keep 1 and document the trade-off, or raise it after a VPS run at 1 and 4. Do not cite E2's commit p99. |
| O9 | `ZeroCopyBody`: keep or delete | Decide whether a failed Linux E16 gate means `[Obsolete]` then removal, or removal within 0.x. |
| O10 | Should micro rounds keep measuring rejected designs? | Keep them as records, or drop them from the micro filter. |
| O11 | SharedArrayPool retention finding | Record in remaining-ideas.md that it is superseded, and drop it (WP6 lists it as an owner decision there). |
| O12 | Serialization.WriterReuse harness | Keep it, fix README:6, and leave deletion until B14 lands. |
| O13 | Incremental payload reading on the row-lock path | Close it in remaining-ideas.md; reopen only if A12 leaves the 128 KiB gap open. |

### Open changes

| # | Decision | Recommendation |
|---|---|---|
| O1 | Ship the health checks (G2)? Confirm or reverse ruling 1 (stall limit 125 s against 45 s) and rulings 2-4 | Port, do not merge `feat/health-checks` (B1); recheck the StallAfter formula against E2's per-lane behaviour (`9da333c`). |
| O2 | Kafka linger default: implement now or after the measurement | Sources disagree. WP7 implemented it now (`53766ab`, revertable alone); plan A9 measures it. The owner confirms or reverts. |
| O3 | K1/Q14: delete the Lanes dispatch-connection mode | Same as results O5: obsolete first, or delete in 0.2.0. |
| O4 | Latchkey: does it return? If not, port the allocation compare gate to GitHub Actions | Port only the compare gate (optionally samples), delete `counters.yml`, run micro and gates on owner hosts (also review R28). |
| O5 | Feature backlog order (Q11-Q19, Q25-Q27) after G2 | Confirm the order, then one branch per item. |
| O6 | MassTransit v8 end of support; OpenTransit recheck in January 2027 | Verify against MassTransit's own announcement, then record it with the archived trackers. |
| O7 | `benchmarks/desktop-host.ps1` and the Ultra rerun | Commit it or not (with remaining-runs-windows-guide.md, review R21); rerun Ultra only with D4/D8. |
| O8 | NOTIFY self-echo: document only, or a payload filter | Documentation is enough. |
| O9 | Archive the lease-era result folders under `benchmarks/Outbox.Comparisons/results` | Archive or delete; git keeps the history. |

Also the owner's, from the packages: the license for Compression.Zstd, Serialization.MemoryPack and
Serialization.MessagePack (the other eleven packages declare MIT), a LICENSE file and `RepositoryUrl` (WP9); the
Authors spelling "Tamás Princz" (WP9); Orders.Worker's shipped `MarkProcessed` (WP10).

## Owner's answers, 2026-12-03

Not implemented yet unless marked; each is the owner's decision as given.

| Item | Answer |
|---|---|
| Open changes O2 / S3: Kafka `linger.ms` default 0 (`53766ab`) | **Keep.** Plan A9 measures it later. |
| WP9: license, LICENSE file, `RepositoryUrl` | **MIT** on Compression.Zstd, Serialization.MemoryPack and Serialization.MessagePack; a LICENSE file at the root; `RepositoryUrl` https://github.com/tamasprincz97-dot/Outbox on all packages. |
| WP9: Authors spelling | **"Tamás Princz"** (as shipped in 0.1.0). Closed. |
| Results O5 / open changes O3 (K1): `OutboxDispatchConnections.Lanes` | **`[Obsolete]` in 0.1.1, delete in 0.2.0.** Switch the samples to Pooled; fix options.md:55. |
| Open changes O1 (G2): health checks | **Port `feat/health-checks` now** (do not merge it); recheck StallAfter against E2's per-lane behaviour (`9da333c`) and ask the owner if the limit disagrees. Then the feature backlog. |
| Results O3 / open changes O4 / R28: CI without Latchkey | **Port only the allocation compare gate to GitHub Actions; delete `counters.yml`.** Micro timing and gates run on owner hosts. Then correct release-notes.md (0.1.0 section, the counters lines). |
| Results O1: quiet Linux host | **Not now.** Every time item of the plan keeps waiting. |
| Results O6: production GC mode | **Server GC.** Plan C8 (server GC lane pair, then DATAS off) and `DOTNET_gcServer=1` runs of the promise/layer rows and P01 join the Linux plan. |
| Results O4: completion mode for Split stores | **DeleteMessage everywhere.** Add the Split + DeleteMessage row to storage-layouts.md's E12 table and the 256 B / 64 KiB S-D and L1-D cells to the A6/A7 run. |
| WP10: Orders.Worker ships `MarkProcessed` | **Keep.** Closed. |
| Results O9: `ZeroCopyBody` | **`[Obsolete]` in 0.1.1, remove in 0.2.0.** |
| Results O7 / O8: `PublishParallelism` 16, `ConcurrentBatches` 1 | **The Linux runs decide, by a written rule** in A2/A3 and B9/B11 (for example p32 at least 1.2x p16 in both processes, p99.9 within 2x, A3 duplicates within 2x parallelism). |
| Results O11, O13; open changes O8 | **Close**: SharedArrayPool retention (superseded), incremental payload reading on the row-lock path (reopen only if A12 leaves the 128 KiB gap), NOTIFY self-echo (documentation only). |
| Results O12: Serialization.WriterReuse harness | **Keep**, fix its README line 6, decide deletion after B14. |
| Open changes O9: lease-era result folders | **Archive** them (git keeps the history). |
| Results O10: micro rounds on rejected designs | **Keep measuring them** as records. |
| Results O2: may one lane's timeout stop all lanes? | **B9 decides**; any change ships as a behaviour change. Write that into B9. |
| Open changes O6: MassTransit v8 end of support | **Verify** against MassTransit's own announcement and record it; OpenTransit recheck January 2027. |
| Open changes O7 / R21: `desktop-host.ps1` and the Windows remaining-runs guide | **Commit them**: the owner copies them from the desktop (they exist only there). |
| Open changes O5: feature backlog | **Order as listed** (Q11-Q19, Q25-Q27) after health checks, one branch per item. |
