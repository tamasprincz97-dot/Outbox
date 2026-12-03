# Comparison with other outbox libraries (2026-11-11)

`benchmarks/Outbox.Comparisons` runs the released packages of other libraries, not rewrites of them, against the same
PostgreSQL and RabbitMQ. This is its producer lane and its broker lane on the current code, with DotNetCore.CAP added to the
producer lane.

Versions: MassTransit 8.5.12 (EF Core bus outbox), WolverineFx 6.59.1, DotNetCore.CAP 10.0.2,
SlimMessageBus.Host.Outbox.PostgreSql 3.5.0, EricksonLopez.Outbox.Storage.PostgreSql 3.0.0. Princz.Outbox is the local
working tree of 2026-11-11 (`45bf50f` plus the local performance work), not the current packages.

Status (2026-11-15): a dated record. The `CAP` row is in the harness; the harness pins MassTransit 8.5.12, and
its broker lane changed since. Nothing here is re-measured on the current code.

Status (2026-12-02): the workstation's OS and CPU were not recorded for these runs, so every time and throughput column below is a lead only ([benchmark-rules.md](benchmark-rules.md)); allocation columns stand.

## How to read it

These are local measurements on one shared workstation. They say how the rows behaved here, in these two lanes. They are
not a claim that one library is faster than another in general: the libraries store different things (MassTransit and
Wolverine write a full envelope and their own state), offer different guarantees and have features this lane does not
exercise. The rows of one table can be compared with each other; a row cannot be compared with another table's rows.

Row names:

- `PrinczArray` is the default writer. `Princz` is the Batch writer, `PrinczCopy` binary COPY, `...OneTrip` the
  `CommitWithInsert` option (insert and commit in one round trip).
- `Wolverine` uses its storage API inside the caller's transaction. `Wolverine-native-*` rows go through its message bus.
- `CAP` is CAP's storage call (`IDataStorage.StoreMessageAsync`) inside the caller's transaction, with the headers its
  publisher writes. CAP is not started, so it sends nothing.
- `MassTransit` runs its real scoped publish pipeline with the EF Core bus outbox.

## Producer lane: what a business transaction pays

One producer, one transaction after another: open, store the messages through the library, commit. PostgreSQL with
`fsync` and `synchronous_commit` on. Medians of 5 samples of 40 transactions; the library order rotates per sample.
Allocation is process-wide managed bytes per transaction.

With one message per commit every row is limited by the commit itself (about 1.5 ms), so the rates are close and the
allocation column is what differs. With 100 messages per commit the storage call decides.

**512-byte payload, 1 message per commit**

| Row | Messages/s, median | Min to max | Commit p95, ms | Allocated per commit |
|---|---:|---:|---:|---:|
| PrinczOneTrip | 850 | 813 to 870 | 1.30 | 2,400 B |
| Wolverine-native-store-batch | 795 | 763 to 816 | 1.38 | 9,360 B |
| PrinczArrayOneTrip | 795 | 773 to 806 | 1.53 | 3,000 B |
| Princz | 682 | 659 to 696 | 1.57 | 2,678 B |
| Wolverine-native-publish-batched | 668 | 643 to 678 | 1.67 | 11.2 kB |
| CAP | 667 | 616 to 680 | 1.71 | 8,390 B |
| Wolverine | 664 | 648 to 682 | 1.67 | 10.3 kB |
| SlimMessageBus | 663 | 643 to 677 | 1.65 | 8,797 B |
| Wolverine-native-publish | 651 | 642 to 665 | 1.67 | 11.3 kB |
| EricksonLopez | 645 | 607 to 657 | 1.80 | 6,376 B |
| PrinczArray | 640 | 625 to 668 | 1.67 | 3,311 B |
| PrinczCopy | 543 | 527 to 556 | 1.97 | 3,406 B |
| MassTransit | 341 | 316 to 358 | 3.41 | 117.2 kB |

**512-byte payload, 100 messages per commit**

