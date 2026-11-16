# Handover 2026-11-16: the first CI run of the micro-optimization benchmarks

The workflow `micro.yml` ran once. This document holds its results, what they mean for each item, and the actions that follow. No library source changed and no item is decided yet: the owner decides. The benchmarks and the workflow are described in `docs/handover-2026-11-16-micro-benchmarks.md`.

## The run

- **Host:** Latchkey CI `small`, AMD EPYC 7R13, 2 logical cores on 1 physical core (the two vCPUs are SMT siblings, as BenchmarkDotNet reports the VM), Ubuntu 24.04.5, .NET 10.0.15, BenchmarkDotNet 0.15.8.
- **Host class:** `shared`, so a difference below 5% is not trusted.
- **Samples:** 5 rounds of 101 cases (505 launches), no failed case. The dispatcher session ran 5 launches per job.
- **Duration:** 58 minutes for the rounds, 9 minutes for the dispatcher session.
- **Not seen:** the output of `host.sh check` (steal, CPU pressure). It is in the job log, not in the artifact. The artifact does not name the commit it measured; the branch head was `58888c2` when it was pushed.
- **Source:** the artifact `micro-optimization-benchmarks.tar.gz` of the run, in the owner's Downloads folder. CI keeps it 7 days. It is not in the repository (results folders are git-ignored); the table below is the record.

## Result

| Audit decision | Items | Faster | No difference shown | Slower |
| --- | ---: | ---: | ---: | ---: |
| applied | 9 | 6 | 3 | 0 |
| follow-up | 9 | 5 | 2 | 2 |
| left out | 6 | 3 | 2 | 1 |
| new | 20 | 19 | 1 | 0 |
| all | 44 | 33 | 8 | 3 |

An item is faster when any of its arms was, and slower only when all of them were. Of the 54 arms, 37 were faster, 11 showed no difference and 6 were slower.

### The dispatcher through the library's own code

`benchmarks/Outbox.Gates` built against `6c89de5` (before the audit, base) and against the branch (head): one batch of 100 with a memory store. The launches are not paired, so the ranges are judged.

| Benchmark | Base | Head | Result |
| --- | --- | --- | --- |
| SynchronousPublish | 13.0 µs (12.9 to 13.2) | 11.4 µs (11.2 to 11.5) | faster by 12.5%, noise floor 2.6% |
| AsynchronousPublish | 37.6 µs (37.4 to 38.5) | 35.3 µs (33.4 to 36.4) | no difference shown: 5.9%, below the noise floor of 8.4% |

This is the only number here that comes from the library's code for the applied dispatcher items (4, 6, 7 and 10) together.

### How quiet the runner was

For each of the 101 cases, the gap between its slowest and fastest round as a share of its median:

| Moved by | under 1% | 1 to 3% | 3 to 5% | 5 to 10% | over 10% |
| --- | ---: | ---: | ---: | ---: | ---: |
| Cases | 31 | 31 | 9 | 13 | 17 |

30 cases moved more than the 5% threshold. The worst: M20 `Packed` (one round at 15.1 µs against a median of 3.4 µs), M03 `WindowSized` (46%), N21 `KeptUpperBound` (30%), M20 `Control` (28%), M23 `Control` (23%), both arms of M07 (16% and 22%). A verdict compares the two arms inside one round, but each arm runs in its own process, and a slow process belongs to one arm, not to the round: on the workstation, M24 `OutValues` ran about 14% slower in five of ten rounds while its control held steady (methodology review, F1). Pairing by round cancels drift of the host, not such launch modes. The table shows how far the host moved, which is a diagnostic for those modes; whether a host holds its class is now read from the spread of the A/A arms' per-round ratios (the Calibration section of the report), not from this table.

### Every arm

Change is the candidate against its control, positive when the candidate is faster: the median of the rounds, then the lowest and highest round. Times are medians for one operation, which is one batch.

