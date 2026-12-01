> Appendix to [unmeasured-items-results-2026-11-27.md](../../unmeasured-items-results-2026-11-27.md): every cell of the comparison lanes. Written by an analysis subagent; it labels, it does not decide. "Scratchpad" in the text means the `analysis/` folder beside this file.

# Comparison lanes, 2026-11-27 workstation runs: R1, R2, R3, R8

Analysis only: statistics, no keep/reject decisions. Host: Windows 11 workstation, AMD Ryzen 9 9900X (12 cores/24 threads), .NET 10.0.15, Docker Desktop (WSL2), workstation GC, user session active part of the time. Every time or throughput number below is a **lead**, not a finding. B/op is close to exact (process-wide `GC.GetTotalAllocatedBytes(true)` over the timed operations, so it includes the consumer, the broker client and any runtime thread that allocated during the clock).

Head = `review-round3` at `8d50e90`. Base for R2 = `outbox-base-micro` at `6c89de5`; base for R3 = `outbox-base-item5` at `df3522e` (= `aad4fe8~1`).

Files: `lanes-samples.csv` (9,215 samples), `lanes-cells.csv` (2,743 run x cell rows), `r1-aa.csv`, `r2-head-vs-base.csv`, `r3-publishers.csv`, `r8-inbox.csv` in `docs/performance/data/unmeasured-items-2026-11-27/`. Scripts: `lanes.py`, `tables.py` in the scratchpad, plus `warmup-caps.csv`, `timeline-raw.csv`, `timed-per-row.csv`, `drift-cells.csv`, `r2-families.csv`.

Method, applied mechanically to every cell (a cell is lane x row x payload x batch):

- Per run: median, min and max of the samples' msg/s and B/op. Ratios are ratios of medians.
- Noise floor per lane: the distribution of |ratio - 1| over all cells of the A/A pair (r1-b over r1-a). Lanes R1 could not cover (endtoend, inbox-first, inbox-duplicate: r1-a crashed before them) use the base2/base drift of R2 instead; the table says which.
- Label "shown: head higher/lower" only if every available pairing points the same way, the pooled median ratio differs by more than 5% (host class shared) and by more than the lane's noise p90. Otherwise "no difference shown on this host". The CSVs also carry `exceeds_aa_max`, the stricter test against the lane's A/A maximum. The same rule is applied to B/op with the B/op noise floor. "Higher" B/op is worse, "higher" msg/s is better; the label states only the direction.
- Mann-Whitney U, exact, two-sided (scipy 1.18). With 3 vs 3 samples the smallest possible p is 0.10, with 3 vs 6 it is 0.024, with 5 vs 5 it is 0.0079 and with 6 vs 6 it is 0.0022. So at alpha 0.01 nothing with n = 3 per side can reach significance, and the pooled 3+3 vs 3+3 test mixes two runs per side. p is reported, never used for a label.
- |ratio - 1| is asymmetric (0.5x counts as 0.5, 2x counts as 1.0). The fold version, max(r, 1/r), is in the R1 section for reference.

## R1. A/A of the comparison lanes (same head build twice)

**What was measured.** `run-ci.sh` with 3 samples per cell: producer (20 iterations per sample; one operation = serialize, one transaction, the library's real storage call, commit, dispose), read and complete (`--storage`, 10 iterations; read pending rows, then mark done or delete), process (40 iterations; per-message work between read and publish, no I/O, real `OutboxDispatcher` over an in-memory store), publishers (10 iterations; the real dispatcher over an in-memory store publishing already-stored bytes, timed from dispatch to every broker confirmation and every consumer arrival; input creation and identity checks are outside the clock), endtoend (10 iterations; saved rows to publish, completion and consumer arrival; the write of the rows is outside the clock), inbox-first and inbox-duplicate (20 iterations; a first delivery's marker commit, and a rejected duplicate). Producer, publishers and endtoend warm each cell up by time in head: `WarmUpAsync` repeats the operation until two consecutive whole seconds differ by at most 2% (from the second second on) or until 10 s, and prints a line when it hits the cap. Read/complete and inbox keep every row initialized and shuffle row order per sample.

r1-a crashed in the publishers lane (failure a below), so r1-a has producer, read, complete, process and 131 of 150 publisher cells; endtoend and inbox were never measured in r1-a. 289 cells are in both runs.

**A/A noise floor per lane** (|r1-b/r1-a - 1| of the cell medians, in %):

| lane | cells | msg/s abs dev median % | msg/s p90 % | msg/s max % | msg/s ranges apart | B/op abs dev median % | B/op p90 % | B/op max % | lowest-sample B/op p90 % | B/op ranges apart |
|---|---|---|---|---|---|---|---|---|---|---|
| complete | 48 | 3.078 | 65.67 | 478.1 | 11 | 0.000 | 1.648 | 10.73 | 0.709 | 0.000 |
| process | 10 | 1.939 | 4.317 | 9.733 | 2.000 | 0.000 | 0.000 | 0.000 | 0.000 | 0.000 |
| producer | 52 | 3.205 | 173.8 | 652.0 | 21 | 0.032 | 1.297 | 7.624 | 0.924 | 9.000 |
| publishers | 131 | 3.992 | 36.65 | 184.9 | 46 | 0.131 | 6.573 | 17.69 | 4.952 | 19 |
| read | 48 | 4.114 | 28.59 | 51.31 | 8.000 | 1.215 | 17.52 | 23.34 | 19.63 | 9.000 |

The same as fold, max(r, 1/r):

| lane | count | median fold | p90 fold | max fold |
|---|---|---|---|---|
| complete | 48 | 1.031 | 2.714 | 5.781 |
| process | 10 | 1.020 | 1.044 | 1.097 |
| producer | 52 | 1.032 | 3.692 | 7.520 |
| publishers | 131 | 1.042 | 1.540 | 7.859 |
| read | 48 | 1.043 | 1.286 | 2.054 |

The producer and complete lanes have a p90 of 174% and 66%: on this host whole cells move by up to 7.5x between two runs of the same build (PrinczArray 8192 B x 100: 1,317 msg/s in r1-a, 9,905 in r1-b, ranges apart). The batch-of-100 8192 B producer cells and the Kafka/NATS publisher cells carry most of it. With floors like these a cell can only be labelled when its ratio is above 2.74x in producer (and a slowdown can never be labelled there, since |r - 1| is at most 1 for r < 1), above 1.66x or below 0.34x in complete, above 1.37x or below 0.63x in publishers, and above 1.29x or below 0.71x in read. Process is the quiet lane (p90 4.3%, max 9.7%, from only 10 cells).

Worst 15 cells for throughput:

| lane | row | payload_bytes | batch_size | a_msgs_median | b_msgs_median | msgs_ratio_b_over_a | msgs_ranges_overlap |
|---|---|---|---|---|---|---|---|
| producer | PrinczArray | 8,192 | 100 | 1,317 | 9,905 | 7.520 | no |
| complete | Princz-plainsource | 8,192 | 100 | 12,256 | 70,858 | 5.781 | yes |
| complete | Princz | 8,192 | 100 | 13,128 | 75,100 | 5.721 | no |
| producer | Wolverine | 8,192 | 100 | 1,870 | 8,853 | 4.735 | no |
| producer | Wolverine | 512 | 1.000 | 175.2 | 683.1 | 3.900 | yes |
| complete | Princz-plainsource | 512 | 100 | 17,990 | 68,314 | 3.797 | yes |
| producer | PrinczArrayOneTrip | 512 | 1.000 | 221.8 | 828.0 | 3.734 | yes |
| producer | PrinczOneTrip | 8,192 | 100 | 1,220 | 4,542 | 3.722 | no |
| publishers | Dekaf-confirmed-raw-p16 | 8,192 | 100 | 1,383 | 3,940 | 2.849 | no |
| producer | Princz | 8,192 | 100 | 4,250 | 11,726 | 2.759 | no |
| complete | Princz-split | 512 | 100 | 29,316 | 77,164 | 2.632 | no |
| producer | PrinczCopy | 8,192 | 100 | 4,067 | 10,354 | 2.546 | no |
| publishers | RabbitMQ.AMQP.Client-confirmed-raw-p16 | 51,200 | 100 | 1,571 | 3,681 | 2.343 | no |
| producer | Wolverine | 512 | 100 | 16,054 | 30,371 | 1.892 | no |
| publishers | Confluent.Kafka-confirmed-raw-linger0-batch-p16 | 8,192 | 100 | 9,030 | 1,149 | 0.127 | no |

Worst 15 cells for allocation (median B/op; the lowest-sample ratio, which `compare_results.py` gates on, is also given):

| lane | row | payload_bytes | batch_size | a_alloc_median | b_alloc_median | alloc_delta_bytes | alloc_ratio_b_over_a | alloc_min_ratio_b_over_a | alloc_ranges_overlap |
|---|---|---|---|---|---|---|---|---|---|
| read | Princz | 512 | 100 | 1,827 | 1,401 | -426.4 | 0.767 | 0.867 | yes |
| read | Princz-delete | 8,192 | 100 | 32,746 | 25,658 | -7,087 | 0.784 | 0.798 | no |
| read | Princz-deleteinline | 8,192 | 100 | 32,266 | 25,510 | -6,756 | 0.791 | 0.792 | no |
| read | Princz | 8,192 | 100 | 32,081 | 26,252 | -5,829 | 0.818 | 0.775 | no |
| publishers | RabbitMQ.Client-confirmed-raw-zerocopy-batch-p16 | 8,192 | 1.000 | 1,330 | 1,094 | -235.2 | 0.823 | 0.814 | yes |
| read | Princz-readbuffer | 8,192 | 1.000 | 1,127 | 1,325 | 197.6 | 1.175 | 1.132 | no |
| read | Princz-split | 8,192 | 100 | 33,677 | 27,778 | -5,898 | 0.825 | 0.806 | no |
| read | Princz-plainsource | 512 | 100 | 1,557 | 1,822 | 264.8 | 1.170 | 1.250 | no |
| publishers | RabbitMQ.Client-confirmed-raw-p64 | 51,200 | 100 | 80,798 | 92,485 | 11,687 | 1.145 | 1.147 | no |
| publishers | Dekaf-confirmed-raw-linger5-batch-p16 | 512 | 1.000 | 1,688 | 1,932 | 244 | 1.145 | 1.066 | yes |
| read | Princz-split | 512 | 100 | 2,278 | 1,972 | -306.4 | 0.866 | 0.855 | no |
| publishers | RabbitMQ.Client-confirmed-raw-p64 | 8,192 | 1.000 | 1,086 | 1,216 | 130.4 | 1.120 | 1.050 | yes |
| publishers | Dekaf-confirmed-raw-linger5-p16 | 512 | 1.000 | 1,904 | 1,680 | -224 | 0.882 | 0.983 | yes |
| publishers | RabbitMQ.Client-confirmed-raw-p4 | 8,192 | 1.000 | 1,062 | 1,179 | 116.8 | 1.110 | 1.111 | yes |
| publishers | Dekaf-confirmed-raw-p16 | 512 | 1.000 | 1,888 | 1,684 | -204 | 0.892 | 1.000 | yes |

The read lane's Princz rows at 8192 B x 100 move by 6 to 7 KB (about 20%) between identical builds; `compare_results.py` documents why (Npgsql allocates per payload read that has to wait for the socket). Publisher B/op moves by up to 17.7% (RabbitMQ.Client-confirmed-raw-zerocopy-batch-p16 8192 B x 1: -235 B), and in bytes by up to +11.7 KB (RabbitMQ.Client-confirmed-raw-p64 51200 B x 100, +14.5%).

Cross-check with `reports/r1-aa-compare.md`: its msg/s column is r1-b's median and agrees with `b_msgs_median` here (e.g. PrinczArray 8192 B x 100 = 9,905). Its "0 regressions" covers only producer, read, complete and process: `compare_results.py` loads a lane only when its `environment.json` exists, and r1-a's publishers lane has none, so the publisher rows there have no baseline value (blank "low vs base").

**Reliability.** 3 samples per cell, 2 runs, 289 cells, no endtoend or inbox A/A. The floor is the spread of one A/A pair, so it is itself a noisy estimate; the p90 is the value used for labels. R2's base2/base and head2/head drift (below) is a second estimate and is of the same order in producer and publishers but much lower in complete (p90 5.5% against 66%) and read (6.5 to 7.3% against 29%), so the R1 floors in those two lanes are probably inflated by single bad cells in r1-a. Allocation floors are 0 to 2% in most lanes, 6.6% in publishers and 17.5% in read.

Full A/A table:

| lane | row | payload_bytes | batch_size | a_msgs_median | b_msgs_median | msgs_ratio_b_over_a | msgs_ranges_overlap | a_alloc_median | b_alloc_median | alloc_delta_bytes | alloc_ranges_overlap |
|---|---|---|---|---|---|---|---|---|---|---|---|
| complete | EricksonLopez | 512 | 1.000 | 714.8 | 717.3 | 1.004 | yes | 4,459 | 4,312 | -147.2 | yes |
| complete | EricksonLopez | 512 | 100 | 67,664 | 64,381 | 0.951 | yes | 3,518 | 3,895 | 377.6 | yes |
| complete | EricksonLopez | 8,192 | 1.000 | 737.1 | 785.3 | 1.065 | no | 3,481 | 3,444 | -36.80 | yes |
| complete | EricksonLopez | 8,192 | 100 | 36,209 | 35,252 | 0.974 | yes | 3,444 | 3,481 | 36.80 | yes |
| complete | MassTransit-replica | 512 | 1.000 | 400.3 | 395.5 | 0.988 | yes | 29,760 | 29,760 | 0.000 | yes |
| complete | MassTransit-replica | 512 | 100 | 18,151 | 13,853 | 0.763 | yes | 1,184,300 | 1,182,320 | -1,984 | yes |
| complete | MassTransit-replica | 8,192 | 1.000 | 452.0 | 466.5 | 1.032 | yes | 27,784 | 27,784 | 0.000 | yes |
| complete | MassTransit-replica | 8,192 | 100 | 7,764 | 6,493 | 0.836 | yes | 1,182,250 | 1,182,250 | 0.000 | yes |
| complete | Princz | 512 | 1.000 | 862.8 | 847.6 | 0.982 | no | 1,200 | 1,200 | 0.000 | yes |
| complete | Princz | 512 | 100 | 73,266 | 71,107 | 0.971 | yes | 768 | 768 | 0.000 | yes |
| complete | Princz | 8,192 | 1.000 | 366.2 | 297.2 | 0.812 | yes | 768 | 768 | 0.000 | yes |
| complete | Princz | 8,192 | 100 | 13,128 | 75,100 | 5.721 | no | 768 | 768 | 0.000 | yes |
| complete | Princz-asynccommit | 512 | 1.000 | 2,058 | 2,057 | 1.000 | yes | 1,200 | 1,200 | 0.000 | yes |
| complete | Princz-asynccommit | 512 | 100 | 139,425 | 137,289 | 0.985 | yes | 768 | 768 | 0.000 | yes |
| complete | Princz-asynccommit | 8,192 | 1.000 | 2,263 | 2,179 | 0.963 | yes | 768 | 768 | 0.000 | yes |
| complete | Princz-asynccommit | 8,192 | 100 | 144,090 | 140,221 | 0.973 | yes | 768 | 780.8 | 12.80 | yes |
| complete | Princz-delete | 512 | 1.000 | 883.5 | 873.2 | 0.988 | no | 1,200 | 1,200 | 0.000 | yes |
| complete | Princz-delete | 512 | 100 | 87,274 | 85,102 | 0.975 | yes | 768 | 768 | 0.000 | yes |
| complete | Princz-delete | 8,192 | 1.000 | 276.5 | 330.6 | 1.195 | no | 768 | 768 | 0.000 | yes |
| complete | Princz-delete | 8,192 | 100 | 40,118 | 40,788 | 1.017 | yes | 780.8 | 768 | -12.80 | yes |
| complete | Princz-deleteinline | 512 | 1.000 | 876.4 | 857.3 | 0.978 | yes | 1,200 | 1,200 | 0.000 | yes |
| complete | Princz-deleteinline | 512 | 100 | 32,783 | 28,494 | 0.869 | yes | 768 | 780.8 | 12.80 | yes |
| complete | Princz-deleteinline | 8,192 | 1.000 | 874.2 | 300.9 | 0.344 | yes | 768 | 768 | 0.000 | yes |
| complete | Princz-deleteinline | 8,192 | 100 | 72,302 | 72,332 | 1.000 | yes | 768 | 768 | 0.000 | yes |
| complete | Princz-plainsource | 512 | 1.000 | 845.2 | 843.6 | 0.998 | yes | 1,200 | 1,200 | 0.000 | yes |
| complete | Princz-plainsource | 512 | 100 | 17,990 | 68,314 | 3.797 | yes | 768 | 768 | 0.000 | yes |
| complete | Princz-plainsource | 8,192 | 1.000 | 896.9 | 306.1 | 0.341 | yes | 768 | 768 | 0.000 | yes |
| complete | Princz-plainsource | 8,192 | 100 | 12,256 | 70,858 | 5.781 | yes | 768 | 768 | 0.000 | yes |
| complete | Princz-readbuffer | 512 | 1.000 | 832.6 | 867.3 | 1.042 | no | 1,200 | 1,200 | 0.000 | yes |
| complete | Princz-readbuffer | 512 | 100 | 67,774 | 70,630 | 1.042 | yes | 768 | 768 | 0.000 | yes |
| complete | Princz-readbuffer | 8,192 | 1.000 | 863.5 | 868.1 | 1.005 | yes | 768 | 768 | 0.000 | yes |
| complete | Princz-readbuffer | 8,192 | 100 | 51,911 | 70,062 | 1.350 | yes | 768 | 780.8 | 12.80 | yes |
| complete | Princz-split | 512 | 1.000 | 855.6 | 853.1 | 0.997 | yes | 1,200 | 1,200 | 0.000 | yes |
| complete | Princz-split | 512 | 100 | 29,316 | 77,164 | 2.632 | no | 768 | 768 | 0.000 | yes |
| complete | Princz-split | 8,192 | 1.000 | 862.7 | 911.8 | 1.057 | yes | 768 | 768 | 0.000 | yes |
| complete | Princz-split | 8,192 | 100 | 70,855 | 75,745 | 1.069 | no | 768 | 768 | 0.000 | yes |
| complete | SlimMessageBus | 512 | 1.000 | 855.4 | 848.1 | 0.992 | yes | 2,440 | 2,443 | 3.200 | yes |
| complete | SlimMessageBus | 512 | 100 | 30,627 | 29,447 | 0.961 | yes | 3,592 | 3,592 | 0.000 | yes |
| complete | SlimMessageBus | 8,192 | 1.000 | 858.1 | 925.7 | 1.079 | no | 2,008 | 2,008 | 0.000 | yes |
| complete | SlimMessageBus | 8,192 | 100 | 65,990 | 66,998 | 1.015 | yes | 3,592 | 3,592 | 0.000 | yes |
| complete | Wolverine | 512 | 1.000 | 802.4 | 811.3 | 1.011 | yes | 3,312 | 3,312 | 0.000 | yes |
| complete | Wolverine | 512 | 100 | 77,188 | 80,596 | 1.044 | no | 5,030 | 4,975 | -55.20 | yes |
| complete | Wolverine | 8,192 | 1.000 | 357.9 | 344.7 | 0.963 | yes | 2,654 | 2,654 | 0.000 | yes |
| complete | Wolverine | 8,192 | 100 | 39,637 | 40,312 | 1.017 | yes | 4,994 | 5,012 | 18.40 | yes |
| complete | Wolverine-asynccommit | 512 | 1.000 | 1,981 | 1,990 | 1.005 | yes | 3,240 | 3,240 | 0.000 | yes |
| complete | Wolverine-asynccommit | 512 | 100 | 181,524 | 181,868 | 1.002 | yes | 4,940 | 4,958 | 18.40 | yes |
| complete | Wolverine-asynccommit | 8,192 | 1.000 | 2,087 | 2,080 | 0.996 | yes | 2,582 | 2,601 | 18.40 | yes |
| complete | Wolverine-asynccommit | 8,192 | 100 | 56,019 | 57,221 | 1.021 | no | 4,977 | 4,977 | 0.000 | yes |
| process | EricksonLopez-manual-dispatcher | 512 | 100 | 14,737,300 | 14,778,000 | 1.003 | yes | 960 | 960 | 0.000 | yes |
| process | EricksonLopez-manual-dispatcher | 8,192 | 100 | 10,306,400 | 10,015,200 | 0.972 | no | 960 | 960 | 0.000 | yes |
| process | MassTransit-send-pipe | 512 | 100 | 213,538 | 205,606 | 0.963 | no | 1,117,670 | 1,117,670 | 0.000 | yes |
| process | MassTransit-send-pipe | 8,192 | 100 | 156,082 | 158,900 | 1.018 | yes | 4,189,670 | 4,189,670 | 0.000 | yes |
| process | Princz | 512 | 100 | 6,864,930 | 6,866,100 | 1.000 | yes | 88 | 88 | 0.000 | yes |
| process | Princz | 8,192 | 100 | 4,009,300 | 3,926,190 | 0.979 | yes | 88 | 88 | 0.000 | yes |
| process | SlimMessageBus-replica | 512 | 100 | 1,388,440 | 1,411,150 | 1.016 | yes | 118,400 | 118,400 | 0.000 | yes |
| process | SlimMessageBus-replica | 8,192 | 100 | 795,452 | 812,618 | 1.022 | yes | 1,654,400 | 1,654,400 | 0.000 | yes |
| process | Wolverine-envelope | 512 | 100 | 745,622 | 818,195 | 1.097 | yes | 189,600 | 189,600 | 0.000 | yes |
| process | Wolverine-envelope | 8,192 | 100 | 1,875,600 | 1,884,860 | 1.005 | yes | 957,600 | 957,600 | 0.000 | yes |
| producer | CAP | 512 | 1.000 | 706.7 | 213.2 | 0.302 | yes | 8,253 | 8,336 | 82.80 | no |
| producer | CAP | 512 | 100 | 2,156 | 1,960 | 0.909 | yes | 627,624 | 627,597 | -27.60 | yes |
| producer | CAP | 8,192 | 1.000 | 609.1 | 621.1 | 1.020 | yes | 23,697 | 23,725 | 27.60 | no |
| producer | CAP | 8,192 | 100 | 1,385 | 862.5 | 0.623 | yes | 2,174,800 | 2,174,800 | 0.000 | yes |
| producer | EricksonLopez | 512 | 1.000 | 642.2 | 191.6 | 0.298 | no | 6,330 | 6,395 | 64.40 | yes |
| producer | EricksonLopez | 512 | 100 | 25,400 | 24,626 | 0.970 | no | 93,497 | 93,516 | 18.40 | yes |
| producer | EricksonLopez | 8,192 | 1.000 | 605.5 | 600.7 | 0.992 | no | 14,010 | 14,010 | 0.000 | yes |
| producer | EricksonLopez | 8,192 | 100 | 6,576 | 6,879 | 1.046 | no | 861,492 | 861,492 | 0.000 | yes |
| producer | MassTransit | 512 | 1.000 | 416.4 | 409.0 | 0.982 | yes | 114,359 | 114,408 | 49.20 | no |
| producer | MassTransit | 512 | 100 | 8,540 | 9,579 | 1.122 | no | 3,610,490 | 3,610,660 | 169.2 | no |
| producer | MassTransit | 8,192 | 1.000 | 381.6 | 393.1 | 1.030 | yes | 129,859 | 129,908 | 49.20 | yes |
| producer | MassTransit | 8,192 | 100 | 3,496 | 4,826 | 1.380 | no | 5,158,600 | 5,158,570 | -28.80 | yes |
| producer | Princz | 512 | 1.000 | 683.3 | 694.0 | 1.016 | yes | 1,690 | 1,751 | 61.20 | no |
| producer | Princz | 512 | 100 | 39,530 | 38,533 | 0.975 | yes | 1,681 | 1,626 | -55.20 | yes |
| producer | Princz | 8,192 | 1.000 | 679.3 | 671.7 | 0.989 | yes | 1,634 | 1,662 | 27.60 | no |
| producer | Princz | 8,192 | 100 | 4,250 | 11,726 | 2.759 | no | 1,626 | 1,626 | 0.000 | yes |
| producer | PrinczArray | 512 | 1.000 | 675.0 | 667.1 | 0.988 | yes | 1,976 | 1,968 | -7.600 | yes |
| producer | PrinczArray | 512 | 100 | 30,059 | 47,159 | 1.569 | no | 1,958 | 1,932 | -26 | no |
| producer | PrinczArray | 8,192 | 1.000 | 616.4 | 635.8 | 1.031 | yes | 1,968 | 1,932 | -36.80 | yes |
| producer | PrinczArray | 8,192 | 100 | 1,317 | 9,905 | 7.520 | no | 1,904 | 1,904 | 0.000 | yes |
| producer | PrinczArrayOneTrip | 512 | 1.000 | 221.8 | 828.0 | 3.734 | yes | 1,632 | 1,624 | -7.600 | yes |
| producer | PrinczArrayOneTrip | 512 | 100 | 53,440 | 33,786 | 0.632 | no | 1,768 | 1,633 | -134.8 | yes |
| producer | PrinczArrayOneTrip | 8,192 | 1.000 | 755.6 | 221.0 | 0.293 | yes | 1,624 | 1,633 | 9.200 | yes |
| producer | PrinczArrayOneTrip | 8,192 | 100 | 8,799 | 1,457 | 0.166 | no | 1,632 | 1,624 | -7.600 | yes |
| producer | PrinczCopy | 512 | 1.000 | 585.9 | 592.0 | 1.010 | yes | 2,964 | 2,964 | 0.000 | yes |
| producer | PrinczCopy | 512 | 100 | 44,471 | 43,876 | 0.987 | yes | 2,964 | 2,973 | 9.200 | yes |
| producer | PrinczCopy | 8,192 | 1.000 | 527.9 | 536.7 | 1.017 | yes | 2,992 | 2,973 | -18.40 | yes |
| producer | PrinczCopy | 8,192 | 100 | 4,067 | 10,354 | 2.546 | no | 2,964 | 2,992 | 28.40 | no |
| producer | PrinczOneTrip | 512 | 1.000 | 878.9 | 859.4 | 0.978 | yes | 1,345 | 1,336 | -9.200 | yes |
| producer | PrinczOneTrip | 512 | 100 | 30,925 | 30,133 | 0.974 | yes | 1,364 | 1,352 | -11.60 | yes |
| producer | PrinczOneTrip | 8,192 | 1.000 | 495.0 | 831.5 | 1.680 | yes | 1,336 | 1,336 | 0.000 | yes |
| producer | PrinczOneTrip | 8,192 | 100 | 1,220 | 4,542 | 3.722 | no | 1,346 | 1,354 | 8.000 | yes |
| producer | SlimMessageBus | 512 | 1.000 | 682.3 | 667.7 | 0.979 | yes | 8,719 | 8,682 | -36.80 | yes |
| producer | SlimMessageBus | 512 | 100 | 2,449 | 1,995 | 0.815 | no | 578,932 | 578,941 | 9.200 | yes |
| producer | SlimMessageBus | 8,192 | 1.000 | 603.5 | 597.0 | 0.989 | yes | 16,372 | 16,390 | 18.40 | yes |
| producer | SlimMessageBus | 8,192 | 100 | 1,948 | 1,332 | 0.684 | no | 1,346,950 | 1,346,940 | -5.600 | yes |
| producer | Wolverine | 512 | 1.000 | 175.2 | 683.1 | 3.900 | yes | 10,239 | 10,239 | 0.000 | yes |
| producer | Wolverine | 512 | 100 | 16,054 | 30,371 | 1.892 | no | 729,864 | 729,877 | 12.80 | yes |
| producer | Wolverine | 8,192 | 1.000 | 633.9 | 625.5 | 0.987 | yes | 33,270 | 33,270 | 0.000 | yes |
| producer | Wolverine | 8,192 | 100 | 1,870 | 8,853 | 4.735 | no | 3,033,980 | 3,033,980 | 0.000 | yes |
| producer | Wolverine-native-publish | 512 | 1.000 | 683.2 | 673.9 | 0.986 | yes | 11,458 | 11,503 | 45.20 | no |
| producer | Wolverine-native-publish | 512 | 100 | 2,619 | 2,591 | 0.989 | yes | 1,021,790 | 1,021,770 | -15.20 | yes |
| producer | Wolverine-native-publish | 8,192 | 1.000 | 604.5 | 624.3 | 1.033 | no | 34,489 | 34,498 | 9.200 | yes |
| producer | Wolverine-native-publish | 8,192 | 100 | 1,972 | 1,973 | 1.000 | yes | 3,325,790 | 3,325,780 | -9.200 | yes |
| producer | Wolverine-native-publish-batched | 512 | 1.000 | 677.1 | 683.7 | 1.010 | yes | 11,356 | 11,338 | -18.40 | yes |
| producer | Wolverine-native-publish-batched | 512 | 100 | 24,808 | 30,743 | 1.239 | yes | 786,153 | 786,140 | -12.80 | yes |
| producer | Wolverine-native-publish-batched | 8,192 | 1.000 | 619.7 | 626.8 | 1.011 | yes | 34,341 | 34,341 | 0.000 | yes |
| producer | Wolverine-native-publish-batched | 8,192 | 100 | 5,611 | 9,278 | 1.654 | no | 3,090,170 | 3,090,180 | 9.200 | yes |
| producer | Wolverine-native-store-batch | 512 | 1.000 | 809.0 | 785.8 | 0.971 | no | 9,324 | 9,333 | 9.200 | yes |
| producer | Wolverine-native-store-batch | 512 | 100 | 46,543 | 47,234 | 1.015 | yes | 322,277 | 322,296 | 18.40 | yes |
| producer | Wolverine-native-store-batch | 8,192 | 1.000 | 741.5 | 745.6 | 1.005 | yes | 32,364 | 32,364 | 0.000 | yes |
| producer | Wolverine-native-store-batch | 8,192 | 100 | 5,612 | 7,547 | 1.345 | no | 2,626,160 | 2,626,160 | 0.000 | yes |
| publishers | Confluent.Kafka-confirmed-raw-batch-p16 | 512 | 1.000 | 64.42 | 64.70 | 1.004 | yes | 2,008 | 2,028 | 20 | yes |
| publishers | Confluent.Kafka-confirmed-raw-batch-p16 | 512 | 100 | 916.9 | 919.0 | 1.002 | yes | 192,246 | 192,108 | -138.4 | yes |
| publishers | Confluent.Kafka-confirmed-raw-batch-p16 | 8,192 | 1.000 | 64.55 | 64.23 | 0.995 | yes | 9,688 | 9,688 | 0.000 | yes |
| publishers | Confluent.Kafka-confirmed-raw-batch-p16 | 8,192 | 100 | 919.2 | 920.8 | 1.002 | yes | 960,290 | 960,185 | -104.8 | yes |
| publishers | Confluent.Kafka-confirmed-raw-batch-p16 | 51,200 | 1.000 | 65.99 | 65.99 | 1.000 | yes | 52,696 | 52,696 | 0.000 | yes |
| publishers | Confluent.Kafka-confirmed-raw-batch-p16 | 51,200 | 100 | 927.4 | 927.9 | 1.001 | yes | 5,261,040 | 5,261,040 | 2.400 | yes |
| publishers | Confluent.Kafka-confirmed-raw-fsync-batch-p16 | 512 | 1.000 | 64.75 | 45.88 | 0.709 | no | 2,016 | 2,016 | 0.000 | yes |
| publishers | Confluent.Kafka-confirmed-raw-fsync-batch-p16 | 512 | 100 | 921.7 | 724.4 | 0.786 | no | 192,967 | 192,888 | -79.20 | yes |
| publishers | Confluent.Kafka-confirmed-raw-fsync-batch-p16 | 8,192 | 1.000 | 64.33 | 45.38 | 0.705 | no | 9,716 | 9,696 | -20 | yes |
| publishers | Confluent.Kafka-confirmed-raw-fsync-batch-p16 | 8,192 | 100 | 921.1 | 541.3 | 0.588 | no | 960,910 | 960,997 | 86.40 | yes |
| publishers | Confluent.Kafka-confirmed-raw-fsync-batch-p16 | 51,200 | 1.000 | 66.04 | 40.21 | 0.609 | no | 52,704 | 52,724 | 20 | yes |
| publishers | Confluent.Kafka-confirmed-raw-fsync-batch-p16 | 51,200 | 100 | 927.6 | 326.6 | 0.352 | yes | 5,261,840 | 5,261,820 | -20 | yes |
| publishers | Confluent.Kafka-confirmed-raw-linger0-batch-p16 | 512 | 1.000 | 2,227 | 2,059 | 0.925 | no | 2,024 | 2,024 | 0.000 | yes |
| publishers | Confluent.Kafka-confirmed-raw-linger0-batch-p16 | 512 | 100 | 16,817 | 16,310 | 0.970 | yes | 193,710 | 193,767 | 56.80 | yes |
| publishers | Confluent.Kafka-confirmed-raw-linger0-batch-p16 | 8,192 | 1.000 | 1,871 | 1,772 | 0.947 | no | 9,704 | 9,704 | 0.000 | yes |
| publishers | Confluent.Kafka-confirmed-raw-linger0-batch-p16 | 8,192 | 100 | 9,030 | 1,149 | 0.127 | no | 961,718 | 961,710 | -7.200 | yes |
| publishers | Confluent.Kafka-confirmed-raw-linger0-batch-p16 | 51,200 | 1.000 | 1,178 | 1,169 | 0.992 | yes | 52,712 | 52,712 | 0.000 | yes |
| publishers | Confluent.Kafka-confirmed-raw-linger0-batch-p16 | 51,200 | 100 | 2,878 | 1,227 | 0.426 | no | 5,262,640 | 5,262,630 | -12.80 | yes |
| publishers | Confluent.Kafka-confirmed-raw-linger0-p16 | 512 | 1.000 | 2,157 | 2,199 | 1.019 | yes | 2,008 | 2,008 | 0.000 | yes |
| publishers | Confluent.Kafka-confirmed-raw-linger0-p16 | 512 | 100 | 17,887 | 17,322 | 0.968 | yes | 195,403 | 195,346 | -57.60 | yes |
| publishers | Confluent.Kafka-confirmed-raw-linger0-p16 | 8,192 | 1.000 | 1,827 | 1,779 | 0.974 | yes | 9,708 | 9,688 | -20 | yes |
| publishers | Confluent.Kafka-confirmed-raw-linger0-p16 | 8,192 | 100 | 1,902 | 854.3 | 0.449 | yes | 963,310 | 963,426 | 115.2 | no |
| publishers | Confluent.Kafka-confirmed-raw-linger0-p16 | 51,200 | 1.000 | 1,190 | 1,215 | 1.021 | yes | 52,696 | 52,696 | 0.000 | yes |
| publishers | Confluent.Kafka-confirmed-raw-linger0-p16 | 51,200 | 100 | 814.8 | 1,311 | 1.609 | yes | 5,264,240 | 5,264,240 | 2.400 | yes |
| publishers | Confluent.Kafka-confirmed-raw-p16 | 512 | 1.000 | 64.33 | 64.12 | 0.997 | yes | 1,992 | 2,012 | 20 | yes |
| publishers | Confluent.Kafka-confirmed-raw-p16 | 512 | 100 | 917.6 | 922.0 | 1.005 | no | 193,746 | 193,766 | 20 | yes |
| publishers | Confluent.Kafka-confirmed-raw-p16 | 8,192 | 1.000 | 64.46 | 64.67 | 1.003 | yes | 9,672 | 9,672 | 0.000 | yes |
| publishers | Confluent.Kafka-confirmed-raw-p16 | 8,192 | 100 | 923.5 | 927.6 | 1.004 | yes | 961,835 | 961,807 | -28 | yes |
| publishers | Confluent.Kafka-confirmed-raw-p16 | 51,200 | 1.000 | 65.21 | 65.37 | 1.002 | yes | 52,680 | 52,680 | 0.000 | yes |
| publishers | Confluent.Kafka-confirmed-raw-p16 | 51,200 | 100 | 928.2 | 924.6 | 0.996 | yes | 5,262,800 | 5,262,740 | -59.20 | yes |
| publishers | Confluent.Kafka-confirmed-raw-p64 | 512 | 1.000 | 63.93 | 64.07 | 1.002 | yes | 1,992 | 1,992 | 0.000 | yes |
| publishers | Confluent.Kafka-confirmed-raw-p64 | 512 | 100 | 3,211 | 3,224 | 1.004 | yes | 193,918 | 193,846 | -72.80 | yes |
| publishers | Confluent.Kafka-confirmed-raw-p64 | 8,192 | 1.000 | 64.73 | 65.11 | 1.006 | yes | 9,692 | 9,692 | 0.000 | yes |
| publishers | Confluent.Kafka-confirmed-raw-p64 | 8,192 | 100 | 3,243 | 3,225 | 0.994 | yes | 962,056 | 961,788 | -268 | yes |
| publishers | Confluent.Kafka-confirmed-raw-p64 | 51,200 | 1.000 | 66.46 | 65.69 | 0.988 | no | 52,680 | 52,680 | 0.000 | yes |
| publishers | Confluent.Kafka-confirmed-raw-p64 | 51,200 | 100 | 2,676 | 1,219 | 0.455 | yes | 5,262,790 | 5,262,790 | -4.000 | yes |
| publishers | Dekaf-confirmed-raw-batch-p16 | 512 | 1.000 | 2,101 | 2,418 | 1.151 | no | 1,784 | 1,692 | -92 | yes |
| publishers | Dekaf-confirmed-raw-batch-p16 | 512 | 100 | 14,859 | 15,328 | 1.032 | no | 149,876 | 150,128 | 252 | no |
| publishers | Dekaf-confirmed-raw-batch-p16 | 8,192 | 1.000 | 1,922 | 1,869 | 0.972 | yes | 9,372 | 9,352 | -20 | yes |
| publishers | Dekaf-confirmed-raw-batch-p16 | 8,192 | 100 | 9,401 | 9,455 | 1.006 | yes | 918,279 | 918,250 | -29.60 | yes |
| publishers | Dekaf-confirmed-raw-batch-p16 | 51,200 | 1.000 | 1,270 | 1,280 | 1.008 | yes | 52,380 | 52,472 | 92 | yes |
| publishers | Dekaf-confirmed-raw-batch-p16 | 51,200 | 100 | 1,830 | 2,817 | 1.540 | no | 5,219,310 | 5,219,410 | 98.40 | yes |
| publishers | Dekaf-confirmed-raw-linger5-batch-p16 | 512 | 1.000 | 2,084 | 2,099 | 1.007 | yes | 1,688 | 1,932 | 244 | yes |
| publishers | Dekaf-confirmed-raw-linger5-batch-p16 | 512 | 100 | 29,626 | 25,751 | 0.869 | no | 146,208 | 146,196 | -12 | yes |
| publishers | Dekaf-confirmed-raw-linger5-batch-p16 | 8,192 | 1.000 | 1,800 | 1,769 | 0.983 | yes | 9,500 | 9,592 | 92 | yes |
| publishers | Dekaf-confirmed-raw-linger5-batch-p16 | 8,192 | 100 | 12,980 | 12,749 | 0.982 | no | 914,118 | 914,130 | 12 | yes |
| publishers | Dekaf-confirmed-raw-linger5-batch-p16 | 51,200 | 1.000 | 1,237 | 1,308 | 1.057 | no | 52,712 | 52,376 | -336 | yes |
| publishers | Dekaf-confirmed-raw-linger5-batch-p16 | 51,200 | 100 | 2,787 | 2,686 | 0.964 | yes | 5,215,150 | 5,215,330 | 176 | yes |
| publishers | Dekaf-confirmed-raw-linger5-fsync-batch-p16 | 512 | 1.000 | 387.8 | 395.2 | 1.019 | yes | 1,704 | 1,816 | 112 | yes |
| publishers | Dekaf-confirmed-raw-linger5-fsync-batch-p16 | 512 | 100 | 4,388 | 4,397 | 1.002 | yes | 147,796 | 147,796 | 0.000 | yes |
| publishers | Dekaf-confirmed-raw-linger5-fsync-batch-p16 | 8,192 | 1.000 | 287.6 | 289.3 | 1.006 | yes | 9,496 | 9,496 | 0.000 | yes |
| publishers | Dekaf-confirmed-raw-linger5-fsync-batch-p16 | 8,192 | 100 | 3,480 | 3,547 | 1.019 | yes | 915,818 | 915,836 | 17.60 | yes |
| publishers | Dekaf-confirmed-raw-linger5-fsync-batch-p16 | 51,200 | 1.000 | 264.2 | 168.3 | 0.637 | yes | 52,504 | 52,392 | -112 | yes |
| publishers | Dekaf-confirmed-raw-linger5-fsync-batch-p16 | 51,200 | 100 | 808.9 | 965.5 | 1.194 | no | 5,216,840 | 5,216,760 | -80.80 | yes |
| publishers | Dekaf-confirmed-raw-linger5-p16 | 512 | 1.000 | 2,053 | 2,294 | 1.117 | no | 1,904 | 1,680 | -224 | yes |
| publishers | Dekaf-confirmed-raw-linger5-p16 | 512 | 100 | 1,070 | 1,070 | 1.000 | yes | 181,018 | 180,862 | -156 | yes |
| publishers | Dekaf-confirmed-raw-linger5-p16 | 8,192 | 1.000 | 1,866 | 1,662 | 0.891 | yes | 9,360 | 9,584 | 224 | yes |
| publishers | Dekaf-confirmed-raw-linger5-p16 | 8,192 | 100 | 785.9 | 1,074 | 1.367 | no | 950,304 | 950,123 | -180.8 | yes |
| publishers | Dekaf-confirmed-raw-linger5-p16 | 51,200 | 1.000 | 1,201 | 1,265 | 1.053 | no | 52,502 | 52,592 | 89.60 | yes |
| publishers | Dekaf-confirmed-raw-linger5-p16 | 51,200 | 100 | 1,013 | 1,082 | 1.068 | no | 5,251,600 | 5,251,710 | 103.2 | yes |
| publishers | Dekaf-confirmed-raw-p16 | 512 | 1.000 | 2,210 | 2,153 | 0.974 | yes | 1,888 | 1,684 | -204 | yes |
| publishers | Dekaf-confirmed-raw-p16 | 512 | 100 | 16,578 | 15,470 | 0.933 | yes | 176,648 | 174,156 | -2,492 | yes |
| publishers | Dekaf-confirmed-raw-p16 | 8,192 | 1.000 | 1,690 | 1,732 | 1.025 | yes | 9,456 | 9,568 | 112 | yes |
| publishers | Dekaf-confirmed-raw-p16 | 8,192 | 100 | 1,383 | 3,940 | 2.849 | no | 948,202 | 947,238 | -964.8 | yes |
| publishers | Dekaf-confirmed-raw-p16 | 51,200 | 1.000 | 1,235 | 1,176 | 0.953 | yes | 52,352 | 52,352 | 0.000 | yes |
| publishers | Dekaf-confirmed-raw-p16 | 51,200 | 100 | 1,296 | 1,416 | 1.093 | yes | 5,251,610 | 5,251,780 | 170.4 | yes |
| publishers | Dekaf-confirmed-raw-p64 | 512 | 1.000 | 2,243 | 2,247 | 1.002 | yes | 1,776 | 1,776 | 0.000 | yes |
| publishers | Dekaf-confirmed-raw-p64 | 512 | 100 | 45,831 | 41,343 | 0.902 | yes | 187,263 | 187,514 | 250.4 | no |
| publishers | Dekaf-confirmed-raw-p64 | 8,192 | 1.000 | 1,925 | 1,823 | 0.947 | no | 9,456 | 9,568 | 112 | yes |
| publishers | Dekaf-confirmed-raw-p64 | 8,192 | 100 | 7,086 | 7,907 | 1.116 | yes | 956,806 | 956,704 | -102.4 | yes |
| publishers | Dekaf-confirmed-raw-p64 | 51,200 | 1.000 | 1,222 | 1,221 | 0.999 | yes | 52,374 | 52,464 | 89.60 | yes |
| publishers | Dekaf-confirmed-raw-p64 | 51,200 | 100 | 2,669 | 3,204 | 1.200 | yes | 5,256,900 | 5,253,690 | -3,215 | no |
| publishers | MassTransit-confirmed-envelope-p4 | 512 | 1.000 | 866.5 | 876.4 | 1.011 | yes | 27,440 | 27,440 | 0.000 | yes |
| publishers | MassTransit-confirmed-envelope-p4 | 512 | 100 | 2,886 | 2,859 | 0.991 | yes | 2,682,100 | 2,701,200 | 19,097 | no |
| publishers | MassTransit-confirmed-envelope-p4 | 8,192 | 1.000 | 1,227 | 1,191 | 0.970 | no | 88,432 | 88,496 | 64 | no |
| publishers | MassTransit-confirmed-envelope-p4 | 8,192 | 100 | 4,179 | 4,327 | 1.035 | yes | 8,821,220 | 8,827,660 | 6,443 | no |
| publishers | MassTransit-confirmed-envelope-p4 | 51,200 | 1.000 | 957.0 | 1,001 | 1.046 | yes | 434,034 | 434,124 | 89.60 | yes |
| publishers | MassTransit-confirmed-envelope-p4 | 51,200 | 100 | 2,293 | 2,436 | 1.062 | no | 43,244,200 | 43,252,900 | 8,719 | no |
| publishers | NATS.JetStream-confirmed-raw-p4 | 512 | 1.000 | 2,286 | 1,968 | 0.861 | no | 4,720 | 4,740 | 20 | yes |
| publishers | NATS.JetStream-confirmed-raw-p4 | 512 | 100 | 8,973 | 8,883 | 0.990 | yes | 449,481 | 449,614 | 132.8 | yes |
| publishers | NATS.JetStream-confirmed-raw-p4 | 8,192 | 1.000 | 1,902 | 1,893 | 0.995 | yes | 12,400 | 12,420 | 20 | yes |
| publishers | NATS.JetStream-confirmed-raw-p4 | 8,192 | 100 | 6,418 | 6,387 | 0.995 | yes | 1,221,820 | 1,223,580 | 1,756 | yes |
| publishers | NATS.JetStream-confirmed-raw-p4 | 51,200 | 1.000 | 1,244 | 1,327 | 1.066 | no | 55,408 | 55,526 | 118.4 | yes |
| publishers | RabbitMQ.AMQP.Client-confirmed-raw-p16 | 512 | 1.000 | 2,348 | 2,249 | 0.958 | yes | 4,234 | 4,475 | 240.8 | yes |
| publishers | RabbitMQ.AMQP.Client-confirmed-raw-p16 | 512 | 100 | 22,900 | 23,748 | 1.037 | yes | 355,411 | 356,002 | 590.4 | yes |
| publishers | RabbitMQ.AMQP.Client-confirmed-raw-p16 | 8,192 | 1.000 | 2,166 | 2,119 | 0.978 | yes | 11,938 | 12,057 | 118.4 | yes |
| publishers | RabbitMQ.AMQP.Client-confirmed-raw-p16 | 8,192 | 100 | 14,759 | 14,748 | 0.999 | yes | 1,140,180 | 1,136,010 | -4,167 | no |
| publishers | RabbitMQ.AMQP.Client-confirmed-raw-p16 | 51,200 | 1.000 | 1,498 | 1,462 | 0.976 | no | 54,933 | 54,933 | 0.000 | yes |
| publishers | RabbitMQ.AMQP.Client-confirmed-raw-p16 | 51,200 | 100 | 1,571 | 3,681 | 2.343 | no | 5,490,140 | 5,474,910 | -15,237 | no |
| publishers | RabbitMQ.AMQP.Client-confirmed-raw-p64 | 512 | 1.000 | 2,376 | 2,415 | 1.016 | yes | 4,160 | 4,338 | 178.4 | yes |
| publishers | RabbitMQ.AMQP.Client-confirmed-raw-p64 | 512 | 100 | 44,164 | 45,998 | 1.042 | no | 357,244 | 357,287 | 43.20 | yes |
| publishers | RabbitMQ.AMQP.Client-confirmed-raw-p64 | 8,192 | 1.000 | 2,064 | 1,979 | 0.959 | yes | 12,155 | 12,037 | -118.4 | yes |
| publishers | RabbitMQ.AMQP.Client-confirmed-raw-p64 | 8,192 | 100 | 8,475 | 7,314 | 0.863 | yes | 1,140,500 | 1,139,010 | -1,494 | yes |
| publishers | RabbitMQ.AMQP.Client-confirmed-raw-p64 | 51,200 | 1.000 | 1,620 | 1,716 | 1.059 | no | 54,996 | 55,068 | 72 | yes |
| publishers | RabbitMQ.AMQP.Client-confirmed-raw-p64 | 51,200 | 100 | 804.6 | 965.6 | 1.200 | yes | 5,465,250 | 5,464,130 | -1,121 | yes |
| publishers | RabbitMQ.Client-confirmed-raw-batch-p16 | 512 | 1.000 | 2,413 | 2,393 | 0.992 | yes | 1,044 | 1,044 | 0.000 | yes |
| publishers | RabbitMQ.Client-confirmed-raw-batch-p16 | 512 | 100 | 21,867 | 22,894 | 1.047 | yes | 74,409 | 74,712 | 303.2 | no |
| publishers | RabbitMQ.Client-confirmed-raw-batch-p16 | 8,192 | 1.000 | 2,116 | 2,083 | 0.984 | yes | 1,142 | 1,251 | 108.8 | yes |
| publishers | RabbitMQ.Client-confirmed-raw-batch-p16 | 8,192 | 100 | 10,770 | 10,519 | 0.977 | yes | 79,355 | 78,885 | -470.4 | yes |
| publishers | RabbitMQ.Client-confirmed-raw-batch-p16 | 51,200 | 1.000 | 1,388 | 1,460 | 1.052 | no | 1,431 | 1,371 | -60 | yes |
| publishers | RabbitMQ.Client-confirmed-raw-batch-p16 | 51,200 | 100 | 2,841 | 2,989 | 1.052 | yes | 88,168 | 82,395 | -5,773 | no |
| publishers | RabbitMQ.Client-confirmed-raw-p16 | 512 | 1.000 | 2,357 | 2,297 | 0.975 | yes | 1,004 | 1,062 | 58.40 | yes |
| publishers | RabbitMQ.Client-confirmed-raw-p16 | 512 | 100 | 15,085 | 21,759 | 1.442 | yes | 77,558 | 77,917 | 359.2 | yes |
| publishers | RabbitMQ.Client-confirmed-raw-p16 | 8,192 | 1.000 | 2,111 | 2,117 | 1.003 | yes | 1,099 | 1,196 | 96.80 | yes |
| publishers | RabbitMQ.Client-confirmed-raw-p16 | 8,192 | 100 | 7,599 | 6,382 | 0.840 | yes | 84,584 | 83,812 | -772 | yes |
| publishers | RabbitMQ.Client-confirmed-raw-p16 | 51,200 | 1.000 | 1,285 | 1,412 | 1.099 | no | 1,468 | 1,334 | -133.6 | yes |
| publishers | RabbitMQ.Client-confirmed-raw-p16 | 51,200 | 100 | 2,829 | 1,730 | 0.611 | no | 91,553 | 93,211 | 1,658 | yes |
| publishers | RabbitMQ.Client-confirmed-raw-p4 | 512 | 1.000 | 2,458 | 2,500 | 1.017 | yes | 1,122 | 1,004 | -118.4 | no |
| publishers | RabbitMQ.Client-confirmed-raw-p4 | 512 | 100 | 8,020 | 7,700 | 0.960 | no | 88,861 | 88,790 | -70.40 | yes |
| publishers | RabbitMQ.Client-confirmed-raw-p4 | 8,192 | 1.000 | 2,096 | 2,109 | 1.006 | yes | 1,062 | 1,179 | 116.8 | yes |
| publishers | RabbitMQ.Client-confirmed-raw-p4 | 8,192 | 100 | 5,740 | 5,285 | 0.921 | yes | 94,693 | 93,830 | -862.4 | yes |
| publishers | RabbitMQ.Client-confirmed-raw-p4 | 51,200 | 1.000 | 1,168 | 1,499 | 1.283 | no | 1,330 | 1,343 | 13.60 | yes |
| publishers | RabbitMQ.Client-confirmed-raw-p4 | 51,200 | 100 | 2,845 | 2,866 | 1.007 | yes | 94,254 | 94,182 | -72 | yes |
| publishers | RabbitMQ.Client-confirmed-raw-p64 | 512 | 1.000 | 2,410 | 2,440 | 1.012 | no | 984 | 1,044 | 60 | yes |
| publishers | RabbitMQ.Client-confirmed-raw-p64 | 512 | 100 | 22,072 | 14,242 | 0.645 | yes | 75,033 | 73,852 | -1,181 | no |
| publishers | RabbitMQ.Client-confirmed-raw-p64 | 8,192 | 1.000 | 2,086 | 2,069 | 0.992 | yes | 1,086 | 1,216 | 130.4 | yes |
| publishers | RabbitMQ.Client-confirmed-raw-p64 | 8,192 | 100 | 10,438 | 8,981 | 0.860 | yes | 79,687 | 80,852 | 1,165 | yes |
| publishers | RabbitMQ.Client-confirmed-raw-p64 | 51,200 | 1.000 | 1,378 | 1,396 | 1.013 | yes | 1,270 | 1,230 | -40 | yes |
| publishers | RabbitMQ.Client-confirmed-raw-p64 | 51,200 | 100 | 2,688 | 2,242 | 0.834 | no | 80,798 | 92,485 | 11,687 | no |
| publishers | RabbitMQ.Client-confirmed-raw-zerocopy-batch-p16 | 512 | 1.000 | 2,292 | 2,483 | 1.083 | yes | 1,076 | 1,076 | 0.000 | yes |
| publishers | RabbitMQ.Client-confirmed-raw-zerocopy-batch-p16 | 512 | 100 | 22,585 | 18,282 | 0.809 | yes | 74,646 | 74,654 | 7.200 | yes |
| publishers | RabbitMQ.Client-confirmed-raw-zerocopy-batch-p16 | 8,192 | 1.000 | 2,138 | 1,937 | 0.906 | no | 1,330 | 1,094 | -235.2 | yes |
| publishers | RabbitMQ.Client-confirmed-raw-zerocopy-batch-p16 | 8,192 | 100 | 7,390 | 10,006 | 1.354 | no | 80,937 | 79,556 | -1,381 | no |
| publishers | RabbitMQ.Client-confirmed-raw-zerocopy-batch-p16 | 51,200 | 1.000 | 1,563 | 1,212 | 0.776 | no | 1,422 | 1,283 | -138.4 | yes |
| publishers | RabbitMQ.Client-confirmed-raw-zerocopy-batch-p16 | 51,200 | 100 | 3,420 | 2,751 | 0.804 | no | 92,434 | 88,187 | -4,246 | no |
| publishers | RabbitMQ.Client-confirmed-raw-zerocopy-p16 | 512 | 1.000 | 2,320 | 2,451 | 1.057 | yes | 1,053 | 1,156 | 103.2 | yes |
| publishers | RabbitMQ.Client-confirmed-raw-zerocopy-p16 | 512 | 100 | 21,581 | 20,831 | 0.965 | no | 78,215 | 77,901 | -314.4 | no |
| publishers | RabbitMQ.Client-confirmed-raw-zerocopy-p16 | 8,192 | 1.000 | 2,174 | 2,098 | 0.965 | yes | 1,293 | 1,248 | -44.80 | yes |
| publishers | RabbitMQ.Client-confirmed-raw-zerocopy-p16 | 8,192 | 100 | 9,044 | 7,205 | 0.797 | no | 84,645 | 83,730 | -914.4 | yes |
| publishers | RabbitMQ.Client-confirmed-raw-zerocopy-p16 | 51,200 | 1.000 | 1,504 | 1,287 | 0.856 | no | 1,283 | 1,297 | 13.60 | yes |
| publishers | RabbitMQ.Client-confirmed-raw-zerocopy-p16 | 51,200 | 100 | 3,311 | 3,038 | 0.918 | yes | 93,184 | 88,441 | -4,743 | no |
| read | EricksonLopez | 512 | 1.000 | 586.4 | 583.1 | 0.994 | yes | 6,315 | 6,335 | 20 | yes |
| read | EricksonLopez | 512 | 100 | 19,640 | 24,962 | 1.271 | yes | 88,454 | 88,469 | 14.40 | yes |
| read | EricksonLopez | 8,192 | 1.000 | 575.5 | 280.2 | 0.487 | yes | 13,979 | 13,965 | -14.40 | yes |
| read | EricksonLopez | 8,192 | 100 | 7,179 | 6,605 | 0.920 | yes | 871,843 | 871,796 | -47.20 | yes |
| read | MassTransit-replica | 512 | 1.000 | 342.8 | 342.2 | 0.998 | yes | 118,610 | 118,585 | -24.80 | yes |
| read | MassTransit-replica | 512 | 100 | 33,820 | 34,233 | 1.012 | yes | 566,573 | 566,132 | -440.8 | yes |
| read | MassTransit-replica | 8,192 | 1.000 | 421.2 | 435.1 | 1.033 | yes | 127,559 | 127,485 | -74.40 | yes |
| read | MassTransit-replica | 8,192 | 100 | 12,253 | 12,741 | 1.040 | yes | 2,119,540 | 2,119,690 | 149.6 | yes |
| read | Princz | 512 | 1.000 | 2,230 | 2,140 | 0.959 | no | 1,502 | 1,447 | -55.20 | yes |
| read | Princz | 512 | 100 | 132,275 | 146,323 | 1.106 | yes | 1,827 | 1,401 | -426.4 | yes |
| read | Princz | 8,192 | 1.000 | 1,741 | 1,816 | 1.043 | yes | 1,165 | 1,183 | 18.40 | yes |
| read | Princz | 8,192 | 100 | 13,804 | 18,888 | 1.368 | no | 32,081 | 26,252 | -5,829 | no |
| read | Princz-asynccommit | 512 | 1.000 | 2,093 | 2,078 | 0.993 | yes | 1,466 | 1,521 | 55.20 | yes |
| read | Princz-asynccommit | 512 | 100 | 141,233 | 139,307 | 0.986 | yes | 2,014 | 1,938 | -76 | yes |
| read | Princz-asynccommit | 8,192 | 1.000 | 1,681 | 1,775 | 1.055 | yes | 1,203 | 1,099 | -104 | no |
| read | Princz-asynccommit | 8,192 | 100 | 17,869 | 18,330 | 1.026 | yes | 26,473 | 25,858 | -615.2 | yes |
| read | Princz-delete | 512 | 1.000 | 2,105 | 2,196 | 1.043 | yes | 1,521 | 1,484 | -36.80 | yes |
| read | Princz-delete | 512 | 100 | 138,818 | 146,722 | 1.057 | yes | 1,832 | 1,948 | 116 | yes |
| read | Princz-delete | 8,192 | 1.000 | 1,717 | 1,808 | 1.053 | yes | 1,173 | 1,165 | -8.000 | yes |
| read | Princz-delete | 8,192 | 100 | 13,596 | 18,848 | 1.386 | no | 32,746 | 25,658 | -7,087 | no |
| read | Princz-deleteinline | 512 | 1.000 | 2,164 | 2,158 | 0.998 | yes | 1,484 | 1,473 | -11.20 | yes |
| read | Princz-deleteinline | 512 | 100 | 143,959 | 144,770 | 1.006 | yes | 1,750 | 1,806 | 56.80 | yes |
| read | Princz-deleteinline | 8,192 | 1.000 | 1,767 | 1,751 | 0.991 | yes | 1,089 | 1,173 | 84 | yes |
| read | Princz-deleteinline | 8,192 | 100 | 13,812 | 18,950 | 1.372 | no | 32,266 | 25,510 | -6,756 | no |
| read | Princz-plainsource | 512 | 1.000 | 2,138 | 2,145 | 1.004 | yes | 1,660 | 1,574 | -85.60 | yes |
| read | Princz-plainsource | 512 | 100 | 148,131 | 144,928 | 0.978 | yes | 1,557 | 1,822 | 264.8 | no |
| read | Princz-plainsource | 8,192 | 1.000 | 1,837 | 1,827 | 0.995 | yes | 1,321 | 1,208 | -112.8 | yes |
| read | Princz-plainsource | 8,192 | 100 | 19,893 | 17,246 | 0.867 | yes | 23,818 | 25,030 | 1,212 | yes |
| read | Princz-readbuffer | 512 | 1.000 | 2,016 | 2,186 | 1.084 | yes | 1,502 | 1,502 | 0.000 | yes |
| read | Princz-readbuffer | 512 | 100 | 146,075 | 137,775 | 0.943 | yes | 1,797 | 1,718 | -79.20 | yes |
| read | Princz-readbuffer | 8,192 | 1.000 | 1,753 | 1,709 | 0.975 | yes | 1,127 | 1,325 | 197.6 | no |
| read | Princz-readbuffer | 8,192 | 100 | 15,641 | 15,094 | 0.965 | yes | 31,027 | 31,058 | 31.20 | yes |
| read | Princz-split | 512 | 1.000 | 1,904 | 1,974 | 1.037 | no | 1,502 | 1,502 | 0.000 | yes |
| read | Princz-split | 512 | 100 | 112,221 | 124,196 | 1.107 | yes | 2,278 | 1,972 | -306.4 | no |
| read | Princz-split | 8,192 | 1.000 | 1,674 | 1,752 | 1.047 | yes | 900 | 881.6 | -18.40 | yes |
| read | Princz-split | 8,192 | 100 | 13,096 | 16,729 | 1.278 | no | 33,677 | 27,778 | -5,898 | no |
| read | SlimMessageBus | 512 | 1.000 | 704.2 | 681.5 | 0.968 | yes | 5,572 | 5,681 | 108.8 | yes |
| read | SlimMessageBus | 512 | 100 | 42,828 | 42,386 | 0.990 | yes | 100,342 | 100,362 | 20 | yes |
| read | SlimMessageBus | 8,192 | 1.000 | 679.2 | 708.4 | 1.043 | no | 13,255 | 13,255 | 0.000 | yes |
| read | SlimMessageBus | 8,192 | 100 | 7,503 | 8,341 | 1.112 | yes | 878,292 | 877,834 | -458.4 | yes |
| read | Wolverine | 512 | 1.000 | 1,701 | 1,745 | 1.026 | yes | 6,622 | 6,641 | 18.40 | yes |
| read | Wolverine | 512 | 100 | 131,782 | 134,145 | 1.018 | yes | 283,854 | 283,873 | 18.40 | yes |
| read | Wolverine | 8,192 | 1.000 | 1,643 | 1,615 | 0.983 | yes | 21,877 | 21,932 | 55.20 | yes |
| read | Wolverine | 8,192 | 100 | 19,741 | 18,870 | 0.956 | yes | 1,828,920 | 1,829,090 | 165.6 | yes |
| read | Wolverine-asynccommit | 512 | 1.000 | 1,722 | 1,626 | 0.944 | yes | 6,495 | 6,550 | 55.20 | yes |
| read | Wolverine-asynccommit | 512 | 100 | 118,174 | 113,241 | 0.958 | yes | 284,040 | 284,022 | -18.40 | yes |
| read | Wolverine-asynccommit | 8,192 | 1.000 | 1,506 | 1,512 | 1.004 | yes | 21,772 | 21,805 | 32.80 | yes |
| read | Wolverine-asynccommit | 8,192 | 100 | 15,360 | 20,051 | 1.305 | no | 1,830,950 | 1,828,940 | -2,011 | no |

## R2. Comparison lanes, head 8d50e90 against base 6c89de5

**What was measured.** The same `run-ci.sh` lanes as R1, interleaved base (14:23 UTC), head (14:44), base2 (15:06), head2 (15:28). r2-head crashed in publishers (failure b), so it has producer, read, complete, process and 130 of 150 publisher cells. Four pairings exist for producer, read, complete, process and publishers (head/base, head2/base2, head/base2, head2/base); endtoend and inbox have only head2/base and head2/base2, so "every pairing" means two pairings there, which agree by chance half the time. All 418 cells exist on both sides: the base commit already had every row (no "new in head" and no "base only" rows), matching the 418 cells of `reports/r2-head-vs-base-compare.md`.

**Confound.** The base harness warms up with a fixed 50 operations per cell (`BrokerComparison.WarmUpOperations = 50`); head warms up by time (up to 10 s, U1, introduced in `aad4fe8`). So head and base differ in harness as well as in library for producer, publishers and endtoend. Time-of-run and warm-up are mixed in every throughput ratio of those lanes. Read/complete, process and inbox do not use `WarmUpAsync`.

**Drift (same build, different time).** Second noise estimate:

| pair | lane | cells | msg/s abs dev median % | msg/s p90 % | msg/s max % | B/op median % | B/op p90 % | B/op max % |
|---|---|---|---|---|---|---|---|---|
| base2/base | complete | 48 | 2.961 | 5.476 | 10.99 | 0.000 | 1.647 | 19.67 |
| base2/base | endtoend | 100 | 3.041 | 22.80 | 83.68 | 0.266 | 2.948 | 11.58 |
| base2/base | inbox-duplicate | 5 | 1.949 | 6.655 | 7.706 | 0.099 | 0.511 | 0.567 |
| base2/base | inbox-first | 5 | 3.370 | 4.794 | 5.648 | 0.097 | 0.458 | 0.620 |
| base2/base | process | 10 | 3.001 | 6.745 | 19.64 | 0.000 | 0.000 | 0.000 |
| base2/base | producer | 52 | 3.955 | 66.96 | 82.80 | 0.094 | 2.332 | 27.87 |
| base2/base | publishers | 150 | 4.090 | 34.70 | 1,097 | 0.206 | 6.081 | 22.53 |
| base2/base | read | 48 | 2.482 | 6.522 | 25.45 | 0.599 | 10.10 | 19.59 |
| head2/head | complete | 48 | 3.177 | 5.565 | 9.741 | 0.000 | 1.057 | 1.667 |
| head2/head | process | 10 | 1.237 | 5.010 | 9.806 | 0.000 | 0.255 | 2.551 |
| head2/head | producer | 52 | 4.966 | 141.2 | 429.4 | 0.098 | 0.844 | 2.583 |
| head2/head | publishers | 130 | 4.409 | 45.28 | 77.10 | 0.206 | 6.173 | 14.21 |
| head2/head | read | 48 | 3.003 | 7.269 | 34.89 | 1.488 | 8.611 | 23.72 |
| r3 base1355/base1327 | publishers | 74 | 3.489 | 27.57 | 42.48 | 0.170 | 4.186 | 10.55 |
| r3 head1406/head1336 | publishers | 138 | 3.109 | 33.96 | 302.1 | 0.104 | 2.953 | 39.85 |

**Per-lane summary.** `ratio` is head/base of the pooled medians (base = r2-base + r2-base2 samples, head = r2-head + r2-head2 samples).

| lane | cells | pairings | noise | aa_p90_pct | ratio_median | ratio_p10 | ratio_p90 | all_pairs_higher | all_pairs_lower | shown_higher | shown_lower | aa_alloc_p90_pct | alloc_delta_median_pct | alloc_all_lower | alloc_all_higher | alloc_shown_lower | alloc_shown_higher |
|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|
| complete | 48 | 4 | r1 A/A | 65.67 | 0.998 | 0.975 | 1.030 | 5 | 7 | 0 | 0 | 1.648 | 0.000 | 2 | 1 | 1 | 0 |
| endtoend | 100 | 2 | r2 base2/base drift | 22.80 | 1.016 | 0.940 | 1.118 | 45 | 25 | 5 | 4 | 2.948 | 0.023 | 29 | 44 | 6 | 1 |
| inbox-duplicate | 5 | 2 | r2 base2/base drift | 6.655 | 1.024 | 1.002 | 1.085 | 3 | 0 | 2 | 0 | 0.511 | 0.054 | 0 | 2 | 0 | 0 |
| inbox-first | 5 | 2 | r2 base2/base drift | 4.794 | 1.003 | 0.989 | 1.025 | 2 | 1 | 0 | 0 | 0.458 | 0.103 | 0 | 4 | 0 | 0 |
| process | 10 | 4 | r1 A/A | 4.317 | 1.006 | 0.978 | 1.583 | 3 | 1 | 3 | 1 | 0.000 | 0.000 | 0 | 0 | 0 | 0 |
| producer | 52 | 4 | r1 A/A | 173.8 | 1.005 | 0.807 | 1.190 | 13 | 9 | 0 | 0 | 1.297 | -0.000 | 11 | 10 | 4 | 0 |
| publishers | 150 | 4 | r1 A/A | 36.65 | 1.009 | 0.808 | 1.210 | 46 | 34 | 4 | 8 | 6.573 | -0.002 | 45 | 28 | 12 | 1 |
| read | 48 | 4 | r1 A/A | 28.59 | 1.014 | 0.968 | 1.051 | 14 | 8 | 1 | 0 | 17.52 | 0.014 | 4 | 6 | 1 | 0 |

28 of 418 cells are labelled "shown" for throughput and 26 for allocation. As a check of the rule's false-positive rate: rows of other libraries (EricksonLopez, MassTransit, SlimMessageBus, Wolverine, CAP; 118 cells), whose library code did not change between the trees, got 3 throughput labels (2.5%: endtoend Wolverine-native 512 B x 100 1.30x, process SlimMessageBus-replica 8192 B x 100 0.87x, process Wolverine-envelope 512 B x 100 1.42x) and 2 allocation labels (1.7%: complete EricksonLopez 512 B x 100 -226 B, -6.1%; endtoend MassTransit 8192 B x 1 +14.8 KB, +5.0%). The repository's own rows (300 cells) got 25 (8.3%) and 24 (8.0%). The process lane's A/A floor (4.3%, from 10 cells) is evidently too low to hold two third-party cells at 1.42x and 0.87x.

**Every cell labelled "shown" for throughput:**

| lane | row | payload_bytes | batch_size | base_msgs_median | base_msgs_min | base_msgs_max | head_msgs_median | head_msgs_min | head_msgs_max | pooled ratio | h/b | h2/b2 | h/b2 | h2/b | overlap | MWU p | msgs_label |
|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|
| endtoend | PrinczDispatcher-kafka-linger0-p16 | 8192 | 100 | 1,381 | 1,077 | 4,685 | 4,888 | 4,677 | 5,338 | 3.539 |  | 4.401 |  | 2.959 | yes | 0.048 | shown: head higher |
| endtoend | PrinczDispatcher-kafka-linger0-p16-batch | 512 | 100 | 12,964 | 12,201 | 13,562 | 9,810 | 8,107 | 12,464 | 0.757 |  | 0.760 |  | 0.754 | yes | 0.048 | shown: head lower |
| endtoend | PrinczDispatcher-kafka-linger0-p16-batch | 8192 | 100 | 5,985 | 5,741 | 6,284 | 4,543 | 4,270 | 5,064 | 0.759 |  | 0.784 |  | 0.733 | no | 0.024 | shown: head lower |
| endtoend | PrinczDispatcher-kafkadekaf-p16 | 8192 | 100 | 2,939 | 1,027 | 4,214 | 3,690 | 3,340 | 3,944 | 1.256 |  | 1.208 |  | 1.417 | yes | 0.167 | shown: head higher |
| endtoend | PrinczDispatcher-kafkadekaf-p16-batch | 512 | 100 | 11,488 | 11,365 | 11,573 | 7,190 | 5,120 | 11,641 | 0.626 |  | 0.626 |  | 0.626 | yes | 0.548 | shown: head lower |
| endtoend | PrinczDispatcher-kafkadekaf-p16-batch | 8192 | 100 | 4,643 | 4,248 | 5,424 | 5,867 | 5,675 | 6,022 | 1.264 |  | 1.094 |  | 1.363 | no | 0.024 | shown: head higher |
| endtoend | PrinczDispatcher-p64 | 512 | 100 | 22,732 | 16,243 | 23,256 | 15,528 | 15,117 | 22,925 | 0.683 |  | 0.682 |  | 0.890 | yes | 0.381 | shown: head lower |
| endtoend | PrinczDispatcher-p64-asynccommit | 8192 | 100 | 4,030 | 1,831 | 5,574 | 5,370 | 5,292 | 5,553 | 1.332 |  | 1.387 |  | 1.310 | yes | 0.167 | shown: head higher |
| endtoend | Wolverine-native | 512 | 100 | 669.2 | 298.8 | 837.0 | 867.3 | 863.5 | 874.1 | 1.296 |  | 2.783 |  | 1.039 | no | 0.024 | shown: head higher |
| inbox-duplicate | Princz-consumer-inmemory | 468 | 1 | 1,469 | 1,389 | 1,512 | 1,609 | 1,391 | 1,634 | 1.096 |  | 1.091 |  | 1.146 | yes | 0.381 | shown: head higher |
| inbox-duplicate | Princz-repository | 468 | 1 | 1,857 | 1,787 | 1,973 | 1,987 | 1,976 | 2,044 | 1.070 |  | 1.026 |  | 1.105 | no | 0.024 | shown: head higher |
| process | Princz | 512 | 100 | 4,482,370 | 3,439,200 | 4,662,030 | 6,793,220 | 4,784,070 | 6,945,940 | 1.516 | 1.534 | 1.498 | 1.487 | 1.545 | no | 0.002 | shown: head higher |
| process | Princz | 8192 | 100 | 1,763,540 | 1,719,380 | 1,984,640 | 3,864,930 | 3,394,820 | 3,930,010 | 2.192 | 2.249 | 2.151 | 2.180 | 2.220 | no | 0.002 | shown: head higher |
| process | SlimMessageBus-replica | 8192 | 100 | 925,683 | 772,968 | 1,620,210 | 808,027 | 786,269 | 976,736 | 0.873 | 0.961 | 0.799 | 0.803 | 0.956 | yes | 0.132 | shown: head lower |
| process | Wolverine-envelope | 512 | 100 | 762,113 | 728,272 | 1,181,920 | 1,085,430 | 715,612 | 1,169,000 | 1.424 | 1.337 | 1.551 | 1.412 | 1.468 | yes | 0.485 | shown: head higher |
| publishers | Confluent.Kafka-confirmed-raw-linger0-p16 | 8192 | 100 | 7,925 | 1,750 | 10,801 | 1,093 | 510.5 | 1,971 | 0.138 | 0.080 | 0.644 | 0.422 | 0.123 | yes | 0.009 | shown: head lower |
| publishers | Confluent.Kafka-confirmed-raw-linger0-p16 | 51200 | 100 | 2,547 | 1,162 | 3,318 | 980.6 | 719.4 | 1,648 | 0.385 | 0.245 | 0.595 | 0.474 | 0.308 | yes | 0.004 | shown: head lower |
| publishers | Dekaf-confirmed-raw-linger5-fsync-batch-p16 | 8192 | 100 | 3,629 | 2,703 | 3,671 | 2,174 | 709.6 | 3,517 | 0.599 | 0.966 | 0.229 | 0.971 | 0.227 | yes | 0.041 | shown: head lower |
| publishers | Dekaf-confirmed-raw-linger5-fsync-batch-p16 | 51200 | 100 | 1,852 | 1,768 | 1,864 | 913.9 | 591.6 | 1,280 | 0.493 | 0.361 | 0.642 | 0.362 | 0.640 | no | 0.002 | shown: head lower |
| publishers | Dekaf-confirmed-raw-p16 | 512 | 100 | 11,485 | 3,484 | 17,006 | 16,920 | 14,452 | 16,960 | 1.473 | 1.027 | 2.737 | 2.726 | 1.031 | yes | 0.180 | shown: head higher |
| publishers | NATS.JetStream-confirmed-raw-batch-p16 | 8192 | 100 | 10,691 | 2,399 | 12,562 | 2,324 | 2,281 | 13,880 | 0.217 |  | 0.204 |  | 0.270 | yes | 0.548 | shown: head lower |
| publishers | NATS.JetStream-confirmed-raw-p64 | 51200 | 100 | 2,775 | 2,523 | 2,970 | 1,371 | 1,364 | 2,528 | 0.494 |  | 0.470 |  | 0.539 | yes | 0.048 | shown: head lower |
| publishers | RabbitMQ.AMQP.Client-confirmed-raw-p64 | 8192 | 100 | 9,738 | 7,549 | 14,064 | 16,160 | 12,488 | 17,377 | 1.660 | 1.373 | 2.191 | 1.966 | 1.530 | yes | 0.004 | shown: head higher |
| publishers | RabbitMQ.AMQP.Client-confirmed-raw-p64 | 51200 | 100 | 1,300 | 716.5 | 3,333 | 3,762 | 3,614 | 4,233 | 2.895 | 1.187 | 3.767 | 3.704 | 1.208 | no | 0.002 | shown: head higher |
| publishers | RabbitMQ.Client-confirmed-raw-p64 | 512 | 100 | 16,248 | 14,456 | 21,562 | 24,191 | 18,835 | 29,168 | 1.489 | 1.805 | 1.079 | 1.469 | 1.326 | yes | 0.026 | shown: head higher |
| publishers | RabbitMQ.Client-confirmed-raw-p64 | 51200 | 100 | 2,718 | 2,238 | 2,848 | 1,459 | 1,374 | 2,558 | 0.537 | 0.517 | 0.853 | 0.537 | 0.821 | yes | 0.015 | shown: head lower |
| publishers | RabbitMQ.Client-confirmed-raw-zerocopy-batch-p16 | 51200 | 100 | 3,218 | 2,887 | 3,473 | 1,893 | 859.1 | 3,349 | 0.588 | 0.772 | 0.382 | 0.827 | 0.357 | yes | 0.041 | shown: head lower |
| read | Princz-readbuffer | 8192 | 100 | 13,416 | 11,329 | 14,476 | 19,629 | 16,791 | 21,196 | 1.463 | 1.613 | 1.462 | 1.379 | 1.710 | no | 0.002 | shown: head higher |

**Every cell labelled "shown" for allocation:**

| lane | row | payload_bytes | batch_size | base_alloc_median | base_alloc_min | base_alloc_max | head_alloc_median | head_alloc_min | head_alloc_max | delta B | delta % | lowest-sample delta B | h/b | h2/b2 | h/b2 | h2/b | overlap | alloc_label |
|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|
| complete | EricksonLopez | 512 | 100 | 3,697 | 3,462 | 4,990 | 3,472 | 3,426 | 5,837 | -225.6 | -6.102 | -36.80 | 0.984 | 0.898 | 0.893 | 0.990 | yes | shown: head lower |
| endtoend | MassTransit | 8192 | 1 | 294,990 | 294,349 | 300,972 | 309,805 | 299,979 | 314,501 | 14,814 | 5.022 | 5,630 |  | 1.049 |  | 1.052 | yes | shown: head higher |
| endtoend | PrinczDispatcher-kafka-linger0-p16 | 512 | 100 | 213,601 | 213,384 | 213,722 | 196,188 | 195,929 | 196,378 | -17,413 | -8.152 | -17,455 |  | 0.918 |  | 0.919 | no | shown: head lower |
| endtoend | PrinczDispatcher-kafka-p16 | 512 | 100 | 215,478 | 214,869 | 216,386 | 194,760 | 194,534 | 194,844 | -20,718 | -9.615 | -20,334 |  | 0.904 |  | 0.904 | no | shown: head lower |
| endtoend | PrinczDispatcher-nats-p16 | 512 | 100 | 498,582 | 495,933 | 504,391 | 465,617 | 465,058 | 465,783 | -32,965 | -6.612 | -30,874 |  | 0.934 |  | 0.934 | no | shown: head lower |
| endtoend | PrinczDispatcher-p4 | 512 | 1 | 3,606 | 3,535 | 3,677 | 2,674 | 2,638 | 2,732 | -931.6 | -25.83 | -897.6 |  | 0.741 |  | 0.745 | no | shown: head lower |
| endtoend | PrinczDispatcher-p4 | 8192 | 1 | 4,073 | 3,930 | 4,172 | 3,263 | 3,072 | 3,278 | -810 | -19.89 | -857.6 |  | 0.795 |  | 0.814 | no | shown: head lower |
| endtoend | PrinczDispatcher-p64-delete | 8192 | 1 | 3,150 | 2,976 | 3,494 | 2,962 | 2,813 | 3,014 | -188 | -5.968 | -163.2 |  | 0.898 |  | 0.980 | yes | shown: head lower |
| producer | Princz | 512 | 1 | 2,357 | 2,278 | 3,577 | 1,717 | 1,680 | 1,744 | -640.6 | -27.18 | -597.6 | 0.746 | 0.707 | 0.726 | 0.727 | no | shown: head lower |
| producer | Princz | 512 | 100 | 2,278 | 2,232 | 6,757 | 1,635 | 1,616 | 1,644 | -642.8 | -28.22 | -616 | 0.723 | 0.719 | 0.707 | 0.736 | no | shown: head lower |
| producer | Princz | 8192 | 1 | 2,296 | 2,278 | 2,304 | 1,653 | 1,625 | 1,662 | -643.6 | -28.03 | -652.8 | 0.705 | 0.730 | 0.713 | 0.721 | no | shown: head lower |
| producer | PrinczArray | 512 | 100 | 2,212 | 1,914 | 2,527 | 1,918 | 1,904 | 2,017 | -293.8 | -13.28 | -10.40 | 0.767 | 0.995 | 0.999 | 0.763 | yes | shown: head lower |
| publishers | Confluent.Kafka-confirmed-raw-linger0-p16 | 512 | 100 | 212,768 | 212,579 | 213,301 | 195,288 | 195,288 | 195,403 | -17,480 | -8.216 | -17,291 | 0.918 | 0.918 | 0.918 | 0.918 | no | shown: head lower |
| publishers | Confluent.Kafka-confirmed-raw-p16 | 512 | 100 | 215,510 | 214,990 | 216,125 | 193,732 | 193,688 | 193,928 | -21,778 | -10.11 | -21,302 | 0.900 | 0.899 | 0.899 | 0.900 | no | shown: head lower |
| publishers | Confluent.Kafka-confirmed-raw-p64 | 512 | 100 | 221,347 | 221,102 | 225,796 | 193,806 | 193,688 | 194,199 | -27,541 | -12.44 | -27,414 | 0.875 | 0.876 | 0.877 | 0.874 | no | shown: head lower |
| publishers | Confluent.Kafka-confirmed-raw-p64 | 8192 | 100 | 1,088,650 | 989,611 | 1,269,010 | 961,840 | 961,826 | 961,941 | -126,812 | -11.65 | -27,786 | 0.971 | 0.879 | 0.879 | 0.971 | no | shown: head lower |
| publishers | Dekaf-confirmed-raw-batch-p16 | 512 | 1 | 1,682 | 1,672 | 1,908 | 1,850 | 1,784 | 2,120 | 168 | 9.988 | 112 | 1.134 | 1.066 | 1.121 | 1.079 | yes | shown: head higher |
| publishers | Dekaf-confirmed-raw-p16 | 512 | 1 | 1,902 | 1,775 | 2,281 | 1,674 | 1,664 | 1,908 | -228.4 | -12.01 | -111.2 | 0.879 | 0.881 | 0.870 | 0.890 | yes | shown: head lower |
| publishers | RabbitMQ.AMQP.Client-confirmed-raw-p16 | 512 | 100 | 382,986 | 381,382 | 384,576 | 355,183 | 354,233 | 356,026 | -27,803 | -7.260 | -27,150 | 0.928 | 0.928 | 0.931 | 0.924 | no | shown: head lower |
| publishers | RabbitMQ.AMQP.Client-confirmed-raw-p64 | 512 | 100 | 391,026 | 384,820 | 400,034 | 357,402 | 355,810 | 359,662 | -33,624 | -8.599 | -29,010 | 0.917 | 0.913 | 0.917 | 0.913 | no | shown: head lower |
| publishers | RabbitMQ.AMQP.Client-confirmed-raw-p64 | 8192 | 100 | 1,220,790 | 1,168,440 | 1,288,890 | 1,138,240 | 1,133,810 | 1,143,840 | -82,554 | -6.762 | -34,634 | 0.895 | 0.968 | 0.974 | 0.890 | no | shown: head lower |
| publishers | RabbitMQ.Client-confirmed-raw-batch-p16 | 512 | 1 | 1,088 | 1,076 | 1,135 | 984.8 | 984 | 1,044 | -103.2 | -9.485 | -92 | 0.930 | 0.898 | 0.915 | 0.913 | no | shown: head lower |
| publishers | RabbitMQ.Client-confirmed-raw-p4 | 512 | 1 | 1,087 | 1,021 | 2,806 | 993.2 | 984 | 1,044 | -94 | -8.646 | -36.80 | 0.932 | 0.838 | 0.854 | 0.914 | yes | shown: head lower |
| publishers | RabbitMQ.Client-confirmed-raw-zerocopy-batch-p16 | 512 | 1 | 1,195 | 1,130 | 1,546 | 1,095 | 1,018 | 1,136 | -99.60 | -8.336 | -112.8 | 0.727 | 0.923 | 0.939 | 0.715 | yes | shown: head lower |
| publishers | RabbitMQ.Client-confirmed-raw-zerocopy-p16 | 512 | 1 | 1,188 | 1,090 | 1,518 | 1,067 | 1,016 | 1,156 | -121.6 | -10.23 | -73.60 | 0.935 | 0.864 | 0.846 | 0.955 | yes | shown: head lower |
| read | Princz-readbuffer | 8192 | 100 | 34,422 | 31,598 | 41,270 | 24,910 | 24,736 | 28,322 | -9,512 | -27.63 | -6,862 | 0.642 | 0.783 | 0.789 | 0.637 | no | shown: head lower |

**Row families** (lane x row, geometric mean of the cells' ratios per pairing, the same rule applied to the family) that are labelled "shown" for either measure (`pair_geomeans` are in the order h/b, h2/b2, h/b2, h2/b; `nan` where the pairing does not exist; the full family table is `r2-families.csv` in the scratchpad):

| lane | row | cells | msgs_geomean_ratio | msgs_pair_geomeans | msgs_family_label | msgs_cells_shown | alloc_geomean_ratio | alloc_pair_geomeans | alloc_family_label | alloc_cells_shown | alloc_delta_bytes_median |
|---|---|---|---|---|---|---|---|---|---|---|---|
| endtoend | PrinczDispatcher-kafka-linger0-p16 | 4 | 1.374 | nan 1.446 nan 1.313 | shown: head higher | 1 | 0.975 | nan 0.976 nan 0.973 | no difference shown on this host | 1 | -8,710 |
| endtoend | PrinczDispatcher-p4 | 4 | 1.043 | nan 1.064 nan 1.024 | no difference shown on this host | 0 | 0.865 | nan 0.867 nan 0.865 | shown: head lower | 2 | -1,771 |
| inbox-duplicate | Princz-consumer-inmemory | 1 | 1.096 | nan 1.091 nan 1.146 | shown: head higher | 1 | 1.001 | nan 1.000 nan 1.001 | no difference shown on this host | 0 | 14.40 |
| inbox-duplicate | Princz-repository | 1 | 1.070 | nan 1.026 nan 1.105 | shown: head higher | 1 | 1.002 | nan 1.000 nan 1.004 | no difference shown on this host | 0 | 4.600 |
| process | Princz | 2 | 1.822 | 1.857 1.795 1.800 1.852 | shown: head higher | 2 | 1.007 | 1.013 1.000 1.013 1.000 | no difference shown on this host | 0 | 0.576 |
| process | SlimMessageBus-replica | 2 | 0.938 | 0.983 0.898 0.896 0.985 | shown: head lower | 1 | 1.000 | 1.000 1.000 1.000 1.000 | no difference shown on this host | 0 | 0.000 |
| process | Wolverine-envelope | 2 | 1.187 | 1.152 1.240 1.176 1.214 | shown: head higher | 1 | 1.000 | 1.000 1.000 1.000 1.000 | no difference shown on this host | 0 | 0.000 |
| producer | Princz | 4 | 1.290 | 1.045 3.355 3.352 1.046 | no difference shown on this host | 0 | 0.724 | 0.725 0.782 0.779 0.728 | shown: head lower | 3 | -641.7 |
| publishers | Confluent.Kafka-confirmed-raw-linger0-p16 | 6 | 0.589 | 0.489 0.827 0.731 0.554 | shown: head lower | 2 | 0.982 | 0.982 0.982 0.982 0.983 | no difference shown on this host | 1 | -8,745 |

**Top 15 throughput movers, head higher:**

| lane | row | payload_bytes | batch_size | base_msgs_median | base_msgs_min | base_msgs_max | head_msgs_median | head_msgs_min | head_msgs_max | pooled ratio | h/b | h2/b2 | h/b2 | h2/b | overlap | MWU p | msgs_label |
|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|
| endtoend | PrinczDispatcher-kafka-linger0-p16 | 8192 | 100 | 1,381 | 1,077 | 4,685 | 4,888 | 4,677 | 5,338 | 3.539 |  | 4.401 |  | 2.959 | yes | 0.048 | shown: head higher |
| publishers | RabbitMQ.AMQP.Client-confirmed-raw-p64 | 51200 | 100 | 1,300 | 716.5 | 3,333 | 3,762 | 3,614 | 4,233 | 2.895 | 1.187 | 3.767 | 3.704 | 1.208 | no | 0.002 | shown: head higher |
| producer | PrinczArray | 8192 | 100 | 4,233 | 1,766 | 9,025 | 9,919 | 9,399 | 10,291 | 2.343 | 1.122 | 4.603 | 4.253 | 1.214 | no | 0.002 | no difference shown on this host |
| process | Princz | 8192 | 100 | 1,763,540 | 1,719,380 | 1,984,640 | 3,864,930 | 3,394,820 | 3,930,010 | 2.192 | 2.249 | 2.151 | 2.180 | 2.220 | no | 0.002 | shown: head higher |
| publishers | Dekaf-confirmed-raw-p16 | 8192 | 100 | 1,818 | 1,085 | 5,850 | 3,975 | 3,602 | 6,521 | 2.187 | 4.537 | 0.812 | 1.105 | 3.335 | yes | 0.180 | no difference shown on this host |
| producer | Wolverine | 512 | 100 | 15,058 | 2,527 | 30,229 | 29,824 | 29,330 | 32,166 | 1.981 | 1.185 | 6.445 | 6.890 | 1.109 | yes | 0.026 | no difference shown on this host |
| publishers | Confluent.Kafka-confirmed-raw-linger0-batch-p16 | 8192 | 100 | 5,596 | 527.6 | 10,230 | 9,563 | 9,376 | 9,839 | 1.709 | 11.23 | 0.974 | 0.938 | 11.67 | yes | 1.000 | no difference shown on this host |
| publishers | RabbitMQ.AMQP.Client-confirmed-raw-p64 | 8192 | 100 | 9,738 | 7,549 | 14,064 | 16,160 | 12,488 | 17,377 | 1.660 | 1.373 | 2.191 | 1.966 | 1.530 | yes | 0.004 | shown: head higher |
| producer | Princz | 512 | 100 | 25,360 | 15,942 | 36,132 | 39,974 | 31,149 | 41,508 | 1.576 | 1.138 | 2.491 | 2.531 | 1.120 | yes | 0.015 | no difference shown on this host |
| producer | PrinczArray | 512 | 100 | 30,643 | 11,583 | 43,958 | 47,506 | 46,110 | 48,263 | 1.550 | 1.092 | 2.587 | 2.621 | 1.078 | no | 0.002 | no difference shown on this host |
| process | Princz | 512 | 100 | 4,482,370 | 3,439,200 | 4,662,030 | 6,793,220 | 4,784,070 | 6,945,940 | 1.516 | 1.534 | 1.498 | 1.487 | 1.545 | no | 0.002 | shown: head higher |
| producer | Princz | 8192 | 100 | 8,198 | 2,379 | 13,777 | 12,244 | 11,973 | 14,900 | 1.494 | 0.915 | 4.537 | 4.682 | 0.887 | yes | 0.699 | no difference shown on this host |
| publishers | RabbitMQ.Client-confirmed-raw-p64 | 512 | 100 | 16,248 | 14,456 | 21,562 | 24,191 | 18,835 | 29,168 | 1.489 | 1.805 | 1.079 | 1.469 | 1.326 | yes | 0.026 | shown: head higher |
| publishers | Dekaf-confirmed-raw-p16 | 512 | 100 | 11,485 | 3,484 | 17,006 | 16,920 | 14,452 | 16,960 | 1.473 | 1.027 | 2.737 | 2.726 | 1.031 | yes | 0.180 | shown: head higher |
| read | Princz-readbuffer | 8192 | 100 | 13,416 | 11,329 | 14,476 | 19,629 | 16,791 | 21,196 | 1.463 | 1.613 | 1.462 | 1.379 | 1.710 | no | 0.002 | shown: head higher |

**Top 15 throughput movers, head lower:**

| lane | row | payload_bytes | batch_size | base_msgs_median | base_msgs_min | base_msgs_max | head_msgs_median | head_msgs_min | head_msgs_max | pooled ratio | h/b | h2/b2 | h/b2 | h2/b | overlap | MWU p | msgs_label |
|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|
| publishers | Confluent.Kafka-confirmed-raw-linger0-p16 | 8192 | 100 | 7,925 | 1,750 | 10,801 | 1,093 | 510.5 | 1,971 | 0.138 | 0.080 | 0.644 | 0.422 | 0.123 | yes | 0.009 | shown: head lower |
| publishers | NATS.JetStream-confirmed-raw-batch-p16 | 8192 | 100 | 10,691 | 2,399 | 12,562 | 2,324 | 2,281 | 13,880 | 0.217 |  | 0.204 |  | 0.270 | yes | 0.548 | shown: head lower |
| publishers | Confluent.Kafka-confirmed-raw-linger0-p16 | 51200 | 100 | 2,547 | 1,162 | 3,318 | 980.6 | 719.4 | 1,648 | 0.385 | 0.245 | 0.595 | 0.474 | 0.308 | yes | 0.004 | shown: head lower |
| producer | PrinczArrayOneTrip | 8192 | 100 | 8,457 | 5,825 | 10,140 | 3,626 | 2,122 | 5,718 | 0.429 | 0.214 | 0.813 | 0.328 | 0.531 | no | 0.002 | no difference shown on this host |
| publishers | Dekaf-confirmed-raw-linger5-fsync-batch-p16 | 51200 | 100 | 1,852 | 1,768 | 1,864 | 913.9 | 591.6 | 1,280 | 0.493 | 0.361 | 0.642 | 0.362 | 0.640 | no | 0.002 | shown: head lower |
| publishers | NATS.JetStream-confirmed-raw-p64 | 51200 | 100 | 2,775 | 2,523 | 2,970 | 1,371 | 1,364 | 2,528 | 0.494 |  | 0.470 |  | 0.539 | yes | 0.048 | shown: head lower |
| publishers | RabbitMQ.Client-confirmed-raw-p64 | 51200 | 100 | 2,718 | 2,238 | 2,848 | 1,459 | 1,374 | 2,558 | 0.537 | 0.517 | 0.853 | 0.537 | 0.821 | yes | 0.015 | shown: head lower |
| publishers | RabbitMQ.Client-confirmed-raw-zerocopy-batch-p16 | 51200 | 100 | 3,218 | 2,887 | 3,473 | 1,893 | 859.1 | 3,349 | 0.588 | 0.772 | 0.382 | 0.827 | 0.357 | yes | 0.041 | shown: head lower |
| producer | EricksonLopez | 512 | 100 | 24,888 | 22,825 | 25,788 | 14,781 | 8,374 | 20,397 | 0.594 | 0.483 | 0.737 | 0.465 | 0.765 | no | 0.002 | no difference shown on this host |
| publishers | Dekaf-confirmed-raw-linger5-fsync-batch-p16 | 8192 | 100 | 3,629 | 2,703 | 3,671 | 2,174 | 709.6 | 3,517 | 0.599 | 0.966 | 0.229 | 0.971 | 0.227 | yes | 0.041 | shown: head lower |
| endtoend | PrinczDispatcher-kafkadekaf-p16-batch | 512 | 100 | 11,488 | 11,365 | 11,573 | 7,190 | 5,120 | 11,641 | 0.626 |  | 0.626 |  | 0.626 | yes | 0.548 | shown: head lower |
| producer | PrinczArrayOneTrip | 512 | 100 | 54,389 | 53,871 | 56,245 | 34,717 | 9,852 | 55,857 | 0.638 | 0.292 | 1.032 | 0.294 | 1.022 | yes | 0.240 | no difference shown on this host |
| publishers | Dekaf-confirmed-raw-linger5-fsync-batch-p16 | 8192 | 1 | 289.8 | 272.4 | 307.9 | 189.9 | 58.13 | 292.1 | 0.655 | 0.992 | 0.315 | 0.914 | 0.342 | yes | 0.041 | no difference shown on this host |
| publishers | Dekaf-confirmed-raw-linger5-fsync-batch-p16 | 512 | 100 | 4,364 | 4,210 | 4,515 | 2,929 | 1,309 | 4,320 | 0.671 | 1.022 | 0.299 | 0.954 | 0.320 | yes | 0.065 | no difference shown on this host |
| endtoend | PrinczDispatcher-p64 | 512 | 100 | 22,732 | 16,243 | 23,256 | 15,528 | 15,117 | 22,925 | 0.683 |  | 0.682 |  | 0.890 | yes | 0.381 | shown: head lower |

**Top 15 allocation movers, head lower (in %):**

| lane | row | payload_bytes | batch_size | base_alloc_median | base_alloc_min | base_alloc_max | head_alloc_median | head_alloc_min | head_alloc_max | delta B | delta % | lowest-sample delta B | h/b | h2/b2 | h/b2 | h2/b | overlap | alloc_label |
|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|
| producer | Princz | 512 | 100 | 2,278 | 2,232 | 6,757 | 1,635 | 1,616 | 1,644 | -642.8 | -28.22 | -616 | 0.723 | 0.719 | 0.707 | 0.736 | no | shown: head lower |
| producer | Princz | 8192 | 1 | 2,296 | 2,278 | 2,304 | 1,653 | 1,625 | 1,662 | -643.6 | -28.03 | -652.8 | 0.705 | 0.730 | 0.713 | 0.721 | no | shown: head lower |
| read | Princz-readbuffer | 8192 | 100 | 34,422 | 31,598 | 41,270 | 24,910 | 24,736 | 28,322 | -9,512 | -27.63 | -6,862 | 0.642 | 0.783 | 0.789 | 0.637 | no | shown: head lower |
| producer | Princz | 512 | 1 | 2,357 | 2,278 | 3,577 | 1,717 | 1,680 | 1,744 | -640.6 | -27.18 | -597.6 | 0.746 | 0.707 | 0.726 | 0.727 | no | shown: head lower |
| producer | Princz | 8192 | 100 | 2,239 | 1,608 | 100,723 | 1,631 | 1,616 | 103,717 | -608.2 | -27.17 | 8.000 | 0.725 | 1.011 | 1.005 | 0.729 | yes | no difference shown on this host |
| endtoend | PrinczDispatcher-p4 | 512 | 1 | 3,606 | 3,535 | 3,677 | 2,674 | 2,638 | 2,732 | -931.6 | -25.83 | -897.6 |  | 0.741 |  | 0.745 | no | shown: head lower |
| endtoend | PrinczDispatcher-p4 | 8192 | 1 | 4,073 | 3,930 | 4,172 | 3,263 | 3,072 | 3,278 | -810 | -19.89 | -857.6 |  | 0.795 |  | 0.814 | no | shown: head lower |
| read | Princz-plainsource | 8192 | 1 | 1,268 | 1,056 | 1,358 | 1,086 | 990.4 | 1,400 | -182 | -14.35 | -65.60 | 0.804 | 0.901 | 0.845 | 0.857 | yes | no difference shown on this host |
| producer | PrinczArray | 512 | 100 | 2,212 | 1,914 | 2,527 | 1,918 | 1,904 | 2,017 | -293.8 | -13.28 | -10.40 | 0.767 | 0.995 | 0.999 | 0.763 | yes | shown: head lower |
| producer | PrinczArray | 512 | 1 | 2,229 | 1,914 | 2,973 | 1,949 | 1,941 | 1,978 | -280 | -12.56 | 26.40 | 0.777 | 1.004 | 1.013 | 0.771 | yes | no difference shown on this host |
| publishers | Confluent.Kafka-confirmed-raw-p64 | 512 | 100 | 221,347 | 221,102 | 225,796 | 193,806 | 193,688 | 194,199 | -27,541 | -12.44 | -27,414 | 0.875 | 0.876 | 0.877 | 0.874 | no | shown: head lower |
| producer | PrinczArray | 8192 | 1 | 2,229 | 1,914 | 2,509 | 1,955 | 1,932 | 1,996 | -274.6 | -12.32 | 17.20 | 0.793 | 1.004 | 1.023 | 0.778 | yes | no difference shown on this host |
| publishers | Dekaf-confirmed-raw-p16 | 512 | 1 | 1,902 | 1,775 | 2,281 | 1,674 | 1,664 | 1,908 | -228.4 | -12.01 | -111.2 | 0.879 | 0.881 | 0.870 | 0.890 | yes | shown: head lower |
| publishers | Confluent.Kafka-confirmed-raw-p64 | 8192 | 100 | 1,088,650 | 989,611 | 1,269,010 | 961,840 | 961,826 | 961,941 | -126,812 | -11.65 | -27,786 | 0.971 | 0.879 | 0.879 | 0.971 | no | shown: head lower |
| publishers | RabbitMQ.Client-confirmed-raw-zerocopy-batch-p16 | 8192 | 1 | 1,302 | 1,190 | 1,684 | 1,164 | 1,091 | 1,413 | -138.4 | -10.63 | -98.40 | 1.007 | 0.774 | 0.846 | 0.921 | yes | no difference shown on this host |

**Top 15 allocation movers, head higher (in %):**

| lane | row | payload_bytes | batch_size | base_alloc_median | base_alloc_min | base_alloc_max | head_alloc_median | head_alloc_min | head_alloc_max | delta B | delta % | lowest-sample delta B | h/b | h2/b2 | h/b2 | h2/b | overlap | alloc_label |
|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|
| read | Princz | 512 | 100 | 1,614 | 1,508 | 1,829 | 1,790 | 1,454 | 1,954 | 175.6 | 10.88 | -54.40 | 1.187 | 1.051 | 1.120 | 1.114 | yes | no difference shown on this host |
| publishers | Dekaf-confirmed-raw-batch-p16 | 512 | 1 | 1,682 | 1,672 | 1,908 | 1,850 | 1,784 | 2,120 | 168 | 9.988 | 112 | 1.134 | 1.066 | 1.121 | 1.079 | yes | shown: head higher |
| read | Princz-asynccommit | 8192 | 1 | 1,175 | 1,146 | 1,250 | 1,278 | 1,118 | 1,346 | 102.8 | 8.750 | -28.80 | 1.097 | 1.023 | 1.078 | 1.041 | yes | no difference shown on this host |
| read | Princz-asynccommit | 8192 | 100 | 29,589 | 27,251 | 32,945 | 31,958 | 27,262 | 33,769 | 2,369 | 8.006 | 11.20 | 1.175 | 0.970 | 0.983 | 1.160 | yes | no difference shown on this host |
| endtoend | PrinczDispatcher-p16 | 512 | 1 | 2,650 | 2,619 | 2,941 | 2,830 | 2,718 | 2,937 | 179.2 | 6.761 | 99.20 |  | 0.963 |  | 1.075 | yes | no difference shown on this host |
| publishers | RabbitMQ.Client-confirmed-raw-p4 | 8192 | 1 | 1,223 | 1,131 | 1,329 | 1,295 | 1,081 | 1,414 | 72.40 | 5.921 | -50.40 | 1.139 | 1.035 | 1.031 | 1.143 | yes | no difference shown on this host |
| publishers | Dekaf-confirmed-raw-linger5-fsync-batch-p16 | 512 | 1 | 1,768 | 1,704 | 1,920 | 1,872 | 1,816 | 2,040 | 104 | 5.882 | 112 | 1.053 | 1.064 | 1.002 | 1.118 | yes | no difference shown on this host |
| publishers | Dekaf-confirmed-raw-p64 | 8192 | 100 | 953,752 | 953,456 | 1,048,000 | 1,009,110 | 956,643 | 1,061,410 | 55,356 | 5.804 | 3,187 | 1.003 | 1.112 | 1.003 | 1.113 | yes | no difference shown on this host |
| endtoend | MassTransit | 8192 | 1 | 294,990 | 294,349 | 300,972 | 309,805 | 299,979 | 314,501 | 14,814 | 5.022 | 5,630 |  | 1.049 |  | 1.052 | yes | shown: head higher |
| publishers | RabbitMQ.Client-confirmed-raw-p4 | 51200 | 1 | 1,340 | 1,209 | 1,601 | 1,403 | 1,265 | 1,578 | 63.60 | 4.748 | 56 | 1.141 | 0.961 | 1.076 | 1.019 | yes | no difference shown on this host |
| endtoend | PrinczDispatcher-p64-batch | 512 | 1 | 2,689 | 2,638 | 2,878 | 2,811 | 2,750 | 2,898 | 122.4 | 4.552 | 112 |  | 1.040 |  | 1.051 | yes | no difference shown on this host |
| endtoend | PrinczDispatcher-p64 | 512 | 1 | 2,696 | 2,584 | 2,790 | 2,813 | 2,674 | 2,820 | 116.4 | 4.317 | 90.40 |  | 1.018 |  | 1.082 | yes | no difference shown on this host |
| read | Princz | 512 | 1 | 1,466 | 1,466 | 1,514 | 1,521 | 1,429 | 1,558 | 55.20 | 3.766 | -36.80 | 1.013 | 1.058 | 1.013 | 1.058 | yes | no difference shown on this host |
| publishers | Dekaf-confirmed-raw-linger5-batch-p16 | 512 | 1 | 1,796 | 1,688 | 1,924 | 1,856 | 1,688 | 2,024 | 60 | 3.341 | 0.000 | 1.002 | 1.065 | 1.002 | 1.065 | yes | no difference shown on this host |
| publishers | RabbitMQ.Client-confirmed-raw-zerocopy-batch-p16 | 51200 | 100 | 87,870 | 86,436 | 92,998 | 90,449 | 88,072 | 91,533 | 2,579 | 2.935 | 1,636 | 1.014 | 1.040 | 1.039 | 1.015 | yes | no difference shown on this host |

**Largest absolute allocation changes, head lower and head higher (bytes):**

| lane | row | payload_bytes | batch_size | base_alloc_median | base_alloc_min | base_alloc_max | head_alloc_median | head_alloc_min | head_alloc_max | delta B | delta % | lowest-sample delta B | h/b | h2/b2 | h/b2 | h2/b | overlap | alloc_label |
|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|
| publishers | Confluent.Kafka-confirmed-raw-p64 | 8192 | 100 | 1,088,650 | 989,611 | 1,269,010 | 961,840 | 961,826 | 961,941 | -126,812 | -11.65 | -27,786 | 0.971 | 0.879 | 0.879 | 0.971 | no | shown: head lower |
| publishers | RabbitMQ.AMQP.Client-confirmed-raw-p64 | 8192 | 100 | 1,220,790 | 1,168,440 | 1,288,890 | 1,138,240 | 1,133,810 | 1,143,840 | -82,554 | -6.762 | -34,634 | 0.895 | 0.968 | 0.974 | 0.890 | no | shown: head lower |
| publishers | NATS.JetStream-confirmed-raw-p16 | 8192 | 100 | 1,325,360 | 1,267,960 | 1,461,440 | 1,250,750 | 1,249,890 | 1,254,440 | -74,611 | -5.629 | -18,065 |  | 0.984 |  | 0.880 | no | no difference shown on this host |
| publishers | RabbitMQ.AMQP.Client-confirmed-raw-p64 | 51200 | 100 | 5,526,420 | 5,507,680 | 6,227,420 | 5,467,330 | 5,460,930 | 6,298,660 | -59,087 | -1.069 | -46,749 | 0.989 | 0.993 | 0.992 | 0.989 | yes | no difference shown on this host |
| publishers | RabbitMQ.AMQP.Client-confirmed-raw-p16 | 51200 | 100 | 5,516,630 | 5,501,890 | 6,154,880 | 5,472,660 | 5,464,590 | 5,483,550 | -43,970 | -0.797 | -37,298 | 0.995 | 0.989 | 0.991 | 0.993 | no | no difference shown on this host |
| publishers | MassTransit-confirmed-envelope-p4 | 512 | 100 | 2,725,360 | 2,724,760 | 2,734,000 | 2,681,750 | 2,677,700 | 2,692,170 | -43,618 | -1.600 | -47,061 | 0.984 | 0.984 | 0.984 | 0.984 | no | no difference shown on this host |
| endtoend | MassTransit | 512 | 100 | 6,641,430 | 6,613,300 | 6,663,510 | 6,598,310 | 6,572,350 | 6,611,770 | -43,125 | -0.649 | -40,949 |  | 0.993 |  | 0.997 | no | no difference shown on this host |
| publishers | RabbitMQ.AMQP.Client-confirmed-raw-p16 | 8192 | 100 | 1,176,420 | 1,169,770 | 1,286,240 | 1,140,540 | 1,139,040 | 1,244,550 | -35,885 | -3.050 | -30,734 | 0.974 | 0.968 | 0.966 | 0.976 | yes | no difference shown on this host |
| publishers | RabbitMQ.AMQP.Client-confirmed-raw-p64 | 512 | 100 | 391,026 | 384,820 | 400,034 | 357,402 | 355,810 | 359,662 | -33,624 | -8.599 | -29,010 | 0.917 | 0.913 | 0.917 | 0.913 | no | shown: head lower |
| endtoend | PrinczDispatcher-nats-p16 | 512 | 100 | 498,582 | 495,933 | 504,391 | 465,617 | 465,058 | 465,783 | -32,965 | -6.612 | -30,874 |  | 0.934 |  | 0.934 | no | shown: head lower |

| lane | row | payload_bytes | batch_size | base_alloc_median | base_alloc_min | base_alloc_max | head_alloc_median | head_alloc_min | head_alloc_max | delta B | delta % | lowest-sample delta B | h/b | h2/b2 | h/b2 | h2/b | overlap | alloc_label |
|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|
| publishers | Dekaf-confirmed-raw-p64 | 8192 | 100 | 953,752 | 953,456 | 1,048,000 | 1,009,110 | 956,643 | 1,061,410 | 55,356 | 5.804 | 3,187 | 1.003 | 1.112 | 1.003 | 1.113 | yes | no difference shown on this host |
| endtoend | MassTransit | 8192 | 1 | 294,990 | 294,349 | 300,972 | 309,805 | 299,979 | 314,501 | 14,814 | 5.022 | 5,630 |  | 1.049 |  | 1.052 | yes | shown: head higher |
| publishers | MassTransit-confirmed-envelope-p4 | 51200 | 100 | 43,237,900 | 43,236,000 | 43,970,900 | 43,247,400 | 43,240,600 | 43,267,700 | 9,473 | 0.022 | 4,534 | 1.000 | 1.000 | 1.000 | 1.000 | yes | no difference shown on this host |
| endtoend | Princz | 8192 | 100 | 8,853,540 | 8,849,860 | 8,855,150 | 8,862,470 | 8,861,500 | 8,862,780 | 8,930 | 0.101 | 11,637 |  | 1.001 |  | 1.001 | no | no difference shown on this host |
| publishers | Dekaf-confirmed-raw-p64 | 51200 | 100 | 5,250,710 | 5,249,960 | 5,989,930 | 5,254,320 | 5,253,030 | 6,093,400 | 3,610 | 0.069 | 3,073 | 0.981 | 1.001 | 1.000 | 0.981 | yes | no difference shown on this host |
| publishers | Dekaf-confirmed-raw-p16 | 8192 | 100 | 944,027 | 943,381 | 945,021 | 947,180 | 943,890 | 947,523 | 3,153 | 0.334 | 509.6 | 1.002 | 1.004 | 1.003 | 1.003 | yes | no difference shown on this host |
| endtoend | PrinczDispatcher-kafkadekaf-p16 | 512 | 100 | 178,459 | 177,318 | 179,858 | 181,112 | 178,156 | 181,730 | 2,653 | 1.486 | 838.4 |  | 1.014 |  | 1.015 | yes | no difference shown on this host |
| publishers | RabbitMQ.Client-confirmed-raw-zerocopy-batch-p16 | 51200 | 100 | 87,870 | 86,436 | 92,998 | 90,449 | 88,072 | 91,533 | 2,579 | 2.935 | 1,636 | 1.014 | 1.040 | 1.039 | 1.015 | yes | no difference shown on this host |
| publishers | Dekaf-confirmed-raw-linger5-p16 | 51200 | 100 | 5,249,270 | 5,248,680 | 6,088,150 | 5,251,700 | 5,250,260 | 5,252,170 | 2,436 | 0.046 | 1,577 | 1.000 | 1.000 | 1.001 | 1.000 | yes | no difference shown on this host |
| endtoend | MassTransit | 8192 | 100 | 15,052,100 | 15,013,600 | 15,067,800 | 15,054,500 | 15,043,200 | 15,087,200 | 2,411 | 0.016 | 29,532 |  | 1.000 |  | 1.001 | yes | no difference shown on this host |

**All Princz rows, allocation first** (the rows the audit changed):

| lane | row | payload_bytes | batch_size | base_alloc_median | head_alloc_median | delta B | delta % | lowest-sample delta B | overlap | alloc_label | pooled ratio | msgs_label |
|---|---|---|---|---|---|---|---|---|---|---|---|---|
| complete | Princz | 512 | 1 | 1,200 | 1,200 | 0.000 | 0.000 | 0.000 | yes | no difference shown on this host | 0.988 | no difference shown on this host |
| complete | Princz | 512 | 100 | 768 | 768 | 0.000 | 0.000 | 0.000 | yes | no difference shown on this host | 1.006 | no difference shown on this host |
| complete | Princz | 8192 | 1 | 768 | 768 | 0.000 | 0.000 | 0.000 | yes | no difference shown on this host | 0.972 | no difference shown on this host |
| complete | Princz | 8192 | 100 | 768 | 768 | 0.000 | 0.000 | 0.000 | yes | no difference shown on this host | 0.998 | no difference shown on this host |
| complete | Princz-asynccommit | 512 | 1 | 1,200 | 1,200 | 0.000 | 0.000 | 0.000 | yes | no difference shown on this host | 0.994 | no difference shown on this host |
| complete | Princz-asynccommit | 512 | 100 | 768 | 768 | 0.000 | 0.000 | 0.000 | yes | no difference shown on this host | 0.987 | no difference shown on this host |
| complete | Princz-asynccommit | 8192 | 1 | 768 | 768 | 0.000 | 0.000 | 0.000 | yes | no difference shown on this host | 1.021 | no difference shown on this host |
| complete | Princz-asynccommit | 8192 | 100 | 768 | 768 | 0.000 | 0.000 | 0.000 | yes | no difference shown on this host | 0.997 | no difference shown on this host |
| complete | Princz-delete | 512 | 1 | 1,200 | 1,200 | 0.000 | 0.000 | 0.000 | yes | no difference shown on this host | 0.992 | no difference shown on this host |
| complete | Princz-delete | 512 | 100 | 768 | 768 | 0.000 | 0.000 | 0.000 | yes | no difference shown on this host | 1.041 | no difference shown on this host |
| complete | Princz-delete | 8192 | 1 | 768 | 768 | 0.000 | 0.000 | 0.000 | yes | no difference shown on this host | 0.985 | no difference shown on this host |
| complete | Princz-delete | 8192 | 100 | 768 | 768 | 0.000 | 0.000 | 0.000 | yes | no difference shown on this host | 1.006 | no difference shown on this host |
| complete | Princz-deleteinline | 512 | 1 | 1,202 | 1,200 | -1.600 | -0.133 | 0.000 | yes | no difference shown on this host | 1.008 | no difference shown on this host |
| complete | Princz-deleteinline | 512 | 100 | 768 | 774.4 | 6.400 | 0.833 | 0.000 | yes | no difference shown on this host | 1.019 | no difference shown on this host |
| complete | Princz-deleteinline | 8192 | 1 | 768 | 768 | 0.000 | 0.000 | 0.000 | yes | no difference shown on this host | 0.980 | no difference shown on this host |
| complete | Princz-deleteinline | 8192 | 100 | 768 | 774.4 | 6.400 | 0.833 | 0.000 | yes | no difference shown on this host | 0.988 | no difference shown on this host |
| complete | Princz-plainsource | 512 | 1 | 1,200 | 1,200 | 0.000 | 0.000 | 0.000 | yes | no difference shown on this host | 1.017 | no difference shown on this host |
| complete | Princz-plainsource | 512 | 100 | 768 | 768 | 0.000 | 0.000 | 0.000 | yes | no difference shown on this host | 1.022 | no difference shown on this host |
| complete | Princz-plainsource | 8192 | 1 | 768 | 768 | 0.000 | 0.000 | 0.000 | yes | no difference shown on this host | 0.984 | no difference shown on this host |
| complete | Princz-plainsource | 8192 | 100 | 774.4 | 774.4 | 0.000 | 0.000 | 0.000 | yes | no difference shown on this host | 0.978 | no difference shown on this host |
| complete | Princz-readbuffer | 512 | 1 | 1,200 | 1,200 | 0.000 | 0.000 | 0.000 | yes | no difference shown on this host | 0.976 | no difference shown on this host |
| complete | Princz-readbuffer | 512 | 100 | 774.4 | 768 | -6.400 | -0.826 | 0.000 | yes | no difference shown on this host | 0.998 | no difference shown on this host |
| complete | Princz-readbuffer | 8192 | 1 | 768 | 768 | 0.000 | 0.000 | 0.000 | yes | no difference shown on this host | 1.016 | no difference shown on this host |
| complete | Princz-readbuffer | 8192 | 100 | 768 | 780.8 | 12.80 | 1.667 | 0.000 | yes | no difference shown on this host | 1.023 | no difference shown on this host |
| complete | Princz-split | 512 | 1 | 1,200 | 1,200 | 0.000 | 0.000 | 0.000 | yes | no difference shown on this host | 0.994 | no difference shown on this host |
| complete | Princz-split | 512 | 100 | 768 | 768 | 0.000 | 0.000 | 0.000 | yes | no difference shown on this host | 1.014 | no difference shown on this host |
| complete | Princz-split | 8192 | 1 | 768 | 768 | 0.000 | 0.000 | 0.000 | yes | no difference shown on this host | 0.982 | no difference shown on this host |
| complete | Princz-split | 8192 | 100 | 768 | 768 | 0.000 | 0.000 | 0.000 | yes | no difference shown on this host | 0.991 | no difference shown on this host |
| endtoend | Princz | 512 | 1 | 29,062 | 28,683 | -379.2 | -1.305 | -320 | no | no difference shown on this host | 1.023 | no difference shown on this host |
| endtoend | Princz | 512 | 100 | 2,684,030 | 2,685,740 | 1,703 | 0.063 | 1,701 | no | no difference shown on this host | 0.992 | no difference shown on this host |
| endtoend | Princz | 8192 | 1 | 90,342 | 90,406 | 64.40 | 0.071 | 144 | no | no difference shown on this host | 1.017 | no difference shown on this host |
| endtoend | Princz | 8192 | 100 | 8,853,540 | 8,862,470 | 8,930 | 0.101 | 11,637 | no | no difference shown on this host | 0.984 | no difference shown on this host |
| endtoend | PrinczDispatcher-kafka-linger0-p16 | 512 | 1 | 3,562 | 3,580 | 18.40 | 0.517 | 36.80 | yes | no difference shown on this host | 1.022 | no difference shown on this host |
| endtoend | PrinczDispatcher-kafka-linger0-p16 | 512 | 100 | 213,601 | 196,188 | -17,413 | -8.152 | -17,455 | no | shown: head lower | 0.940 | no difference shown on this host |
| endtoend | PrinczDispatcher-kafka-linger0-p16 | 8192 | 1 | 11,561 | 11,554 | -7.200 | -0.062 | 55.20 | yes | no difference shown on this host | 1.047 | no difference shown on this host |
| endtoend | PrinczDispatcher-kafka-linger0-p16 | 8192 | 100 | 1,007,900 | 988,279 | -19,620 | -1.947 | -18,091 | no | no difference shown on this host | 3.539 | shown: head higher |
| endtoend | PrinczDispatcher-kafka-linger0-p16-batch | 512 | 1 | 3,614 | 3,658 | 44 | 1.217 | 18.40 | yes | no difference shown on this host | 0.983 | no difference shown on this host |
| endtoend | PrinczDispatcher-kafka-linger0-p16-batch | 512 | 100 | 194,422 | 194,973 | 551.2 | 0.284 | 579.2 | yes | no difference shown on this host | 0.757 | shown: head lower |
| endtoend | PrinczDispatcher-kafka-linger0-p16-batch | 8192 | 1 | 11,575 | 11,527 | -47.60 | -0.411 | 244 | yes | no difference shown on this host | 0.988 | no difference shown on this host |
| endtoend | PrinczDispatcher-kafka-linger0-p16-batch | 8192 | 100 | 987,774 | 986,874 | -900.4 | -0.091 | 1,166 | yes | no difference shown on this host | 0.759 | shown: head lower |
| endtoend | PrinczDispatcher-kafka-p16 | 512 | 1 | 3,618 | 3,527 | -90.40 | -2.499 | -60.80 | no | no difference shown on this host | 0.979 | no difference shown on this host |
| endtoend | PrinczDispatcher-kafka-p16 | 512 | 100 | 215,478 | 194,760 | -20,718 | -9.615 | -20,334 | no | shown: head lower | 1.026 | no difference shown on this host |
| endtoend | PrinczDispatcher-kafka-p16 | 8192 | 1 | 11,478 | 11,538 | 59.20 | 0.516 | 26.40 | yes | no difference shown on this host | 1.125 | no difference shown on this host |
| endtoend | PrinczDispatcher-kafka-p16 | 8192 | 100 | 1,009,760 | 987,072 | -22,687 | -2.247 | -21,581 | no | no difference shown on this host | 0.778 | no difference shown on this host |
| endtoend | PrinczDispatcher-kafka-p16-batch | 512 | 1 | 3,570 | 3,669 | 98.80 | 2.768 | 68 | yes | no difference shown on this host | 1.118 | no difference shown on this host |
| endtoend | PrinczDispatcher-kafka-p16-batch | 512 | 100 | 192,814 | 193,230 | 416.8 | 0.216 | 690.4 | no | no difference shown on this host | 1.043 | no difference shown on this host |
| endtoend | PrinczDispatcher-kafka-p16-batch | 8192 | 1 | 11,501 | 11,601 | 99.60 | 0.866 | 186.4 | yes | no difference shown on this host | 1.025 | no difference shown on this host |
| endtoend | PrinczDispatcher-kafka-p16-batch | 8192 | 100 | 985,320 | 986,197 | 877.2 | 0.089 | 1,433 | yes | no difference shown on this host | 1.011 | no difference shown on this host |
| endtoend | PrinczDispatcher-kafkadekaf-p16 | 512 | 1 | 3,406 | 3,483 | 76.80 | 2.255 | -126.4 | yes | no difference shown on this host | 1.108 | no difference shown on this host |
| endtoend | PrinczDispatcher-kafkadekaf-p16 | 512 | 100 | 178,459 | 181,112 | 2,653 | 1.486 | 838.4 | yes | no difference shown on this host | 1.095 | no difference shown on this host |
| endtoend | PrinczDispatcher-kafkadekaf-p16 | 8192 | 1 | 11,399 | 11,478 | 78.40 | 0.688 | 64.80 | yes | no difference shown on this host | 1.016 | no difference shown on this host |
| endtoend | PrinczDispatcher-kafkadekaf-p16 | 8192 | 100 | 976,054 | 975,324 | -730.4 | -0.075 | 3,642 | yes | no difference shown on this host | 1.256 | shown: head higher |
| endtoend | PrinczDispatcher-kafkadekaf-p16-batch | 512 | 1 | 3,439 | 3,472 | 33.20 | 0.965 | 96 | yes | no difference shown on this host | 0.995 | no difference shown on this host |
| endtoend | PrinczDispatcher-kafkadekaf-p16-batch | 512 | 100 | 153,857 | 154,220 | 363.2 | 0.236 | 371.2 | yes | no difference shown on this host | 0.626 | shown: head lower |
| endtoend | PrinczDispatcher-kafkadekaf-p16-batch | 8192 | 1 | 11,434 | 11,476 | 42.40 | 0.371 | 174.4 | yes | no difference shown on this host | 1.014 | no difference shown on this host |
| endtoend | PrinczDispatcher-kafkadekaf-p16-batch | 8192 | 100 | 948,058 | 945,236 | -2,822 | -0.298 | -798.4 | yes | no difference shown on this host | 1.264 | shown: head higher |
| endtoend | PrinczDispatcher-nats-p16 | 512 | 1 | 6,441 | 6,366 | -74.40 | -1.155 | 67.20 | yes | no difference shown on this host | 1.045 | no difference shown on this host |
| endtoend | PrinczDispatcher-nats-p16 | 512 | 100 | 498,582 | 465,617 | -32,965 | -6.612 | -30,874 | no | shown: head lower | 1.221 | no difference shown on this host |
| endtoend | PrinczDispatcher-nats-p16 | 8192 | 1 | 14,337 | 14,624 | 287.2 | 2.003 | 218.4 | yes | no difference shown on this host | 1.035 | no difference shown on this host |
| endtoend | PrinczDispatcher-nats-p16 | 8192 | 100 | 1,301,940 | 1,278,320 | -23,616 | -1.814 | -19,112 | no | no difference shown on this host | 1.119 | no difference shown on this host |
| endtoend | PrinczDispatcher-nats-p16-batch | 512 | 1 | 6,339 | 6,424 | 84.80 | 1.338 | 0.000 | yes | no difference shown on this host | 0.993 | no difference shown on this host |
| endtoend | PrinczDispatcher-nats-p16-batch | 512 | 100 | 451,034 | 451,100 | 66 | 0.015 | 292.8 | yes | no difference shown on this host | 0.983 | no difference shown on this host |
| endtoend | PrinczDispatcher-nats-p16-batch | 8192 | 1 | 14,347 | 14,450 | 103.6 | 0.722 | 316.8 | yes | no difference shown on this host | 0.975 | no difference shown on this host |
| endtoend | PrinczDispatcher-nats-p16-batch | 8192 | 100 | 1,275,410 | 1,273,680 | -1,727 | -0.135 | 131.2 | yes | no difference shown on this host | 1.099 | no difference shown on this host |
| endtoend | PrinczDispatcher-p16 | 512 | 1 | 2,650 | 2,830 | 179.2 | 6.761 | 99.20 | yes | no difference shown on this host | 1.024 | no difference shown on this host |
| endtoend | PrinczDispatcher-p16 | 512 | 100 | 79,400 | 80,018 | 617.6 | 0.778 | 871.2 | no | no difference shown on this host | 1.107 | no difference shown on this host |
| endtoend | PrinczDispatcher-p16 | 8192 | 1 | 3,014 | 2,894 | -120.8 | -4.007 | -68 | yes | no difference shown on this host | 1.016 | no difference shown on this host |
| endtoend | PrinczDispatcher-p16 | 8192 | 100 | 109,130 | 111,174 | 2,044 | 1.873 | 1,744 | yes | no difference shown on this host | 1.083 | no difference shown on this host |
| endtoend | PrinczDispatcher-p16-batch | 512 | 1 | 2,786 | 2,790 | 4.000 | 0.144 | -31.20 | yes | no difference shown on this host | 0.997 | no difference shown on this host |
| endtoend | PrinczDispatcher-p16-batch | 512 | 100 | 76,573 | 76,033 | -540 | -0.705 | -160 | yes | no difference shown on this host | 1.018 | no difference shown on this host |
| endtoend | PrinczDispatcher-p16-batch | 8192 | 1 | 3,051 | 3,101 | 50 | 1.639 | 305.6 | yes | no difference shown on this host | 0.979 | no difference shown on this host |
| endtoend | PrinczDispatcher-p16-batch | 8192 | 100 | 106,309 | 107,030 | 721.6 | 0.679 | 1,386 | yes | no difference shown on this host | 0.941 | no difference shown on this host |
| endtoend | PrinczDispatcher-p16-deleteinline | 512 | 1 | 2,706 | 2,682 | -23.20 | -0.857 | 55.20 | yes | no difference shown on this host | 1.034 | no difference shown on this host |
| endtoend | PrinczDispatcher-p16-deleteinline | 512 | 100 | 79,860 | 79,872 | 11.60 | 0.015 | 268.8 | yes | no difference shown on this host | 0.816 | no difference shown on this host |
| endtoend | PrinczDispatcher-p16-deleteinline | 8192 | 1 | 3,130 | 3,095 | -34.40 | -1.099 | 169.6 | yes | no difference shown on this host | 0.984 | no difference shown on this host |
| endtoend | PrinczDispatcher-p16-deleteinline | 8192 | 100 | 108,979 | 110,651 | 1,672 | 1.535 | 1,956 | no | no difference shown on this host | 1.176 | no difference shown on this host |
| endtoend | PrinczDispatcher-p4 | 512 | 1 | 3,606 | 2,674 | -931.6 | -25.83 | -897.6 | no | shown: head lower | 1.036 | no difference shown on this host |
| endtoend | PrinczDispatcher-p4 | 512 | 100 | 93,817 | 90,415 | -3,402 | -3.626 | -2,959 | no | no difference shown on this host | 1.044 | no difference shown on this host |
| endtoend | PrinczDispatcher-p4 | 8192 | 1 | 4,073 | 3,263 | -810 | -19.89 | -857.6 | no | shown: head lower | 1.016 | no difference shown on this host |
| endtoend | PrinczDispatcher-p4 | 8192 | 100 | 128,366 | 125,756 | -2,610 | -2.033 | -1,654 | yes | no difference shown on this host | 1.078 | no difference shown on this host |
| endtoend | PrinczDispatcher-p64 | 512 | 1 | 2,696 | 2,813 | 116.4 | 4.317 | 90.40 | yes | no difference shown on this host | 0.963 | no difference shown on this host |
| endtoend | PrinczDispatcher-p64 | 512 | 100 | 75,825 | 76,106 | 281.2 | 0.371 | 523.2 | yes | no difference shown on this host | 0.683 | shown: head lower |
| endtoend | PrinczDispatcher-p64 | 8192 | 1 | 3,025 | 3,058 | 33.60 | 1.111 | 138.4 | yes | no difference shown on this host | 0.966 | no difference shown on this host |
| endtoend | PrinczDispatcher-p64 | 8192 | 100 | 108,391 | 109,286 | 895.2 | 0.826 | 380 | yes | no difference shown on this host | 1.062 | no difference shown on this host |
| endtoend | PrinczDispatcher-p64-asynccommit | 512 | 1 | 2,703 | 2,663 | -39.60 | -1.465 | 25.60 | yes | no difference shown on this host | 1.005 | no difference shown on this host |
| endtoend | PrinczDispatcher-p64-asynccommit | 512 | 100 | 75,961 | 76,478 | 517.2 | 0.681 | 373.6 | yes | no difference shown on this host | 1.097 | no difference shown on this host |
| endtoend | PrinczDispatcher-p64-asynccommit | 8192 | 1 | 3,137 | 3,166 | 28.40 | 0.905 | 109.6 | yes | no difference shown on this host | 0.938 | no difference shown on this host |
| endtoend | PrinczDispatcher-p64-asynccommit | 8192 | 100 | 114,316 | 113,758 | -557.6 | -0.488 | -854.4 | yes | no difference shown on this host | 1.332 | shown: head higher |
| endtoend | PrinczDispatcher-p64-batch | 512 | 1 | 2,689 | 2,811 | 122.4 | 4.552 | 112 | yes | no difference shown on this host | 0.958 | no difference shown on this host |
| endtoend | PrinczDispatcher-p64-batch | 512 | 100 | 73,980 | 74,313 | 332.4 | 0.449 | -507.2 | yes | no difference shown on this host | 1.024 | no difference shown on this host |
| endtoend | PrinczDispatcher-p64-batch | 8192 | 1 | 3,143 | 3,022 | -121.6 | -3.869 | -33.60 | yes | no difference shown on this host | 0.982 | no difference shown on this host |
| endtoend | PrinczDispatcher-p64-batch | 8192 | 100 | 104,354 | 103,588 | -765.6 | -0.734 | 1,544 | yes | no difference shown on this host | 1.126 | no difference shown on this host |
| endtoend | PrinczDispatcher-p64-delete | 512 | 1 | 2,742 | 2,626 | -116 | -4.230 | -79.20 | yes | no difference shown on this host | 1.016 | no difference shown on this host |
| endtoend | PrinczDispatcher-p64-delete | 512 | 100 | 76,196 | 76,040 | -155.6 | -0.204 | 930.4 | yes | no difference shown on this host | 1.045 | no difference shown on this host |
| endtoend | PrinczDispatcher-p64-delete | 8192 | 1 | 3,150 | 2,962 | -188 | -5.968 | -163.2 | yes | shown: head lower | 1.033 | no difference shown on this host |
| endtoend | PrinczDispatcher-p64-delete | 8192 | 100 | 108,696 | 110,913 | 2,217 | 2.039 | 3,910 | yes | no difference shown on this host | 1.074 | no difference shown on this host |
| inbox-duplicate | Princz-consumer-inmemory | 468 | 1 | 26,605 | 26,620 | 14.40 | 0.054 | 58.80 | yes | no difference shown on this host | 1.096 | shown: head higher |
| inbox-duplicate | Princz-repository | 468 | 1 | 2,150 | 2,155 | 4.600 | 0.214 | 46 | yes | no difference shown on this host | 1.070 | shown: head higher |
| inbox-first | Princz-consumer-inmemory | 468 | 1 | 26,826 | 26,928 | 102.2 | 0.381 | 112 | yes | no difference shown on this host | 1.036 | no difference shown on this host |
| inbox-first | Princz-repository | 468 | 1 | 2,251 | 2,253 | 2.000 | 0.089 | 0.000 | yes | no difference shown on this host | 1.003 | no difference shown on this host |
| process | Princz | 512 | 100 | 88 | 89.15 | 1.152 | 1.309 | 0.000 | yes | no difference shown on this host | 1.516 | shown: head higher |
| process | Princz | 8192 | 100 | 88 | 88 | 0.000 | 0.000 | 0.000 | yes | no difference shown on this host | 2.192 | shown: head higher |
| producer | Princz | 512 | 1 | 2,357 | 1,717 | -640.6 | -27.18 | -597.6 | no | shown: head lower | 1.101 | no difference shown on this host |
| producer | Princz | 512 | 100 | 2,278 | 1,635 | -642.8 | -28.22 | -616 | no | shown: head lower | 1.576 | no difference shown on this host |
| producer | Princz | 8192 | 1 | 2,296 | 1,653 | -643.6 | -28.03 | -652.8 | no | shown: head lower | 1.068 | no difference shown on this host |
| producer | Princz | 8192 | 100 | 2,239 | 1,631 | -608.2 | -27.17 | 8.000 | yes | no difference shown on this host | 1.494 | no difference shown on this host |
| producer | PrinczArray | 512 | 1 | 2,229 | 1,949 | -280 | -12.56 | 26.40 | yes | no difference shown on this host | 1.102 | no difference shown on this host |
| producer | PrinczArray | 512 | 100 | 2,212 | 1,918 | -293.8 | -13.28 | -10.40 | yes | shown: head lower | 1.550 | no difference shown on this host |
| producer | PrinczArray | 8192 | 1 | 2,229 | 1,955 | -274.6 | -12.32 | 17.20 | yes | no difference shown on this host | 1.062 | no difference shown on this host |
| producer | PrinczArray | 8192 | 100 | 1,905 | 1,912 | 7.200 | 0.378 | 8.000 | yes | no difference shown on this host | 2.343 | no difference shown on this host |
| producer | PrinczArrayOneTrip | 512 | 1 | 1,616 | 1,624 | 8.000 | 0.495 | 8.000 | no | no difference shown on this host | 0.968 | no difference shown on this host |
| producer | PrinczArrayOneTrip | 512 | 100 | 1,625 | 1,629 | 3.400 | 0.209 | 8.000 | yes | no difference shown on this host | 0.638 | no difference shown on this host |
| producer | PrinczArrayOneTrip | 8192 | 1 | 1,616 | 1,624 | 8.000 | 0.495 | 8.000 | yes | no difference shown on this host | 0.957 | no difference shown on this host |
| producer | PrinczArrayOneTrip | 8192 | 100 | 1,616 | 1,629 | 12.60 | 0.780 | 8.000 | yes | no difference shown on this host | 0.429 | no difference shown on this host |
| producer | PrinczCopy | 512 | 1 | 2,959 | 2,963 | 4.000 | 0.135 | 26.40 | yes | no difference shown on this host | 1.012 | no difference shown on this host |
| producer | PrinczCopy | 512 | 100 | 2,996 | 2,959 | -36.20 | -1.208 | -1.200 | yes | no difference shown on this host | 1.082 | no difference shown on this host |
| producer | PrinczCopy | 8192 | 1 | 2,988 | 2,983 | -5.400 | -0.181 | 44.80 | yes | no difference shown on this host | 1.022 | no difference shown on this host |
| producer | PrinczCopy | 8192 | 100 | 2,966 | 2,960 | -5.800 | -0.196 | 8.000 | yes | no difference shown on this host | 0.906 | no difference shown on this host |
| producer | PrinczOneTrip | 512 | 1 | 1,328 | 1,336 | 8.000 | 0.602 | 8.000 | yes | no difference shown on this host | 0.981 | no difference shown on this host |
| producer | PrinczOneTrip | 512 | 100 | 1,333 | 1,363 | 30.40 | 2.281 | 17.20 | yes | no difference shown on this host | 0.969 | no difference shown on this host |
| producer | PrinczOneTrip | 8192 | 1 | 1,328 | 1,336 | 8.000 | 0.602 | 8.000 | yes | no difference shown on this host | 1.004 | no difference shown on this host |
| producer | PrinczOneTrip | 8192 | 100 | 1,338 | 1,346 | 8.000 | 0.598 | 8.000 | yes | no difference shown on this host | 0.738 | no difference shown on this host |
| read | Princz | 512 | 1 | 1,466 | 1,521 | 55.20 | 3.766 | -36.80 | yes | no difference shown on this host | 1.041 | no difference shown on this host |
| read | Princz | 512 | 100 | 1,614 | 1,790 | 175.6 | 10.88 | -54.40 | yes | no difference shown on this host | 1.011 | no difference shown on this host |
| read | Princz | 8192 | 1 | 1,230 | 1,264 | 33.60 | 2.731 | -94.40 | yes | no difference shown on this host | 0.994 | no difference shown on this host |
| read | Princz | 8192 | 100 | 26,471 | 25,675 | -795.6 | -3.006 | 956.8 | yes | no difference shown on this host | 1.007 | no difference shown on this host |
| read | Princz-asynccommit | 512 | 1 | 1,502 | 1,475 | -27.60 | -1.837 | -18.40 | yes | no difference shown on this host | 0.974 | no difference shown on this host |
| read | Princz-asynccommit | 512 | 100 | 1,762 | 1,810 | 48 | 2.724 | 360 | yes | no difference shown on this host | 0.969 | no difference shown on this host |
| read | Princz-asynccommit | 8192 | 1 | 1,175 | 1,278 | 102.8 | 8.750 | -28.80 | yes | no difference shown on this host | 0.981 | no difference shown on this host |
| read | Princz-asynccommit | 8192 | 100 | 29,589 | 31,958 | 2,369 | 8.006 | 11.20 | yes | no difference shown on this host | 0.872 | no difference shown on this host |
| read | Princz-delete | 512 | 1 | 1,508 | 1,502 | -6.000 | -0.398 | -36.80 | yes | no difference shown on this host | 1.051 | no difference shown on this host |
| read | Princz-delete | 512 | 100 | 1,787 | 1,790 | 2.400 | 0.134 | 96 | yes | no difference shown on this host | 1.020 | no difference shown on this host |
| read | Princz-delete | 8192 | 1 | 1,184 | 1,217 | 32.80 | 2.770 | 28.80 | yes | no difference shown on this host | 1.010 | no difference shown on this host |
| read | Princz-delete | 8192 | 100 | 27,861 | 27,177 | -683.6 | -2.454 | 1,857 | yes | no difference shown on this host | 1.052 | no difference shown on this host |
| read | Princz-deleteinline | 512 | 1 | 1,521 | 1,493 | -28 | -1.841 | -18.40 | yes | no difference shown on this host | 1.037 | no difference shown on this host |
| read | Princz-deleteinline | 512 | 100 | 1,703 | 1,682 | -21.20 | -1.245 | 329.6 | yes | no difference shown on this host | 1.018 | no difference shown on this host |
| read | Princz-deleteinline | 8192 | 1 | 1,273 | 1,268 | -4.800 | -0.377 | 0.000 | yes | no difference shown on this host | 0.970 | no difference shown on this host |
| read | Princz-deleteinline | 8192 | 100 | 27,056 | 27,267 | 211.2 | 0.781 | -1,826 | yes | no difference shown on this host | 1.012 | no difference shown on this host |
| read | Princz-plainsource | 512 | 1 | 1,519 | 1,558 | 39.20 | 2.580 | 36.80 | yes | no difference shown on this host | 0.948 | no difference shown on this host |
| read | Princz-plainsource | 512 | 100 | 1,796 | 1,805 | 9.600 | 0.535 | -141.6 | yes | no difference shown on this host | 1.088 | no difference shown on this host |
| read | Princz-plainsource | 8192 | 1 | 1,268 | 1,086 | -182 | -14.35 | -65.60 | yes | no difference shown on this host | 1.049 | no difference shown on this host |
| read | Princz-plainsource | 8192 | 100 | 25,863 | 24,127 | -1,736 | -6.712 | -7,284 | yes | no difference shown on this host | 0.994 | no difference shown on this host |
| read | Princz-readbuffer | 512 | 1 | 1,502 | 1,539 | 36.80 | 2.449 | 0.000 | yes | no difference shown on this host | 1.021 | no difference shown on this host |
| read | Princz-readbuffer | 512 | 100 | 1,811 | 1,792 | -19.20 | -1.060 | 15.20 | yes | no difference shown on this host | 0.965 | no difference shown on this host |
| read | Princz-readbuffer | 8192 | 1 | 1,189 | 1,160 | -28.80 | -2.422 | -112.8 | yes | no difference shown on this host | 1.063 | no difference shown on this host |
| read | Princz-readbuffer | 8192 | 100 | 34,422 | 24,910 | -9,512 | -27.63 | -6,862 | no | shown: head lower | 1.463 | shown: head higher |
| read | Princz-split | 512 | 1 | 1,493 | 1,502 | 9.200 | 0.616 | -36.80 | yes | no difference shown on this host | 1.035 | no difference shown on this host |
| read | Princz-split | 512 | 100 | 2,219 | 2,002 | -216.4 | -9.753 | -10.40 | yes | no difference shown on this host | 1.049 | no difference shown on this host |
| read | Princz-split | 8192 | 1 | 919.2 | 904 | -15.20 | -1.654 | 30.40 | yes | no difference shown on this host | 1.014 | no difference shown on this host |
| read | Princz-split | 8192 | 100 | 28,818 | 28,795 | -22.40 | -0.078 | -70.40 | yes | no difference shown on this host | 0.972 | no difference shown on this host |

What the numbers say, without judgment:

- Allocation, consistent in all four pairings and with ranges apart: producer `Princz` (Batch writer) 512 B x 1, 512 B x 100 and 8192 B x 1 at -641 to -644 B/op (-27 to -28%; the lowest-sample delta, which `compare_results.py` reports, is -598 to -653 B). Its 8192 B x 100 cell is not labelled because one head sample read 54,467 B (the known jitter of that cell); the lowest sample moved +8 B. `PrinczArray` 512 B x 100 is labelled -294 B (-13%) on medians, but the lowest-sample delta is -10 B: the median moved because base samples jitter, so this label rests on jitter, not on a shift of the floor. Endtoend `PrinczDispatcher-p4` batch-of-1 cells -810 to -932 B (-20 to -26%), Kafka and NATS endtoend 512 B x 100 cells -17 to -33 KB (-7 to -10%). Publisher Kafka rows at 512 B x 100 -17 to -28 KB (-8 to -12%) and AMQP 1.0 rows at 512 B x 100 -28 to -34 KB (-7 to -9%), all with ranges apart. Read `Princz-readbuffer` 8192 B x 100 -9.5 KB (-28%; lowest sample -6.9 KB), in a lane whose A/A B/op spread for that payload is 20%.
- Throughput: process `Princz` 512 B x 100 1.52x (pairings 1.49 to 1.54) and 8192 B x 100 2.19x (2.15 to 2.25), ranges apart, 6 vs 6 MWU p = 0.0022 for both; the third-party rows of that lane mostly stay within 1% (EricksonLopez, MassTransit), but two moved by 13 and 42%. The other "shown" throughput cells are Kafka, NATS and large-payload RabbitMQ publisher or endtoend cells, which are the cells with the widest A/A and drift spread (Kafka linger0 8192 B x 100 publishers: 0.08 to 0.64 across pairings).
- No producer, read (except one cell) or complete cell clears its lane's floor.

**Reliability.** 3 samples per run per cell; 6 vs 6 pooled samples where all four runs exist, 6 vs 3 for endtoend and inbox. The floors are large (above), head and base differ in warm-up rule, and the third-party control rows show a 2 to 3% false-positive rate of the rule itself. Allocation results with ranges apart in all pairings are the most trustworthy numbers of this run; throughput labels outside the process lane are leads at best.

Distribution checks (all runs): cells whose sample msg/s differ by more than 2x ("speed modes"), cells whose per-sample p50 latency differs by more than 2x, cells with a single operation above 10x its sample's p50 (latency arrays exist only in producer and endtoend), and B/op spread inside a cell:

| run | lane | cells | speed_modes | p50_bimodal | outlier_10x | alloc_range_pct_median | alloc_range_pct_max |
|---|---|---|---|---|---|---|---|
| r1-a | complete | 48 | 19 | 0 | 0 | 0.032 | 100.6 |
| r1-a | process | 10 | 0 | 0 | 0 | 0.000 | 6.736 |
| r1-a | producer | 52 | 9 | 4 | 19 | 0.183 | 3,439 |
| r1-a | publishers | 131 | 6 | 0 | 0 | 0.358 | 126.9 |
| r1-a | read | 48 | 3 | 0 | 0 | 3.228 | 35.53 |
| r1-b | complete | 48 | 12 | 0 | 0 | 0.237 | 100.6 |
| r1-b | endtoend | 100 | 17 | 1 | 14 | 0.664 | 11.80 |
| r1-b | inbox-duplicate | 5 | 0 | 0 | 0 | 0.411 | 1.693 |
| r1-b | inbox-first | 5 | 0 | 0 | 0 | 0.562 | 1.712 |
| r1-b | process | 10 | 0 | 0 | 0 | 0.000 | 6.655 |
| r1-b | producer | 52 | 5 | 1 | 13 | 0.365 | 5,171 |
| r1-b | publishers | 150 | 11 | 0 | 0 | 0.373 | 113.7 |
| r1-b | read | 48 | 2 | 0 | 0 | 4.400 | 35.17 |
| r2-base | complete | 48 | 1 | 0 | 0 | 0.000 | 102.3 |
| r2-base | endtoend | 100 | 6 | 0 | 7 | 0.743 | 15.00 |
| r2-base | inbox-duplicate | 5 | 0 | 0 | 0 | 0.360 | 3.542 |
| r2-base | inbox-first | 5 | 0 | 0 | 0 | 0.234 | 1.246 |
| r2-base | process | 10 | 0 | 0 | 0 | 0.000 | 6.627 |
| r2-base | producer | 52 | 4 | 0 | 4 | 0.184 | 4,391 |
| r2-base | publishers | 150 | 7 | 0 | 0 | 1.067 | 775.9 |
| r2-base | read | 48 | 0 | 0 | 0 | 3.487 | 38.94 |
| r2-base2 | complete | 48 | 1 | 0 | 0 | 0.000 | 102.3 |
| r2-base2 | endtoend | 100 | 5 | 2 | 6 | 0.730 | 10.90 |
| r2-base2 | inbox-duplicate | 5 | 0 | 0 | 0 | 0.195 | 0.427 |
| r2-base2 | inbox-first | 5 | 0 | 0 | 0 | 0.179 | 0.780 |
| r2-base2 | process | 10 | 1 | 0 | 0 | 0.000 | 6.655 |
| r2-base2 | producer | 52 | 9 | 2 | 13 | 0.265 | 6,295 |
| r2-base2 | publishers | 150 | 11 | 0 | 0 | 0.944 | 891.1 |
| r2-base2 | read | 48 | 1 | 0 | 0 | 2.527 | 46.07 |
| r2-head | complete | 48 | 1 | 0 | 0 | 0.220 | 100.6 |
| r2-head | process | 10 | 0 | 0 | 0 | 0.000 | 3.907 |
| r2-head | producer | 52 | 6 | 0 | 13 | 0.143 | 6,279 |
| r2-head | publishers | 130 | 8 | 0 | 0 | 0.517 | 29.28 |
| r2-head | read | 48 | 0 | 0 | 0 | 2.585 | 40.13 |
| r2-head2 | complete | 48 | 1 | 0 | 0 | 0.299 | 100.6 |
| r2-head2 | endtoend | 100 | 8 | 0 | 7 | 0.558 | 10.88 |
| r2-head2 | inbox-duplicate | 5 | 0 | 0 | 0 | 0.074 | 2.562 |
| r2-head2 | inbox-first | 5 | 0 | 0 | 0 | 0.365 | 1.989 |
| r2-head2 | process | 10 | 0 | 0 | 0 | 0.000 | 6.655 |
| r2-head2 | producer | 52 | 3 | 0 | 6 | 0.129 | 3,232 |
| r2-head2 | publishers | 150 | 14 | 0 | 0 | 0.375 | 127.9 |
| r2-head2 | read | 48 | 0 | 0 | 0 | 4.148 | 24.91 |
| r3-base-1327 | publishers | 74 | 2 | 0 | 0 | 1.319 | 186.5 |
| r3-base-1355 | publishers | 138 | 12 | 0 | 0 | 0.919 | 468.9 |
| r3-head-1336 | publishers | 138 | 11 | 0 | 0 | 0.634 | 57.22 |
| r3-head-1406 | publishers | 138 | 11 | 0 | 0 | 0.763 | 459.2 |
| r8-inbox | inbox-duplicate | 3 | 0 | 0 | 0 | 0.614 | 1.032 |
| r8-inbox | inbox-first | 3 | 0 | 0 | 0 | 1.181 | 1.469 |

Cells flagged for latency (bimodal p50 or a >10x outlier):

| run | lane | row | payload_bytes | batch_size | p50_ms_median | p50_spread_ratio | max_over_p50 | msgs_spread_ratio |
|---|---|---|---|---|---|---|---|---|
| r1-b | endtoend | Princz | 512 | 1 | 2.724 | 1.022 | 24.96 | 3.303 |
| r1-b | endtoend | Princz | 8192 | 1 | 2.551 | 1.034 | 26.70 | 3.563 |
| r2-base | endtoend | Princz | 8192 | 1 | 2.583 | 1.003 | 22.03 | 3.113 |
| r2-head2 | endtoend | PrinczDispatcher-kafka-linger0-p16 | 8192 | 1 | 2.119 | 1.047 | 12.21 | 2.167 |
| r2-base | endtoend | PrinczDispatcher-kafka-linger0-p16 | 8192 | 100 | 23.03 | 1.629 | 16.88 | 4.350 |
| r2-base2 | endtoend | PrinczDispatcher-kafka-linger0-p16 | 8192 | 100 | 16.85 | 1.109 | 24.48 | 1.668 |
| r2-head2 | endtoend | PrinczDispatcher-kafka-linger0-p16-batch | 8192 | 1 | 2.108 | 1.031 | 12.07 | 2.068 |
| r1-b | endtoend | PrinczDispatcher-kafka-linger0-p16-batch | 8192 | 100 | 32.49 | 1.499 | 17.24 | 2.043 |
| r2-base2 | endtoend | PrinczDispatcher-kafka-p16-batch | 512 | 100 | 115.7 | 1.010 | 18.58 | 2.726 |
| r1-b | endtoend | PrinczDispatcher-kafkadekaf-p16 | 8192 | 100 | 30.48 | 1.218 | 10.16 | 2.209 |
| r2-base | endtoend | PrinczDispatcher-kafkadekaf-p16 | 8192 | 100 | 28.69 | 1.619 | 13.22 | 3.145 |
| r2-base2 | endtoend | PrinczDispatcher-kafkadekaf-p16 | 8192 | 100 | 28.77 | 2.028 | 2.373 | 1.493 |
| r2-head2 | endtoend | PrinczDispatcher-kafkadekaf-p16-batch | 512 | 1 | 1.966 | 1.015 | 27.89 | 3.664 |
| r1-b | endtoend | PrinczDispatcher-nats-p16 | 512 | 1 | 2.022 | 1.008 | 12.84 | 2.201 |
| r2-base | endtoend | PrinczDispatcher-nats-p16 | 512 | 1 | 1.940 | 1.044 | 12.87 | 2.166 |
| r1-b | endtoend | PrinczDispatcher-nats-p16 | 8192 | 1 | 2.140 | 1.022 | 11.27 | 2.058 |
| r2-head2 | endtoend | PrinczDispatcher-nats-p16 | 8192 | 100 | 13.88 | 1.079 | 25.78 | 3.496 |
| r1-b | endtoend | PrinczDispatcher-nats-p16-batch | 512 | 1 | 1.976 | 1.039 | 12.92 | 2.157 |
| r2-base | endtoend | PrinczDispatcher-nats-p16-batch | 512 | 1 | 1.934 | 1.020 | 12.94 | 2.194 |
| r1-b | endtoend | PrinczDispatcher-nats-p16-batch | 8192 | 1 | 2.211 | 1.027 | 12.50 | 2.142 |
| r2-base | endtoend | PrinczDispatcher-nats-p16-batch | 8192 | 1 | 2.122 | 1.017 | 10.20 | 1.916 |
| r1-b | endtoend | PrinczDispatcher-nats-p16-batch | 8192 | 100 | 20.38 | 1.180 | 18.15 | 2.938 |
| r2-head2 | endtoend | PrinczDispatcher-p16 | 8192 | 100 | 15.98 | 1.433 | 14.67 | 3.294 |
| r2-base2 | endtoend | PrinczDispatcher-p16-deleteinline | 8192 | 100 | 15.72 | 1.266 | 24.06 | 2.605 |
| r2-head2 | endtoend | PrinczDispatcher-p16-deleteinline | 8192 | 100 | 14.87 | 1.007 | 24.96 | 3.321 |
| r1-b | endtoend | PrinczDispatcher-p64 | 8192 | 1 | 2.053 | 1.014 | 12.20 | 2.136 |
| r2-base | endtoend | PrinczDispatcher-p64 | 8192 | 100 | 19.71 | 1.282 | 22.84 | 2.442 |
| r2-base2 | endtoend | PrinczDispatcher-p64-asynccommit | 8192 | 100 | 21.35 | 1.665 | 14.83 | 3.044 |
| r1-b | endtoend | PrinczDispatcher-p64-batch | 512 | 1 | 1.913 | 1.020 | 13.22 | 2.197 |
| r2-base2 | endtoend | PrinczDispatcher-p64-batch | 8192 | 100 | 14.38 | 1.533 | 16.17 | 3.663 |
| r1-b | endtoend | PrinczDispatcher-p64-delete | 8192 | 1 | 2.221 | 1.021 | 11.10 | 2.001 |
| r1-b | endtoend | Wolverine-native | 512 | 1 | 1.241 | 1.056 | 54.71 | 6.291 |
| r2-base2 | endtoend | Wolverine-native | 512 | 1 | 1.265 | 1.029 | 52.04 | 5.898 |
| r2-base2 | endtoend | Wolverine-native | 512 | 100 | 325.6 | 2.798 | 3.764 | 1.712 |
| r1-b | endtoend | Wolverine-native | 8192 | 1 | 1.324 | 1.077 | 56.15 | 6.127 |
| r1-b | endtoend | Wolverine-native | 8192 | 100 | 318.1 | 2.691 | 2.666 | 2.170 |
| r2-head2 | endtoend | Wolverine-native-confirmed | 512 | 1 | 1.529 | 1.017 | 62.58 | 7.167 |
| r1-a | producer | CAP | 512 | 1 | 1.390 | 1.051 | 14.48 | 1.737 |
| r1-b | producer | CAP | 512 | 1 | 1.394 | 1.023 | 48.26 | 3.264 |
| r1-a | producer | CAP | 8192 | 1 | 1.620 | 1.022 | 11.80 | 1.566 |
| r1-b | producer | CAP | 8192 | 1 | 1.571 | 1.003 | 48.30 | 3.348 |
| r1-a | producer | CAP | 8192 | 100 | 64.38 | 2.280 | 5.629 | 2.318 |
| r1-b | producer | CAP | 8192 | 100 | 65.05 | 1.184 | 10.37 | 1.222 |
| r1-b | producer | EricksonLopez | 512 | 1 | 1.876 | 1.049 | 36.39 | 1.030 |
| r2-head | producer | EricksonLopez | 512 | 1 | 1.436 | 1.015 | 55.53 | 3.686 |
| r2-head2 | producer | EricksonLopez | 512 | 1 | 1.515 | 1.010 | 11.67 | 1.545 |
| r2-head | producer | EricksonLopez | 512 | 100 | 3.933 | 1.027 | 22.03 | 1.514 |
| r2-head2 | producer | EricksonLopez | 8192 | 1 | 1.601 | 1.019 | 18.43 | 1.887 |
| r2-base | producer | EricksonLopez | 8192 | 100 | 14.10 | 1.029 | 26.60 | 2.226 |
| r2-base2 | producer | MassTransit | 512 | 100 | 12.28 | 1.092 | 30.50 | 3.877 |
| r2-base2 | producer | MassTransit | 8192 | 100 | 22.83 | 1.155 | 16.38 | 1.742 |
| r2-base2 | producer | Princz | 512 | 1 | 1.462 | 1.031 | 46.62 | 3.220 |
| r2-base2 | producer | Princz | 512 | 100 | 2.721 | 1.035 | 27.91 | 1.082 |
| r1-a | producer | Princz | 8192 | 1 | 1.443 | 1.013 | 14.76 | 1.690 |
| r2-base2 | producer | Princz | 8192 | 1 | 1.534 | 1.016 | 45.31 | 3.213 |
| r1-a | producer | Princz | 8192 | 100 | 8.127 | 1.813 | 21.23 | 1.019 |
| r2-base2 | producer | Princz | 8192 | 100 | 11.04 | 2.966 | 7.738 | 1.208 |
| r1-a | producer | PrinczArray | 512 | 1 | 1.453 | 1.001 | 16.84 | 1.788 |
| r2-base2 | producer | PrinczArray | 512 | 1 | 1.521 | 1.040 | 47.67 | 3.396 |
| r1-a | producer | PrinczArray | 512 | 100 | 2.170 | 1.055 | 11.41 | 1.145 |
| r2-base2 | producer | PrinczArray | 512 | 100 | 2.146 | 1.011 | 31.51 | 1.588 |
| r1-a | producer | PrinczArray | 8192 | 1 | 1.532 | 1.050 | 14.90 | 1.682 |
| r2-base2 | producer | PrinczArray | 8192 | 1 | 1.545 | 1.070 | 44.93 | 3.152 |
| r1-a | producer | PrinczArray | 8192 | 100 | 32.81 | 4.209 | 32.48 | 1.220 |
| r2-base | producer | PrinczArray | 8192 | 100 | 10.52 | 1.119 | 34.18 | 2.553 |
| r2-base2 | producer | PrinczArray | 8192 | 100 | 31.29 | 4.338 | 11.36 | 2.792 |
| r1-a | producer | PrinczArrayOneTrip | 512 | 1 | 1.173 | 1.037 | 56.94 | 3.781 |
| r1-b | producer | PrinczArrayOneTrip | 512 | 1 | 1.178 | 1.010 | 20.26 | 1.946 |
| r2-head | producer | PrinczArrayOneTrip | 512 | 1 | 1.173 | 1.024 | 74.10 | 4.436 |
| r1-b | producer | PrinczArrayOneTrip | 512 | 100 | 1.769 | 1.036 | 88.36 | 3.522 |
| r2-head | producer | PrinczArrayOneTrip | 512 | 100 | 1.725 | 1.014 | 52.42 | 1.684 |
| r1-b | producer | PrinczArrayOneTrip | 8192 | 1 | 1.236 | 1.016 | 54.65 | 3.628 |
| r2-head | producer | PrinczArrayOneTrip | 8192 | 1 | 1.191 | 1.019 | 80.39 | 4.903 |
| r1-a | producer | PrinczArrayOneTrip | 8192 | 100 | 10.66 | 1.083 | 30.35 | 2.544 |
| r1-b | producer | PrinczArrayOneTrip | 8192 | 100 | 40.85 | 4.668 | 36.13 | 1.102 |
| r2-head | producer | PrinczCopy | 512 | 1 | 1.710 | 1.019 | 14.84 | 1.679 |
| r2-head | producer | PrinczCopy | 512 | 100 | 2.231 | 1.061 | 14.22 | 1.734 |
| r2-head | producer | PrinczCopy | 8192 | 1 | 1.835 | 1.025 | 13.18 | 1.632 |
| r1-a | producer | PrinczCopy | 8192 | 100 | 15.07 | 1.491 | 12.93 | 1.135 |
| r2-head | producer | PrinczOneTrip | 512 | 1 | 1.093 | 1.024 | 23.84 | 2.178 |
| r1-a | producer | PrinczOneTrip | 512 | 100 | 2.111 | 1.156 | 64.16 | 3.597 |
| r1-b | producer | PrinczOneTrip | 512 | 100 | 2.164 | 1.063 | 14.55 | 1.902 |
| r2-head | producer | PrinczOneTrip | 512 | 100 | 2.114 | 1.047 | 12.46 | 1.978 |
| r1-a | producer | PrinczOneTrip | 8192 | 1 | 1.156 | 1.049 | 20.02 | 2.046 |
| r1-b | producer | PrinczOneTrip | 8192 | 1 | 1.170 | 1.020 | 21.15 | 2.040 |
| r2-head | producer | PrinczOneTrip | 8192 | 1 | 1.150 | 1.032 | 20.26 | 2.001 |
| r1-a | producer | PrinczOneTrip | 8192 | 100 | 52.51 | 2.249 | 19.16 | 1.358 |
| r1-b | producer | PrinczOneTrip | 8192 | 100 | 8.030 | 1.136 | 21.69 | 1.100 |
| r2-base | producer | PrinczOneTrip | 8192 | 100 | 6.183 | 1.055 | 57.96 | 3.745 |
| r2-head | producer | PrinczOneTrip | 8192 | 100 | 7.230 | 1.024 | 14.07 | 1.230 |
| r1-b | producer | SlimMessageBus | 512 | 1 | 1.449 | 1.016 | 14.88 | 1.686 |
| r2-head2 | producer | SlimMessageBus | 512 | 1 | 1.422 | 1.008 | 12.84 | 1.594 |
| r1-b | producer | SlimMessageBus | 8192 | 1 | 1.652 | 1.024 | 10.61 | 1.506 |
| r2-head2 | producer | SlimMessageBus | 8192 | 1 | 1.550 | 1.016 | 53.58 | 3.632 |
| r1-a | producer | Wolverine | 512 | 1 | 1.427 | 1.015 | 62.88 | 4.075 |
| r1-a | producer | Wolverine | 512 | 100 | 2.958 | 1.009 | 22.75 | 1.011 |
| r2-base2 | producer | Wolverine | 512 | 100 | 3.507 | 1.133 | 109.9 | 1.871 |
| r1-a | producer | Wolverine | 8192 | 1 | 1.551 | 1.012 | 37.16 | 2.796 |
| r1-a | producer | Wolverine | 8192 | 100 | 14.69 | 2.972 | 31.11 | 3.796 |
| r2-base2 | producer | Wolverine | 8192 | 100 | 11.61 | 1.135 | 31.88 | 2.227 |
| r2-head | producer | Wolverine-native-publish-batched | 512 | 1 | 1.416 | 1.023 | 46.33 | 3.286 |
| r2-head2 | producer | Wolverine-native-publish-batched | 8192 | 1 | 1.568 | 1.010 | 13.90 | 1.632 |
| r1-a | producer | Wolverine-native-publish-batched | 8192 | 100 | 10.71 | 1.198 | 33.82 | 2.481 |
| r2-base2 | producer | Wolverine-native-publish-batched | 8192 | 100 | 11.35 | 1.039 | 31.59 | 2.642 |
| r2-base | producer | Wolverine-native-store-batch | 8192 | 100 | 13.26 | 1.103 | 26.98 | 2.364 |
| r2-base2 | producer | Wolverine-native-store-batch | 8192 | 100 | 13.59 | 1.060 | 26.40 | 2.240 |
| r2-head2 | producer | Wolverine-native-store-batch | 8192 | 100 | 14.98 | 1.006 | 24.33 | 2.220 |

Cells with speed modes (max/min sample msg/s > 2):

| run | lane | row | payload_bytes | batch_size | msgs_min | msgs_median | msgs_max | msgs_spread_ratio |
|---|---|---|---|---|---|---|---|---|
| r1-a | complete | EricksonLopez | 512 | 100 | 27,495 | 67,664 | 68,118 | 2.477 |
| r1-a | complete | EricksonLopez | 8192 | 1 | 296.3 | 737.1 | 753.3 | 2.542 |
| r1-a | complete | EricksonLopez | 8192 | 100 | 10,751 | 36,209 | 37,501 | 3.488 |
| r2-base | complete | MassTransit-replica | 512 | 100 | 6,873 | 17,170 | 18,985 | 2.762 |
| r2-base2 | complete | MassTransit-replica | 512 | 100 | 6,505 | 15,283 | 17,830 | 2.741 |
| r2-head | complete | MassTransit-replica | 512 | 100 | 8,313 | 17,166 | 17,525 | 2.108 |
| r2-head2 | complete | MassTransit-replica | 512 | 100 | 8,629 | 16,021 | 18,636 | 2.160 |
| r1-b | complete | Princz | 512 | 100 | 29,503 | 71,107 | 72,424 | 2.455 |
| r1-a | complete | Princz | 8192 | 1 | 340.5 | 366.2 | 870.3 | 2.556 |
| r1-b | complete | Princz | 8192 | 1 | 284.6 | 297.2 | 925.0 | 3.250 |
| r1-a | complete | Princz | 8192 | 100 | 7,031 | 13,128 | 68,082 | 9.682 |
| r1-b | complete | Princz-delete | 8192 | 1 | 328.0 | 330.6 | 935.9 | 2.853 |
| r1-a | complete | Princz-deleteinline | 512 | 100 | 32,508 | 32,783 | 86,438 | 2.659 |
| r1-b | complete | Princz-deleteinline | 512 | 100 | 28,196 | 28,494 | 88,651 | 3.144 |
| r1-a | complete | Princz-deleteinline | 8192 | 1 | 278.0 | 874.2 | 885.8 | 3.187 |
| r1-b | complete | Princz-deleteinline | 8192 | 1 | 287.4 | 300.9 | 914.6 | 3.182 |
| r1-a | complete | Princz-deleteinline | 8192 | 100 | 12,136 | 72,302 | 72,330 | 5.960 |
| r1-b | complete | Princz-deleteinline | 8192 | 100 | 26,142 | 72,332 | 73,920 | 2.828 |
| r1-a | complete | Princz-plainsource | 512 | 100 | 6,283 | 17,990 | 70,620 | 11.24 |
| r1-b | complete | Princz-plainsource | 512 | 100 | 26,796 | 68,314 | 69,943 | 2.610 |
| r1-b | complete | Princz-plainsource | 8192 | 1 | 286.4 | 306.1 | 941.0 | 3.286 |
| r1-a | complete | Princz-plainsource | 8192 | 100 | 4,817 | 12,256 | 71,856 | 14.92 |
| r1-a | complete | Princz-readbuffer | 512 | 100 | 27,918 | 67,774 | 69,968 | 2.506 |
| r1-a | complete | Princz-readbuffer | 8192 | 1 | 275.8 | 863.5 | 878.2 | 3.185 |
| r1-b | complete | Princz-readbuffer | 8192 | 1 | 328.4 | 868.1 | 897.1 | 2.732 |
| r1-a | complete | Princz-readbuffer | 8192 | 100 | 11,468 | 51,911 | 69,431 | 6.055 |
| r1-a | complete | Princz-split | 8192 | 1 | 357.3 | 862.7 | 869.5 | 2.434 |
| r1-a | complete | Princz-split | 8192 | 100 | 27,514 | 70,855 | 73,421 | 2.668 |
| r1-a | complete | SlimMessageBus | 512 | 100 | 28,594 | 30,627 | 63,615 | 2.225 |
| r1-b | complete | SlimMessageBus | 512 | 100 | 26,576 | 29,447 | 65,277 | 2.456 |
| r1-a | complete | SlimMessageBus | 8192 | 1 | 286.8 | 858.1 | 899.0 | 3.134 |
| r1-a | complete | Wolverine | 512 | 100 | 27,495 | 77,188 | 78,596 | 2.859 |
| r1-a | complete | Wolverine | 8192 | 1 | 289.1 | 357.9 | 855.8 | 2.960 |
| r1-b | complete | Wolverine | 8192 | 1 | 275.8 | 344.7 | 875.1 | 3.174 |
| r1-b | complete | Wolverine | 8192 | 100 | 13,713 | 40,312 | 41,028 | 2.992 |
| r1-b | endtoend | Princz | 512 | 1 | 108.0 | 355.7 | 356.6 | 3.303 |
| r1-b | endtoend | Princz | 8192 | 1 | 109.6 | 386.1 | 390.6 | 3.563 |
| r2-base | endtoend | Princz | 8192 | 1 | 124.4 | 383.5 | 387.1 | 3.113 |
| r2-head2 | endtoend | PrinczDispatcher-kafka-linger0-p16 | 8192 | 1 | 213.9 | 460.6 | 463.5 | 2.167 |
| r2-base | endtoend | PrinczDispatcher-kafka-linger0-p16 | 8192 | 100 | 1,077 | 1,652 | 4,685 | 4.350 |
| r2-head2 | endtoend | PrinczDispatcher-kafka-linger0-p16-batch | 8192 | 1 | 223.3 | 450.9 | 461.8 | 2.068 |
| r1-b | endtoend | PrinczDispatcher-kafka-linger0-p16-batch | 8192 | 100 | 763.6 | 1,537 | 1,560 | 2.043 |
| r2-base2 | endtoend | PrinczDispatcher-kafka-p16-batch | 512 | 100 | 316.1 | 818.0 | 861.5 | 2.726 |
| r1-b | endtoend | PrinczDispatcher-kafkadekaf-p16 | 8192 | 100 | 1,530 | 2,557 | 3,379 | 2.209 |
| r2-base | endtoend | PrinczDispatcher-kafkadekaf-p16 | 8192 | 100 | 1,027 | 2,604 | 3,229 | 3.145 |
| r2-head2 | endtoend | PrinczDispatcher-kafkadekaf-p16-batch | 512 | 1 | 135.1 | 494.4 | 495.0 | 3.664 |
| r2-head2 | endtoend | PrinczDispatcher-kafkadekaf-p16-batch | 512 | 100 | 5,120 | 7,190 | 11,641 | 2.274 |
| r1-b | endtoend | PrinczDispatcher-nats-p16 | 512 | 1 | 221.8 | 249.6 | 488.1 | 2.201 |
| r2-base | endtoend | PrinczDispatcher-nats-p16 | 512 | 1 | 233.6 | 259.2 | 505.9 | 2.166 |
| r1-b | endtoend | PrinczDispatcher-nats-p16 | 8192 | 1 | 226.9 | 459.4 | 467.0 | 2.058 |
| r2-head2 | endtoend | PrinczDispatcher-nats-p16 | 8192 | 100 | 2,030 | 6,507 | 7,096 | 3.496 |
| r1-b | endtoend | PrinczDispatcher-nats-p16-batch | 512 | 1 | 226.8 | 279.3 | 489.1 | 2.157 |
| r2-base | endtoend | PrinczDispatcher-nats-p16-batch | 512 | 1 | 229.0 | 499.7 | 502.3 | 2.194 |
| r1-b | endtoend | PrinczDispatcher-nats-p16-batch | 512 | 100 | 8,168 | 11,823 | 17,246 | 2.111 |
| r1-b | endtoend | PrinczDispatcher-nats-p16-batch | 8192 | 1 | 208.0 | 440.4 | 445.5 | 2.142 |
| r1-b | endtoend | PrinczDispatcher-nats-p16-batch | 8192 | 100 | 1,812 | 5,041 | 5,325 | 2.938 |
| r2-head2 | endtoend | PrinczDispatcher-p16 | 8192 | 100 | 1,861 | 5,345 | 6,129 | 3.294 |
| r2-base2 | endtoend | PrinczDispatcher-p16-deleteinline | 8192 | 100 | 1,889 | 4,759 | 4,921 | 2.605 |
| r2-head2 | endtoend | PrinczDispatcher-p16-deleteinline | 8192 | 100 | 1,901 | 6,112 | 6,315 | 3.321 |
| r1-b | endtoend | PrinczDispatcher-p64 | 512 | 100 | 9,607 | 24,283 | 25,348 | 2.639 |
| r1-b | endtoend | PrinczDispatcher-p64 | 8192 | 1 | 224.1 | 476.8 | 478.8 | 2.136 |
| r2-base | endtoend | PrinczDispatcher-p64 | 8192 | 100 | 1,903 | 4,185 | 4,648 | 2.442 |
| r2-base2 | endtoend | PrinczDispatcher-p64-asynccommit | 8192 | 100 | 1,831 | 3,872 | 5,574 | 3.044 |
| r1-b | endtoend | PrinczDispatcher-p64-batch | 512 | 1 | 231.8 | 508.4 | 509.4 | 2.197 |
| r2-base2 | endtoend | PrinczDispatcher-p64-batch | 8192 | 100 | 1,851 | 5,079 | 6,778 | 3.663 |
| r1-b | endtoend | PrinczDispatcher-p64-delete | 8192 | 1 | 219.6 | 428.9 | 439.4 | 2.001 |
| r1-b | endtoend | Wolverine-native | 512 | 1 | 123.9 | 125.5 | 779.7 | 6.291 |
| r2-base2 | endtoend | Wolverine-native | 512 | 1 | 129.5 | 736.7 | 763.6 | 5.898 |
| r1-b | endtoend | Wolverine-native | 8192 | 1 | 115.6 | 686.9 | 708.4 | 6.127 |
| r1-b | endtoend | Wolverine-native | 8192 | 100 | 310.3 | 318.5 | 673.4 | 2.170 |
| r2-head2 | endtoend | Wolverine-native-confirmed | 512 | 1 | 91.23 | 630.3 | 653.8 | 7.167 |
| r2-base2 | process | SlimMessageBus-replica | 8192 | 100 | 772,968 | 1,008,470 | 1,620,210 | 2.096 |
| r1-b | producer | CAP | 512 | 1 | 212.9 | 213.2 | 694.8 | 3.264 |
| r1-b | producer | CAP | 8192 | 1 | 187.7 | 621.1 | 628.6 | 3.348 |
| r1-a | producer | CAP | 8192 | 100 | 603.0 | 1,385 | 1,398 | 2.318 |
| r2-head | producer | EricksonLopez | 512 | 1 | 186.1 | 189.2 | 686.1 | 3.686 |
| r2-base | producer | EricksonLopez | 8192 | 100 | 3,165 | 6,520 | 7,047 | 2.226 |
| r2-base2 | producer | MassTransit | 512 | 100 | 2,037 | 5,478 | 7,899 | 3.877 |
| r2-base2 | producer | Princz | 512 | 1 | 205.2 | 211.9 | 660.9 | 3.220 |
| r2-base2 | producer | Princz | 8192 | 1 | 201.6 | 202.6 | 647.6 | 3.213 |
| r2-base2 | producer | PrinczArray | 512 | 1 | 196.1 | 197.3 | 666.0 | 3.396 |
| r2-base2 | producer | PrinczArray | 8192 | 1 | 200.8 | 206.9 | 632.8 | 3.152 |
| r2-base | producer | PrinczArray | 8192 | 100 | 3,535 | 8,457 | 9,025 | 2.553 |
| r2-base2 | producer | PrinczArray | 8192 | 100 | 1,766 | 2,231 | 4,932 | 2.792 |
| r1-a | producer | PrinczArrayOneTrip | 512 | 1 | 220.0 | 221.8 | 831.8 | 3.781 |
| r2-head | producer | PrinczArrayOneTrip | 512 | 1 | 181.9 | 190.0 | 806.9 | 4.436 |
| r1-b | producer | PrinczArrayOneTrip | 512 | 100 | 10,142 | 33,786 | 35,719 | 3.522 |
| r1-b | producer | PrinczArrayOneTrip | 8192 | 1 | 217.9 | 221.0 | 790.7 | 3.628 |
| r2-head | producer | PrinczArrayOneTrip | 8192 | 1 | 167.6 | 190.9 | 821.6 | 4.903 |
| r1-a | producer | PrinczArrayOneTrip | 8192 | 100 | 3,466 | 8,799 | 8,819 | 2.544 |
| r2-head | producer | PrinczOneTrip | 512 | 1 | 421.9 | 519.9 | 918.8 | 2.178 |
| r1-a | producer | PrinczOneTrip | 512 | 100 | 9,176 | 30,925 | 33,002 | 3.597 |
| r1-a | producer | PrinczOneTrip | 8192 | 1 | 414.5 | 495.0 | 848.2 | 2.046 |
| r1-b | producer | PrinczOneTrip | 8192 | 1 | 411.3 | 831.5 | 839.0 | 2.040 |
| r2-head | producer | PrinczOneTrip | 8192 | 1 | 428.9 | 499.4 | 858.0 | 2.001 |
| r2-base | producer | PrinczOneTrip | 8192 | 100 | 4,198 | 14,681 | 15,720 | 3.745 |
| r2-head2 | producer | SlimMessageBus | 8192 | 1 | 175.5 | 630.1 | 637.3 | 3.632 |
| r1-a | producer | Wolverine | 512 | 1 | 168.2 | 175.2 | 685.5 | 4.075 |
| r1-a | producer | Wolverine | 8192 | 1 | 227.8 | 633.9 | 637.0 | 2.796 |
| r1-a | producer | Wolverine | 8192 | 100 | 1,727 | 1,870 | 6,558 | 3.796 |
| r2-base2 | producer | Wolverine | 8192 | 100 | 2,998 | 5,791 | 6,676 | 2.227 |
| r2-head | producer | Wolverine-native-publish-batched | 512 | 1 | 213.7 | 697.1 | 702.1 | 3.286 |
| r2-head2 | producer | Wolverine-native-publish-batched | 512 | 100 | 12,899 | 19,587 | 28,359 | 2.199 |
| r1-a | producer | Wolverine-native-publish-batched | 8192 | 100 | 3,348 | 5,611 | 8,308 | 2.481 |
| r2-base2 | producer | Wolverine-native-publish-batched | 8192 | 100 | 3,392 | 8,622 | 8,960 | 2.642 |
| r2-base | producer | Wolverine-native-store-batch | 8192 | 100 | 3,182 | 6,000 | 7,523 | 2.364 |
| r2-base2 | producer | Wolverine-native-store-batch | 8192 | 100 | 3,061 | 6,804 | 6,858 | 2.240 |
| r2-head2 | producer | Wolverine-native-store-batch | 8192 | 100 | 3,075 | 6,738 | 6,827 | 2.220 |
| r3-head-1406 | publishers | Confluent.Kafka-confirmed-raw-batch-p16 | 8192 | 100 | 368.9 | 694.0 | 891.4 | 2.416 |
| r1-b | publishers | Confluent.Kafka-confirmed-raw-fsync-batch-p16 | 51200 | 100 | 292.9 | 326.6 | 926.3 | 3.163 |
| r1-b | publishers | Confluent.Kafka-confirmed-raw-linger0-batch-p16 | 8192 | 100 | 1,131 | 1,149 | 3,981 | 3.521 |
| r2-base | publishers | Confluent.Kafka-confirmed-raw-linger0-batch-p16 | 8192 | 100 | 527.6 | 837.9 | 1,175 | 2.227 |
| r2-head | publishers | Confluent.Kafka-confirmed-raw-linger0-batch-p16 | 51200 | 100 | 1,502 | 3,024 | 3,046 | 2.028 |
| r3-base-1327 | publishers | Confluent.Kafka-confirmed-raw-linger0-batch-p16 | 51200 | 100 | 1,327 | 2,066 | 2,838 | 2.138 |
| r1-b | publishers | Confluent.Kafka-confirmed-raw-linger0-p16 | 8192 | 100 | 670.0 | 854.3 | 2,236 | 3.338 |
| r2-base2 | publishers | Confluent.Kafka-confirmed-raw-linger0-p16 | 8192 | 100 | 1,750 | 1,876 | 6,276 | 3.586 |
| r2-head | publishers | Confluent.Kafka-confirmed-raw-linger0-p16 | 8192 | 100 | 510.5 | 791.2 | 1,089 | 2.134 |
| r3-head-1336 | publishers | Confluent.Kafka-confirmed-raw-linger0-p16 | 8192 | 100 | 1,625 | 3,608 | 10,173 | 6.260 |
| r2-head | publishers | Confluent.Kafka-confirmed-raw-linger0-p16 | 51200 | 100 | 719.4 | 802.2 | 1,648 | 2.291 |
| r3-base-1355 | publishers | Confluent.Kafka-confirmed-raw-linger0-p16 | 51200 | 100 | 1,342 | 2,728 | 2,814 | 2.096 |
| r1-a | publishers | Confluent.Kafka-confirmed-raw-p64 | 51200 | 100 | 990.9 | 2,676 | 3,070 | 3.098 |
| r2-base2 | publishers | Confluent.Kafka-confirmed-raw-p64 | 51200 | 100 | 1,477 | 2,372 | 3,190 | 2.159 |
| r2-head2 | publishers | Confluent.Kafka-confirmed-raw-p64 | 51200 | 100 | 935.0 | 1,335 | 2,727 | 2.916 |
| r2-base2 | publishers | Dekaf-confirmed-raw-batch-p16 | 8192 | 100 | 2,068 | 2,082 | 7,546 | 3.649 |
| r2-head2 | publishers | Dekaf-confirmed-raw-batch-p16 | 8192 | 100 | 2,175 | 9,712 | 9,848 | 4.528 |
| r3-head-1336 | publishers | Dekaf-confirmed-raw-batch-p16 | 8192 | 100 | 3,496 | 9,436 | 9,609 | 2.748 |
| r2-head2 | publishers | Dekaf-confirmed-raw-batch-p16 | 51200 | 100 | 1,398 | 2,836 | 2,949 | 2.110 |
| r1-b | publishers | Dekaf-confirmed-raw-linger5-batch-p16 | 8192 | 100 | 2,297 | 12,749 | 12,857 | 5.598 |
| r2-head | publishers | Dekaf-confirmed-raw-linger5-batch-p16 | 8192 | 100 | 2,299 | 8,008 | 8,183 | 3.559 |
| r3-head-1336 | publishers | Dekaf-confirmed-raw-linger5-batch-p16 | 8192 | 100 | 2,246 | 11,906 | 13,222 | 5.886 |
| r3-head-1406 | publishers | Dekaf-confirmed-raw-linger5-batch-p16 | 8192 | 100 | 2,337 | 3,969 | 13,056 | 5.586 |
| r2-base2 | publishers | Dekaf-confirmed-raw-linger5-batch-p16 | 51200 | 100 | 875.1 | 1,487 | 3,156 | 3.607 |
| r2-head | publishers | Dekaf-confirmed-raw-linger5-batch-p16 | 51200 | 100 | 1,286 | 2,271 | 2,916 | 2.267 |
| r3-head-1406 | publishers | Dekaf-confirmed-raw-linger5-batch-p16 | 51200 | 100 | 1,422 | 2,942 | 3,099 | 2.180 |
| r2-head2 | publishers | Dekaf-confirmed-raw-linger5-fsync-batch-p16 | 512 | 1 | 105.1 | 113.6 | 399.8 | 3.804 |
| r1-a | publishers | Dekaf-confirmed-raw-linger5-fsync-batch-p16 | 8192 | 100 | 1,568 | 3,480 | 3,516 | 2.242 |
| r3-head-1336 | publishers | Dekaf-confirmed-raw-linger5-fsync-batch-p16 | 8192 | 100 | 1,403 | 1,485 | 2,882 | 2.053 |
| r3-base-1355 | publishers | Dekaf-confirmed-raw-linger5-fsync-batch-p16 | 51200 | 100 | 261.8 | 728.8 | 1,337 | 5.108 |
| r3-base-1355 | publishers | Dekaf-confirmed-raw-linger5-p16 | 51200 | 100 | 194.1 | 1,024 | 1,065 | 5.490 |
| r3-head-1336 | publishers | Dekaf-confirmed-raw-linger5-p16 | 51200 | 100 | 218.1 | 1,082 | 1,086 | 4.979 |
| r2-base2 | publishers | Dekaf-confirmed-raw-p16 | 512 | 100 | 3,484 | 6,195 | 7,180 | 2.061 |
| r2-base2 | publishers | Dekaf-confirmed-raw-p16 | 8192 | 100 | 1,677 | 4,646 | 5,850 | 3.489 |
| r3-head-1336 | publishers | Dekaf-confirmed-raw-p16 | 8192 | 100 | 1,790 | 4,116 | 5,613 | 3.136 |
| r3-head-1406 | publishers | Dekaf-confirmed-raw-p16 | 8192 | 100 | 1,934 | 2,568 | 4,011 | 2.075 |
| r2-head2 | publishers | Dekaf-confirmed-raw-p16 | 51200 | 100 | 641.0 | 951.4 | 1,363 | 2.126 |
| r2-head2 | publishers | Dekaf-confirmed-raw-p64 | 512 | 100 | 21,741 | 44,094 | 46,228 | 2.126 |
| r1-a | publishers | Dekaf-confirmed-raw-p64 | 8192 | 100 | 2,104 | 7,086 | 9,380 | 4.459 |
| r3-base-1355 | publishers | Dekaf-confirmed-raw-p64 | 8192 | 100 | 3,273 | 7,528 | 10,521 | 3.214 |
| r1-b | publishers | Dekaf-confirmed-raw-p64 | 51200 | 100 | 1,540 | 3,204 | 3,911 | 2.540 |
| r2-head2 | publishers | NATS.JetStream-confirmed-raw-batch-p16 | 512 | 100 | 12,152 | 27,821 | 27,858 | 2.293 |
| r2-base | publishers | NATS.JetStream-confirmed-raw-batch-p16 | 8192 | 100 | 2,399 | 8,603 | 11,287 | 4.705 |
| r2-head2 | publishers | NATS.JetStream-confirmed-raw-batch-p16 | 8192 | 100 | 2,281 | 2,324 | 13,880 | 6.084 |
| r3-head-1406 | publishers | NATS.JetStream-confirmed-raw-batch-p16 | 8192 | 100 | 4,000 | 11,158 | 11,833 | 2.958 |
| r1-b | publishers | NATS.JetStream-confirmed-raw-batch-p16 | 51200 | 100 | 1,293 | 2,450 | 2,716 | 2.101 |
| r2-base | publishers | NATS.JetStream-confirmed-raw-batch-p16 | 51200 | 100 | 1,464 | 2,872 | 3,058 | 2.088 |
| r2-base2 | publishers | NATS.JetStream-confirmed-raw-batch-p16 | 51200 | 100 | 956.6 | 1,433 | 2,425 | 2.535 |
| r2-base2 | publishers | NATS.JetStream-confirmed-raw-p16 | 8192 | 100 | 2,238 | 9,604 | 10,356 | 4.628 |
| r3-base-1355 | publishers | NATS.JetStream-confirmed-raw-p16 | 8192 | 100 | 4,271 | 12,058 | 13,826 | 3.237 |
| r3-head-1406 | publishers | NATS.JetStream-confirmed-raw-p16 | 8192 | 100 | 3,760 | 9,947 | 12,071 | 3.210 |
| r3-head-1406 | publishers | NATS.JetStream-confirmed-raw-p16 | 51200 | 100 | 1,078 | 1,410 | 2,881 | 2.672 |
| r1-b | publishers | NATS.JetStream-confirmed-raw-p64 | 8192 | 100 | 2,093 | 8,348 | 8,664 | 4.140 |
| r2-base2 | publishers | NATS.JetStream-confirmed-raw-p64 | 8192 | 100 | 4,000 | 6,648 | 9,347 | 2.337 |
| r3-head-1406 | publishers | NATS.JetStream-confirmed-raw-p64 | 8192 | 100 | 3,614 | 3,851 | 10,652 | 2.948 |
| r3-head-1336 | publishers | RabbitMQ.AMQP.Client-confirmed-raw-p16 | 8192 | 100 | 3,438 | 3,584 | 9,742 | 2.834 |
| r1-a | publishers | RabbitMQ.AMQP.Client-confirmed-raw-p16 | 51200 | 100 | 745.2 | 1,571 | 3,228 | 4.331 |
| r2-head2 | publishers | RabbitMQ.AMQP.Client-confirmed-raw-p16 | 51200 | 100 | 1,700 | 4,266 | 4,430 | 2.607 |
| r2-head2 | publishers | RabbitMQ.AMQP.Client-confirmed-raw-p64 | 512 | 100 | 21,605 | 40,547 | 43,912 | 2.033 |
| r3-base-1327 | publishers | RabbitMQ.AMQP.Client-confirmed-raw-p64 | 512 | 100 | 22,478 | 45,173 | 47,494 | 2.113 |
| r1-b | publishers | RabbitMQ.AMQP.Client-confirmed-raw-p64 | 8192 | 100 | 2,263 | 7,314 | 10,062 | 4.446 |
| r3-head-1336 | publishers | RabbitMQ.AMQP.Client-confirmed-raw-p64 | 8192 | 100 | 3,788 | 8,903 | 11,716 | 3.093 |
| r2-base | publishers | RabbitMQ.AMQP.Client-confirmed-raw-p64 | 51200 | 100 | 1,396 | 3,162 | 3,333 | 2.388 |
| r3-head-1406 | publishers | RabbitMQ.AMQP.Client-confirmed-raw-p64 | 51200 | 100 | 1,548 | 2,131 | 3,286 | 2.122 |
| r3-base-1355 | publishers | RabbitMQ.Client-confirmed-raw-batch-p16 | 8192 | 100 | 3,475 | 6,525 | 8,381 | 2.412 |
| r3-head-1336 | publishers | RabbitMQ.Client-confirmed-raw-batch-p16 | 8192 | 100 | 3,244 | 7,994 | 9,398 | 2.897 |
| r1-a | publishers | RabbitMQ.Client-confirmed-raw-p16 | 512 | 100 | 10,840 | 15,085 | 21,746 | 2.006 |
| r1-a | publishers | RabbitMQ.Client-confirmed-raw-p16 | 8192 | 100 | 2,156 | 7,599 | 8,750 | 4.060 |
| r1-b | publishers | RabbitMQ.Client-confirmed-raw-p16 | 8192 | 100 | 2,100 | 6,382 | 10,436 | 4.969 |
| r3-head-1336 | publishers | RabbitMQ.Client-confirmed-raw-p16 | 8192 | 100 | 3,091 | 5,840 | 6,677 | 2.160 |
| r2-base2 | publishers | RabbitMQ.Client-confirmed-raw-p16 | 51200 | 100 | 1,256 | 2,958 | 2,997 | 2.386 |
| r2-head | publishers | RabbitMQ.Client-confirmed-raw-p16 | 51200 | 100 | 1,414 | 2,720 | 3,082 | 2.180 |
| r3-head-1406 | publishers | RabbitMQ.Client-confirmed-raw-p16 | 51200 | 100 | 1,291 | 2,015 | 2,715 | 2.104 |
| r3-base-1355 | publishers | RabbitMQ.Client-confirmed-raw-p64 | 512 | 100 | 5,173 | 20,845 | 24,182 | 4.675 |
| r1-b | publishers | RabbitMQ.Client-confirmed-raw-p64 | 8192 | 100 | 2,096 | 8,981 | 9,494 | 4.529 |
| r2-base | publishers | RabbitMQ.Client-confirmed-raw-p64 | 8192 | 100 | 901.9 | 6,732 | 8,631 | 9.570 |
| r2-head | publishers | RabbitMQ.Client-confirmed-raw-p64 | 8192 | 100 | 2,169 | 6,555 | 7,949 | 3.665 |
| r2-head2 | publishers | RabbitMQ.Client-confirmed-raw-p64 | 8192 | 100 | 1,916 | 5,412 | 8,392 | 4.379 |
| r3-base-1355 | publishers | RabbitMQ.Client-confirmed-raw-p64 | 8192 | 100 | 3,468 | 7,758 | 7,889 | 2.275 |
| r3-head-1406 | publishers | RabbitMQ.Client-confirmed-raw-p64 | 8192 | 100 | 3,312 | 8,517 | 9,679 | 2.922 |
| r2-base | publishers | RabbitMQ.Client-confirmed-raw-zerocopy-batch-p16 | 8192 | 100 | 2,197 | 8,240 | 9,455 | 4.304 |
| r3-base-1355 | publishers | RabbitMQ.Client-confirmed-raw-zerocopy-batch-p16 | 8192 | 100 | 3,669 | 8,352 | 8,686 | 2.367 |
| r1-b | publishers | RabbitMQ.Client-confirmed-raw-zerocopy-batch-p16 | 51200 | 100 | 1,266 | 2,751 | 2,926 | 2.310 |
| r2-head | publishers | RabbitMQ.Client-confirmed-raw-zerocopy-batch-p16 | 51200 | 100 | 1,455 | 2,576 | 3,349 | 2.301 |
| r2-head2 | publishers | RabbitMQ.Client-confirmed-raw-zerocopy-batch-p16 | 51200 | 100 | 859.1 | 1,189 | 2,330 | 2.713 |
| r3-base-1355 | publishers | RabbitMQ.Client-confirmed-raw-zerocopy-batch-p16 | 51200 | 100 | 1,340 | 1,846 | 2,707 | 2.021 |
| r2-head2 | publishers | RabbitMQ.Client-confirmed-raw-zerocopy-p16 | 8192 | 100 | 2,069 | 6,238 | 10,342 | 4.999 |
| r3-base-1355 | publishers | RabbitMQ.Client-confirmed-raw-zerocopy-p16 | 8192 | 100 | 3,189 | 6,248 | 8,266 | 2.592 |
| r3-head-1336 | publishers | RabbitMQ.Client-confirmed-raw-zerocopy-p16 | 8192 | 100 | 2,928 | 6,311 | 8,477 | 2.895 |
| r2-base | publishers | RabbitMQ.Client-confirmed-raw-zerocopy-p16 | 51200 | 100 | 1,536 | 3,146 | 3,261 | 2.122 |
| r2-base2 | publishers | RabbitMQ.Client-confirmed-raw-zerocopy-p16 | 51200 | 100 | 1,510 | 3,274 | 3,378 | 2.237 |
| r2-head2 | publishers | RabbitMQ.Client-confirmed-raw-zerocopy-p16 | 51200 | 100 | 1,469 | 2,480 | 3,032 | 2.064 |
| r3-base-1355 | publishers | RabbitMQ.Client-confirmed-raw-zerocopy-p16 | 51200 | 100 | 1,196 | 2,798 | 3,042 | 2.544 |
| r1-a | read | EricksonLopez | 512 | 100 | 14,159 | 19,640 | 40,726 | 2.876 |
| r1-a | read | EricksonLopez | 8192 | 1 | 269.9 | 575.5 | 585.4 | 2.169 |
| r1-b | read | EricksonLopez | 8192 | 1 | 247.2 | 280.2 | 599.2 | 2.424 |
| r2-base2 | read | Princz-deleteinline | 512 | 1 | 823.8 | 2,099 | 2,172 | 2.636 |
| r1-a | read | SlimMessageBus | 512 | 100 | 17,713 | 42,828 | 42,972 | 2.426 |
| r1-b | read | SlimMessageBus | 8192 | 100 | 4,697 | 8,341 | 14,440 | 3.074 |

Allocation jitter inside one cell (top 20 by range as % of median; `sample0 - rest` is the first sample's B/op minus the median of the others):

| run | lane | row | payload_bytes | batch_size | alloc_min | alloc_median | alloc_max | alloc_range_bytes | alloc_range_pct | alloc_sample0_minus_rest_bytes |
|---|---|---|---|---|---|---|---|---|---|---|
| r2-base2 | producer | PrinczArrayOneTrip | 8192 | 100 | 1,616 | 1,616 | 103,349 | 101,733 | 6,295 | -50,867 |
| r2-head | producer | Princz | 8192 | 100 | 1,616 | 1,626 | 103,717 | 102,101 | 6,279 | -51,055 |
| r1-b | producer | PrinczArray | 8192 | 100 | 1,904 | 1,904 | 100,366 | 98,462 | 5,171 | -49,231 |
| r2-base2 | producer | PrinczArray | 8192 | 100 | 1,905 | 1,924 | 100,348 | 98,443 | 5,118 | -49,203 |
| r2-base | producer | Princz | 8192 | 100 | 2,234 | 2,243 | 100,723 | 98,489 | 4,391 | -49,249 |
| r1-a | producer | PrinczOneTrip | 8192 | 100 | 1,336 | 1,346 | 47,624 | 46,288 | 3,439 | -23,149 |
| r2-head2 | producer | Princz | 8192 | 100 | 1,616 | 1,635 | 54,467 | 52,851 | 3,232 | -26,435 |
| r1-a | producer | Princz | 8192 | 100 | 1,626 | 1,626 | 54,072 | 52,446 | 3,225 | 52,446 |
| r2-base2 | producer | Princz | 8192 | 100 | 1,608 | 1,618 | 47,642 | 46,034 | 2,845 | -23,022 |
| r2-head | producer | PrinczArray | 8192 | 100 | 1,904 | 1,904 | 54,334 | 52,430 | 2,754 | 52,430 |
| r2-base2 | publishers | RabbitMQ.Client-confirmed-raw-p4 | 51200 | 100 | 93,557 | 94,179 | 932,788 | 839,231 | 891.1 | -418,993 |
| r2-base | publishers | RabbitMQ.Client-confirmed-raw-p4 | 51200 | 100 | 92,983 | 94,679 | 827,619 | 734,636 | 775.9 | -368,166 |
| r3-base-1355 | publishers | RabbitMQ.Client-confirmed-raw-p64 | 51200 | 100 | 87,092 | 90,247 | 510,285 | 423,193 | 468.9 | 789 |
| r3-head-1406 | publishers | RabbitMQ.Client-confirmed-raw-p64 | 51200 | 100 | 88,270 | 91,942 | 510,454 | 422,184 | 459.2 | -356 |
| r3-base-1355 | publishers | RabbitMQ.Client-confirmed-raw-zerocopy-p16 | 51200 | 100 | 87,584 | 93,834 | 511,719 | 424,134 | 452.0 | 418,657 |
| r3-base-1355 | publishers | RabbitMQ.Client-confirmed-raw-zerocopy-batch-p16 | 51200 | 100 | 91,975 | 94,449 | 509,906 | 417,930 | 442.5 | 413,241 |
| r3-head-1406 | publishers | RabbitMQ.Client-confirmed-raw-p16 | 51200 | 100 | 93,463 | 95,666 | 514,235 | 420,772 | 439.8 | -208,222 |
| r1-b | producer | Princz | 512 | 100 | 1,625 | 1,626 | 6,086 | 4,460 | 274.3 | 4,460 |
| r1-b | producer | PrinczOneTrip | 512 | 100 | 1,336 | 1,352 | 4,622 | 3,286 | 243.0 | -1,651 |
| r2-base2 | producer | Princz | 512 | 100 | 2,269 | 2,287 | 6,757 | 4,488 | 196.2 | -2,253 |

First-sample effect on B/op per lane (sample 0 against the median of the other samples, in % of the cell median):

| lane | cells | sample0_higher | sample0_lower | median_pct | p90_pct | max_pct |
|---|---|---|---|---|---|---|
| complete | 288 | 63 | 53 | 0.000 | 1.667 | 99.80 |
| endtoend | 400 | 79 | 81 | -0.002 | 1.614 | 14.83 |
| inbox-duplicate | 23 | 2 | 2 | 0.047 | 0.421 | 2.348 |
| inbox-first | 23 | 5 | 3 | 0.149 | 0.722 | 1.642 |
| process | 60 | 1 | 5 | 0.000 | 0.000 | 6.655 |
| producer | 312 | 19 | 62 | -0.003 | 0.282 | 3,225 |
| publishers | 1349 | 248 | 279 | -0.004 | 2.266 | 446.2 |
| read | 288 | 91 | 86 | 0.021 | 7.388 | 38.82 |

The first sample is not systematically higher: in every lane about as many cells have sample 0 below the rest as above it, and the median effect is 0.0%. The large ranges are single spikes (Princz producer 8192 B x 100 up to 54 KB above a 1.6 KB floor; complete-lane cells that double from 768 B; publisher cells up to +450%), not a JIT warm-up pattern.

## R3. Publishers lane, focused rows, base df3522e against head

**What was measured.** The publishers lane only (operation as in R1), 5 samples x 20 iterations, rows selected by prefix: RabbitMQ.Client p16, p64, zerocopy, batch-p16; RabbitMQ.AMQP.Client; Confluent.Kafka; Dekaf; NATS.JetStream: 23 rows x 3 payloads x 2 batch sizes = 138 cells. Order: base (r3-base-1327, crashed at its 74th cell, failure c), head (r3-head-1336), base (r3-base-1355), head (r3-head-1406). R3 ran before R1 (13:27 to 14:24 local), so its noise floor comes from R1 afterwards.

**Rows the base lacked: none.** `df3522e` ran all 23 selected rows in r3-base-1355 (the guide expected it might not know some). r3-base-1327 measured 13 rows before it crashed: the 7 RabbitMQ.Client rows, the 2 AMQP 1.0 rows, and the Confluent.Kafka p16, batch-p16, p64, linger0-p16, linger0-batch-p16 rows, plus the fsync-batch-p16 row at 512 B x 1 (5 samples) and 512 B x 100 (3 samples). Dekaf and NATS rows have one base run only.

Noise floor used for R3 labels: the larger of the R1 publishers A/A p90 (36.7% msg/s, 6.6% B/op) and R3's own same-build drift p90 (base1355/base1327 27.6% and head1406/head1336 34.0% msg/s; 4.2% and 3.0% B/op), so 36.7% for msg/s and 6.6% for B/op. Up to four pairings (h1336/b1327, h1336/b1355, h1406/b1355, h1406/b1327); rows missing from r3-base-1327 have two.

Same base-versus-head warm-up confound as R2 (base: 50 operations; head: by time).

**U5, U6: `RabbitMQ.AMQP.Client-confirmed-raw-p16` and `-p64`, head against base, throughput:**

| row | payload_bytes | batch_size | base_msgs_median | base_msgs_min | base_msgs_max | head_msgs_median | head_msgs_min | head_msgs_max | pooled ratio | h1336/b1327 | h1336/b1355 | h1406/b1355 | h1406/b1327 | overlap | MWU p pooled | MWU p 1406 vs 1355 | msgs_label |
|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|
| RabbitMQ.AMQP.Client-confirmed-raw-p16 | 512 | 1 | 2,258 | 2,158 | 2,327 | 2,283 | 2,166 | 2,465 | 1.011 | 1.049 | 1.098 | 0.994 | 0.950 | yes | 0.481 | 0.690 | no difference shown on this host |
| RabbitMQ.AMQP.Client-confirmed-raw-p16 | 512 | 100 | 23,059 | 20,324 | 24,422 | 23,959 | 19,006 | 25,195 | 1.039 | 1.021 | 1.051 | 1.033 | 1.003 | yes | 0.481 | 0.690 | no difference shown on this host |
| RabbitMQ.AMQP.Client-confirmed-raw-p16 | 8192 | 1 | 2,096 | 2,012 | 2,163 | 2,100 | 2,036 | 2,251 | 1.002 | 1.022 | 1.030 | 0.989 | 0.981 | yes | 0.739 | 0.151 | no difference shown on this host |
| RabbitMQ.AMQP.Client-confirmed-raw-p16 | 8192 | 100 | 12,855 | 12,460 | 14,374 | 11,906 | 3,438 | 14,541 | 0.926 | 0.278 | 0.281 | 1.129 | 1.117 | yes | 0.853 | 0.032 | no difference shown on this host |
| RabbitMQ.AMQP.Client-confirmed-raw-p16 | 51200 | 1 | 1,486 | 1,411 | 1,608 | 1,541 | 1,452 | 1,607 | 1.037 | 0.998 | 0.958 | 1.033 | 1.077 | yes | 0.353 | 0.310 | no difference shown on this host |
| RabbitMQ.AMQP.Client-confirmed-raw-p16 | 51200 | 100 | 3,206 | 2,110 | 3,435 | 2,510 | 1,080 | 3,307 | 0.783 | 1.013 | 1.033 | 0.451 | 0.442 | yes | 0.190 | 0.008 | no difference shown on this host |
| RabbitMQ.AMQP.Client-confirmed-raw-p64 | 512 | 1 | 2,287 | 2,172 | 2,369 | 2,308 | 2,240 | 2,366 | 1.009 | 1.040 | 1.007 | 0.974 | 1.006 | yes | 0.579 | 0.016 | no difference shown on this host |
| RabbitMQ.AMQP.Client-confirmed-raw-p64 | 512 | 100 | 46,332 | 22,478 | 50,089 | 45,567 | 36,725 | 49,438 | 0.983 | 1.034 | 1.007 | 0.886 | 0.910 | yes | 0.912 | 0.310 | no difference shown on this host |
| RabbitMQ.AMQP.Client-confirmed-raw-p64 | 8192 | 1 | 2,022 | 1,974 | 2,072 | 2,029 | 1,964 | 2,094 | 1.003 | 1.004 | 1.030 | 1.015 | 0.990 | yes | 0.631 | 0.548 | no difference shown on this host |
| RabbitMQ.AMQP.Client-confirmed-raw-p64 | 8192 | 100 | 15,239 | 13,553 | 15,568 | 12,855 | 3,788 | 14,896 | 0.844 | 0.589 | 0.582 | 0.932 | 0.942 | yes | 0.000 | 0.008 | no difference shown on this host |
| RabbitMQ.AMQP.Client-confirmed-raw-p64 | 51200 | 1 | 1,403 | 1,304 | 1,483 | 1,505 | 1,463 | 1,529 | 1.073 | 1.044 | 1.108 | 1.124 | 1.059 | yes | 0.000 | 0.008 | no difference shown on this host |
| RabbitMQ.AMQP.Client-confirmed-raw-p64 | 51200 | 100 | 2,803 | 1,445 | 3,406 | 1,228 | 647.2 | 3,286 | 0.438 | 0.253 | 0.405 | 1.133 | 0.708 | yes | 0.089 | 0.222 | no difference shown on this host |

**The same cells, allocation:**

| row | payload_bytes | batch_size | base_alloc_median | base_alloc_min | base_alloc_max | head_alloc_median | head_alloc_min | head_alloc_max | alloc_delta_bytes | alloc_delta_pct | overlap | MWU p | alloc_label |
|---|---|---|---|---|---|---|---|---|---|---|---|---|---|
| RabbitMQ.AMQP.Client-confirmed-raw-p16 | 512 | 1 | 4,315 | 4,134 | 4,441 | 4,347 | 4,142 | 4,455 | 31.40 | 0.728 | yes | 0.481 | no difference shown on this host |
| RabbitMQ.AMQP.Client-confirmed-raw-p16 | 512 | 100 | 357,109 | 355,924 | 357,930 | 356,568 | 355,336 | 358,089 | -541.2 | -0.152 | yes | 0.015 | no difference shown on this host |
| RabbitMQ.AMQP.Client-confirmed-raw-p16 | 8192 | 1 | 12,113 | 12,037 | 12,612 | 12,045 | 11,935 | 12,269 | -67.60 | -0.558 | yes | 0.075 | no difference shown on this host |
| RabbitMQ.AMQP.Client-confirmed-raw-p16 | 8192 | 100 | 1,151,300 | 1,149,510 | 1,209,210 | 1,141,410 | 1,137,360 | 1,143,480 | -9,890 | -0.859 | no | 0.000 | no difference shown on this host |
| RabbitMQ.AMQP.Client-confirmed-raw-p16 | 51200 | 1 | 55,160 | 54,897 | 55,340 | 55,076 | 54,856 | 55,492 | -83.80 | -0.152 | yes | 0.165 | no difference shown on this host |
| RabbitMQ.AMQP.Client-confirmed-raw-p16 | 51200 | 100 | 5,494,850 | 5,488,640 | 5,500,600 | 5,485,530 | 5,471,460 | 5,494,740 | -9,327 | -0.170 | yes | 0.011 | no difference shown on this host |
| RabbitMQ.AMQP.Client-confirmed-raw-p64 | 512 | 1 | 4,252 | 4,151 | 4,511 | 4,382 | 4,298 | 4,554 | 129.4 | 3.043 | yes | 0.005 | no difference shown on this host |
| RabbitMQ.AMQP.Client-confirmed-raw-p64 | 512 | 100 | 360,169 | 358,996 | 362,153 | 357,178 | 355,193 | 359,998 | -2,991 | -0.830 | yes | 0.000 | no difference shown on this host |
| RabbitMQ.AMQP.Client-confirmed-raw-p64 | 8192 | 1 | 12,252 | 12,037 | 13,033 | 12,091 | 11,850 | 12,324 | -161.4 | -1.317 | yes | 0.043 | no difference shown on this host |
| RabbitMQ.AMQP.Client-confirmed-raw-p64 | 8192 | 100 | 1,147,230 | 1,145,430 | 1,151,320 | 1,140,640 | 1,137,500 | 1,145,450 | -6,590 | -0.574 | yes | 0.000 | no difference shown on this host |
| RabbitMQ.AMQP.Client-confirmed-raw-p64 | 51200 | 1 | 55,141 | 54,996 | 55,531 | 55,052 | 54,943 | 55,179 | -89 | -0.161 | yes | 0.035 | no difference shown on this host |
| RabbitMQ.AMQP.Client-confirmed-raw-p64 | 51200 | 100 | 5,497,570 | 5,490,370 | 6,335,770 | 5,478,790 | 5,459,930 | 5,900,660 | -18,784 | -0.342 | yes | 0.052 | no difference shown on this host |

All 12 AMQP 1.0 cells: "no difference shown on this host" for both measures. Allocation moved by -1.3% to +3.0% (largest in bytes: p64 51200 B x 100 -18.8 KB, -0.34%; p16 8192 B x 100 -9.9 KB, -0.86%, ranges apart, pooled MWU p < 0.001; largest in %: p64 512 B x 1 +129 B, +3.0%, ranges overlap). Throughput at batch 1: pooled ratios 1.00 to 1.07 (single pairings 0.95 to 1.12); the batch-100 cells at 8192 and 51200 B swing between 0.25x and 1.13x across pairings.

**Cells labelled "shown" in R3 head against base (either measure):**

| row | payload_bytes | batch_size | msgs_ratio_pooled | msgs_label | alloc_delta_bytes | alloc_delta_pct | alloc_label |
|---|---|---|---|---|---|---|---|
| Confluent.Kafka-confirmed-raw-linger0-p16 | 51200 | 100 | 0.602 | shown: head lower | 10.40 | 0.000 | no difference shown on this host |
| Dekaf-confirmed-raw-batch-p16 | 8192 | 100 | 2.532 | shown: head higher | -293 | -0.032 | no difference shown on this host |
| Dekaf-confirmed-raw-batch-p16 | 51200 | 100 | 3.558 | shown: head higher | 65.40 | 0.001 | no difference shown on this host |
| Dekaf-confirmed-raw-linger5-batch-p16 | 8192 | 100 | 0.579 | shown: head lower | -41.20 | -0.005 | no difference shown on this host |
| Dekaf-confirmed-raw-linger5-fsync-batch-p16 | 8192 | 100 | 1.609 | shown: head higher | 18.20 | 0.002 | no difference shown on this host |
| Dekaf-confirmed-raw-linger5-p16 | 512 | 1 | 0.994 | no difference shown on this host | -135 | -7.090 | shown: head lower |
| Dekaf-confirmed-raw-p16 | 512 | 1 | 1.143 | no difference shown on this host | -190 | -9.896 | shown: head lower |
| Dekaf-confirmed-raw-p64 | 512 | 1 | 1.132 | no difference shown on this host | 117 | 6.802 | shown: head higher |
| Dekaf-confirmed-raw-p64 | 51200 | 100 | 1.891 | shown: head higher | -5,044 | -0.096 | no difference shown on this host |
| RabbitMQ.Client-confirmed-raw-batch-p16 | 512 | 1 | 1.223 | no difference shown on this host | -109.6 | -9.432 | shown: head lower |
| RabbitMQ.Client-confirmed-raw-p16 | 51200 | 1 | 1.173 | no difference shown on this host | 193.4 | 15.62 | shown: head higher |
| RabbitMQ.Client-confirmed-raw-p16 | 51200 | 100 | 0.786 | no difference shown on this host | 7,013 | 7.987 | shown: head higher |
| RabbitMQ.Client-confirmed-raw-p64 | 512 | 100 | 1.371 | shown: head higher | -216.6 | -0.290 | no difference shown on this host |
| RabbitMQ.Client-confirmed-raw-zerocopy-p16 | 512 | 1 | 1.131 | no difference shown on this host | -84 | -7.526 | shown: head lower |
| RabbitMQ.Client-confirmed-raw-zerocopy-p16 | 8192 | 1 | 1.185 | no difference shown on this host | -91.60 | -7.094 | shown: head lower |

**U7: each `-zerocopy` row against the row of the same name without it, same head run** (ratio = zerocopy / control; the control runs just before it):

| first row vs control | payload_bytes | batch_size | a_msgs_median | a_msgs_min | a_msgs_max | b_msgs_median | b_msgs_min | b_msgs_max | pooled ratio | ratio 1336 | ratio 1406 | overlap | MWU p | msgs_label | first B/op | control B/op | alloc_delta_bytes | alloc_delta_pct | alloc_label |
|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|
| RabbitMQ.Client-confirmed-raw-zerocopy-p16 vs RabbitMQ.Client-confirmed-raw-p16 | 512 | 1 | 2,396 | 2,291 | 2,467 | 2,372 | 2,271 | 2,438 | 1.010 | 1.012 | 1.010 | yes | 0.436 | no difference shown on this host | 1,032 | 1,064 | -31.40 | -2.952 | no difference shown on this host |
| RabbitMQ.Client-confirmed-raw-zerocopy-p16 vs RabbitMQ.Client-confirmed-raw-p16 | 512 | 100 | 20,088 | 15,924 | 23,143 | 21,134 | 16,907 | 21,785 | 0.951 | 1.044 | 0.875 | yes | 0.853 | no difference shown on this host | 78,244 | 78,234 | 9.600 | 0.012 | no difference shown on this host |
| RabbitMQ.Client-confirmed-raw-zerocopy-p16 vs RabbitMQ.Client-confirmed-raw-p16 | 8192 | 1 | 2,066 | 1,989 | 2,119 | 2,026 | 1,967 | 2,060 | 1.020 | 1.004 | 1.011 | yes | 0.043 | no difference shown on this host | 1,200 | 1,181 | 18.60 | 1.575 | no difference shown on this host |
| RabbitMQ.Client-confirmed-raw-zerocopy-p16 vs RabbitMQ.Client-confirmed-raw-p16 | 8192 | 100 | 7,552 | 2,928 | 8,677 | 6,375 | 3,091 | 7,110 | 1.185 | 1.081 | 1.084 | yes | 0.143 | no difference shown on this host | 85,040 | 83,814 | 1,226 | 1.463 | no difference shown on this host |
| RabbitMQ.Client-confirmed-raw-zerocopy-p16 vs RabbitMQ.Client-confirmed-raw-p16 | 51200 | 1 | 1,493 | 1,409 | 1,557 | 1,382 | 1,325 | 1,446 | 1.080 | 1.059 | 1.098 | yes | 0.000 | no difference shown on this host | 1,404 | 1,431 | -27.20 | -1.900 | no difference shown on this host |
| RabbitMQ.Client-confirmed-raw-zerocopy-p16 vs RabbitMQ.Client-confirmed-raw-p16 | 51200 | 100 | 2,919 | 1,825 | 3,279 | 1,954 | 1,291 | 2,715 | 1.494 | 1.662 | 0.973 | yes | 0.015 | no difference shown on this host | 93,516 | 94,810 | -1,294 | -1.365 | no difference shown on this host |
| RabbitMQ.Client-confirmed-raw-zerocopy-batch-p16 vs RabbitMQ.Client-confirmed-raw-batch-p16 | 512 | 1 | 2,390 | 2,262 | 2,445 | 2,394 | 2,219 | 2,507 | 0.998 | 1.045 | 0.983 | yes | 0.971 | no difference shown on this host | 1,071 | 1,052 | 19 | 1.805 | no difference shown on this host |
| RabbitMQ.Client-confirmed-raw-zerocopy-batch-p16 vs RabbitMQ.Client-confirmed-raw-batch-p16 | 512 | 100 | 24,066 | 19,447 | 24,960 | 19,372 | 13,137 | 23,275 | 1.242 | 1.186 | 1.219 | yes | 0.007 | no difference shown on this host | 74,803 | 74,494 | 309.2 | 0.415 | no difference shown on this host |
| RabbitMQ.Client-confirmed-raw-zerocopy-batch-p16 vs RabbitMQ.Client-confirmed-raw-batch-p16 | 8192 | 1 | 2,164 | 2,058 | 2,251 | 2,059 | 1,996 | 2,129 | 1.051 | 1.024 | 1.074 | yes | 0.000 | no difference shown on this host | 1,356 | 1,132 | 224.4 | 19.82 | shown: first row higher |
| RabbitMQ.Client-confirmed-raw-zerocopy-batch-p16 vs RabbitMQ.Client-confirmed-raw-batch-p16 | 8192 | 100 | 9,773 | 7,638 | 11,995 | 8,428 | 3,244 | 10,199 | 1.160 | 1.311 | 0.891 | yes | 0.123 | no difference shown on this host | 81,063 | 80,665 | 397.4 | 0.493 | no difference shown on this host |
| RabbitMQ.Client-confirmed-raw-zerocopy-batch-p16 vs RabbitMQ.Client-confirmed-raw-batch-p16 | 51200 | 1 | 1,427 | 1,379 | 1,513 | 1,375 | 1,332 | 1,419 | 1.037 | 1.042 | 1.020 | yes | 0.015 | no difference shown on this host | 1,349 | 1,293 | 56.20 | 4.347 | no difference shown on this host |
| RabbitMQ.Client-confirmed-raw-zerocopy-batch-p16 vs RabbitMQ.Client-confirmed-raw-batch-p16 | 51200 | 100 | 3,063 | 2,855 | 3,267 | 2,674 | 1,725 | 2,817 | 1.146 | 1.643 | 1.118 | no | 0.000 | no difference shown on this host | 91,719 | 90,513 | 1,206 | 1.332 | no difference shown on this host |

The same comparison inside the base runs, for reference (base has the `-zerocopy` rows too):

| first row vs control | payload_bytes | batch_size | a_msgs_median | b_msgs_median | pooled ratio | ratio 1327 | ratio 1355 | msgs_label | alloc_delta_bytes | alloc_delta_pct | alloc_label |
|---|---|---|---|---|---|---|---|---|---|---|---|
| RabbitMQ.Client-confirmed-raw-zerocopy-p16 vs RabbitMQ.Client-confirmed-raw-p16 | 512 | 1 | 2,118 | 2,121 | 0.999 | 0.977 | 1.017 | no difference shown on this host | 122.2 | 12.29 | shown: first row higher |
| RabbitMQ.Client-confirmed-raw-zerocopy-p16 vs RabbitMQ.Client-confirmed-raw-p16 | 512 | 100 | 21,325 | 18,919 | 1.127 | 1.223 | 1.000 | no difference shown on this host | 1,421 | 1.850 | no difference shown on this host |
| RabbitMQ.Client-confirmed-raw-zerocopy-p16 vs RabbitMQ.Client-confirmed-raw-p16 | 8192 | 1 | 1,744 | 1,601 | 1.089 | 1.146 | 1.094 | no difference shown on this host | 61.60 | 5.010 | no difference shown on this host |
| RabbitMQ.Client-confirmed-raw-zerocopy-p16 vs RabbitMQ.Client-confirmed-raw-p16 | 8192 | 100 | 8,350 | 7,186 | 1.162 | 1.467 | 0.833 | no difference shown on this host | 2,186 | 2.646 | no difference shown on this host |
| RabbitMQ.Client-confirmed-raw-zerocopy-p16 vs RabbitMQ.Client-confirmed-raw-p16 | 51200 | 1 | 1,310 | 1,178 | 1.112 | 1.109 | 1.060 | no difference shown on this host | 116.6 | 9.418 | shown: first row higher |
| RabbitMQ.Client-confirmed-raw-zerocopy-p16 vs RabbitMQ.Client-confirmed-raw-p16 | 51200 | 100 | 3,016 | 2,486 | 1.213 | 1.262 | 1.023 | no difference shown on this host | 2,465 | 2.807 | no difference shown on this host |
| RabbitMQ.Client-confirmed-raw-zerocopy-batch-p16 vs RabbitMQ.Client-confirmed-raw-batch-p16 | 512 | 1 | 2,261 | 1,958 | 1.155 | 1.271 | 1.054 | no difference shown on this host | -68.40 | -5.886 | no difference shown on this host |
| RabbitMQ.Client-confirmed-raw-zerocopy-batch-p16 vs RabbitMQ.Client-confirmed-raw-batch-p16 | 512 | 100 | 22,022 | 22,830 | 0.965 | 1.045 | 0.953 | no difference shown on this host | -132.2 | -0.177 | no difference shown on this host |
| RabbitMQ.Client-confirmed-raw-zerocopy-batch-p16 vs RabbitMQ.Client-confirmed-raw-batch-p16 | 8192 | 1 | 1,788 | 1,944 | 0.920 | 0.975 | 0.855 | no difference shown on this host | 149.2 | 12.79 | shown: first row higher |
| RabbitMQ.Client-confirmed-raw-zerocopy-batch-p16 vs RabbitMQ.Client-confirmed-raw-batch-p16 | 8192 | 100 | 9,516 | 7,891 | 1.206 | 1.319 | 1.280 | no difference shown on this host | -896.8 | -1.102 | no difference shown on this host |
| RabbitMQ.Client-confirmed-raw-zerocopy-batch-p16 vs RabbitMQ.Client-confirmed-raw-batch-p16 | 51200 | 1 | 1,352 | 1,240 | 1.090 | 1.040 | 1.183 | no difference shown on this host | 65.80 | 5.087 | no difference shown on this host |
| RabbitMQ.Client-confirmed-raw-zerocopy-batch-p16 vs RabbitMQ.Client-confirmed-raw-batch-p16 | 51200 | 100 | 2,746 | 2,798 | 0.981 | 1.100 | 0.717 | no difference shown on this host | 1,205 | 1.318 | no difference shown on this host |

**U8: `Dekaf-*` against `Confluent.Kafka-*`, same head run.** Like-for-like pairs per the harness README: `Dekaf-p16` / `Dekaf-batch-p16` against `Confluent.Kafka-linger0-p16` / `-linger0-batch-p16` (both linger 0), and `Dekaf-linger5-*` against the plain Confluent rows (both linger 5 ms). `Dekaf-p64` has no linger-0 Confluent pair (no `Confluent.Kafka-linger0-p64` row exists), so its row here is against `Confluent.Kafka-p64` (linger 5 ms) and is **not** like-for-like: its 18x to 36x at batch 1 is the 5 ms linger of librdkafka against Dekaf's 0 ms.

| first row vs control | payload_bytes | batch_size | a_msgs_median | a_msgs_min | a_msgs_max | b_msgs_median | b_msgs_min | b_msgs_max | pooled ratio | ratio 1336 | ratio 1406 | overlap | MWU p | msgs_label | first B/op | control B/op | alloc_delta_bytes | alloc_delta_pct | alloc_label |
|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|
| Dekaf-confirmed-raw-p16 vs Confluent.Kafka-confirmed-raw-linger0-p16 | 512 | 1 | 2,190 | 2,125 | 2,290 | 2,103 | 1,991 | 2,175 | 1.041 | 1.061 | 1.037 | yes | 0.000 | no difference shown on this host | 1,730 | 2,008 | -278 | -13.84 | shown: first row lower |
| Dekaf-confirmed-raw-p16 vs Confluent.Kafka-confirmed-raw-linger0-p16 | 512 | 100 | 15,724 | 14,282 | 16,429 | 18,388 | 17,294 | 20,133 | 0.855 | 0.784 | 0.882 | no | 0.000 | no difference shown on this host | 176,306 | 195,327 | -19,020 | -9.738 | shown: first row lower |
| Dekaf-confirmed-raw-p16 vs Confluent.Kafka-confirmed-raw-linger0-p16 | 8192 | 1 | 1,779 | 1,724 | 1,965 | 1,736 | 1,424 | 1,915 | 1.025 | 1.043 | 0.975 | yes | 0.143 | no difference shown on this host | 9,512 | 9,693 | -181 | -1.867 | no difference shown on this host |
| Dekaf-confirmed-raw-p16 vs Confluent.Kafka-confirmed-raw-linger0-p16 | 8192 | 100 | 3,509 | 1,790 | 5,613 | 10,053 | 1,625 | 10,315 | 0.349 | 1.141 | 0.254 | yes | 0.043 | no difference shown on this host | 947,126 | 963,341 | -16,215 | -1.683 | no difference shown on this host |
| Dekaf-confirmed-raw-p16 vs Confluent.Kafka-confirmed-raw-linger0-p16 | 51200 | 1 | 1,232 | 1,204 | 1,271 | 1,214 | 1,145 | 1,271 | 1.015 | 0.984 | 1.035 | yes | 0.315 | no difference shown on this host | 52,408 | 52,701 | -293 | -0.556 | no difference shown on this host |
| Dekaf-confirmed-raw-p16 vs Confluent.Kafka-confirmed-raw-linger0-p16 | 51200 | 100 | 907.8 | 376.0 | 1,237 | 1,684 | 945.2 | 3,147 | 0.539 | 1.184 | 0.191 | yes | 0.011 | no difference shown on this host | 5,250,350 | 5,264,280 | -13,929 | -0.265 | no difference shown on this host |
| Dekaf-confirmed-raw-batch-p16 vs Confluent.Kafka-confirmed-raw-linger0-batch-p16 | 512 | 1 | 2,215 | 2,172 | 2,326 | 2,198 | 2,118 | 2,252 | 1.008 | 1.007 | 1.013 | yes | 0.089 | no difference shown on this host | 1,761 | 2,024 | -263 | -12.99 | shown: first row lower |
| Dekaf-confirmed-raw-batch-p16 vs Confluent.Kafka-confirmed-raw-linger0-batch-p16 | 512 | 100 | 15,143 | 13,647 | 15,698 | 16,532 | 16,088 | 17,529 | 0.916 | 0.928 | 0.912 | no | 0.000 | no difference shown on this host | 149,786 | 193,744 | -43,958 | -22.69 | shown: first row lower |
| Dekaf-confirmed-raw-batch-p16 vs Confluent.Kafka-confirmed-raw-linger0-batch-p16 | 8192 | 1 | 1,848 | 1,752 | 1,956 | 1,857 | 1,701 | 1,908 | 0.995 | 0.982 | 1.018 | yes | 0.796 | no difference shown on this host | 9,418 | 9,704 | -286 | -2.947 | no difference shown on this host |
| Dekaf-confirmed-raw-batch-p16 vs Confluent.Kafka-confirmed-raw-linger0-batch-p16 | 8192 | 100 | 9,543 | 3,496 | 9,674 | 9,518 | 8,666 | 9,800 | 1.003 | 1.007 | 1.012 | yes | 0.912 | no difference shown on this host | 917,801 | 961,754 | -43,953 | -4.570 | no difference shown on this host |
| Dekaf-confirmed-raw-batch-p16 vs Confluent.Kafka-confirmed-raw-linger0-batch-p16 | 51200 | 1 | 1,259 | 1,229 | 1,310 | 1,211 | 1,155 | 1,240 | 1.040 | 1.025 | 1.054 | yes | 0.000 | no difference shown on this host | 52,430 | 52,712 | -281.8 | -0.535 | no difference shown on this host |
| Dekaf-confirmed-raw-batch-p16 vs Confluent.Kafka-confirmed-raw-linger0-batch-p16 | 51200 | 100 | 2,579 | 1,313 | 2,766 | 2,899 | 2,634 | 2,975 | 0.890 | 0.837 | 0.937 | yes | 0.000 | no difference shown on this host | 5,219,270 | 5,262,680 | -43,405 | -0.825 | no difference shown on this host |
| Dekaf-confirmed-raw-p64 vs Confluent.Kafka-confirmed-raw-p64 | 512 | 1 | 2,325 | 2,235 | 2,451 | 64.49 | 64.08 | 65.44 | 36.05 | 35.99 | 36.13 | no | 0.000 | shown: first row higher | 1,837 | 2,012 | -175 | -8.698 | shown: first row lower |
| Dekaf-confirmed-raw-p64 vs Confluent.Kafka-confirmed-raw-p64 | 512 | 100 | 34,586 | 25,019 | 47,599 | 3,228 | 3,211 | 3,250 | 10.71 | 11.91 | 10.32 | no | 0.000 | shown: first row higher | 187,485 | 193,803 | -6,318 | -3.260 | no difference shown on this host |
| Dekaf-confirmed-raw-p64 vs Confluent.Kafka-confirmed-raw-p64 | 8192 | 1 | 1,822 | 1,760 | 1,888 | 64.77 | 64.43 | 65.31 | 28.14 | 28.16 | 27.88 | no | 0.000 | shown: first row higher | 9,461 | 9,677 | -216 | -2.232 | no difference shown on this host |
| Dekaf-confirmed-raw-p64 vs Confluent.Kafka-confirmed-raw-p64 | 8192 | 100 | 8,878 | 7,302 | 10,167 | 3,238 | 3,224 | 3,263 | 2.742 | 2.871 | 2.520 | no | 0.000 | shown: first row higher | 956,627 | 961,928 | -5,301 | -0.551 | no difference shown on this host |
| Dekaf-confirmed-raw-p64 vs Confluent.Kafka-confirmed-raw-p64 | 51200 | 1 | 1,225 | 1,079 | 1,243 | 65.71 | 65.30 | 66.93 | 18.64 | 18.61 | 18.60 | no | 0.000 | shown: first row higher | 52,576 | 52,680 | -104 | -0.197 | no difference shown on this host |
| Dekaf-confirmed-raw-p64 vs Confluent.Kafka-confirmed-raw-p64 | 51200 | 100 | 3,279 | 1,896 | 3,421 | 2,977 | 1,854 | 3,304 | 1.102 | 1.204 | 0.979 | yes | 0.143 | no difference shown on this host | 5,253,180 | 5,262,720 | -9,539 | -0.181 | no difference shown on this host |
| Dekaf-confirmed-raw-linger5-p16 vs Confluent.Kafka-confirmed-raw-p16 | 512 | 1 | 2,223 | 2,186 | 2,307 | 64.34 | 64.05 | 65.49 | 34.55 | 34.66 | 34.15 | no | 0.000 | shown: first row higher | 1,769 | 1,997 | -228 | -11.42 | shown: first row lower |
| Dekaf-confirmed-raw-linger5-p16 vs Confluent.Kafka-confirmed-raw-p16 | 512 | 100 | 1,071 | 1,067 | 1,072 | 918.7 | 914.1 | 922.5 | 1.166 | 1.169 | 1.163 | no | 0.000 | no difference shown on this host | 181,468 | 193,765 | -12,297 | -6.346 | no difference shown on this host |
| Dekaf-confirmed-raw-linger5-p16 vs Confluent.Kafka-confirmed-raw-p16 | 8192 | 1 | 1,859 | 1,701 | 1,959 | 64.41 | 64.02 | 65.74 | 28.86 | 26.66 | 29.49 | no | 0.000 | shown: first row higher | 9,454 | 9,672 | -218 | -2.254 | no difference shown on this host |
| Dekaf-confirmed-raw-linger5-p16 vs Confluent.Kafka-confirmed-raw-p16 | 8192 | 100 | 1,068 | 764.4 | 1,079 | 920.1 | 787.7 | 923.9 | 1.161 | 1.165 | 0.844 | yes | 0.143 | no difference shown on this host | 950,218 | 961,817 | -11,600 | -1.206 | no difference shown on this host |
| Dekaf-confirmed-raw-linger5-p16 vs Confluent.Kafka-confirmed-raw-p16 | 51200 | 1 | 1,322 | 1,289 | 1,407 | 65.72 | 65.31 | 66.16 | 20.12 | 20.07 | 20.38 | no | 0.000 | shown: first row higher | 52,485 | 52,680 | -195 | -0.370 | no difference shown on this host |
| Dekaf-confirmed-raw-linger5-p16 vs Confluent.Kafka-confirmed-raw-p16 | 51200 | 100 | 947.5 | 218.1 | 1,086 | 928.6 | 791.9 | 932.9 | 1.020 | 1.164 | 0.849 | yes | 0.481 | no difference shown on this host | 5,251,870 | 5,262,720 | -10,847 | -0.206 | no difference shown on this host |
| Dekaf-confirmed-raw-linger5-batch-p16 vs Confluent.Kafka-confirmed-raw-batch-p16 | 512 | 1 | 2,244 | 2,152 | 2,354 | 64.53 | 64.06 | 64.94 | 34.78 | 35.42 | 34.18 | no | 0.000 | shown: first row higher | 1,812 | 2,008 | -195.6 | -9.741 | shown: first row lower |
| Dekaf-confirmed-raw-linger5-batch-p16 vs Confluent.Kafka-confirmed-raw-batch-p16 | 512 | 100 | 29,010 | 25,725 | 29,845 | 918.8 | 915.5 | 921.6 | 31.57 | 31.42 | 31.73 | no | 0.000 | shown: first row higher | 146,162 | 192,169 | -46,007 | -23.94 | shown: first row lower |
| Dekaf-confirmed-raw-linger5-batch-p16 vs Confluent.Kafka-confirmed-raw-batch-p16 | 8192 | 1 | 1,880 | 1,807 | 1,927 | 64.58 | 64.04 | 65.18 | 29.11 | 29.20 | 29.00 | no | 0.000 | shown: first row higher | 9,429 | 9,688 | -259 | -2.673 | no difference shown on this host |
| Dekaf-confirmed-raw-linger5-batch-p16 vs Confluent.Kafka-confirmed-raw-batch-p16 | 8192 | 100 | 7,937 | 2,246 | 13,222 | 904.6 | 368.9 | 921.2 | 8.774 | 12.97 | 5.719 | no | 0.000 | shown: first row higher | 914,131 | 960,131 | -46,000 | -4.791 | no difference shown on this host |
| Dekaf-confirmed-raw-linger5-batch-p16 vs Confluent.Kafka-confirmed-raw-batch-p16 | 51200 | 1 | 1,283 | 1,215 | 1,309 | 65.44 | 64.99 | 66.07 | 19.60 | 19.56 | 19.76 | no | 0.000 | shown: first row higher | 52,499 | 52,696 | -197.4 | -0.375 | no difference shown on this host |
| Dekaf-confirmed-raw-linger5-batch-p16 vs Confluent.Kafka-confirmed-raw-batch-p16 | 51200 | 100 | 2,477 | 1,422 | 3,099 | 825.8 | 554.4 | 929.8 | 2.999 | 2.590 | 4.501 | no | 0.000 | shown: first row higher | 5,215,150 | 5,261,060 | -45,914 | -0.873 | no difference shown on this host |
| Dekaf-confirmed-raw-linger5-fsync-batch-p16 vs Confluent.Kafka-confirmed-raw-fsync-batch-p16 | 512 | 1 | 372.9 | 357.6 | 387.0 | 64.45 | 63.87 | 64.72 | 5.785 | 5.900 | 5.783 | no | 0.000 | shown: first row higher | 1,765 | 2,021 | -256 | -12.67 | shown: first row lower |
| Dekaf-confirmed-raw-linger5-fsync-batch-p16 vs Confluent.Kafka-confirmed-raw-fsync-batch-p16 | 512 | 100 | 4,098 | 3,954 | 4,179 | 918.3 | 913.1 | 920.2 | 4.462 | 4.473 | 4.456 | no | 0.000 | shown: first row higher | 147,752 | 192,938 | -45,187 | -23.42 | shown: first row lower |
| Dekaf-confirmed-raw-linger5-fsync-batch-p16 vs Confluent.Kafka-confirmed-raw-fsync-batch-p16 | 8192 | 1 | 270.9 | 202.4 | 284.9 | 64.53 | 64.33 | 65.06 | 4.199 | 4.053 | 4.266 | no | 0.000 | shown: first row higher | 9,453 | 9,696 | -243.2 | -2.508 | no difference shown on this host |
| Dekaf-confirmed-raw-linger5-fsync-batch-p16 vs Confluent.Kafka-confirmed-raw-fsync-batch-p16 | 8192 | 100 | 1,921 | 1,403 | 2,882 | 915.6 | 613.8 | 920.4 | 2.097 | 1.614 | 2.448 | no | 0.000 | shown: first row higher | 915,835 | 960,951 | -45,116 | -4.695 | no difference shown on this host |
| Dekaf-confirmed-raw-linger5-fsync-batch-p16 vs Confluent.Kafka-confirmed-raw-fsync-batch-p16 | 51200 | 1 | 210.1 | 148.4 | 273.6 | 65.86 | 65.40 | 66.52 | 3.190 | 4.097 | 2.276 | no | 0.000 | shown: first row higher | 52,466 | 52,709 | -243 | -0.461 | no difference shown on this host |
| Dekaf-confirmed-raw-linger5-fsync-batch-p16 vs Confluent.Kafka-confirmed-raw-fsync-batch-p16 | 51200 | 100 | 876.5 | 673.6 | 905.5 | 804.6 | 589.7 | 912.5 | 1.089 | 0.931 | 1.308 | yes | 0.971 | no difference shown on this host | 5,216,750 | 5,261,870 | -45,123 | -0.858 | no difference shown on this host |

Against its linger-0 pair, Dekaf shows no throughput difference on this host in any of the 12 cells (pooled ratios 0.35 to 1.04, the low ones in batch-100 8192 and 51200 B cells whose own samples span 2x to 3x). Dekaf allocates less at 512 B: -263 to -278 B/op at batch 1 (-13 to -14%), -19 KB (-9.7%) for p16 at batch 100 and -44 KB (-22.7%) for batch-p16 at batch 100; at 8192 and 51200 B the differences are -0.3% to -4.6%. The linger-5 pairs and the fsync pair differ by 3x to 35x at batch 1 (Confluent linger 5 ms: about 64 msg/s at batch 1; Dekaf linger 5 ms: about 2,200 msg/s), which says the two clients do not apply a 5 ms linger the same way to a single in-flight message; this is a property of the clients, measured here once per head run.

The same Dekaf comparisons inside base r3-base-1355 (one run):

| first row vs control | payload_bytes | batch_size | a_msgs_median | b_msgs_median | pooled ratio | ratio 1327 | ratio 1355 | msgs_label | alloc_delta_bytes | alloc_delta_pct | alloc_label |
|---|---|---|---|---|---|---|---|---|---|---|---|
| Dekaf-confirmed-raw-p16 vs Confluent.Kafka-confirmed-raw-linger0-p16 | 512 | 1 | 1,916 | 2,172 | 0.882 |  | 0.875 | no difference shown on this host | -88 | -4.382 | no difference shown on this host |
| Dekaf-confirmed-raw-p16 vs Confluent.Kafka-confirmed-raw-linger0-p16 | 512 | 100 | 15,286 | 18,165 | 0.842 |  | 0.848 | no difference shown on this host | -18,810 | -9.630 | shown: first row lower |
| Dekaf-confirmed-raw-p16 vs Confluent.Kafka-confirmed-raw-linger0-p16 | 8192 | 1 | 1,864 | 1,854 | 1.005 |  | 1.008 | no difference shown on this host | -110 | -1.135 | no difference shown on this host |
| Dekaf-confirmed-raw-p16 vs Confluent.Kafka-confirmed-raw-linger0-p16 | 8192 | 100 | 4,099 | 9,859 | 0.416 |  | 0.416 | shown: first row lower | -16,262 | -1.688 | no difference shown on this host |
| Dekaf-confirmed-raw-p16 vs Confluent.Kafka-confirmed-raw-linger0-p16 | 51200 | 1 | 1,254 | 1,201 | 1.044 |  | 1.038 | no difference shown on this host | -176 | -0.334 | no difference shown on this host |
| Dekaf-confirmed-raw-p16 vs Confluent.Kafka-confirmed-raw-linger0-p16 | 51200 | 100 | 1,374 | 2,795 | 0.491 |  | 0.503 | shown: first row lower | -12,955 | -0.246 | no difference shown on this host |
| Dekaf-confirmed-raw-batch-p16 vs Confluent.Kafka-confirmed-raw-linger0-batch-p16 | 512 | 1 | 2,244 | 2,191 | 1.024 |  | 1.028 | no difference shown on this host | -240 | -11.86 | shown: first row lower |
| Dekaf-confirmed-raw-batch-p16 vs Confluent.Kafka-confirmed-raw-linger0-batch-p16 | 512 | 100 | 15,406 | 16,442 | 0.937 |  | 0.935 | no difference shown on this host | -43,951 | -22.68 | shown: first row lower |
| Dekaf-confirmed-raw-batch-p16 vs Confluent.Kafka-confirmed-raw-linger0-batch-p16 | 8192 | 1 | 1,795 | 1,863 | 0.964 |  | 0.985 | no difference shown on this host | -128 | -1.319 | no difference shown on this host |
| Dekaf-confirmed-raw-batch-p16 vs Confluent.Kafka-confirmed-raw-linger0-batch-p16 | 8192 | 100 | 3,768 | 9,158 | 0.411 |  | 0.402 | shown: first row lower | -43,670 | -4.541 | no difference shown on this host |
| Dekaf-confirmed-raw-batch-p16 vs Confluent.Kafka-confirmed-raw-linger0-batch-p16 | 51200 | 1 | 1,276 | 1,214 | 1.051 |  | 1.040 | no difference shown on this host | -128 | -0.243 | no difference shown on this host |
| Dekaf-confirmed-raw-batch-p16 vs Confluent.Kafka-confirmed-raw-linger0-batch-p16 | 51200 | 100 | 725.1 | 2,830 | 0.256 |  | 0.246 | shown: first row lower | -43,469 | -0.826 | no difference shown on this host |
| Dekaf-confirmed-raw-p64 vs Confluent.Kafka-confirmed-raw-p64 | 512 | 1 | 2,053 | 64.50 | 31.83 |  | 31.96 | shown: first row higher | -282.4 | -14.10 | shown: first row lower |
| Dekaf-confirmed-raw-p64 vs Confluent.Kafka-confirmed-raw-p64 | 512 | 100 | 44,233 | 3,223 | 13.72 |  | 13.73 | shown: first row higher | -6,317 | -3.250 | no difference shown on this host |
| Dekaf-confirmed-raw-p64 vs Confluent.Kafka-confirmed-raw-p64 | 8192 | 1 | 1,820 | 64.62 | 28.16 |  | 28.04 | shown: first row higher | -104 | -1.075 | no difference shown on this host |
| Dekaf-confirmed-raw-p64 vs Confluent.Kafka-confirmed-raw-p64 | 8192 | 100 | 7,528 | 3,244 | 2.321 |  | 2.326 | shown: first row higher | -5,586 | -0.580 | no difference shown on this host |
| Dekaf-confirmed-raw-p64 vs Confluent.Kafka-confirmed-raw-p64 | 51200 | 1 | 1,268 | 65.80 | 19.27 |  | 19.28 | shown: first row higher | -272 | -0.516 | no difference shown on this host |
| Dekaf-confirmed-raw-p64 vs Confluent.Kafka-confirmed-raw-p64 | 51200 | 100 | 1,734 | 3,027 | 0.573 |  | 0.573 | shown: first row lower | -4,500 | -0.086 | no difference shown on this host |
| Dekaf-confirmed-raw-linger5-p16 vs Confluent.Kafka-confirmed-raw-p16 | 512 | 1 | 2,236 | 64.36 | 34.74 |  | 34.63 | shown: first row higher | -93 | -4.657 | no difference shown on this host |
| Dekaf-confirmed-raw-linger5-p16 vs Confluent.Kafka-confirmed-raw-p16 | 512 | 100 | 1,067 | 918.2 | 1.163 |  | 1.162 | no difference shown on this host | -12,098 | -6.245 | no difference shown on this host |
| Dekaf-confirmed-raw-linger5-p16 vs Confluent.Kafka-confirmed-raw-p16 | 8192 | 1 | 1,787 | 64.46 | 27.72 |  | 27.74 | shown: first row higher | -200 | -2.068 | no difference shown on this host |
| Dekaf-confirmed-raw-linger5-p16 vs Confluent.Kafka-confirmed-raw-p16 | 8192 | 100 | 778.3 | 917.6 | 0.848 |  | 0.848 | no difference shown on this host | -11,634 | -1.210 | no difference shown on this host |
| Dekaf-confirmed-raw-linger5-p16 vs Confluent.Kafka-confirmed-raw-p16 | 51200 | 1 | 1,239 | 65.74 | 18.85 |  | 18.84 | shown: first row higher | -241.2 | -0.458 | no difference shown on this host |
| Dekaf-confirmed-raw-linger5-p16 vs Confluent.Kafka-confirmed-raw-p16 | 51200 | 100 | 1,024 | 860.5 | 1.191 |  | 1.105 | no difference shown on this host | -11,257 | -0.214 | no difference shown on this host |
| Dekaf-confirmed-raw-linger5-batch-p16 vs Confluent.Kafka-confirmed-raw-batch-p16 | 512 | 1 | 2,202 | 64.55 | 34.12 |  | 34.10 | shown: first row higher | -227.2 | -11.26 | shown: first row lower |
| Dekaf-confirmed-raw-linger5-batch-p16 vs Confluent.Kafka-confirmed-raw-batch-p16 | 512 | 100 | 28,614 | 919.2 | 31.13 |  | 31.10 | shown: first row higher | -45,974 | -23.93 | shown: first row lower |
| Dekaf-confirmed-raw-linger5-batch-p16 vs Confluent.Kafka-confirmed-raw-batch-p16 | 8192 | 1 | 1,909 | 64.73 | 29.49 |  | 29.32 | shown: first row higher | -198 | -2.044 | no difference shown on this host |
| Dekaf-confirmed-raw-linger5-batch-p16 vs Confluent.Kafka-confirmed-raw-batch-p16 | 8192 | 100 | 13,707 | 918.1 | 14.93 |  | 15.00 | shown: first row higher | -45,972 | -4.788 | no difference shown on this host |
| Dekaf-confirmed-raw-linger5-batch-p16 vs Confluent.Kafka-confirmed-raw-batch-p16 | 51200 | 1 | 1,294 | 65.65 | 19.71 |  | 19.73 | shown: first row higher | -208 | -0.395 | no difference shown on this host |
| Dekaf-confirmed-raw-linger5-batch-p16 vs Confluent.Kafka-confirmed-raw-batch-p16 | 51200 | 100 | 3,023 | 926.2 | 3.264 |  | 3.264 | shown: first row higher | -46,165 | -0.877 | no difference shown on this host |
| Dekaf-confirmed-raw-linger5-fsync-batch-p16 vs Confluent.Kafka-confirmed-raw-fsync-batch-p16 | 512 | 1 | 370.3 | 59.85 | 6.188 |  | 5.743 | shown: first row higher | -261 | -12.91 | shown: first row lower |
| Dekaf-confirmed-raw-linger5-fsync-batch-p16 vs Confluent.Kafka-confirmed-raw-fsync-batch-p16 | 512 | 100 | 4,067 | 883.5 | 4.603 |  | 4.438 | shown: first row higher | -45,107 | -23.38 | shown: first row lower |
| Dekaf-confirmed-raw-linger5-fsync-batch-p16 vs Confluent.Kafka-confirmed-raw-fsync-batch-p16 | 8192 | 1 | 259.3 | 64.98 | 3.991 |  | 3.991 | shown: first row higher | -251.6 | -2.595 | no difference shown on this host |
| Dekaf-confirmed-raw-linger5-fsync-batch-p16 vs Confluent.Kafka-confirmed-raw-fsync-batch-p16 | 8192 | 100 | 1,193 | 688.8 | 1.733 |  | 1.733 | shown: first row higher | -45,125 | -4.696 | no difference shown on this host |
| Dekaf-confirmed-raw-linger5-fsync-batch-p16 vs Confluent.Kafka-confirmed-raw-fsync-batch-p16 | 51200 | 1 | 244.6 | 66.19 | 3.695 |  | 3.695 | shown: first row higher | -144 | -0.273 | no difference shown on this host |
| Dekaf-confirmed-raw-linger5-fsync-batch-p16 vs Confluent.Kafka-confirmed-raw-fsync-batch-p16 | 51200 | 100 | 728.8 | 592.1 | 1.231 |  | 1.231 | no difference shown on this host | -45,140 | -0.858 | no difference shown on this host |

**AMQP 1.0 rows against the AMQP 0.9.1 rows of the same parallelism, same head run** (README: "compare them with RabbitMQ.Client-confirmed-raw-p16 and -p64"):

| first row vs control | payload_bytes | batch_size | a_msgs_median | a_msgs_min | a_msgs_max | b_msgs_median | b_msgs_min | b_msgs_max | pooled ratio | ratio 1336 | ratio 1406 | overlap | MWU p | msgs_label | first B/op | control B/op | alloc_delta_bytes | alloc_delta_pct | alloc_label |
|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|
| RabbitMQ.AMQP.Client-confirmed-raw-p16 vs RabbitMQ.Client-confirmed-raw-p16 | 512 | 1 | 2,283 | 2,166 | 2,465 | 2,372 | 2,271 | 2,438 | 0.962 | 1.042 | 0.909 | yes | 0.436 | no difference shown on this host | 4,347 | 1,064 | 3,283 | 308.7 | shown: first row higher |
| RabbitMQ.AMQP.Client-confirmed-raw-p16 vs RabbitMQ.Client-confirmed-raw-p16 | 512 | 100 | 23,959 | 19,006 | 25,195 | 21,134 | 16,907 | 21,785 | 1.134 | 1.151 | 1.116 | yes | 0.052 | no difference shown on this host | 356,568 | 78,234 | 278,334 | 355.8 | shown: first row higher |
| RabbitMQ.AMQP.Client-confirmed-raw-p16 vs RabbitMQ.Client-confirmed-raw-p16 | 8192 | 1 | 2,100 | 2,036 | 2,251 | 2,026 | 1,967 | 2,060 | 1.036 | 1.067 | 1.005 | yes | 0.001 | no difference shown on this host | 12,045 | 1,181 | 10,864 | 919.9 | shown: first row higher |
| RabbitMQ.AMQP.Client-confirmed-raw-p16 vs RabbitMQ.Client-confirmed-raw-p16 | 8192 | 100 | 11,906 | 3,438 | 14,541 | 6,375 | 3,091 | 7,110 | 1.868 | 0.614 | 2.060 | yes | 0.089 | no difference shown on this host | 1,141,410 | 83,814 | 1,057,590 | 1,262 | shown: first row higher |
| RabbitMQ.AMQP.Client-confirmed-raw-p16 vs RabbitMQ.Client-confirmed-raw-p16 | 51200 | 1 | 1,541 | 1,452 | 1,607 | 1,382 | 1,325 | 1,446 | 1.115 | 1.053 | 1.168 | no | 0.000 | no difference shown on this host | 55,076 | 1,431 | 53,645 | 3,748 | shown: first row higher |
| RabbitMQ.AMQP.Client-confirmed-raw-p16 vs RabbitMQ.Client-confirmed-raw-p16 | 51200 | 100 | 2,510 | 1,080 | 3,307 | 1,954 | 1,291 | 2,715 | 1.284 | 1.821 | 0.708 | yes | 0.481 | no difference shown on this host | 5,485,530 | 94,810 | 5,390,720 | 5,686 | shown: first row higher |
| RabbitMQ.AMQP.Client-confirmed-raw-p64 vs RabbitMQ.Client-confirmed-raw-p64 | 512 | 1 | 2,308 | 2,240 | 2,366 | 2,441 | 2,329 | 2,562 | 0.946 | 0.938 | 0.973 | yes | 0.002 | no difference shown on this host | 4,382 | 1,029 | 3,353 | 325.8 | shown: first row higher |
| RabbitMQ.AMQP.Client-confirmed-raw-p64 vs RabbitMQ.Client-confirmed-raw-p64 | 512 | 100 | 45,567 | 36,725 | 49,438 | 24,262 | 13,915 | 29,810 | 1.878 | 1.701 | 1.963 | no | 0.000 | shown: first row higher | 357,178 | 74,599 | 282,579 | 378.8 | shown: first row higher |
| RabbitMQ.AMQP.Client-confirmed-raw-p64 vs RabbitMQ.Client-confirmed-raw-p64 | 8192 | 1 | 2,029 | 1,964 | 2,094 | 2,138 | 2,087 | 2,151 | 0.949 | 0.958 | 0.949 | yes | 0.000 | no difference shown on this host | 12,091 | 1,231 | 10,859 | 881.9 | shown: first row higher |
| RabbitMQ.AMQP.Client-confirmed-raw-p64 vs RabbitMQ.Client-confirmed-raw-p64 | 8192 | 100 | 12,855 | 3,788 | 14,896 | 8,815 | 3,312 | 9,679 | 1.458 | 0.986 | 1.673 | yes | 0.019 | no difference shown on this host | 1,140,640 | 80,050 | 1,060,590 | 1,325 | shown: first row higher |
| RabbitMQ.AMQP.Client-confirmed-raw-p64 vs RabbitMQ.Client-confirmed-raw-p64 | 51200 | 1 | 1,505 | 1,463 | 1,529 | 1,405 | 1,293 | 1,510 | 1.072 | 1.015 | 1.117 | yes | 0.003 | no difference shown on this host | 55,052 | 1,364 | 53,688 | 3,935 | shown: first row higher |
| RabbitMQ.AMQP.Client-confirmed-raw-p64 vs RabbitMQ.Client-confirmed-raw-p64 | 51200 | 100 | 1,228 | 647.2 | 3,286 | 2,501 | 1,342 | 3,100 | 0.491 | 0.281 | 1.190 | yes | 0.143 | no difference shown on this host | 5,478,790 | 83,627 | 5,395,160 | 6,451 | shown: first row higher |

The AMQP 1.0 publisher allocates about one payload copy per message more than the 0.9.1 publisher (512 B x 1: 4,347 against 1,064 B/op; 8192 B x 100: 1.14 MB against 84 KB; 51200 B x 100: 5.49 MB against 95 KB). Throughput: no difference shown in 11 of 12 cells; p64 512 B x 100 is 1.88x for AMQP 1.0 (1.70 and 1.96 in the two head runs, pooled ranges apart).

Full R3 head-against-base tables:

| row | payload_bytes | batch_size | base_msgs_median | base_msgs_min | base_msgs_max | head_msgs_median | head_msgs_min | head_msgs_max | pooled ratio | h1336/b1327 | h1336/b1355 | h1406/b1355 | h1406/b1327 | overlap | MWU p pooled | MWU p 1406 vs 1355 | msgs_label |
|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|
| Confluent.Kafka-confirmed-raw-batch-p16 | 512 | 1 | 64.55 | 63.76 | 65.10 | 64.53 | 64.06 | 64.94 | 1.000 | 1.000 | 0.999 | 0.999 | 1.001 | yes | 0.912 | 0.841 | no difference shown on this host |
| Confluent.Kafka-confirmed-raw-batch-p16 | 512 | 100 | 919.2 | 915.3 | 923.7 | 918.8 | 915.5 | 921.6 | 1.000 | 1.001 | 0.999 | 0.999 | 1.002 | yes | 0.796 | 0.690 | no difference shown on this host |
| Confluent.Kafka-confirmed-raw-batch-p16 | 8192 | 1 | 64.73 | 63.91 | 65.56 | 64.58 | 64.04 | 65.18 | 0.998 | 0.998 | 0.991 | 0.994 | 1.001 | yes | 0.912 | 0.548 | no difference shown on this host |
| Confluent.Kafka-confirmed-raw-batch-p16 | 8192 | 100 | 918.1 | 788.6 | 919.9 | 904.6 | 368.9 | 921.2 | 0.985 | 0.999 | 1.004 | 0.759 | 0.755 | yes | 0.353 | 0.032 | no difference shown on this host |
| Confluent.Kafka-confirmed-raw-batch-p16 | 51200 | 1 | 65.65 | 65.23 | 66.30 | 65.44 | 64.99 | 66.07 | 0.997 | 0.996 | 0.998 | 0.998 | 0.995 | yes | 0.063 | 0.421 | no difference shown on this host |
| Confluent.Kafka-confirmed-raw-batch-p16 | 51200 | 100 | 926.2 | 918.6 | 929.8 | 825.8 | 554.4 | 929.8 | 0.892 | 1.000 | 1.000 | 0.706 | 0.706 | yes | 0.035 | 0.008 | no difference shown on this host |
| Confluent.Kafka-confirmed-raw-fsync-batch-p16 | 512 | 1 | 59.85 | 45.82 | 65.04 | 64.45 | 63.87 | 64.72 | 1.077 | 1.275 | 1.000 | 0.999 | 1.275 | yes | 0.190 | 0.548 | no difference shown on this host |
| Confluent.Kafka-confirmed-raw-fsync-batch-p16 | 512 | 100 | 883.5 | 447.8 | 918.6 | 918.3 | 913.1 | 920.2 | 1.039 | 1.392 | 1.003 | 1.001 | 1.389 | yes | 0.016 | 0.310 | no difference shown on this host |
| Confluent.Kafka-confirmed-raw-fsync-batch-p16 | 8192 | 1 | 64.98 | 64.27 | 65.15 | 64.53 | 64.33 | 65.06 | 0.993 |  | 0.993 | 0.992 |  | yes | 0.768 | 0.841 | no difference shown on this host |
| Confluent.Kafka-confirmed-raw-fsync-batch-p16 | 8192 | 100 | 688.8 | 550.4 | 777.8 | 915.6 | 613.8 | 920.4 | 1.329 |  | 1.335 | 1.140 |  | yes | 0.019 | 0.222 | no difference shown on this host |
| Confluent.Kafka-confirmed-raw-fsync-batch-p16 | 51200 | 1 | 66.19 | 65.23 | 66.59 | 65.86 | 65.40 | 66.52 | 0.995 |  | 0.998 | 0.994 |  | yes | 0.679 | 0.690 | no difference shown on this host |
| Confluent.Kafka-confirmed-raw-fsync-batch-p16 | 51200 | 100 | 592.1 | 462.1 | 636.4 | 804.6 | 589.7 | 912.5 | 1.359 |  | 1.519 | 1.138 |  | yes | 0.005 | 0.056 | no difference shown on this host |
| Confluent.Kafka-confirmed-raw-linger0-batch-p16 | 512 | 1 | 2,191 | 2,087 | 2,274 | 2,198 | 2,118 | 2,252 | 1.003 | 1.001 | 1.009 | 0.995 | 0.987 | yes | 0.796 | 1.000 | no difference shown on this host |
| Confluent.Kafka-confirmed-raw-linger0-batch-p16 | 512 | 100 | 16,442 | 15,671 | 16,733 | 16,532 | 16,088 | 17,529 | 1.005 | 1.024 | 1.019 | 0.986 | 0.990 | yes | 0.631 | 0.421 | no difference shown on this host |
| Confluent.Kafka-confirmed-raw-linger0-batch-p16 | 8192 | 1 | 1,863 | 1,810 | 1,939 | 1,857 | 1,701 | 1,908 | 0.997 | 0.986 | 1.028 | 1.013 | 0.972 | yes | 0.912 | 0.690 | no difference shown on this host |
| Confluent.Kafka-confirmed-raw-linger0-batch-p16 | 8192 | 100 | 9,158 | 8,329 | 9,602 | 9,518 | 8,666 | 9,800 | 1.039 | 1.034 | 1.001 | 1.017 | 1.050 | yes | 0.023 | 0.151 | no difference shown on this host |
| Confluent.Kafka-confirmed-raw-linger0-batch-p16 | 51200 | 1 | 1,214 | 1,159 | 1,251 | 1,211 | 1,155 | 1,240 | 0.997 | 1.031 | 0.985 | 0.989 | 1.035 | yes | 0.684 | 0.008 | no difference shown on this host |
| Confluent.Kafka-confirmed-raw-linger0-batch-p16 | 51200 | 100 | 2,830 | 1,327 | 2,977 | 2,899 | 2,634 | 2,975 | 1.024 | 1.405 | 0.986 | 0.983 | 1.401 | yes | 0.684 | 0.310 | no difference shown on this host |
| Confluent.Kafka-confirmed-raw-linger0-p16 | 512 | 1 | 2,172 | 2,089 | 2,262 | 2,103 | 1,991 | 2,175 | 0.968 | 0.960 | 0.944 | 0.963 | 0.979 | yes | 0.043 | 0.222 | no difference shown on this host |
| Confluent.Kafka-confirmed-raw-linger0-p16 | 512 | 100 | 18,165 | 17,185 | 19,141 | 18,388 | 17,294 | 20,133 | 1.012 | 1.036 | 1.045 | 1.007 | 0.998 | yes | 0.280 | 1.000 | no difference shown on this host |
| Confluent.Kafka-confirmed-raw-linger0-p16 | 8192 | 1 | 1,854 | 1,820 | 1,948 | 1,736 | 1,424 | 1,915 | 0.936 | 0.925 | 0.929 | 0.976 | 0.972 | yes | 0.003 | 0.151 | no difference shown on this host |
| Confluent.Kafka-confirmed-raw-linger0-p16 | 8192 | 100 | 9,859 | 9,623 | 10,106 | 10,053 | 1,625 | 10,315 | 1.020 | 0.366 | 0.366 | 1.026 | 1.024 | yes | 0.436 | 0.095 | no difference shown on this host |
| Confluent.Kafka-confirmed-raw-linger0-p16 | 51200 | 1 | 1,201 | 1,130 | 1,247 | 1,214 | 1,145 | 1,271 | 1.011 | 1.076 | 1.035 | 0.998 | 1.037 | yes | 0.075 | 0.310 | no difference shown on this host |
| Confluent.Kafka-confirmed-raw-linger0-p16 | 51200 | 100 | 2,795 | 1,342 | 2,928 | 1,684 | 945.2 | 3,147 | 0.602 | 0.356 | 0.377 | 0.994 | 0.941 | yes | 0.063 | 0.841 | shown: head lower |
| Confluent.Kafka-confirmed-raw-p16 | 512 | 1 | 64.36 | 63.75 | 64.80 | 64.34 | 64.05 | 65.49 | 1.000 | 1.000 | 0.996 | 1.001 | 1.004 | yes | 0.796 | 0.690 | no difference shown on this host |
| Confluent.Kafka-confirmed-raw-p16 | 512 | 100 | 918.2 | 915.8 | 922.1 | 918.7 | 914.1 | 922.5 | 1.001 | 1.000 | 0.997 | 1.002 | 1.004 | yes | 0.853 | 0.421 | no difference shown on this host |
| Confluent.Kafka-confirmed-raw-p16 | 8192 | 1 | 64.46 | 64.06 | 65.12 | 64.41 | 64.02 | 65.74 | 0.999 | 1.000 | 1.004 | 0.997 | 0.993 | yes | 0.631 | 0.841 | no difference shown on this host |
| Confluent.Kafka-confirmed-raw-p16 | 8192 | 100 | 917.6 | 789.9 | 923.1 | 920.1 | 787.7 | 923.9 | 1.003 | 1.004 | 1.004 | 1.002 | 1.002 | yes | 0.089 | 0.841 | no difference shown on this host |
| Confluent.Kafka-confirmed-raw-p16 | 51200 | 1 | 65.74 | 65.05 | 66.07 | 65.72 | 65.31 | 66.16 | 1.000 | 1.002 | 1.001 | 0.997 | 0.998 | yes | 0.853 | 0.222 | no difference shown on this host |
| Confluent.Kafka-confirmed-raw-p16 | 51200 | 100 | 860.5 | 645.8 | 927.4 | 928.6 | 791.9 | 932.9 | 1.079 | 1.279 | 1.003 | 1.000 | 1.275 | yes | 0.011 | 0.548 | no difference shown on this host |
| Confluent.Kafka-confirmed-raw-p64 | 512 | 1 | 64.50 | 64.16 | 65.10 | 64.49 | 64.08 | 65.44 | 1.000 | 1.002 | 1.007 | 1.000 | 0.995 | yes | 0.971 | 0.548 | no difference shown on this host |
| Confluent.Kafka-confirmed-raw-p64 | 512 | 100 | 3,223 | 3,208 | 3,245 | 3,228 | 3,211 | 3,250 | 1.001 | 0.999 | 1.001 | 1.003 | 1.002 | yes | 0.529 | 0.548 | no difference shown on this host |
| Confluent.Kafka-confirmed-raw-p64 | 8192 | 1 | 64.62 | 64.35 | 65.65 | 64.77 | 64.43 | 65.31 | 1.002 | 1.007 | 1.000 | 0.998 | 1.004 | yes | 0.315 | 0.841 | no difference shown on this host |
| Confluent.Kafka-confirmed-raw-p64 | 8192 | 100 | 3,244 | 3,212 | 3,259 | 3,238 | 3,224 | 3,263 | 0.998 | 0.994 | 0.998 | 1.003 | 1.000 | yes | 0.739 | 0.095 | no difference shown on this host |
| Confluent.Kafka-confirmed-raw-p64 | 51200 | 1 | 65.80 | 65.42 | 66.23 | 65.71 | 65.30 | 66.93 | 0.999 | 0.995 | 0.996 | 1.004 | 1.003 | yes | 0.481 | 0.548 | no difference shown on this host |
| Confluent.Kafka-confirmed-raw-p64 | 51200 | 100 | 3,027 | 2,942 | 3,205 | 2,977 | 1,854 | 3,304 | 0.983 | 0.866 | 0.907 | 1.083 | 1.035 | yes | 0.739 | 0.095 | no difference shown on this host |
| Dekaf-confirmed-raw-batch-p16 | 512 | 1 | 2,244 | 2,136 | 2,357 | 2,215 | 2,172 | 2,326 | 0.987 |  | 0.988 | 0.980 |  | yes | 0.310 | 0.421 | no difference shown on this host |
| Dekaf-confirmed-raw-batch-p16 | 512 | 100 | 15,406 | 15,125 | 15,524 | 15,143 | 13,647 | 15,698 | 0.983 |  | 1.012 | 0.961 |  | yes | 0.513 | 0.008 | no difference shown on this host |
| Dekaf-confirmed-raw-batch-p16 | 8192 | 1 | 1,795 | 1,754 | 1,853 | 1,848 | 1,752 | 1,956 | 1.030 |  | 1.025 | 1.047 |  | yes | 0.129 | 0.310 | no difference shown on this host |
| Dekaf-confirmed-raw-batch-p16 | 8192 | 100 | 3,768 | 3,554 | 4,233 | 9,543 | 3,496 | 9,674 | 2.532 |  | 2.504 | 2.557 |  | yes | 0.013 | 0.008 | shown: head higher |
| Dekaf-confirmed-raw-batch-p16 | 51200 | 1 | 1,276 | 1,250 | 1,314 | 1,259 | 1,229 | 1,310 | 0.987 |  | 0.971 | 1.003 |  | yes | 0.371 | 1.000 | no difference shown on this host |
| Dekaf-confirmed-raw-batch-p16 | 51200 | 100 | 725.1 | 476.1 | 863.2 | 2,579 | 1,313 | 2,766 | 3.558 |  | 3.352 | 3.742 |  | no | 0.001 | 0.008 | shown: head higher |
| Dekaf-confirmed-raw-linger5-batch-p16 | 512 | 1 | 2,202 | 2,151 | 2,269 | 2,244 | 2,152 | 2,354 | 1.019 |  | 1.038 | 1.002 |  | yes | 0.254 | 0.690 | no difference shown on this host |
| Dekaf-confirmed-raw-linger5-batch-p16 | 512 | 100 | 28,614 | 28,426 | 28,730 | 29,010 | 25,725 | 29,845 | 1.014 |  | 1.009 | 1.019 |  | yes | 0.206 | 0.095 | no difference shown on this host |
| Dekaf-confirmed-raw-linger5-batch-p16 | 8192 | 1 | 1,909 | 1,843 | 1,949 | 1,880 | 1,807 | 1,927 | 0.985 |  | 0.987 | 0.983 |  | yes | 0.129 | 0.151 | no difference shown on this host |
| Dekaf-confirmed-raw-linger5-batch-p16 | 8192 | 100 | 13,707 | 12,521 | 13,843 | 7,937 | 2,246 | 13,222 | 0.579 |  | 0.869 | 0.290 |  | yes | 0.040 | 0.095 | shown: head lower |
| Dekaf-confirmed-raw-linger5-batch-p16 | 51200 | 1 | 1,294 | 989.5 | 1,382 | 1,283 | 1,215 | 1,309 | 0.991 |  | 0.990 | 0.999 |  | yes | 0.679 | 1.000 | no difference shown on this host |
| Dekaf-confirmed-raw-linger5-batch-p16 | 51200 | 100 | 3,023 | 2,756 | 3,049 | 2,477 | 1,422 | 3,099 | 0.819 |  | 0.793 | 0.973 |  | yes | 0.055 | 0.421 | no difference shown on this host |
| Dekaf-confirmed-raw-linger5-fsync-batch-p16 | 512 | 1 | 370.3 | 366.4 | 382.9 | 372.9 | 357.6 | 387.0 | 1.007 |  | 1.027 | 1.006 |  | yes | 0.859 | 0.841 | no difference shown on this host |
| Dekaf-confirmed-raw-linger5-fsync-batch-p16 | 512 | 100 | 4,067 | 3,979 | 4,082 | 4,098 | 3,954 | 4,179 | 1.008 |  | 1.011 | 1.005 |  | yes | 0.254 | 0.421 | no difference shown on this host |
| Dekaf-confirmed-raw-linger5-fsync-batch-p16 | 8192 | 1 | 259.3 | 246.1 | 270.6 | 270.9 | 202.4 | 284.9 | 1.045 |  | 1.009 | 1.061 |  | yes | 0.075 | 0.008 | no difference shown on this host |
| Dekaf-confirmed-raw-linger5-fsync-batch-p16 | 8192 | 100 | 1,193 | 996.7 | 1,538 | 1,921 | 1,403 | 2,882 | 1.609 |  | 1.244 | 1.611 |  | yes | 0.013 | 0.008 | shown: head higher |
| Dekaf-confirmed-raw-linger5-fsync-batch-p16 | 51200 | 1 | 244.6 | 234.1 | 253.3 | 210.1 | 148.4 | 273.6 | 0.859 |  | 1.107 | 0.612 |  | yes | 1.000 | 0.008 | no difference shown on this host |
| Dekaf-confirmed-raw-linger5-fsync-batch-p16 | 51200 | 100 | 728.8 | 261.8 | 1,337 | 876.5 | 673.6 | 905.5 | 1.203 |  | 1.150 | 1.209 |  | yes | 0.165 | 0.151 | no difference shown on this host |
| Dekaf-confirmed-raw-linger5-p16 | 512 | 1 | 2,236 | 2,123 | 2,267 | 2,223 | 2,186 | 2,307 | 0.994 |  | 0.997 | 0.987 |  | yes | 0.513 | 0.548 | no difference shown on this host |
| Dekaf-confirmed-raw-linger5-p16 | 512 | 100 | 1,067 | 1,061 | 1,071 | 1,071 | 1,067 | 1,072 | 1.003 |  | 1.003 | 1.003 |  | yes | 0.075 | 0.151 | no difference shown on this host |
| Dekaf-confirmed-raw-linger5-p16 | 8192 | 1 | 1,787 | 1,737 | 1,846 | 1,859 | 1,701 | 1,959 | 1.041 |  | 0.965 | 1.060 |  | yes | 0.513 | 0.008 | no difference shown on this host |
| Dekaf-confirmed-raw-linger5-p16 | 8192 | 100 | 778.3 | 609.4 | 908.4 | 1,068 | 764.4 | 1,079 | 1.372 |  | 1.378 | 0.997 |  | yes | 0.055 | 0.548 | no difference shown on this host |
| Dekaf-confirmed-raw-linger5-p16 | 51200 | 1 | 1,239 | 1,035 | 1,262 | 1,322 | 1,289 | 1,407 | 1.067 |  | 1.066 | 1.079 |  | no | 0.001 | 0.008 | no difference shown on this host |
| Dekaf-confirmed-raw-linger5-p16 | 51200 | 100 | 1,024 | 194.1 | 1,065 | 947.5 | 218.1 | 1,086 | 0.925 |  | 1.056 | 0.768 |  | yes | 0.953 | 0.151 | no difference shown on this host |
| Dekaf-confirmed-raw-p16 | 512 | 1 | 1,916 | 1,761 | 1,938 | 2,190 | 2,125 | 2,290 | 1.143 |  | 1.145 | 1.141 |  | no | 0.001 | 0.008 | no difference shown on this host |
| Dekaf-confirmed-raw-p16 | 512 | 100 | 15,286 | 9,933 | 17,043 | 15,724 | 14,282 | 16,429 | 1.029 |  | 0.966 | 1.047 |  | yes | 1.000 | 0.548 | no difference shown on this host |
| Dekaf-confirmed-raw-p16 | 8192 | 1 | 1,864 | 1,594 | 1,944 | 1,779 | 1,724 | 1,965 | 0.954 |  | 0.962 | 0.944 |  | yes | 0.206 | 0.151 | no difference shown on this host |
| Dekaf-confirmed-raw-p16 | 8192 | 100 | 4,099 | 3,736 | 5,148 | 3,509 | 1,790 | 5,613 | 0.856 |  | 1.004 | 0.627 |  | yes | 0.254 | 0.032 | no difference shown on this host |
| Dekaf-confirmed-raw-p16 | 51200 | 1 | 1,254 | 1,185 | 1,292 | 1,232 | 1,204 | 1,271 | 0.982 |  | 0.981 | 0.995 |  | yes | 0.768 | 1.000 | no difference shown on this host |
| Dekaf-confirmed-raw-p16 | 51200 | 100 | 1,374 | 1,279 | 1,384 | 907.8 | 376.0 | 1,237 | 0.661 |  | 0.885 | 0.378 |  | no | 0.001 | 0.008 | no difference shown on this host |
| Dekaf-confirmed-raw-p64 | 512 | 1 | 2,053 | 2,023 | 2,196 | 2,325 | 2,235 | 2,451 | 1.132 |  | 1.134 | 1.130 |  | no | 0.001 | 0.008 | no difference shown on this host |
| Dekaf-confirmed-raw-p64 | 512 | 100 | 44,233 | 34,376 | 47,670 | 34,586 | 25,019 | 47,599 | 0.782 |  | 0.868 | 0.754 |  | yes | 0.129 | 0.095 | no difference shown on this host |
| Dekaf-confirmed-raw-p64 | 8192 | 1 | 1,820 | 1,747 | 1,839 | 1,822 | 1,760 | 1,888 | 1.001 |  | 1.004 | 0.992 |  | yes | 0.594 | 0.690 | no difference shown on this host |
| Dekaf-confirmed-raw-p64 | 8192 | 100 | 7,528 | 3,273 | 10,521 | 8,878 | 7,302 | 10,167 | 1.179 |  | 1.232 | 1.087 |  | yes | 0.206 | 0.548 | no difference shown on this host |
| Dekaf-confirmed-raw-p64 | 51200 | 1 | 1,268 | 1,241 | 1,305 | 1,225 | 1,079 | 1,243 | 0.966 |  | 0.962 | 0.969 |  | yes | 0.003 | 0.016 | no difference shown on this host |
| Dekaf-confirmed-raw-p64 | 51200 | 100 | 1,734 | 1,439 | 1,890 | 3,279 | 1,896 | 3,421 | 1.891 |  | 1.906 | 1.850 |  | no | 0.001 | 0.008 | shown: head higher |
| NATS.JetStream-confirmed-raw-batch-p16 | 512 | 1 | 2,499 | 2,433 | 2,576 | 2,380 | 2,217 | 2,467 | 0.952 |  | 0.953 | 0.943 |  | yes | 0.003 | 0.032 | no difference shown on this host |
| NATS.JetStream-confirmed-raw-batch-p16 | 512 | 100 | 21,862 | 18,570 | 28,361 | 23,506 | 19,474 | 27,231 | 1.075 |  | 1.032 | 1.174 |  | yes | 0.310 | 0.310 | no difference shown on this host |
| NATS.JetStream-confirmed-raw-batch-p16 | 8192 | 1 | 1,997 | 1,950 | 2,006 | 2,007 | 1,958 | 2,078 | 1.005 |  | 1.011 | 0.989 |  | yes | 0.254 | 0.841 | no difference shown on this host |
| NATS.JetStream-confirmed-raw-batch-p16 | 8192 | 100 | 12,693 | 9,415 | 13,582 | 11,880 | 4,000 | 14,208 | 0.936 |  | 1.062 | 0.879 |  | yes | 1.000 | 0.310 | no difference shown on this host |
| NATS.JetStream-confirmed-raw-batch-p16 | 51200 | 1 | 1,393 | 1,344 | 1,399 | 1,312 | 1,223 | 1,416 | 0.942 |  | 0.914 | 0.990 |  | yes | 0.075 | 0.690 | no difference shown on this host |
| NATS.JetStream-confirmed-raw-batch-p16 | 51200 | 100 | 2,928 | 2,825 | 3,120 | 2,676 | 1,809 | 2,897 | 0.914 |  | 0.967 | 0.805 |  | yes | 0.008 | 0.008 | no difference shown on this host |
| NATS.JetStream-confirmed-raw-p16 | 512 | 1 | 2,490 | 2,338 | 2,495 | 2,380 | 2,201 | 2,451 | 0.956 |  | 0.902 | 0.973 |  | yes | 0.055 | 0.421 | no difference shown on this host |
| NATS.JetStream-confirmed-raw-p16 | 512 | 100 | 23,135 | 21,031 | 28,286 | 22,460 | 18,576 | 26,602 | 0.971 |  | 0.993 | 0.947 |  | yes | 0.310 | 0.310 | no difference shown on this host |
| NATS.JetStream-confirmed-raw-p16 | 8192 | 1 | 2,059 | 2,009 | 2,113 | 1,951 | 1,876 | 1,990 | 0.948 |  | 0.932 | 0.959 |  | no | 0.001 | 0.008 | no difference shown on this host |
| NATS.JetStream-confirmed-raw-p16 | 8192 | 100 | 12,058 | 4,271 | 13,826 | 11,840 | 3,760 | 13,684 | 0.982 |  | 1.009 | 0.825 |  | yes | 0.768 | 0.310 | no difference shown on this host |
| NATS.JetStream-confirmed-raw-p16 | 51200 | 1 | 1,294 | 1,263 | 1,382 | 1,358 | 1,264 | 1,414 | 1.050 |  | 1.049 | 1.050 |  | yes | 0.165 | 0.222 | no difference shown on this host |
| NATS.JetStream-confirmed-raw-p16 | 51200 | 100 | 2,655 | 2,526 | 2,799 | 2,805 | 1,078 | 2,931 | 1.056 |  | 1.085 | 0.531 |  | yes | 0.679 | 0.151 | no difference shown on this host |
| NATS.JetStream-confirmed-raw-p4 | 512 | 1 | 2,279 | 2,225 | 2,358 | 2,419 | 2,205 | 2,444 | 1.061 |  | 1.063 | 1.050 |  | yes | 0.013 | 0.151 | no difference shown on this host |
| NATS.JetStream-confirmed-raw-p4 | 512 | 100 | 9,051 | 8,630 | 9,080 | 8,820 | 8,689 | 9,021 | 0.975 |  | 0.989 | 0.968 |  | yes | 0.206 | 0.151 | no difference shown on this host |
| NATS.JetStream-confirmed-raw-p4 | 8192 | 1 | 2,073 | 2,043 | 2,099 | 2,039 | 1,942 | 2,073 | 0.984 |  | 0.993 | 0.950 |  | yes | 0.055 | 0.008 | no difference shown on this host |
| NATS.JetStream-confirmed-raw-p4 | 8192 | 100 | 6,342 | 5,355 | 6,551 | 6,630 | 5,956 | 7,053 | 1.045 |  | 1.074 | 1.033 |  | yes | 0.040 | 0.310 | no difference shown on this host |
| NATS.JetStream-confirmed-raw-p4 | 51200 | 1 | 1,282 | 1,241 | 1,314 | 1,213 | 982.3 | 1,293 | 0.946 |  | 0.989 | 0.920 |  | yes | 0.055 | 0.056 | no difference shown on this host |
| NATS.JetStream-confirmed-raw-p4 | 51200 | 100 | 2,595 | 2,283 | 2,687 | 2,635 | 2,422 | 2,799 | 1.015 |  | 1.021 | 1.007 |  | yes | 0.679 | 1.000 | no difference shown on this host |
| NATS.JetStream-confirmed-raw-p64 | 512 | 1 | 2,559 | 2,514 | 2,572 | 2,329 | 2,266 | 2,487 | 0.910 |  | 0.908 | 0.912 |  | no | 0.001 | 0.008 | no difference shown on this host |
| NATS.JetStream-confirmed-raw-p64 | 512 | 100 | 56,084 | 43,713 | 59,261 | 50,543 | 42,028 | 52,772 | 0.901 |  | 0.897 | 0.903 |  | yes | 0.440 | 0.690 | no difference shown on this host |
| NATS.JetStream-confirmed-raw-p64 | 8192 | 1 | 2,081 | 2,064 | 2,147 | 2,008 | 1,954 | 2,095 | 0.965 |  | 0.965 | 0.965 |  | yes | 0.019 | 0.222 | no difference shown on this host |
| NATS.JetStream-confirmed-raw-p64 | 8192 | 100 | 13,267 | 12,410 | 13,365 | 9,741 | 3,614 | 12,554 | 0.734 |  | 0.827 | 0.290 |  | yes | 0.001 | 0.008 | no difference shown on this host |
| NATS.JetStream-confirmed-raw-p64 | 51200 | 1 | 1,331 | 1,295 | 1,373 | 1,326 | 1,279 | 1,372 | 0.996 |  | 0.980 | 1.002 |  | yes | 0.679 | 1.000 | no difference shown on this host |
| NATS.JetStream-confirmed-raw-p64 | 51200 | 100 | 2,627 | 2,519 | 3,064 | 2,672 | 1,413 | 2,851 | 1.017 |  | 1.014 | 1.021 |  | yes | 0.594 | 0.548 | no difference shown on this host |
| RabbitMQ.AMQP.Client-confirmed-raw-p16 | 512 | 1 | 2,258 | 2,158 | 2,327 | 2,283 | 2,166 | 2,465 | 1.011 | 1.049 | 1.098 | 0.994 | 0.950 | yes | 0.481 | 0.690 | no difference shown on this host |
| RabbitMQ.AMQP.Client-confirmed-raw-p16 | 512 | 100 | 23,059 | 20,324 | 24,422 | 23,959 | 19,006 | 25,195 | 1.039 | 1.021 | 1.051 | 1.033 | 1.003 | yes | 0.481 | 0.690 | no difference shown on this host |
| RabbitMQ.AMQP.Client-confirmed-raw-p16 | 8192 | 1 | 2,096 | 2,012 | 2,163 | 2,100 | 2,036 | 2,251 | 1.002 | 1.022 | 1.030 | 0.989 | 0.981 | yes | 0.739 | 0.151 | no difference shown on this host |
| RabbitMQ.AMQP.Client-confirmed-raw-p16 | 8192 | 100 | 12,855 | 12,460 | 14,374 | 11,906 | 3,438 | 14,541 | 0.926 | 0.278 | 0.281 | 1.129 | 1.117 | yes | 0.853 | 0.032 | no difference shown on this host |
| RabbitMQ.AMQP.Client-confirmed-raw-p16 | 51200 | 1 | 1,486 | 1,411 | 1,608 | 1,541 | 1,452 | 1,607 | 1.037 | 0.998 | 0.958 | 1.033 | 1.077 | yes | 0.353 | 0.310 | no difference shown on this host |
| RabbitMQ.AMQP.Client-confirmed-raw-p16 | 51200 | 100 | 3,206 | 2,110 | 3,435 | 2,510 | 1,080 | 3,307 | 0.783 | 1.013 | 1.033 | 0.451 | 0.442 | yes | 0.190 | 0.008 | no difference shown on this host |
| RabbitMQ.AMQP.Client-confirmed-raw-p64 | 512 | 1 | 2,287 | 2,172 | 2,369 | 2,308 | 2,240 | 2,366 | 1.009 | 1.040 | 1.007 | 0.974 | 1.006 | yes | 0.579 | 0.016 | no difference shown on this host |
| RabbitMQ.AMQP.Client-confirmed-raw-p64 | 512 | 100 | 46,332 | 22,478 | 50,089 | 45,567 | 36,725 | 49,438 | 0.983 | 1.034 | 1.007 | 0.886 | 0.910 | yes | 0.912 | 0.310 | no difference shown on this host |
| RabbitMQ.AMQP.Client-confirmed-raw-p64 | 8192 | 1 | 2,022 | 1,974 | 2,072 | 2,029 | 1,964 | 2,094 | 1.003 | 1.004 | 1.030 | 1.015 | 0.990 | yes | 0.631 | 0.548 | no difference shown on this host |
| RabbitMQ.AMQP.Client-confirmed-raw-p64 | 8192 | 100 | 15,239 | 13,553 | 15,568 | 12,855 | 3,788 | 14,896 | 0.844 | 0.589 | 0.582 | 0.932 | 0.942 | yes | 0.000 | 0.008 | no difference shown on this host |
| RabbitMQ.AMQP.Client-confirmed-raw-p64 | 51200 | 1 | 1,403 | 1,304 | 1,483 | 1,505 | 1,463 | 1,529 | 1.073 | 1.044 | 1.108 | 1.124 | 1.059 | yes | 0.000 | 0.008 | no difference shown on this host |
| RabbitMQ.AMQP.Client-confirmed-raw-p64 | 51200 | 100 | 2,803 | 1,445 | 3,406 | 1,228 | 647.2 | 3,286 | 0.438 | 0.253 | 0.405 | 1.133 | 0.708 | yes | 0.089 | 0.222 | no difference shown on this host |
| RabbitMQ.Client-confirmed-raw-batch-p16 | 512 | 1 | 1,958 | 1,852 | 2,042 | 2,394 | 2,219 | 2,507 | 1.223 | 1.205 | 1.138 | 1.241 | 1.314 | no | 0.000 | 0.008 | no difference shown on this host |
| RabbitMQ.Client-confirmed-raw-batch-p16 | 512 | 100 | 22,830 | 17,676 | 24,235 | 19,372 | 13,137 | 23,275 | 0.849 | 0.871 | 0.809 | 0.866 | 0.932 | yes | 0.123 | 0.095 | no difference shown on this host |
| RabbitMQ.Client-confirmed-raw-batch-p16 | 8192 | 1 | 1,944 | 1,696 | 2,191 | 2,059 | 1,996 | 2,129 | 1.059 | 1.177 | 0.978 | 0.959 | 1.155 | yes | 0.739 | 0.008 | no difference shown on this host |
| RabbitMQ.Client-confirmed-raw-batch-p16 | 8192 | 100 | 7,891 | 3,475 | 9,481 | 8,428 | 3,244 | 10,199 | 1.068 | 0.977 | 1.225 | 1.387 | 1.106 | yes | 0.280 | 0.016 | no difference shown on this host |
| RabbitMQ.Client-confirmed-raw-batch-p16 | 51200 | 1 | 1,240 | 1,150 | 1,283 | 1,375 | 1,332 | 1,419 | 1.109 | 1.091 | 1.085 | 1.135 | 1.141 | no | 0.000 | 0.008 | no difference shown on this host |
| RabbitMQ.Client-confirmed-raw-batch-p16 | 51200 | 100 | 2,798 | 1,821 | 2,927 | 2,674 | 1,725 | 2,817 | 0.956 | 0.645 | 0.720 | 1.087 | 0.973 | yes | 0.123 | 0.151 | no difference shown on this host |
| RabbitMQ.Client-confirmed-raw-p16 | 512 | 1 | 2,121 | 2,106 | 2,168 | 2,372 | 2,271 | 2,438 | 1.119 | 1.089 | 1.098 | 1.141 | 1.131 | no | 0.000 | 0.008 | no difference shown on this host |
| RabbitMQ.Client-confirmed-raw-p16 | 512 | 100 | 18,919 | 17,290 | 21,548 | 21,134 | 16,907 | 21,785 | 1.117 | 1.176 | 1.050 | 1.064 | 1.191 | yes | 0.190 | 0.690 | no difference shown on this host |
| RabbitMQ.Client-confirmed-raw-p16 | 8192 | 1 | 1,601 | 1,468 | 1,682 | 2,026 | 1,967 | 2,060 | 1.265 | 1.358 | 1.232 | 1.256 | 1.384 | no | 0.000 | 0.008 | no difference shown on this host |
| RabbitMQ.Client-confirmed-raw-p16 | 8192 | 100 | 7,186 | 5,819 | 7,940 | 6,375 | 3,091 | 7,110 | 0.887 | 0.952 | 0.779 | 0.933 | 1.140 | yes | 0.105 | 0.095 | no difference shown on this host |
| RabbitMQ.Client-confirmed-raw-p16 | 51200 | 1 | 1,178 | 1,045 | 1,237 | 1,382 | 1,325 | 1,446 | 1.173 | 1.169 | 1.195 | 1.162 | 1.137 | no | 0.000 | 0.008 | no difference shown on this host |
| RabbitMQ.Client-confirmed-raw-p16 | 51200 | 100 | 2,486 | 1,623 | 2,863 | 1,954 | 1,291 | 2,715 | 0.786 | 0.723 | 0.656 | 0.736 | 0.812 | yes | 0.005 | 0.151 | no difference shown on this host |
| RabbitMQ.Client-confirmed-raw-p64 | 512 | 1 | 2,271 | 2,069 | 2,549 | 2,441 | 2,329 | 2,562 | 1.075 | 1.050 | 1.188 | 1.108 | 0.979 | yes | 0.052 | 0.008 | no difference shown on this host |
| RabbitMQ.Client-confirmed-raw-p64 | 512 | 100 | 17,692 | 5,173 | 24,182 | 24,262 | 13,915 | 29,810 | 1.371 | 1.850 | 1.318 | 1.004 | 1.410 | yes | 0.011 | 0.841 | shown: head higher |
| RabbitMQ.Client-confirmed-raw-p64 | 8192 | 1 | 1,879 | 1,619 | 2,171 | 2,138 | 2,087 | 2,151 | 1.138 | 1.295 | 1.011 | 1.006 | 1.289 | yes | 0.015 | 0.841 | no difference shown on this host |
| RabbitMQ.Client-confirmed-raw-p64 | 8192 | 100 | 7,620 | 3,468 | 9,427 | 8,815 | 3,312 | 9,679 | 1.157 | 1.207 | 1.164 | 1.098 | 1.138 | yes | 0.089 | 0.151 | no difference shown on this host |
| RabbitMQ.Client-confirmed-raw-p64 | 51200 | 1 | 1,325 | 1,098 | 1,400 | 1,405 | 1,293 | 1,510 | 1.060 | 1.061 | 1.288 | 1.187 | 0.978 | yes | 0.029 | 0.016 | no difference shown on this host |
| RabbitMQ.Client-confirmed-raw-p64 | 51200 | 100 | 2,726 | 2,494 | 2,974 | 2,501 | 1,342 | 3,100 | 0.917 | 0.999 | 0.976 | 0.646 | 0.661 | yes | 0.075 | 0.016 | no difference shown on this host |
| RabbitMQ.Client-confirmed-raw-zerocopy-batch-p16 | 512 | 1 | 2,261 | 2,007 | 2,425 | 2,390 | 2,262 | 2,445 | 1.057 | 0.991 | 1.129 | 1.158 | 1.016 | yes | 0.123 | 0.008 | no difference shown on this host |
| RabbitMQ.Client-confirmed-raw-zerocopy-batch-p16 | 512 | 100 | 22,022 | 17,065 | 23,885 | 24,066 | 19,447 | 24,960 | 1.093 | 0.988 | 1.008 | 1.108 | 1.087 | yes | 0.105 | 0.056 | no difference shown on this host |
| RabbitMQ.Client-confirmed-raw-zerocopy-batch-p16 | 8192 | 1 | 1,788 | 1,727 | 1,902 | 2,164 | 2,058 | 2,251 | 1.210 | 1.236 | 1.171 | 1.204 | 1.271 | no | 0.000 | 0.008 | no difference shown on this host |
| RabbitMQ.Client-confirmed-raw-zerocopy-batch-p16 | 8192 | 100 | 9,516 | 3,669 | 12,246 | 9,773 | 7,638 | 11,995 | 1.027 | 0.971 | 1.255 | 0.965 | 0.747 | yes | 0.971 | 0.690 | no difference shown on this host |
| RabbitMQ.Client-confirmed-raw-zerocopy-batch-p16 | 51200 | 1 | 1,352 | 1,263 | 1,582 | 1,427 | 1,379 | 1,513 | 1.055 | 1.093 | 0.956 | 0.978 | 1.118 | yes | 0.218 | 0.548 | no difference shown on this host |
| RabbitMQ.Client-confirmed-raw-zerocopy-batch-p16 | 51200 | 100 | 2,746 | 1,340 | 3,256 | 3,063 | 2,855 | 3,267 | 1.116 | 0.963 | 1.650 | 1.695 | 0.989 | yes | 0.105 | 0.008 | no difference shown on this host |
| RabbitMQ.Client-confirmed-raw-zerocopy-p16 | 512 | 1 | 2,118 | 2,030 | 2,235 | 2,396 | 2,291 | 2,467 | 1.131 | 1.127 | 1.092 | 1.133 | 1.169 | no | 0.000 | 0.008 | no difference shown on this host |
| RabbitMQ.Client-confirmed-raw-zerocopy-p16 | 512 | 100 | 21,325 | 15,433 | 22,527 | 20,088 | 15,924 | 23,143 | 0.942 | 1.003 | 1.096 | 0.931 | 0.853 | yes | 0.796 | 0.421 | no difference shown on this host |
| RabbitMQ.Client-confirmed-raw-zerocopy-p16 | 8192 | 1 | 1,744 | 1,692 | 1,802 | 2,066 | 1,989 | 2,119 | 1.185 | 1.190 | 1.131 | 1.161 | 1.222 | no | 0.000 | 0.008 | no difference shown on this host |
| RabbitMQ.Client-confirmed-raw-zerocopy-p16 | 8192 | 100 | 8,350 | 3,189 | 9,545 | 7,552 | 2,928 | 8,677 | 0.904 | 0.701 | 1.010 | 1.214 | 0.842 | yes | 0.143 | 0.690 | no difference shown on this host |
| RabbitMQ.Client-confirmed-raw-zerocopy-p16 | 51200 | 1 | 1,310 | 1,169 | 1,386 | 1,493 | 1,409 | 1,557 | 1.139 | 1.116 | 1.194 | 1.204 | 1.125 | no | 0.000 | 0.008 | no difference shown on this host |
| RabbitMQ.Client-confirmed-raw-zerocopy-p16 | 51200 | 100 | 3,016 | 1,196 | 3,365 | 2,919 | 1,825 | 3,279 | 0.968 | 0.952 | 1.066 | 0.701 | 0.626 | yes | 0.353 | 0.841 | no difference shown on this host |

| row | payload_bytes | batch_size | base_alloc_median | base_alloc_min | base_alloc_max | head_alloc_median | head_alloc_min | head_alloc_max | alloc_delta_bytes | alloc_delta_pct | overlap | MWU p | alloc_label |
|---|---|---|---|---|---|---|---|---|---|---|---|---|---|
| Confluent.Kafka-confirmed-raw-batch-p16 | 512 | 1 | 2,018 | 2,008 | 2,189 | 2,008 | 2,008 | 2,038 | -10 | -0.496 | yes | 0.393 | no difference shown on this host |
| Confluent.Kafka-confirmed-raw-batch-p16 | 512 | 100 | 192,120 | 192,088 | 192,197 | 192,169 | 192,088 | 192,744 | 48.40 | 0.025 | yes | 0.052 | no difference shown on this host |
| Confluent.Kafka-confirmed-raw-batch-p16 | 8192 | 1 | 9,688 | 9,688 | 10,131 | 9,688 | 9,688 | 10,099 | 0.000 | 0.000 | yes | 1.000 | no difference shown on this host |
| Confluent.Kafka-confirmed-raw-batch-p16 | 8192 | 100 | 960,144 | 960,110 | 960,783 | 960,131 | 960,110 | 1,013,280 | -13.20 | -0.001 | yes | 0.971 | no difference shown on this host |
| Confluent.Kafka-confirmed-raw-batch-p16 | 51200 | 1 | 52,696 | 52,696 | 52,724 | 52,696 | 52,696 | 52,737 | 0.000 | 0.000 | yes | 1.000 | no difference shown on this host |
| Confluent.Kafka-confirmed-raw-batch-p16 | 51200 | 100 | 5,261,390 | 5,261,030 | 5,263,600 | 5,261,060 | 5,261,020 | 5,263,970 | -333 | -0.006 | yes | 0.436 | no difference shown on this host |
| Confluent.Kafka-confirmed-raw-fsync-batch-p16 | 512 | 1 | 2,021 | 2,016 | 2,046 | 2,021 | 2,016 | 2,056 | 0.000 | 0.000 | yes | 0.971 | no difference shown on this host |
| Confluent.Kafka-confirmed-raw-fsync-batch-p16 | 512 | 100 | 192,903 | 192,888 | 192,982 | 192,938 | 192,888 | 193,017 | 35.20 | 0.018 | yes | 0.146 | no difference shown on this host |
| Confluent.Kafka-confirmed-raw-fsync-batch-p16 | 8192 | 1 | 9,696 | 9,696 | 9,707 | 9,696 | 9,696 | 9,724 | 0.000 | 0.000 | yes | 0.953 | no difference shown on this host |
| Confluent.Kafka-confirmed-raw-fsync-batch-p16 | 8192 | 100 | 960,942 | 960,920 | 961,534 | 960,951 | 960,913 | 961,461 | 9.000 | 0.001 | yes | 0.953 | no difference shown on this host |
| Confluent.Kafka-confirmed-raw-fsync-batch-p16 | 51200 | 1 | 52,704 | 52,704 | 52,729 | 52,709 | 52,704 | 55,864 | 5.000 | 0.009 | yes | 0.679 | no difference shown on this host |
| Confluent.Kafka-confirmed-raw-fsync-batch-p16 | 51200 | 100 | 5,261,880 | 5,261,830 | 5,264,690 | 5,261,870 | 5,261,820 | 5,265,090 | -6.800 | -0.000 | yes | 1.000 | no difference shown on this host |
| Confluent.Kafka-confirmed-raw-linger0-batch-p16 | 512 | 1 | 2,024 | 2,024 | 2,169 | 2,024 | 2,024 | 2,064 | 0.000 | 0.000 | yes | 0.971 | no difference shown on this host |
| Confluent.Kafka-confirmed-raw-linger0-batch-p16 | 512 | 100 | 193,760 | 193,688 | 194,049 | 193,744 | 193,688 | 193,986 | -16 | -0.008 | yes | 0.912 | no difference shown on this host |
| Confluent.Kafka-confirmed-raw-linger0-batch-p16 | 8192 | 1 | 9,704 | 9,704 | 10,536 | 9,704 | 9,704 | 10,526 | 0.000 | 0.000 | yes | 0.579 | no difference shown on this host |
| Confluent.Kafka-confirmed-raw-linger0-batch-p16 | 8192 | 100 | 961,764 | 961,710 | 962,281 | 961,754 | 961,720 | 962,275 | -10.60 | -0.001 | yes | 0.912 | no difference shown on this host |
| Confluent.Kafka-confirmed-raw-linger0-batch-p16 | 51200 | 1 | 52,712 | 52,712 | 55,283 | 52,712 | 52,712 | 52,727 | 0.000 | 0.000 | yes | 0.853 | no difference shown on this host |
| Confluent.Kafka-confirmed-raw-linger0-batch-p16 | 51200 | 100 | 5,262,680 | 5,262,630 | 5,265,230 | 5,262,680 | 5,262,630 | 5,265,190 | 1.400 | 0.000 | yes | 1.000 | no difference shown on this host |
| Confluent.Kafka-confirmed-raw-linger0-p16 | 512 | 1 | 2,008 | 2,008 | 2,062 | 2,008 | 2,008 | 2,178 | 0.000 | 0.000 | yes | 1.000 | no difference shown on this host |
| Confluent.Kafka-confirmed-raw-linger0-p16 | 512 | 100 | 195,329 | 195,288 | 195,395 | 195,327 | 195,288 | 195,386 | -2.000 | -0.001 | yes | 0.739 | no difference shown on this host |
| Confluent.Kafka-confirmed-raw-linger0-p16 | 8192 | 1 | 9,688 | 9,688 | 9,699 | 9,693 | 9,688 | 10,227 | 5.000 | 0.052 | yes | 0.315 | no difference shown on this host |
| Confluent.Kafka-confirmed-raw-linger0-p16 | 8192 | 100 | 963,351 | 963,310 | 963,821 | 963,341 | 963,310 | 963,393 | -10 | -0.001 | yes | 0.247 | no difference shown on this host |
| Confluent.Kafka-confirmed-raw-linger0-p16 | 51200 | 1 | 52,696 | 52,696 | 52,711 | 52,701 | 52,696 | 53,320 | 5.000 | 0.009 | yes | 0.796 | no difference shown on this host |
| Confluent.Kafka-confirmed-raw-linger0-p16 | 51200 | 100 | 5,264,270 | 5,264,230 | 5,266,780 | 5,264,280 | 5,264,230 | 5,266,800 | 10.40 | 0.000 | yes | 0.631 | no difference shown on this host |
| Confluent.Kafka-confirmed-raw-p16 | 512 | 1 | 1,997 | 1,992 | 2,044 | 1,997 | 1,992 | 2,201 | 0.000 | 0.000 | yes | 0.971 | no difference shown on this host |
| Confluent.Kafka-confirmed-raw-p16 | 512 | 100 | 193,728 | 193,688 | 193,808 | 193,765 | 193,711 | 194,628 | 36.80 | 0.019 | yes | 0.190 | no difference shown on this host |
| Confluent.Kafka-confirmed-raw-p16 | 8192 | 1 | 9,672 | 9,672 | 9,693 | 9,672 | 9,672 | 9,682 | 0.000 | 0.000 | yes | 0.481 | no difference shown on this host |
| Confluent.Kafka-confirmed-raw-p16 | 8192 | 100 | 961,814 | 961,718 | 962,422 | 961,817 | 961,720 | 962,386 | 3.000 | 0.000 | yes | 0.853 | no difference shown on this host |
| Confluent.Kafka-confirmed-raw-p16 | 51200 | 1 | 52,680 | 52,680 | 52,708 | 52,680 | 52,680 | 55,398 | 0.000 | 0.000 | yes | 0.853 | no difference shown on this host |
| Confluent.Kafka-confirmed-raw-p16 | 51200 | 100 | 5,262,700 | 5,262,660 | 5,262,750 | 5,262,720 | 5,262,650 | 5,265,590 | 16.80 | 0.000 | yes | 0.579 | no difference shown on this host |
| Confluent.Kafka-confirmed-raw-p64 | 512 | 1 | 2,002 | 1,992 | 2,022 | 2,012 | 1,992 | 2,032 | 9.600 | 0.479 | yes | 0.436 | no difference shown on this host |
| Confluent.Kafka-confirmed-raw-p64 | 512 | 100 | 194,344 | 193,746 | 196,168 | 193,803 | 193,727 | 194,076 | -540.8 | -0.278 | yes | 0.009 | no difference shown on this host |
| Confluent.Kafka-confirmed-raw-p64 | 8192 | 1 | 9,672 | 9,672 | 9,672 | 9,677 | 9,672 | 9,702 | 5.000 | 0.052 | yes | 0.063 | no difference shown on this host |
| Confluent.Kafka-confirmed-raw-p64 | 8192 | 100 | 962,335 | 961,854 | 1,068,620 | 961,928 | 961,826 | 1,014,730 | -407.2 | -0.042 | yes | 0.143 | no difference shown on this host |
| Confluent.Kafka-confirmed-raw-p64 | 51200 | 1 | 52,680 | 52,680 | 52,695 | 52,680 | 52,680 | 55,241 | 0.000 | 0.000 | yes | 0.739 | no difference shown on this host |
| Confluent.Kafka-confirmed-raw-p64 | 51200 | 100 | 5,262,730 | 5,262,650 | 5,682,180 | 5,262,720 | 5,262,650 | 5,682,140 | -5.000 | -0.000 | yes | 0.971 | no difference shown on this host |
| Dekaf-confirmed-raw-batch-p16 | 512 | 1 | 1,784 | 1,682 | 2,120 | 1,761 | 1,672 | 1,840 | -23 | -1.289 | yes | 0.440 | no difference shown on this host |
| Dekaf-confirmed-raw-batch-p16 | 512 | 100 | 149,808 | 149,561 | 150,110 | 149,786 | 148,961 | 150,294 | -22.20 | -0.015 | yes | 1.000 | no difference shown on this host |
| Dekaf-confirmed-raw-batch-p16 | 8192 | 1 | 9,576 | 9,530 | 9,632 | 9,418 | 9,352 | 9,632 | -158 | -1.650 | yes | 0.040 | no difference shown on this host |
| Dekaf-confirmed-raw-batch-p16 | 8192 | 100 | 918,094 | 917,821 | 919,623 | 917,801 | 917,226 | 918,290 | -293 | -0.032 | yes | 0.099 | no difference shown on this host |
| Dekaf-confirmed-raw-batch-p16 | 51200 | 1 | 52,584 | 52,416 | 52,655 | 52,430 | 52,360 | 52,538 | -153.8 | -0.292 | yes | 0.040 | no difference shown on this host |
| Dekaf-confirmed-raw-batch-p16 | 51200 | 100 | 5,219,210 | 5,219,070 | 5,220,810 | 5,219,270 | 5,218,580 | 5,220,260 | 65.40 | 0.001 | yes | 0.859 | no difference shown on this host |
| Dekaf-confirmed-raw-linger5-batch-p16 | 512 | 1 | 1,791 | 1,744 | 1,887 | 1,812 | 1,688 | 1,912 | 21.60 | 1.206 | yes | 0.768 | no difference shown on this host |
| Dekaf-confirmed-raw-linger5-batch-p16 | 512 | 100 | 146,146 | 146,096 | 146,234 | 146,162 | 146,096 | 146,261 | 15.60 | 0.011 | yes | 0.594 | no difference shown on this host |
| Dekaf-confirmed-raw-linger5-batch-p16 | 8192 | 1 | 9,490 | 9,480 | 9,536 | 9,429 | 9,368 | 9,648 | -61 | -0.643 | yes | 0.165 | no difference shown on this host |
| Dekaf-confirmed-raw-linger5-batch-p16 | 8192 | 100 | 914,172 | 914,142 | 915,259 | 914,131 | 914,118 | 914,222 | -41.20 | -0.005 | yes | 0.075 | no difference shown on this host |
| Dekaf-confirmed-raw-linger5-batch-p16 | 51200 | 1 | 52,488 | 52,376 | 52,569 | 52,499 | 52,432 | 52,600 | 10.60 | 0.020 | yes | 0.859 | no difference shown on this host |
| Dekaf-confirmed-raw-linger5-batch-p16 | 51200 | 100 | 5,215,230 | 5,215,080 | 5,215,490 | 5,215,150 | 5,215,030 | 5,215,850 | -82 | -0.002 | yes | 0.371 | no difference shown on this host |
| Dekaf-confirmed-raw-linger5-fsync-batch-p16 | 512 | 1 | 1,760 | 1,704 | 1,851 | 1,765 | 1,704 | 1,928 | 5.000 | 0.284 | yes | 0.768 | no difference shown on this host |
| Dekaf-confirmed-raw-linger5-fsync-batch-p16 | 512 | 100 | 147,796 | 147,713 | 147,841 | 147,752 | 147,696 | 147,900 | -44.40 | -0.030 | yes | 0.513 | no difference shown on this host |
| Dekaf-confirmed-raw-linger5-fsync-batch-p16 | 8192 | 1 | 9,444 | 9,405 | 9,517 | 9,453 | 9,384 | 9,608 | 8.400 | 0.089 | yes | 0.371 | no difference shown on this host |
| Dekaf-confirmed-raw-linger5-fsync-batch-p16 | 8192 | 100 | 915,817 | 915,775 | 915,933 | 915,835 | 915,772 | 968,258 | 18.20 | 0.002 | yes | 0.953 | no difference shown on this host |
| Dekaf-confirmed-raw-linger5-fsync-batch-p16 | 51200 | 1 | 52,560 | 52,448 | 53,680 | 52,466 | 52,392 | 52,570 | -94 | -0.179 | yes | 0.165 | no difference shown on this host |
| Dekaf-confirmed-raw-linger5-fsync-batch-p16 | 51200 | 100 | 5,216,740 | 5,216,730 | 5,217,410 | 5,216,750 | 5,216,670 | 5,216,800 | 10.40 | 0.000 | yes | 0.953 | no difference shown on this host |
| Dekaf-confirmed-raw-linger5-p16 | 512 | 1 | 1,904 | 1,736 | 1,904 | 1,769 | 1,680 | 1,848 | -135 | -7.090 | yes | 0.040 | shown: head lower |
| Dekaf-confirmed-raw-linger5-p16 | 512 | 100 | 181,630 | 181,188 | 181,725 | 181,468 | 180,429 | 182,038 | -161.6 | -0.089 | yes | 1.000 | no difference shown on this host |
| Dekaf-confirmed-raw-linger5-p16 | 8192 | 1 | 9,472 | 9,360 | 10,098 | 9,454 | 9,416 | 9,584 | -18 | -0.190 | yes | 0.679 | no difference shown on this host |
| Dekaf-confirmed-raw-linger5-p16 | 8192 | 100 | 950,180 | 949,504 | 951,574 | 950,218 | 949,849 | 951,426 | 37.60 | 0.004 | yes | 0.594 | no difference shown on this host |
| Dekaf-confirmed-raw-linger5-p16 | 51200 | 1 | 52,439 | 52,368 | 52,480 | 52,485 | 52,424 | 52,673 | 46.20 | 0.088 | yes | 0.254 | no difference shown on this host |
| Dekaf-confirmed-raw-linger5-p16 | 51200 | 100 | 5,251,440 | 5,251,200 | 5,251,580 | 5,251,870 | 5,251,590 | 5,257,500 | 427.4 | 0.008 | no | 0.001 | no difference shown on this host |
| Dekaf-confirmed-raw-p16 | 512 | 1 | 1,920 | 1,728 | 2,031 | 1,730 | 1,664 | 1,888 | -190 | -9.896 | yes | 0.028 | shown: head lower |
| Dekaf-confirmed-raw-p16 | 512 | 100 | 176,519 | 175,278 | 177,013 | 176,306 | 174,444 | 176,852 | -212.8 | -0.121 | yes | 0.859 | no difference shown on this host |
| Dekaf-confirmed-raw-p16 | 8192 | 1 | 9,578 | 9,400 | 10,112 | 9,512 | 9,344 | 9,867 | -66 | -0.689 | yes | 0.099 | no difference shown on this host |
| Dekaf-confirmed-raw-p16 | 8192 | 100 | 947,088 | 946,758 | 1,051,500 | 947,126 | 945,846 | 947,894 | 37.60 | 0.004 | yes | 0.513 | no difference shown on this host |
| Dekaf-confirmed-raw-p16 | 51200 | 1 | 52,520 | 52,464 | 55,111 | 52,408 | 52,352 | 52,531 | -112 | -0.213 | yes | 0.008 | no difference shown on this host |
| Dekaf-confirmed-raw-p16 | 51200 | 100 | 5,251,310 | 5,251,140 | 5,254,110 | 5,250,350 | 5,249,370 | 5,251,140 | -964 | -0.018 | yes | 0.001 | no difference shown on this host |
| Dekaf-confirmed-raw-p64 | 512 | 1 | 1,720 | 1,664 | 1,832 | 1,837 | 1,720 | 1,954 | 117 | 6.802 | yes | 0.055 | shown: head higher |
| Dekaf-confirmed-raw-p64 | 512 | 100 | 188,027 | 187,623 | 189,188 | 187,485 | 186,652 | 188,076 | -541.8 | -0.288 | yes | 0.040 | no difference shown on this host |
| Dekaf-confirmed-raw-p64 | 8192 | 1 | 9,568 | 9,365 | 9,876 | 9,461 | 9,400 | 9,680 | -107 | -1.118 | yes | 0.679 | no difference shown on this host |
| Dekaf-confirmed-raw-p64 | 8192 | 100 | 956,749 | 956,700 | 1,061,670 | 956,627 | 955,927 | 957,063 | -121.8 | -0.013 | yes | 0.075 | no difference shown on this host |
| Dekaf-confirmed-raw-p64 | 51200 | 1 | 52,408 | 52,361 | 52,586 | 52,576 | 52,423 | 53,507 | 168 | 0.321 | yes | 0.099 | no difference shown on this host |
| Dekaf-confirmed-raw-p64 | 51200 | 100 | 5,258,230 | 5,257,860 | 5,260,080 | 5,253,180 | 5,252,720 | 5,673,190 | -5,044 | -0.096 | yes | 0.013 | no difference shown on this host |
| NATS.JetStream-confirmed-raw-batch-p16 | 512 | 1 | 4,711 | 4,696 | 4,753 | 4,720 | 4,720 | 5,884 | 8.800 | 0.187 | yes | 0.129 | no difference shown on this host |
| NATS.JetStream-confirmed-raw-batch-p16 | 512 | 100 | 448,561 | 448,116 | 448,620 | 449,611 | 448,347 | 451,164 | 1,050 | 0.234 | yes | 0.099 | no difference shown on this host |
| NATS.JetStream-confirmed-raw-batch-p16 | 8192 | 1 | 12,552 | 12,447 | 12,589 | 12,483 | 12,424 | 12,623 | -68.80 | -0.548 | yes | 0.513 | no difference shown on this host |
| NATS.JetStream-confirmed-raw-batch-p16 | 8192 | 100 | 1,249,850 | 1,247,550 | 1,251,380 | 1,259,670 | 1,257,810 | 1,263,120 | 9,815 | 0.785 | no | 0.001 | no difference shown on this host |
| NATS.JetStream-confirmed-raw-batch-p16 | 51200 | 1 | 55,464 | 55,418 | 56,365 | 55,497 | 55,436 | 56,784 | 32.60 | 0.059 | yes | 0.513 | no difference shown on this host |
| NATS.JetStream-confirmed-raw-batch-p16 | 51200 | 100 | 5,596,180 | 5,594,380 | 6,018,260 | 5,602,540 | 5,600,800 | 5,604,160 | 6,361 | 0.114 | yes | 0.075 | no difference shown on this host |
| NATS.JetStream-confirmed-raw-p16 | 512 | 1 | 4,706 | 4,696 | 4,743 | 4,772 | 4,720 | 4,814 | 66.20 | 1.407 | yes | 0.019 | no difference shown on this host |
| NATS.JetStream-confirmed-raw-p16 | 512 | 100 | 463,912 | 462,484 | 465,239 | 463,648 | 463,113 | 464,354 | -263.8 | -0.057 | yes | 0.594 | no difference shown on this host |
| NATS.JetStream-confirmed-raw-p16 | 8192 | 1 | 12,457 | 12,400 | 12,542 | 12,452 | 12,393 | 12,546 | -5.000 | -0.040 | yes | 0.859 | no difference shown on this host |
| NATS.JetStream-confirmed-raw-p16 | 8192 | 100 | 1,264,980 | 1,260,120 | 1,312,270 | 1,254,450 | 1,248,030 | 1,259,140 | -10,535 | -0.833 | no | 0.001 | no difference shown on this host |
| NATS.JetStream-confirmed-raw-p16 | 51200 | 1 | 55,418 | 55,408 | 55,502 | 55,457 | 55,432 | 56,654 | 39.40 | 0.071 | yes | 0.129 | no difference shown on this host |
| NATS.JetStream-confirmed-raw-p16 | 51200 | 100 | 5,604,310 | 5,603,940 | 5,604,880 | 5,601,240 | 5,596,750 | 5,603,830 | -3,069 | -0.055 | no | 0.001 | no difference shown on this host |
| NATS.JetStream-confirmed-raw-p4 | 512 | 1 | 4,732 | 4,694 | 4,770 | 4,744 | 4,713 | 4,814 | 12 | 0.254 | yes | 0.371 | no difference shown on this host |
| NATS.JetStream-confirmed-raw-p4 | 512 | 100 | 450,648 | 448,748 | 452,436 | 449,153 | 448,554 | 450,320 | -1,495 | -0.332 | yes | 0.075 | no difference shown on this host |
| NATS.JetStream-confirmed-raw-p4 | 8192 | 1 | 12,457 | 12,427 | 12,542 | 12,494 | 12,410 | 12,542 | 37.20 | 0.299 | yes | 0.594 | no difference shown on this host |
| NATS.JetStream-confirmed-raw-p4 | 8192 | 100 | 1,221,380 | 1,220,840 | 1,273,200 | 1,221,290 | 1,220,790 | 1,221,610 | -88 | -0.007 | yes | 0.513 | no difference shown on this host |
| NATS.JetStream-confirmed-raw-p4 | 51200 | 1 | 55,465 | 55,408 | 55,540 | 55,462 | 55,408 | 56,231 | -3.200 | -0.006 | yes | 0.679 | no difference shown on this host |
| NATS.JetStream-confirmed-raw-p4 | 51200 | 100 | 5,555,530 | 5,552,900 | 5,558,180 | 5,565,360 | 5,560,390 | 5,567,900 | 9,833 | 0.177 | no | 0.001 | no difference shown on this host |
| NATS.JetStream-confirmed-raw-p64 | 512 | 1 | 4,696 | 4,684 | 4,746 | 4,725 | 4,720 | 4,956 | 29 | 0.618 | yes | 0.019 | no difference shown on this host |
| NATS.JetStream-confirmed-raw-p64 | 512 | 100 | 476,970 | 476,248 | 478,718 | 480,318 | 479,040 | 481,002 | 3,348 | 0.702 | no | 0.001 | no difference shown on this host |
| NATS.JetStream-confirmed-raw-p64 | 8192 | 1 | 12,447 | 12,414 | 12,534 | 12,523 | 12,464 | 12,576 | 76.20 | 0.612 | yes | 0.075 | no difference shown on this host |
| NATS.JetStream-confirmed-raw-p64 | 8192 | 100 | 1,300,380 | 1,299,540 | 1,301,930 | 1,303,420 | 1,300,830 | 1,357,120 | 3,043 | 0.234 | yes | 0.003 | no difference shown on this host |
| NATS.JetStream-confirmed-raw-p64 | 51200 | 1 | 55,465 | 55,408 | 55,512 | 55,483 | 55,432 | 55,526 | 17.40 | 0.031 | yes | 0.371 | no difference shown on this host |
| NATS.JetStream-confirmed-raw-p64 | 51200 | 100 | 5,623,530 | 5,622,470 | 5,623,990 | 5,626,320 | 5,624,160 | 6,045,860 | 2,793 | 0.050 | no | 0.001 | no difference shown on this host |
| RabbitMQ.AMQP.Client-confirmed-raw-p16 | 512 | 1 | 4,315 | 4,134 | 4,441 | 4,347 | 4,142 | 4,455 | 31.40 | 0.728 | yes | 0.481 | no difference shown on this host |
| RabbitMQ.AMQP.Client-confirmed-raw-p16 | 512 | 100 | 357,109 | 355,924 | 357,930 | 356,568 | 355,336 | 358,089 | -541.2 | -0.152 | yes | 0.015 | no difference shown on this host |
| RabbitMQ.AMQP.Client-confirmed-raw-p16 | 8192 | 1 | 12,113 | 12,037 | 12,612 | 12,045 | 11,935 | 12,269 | -67.60 | -0.558 | yes | 0.075 | no difference shown on this host |
| RabbitMQ.AMQP.Client-confirmed-raw-p16 | 8192 | 100 | 1,151,300 | 1,149,510 | 1,209,210 | 1,141,410 | 1,137,360 | 1,143,480 | -9,890 | -0.859 | no | 0.000 | no difference shown on this host |
| RabbitMQ.AMQP.Client-confirmed-raw-p16 | 51200 | 1 | 55,160 | 54,897 | 55,340 | 55,076 | 54,856 | 55,492 | -83.80 | -0.152 | yes | 0.165 | no difference shown on this host |
| RabbitMQ.AMQP.Client-confirmed-raw-p16 | 51200 | 100 | 5,494,850 | 5,488,640 | 5,500,600 | 5,485,530 | 5,471,460 | 5,494,740 | -9,327 | -0.170 | yes | 0.011 | no difference shown on this host |
| RabbitMQ.AMQP.Client-confirmed-raw-p64 | 512 | 1 | 4,252 | 4,151 | 4,511 | 4,382 | 4,298 | 4,554 | 129.4 | 3.043 | yes | 0.005 | no difference shown on this host |
| RabbitMQ.AMQP.Client-confirmed-raw-p64 | 512 | 100 | 360,169 | 358,996 | 362,153 | 357,178 | 355,193 | 359,998 | -2,991 | -0.830 | yes | 0.000 | no difference shown on this host |
| RabbitMQ.AMQP.Client-confirmed-raw-p64 | 8192 | 1 | 12,252 | 12,037 | 13,033 | 12,091 | 11,850 | 12,324 | -161.4 | -1.317 | yes | 0.043 | no difference shown on this host |
| RabbitMQ.AMQP.Client-confirmed-raw-p64 | 8192 | 100 | 1,147,230 | 1,145,430 | 1,151,320 | 1,140,640 | 1,137,500 | 1,145,450 | -6,590 | -0.574 | yes | 0.000 | no difference shown on this host |
| RabbitMQ.AMQP.Client-confirmed-raw-p64 | 51200 | 1 | 55,141 | 54,996 | 55,531 | 55,052 | 54,943 | 55,179 | -89 | -0.161 | yes | 0.035 | no difference shown on this host |
| RabbitMQ.AMQP.Client-confirmed-raw-p64 | 51200 | 100 | 5,497,570 | 5,490,370 | 6,335,770 | 5,478,790 | 5,459,930 | 5,900,660 | -18,784 | -0.342 | yes | 0.052 | no difference shown on this host |
| RabbitMQ.Client-confirmed-raw-batch-p16 | 512 | 1 | 1,162 | 1,118 | 1,206 | 1,052 | 1,014 | 1,100 | -109.6 | -9.432 | no | 0.000 | shown: head lower |
| RabbitMQ.Client-confirmed-raw-batch-p16 | 512 | 100 | 74,855 | 74,094 | 75,412 | 74,494 | 74,217 | 74,793 | -361 | -0.482 | yes | 0.029 | no difference shown on this host |
| RabbitMQ.Client-confirmed-raw-batch-p16 | 8192 | 1 | 1,166 | 1,070 | 1,265 | 1,132 | 1,072 | 1,302 | -34.20 | -2.933 | yes | 0.247 | no difference shown on this host |
| RabbitMQ.Client-confirmed-raw-batch-p16 | 8192 | 100 | 81,367 | 79,362 | 136,347 | 80,665 | 79,792 | 82,405 | -701.6 | -0.862 | yes | 0.063 | no difference shown on this host |
| RabbitMQ.Client-confirmed-raw-batch-p16 | 51200 | 1 | 1,293 | 1,205 | 1,339 | 1,293 | 1,122 | 1,351 | -0.600 | -0.046 | yes | 0.739 | no difference shown on this host |
| RabbitMQ.Client-confirmed-raw-batch-p16 | 51200 | 100 | 91,435 | 86,882 | 95,206 | 90,513 | 88,199 | 94,928 | -921.4 | -1.008 | yes | 0.912 | no difference shown on this host |
| RabbitMQ.Client-confirmed-raw-p16 | 512 | 1 | 994 | 975.6 | 2,946 | 1,064 | 984 | 1,114 | 69.60 | 7.002 | yes | 0.280 | no difference shown on this host |
| RabbitMQ.Client-confirmed-raw-p16 | 512 | 100 | 76,783 | 76,568 | 81,339 | 78,234 | 78,005 | 86,649 | 1,451 | 1.890 | yes | 0.001 | no difference shown on this host |
| RabbitMQ.Client-confirmed-raw-p16 | 8192 | 1 | 1,230 | 1,143 | 1,379 | 1,181 | 1,092 | 1,302 | -48.60 | -3.953 | yes | 0.353 | no difference shown on this host |
| RabbitMQ.Client-confirmed-raw-p16 | 8192 | 100 | 82,644 | 81,132 | 135,504 | 83,814 | 82,796 | 84,833 | 1,170 | 1.416 | yes | 0.052 | no difference shown on this host |
| RabbitMQ.Client-confirmed-raw-p16 | 51200 | 1 | 1,238 | 1,150 | 1,743 | 1,431 | 1,289 | 1,920 | 193.4 | 15.62 | yes | 0.052 | shown: head higher |
| RabbitMQ.Client-confirmed-raw-p16 | 51200 | 100 | 87,798 | 85,006 | 93,136 | 94,810 | 92,804 | 514,235 | 7,013 | 7.987 | yes | 0.000 | shown: head higher |
| RabbitMQ.Client-confirmed-raw-p64 | 512 | 1 | 1,050 | 968 | 1,083 | 1,029 | 993.2 | 1,084 | -21 | -2.000 | yes | 0.853 | no difference shown on this host |
| RabbitMQ.Client-confirmed-raw-p64 | 512 | 100 | 74,816 | 74,253 | 75,638 | 74,599 | 74,458 | 76,441 | -216.6 | -0.290 | yes | 0.912 | no difference shown on this host |
| RabbitMQ.Client-confirmed-raw-p64 | 8192 | 1 | 1,177 | 1,108 | 1,311 | 1,231 | 1,060 | 1,390 | 54 | 4.586 | yes | 0.165 | no difference shown on this host |
| RabbitMQ.Client-confirmed-raw-p64 | 8192 | 100 | 81,084 | 77,682 | 83,480 | 80,050 | 76,740 | 82,015 | -1,035 | -1.276 | yes | 0.280 | no difference shown on this host |
| RabbitMQ.Client-confirmed-raw-p64 | 51200 | 1 | 1,285 | 1,235 | 1,820 | 1,364 | 1,178 | 1,926 | 79.40 | 6.179 | yes | 0.684 | no difference shown on this host |
| RabbitMQ.Client-confirmed-raw-p64 | 51200 | 100 | 85,098 | 81,421 | 510,285 | 83,627 | 77,779 | 510,454 | -1,470 | -1.728 | yes | 0.631 | no difference shown on this host |
| RabbitMQ.Client-confirmed-raw-zerocopy-batch-p16 | 512 | 1 | 1,094 | 997.6 | 1,236 | 1,071 | 1,037 | 1,145 | -22.20 | -2.030 | yes | 0.739 | no difference shown on this host |
| RabbitMQ.Client-confirmed-raw-zerocopy-batch-p16 | 512 | 100 | 74,723 | 74,385 | 75,903 | 74,803 | 74,618 | 75,169 | 80.40 | 0.108 | yes | 0.529 | no difference shown on this host |
| RabbitMQ.Client-confirmed-raw-zerocopy-batch-p16 | 8192 | 1 | 1,315 | 1,232 | 1,960 | 1,356 | 1,297 | 1,496 | 41 | 3.117 | yes | 0.579 | no difference shown on this host |
| RabbitMQ.Client-confirmed-raw-zerocopy-batch-p16 | 8192 | 100 | 80,470 | 79,004 | 133,774 | 81,063 | 80,702 | 81,471 | 592.6 | 0.736 | yes | 0.393 | no difference shown on this host |
| RabbitMQ.Client-confirmed-raw-zerocopy-batch-p16 | 51200 | 1 | 1,359 | 1,290 | 1,489 | 1,349 | 1,253 | 1,884 | -10.20 | -0.750 | yes | 0.912 | no difference shown on this host |
| RabbitMQ.Client-confirmed-raw-zerocopy-batch-p16 | 51200 | 100 | 92,639 | 91,499 | 509,906 | 91,719 | 90,094 | 93,102 | -920.6 | -0.994 | yes | 0.023 | no difference shown on this host |
| RabbitMQ.Client-confirmed-raw-zerocopy-p16 | 512 | 1 | 1,116 | 1,073 | 1,306 | 1,032 | 1,007 | 1,098 | -84 | -7.526 | yes | 0.000 | shown: head lower |
| RabbitMQ.Client-confirmed-raw-zerocopy-p16 | 512 | 100 | 78,203 | 77,612 | 78,528 | 78,244 | 78,093 | 78,504 | 40.20 | 0.051 | yes | 0.436 | no difference shown on this host |
| RabbitMQ.Client-confirmed-raw-zerocopy-p16 | 8192 | 1 | 1,291 | 1,191 | 1,812 | 1,200 | 1,111 | 1,276 | -91.60 | -7.094 | yes | 0.003 | shown: head lower |
| RabbitMQ.Client-confirmed-raw-zerocopy-p16 | 8192 | 100 | 84,830 | 83,504 | 188,654 | 85,040 | 84,398 | 86,755 | 209.8 | 0.247 | yes | 0.579 | no difference shown on this host |
| RabbitMQ.Client-confirmed-raw-zerocopy-p16 | 51200 | 1 | 1,355 | 1,262 | 1,468 | 1,404 | 1,290 | 1,970 | 49.60 | 3.662 | yes | 0.143 | no difference shown on this host |
| RabbitMQ.Client-confirmed-raw-zerocopy-p16 | 51200 | 100 | 90,262 | 87,097 | 511,719 | 93,516 | 92,022 | 94,140 | 3,254 | 3.605 | yes | 0.089 | no difference shown on this host |

**Reliability.** 5 samples per run, 10 vs 10 pooled where both runs exist (5 vs 10 for Dekaf and NATS rows and the rest of the rows the crashed base run missed). The 5 vs 5 MWU (h1406 vs b1355) has a floor of p = 0.0079, so p < 0.01 is reachable but is not used for labels. Within-run comparisons (zerocopy against control, Dekaf against Confluent) have only two head runs as pairings; the control row runs right before its partner, so time drift between them is small, but the Kafka and large-payload cells still span 2x to 3x within one run. Allocation is the reliable part: ranges and 5 samples make deltas above about 1% visible.

## R8. Inbox lane, head only

**What was measured.** `--inbox`, 5 samples x 40 iterations, rows Princz-repository (the Npgsql inbox repository directly), Princz-consumer-inmemory (`InboxProcessor` through MassTransit's `InboxConsumer<T>` on the in-memory transport), MassTransit-consumer-inmemory (MassTransit's own inbox consumer). One operation in inbox-first is a first delivery whose marker is committed with the handler's transaction; in inbox-duplicate a delivery already recorded, rejected by `INSERT ... ON CONFLICT DO NOTHING`. The payload is 468 B, batch 1. No base run was made for R8; the run-ci inbox lanes (3 samples x 20 iterations) of r1-b and r2-head2 (head) and r2-base and r2-base2 (base 6c89de5) serve as the base comparison. The inbox processor commits (`99e3632`, `6ad1c94`) are newer than 6c89de5, so this comparison does span U14. Iteration counts differ (40 against 20), which changes how fixed per-sample costs spread over operations; the head values of R8 and of run-ci agree within 1.1% in B/op, so the effect is small.

| lane | row | run | side | settings | n | msgs_median | msgs_min | msgs_max | ms_per_op_median | alloc_median | alloc_min | alloc_max |
|---|---|---|---|---|---|---|---|---|---|---|---|---|
| inbox-first | Princz-repository | r8-inbox | head | R8 5x40 | 5 | 658.7 | 644.6 | 689.2 | 1.518 | 2,260 | 2,243 | 2,276 |
| inbox-first | Princz-repository | r1-b | head | run-ci 3x20 | 3 | 670.4 | 667.4 | 671.7 | 1.492 | 2,244 | 2,237 | 2,276 |
| inbox-first | Princz-repository | r2-head2 | head | run-ci 3x20 | 3 | 687.2 | 686.9 | 695.8 | 1.455 | 2,253 | 2,237 | 2,282 |
| inbox-first | Princz-repository | r2-base | base | run-ci 3x20 | 3 | 691.9 | 675.7 | 694.8 | 1.445 | 2,247 | 2,237 | 2,265 |
| inbox-first | Princz-repository | r2-base2 | base | run-ci 3x20 | 3 | 678.7 | 670.7 | 695.5 | 1.473 | 2,252 | 2,250 | 2,253 |
| inbox-first | Princz-consumer-inmemory | r8-inbox | head | R8 5x40 | 5 | 585.0 | 567.6 | 616.5 | 1.710 | 26,750 | 26,712 | 26,885 |
| inbox-first | Princz-consumer-inmemory | r1-b | head | run-ci 3x20 | 3 | 591.7 | 587.6 | 600.6 | 1.690 | 26,864 | 26,765 | 26,883 |
| inbox-first | Princz-consumer-inmemory | r2-head2 | head | run-ci 3x20 | 3 | 614.6 | 595.4 | 616.2 | 1.627 | 26,928 | 26,842 | 26,940 |
| inbox-first | Princz-consumer-inmemory | r2-base | base | run-ci 3x20 | 3 | 579.8 | 562.5 | 595.4 | 1.725 | 26,836 | 26,794 | 26,857 |
| inbox-first | Princz-consumer-inmemory | r2-base2 | base | run-ci 3x20 | 3 | 612.5 | 590.6 | 626.6 | 1.633 | 26,815 | 26,730 | 26,939 |
| inbox-first | MassTransit-consumer-inmemory | r8-inbox | head | R8 5x40 | 5 | 59.61 | 57.58 | 62.30 | 16.78 | 328,912 | 325,157 | 329,041 |
| inbox-first | MassTransit-consumer-inmemory | r1-b | head | run-ci 3x20 | 3 | 59.51 | 59.29 | 60.57 | 16.80 | 329,207 | 329,163 | 329,717 |
| inbox-first | MassTransit-consumer-inmemory | r2-head2 | head | run-ci 3x20 | 3 | 60.35 | 59.96 | 61.33 | 16.57 | 329,261 | 329,177 | 329,532 |
| inbox-first | MassTransit-consumer-inmemory | r2-base | base | run-ci 3x20 | 3 | 59.05 | 58.16 | 60.62 | 16.93 | 328,990 | 328,893 | 329,347 |
| inbox-first | MassTransit-consumer-inmemory | r2-base2 | base | run-ci 3x20 | 3 | 61.04 | 60.23 | 61.09 | 16.38 | 328,918 | 328,822 | 329,412 |
| inbox-duplicate | Princz-repository | r8-inbox | head | R8 5x40 | 5 | 1,915 | 1,749 | 2,020 | 0.522 | 2,150 | 2,137 | 2,159 |
| inbox-duplicate | Princz-repository | r1-b | head | run-ci 3x20 | 3 | 1,968 | 1,916 | 2,048 | 0.508 | 2,173 | 2,146 | 2,182 |
| inbox-duplicate | Princz-repository | r2-head2 | head | run-ci 3x20 | 3 | 1,987 | 1,976 | 2,044 | 0.503 | 2,155 | 2,146 | 2,201 |
| inbox-duplicate | Princz-repository | r2-base | base | run-ci 3x20 | 3 | 1,798 | 1,787 | 1,841 | 0.556 | 2,146 | 2,100 | 2,176 |
| inbox-duplicate | Princz-repository | r2-base2 | base | run-ci 3x20 | 3 | 1,937 | 1,874 | 1,973 | 0.516 | 2,155 | 2,146 | 2,155 |
| inbox-duplicate | Princz-consumer-inmemory | r8-inbox | head | R8 5x40 | 5 | 1,506 | 1,441 | 1,552 | 0.664 | 26,610 | 26,560 | 26,631 |
| inbox-duplicate | Princz-consumer-inmemory | r1-b | head | run-ci 3x20 | 3 | 1,506 | 1,420 | 1,519 | 0.664 | 26,635 | 26,588 | 26,762 |
| inbox-duplicate | Princz-consumer-inmemory | r2-head2 | head | run-ci 3x20 | 3 | 1,609 | 1,391 | 1,634 | 0.622 | 26,620 | 26,614 | 26,622 |
| inbox-duplicate | Princz-consumer-inmemory | r2-base | base | run-ci 3x20 | 3 | 1,404 | 1,389 | 1,467 | 0.712 | 26,584 | 26,555 | 26,651 |
| inbox-duplicate | Princz-consumer-inmemory | r2-base2 | base | run-ci 3x20 | 3 | 1,475 | 1,470 | 1,512 | 0.678 | 26,610 | 26,600 | 26,646 |
| inbox-duplicate | MassTransit-consumer-inmemory | r8-inbox | head | R8 5x40 | 5 | 245.3 | 239.9 | 256.4 | 4.077 | 141,264 | 140,430 | 141,298 |
| inbox-duplicate | MassTransit-consumer-inmemory | r1-b | head | run-ci 3x20 | 3 | 246.5 | 241.1 | 250.6 | 4.057 | 141,561 | 141,473 | 141,576 |
| inbox-duplicate | MassTransit-consumer-inmemory | r2-head2 | head | run-ci 3x20 | 3 | 250.0 | 248.4 | 253.6 | 4.001 | 141,386 | 141,312 | 141,416 |
| inbox-duplicate | MassTransit-consumer-inmemory | r2-base | base | run-ci 3x20 | 3 | 246.3 | 240.9 | 248.8 | 4.060 | 141,330 | 141,266 | 141,379 |
| inbox-duplicate | MassTransit-consumer-inmemory | r2-base2 | base | run-ci 3x20 | 3 | 251.0 | 244.9 | 257.2 | 3.984 | 141,340 | 141,279 | 141,448 |

**Base against head from the run-ci inbox lanes** (head = r1-b + r2-head2, base = r2-base + r2-base2, 6 vs 6 samples):

| lane | row | base B/op | head B/op | alloc_delta_bytes | alloc_delta_pct | alloc_ranges_overlap | alloc_mwu_p | base msg/s | head msg/s | msgs_ratio | msgs_ranges_overlap | msgs_mwu_p |
|---|---|---|---|---|---|---|---|---|---|---|---|---|
| inbox-first | Princz-repository | 2,251 | 2,248 | -2.600 | -0.116 | yes | 1.000 | 685.3 | 679.3 | 0.991 | yes | 0.485 |
| inbox-first | Princz-consumer-inmemory | 26,826 | 26,873 | 47.60 | 0.177 | yes | 0.240 | 593.0 | 598.0 | 1.008 | yes | 0.485 |
| inbox-first | MassTransit-consumer-inmemory | 328,954 | 329,234 | 279.8 | 0.085 | yes | 0.132 | 60.42 | 60.16 | 0.996 | yes | 1.000 |
| inbox-duplicate | Princz-repository | 2,150 | 2,164 | 13.80 | 0.642 | yes | 0.310 | 1,857 | 1,981 | 1.067 | yes | 0.015 |
| inbox-duplicate | Princz-consumer-inmemory | 26,605 | 26,621 | 15.80 | 0.059 | yes | 0.394 | 1,469 | 1,512 | 1.030 | yes | 0.240 |
| inbox-duplicate | MassTransit-consumer-inmemory | 141,335 | 141,444 | 109.4 | 0.077 | yes | 0.065 | 247.6 | 249.2 | 1.007 | yes | 0.818 |

No allocation difference between base 6c89de5 and head in any of the six inbox cells: deltas -3 to +280 B (-0.12% to +0.64%), all ranges overlap, all MWU p >= 0.065. Throughput within 0.99x to 1.07x; inbox-duplicate Princz-repository 1.07x (MWU p = 0.015, ranges overlap) is the only cell above 5%, and the R2 rule labels it "shown: head higher" only because the inbox lanes have two pairings and a drift-based floor of 6.7%.

**Reliability.** R8: 5 samples x 40 iterations, B/op within 1.5% inside each cell. No R8 base run; base comes from 3-sample run-ci lanes.

## Failures

**a. r1-a, publishers, `NATS.JetStream-confirmed-raw-p4` 51200 B x 100.** Log (`all-without-warnings.log` line 8567): `a message was not confirmed: OutboxDispatchResult { Acquired = 100, Acknowledged = 96, Retried = 4, Released = 0, PublisherUnavailable = False }`, thrown by `PublisherComparison.Publish` inside `Program.WarmUpAsync` (ComparisonHarness.cs line 160), so during the warm-up of that cell, right after the 51200 B x 1 cell finished (last samples.json write 13:47:38 UTC = 14:47:38 local). Same cell in other runs: passed in r1-b (2,670 msg/s), r2-base (2,574), r2-base2 (2,569), r2-head2 (2,882), r3-base-1355 (2,595), r3-head-1336 (2,648), r3-head-1406 (2,614). The base tree has the row. What the outcome means in the library: `NatsOutboxPublisher` reports `Unavailable` for an ack timeout (`NatsTimeoutException`/`NatsNoReplyException`), a blocked writer, err_code 10158 (the same id still being stored) and 10077 (store refused); the dispatcher charges an `Unavailable` message as a retry only when another message of the batch was published, which is the 96 + 4 here. The harness sets no `AckTimeout`, so the publisher uses the connection's `RequestTimeout` (5 s by default per `NatsOutboxPublisherOptions`); the harness's own operation limit is 30 s and was not reached. Most likely cause: 4 PubAcks of a 100 x 51200 B batch (5 MB through a file-storage stream at parallelism 4) took longer than 5 s, a stall on the broker side or the Docker/WSL disk. Evidence for that: the outcome class, the 4-of-100 pattern, the same cell passing in 7 other runs, and the sibling failure b. Against a library bug: the dispatcher did what its contract says (retry the unconfirmed). The harness treats any unconfirmed message as fatal, also in warm-up, so one slow ack ends the whole run. The NATS container logs could not be read: Docker Desktop is not running now (`failed to connect to the docker API`), so `docker logs outbox-comparisons-nats` was not available; whether the container restarted since is unknown.

**b. r2-head, publishers, `NATS.JetStream-confirmed-raw-p4` 51200 B x 1.** Log line 12173: `OutboxDispatchResult { Acquired = 1, Acknowledged = 0, Retried = 0, Released = 1, PublisherUnavailable = True }`, again from `Publish` inside `WarmUpAsync`, at the first warm-up operations of the 51200 B x 1 cell, after the 8192 B x 100 cell (last write 15:06:29 UTC = 16:06:29 local). With a batch of one, an `Unavailable` result has no other published message, so the dispatcher releases the row and reports the publisher unavailable: the same outcome class as in a. Same cell passed in r1-a (1,244 msg/s), r1-b (1,327), r2-base (1,309), r2-base2 (1,318), r2-head2 (1,232) and all three complete R3 runs. Base has the row. Most likely cause: the same as a, a single PubAck slower than the 5 s request timeout, for a 51200 B message. Both failures are in the first NATS row (p4), at its first 51200 B cells, a few minutes after the last Kafka cell of the lane (the Dekaf fsync row at 51200 B x 100). That is consistent with a disk stall after heavy fsync traffic, but there is no direct evidence (no broker logs, no per-line timestamps in the console log).

**c. r3-base-1327, `Confluent.Kafka-confirmed-raw-fsync-batch-p16` 512 B x 100, base df3522e.** Log lines 5502 to 5505: librdkafka `REQTMOUT ... Timed out ProduceRequest in flight (after 20931ms)` at epoch 1795782932.807 = 12:35:32.8 UTC (13:35:32 local), `1/1 brokers are down` at 12:35:37.7 UTC, then `Unhandled exception. Confluent.Kafka.KafkaException: Failed while waiting for controller: Local: Timed out` from `KafkaEndpoint.DisposeAsync` (TransportEndpoints.cs line 92, the topic deletion). The produce request was sent about 12:35:11.9 UTC, 1.4 s after the last samples.json write (12:35:10.5 UTC, sample 2 of 512 B x 100). The original error of the measurement is not in the log: the exception thrown from `DisposeAsync` in the `await using` replaced it (a harness property; the actual first failure is hidden). The row was already slow in this run: 512 B x 1 at 50.5 msg/s (other runs 64 to 66, r1-b 46), and sample 2 of 512 B x 100 at 448 msg/s against 660 and 668. Same cell passed in r3-base-1355 (916 msg/s), r3-head-1336 (919), r3-head-1406 (917) and in every R1 and R2 run (917 to 923 msg/s, r1-b 724). The base tree has the row. Kafka trouble shortly before: R7 (E17, 13:14 local) logged `Failed to acquire idempotence PID ... Coordinator load in progress` at 12:14:31 UTC and ended with a Dekaf `Delivery timeout exceeded` and a Confluent `Local_MsgTimedOut`. Docker Desktop's backend log shows one IPC call at 12:35:14 UTC taking 1.09 s (the same periodic call at 16:35 took 0 s), weak evidence of a host or VM stall at that moment. Most likely cause: the single Kafka broker stopped answering (stall or restart) for at least 25 s; the next run, 1 minute later, worked. Not a library cause (the base tree's publisher was idle in a produce request); the container logs could not be read (Docker not running).

## Timeline

Lane end times from each lane's `environment.json` (`completedAtUtc`), or the last `samples.json` write where a lane crashed. Local = UTC+1. Duration = time since the previous lane's end (the first lane of a run includes the build). `read` and `complete` come from one `--storage` command, `inbox-first` and `inbox-duplicate` from one `--inbox` command.

| run | lane | end_utc | end_local | minutes | end_from |
|---|---|---|---|---|---|
| r3-base-1327 | publishers | 12:35:10 | 13:35:10 | 7.574 | crashed (last samples.json write) |
| r3-base-1327 | TOTAL |  |  | 7.574 | from run start (marker or previous run end, incl. build) |
| r3-head-1336 | publishers | 12:55:15 | 13:55:15 | 20.09 | environment.json |
| r3-head-1336 | TOTAL |  |  | 20.09 | from run start (marker or previous run end, incl. build) |
| r3-base-1355 | publishers | 13:06:58 | 14:06:58 | 11.70 | environment.json |
| r3-base-1355 | TOTAL |  |  | 11.70 | from run start (marker or previous run end, incl. build) |
| r3-head-1406 | publishers | 13:24:39 | 14:24:39 | 17.68 | environment.json |
| r3-head-1406 | TOTAL |  |  | 17.68 | from run start (marker or previous run end, incl. build) |
| r1-a | producer | 13:32:16 | 14:32:16 | 7.631 | environment.json |
| r1-a | read | 13:33:07 | 14:33:07 | 0.840 | environment.json |
| r1-a | complete (same command as previous) | 13:33:07 | 14:33:07 | 0.000 | environment.json |
| r1-a | process | 13:33:17 | 14:33:17 | 0.170 | environment.json |
| r1-a | publishers | 13:47:38 | 14:47:38 | 14.35 | crashed (last samples.json write) |
| r1-a | TOTAL |  |  | 22.99 | from run start (marker or previous run end, incl. build) |
| r1-b | producer | 13:53:44 | 14:53:44 | 6.112 | environment.json |
| r1-b | read | 13:54:35 | 14:54:35 | 0.840 | environment.json |
| r1-b | complete (same command as previous) | 13:54:35 | 14:54:35 | 0.000 | environment.json |
| r1-b | process | 13:54:45 | 14:54:45 | 0.170 | environment.json |
| r1-b | publishers | 14:11:14 | 15:11:14 | 16.48 | environment.json |
| r1-b | endtoend | 14:23:25 | 15:23:25 | 12.18 | environment.json |
| r1-b | inbox-first | 14:23:29 | 15:23:29 | 0.072 | environment.json |
| r1-b | inbox-duplicate (same command as previous) | 14:23:29 | 15:23:29 | 0.000 | environment.json |
| r1-b | TOTAL |  |  | 35.86 | from run start (marker or previous run end, incl. build) |
| r2-base | producer | 14:26:45 | 15:26:45 | 3.263 | environment.json |
| r2-base | read | 14:27:13 | 15:27:13 | 0.457 | environment.json |
| r2-base | complete (same command as previous) | 14:27:13 | 15:27:13 | 0.000 | environment.json |
| r2-base | process | 14:27:23 | 15:27:23 | 0.173 | environment.json |
| r2-base | publishers | 14:35:51 | 15:35:51 | 8.470 | environment.json |
| r2-base | endtoend | 14:44:39 | 15:44:39 | 8.795 | environment.json |
| r2-base | inbox-first | 14:44:43 | 15:44:43 | 0.073 | environment.json |
| r2-base | inbox-duplicate (same command as previous) | 14:44:43 | 15:44:43 | 0.000 | environment.json |
| r2-base | TOTAL |  |  | 21.23 | from run start (marker or previous run end, incl. build) |
| r2-head | producer | 14:50:47 | 15:50:47 | 6.062 | environment.json |
| r2-head | read | 14:51:15 | 15:51:15 | 0.472 | environment.json |
| r2-head | complete (same command as previous) | 14:51:15 | 15:51:15 | 0.000 | environment.json |
| r2-head | process | 14:51:26 | 15:51:26 | 0.169 | environment.json |
| r2-head | publishers | 15:06:29 | 16:06:29 | 15.06 | crashed (last samples.json write) |
| r2-head | TOTAL |  |  | 21.77 | from run start (marker or previous run end, incl. build) |
| r2-base2 | producer | 15:10:11 | 16:10:11 | 3.698 | environment.json |
| r2-base2 | read | 15:10:39 | 16:10:39 | 0.467 | environment.json |
| r2-base2 | complete (same command as previous) | 15:10:39 | 16:10:39 | 0.000 | environment.json |
| r2-base2 | process | 15:10:50 | 16:10:50 | 0.171 | environment.json |
| r2-base2 | publishers | 15:19:22 | 16:19:22 | 8.546 | environment.json |
| r2-base2 | endtoend | 15:28:18 | 16:28:18 | 8.928 | environment.json |
| r2-base2 | inbox-first | 15:28:22 | 16:28:22 | 0.073 | environment.json |
| r2-base2 | inbox-duplicate (same command as previous) | 15:28:22 | 16:28:22 | 0.000 | environment.json |
| r2-base2 | TOTAL |  |  | 21.88 | from run start (marker or previous run end, incl. build) |
| r2-head2 | producer | 15:33:59 | 16:33:59 | 5.603 | environment.json |
| r2-head2 | read | 15:34:27 | 16:34:27 | 0.482 | environment.json |
| r2-head2 | complete (same command as previous) | 15:34:27 | 16:34:27 | 0.000 | environment.json |
| r2-head2 | process | 15:34:38 | 16:34:38 | 0.168 | environment.json |
| r2-head2 | publishers | 15:50:46 | 16:50:46 | 16.15 | environment.json |
| r2-head2 | endtoend | 17:18:00 | 18:18:00 | 87.24 | environment.json |
| r2-head2 | inbox-first | 17:18:05 | 18:18:05 | 0.073 | environment.json |
| r2-head2 | inbox-duplicate (same command as previous) | 17:18:05 | 18:18:05 | 0.000 | environment.json |
| r2-head2 | TOTAL |  |  | 109.7 | from run start (marker or previous run end, incl. build) |

Head runs take longer per lane than base runs: producer 5.6 to 7.6 min against 3.3 to 3.7 (the first lane includes the build), publishers 16.2 to 16.5 min in the complete head runs against 8.5. That is the time-based warm-up (at least 2 s and up to 10 s per cell, 52 cells per producer run, 150 per publisher run) against base's fixed 50 operations; base never prints a cap line because it has no cap.

**Why r2-head2 took 110 minutes.** Its endtoend lane took 87.2 min, against 12.2 min for the same build in r1-b and 8.8 to 8.9 min for base. The extra time is not in the timed operations: the sum of all timed iterations of the endtoend lane is 81 s in r2-head2, 95 s in r1-b, 83 and 91 s in base. It is not in warm-up caps either: r2-head2 endtoend hit 5 caps (at most 5 x 10 s plus the operation), r1-b 6. It is not more rows: both have the same 25 rows and 100 cells. So about 75 minutes were spent outside the clock (initialization, reset, row writes, warm-up below the cap, dispose), and the console log has no per-line timestamps to place them. Host events from the Windows System log: no sleep or hibernate events; the session went from state 1 to 3 at 16:39:54 local on HID input (during r2-head2's publishers lane) and was unlocked at 17:11:28 local (during its endtoend lane), so the user was at the machine; the Windows time service resynchronized at 17:02:51 local. Docker Desktop's backend log keeps its 30 s heartbeat through the whole window (no gap). What took the time could not be determined.

Timed seconds per lane (sum of iterations x mean ms):

| run | endtoend | publishers |
|---|---|---|
| r1-a |  | 93.93 |
| r1-b | 95.34 | 107.7 |
| r2-base | 83.05 | 99.57 |
| r2-base2 | 90.73 | 97.90 |
| r2-head |  | 95.38 |
| r2-head2 | 81.43 | 106.9 |

**Warm-up cap hits** (`Warm-up of <cell> reached its 10 s cap`), 121 in all, only in head builds (base has no time-based warm-up). Per run and lane:

| run | endtoend | producer | publishers |
|---|---|---|---|
| r1-a | 0 | 9 | 15 |
| r1-b | 6 | 3 | 19 |
| r2-head | 0 | 1 | 14 |
| r2-head2 | 5 | 3 | 13 |
| r3-head-1336 | 0 | 0 | 19 |
| r3-head-1406 | 0 | 0 | 14 |

Per cell, with the runs that hit it:

| lane | row | payload_bytes | batch_size | runs that hit the cap |
|---|---|---|---|---|
| endtoend | EricksonLopez | 512 | 100 | r1-b |
| endtoend | MassTransit | 512 | 1 | r1-b, r2-head2 |
| endtoend | MassTransit | 8192 | 100 | r2-head2 |
| endtoend | PrinczDispatcher-kafkadekaf-p16 | 8192 | 100 | r1-b |
| endtoend | PrinczDispatcher-kafkadekaf-p16-batch | 8192 | 100 | r1-b |
| endtoend | PrinczDispatcher-nats-p16-batch | 512 | 100 | r1-b |
| endtoend | PrinczDispatcher-nats-p16-batch | 8192 | 100 | r2-head2 |
| endtoend | PrinczDispatcher-p64-batch | 8192 | 100 | r2-head2 |
| endtoend | PrinczDispatcher-p64-delete | 8192 | 100 | r2-head2 |
| endtoend | Wolverine-native | 8192 | 100 | r1-b |
| producer | CAP | 512 | 1 | r1-b |
| producer | EricksonLopez | 512 | 100 | r1-b |
| producer | MassTransit | 512 | 100 | r1-a |
| producer | Princz | 8192 | 100 | r1-a |
| producer | PrinczArray | 8192 | 100 | r1-a |
| producer | PrinczCopy | 8192 | 100 | r1-a |
| producer | PrinczOneTrip | 512 | 100 | r1-a |
| producer | PrinczOneTrip | 8192 | 100 | r1-a, r1-b, r2-head |
| producer | SlimMessageBus | 8192 | 100 | r2-head2 |
| producer | Wolverine | 512 | 100 | r1-a |
| producer | Wolverine | 8192 | 100 | r1-a |
| producer | Wolverine-native-publish-batched | 512 | 100 | r1-a, r2-head2 |
| producer | Wolverine-native-publish-batched | 8192 | 100 | r2-head2 |
| publishers | Confluent.Kafka-confirmed-raw-fsync-batch-p16 | 51200 | 1 | r1-b |
| publishers | Confluent.Kafka-confirmed-raw-linger0-batch-p16 | 51200 | 100 | r1-b |
| publishers | Confluent.Kafka-confirmed-raw-linger0-p16 | 8192 | 100 | r1-a, r1-b, r2-head2, r3-head-1336 |
| publishers | Confluent.Kafka-confirmed-raw-linger0-p16 | 51200 | 100 | r1-b, r2-head, r3-head-1336, r3-head-1406 |
| publishers | Confluent.Kafka-confirmed-raw-p64 | 8192 | 100 | r2-head |
| publishers | Confluent.Kafka-confirmed-raw-p64 | 51200 | 100 | r1-a, r2-head2, r3-head-1336 |
| publishers | Dekaf-confirmed-raw-batch-p16 | 8192 | 100 | r1-a |
| publishers | Dekaf-confirmed-raw-batch-p16 | 51200 | 100 | r3-head-1336 |
| publishers | Dekaf-confirmed-raw-linger5-batch-p16 | 8192 | 100 | r1-b, r2-head, r3-head-1336, r3-head-1406 |
| publishers | Dekaf-confirmed-raw-linger5-batch-p16 | 51200 | 1 | r2-head2 |
| publishers | Dekaf-confirmed-raw-linger5-batch-p16 | 51200 | 100 | r1-a, r1-b, r3-head-1406 |
| publishers | Dekaf-confirmed-raw-linger5-fsync-batch-p16 | 8192 | 100 | r2-head, r3-head-1336 |
| publishers | Dekaf-confirmed-raw-linger5-fsync-batch-p16 | 51200 | 100 | r1-a, r2-head, r2-head2 |
| publishers | Dekaf-confirmed-raw-p16 | 8192 | 100 | r1-b, r2-head2, r3-head-1336 |
| publishers | Dekaf-confirmed-raw-p16 | 51200 | 100 | r3-head-1406 |
| publishers | Dekaf-confirmed-raw-p64 | 8192 | 100 | r1-a |
| publishers | Dekaf-confirmed-raw-p64 | 51200 | 100 | r1-a, r1-b, r3-head-1336, r3-head-1406 |
| publishers | MassTransit-confirmed-envelope-p4 | 51200 | 100 | r1-a |
| publishers | NATS.JetStream-confirmed-raw-batch-p16 | 8192 | 100 | r2-head2, r3-head-1406 |
| publishers | NATS.JetStream-confirmed-raw-batch-p16 | 51200 | 100 | r2-head2, r3-head-1406 |
| publishers | NATS.JetStream-confirmed-raw-p16 | 512 | 100 | r2-head2 |
| publishers | NATS.JetStream-confirmed-raw-p16 | 8192 | 100 | r1-b, r3-head-1406 |
| publishers | NATS.JetStream-confirmed-raw-p64 | 8192 | 100 | r1-b, r2-head2, r3-head-1406 |
| publishers | NATS.JetStream-confirmed-raw-p64 | 51200 | 100 | r1-b, r3-head-1406 |
| publishers | RabbitMQ.AMQP.Client-confirmed-raw-p16 | 8192 | 100 | r1-a, r3-head-1336, r3-head-1406 |
| publishers | RabbitMQ.AMQP.Client-confirmed-raw-p16 | 51200 | 100 | r2-head, r3-head-1336 |
| publishers | RabbitMQ.AMQP.Client-confirmed-raw-p64 | 512 | 100 | r3-head-1406 |
| publishers | RabbitMQ.AMQP.Client-confirmed-raw-p64 | 8192 | 100 | r1-a, r1-b, r3-head-1336 |
| publishers | RabbitMQ.AMQP.Client-confirmed-raw-p64 | 51200 | 100 | r1-b |
| publishers | RabbitMQ.Client-confirmed-raw-batch-p16 | 512 | 100 | r1-a |
| publishers | RabbitMQ.Client-confirmed-raw-batch-p16 | 8192 | 100 | r1-a, r1-b, r2-head, r3-head-1336, r3-head-1406 |
| publishers | RabbitMQ.Client-confirmed-raw-batch-p16 | 51200 | 100 | r1-a, r3-head-1336 |
| publishers | RabbitMQ.Client-confirmed-raw-p16 | 512 | 100 | r2-head |
| publishers | RabbitMQ.Client-confirmed-raw-p16 | 8192 | 100 | r1-a, r1-b, r2-head, r3-head-1336 |
| publishers | RabbitMQ.Client-confirmed-raw-p16 | 51200 | 100 | r1-a, r1-b, r3-head-1336 |
| publishers | RabbitMQ.Client-confirmed-raw-p64 | 512 | 100 | r2-head |
| publishers | RabbitMQ.Client-confirmed-raw-p64 | 8192 | 100 | r1-b, r2-head2, r3-head-1336 |
| publishers | RabbitMQ.Client-confirmed-raw-p64 | 51200 | 100 | r2-head, r2-head2 |
| publishers | RabbitMQ.Client-confirmed-raw-zerocopy-batch-p16 | 8192 | 100 | r1-b, r3-head-1336 |
| publishers | RabbitMQ.Client-confirmed-raw-zerocopy-batch-p16 | 51200 | 100 | r2-head |
| publishers | RabbitMQ.Client-confirmed-raw-zerocopy-p16 | 512 | 100 | r3-head-1336 |
| publishers | RabbitMQ.Client-confirmed-raw-zerocopy-p16 | 8192 | 100 | r2-head, r2-head2 |
| publishers | RabbitMQ.Client-confirmed-raw-zerocopy-p16 | 51200 | 100 | r1-b, r2-head, r2-head2, r3-head-1336, r3-head-1406 |

A line with "1 operations in the last second, 0 in the one before" (endtoend MassTransit 512 B x 1 in r1-b and r2-head2) means the first warm-up operation itself took 10 s or more (the loop only checks the clock between operations): MassTransit's delivery service starts slowly. The caps are mostly on batch-100 cells at 8192 and 51200 B, i.e. where one operation takes 15 to 500 ms and second-to-second counts of 5 to 100 operations cannot settle within 2%.

All cap lines:

| run | lane | row | payload_bytes | batch_size | last_second | second_before | log_line |
|---|---|---|---|---|---|---|---|
| r3-head-1336 | publishers | RabbitMQ.Client-confirmed-raw-p16 | 8192 | 100 | 48 | 49 | 5525 |
| r3-head-1336 | publishers | RabbitMQ.Client-confirmed-raw-p16 | 51200 | 100 | 13 | 12 | 5536 |
| r3-head-1336 | publishers | RabbitMQ.Client-confirmed-raw-zerocopy-p16 | 512 | 100 | 202 | 213 | 5547 |
| r3-head-1336 | publishers | RabbitMQ.Client-confirmed-raw-zerocopy-p16 | 51200 | 100 | 30 | 27 | 5568 |
| r3-head-1336 | publishers | RabbitMQ.Client-confirmed-raw-batch-p16 | 8192 | 100 | 59 | 41 | 5589 |
| r3-head-1336 | publishers | RabbitMQ.Client-confirmed-raw-batch-p16 | 51200 | 100 | 17 | 28 | 5600 |
| r3-head-1336 | publishers | RabbitMQ.Client-confirmed-raw-zerocopy-batch-p16 | 8192 | 100 | 99 | 93 | 5621 |
| r3-head-1336 | publishers | RabbitMQ.Client-confirmed-raw-p64 | 8192 | 100 | 84 | 88 | 5652 |
| r3-head-1336 | publishers | RabbitMQ.AMQP.Client-confirmed-raw-p16 | 8192 | 100 | 72 | 88 | 5683 |
| r3-head-1336 | publishers | RabbitMQ.AMQP.Client-confirmed-raw-p16 | 51200 | 100 | 31 | 32 | 5694 |
| r3-head-1336 | publishers | RabbitMQ.AMQP.Client-confirmed-raw-p64 | 8192 | 100 | 102 | 34 | 5715 |
| r3-head-1336 | publishers | Confluent.Kafka-confirmed-raw-p64 | 51200 | 100 | 6 | 16 | 5816 |
| r3-head-1336 | publishers | Confluent.Kafka-confirmed-raw-linger0-p16 | 8192 | 100 | 17 | 19 | 5837 |
| r3-head-1336 | publishers | Confluent.Kafka-confirmed-raw-linger0-p16 | 51200 | 100 | 9 | 11 | 5848 |
| r3-head-1336 | publishers | Dekaf-confirmed-raw-p16 | 8192 | 100 | 35 | 26 | 5929 |
| r3-head-1336 | publishers | Dekaf-confirmed-raw-batch-p16 | 51200 | 100 | 1 | 23 | 5970 |
| r3-head-1336 | publishers | Dekaf-confirmed-raw-p64 | 51200 | 100 | 32 | 26 | 6001 |
| r3-head-1336 | publishers | Dekaf-confirmed-raw-linger5-batch-p16 | 8192 | 100 | 73 | 44 | 6052 |
| r3-head-1336 | publishers | Dekaf-confirmed-raw-linger5-fsync-batch-p16 | 8192 | 100 | 20 | 19 | 6083 |
| r3-head-1406 | publishers | RabbitMQ.Client-confirmed-raw-zerocopy-p16 | 51200 | 100 | 29 | 30 | 6964 |
| r3-head-1406 | publishers | RabbitMQ.Client-confirmed-raw-batch-p16 | 8192 | 100 | 74 | 59 | 6985 |
| r3-head-1406 | publishers | RabbitMQ.AMQP.Client-confirmed-raw-p16 | 8192 | 100 | 133 | 87 | 7076 |
| r3-head-1406 | publishers | RabbitMQ.AMQP.Client-confirmed-raw-p64 | 512 | 100 | 411 | 393 | 7097 |
| r3-head-1406 | publishers | Confluent.Kafka-confirmed-raw-linger0-p16 | 51200 | 100 | 16 | 18 | 7238 |
| r3-head-1406 | publishers | Dekaf-confirmed-raw-p16 | 51200 | 100 | 6 | 3 | 7329 |
| r3-head-1406 | publishers | Dekaf-confirmed-raw-p64 | 51200 | 100 | 33 | 31 | 7390 |
| r3-head-1406 | publishers | Dekaf-confirmed-raw-linger5-batch-p16 | 8192 | 100 | 31 | 38 | 7441 |
| r3-head-1406 | publishers | Dekaf-confirmed-raw-linger5-batch-p16 | 51200 | 100 | 9 | 30 | 7452 |
| r3-head-1406 | publishers | NATS.JetStream-confirmed-raw-p16 | 8192 | 100 | 75 | 92 | 7533 |
| r3-head-1406 | publishers | NATS.JetStream-confirmed-raw-batch-p16 | 8192 | 100 | 72 | 77 | 7564 |
| r3-head-1406 | publishers | NATS.JetStream-confirmed-raw-batch-p16 | 51200 | 100 | 25 | 16 | 7575 |
| r3-head-1406 | publishers | NATS.JetStream-confirmed-raw-p64 | 8192 | 100 | 48 | 47 | 7596 |
| r3-head-1406 | publishers | NATS.JetStream-confirmed-raw-p64 | 51200 | 100 | 19 | 13 | 7607 |
| r1-a | producer | Princz | 8192 | 100 | 42 | 41 | 7673 |
| r1-a | producer | PrinczArray | 8192 | 100 | 4 | 19 | 7687 |
| r1-a | producer | PrinczCopy | 8192 | 100 | 12 | 42 | 7701 |
| r1-a | producer | PrinczOneTrip | 512 | 100 | 265 | 281 | 7709 |
| r1-a | producer | PrinczOneTrip | 8192 | 100 | 24 | 9 | 7716 |
| r1-a | producer | Wolverine | 512 | 100 | 100 | 117 | 7776 |
| r1-a | producer | Wolverine | 8192 | 100 | 18 | 10 | 7783 |
| r1-a | producer | MassTransit | 512 | 100 | 46 | 57 | 7791 |
| r1-a | producer | Wolverine-native-publish-batched | 512 | 100 | 189 | 82 | 7818 |
| r1-a | publishers | MassTransit-confirmed-envelope-p4 | 51200 | 100 | 22 | 21 | 8174 |
| r1-a | publishers | RabbitMQ.Client-confirmed-raw-p16 | 8192 | 100 | 59 | 52 | 8205 |
| r1-a | publishers | RabbitMQ.Client-confirmed-raw-p16 | 51200 | 100 | 27 | 18 | 8212 |
| r1-a | publishers | RabbitMQ.Client-confirmed-raw-batch-p16 | 512 | 100 | 197 | 203 | 8237 |
| r1-a | publishers | RabbitMQ.Client-confirmed-raw-batch-p16 | 8192 | 100 | 96 | 59 | 8244 |
| r1-a | publishers | RabbitMQ.Client-confirmed-raw-batch-p16 | 51200 | 100 | 27 | 28 | 8251 |
| r1-a | publishers | RabbitMQ.AMQP.Client-confirmed-raw-p16 | 8192 | 100 | 77 | 39 | 8300 |
| r1-a | publishers | RabbitMQ.AMQP.Client-confirmed-raw-p64 | 8192 | 100 | 55 | 58 | 8319 |
| r1-a | publishers | Confluent.Kafka-confirmed-raw-p64 | 51200 | 100 | 17 | 21 | 8380 |
| r1-a | publishers | Confluent.Kafka-confirmed-raw-linger0-p16 | 8192 | 100 | 23 | 18 | 8393 |
| r1-a | publishers | Dekaf-confirmed-raw-batch-p16 | 8192 | 100 | 81 | 46 | 8466 |
| r1-a | publishers | Dekaf-confirmed-raw-p64 | 8192 | 100 | 64 | 51 | 8485 |
| r1-a | publishers | Dekaf-confirmed-raw-p64 | 51200 | 100 | 13 | 16 | 8492 |
| r1-a | publishers | Dekaf-confirmed-raw-linger5-batch-p16 | 51200 | 100 | 4 | 27 | 8529 |
| r1-a | publishers | Dekaf-confirmed-raw-linger5-fsync-batch-p16 | 51200 | 100 | 7 | 11 | 8548 |
| r1-b | producer | PrinczOneTrip | 8192 | 100 | 44 | 38 | 8646 |
| r1-b | producer | EricksonLopez | 512 | 100 | 170 | 114 | 8667 |
| r1-b | producer | CAP | 512 | 1 | 297 | 205 | 8691 |
| r1-b | publishers | RabbitMQ.Client-confirmed-raw-p16 | 8192 | 100 | 51 | 82 | 9132 |
| r1-b | publishers | RabbitMQ.Client-confirmed-raw-p16 | 51200 | 100 | 19 | 24 | 9139 |
| r1-b | publishers | RabbitMQ.Client-confirmed-raw-zerocopy-p16 | 51200 | 100 | 31 | 32 | 9158 |
| r1-b | publishers | RabbitMQ.Client-confirmed-raw-batch-p16 | 8192 | 100 | 94 | 87 | 9171 |
| r1-b | publishers | RabbitMQ.Client-confirmed-raw-zerocopy-batch-p16 | 8192 | 100 | 87 | 23 | 9190 |
| r1-b | publishers | RabbitMQ.Client-confirmed-raw-p64 | 8192 | 100 | 72 | 33 | 9209 |
| r1-b | publishers | RabbitMQ.AMQP.Client-confirmed-raw-p64 | 8192 | 100 | 21 | 83 | 9246 |
| r1-b | publishers | RabbitMQ.AMQP.Client-confirmed-raw-p64 | 51200 | 100 | 19 | 14 | 9253 |
| r1-b | publishers | Confluent.Kafka-confirmed-raw-linger0-p16 | 8192 | 100 | 9 | 11 | 9320 |
| r1-b | publishers | Confluent.Kafka-confirmed-raw-linger0-p16 | 51200 | 100 | 10 | 15 | 9327 |
| r1-b | publishers | Confluent.Kafka-confirmed-raw-linger0-batch-p16 | 51200 | 100 | 12 | 4 | 9346 |
| r1-b | publishers | Confluent.Kafka-confirmed-raw-fsync-batch-p16 | 51200 | 1 | 39 | 40 | 9362 |
| r1-b | publishers | Dekaf-confirmed-raw-p16 | 8192 | 100 | 39 | 42 | 9378 |
| r1-b | publishers | Dekaf-confirmed-raw-p64 | 51200 | 100 | 20 | 28 | 9421 |
| r1-b | publishers | Dekaf-confirmed-raw-linger5-batch-p16 | 8192 | 100 | 13 | 19 | 9452 |
| r1-b | publishers | Dekaf-confirmed-raw-linger5-batch-p16 | 51200 | 100 | 16 | 20 | 9459 |
| r1-b | publishers | NATS.JetStream-confirmed-raw-p16 | 8192 | 100 | 108 | 105 | 9508 |
| r1-b | publishers | NATS.JetStream-confirmed-raw-p64 | 8192 | 100 | 37 | 31 | 9545 |
| r1-b | publishers | NATS.JetStream-confirmed-raw-p64 | 51200 | 100 | 26 | 16 | 9552 |
| r1-b | endtoend | PrinczDispatcher-kafkadekaf-p16 | 8192 | 100 | 19 | 15 | 9722 |
| r1-b | endtoend | PrinczDispatcher-kafkadekaf-p16-batch | 8192 | 100 | 35 | 34 | 9736 |
| r1-b | endtoend | PrinczDispatcher-nats-p16-batch | 512 | 100 | 93 | 89 | 9757 |
| r1-b | endtoend | EricksonLopez | 512 | 100 | 8 | 9 | 9784 |
| r1-b | endtoend | MassTransit | 512 | 1 | 1 | 0 | 9821 |
| r1-b | endtoend | Wolverine-native | 8192 | 100 | 3 | 2 | 9844 |
| r2-head | producer | PrinczOneTrip | 8192 | 100 | 40 | 61 | 11330 |
| r2-head | publishers | RabbitMQ.Client-confirmed-raw-p16 | 512 | 100 | 159 | 150 | 11808 |
| r2-head | publishers | RabbitMQ.Client-confirmed-raw-p16 | 8192 | 100 | 73 | 75 | 11815 |
| r2-head | publishers | RabbitMQ.Client-confirmed-raw-zerocopy-p16 | 8192 | 100 | 79 | 71 | 11834 |
| r2-head | publishers | RabbitMQ.Client-confirmed-raw-zerocopy-p16 | 51200 | 100 | 29 | 31 | 11841 |
| r2-head | publishers | RabbitMQ.Client-confirmed-raw-batch-p16 | 8192 | 100 | 39 | 56 | 11854 |
| r2-head | publishers | RabbitMQ.Client-confirmed-raw-zerocopy-batch-p16 | 51200 | 100 | 17 | 28 | 11879 |
| r2-head | publishers | RabbitMQ.Client-confirmed-raw-p64 | 512 | 100 | 247 | 261 | 11886 |
| r2-head | publishers | RabbitMQ.Client-confirmed-raw-p64 | 51200 | 100 | 8 | 23 | 11899 |
| r2-head | publishers | RabbitMQ.AMQP.Client-confirmed-raw-p16 | 51200 | 100 | 27 | 28 | 11918 |
| r2-head | publishers | Confluent.Kafka-confirmed-raw-p64 | 8192 | 100 | 31 | 32 | 11985 |
| r2-head | publishers | Confluent.Kafka-confirmed-raw-linger0-p16 | 51200 | 100 | 17 | 8 | 12010 |
| r2-head | publishers | Dekaf-confirmed-raw-linger5-batch-p16 | 8192 | 100 | 19 | 15 | 12131 |
| r2-head | publishers | Dekaf-confirmed-raw-linger5-fsync-batch-p16 | 8192 | 100 | 30 | 29 | 12150 |
| r2-head | publishers | Dekaf-confirmed-raw-linger5-fsync-batch-p16 | 51200 | 100 | 8 | 2 | 12157 |
| r2-head2 | producer | SlimMessageBus | 8192 | 100 | 11 | 10 | 13601 |
| r2-head2 | producer | Wolverine-native-publish-batched | 512 | 100 | 88 | 164 | 13661 |
| r2-head2 | producer | Wolverine-native-publish-batched | 8192 | 100 | 47 | 43 | 13668 |
| r2-head2 | publishers | RabbitMQ.Client-confirmed-raw-zerocopy-p16 | 8192 | 100 | 42 | 48 | 14066 |
| r2-head2 | publishers | RabbitMQ.Client-confirmed-raw-zerocopy-p16 | 51200 | 100 | 23 | 18 | 14073 |
| r2-head2 | publishers | RabbitMQ.Client-confirmed-raw-p64 | 8192 | 100 | 67 | 40 | 14122 |
| r2-head2 | publishers | RabbitMQ.Client-confirmed-raw-p64 | 51200 | 100 | 21 | 19 | 14129 |
| r2-head2 | publishers | Confluent.Kafka-confirmed-raw-p64 | 51200 | 100 | 19 | 28 | 14220 |
| r2-head2 | publishers | Confluent.Kafka-confirmed-raw-linger0-p16 | 8192 | 100 | 5 | 20 | 14233 |
| r2-head2 | publishers | Dekaf-confirmed-raw-p16 | 8192 | 100 | 11 | 28 | 14288 |
| r2-head2 | publishers | Dekaf-confirmed-raw-linger5-batch-p16 | 51200 | 1 | 992 | 403 | 14364 |
| r2-head2 | publishers | Dekaf-confirmed-raw-linger5-fsync-batch-p16 | 51200 | 100 | 7 | 12 | 14386 |
| r2-head2 | publishers | NATS.JetStream-confirmed-raw-p16 | 512 | 100 | 218 | 236 | 14411 |
| r2-head2 | publishers | NATS.JetStream-confirmed-raw-batch-p16 | 8192 | 100 | 111 | 82 | 14436 |
| r2-head2 | publishers | NATS.JetStream-confirmed-raw-batch-p16 | 51200 | 100 | 14 | 11 | 14443 |
| r2-head2 | publishers | NATS.JetStream-confirmed-raw-p64 | 8192 | 100 | 37 | 16 | 14456 |
| r2-head2 | endtoend | PrinczDispatcher-p64-batch | 8192 | 100 | 26 | 8 | 14541 |
| r2-head2 | endtoend | PrinczDispatcher-p64-delete | 8192 | 100 | 27 | 24 | 14568 |
| r2-head2 | endtoend | PrinczDispatcher-nats-p16-batch | 8192 | 100 | 41 | 40 | 14673 |
| r2-head2 | endtoend | MassTransit | 512 | 1 | 1 | 0 | 14730 |
| r2-head2 | endtoend | MassTransit | 8192 | 100 | 7 | 6 | 14740 |

## Data quality

- **Incomplete runs.** r1-a: no endtoend, inbox-first, inbox-duplicate; publishers 131 of 150 cells, no `environment.json`. r2-head: the same lanes missing; publishers 130 of 150 cells, no `environment.json`. r3-base-1327: 74 of 138 cells. `compare_results.py` skips a lane without `environment.json`, so `reports/r1-aa-compare.md` has no publisher baseline and `reports/r2-head-vs-base-compare.md` used r2-head2 alone for publishers (its recheck r2-head was ignored there), which is why its publisher "low" values can be higher than the pooled minimum in `r2-head-vs-base.csv` (e.g. Dekaf-confirmed-raw-p16 8192 B x 100: report 947,122 B, pooled minimum 943,890 B from r2-head).
- **`compare_results.py` invocations in the scripted runs failed** (`error: unrecognized arguments: .../r1-report.md` and `r2-report.md`); the two reports under `reports/` were generated afterwards with the right arguments.
- **Warm-up confound**: head warms up by time, both base trees by 50 operations (R2 and R3). Throughput differences in producer, publishers and endtoend mix library and harness.
- **Stale text**: the head build's publishers `environment.json` still says "50 warm-up operations per cell", which is no longer what the harness does.
- **Run order**: R3 ran before R1, R8 before both; the R1 noise floor is applied to runs made earlier in the day.
- **Host not idle**: the Windows session was woken and unlocked during r2-head2 (see Timeline). Docker Desktop on WSL2; one Kafka broker and one NATS server shared the host with PostgreSQL and RabbitMQ.
- **Kafka fsync rows are two-mode**: `Confluent.Kafka-confirmed-raw-fsync-batch-p16` at batch 100 reads either about 920 msg/s or 300 to 700 msg/s, by run (r1-b 51200 B: 327 median with a 293 to 926 range), and the batch-1 cells read 64 to 66 msg/s except r1-b (40 to 46) and r3-base-1327 (51). Cross-run comparisons of these rows say more about the disk than the client.
- **Container logs**: not checked; Docker Desktop was not running when this analysis ran, so `docker logs --since/--until` on `outbox-comparisons-nats` and `outbox-comparisons-kafka` could not be executed, and whether the containers were restarted since the runs is unknown.
- **No per-line timestamps** in `all.log`; failure times are reconstructed from file modification times and librdkafka's epoch stamps.
- **Not computed**: an A/A floor for endtoend and inbox (r1-a never reached them; base2/base drift is used instead); a base for R8 from an R8-style run (5 x 40); per-sample latency distributions for read, complete, process, publishers and inbox (those lanes do not write `SortedLatencyMilliseconds`, so the p50, max and bimodality columns are empty there and the "speed modes" check uses sample throughput only).
- **Payloads**: the inbox lanes record 468 B, the others 512, 8192 and 51200 B as configured. `boundary` strings are identical across runs for every cell (no cell changed its measurement boundary between base and head).