| Row | Messages/s, median | Min to max | Commit p95, ms | Allocated per commit | Per message |
|---|---:|---:|---:|---:|---:|
| PrinczArrayOneTrip | 51,908 | 48,756 to 52,924 | 2.58 | 6,979 B | 70 B |
| PrinczOneTrip | 43,323 | 38,304 to 46,685 | 2.93 | 55.9 kB | 572 B |
| PrinczCopy | 42,244 | 41,017 to 43,379 | 2.91 | 22.8 kB | 233 B |
| PrinczArray | 41,557 | 38,465 to 44,759 | 2.85 | 7,242 B | 72 B |
| Wolverine-native-store-batch | 38,969 | 35,085 to 45,860 | 3.07 | 314.8 kB | 3,223 B |
| Princz | 38,796 | 36,055 to 39,169 | 3.15 | 56.1 kB | 574 B |
| Wolverine-native-publish-batched | 29,053 | 26,751 to 30,368 | 4.12 | 767.8 kB | 7,862 B |
| Wolverine | 28,932 | 28,063 to 31,517 | 3.89 | 730.7 kB | 7,483 B |
| EricksonLopez | 25,453 | 16,259 to 25,713 | 4.63 | 91.4 kB | 936 B |
| MassTransit | 7,833 | 7,556 to 8,010 | 15.79 | 3,531.9 kB | 35.3 kB |
| CAP | 2,463 | 2,438 to 2,494 | 43.03 | 613.2 kB | 6,279 B |
| Wolverine-native-publish | 2,438 | 2,432 to 2,487 | 43.11 | 998.1 kB | 10,221 B |
| SlimMessageBus | 2,379 | 2,272 to 2,432 | 44.82 | 565.9 kB | 5,795 B |

**8192-byte payload, 1 message per commit**

| Row | Messages/s, median | Min to max | Commit p95, ms | Allocated per commit |
|---|---:|---:|---:|---:|
| PrinczOneTrip | 780 | 679 to 788 | 1.52 | 2,404 B |
| PrinczArrayOneTrip | 758 | 645 to 791 | 1.49 | 3,000 B |
| Wolverine-native-store-batch | 678 | 605 to 730 | 1.74 | 31.7 kB |
| Princz | 621 | 440 to 640 | 1.94 | 2,627 B |
| Wolverine | 618 | 578 to 641 | 1.87 | 32.7 kB |
| SlimMessageBus | 614 | 604 to 631 | 1.83 | 16.0 kB |
| CAP | 613 | 591 to 641 | 1.95 | 23.2 kB |
| PrinczArray | 607 | 525 to 628 | 1.97 | 3,288 B |
| EricksonLopez | 599 | 551 to 614 | 2.05 | 13.7 kB |
| Wolverine-native-publish-batched | 591 | 516 to 626 | 1.88 | 33.6 kB |
| Wolverine-native-publish | 576 | 510 to 632 | 1.99 | 33.7 kB |
| PrinczCopy | 524 | 521 to 554 | 2.06 | 3,388 B |
| MassTransit | 369 | 321 to 386 | 3.19 | 127.1 kB |

**8192-byte payload, 100 messages per commit**

| Row | Messages/s, median | Min to max | Commit p95, ms | Allocated per commit | Per message |
|---|---:|---:|---:|---:|---:|
| PrinczOneTrip | 13,190 | 11,069 to 15,167 | 8.99 | 55.9 kB | 572 B |
| Princz | 12,817 | 10,709 to 13,602 | 9.63 | 80.1 kB | 820 B |
| PrinczCopy | 10,475 | 8,616 to 10,738 | 11.40 | 35.6 kB | 364 B |
| PrinczArrayOneTrip | 10,353 | 9,346 to 10,660 | 11.24 | 7,196 B | 72 B |
| PrinczArray | 9,576 | 8,588 to 10,418 | 11.97 | 7,241 B | 72 B |
| Wolverine | 8,967 | 8,476 to 9,455 | 13.29 | 2,981.1 kB | 29.8 kB |
| Wolverine-native-publish-batched | 8,749 | 6,824 to 9,322 | 13.80 | 3,018.0 kB | 30.2 kB |
| Wolverine-native-store-batch | 7,415 | 7,188 to 7,937 | 14.93 | 2,564.6 kB | 25.6 kB |
| EricksonLopez | 6,976 | 6,371 to 7,339 | 15.89 | 841.4 kB | 8,615 B |
| MassTransit | 4,313 | 3,957 to 4,366 | 30.12 | 5,043.3 kB | 50.4 kB |
| Wolverine-native-publish | 1,924 | 1,878 to 1,957 | 55.56 | 3,248.3 kB | 32.5 kB |
| CAP | 1,893 | 1,829 to 1,899 | 56.15 | 2,124.1 kB | 21.2 kB |
| SlimMessageBus | 1,888 | 1,782 to 1,892 | 57.04 | 1,315.9 kB | 13.2 kB |

Reading:

- **One message per commit** (the common case): the Princz rows allocate 2.4 to 3.4 kB per commit, the others 6 to
  33 kB, MassTransit about 120 kB. Rates differ by at most 30% between all rows except MassTransit, which takes about
  twice as long per commit. The fastest rows are the ones that save a round trip.
- **100 messages per commit**: the rows that send all rows in one statement (the Princz writers, Wolverine's batch
  calls, EricksonLopez) run at 25,000 to 52,000 messages/s at 512 B. CAP, SlimMessageBus and Wolverine's per-message
  publish send one insert per message and land near 2,400.