| Arm | Audit | Change | Ahead | Control | Candidate | Verdict | Report says |
| --- | --- | ---: | ---: | ---: | ---: | --- | --- |
| M01 GetId | applied | +37.2% (+36.8 to +37.4) | 5/5 | 1,774.2 ns | 1,116.3 ns | faster | keep |
| M02 DirectRead | applied | +85.9% (+85.7 to +85.9) | 5/5 | 7,476.7 ns | 1,052.3 ns | faster | apply |
| M02 InlineArray | applied | +87.1% (+86.9 to +87.1) | 5/5 | 7,476.7 ns | 964.5 ns | faster | keep |
| M03 ClearLiveOnly | follow-up | -3.8% (-4.4 to +3.9) | 1/5 | 3,619.5 ns | 3,754.7 ns | no difference shown | drop, or measure on a quieter host |
| M03 WindowMasked | follow-up | +3.8% (-4.0 to +4.2) | 3/5 | 3,619.5 ns | 3,756.0 ns | no difference shown | drop, or measure on a quieter host |
| M03 WindowSized | follow-up | -3.9% (-40.4 to -3.7) | 0/5 | 3,619.5 ns | 3,759.3 ns | no difference shown | drop, or measure on a quieter host |
| M04 Packed | applied | +7.1% (+7.0 to +7.1) | 5/5 | 2,235.1 ns | 2,077.2 ns | faster | keep |
| M05 InlineHolders | applied | +15.0% (+11.6 to +17.5) | 5/5 | 1,516.8 ns | 1,282.6 ns | faster | keep |
| M06 RefReadonly | applied | +4.5% (+4.1 to +4.5) | 5/5 | 919.6 ns | 878.1 ns | no difference shown | keep unless the old code reads better |
| M07 Sequential | applied | -4.0% (-24.2 to +18.6) | 2/5 | 11.3 µs | 11.7 µs | no difference shown | keep unless the old code reads better |
| M08 CompareTo | applied | +83.9% (+83.7 to +88.0) | 5/5 | 12.7 µs | 2,045.4 ns | faster | keep |
| M09 SkipInit | applied | +4.1% (+3.8 to +4.3) | 5/5 | 3,308.5 ns | 3,172.7 ns | no difference shown | keep unless the old code reads better |
| M10 FetchOnce | applied | +16.3% (+13.4 to +30.8) | 5/5 | 23.0 µs | 19.2 µs | faster | keep |
| M11 Embedded | follow-up | +36.4% (+31.5 to +37.7) | 5/5 | 916.1 ns | 619.4 ns | faster | apply |
| M12 CappedAndTracked | follow-up | -110.0% (-111.4 to -108.2) | 0/5 | 20.3 µs | 42.7 µs | slower | drop |
| M13 ValueSlots | follow-up | -4.8% (-4.9 to -4.7) | 0/5 | 1,110.0 ns | 1,163.5 ns | no difference shown | drop, or measure on a quieter host |
| M14 ValueEntries | follow-up | +54.5% (+52.2 to +54.9) | 5/5 | 183.3 ns | 83.4 ns | faster | apply |
| M15 ValueRows | follow-up | +58.2% (+54.3 to +58.6) | 5/5 | 9,862.0 ns | 4,140.6 ns | faster | apply |
| M16 ValuesWithWriteBack | follow-up | -67.4% (-68.5 to -63.4) | 0/5 | 460.8 ns | 774.8 ns | slower | owner decides |
| M17 DirectUtf8 | follow-up | +45.1% (+43.6 to +45.3) | 5/5 | 1,432.6 ns | 788.9 ns | faster | apply |
| M18 SkipInit | left out | -8.9% (-9.0 to -8.0) | 0/5 | 966.9 ns | 1,053.4 ns | slower | stays left out |
| M19 Blocked | left out | -911.7% (-914.4 to -885.6) | 0/5 | 966.4 ns | 9,777.7 ns | slower | stays left out |
| M19 Forced | left out | +0.3% (-1.5 to +1.1) | 4/5 | 966.4 ns | 964.0 ns | no difference shown | stays left out |
| M20 Packed | left out | +3.4% (-335.1 to +23.6) | 4/5 | 3,469.3 ns | 3,373.4 ns | no difference shown | stays left out |
| M21 SpanIndexOf | left out | +20.0% (+19.6 to +20.6) | 5/5 | 773.2 ns | 616.6 ns | faster | reconsider |
| M21 Vector128Compare | left out | +3.9% (+3.4 to +4.6) | 5/5 | 773.2 ns | 742.9 ns | no difference shown | stays left out |
| M22 MonotonicIncrement | left out | +6.1% (+5.4 to +6.2) | 5/5 | 42.9 µs | 40.3 µs | faster | reconsider |
| M22 MonotonicRandom | left out | -16.2% (-17.5 to -16.0) | 0/5 | 42.9 µs | 49.9 µs | slower | stays left out |
| M23 BulkIds | follow-up | +88.2% (+86.8 to +89.5) | 5/5 | 16.4 µs | 1,941.1 ns | faster | apply |
| M23 IdPerRow | follow-up | +88.1% (+87.1 to +90.2) | 5/5 | 16.4 µs | 1,831.9 ns | faster | apply |
| M24 OutValues | left out | +10.8% (+10.7 to +10.9) | 5/5 | 2,328.5 ns | 2,076.7 ns | faster | reconsider |
| N01 MergeWalk (Order=InBatchOrder) | new | +96.6% (+96.6 to +96.6) | 5/5 | 3,662.8 ns | 123.4 ns | faster | apply |
| N01 MergeWalk (Order=Shuffled) | new | -5.3% (-7.3 to -4.8) | 0/5 | 4,004.6 ns | 4,211.5 ns | slower | drop |
| N02 BulkCopy | new | +38.3% (+38.3 to +39.5) | 5/5 | 101.9 ns | 62.9 ns | faster | apply |
| N03 ClearUsed (Count=1) | new | +36.7% (+36.2 to +38.1) | 5/5 | 22.8 ns | 14.4 ns | faster | apply |
| N03 ClearUsed (Count=100) | new | +10.7% (+10.2 to +11.5) | 5/5 | 126.6 ns | 113.1 ns | faster | apply |
| N04 FetchWhenRead | new | +83.0% (+82.2 to +84.3) | 5/5 | 13.7 µs | 2,339.4 ns | faster | apply |
| N05 ReserveOnce (PayloadBytes=512) | new | +33.8% (+32.6 to +38.3) | 5/5 | 3,631.7 ns | 2,368.3 ns | faster | apply |
| N05 ReserveOnce (PayloadBytes=8192) | new | +49.2% (+47.7 to +50.0) | 5/5 | 55.8 µs | 28.2 µs | faster | apply |
| N06 SwitchOnFormat | new | +22.3% (+21.3 to +32.4) | 5/5 | 10.5 µs | 8,268.9 ns | faster | apply |
| N07 TickArithmetic | new | +22.4% (+19.9 to +26.0) | 5/5 | 1,477.5 ns | 1,152.9 ns | faster | apply |
| N08 GenericStatic | new | +51.1% (+51.0 to +55.2) | 5/5 | 7,074.8 ns | 3,459.3 ns | faster | apply |
| N09 ThreadSlot | new | +2.6% (-1.1 to +7.3) | 4/5 | 197.3 ns | 189.5 ns | no difference shown | drop, or measure on a quieter host |
| N11 Hoisted | new | +34.3% (+34.0 to +34.9) | 5/5 | 587.8 ns | 386.0 ns | faster | apply |
| N12 SharedInstants | new | +38.2% (+37.8 to +38.2) | 5/5 | 20.0 µs | 12.4 µs | faster | apply |
| N13 PendingFlag | new | +94.7% (+94.7 to +94.8) | 5/5 | 11.0 µs | 582.1 ns | faster | apply |
| N14 WaiterIsThePublish | new | +75.2% (+73.8 to +77.7) | 5/5 | 142.9 µs | 36.1 µs | faster | apply |
| N15 Merged | new | +48.8% (+45.0 to +50.5) | 5/5 | 290.7 µs | 154.5 µs | faster | apply |
| N16 SlotList | new | +48.9% (+48.1 to +49.6) | 5/5 | 39.4 µs | 20.1 µs | faster | apply |
| N17 CountThenCheck | new | +69.9% (+69.7 to +69.9) | 5/5 | 14.1 µs | 4,246.1 ns | faster | apply |
| N18 SequenceRing | new | +68.0% (+67.5 to +69.2) | 5/5 | 11.8 µs | 3,764.3 ns | faster | apply |
| N19 BoundOnly | new | +98.3% (+98.3 to +98.4) | 5/5 | 2,332.1 ns | 39.4 ns | faster | apply |
| N20 CompareExchange | new | +71.8% (+71.2 to +73.3) | 5/5 | 80.2 ns | 22.6 ns | faster | apply |
| N21 KeptUpperBound | new | +94.6% (+93.3 to +95.0) | 5/5 | 4,212.2 ns | 227.7 ns | faster | apply |

