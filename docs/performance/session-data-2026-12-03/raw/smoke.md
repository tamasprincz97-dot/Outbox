# Micro items: arms interleaved in one process (time only: this host exposes no CPU counters)

Per arm: the median of the per-block ratio arm / Control, with the 10th to 90th percentile in brackets. Below 1 is less than Control. Per-operation absolute medians follow the ratios. Bytes are the process's. Gen0/block is the mean number of gen0 collections inside a measured block (the runner collects fully between blocks, so each block starts from an empty gen0).

Verdict, on time: faster or slower when ahead (behind) in at least 90% of the blocks by a median of at least 5% or twice the A/A arm's (ControlAgain) median distance from 1, whichever is larger. Every arm runs in the same process, so a process's speed mode and the host's drift fall on all of them alike.

## P06_SendLock Waiters=0

Source: `/tmp/claude-0/-home-user-Outbox/92fc1ecb-ddb2-58f1-889e-d5f44bde65d8/scratchpad/smoke.csv`, 5 blocks.

| Arm | Time ratio | ns/op | B/op | Gen0/block | Verdict |
| --- | --- | --- | --- | --- | --- |
| Control | 1 | 60.3 | 1.1 | 0.00 |  |
| ControlAgain | 0.980 (0.897 to 1.290) | 63.4 | 1.1 | 0.00 |  |
| ProtoPromiseAsyncLock | 0.555 (0.542 to 0.601) | 33.9 | 1.1 | 0.00 | faster (44.5%, ahead in 100% of blocks; needs 5.0%) |
| Semaphore | 0.820 (0.700 to 0.921) | 49.4 | 1.1 | 0.00 | faster (18.0%, ahead in 100% of blocks; needs 5.0%) |

## P06_SendLock Waiters=15

Source: `/tmp/claude-0/-home-user-Outbox/92fc1ecb-ddb2-58f1-889e-d5f44bde65d8/scratchpad/smoke.csv`, 5 blocks.

| Arm | Time ratio | ns/op | B/op | Gen0/block | Verdict |
| --- | --- | --- | --- | --- | --- |
| Control | 1 | 2,350.4 | 1.2 | 0.00 |  |
| ControlAgain | 0.997 (0.957 to 1.157) | 2,373.2 | 1.2 | 0.00 |  |
| ProtoPromiseAsyncLock | 0.613 (0.586 to 0.634) | 1,401.1 | 1.1 | 0.00 | faster (38.7%, ahead in 100% of blocks; needs 5.0%) |
| Semaphore | 0.586 (0.573 to 0.627) | 1,407.5 | 1,321.1 | 0.00 | faster (41.4%, ahead in 100% of blocks; needs 5.0%) |