- **Large payloads favour the Batch writer over the Array writer** (12,817 against 9,576 messages/s at 8 kB), as E12
  found. The Array writer still allocates 72 B per message there.

## Broker lane: stored rows to a consumer

The rows are saved first, outside the clock. The clock then covers reading them from PostgreSQL, publishing to RabbitMQ,
recording completion durably and the arrival at a real consumer. Medians of 3 samples of 10 batches.

The rows do different work, and the harness marks it in each row's boundary:

- `PrinczDispatcher-p4` and `-p64` run the library's dispatcher with `RabbitMqOutboxPublisher` (publisher confirms,
  `PublishParallelism` 4 or 64). `-asynccommit` saves outcomes on a connection with `synchronous_commit=off`.
- `Princz`, `Wolverine`, `SlimMessageBus` and `EricksonLopez` use each library's read and complete calls, with one
  MassTransit publish per message, awaited in turn. They measure the storage calls around the same slow publish, which is
  why they sit together.
- `MassTransit` is its own EF Core delivery service.
- `Wolverine-native` sends through Wolverine's own RabbitMQ sender from memory after the commit, without reading the rows
  back and without waiting for confirms; `-confirmed` does the same with confirms and one batched delete. `-pass` stores
  rows without an owner and lets one durability pass read them, send them with confirms and delete them. Wolverine
  deletes a sent row; the others mark it.

**512-byte payload, batch of 100**

| Row | Messages/s, median | Min to max | Mean per batch, ms | Allocated per message |
|---|---:|---:|---:|---:|
| PrinczDispatcher-p64-asynccommit | 15,861 | 14,761 to 22,774 | 6.30 | 2,437 B |
| PrinczDispatcher-p64 | 14,075 | 8,563 to 16,474 | 7.10 | 2,452 B |
| PrinczDispatcher-p4 | 5,837 | 5,614 to 5,884 | 17.13 | 2,057 B |
| Wolverine-native-confirmed | 2,210 | 2,031 to 2,276 | 45.24 | 5,386 B |
| Wolverine-native-pass | 2,015 | 1,985 to 2,021 | 49.62 | 8,252 B |
| Wolverine-native-asynccommit | 1,969 | 1,950 to 1,985 | 50.79 | 8,296 B |
| Wolverine | 863 | 862 to 863 | 115.85 | 29.0 kB |
| Princz | 845 | 837 to 877 | 118.39 | 26.6 kB |
| SlimMessageBus | 843 | 838 to 868 | 118.60 | 27.2 kB |
| EricksonLopez | 842 | 842 to 853 | 118.73 | 27.1 kB |
| Wolverine-native | 818 | 818 to 834 | 122.20 | 8,241 B |
| MassTransit | 633 | 633 to 638 | 158.00 | 65.3 kB |

**512-byte payload, batch of 1**

| Row | Messages/s, median | Min to max | Mean per message, ms | Allocated per message |
|---|---:|---:|---:|---:|
| Wolverine-native-asynccommit | 1,788 | 1,672 to 1,792 | 0.56 | 9,346 B |
| Wolverine-native | 741 | 670 to 761 | 1.35 | 9,282 B |
| PrinczDispatcher-p64-asynccommit | 642 | 639 to 663 | 1.56 | 7,916 B |
| Wolverine-native-confirmed | 573 | 564 to 585 | 1.75 | 11.0 kB |
| PrinczDispatcher-p64 | 463 | 462 to 463 | 2.16 | 7,927 B |
| PrinczDispatcher-p4 | 429 | 420 to 441 | 2.33 | 8,746 B |
| Princz | 351 | 345 to 352 | 2.85 | 29.5 kB |
| Wolverine | 333 | 332 to 342 | 3.00 | 35.8 kB |
| SlimMessageBus | 263 | 259 to 264 | 3.80 | 34.2 kB |
| EricksonLopez | 240 | 215 to 242 | 4.18 | 36.1 kB |
| Wolverine-native-pass | 186 | 177 to 189 | 5.38 | 44.8 kB |
| MassTransit | 138 | 137 to 143 | 7.26 | 211.1 kB |

**8192-byte payload, batch of 100**