### Allocation

Eight arms change what one operation allocates:

| Arm | Control | Candidate |
| --- | ---: | ---: |
| M14 ValueEntries | 896 B | 0 B |
| N14 WaiterIsThePublish | 272,456 B | 72 B |
| N20 CompareExchange | 128 B | 40 B |
| M17 DirectUtf8 | 4,504 B | 2,048 B |
| N15 Merged | 552,008 B | 279,624 B |
| M11 Embedded | 4,096 B | 2,560 B |
| M15 ValueRows (presized list) | 65,592 B | 41,016 B |
| M16 ValuesWithWriteBack | 816 B | 808 B |

## What the results say

- **Nothing applied needs reverting.** No applied item is slower. M06 and M09 were ahead in all five rounds by a steady 4.5% and 4.1%, under the threshold. M07 is noise (−24% to +19%).
- **Two follow-ups lose.** M12 is 2.1 times slower. M16 is 1.7 times slower and saves 8 bytes.
- **Three left-out items are faster.** M21 `SpanIndexOf` (+20.0%), M24 (+10.8%, re-opened: see the actions) and M22 `MonotonicIncrement` (+6.1%). The other left-out arms stay out: M18 is slower, M19 `Forced` shows nothing, M22 `MonotonicRandom` is slower.
- **N01 depends on the order.** The merge walk is 30 times faster on ids in batch order and 5.3% slower on shuffled ids.
- **M02 `DirectRead` is not an improvement.** The report says "apply" because it beats the control (+85.9%), but the `InlineArray` arm the library already has is faster (964 ns against 1,052 ns).
- **Four arms are steady and under 5%.** M06 (+4.5%), M09 (+4.1%), M21 `Vector128Compare` (+3.9%) and M13 (−4.8%, behind in every round). A host of class `dedicated` (3%) would decide them.
- **Most large gains are prototypes.** The candidates of N01 to N21 and of the follow-ups are copies in the benchmark project. A copy shows the mechanism, not the library. Only the dispatcher session went through the library.

## Actions for the owner

| Action | Items | Note |
| --- | --- | --- |
| Keep, and record as measured | M01, M02, M04, M05, M08 | Move their release-notes entry out of "not measured" with the numbers |
| Re-opened, pending 10 rounds | M10, M24 | Their 5/5 here may come from launch modes (methodology review, F1): M10's range is wide (+13.4 to +30.8%) and the workstation's 10 rounds showed -29.0% to +18.6% (5/10); M24 was -7.0% (3/10) there. Keep or reconsider needs 10 rounds |
| Keep, or settle on a quieter host | M06, M09, M07 | M06 and M09 are steady gains under 5%; M07 is noise here |
| Apply in the library | M11, M14, M15, M17, M23 | M23: `BulkIds` and `IdPerRow` are level (8.5 and 8.4 times), take the simpler one. M15: the saving needs a presized list in `GetDeadLettersAsync`, which the store now has (at most 256 rows); with a list that grows by doubling the values allocate about 11% more (methodology review, F3) |
| Drop and record | M12, M16 | A rejected item goes into `docs/performance/remaining-ideas.md` with its reason |
| Drop, or settle on a quieter host | M03, M13, N09 | M13 lost in every round by 4.8%; M03 and N09 are within noise |
| Reconsider | M21 `SpanIndexOf`, M22 `MonotonicIncrement` | Read why the audit left each one out before applying it |
| Stay left out | M18, M19, M20, M21 `Vector128Compare`, M22 `MonotonicRandom` | |
| Apply in the library | N02 to N08, N11 to N21 | Prototypes: each needs its implementation and the tests the audit's risk column names |
| Decide by the production case | N01 | Apply if the ids of a save arrive in batch order; the shuffled case loses 5.3% |
| Do not apply | M02 `DirectRead` | Slower than the arm already applied |