| Row | Messages/s, median | Min to max | Mean per batch, ms | Allocated per message |
|---|---:|---:|---:|---:|
| PrinczDispatcher-p64-asynccommit | 6,285 | 4,845 to 6,661 | 15.91 | 17.7 kB |
| PrinczDispatcher-p64 | 4,511 | 3,937 to 4,656 | 22.17 | 17.7 kB |
| PrinczDispatcher-p4 | 3,749 | 3,620 to 3,896 | 26.68 | 17.3 kB |
| Wolverine-native-confirmed | 2,065 | 2,041 to 2,131 | 48.43 | 20.3 kB |
| Wolverine-native-asynccommit | 1,917 | 1,917 to 1,932 | 52.17 | 23.1 kB |
| Wolverine-native-pass | 1,764 | 1,754 to 1,770 | 56.69 | 38.2 kB |
| Princz | 990 | 976 to 993 | 100.98 | 86.5 kB |
| Wolverine | 983 | 975 to 1,015 | 101.70 | 104.1 kB |
| SlimMessageBus | 983 | 973 to 989 | 101.72 | 94.8 kB |
| EricksonLopez | 933 | 916 to 941 | 107.18 | 94.8 kB |
| Wolverine-native | 806 | 786 to 811 | 124.14 | 23.1 kB |
| MassTransit | 695 | 679 to 738 | 143.96 | 147.8 kB |

**8192-byte payload, batch of 1**

| Row | Messages/s, median | Min to max | Mean per message, ms | Allocated per message |
|---|---:|---:|---:|---:|
| Wolverine-native-asynccommit | 1,646 | 602 to 1,648 | 0.61 | 24.0 kB |
| Wolverine-native | 718 | 700 to 739 | 1.39 | 24.0 kB |
| PrinczDispatcher-p64-asynccommit | 583 | 574 to 614 | 1.71 | 23.3 kB |
| Wolverine-native-confirmed | 544 | 540 to 557 | 1.84 | 25.9 kB |
| PrinczDispatcher-p64 | 410 | 406 to 417 | 2.44 | 23.2 kB |
| PrinczDispatcher-p4 | 401 | 363 to 418 | 2.50 | 23.3 kB |
| Princz | 398 | 381 to 401 | 2.51 | 89.2 kB |
| Wolverine | 369 | 359 to 374 | 2.71 | 111.4 kB |
| SlimMessageBus | 286 | 278 to 288 | 3.49 | 102.1 kB |
| EricksonLopez | 262 | 256 to 265 | 3.81 | 104.3 kB |
| Wolverine-native-pass | 186 | 177 to 189 | 5.38 | 75.4 kB |
| MassTransit | 159 | 159 to 161 | 6.27 | 302.8 kB |

Reading:

- **Batches of 100**: the Princz dispatcher with 64 publishes in flight delivered 14,075 messages/s at 512 B, with
  confirms and a durable completion. Wolverine's confirmed sender delivered 2,210 and MassTransit's delivery service 633.
- **One message at a time, Wolverine's own sender is faster** (741 and, with asynchronous commit, 1,788 messages/s
  against 463 and 642). It sends from memory after the commit, so it does not read the row back, and its first two rows
  do not wait for a broker confirm; its confirmed row (573) is still ahead of the Princz dispatcher (463). A single
  message costs the Princz dispatcher a read transaction, a confirmed publish and a saved outcome. Its row that reads
  stored rows, as the Princz dispatcher does, is `-pass` (186).
- **The allocation column in this lane includes the consumer** and the harness's own MassTransit receive endpoint, which
  is why it is far above E15's 347 B per message for the same publisher.
- The four rows that publish through MassTransit one message at a time (about 845 messages/s at 512 B) measure that
  publish, not their storage.

## What limits the result

- **One workstation, shared with Docker.** No run of either lane overlapped another benchmark, but the host has slow
  periods; the min to max columns show them (for example `PrinczDispatcher-p64`, 8,563 to 16,474).
- **Small samples**: 5 x 40 transactions in the producer lane, 3 x 10 batches in the broker lane. Enough for differences
  of 2x and more, not for the close rows.
- **One producer and one dispatcher, sequential.** Nothing here measures concurrency, contention or a backlog.
- **CAP's delivery is not measured.** CAP publishes from memory right after the commit and polls only for retries; the
  broker lane starts its clock from stored rows, so CAP has no row there.
- **Process-wide allocation** includes each library's background threads.
- **The harness changed in this run**: its message ids are UUIDv7 now and the broker lane's Princz rows keep them
  (before, those rows rewrote the ids and failed the lane's own identity check, so the lane had not run since ids became
  row ids). Results in `benchmarks/Outbox.Comparisons/results` predate that and are not comparable.

## Reproduce

Disposable PostgreSQL and RabbitMQ containers, as in `benchmarks/Outbox.Comparisons/README.md`; then:

```bash
dotnet run --project benchmarks/Outbox.Comparisons -c Release -- --samples 5 --iterations 40 --output <directory>
```

```bash
dotnet run --project benchmarks/Outbox.Comparisons -c Release -- --broker --samples 3 --iterations 10 --output <directory>
```

`OUTBOX_COMPARISON_LIBRARIES` selects rows by name; `CAP` is a producer-lane row.