## Next steps

1. **Decide the items** from the actions table.
2. **Implement the winners in the library**, in this order of expected worth: N01 (if the batch-order case holds), N04, M23 with N02, N19, N14 and N15, then the rest. One item per change, with its tests. Run the test suite on both layouts.
3. **Measure the library, not the prototype.** After a batch of items, run the workflow again (`[benchmark-micro]` in a commit message, or by hand with `rounds`). The dispatcher session is the check that a prototype's gain reaches real code; an item outside the dispatcher needs its own row or probe.
4. **Run the under-5% items on a dedicated host**, ten rounds: `benchmarks/Outbox.Micro/dedicated-host.md`. They are M06, M09, M13, M21 `Vector128Compare`, M03, M07, M20 and N09.
5. **Try `runs-on: medium` once.** The two vCPUs of `small` are SMT siblings, so a preset with two physical cores may be quieter. Not verified: that the workflow file accepts `medium`, and that it lowers the spread.
6. **Record the decisions:** the release-notes entry of 2026-11-16 ("Nothing here is decided until that workflow has run") split into measured and rejected items with the numbers above, and each rejected item in `docs/performance/remaining-ideas.md`.
7. **Fix three gaps in `recommend`** (`benchmarks/Outbox.Micro/micro.py`), which this run exposed:
   - M16 gets "owner decides" for 8 bytes saved at 67% more time. A saving needs a floor before it counts as a trade.
   - M02 `DirectRead` gets "apply" although the applied arm is faster. A refinement should be judged against the applied arm, not the control.
   - N01 gets "apply" for one case and "drop" for the other, and the item reads "faster". An item whose cases disagree should say so.

## The diagrams

A private page shows the results as six diagrams and a sortable table: <https://claude.ai/artifact/7Tzf3gExsuEbeKv8g2Gq81> (Micro Benchmark Verdicts; only the owner's account opens it until it is shared).

- **Diagrams:** items by audit decision, the size of every change on a log scale, the close calls round by round against the 5% band, the movement between rounds, allocation, and the dispatcher launches.
- **How it was made:** a script reads the artifact with `micro.load` and `micro.judge`, so the verdicts are the report's, and writes five JSON datasets. The page keeps the script under Sources. Neither the script nor the page is in the repository.
- **BenchmarkDotNetVisualizer** (`mjebrahimi/BenchmarkDotNetVisualizer`) was looked at and not used: it renders from a `Summary` inside the benchmark process, so it cannot read a finished artifact, and it produces coloured tables, not charts. Using it means a package reference and an exporter attribute in `Princz.Outbox.Benchmark`, then a CI run.
- **Not checked:** the page was not looked at as rendered. Its own check passed at a width of 326 px; the wide layout, the dark theme and the tooltips are unchecked.

## What was not done

- No library change, no test run, no benchmark run from this machine.
- No item is recorded as measured in `docs/performance/release-notes.md`, and none is in `remaining-ideas.md`. That follows the owner's decisions.
- The run on a dedicated host has not happened. `dedicated-host.md` is still untested on such a host.
- The workflow ran once. A second run would show whether the verdicts near the threshold repeat.
