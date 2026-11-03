# Handoff: beating Wolverine, and a fair benchmark

Written 2026-11-03 for an agent with no access to the original conversation. Everything here is either checked in this repository or marked as unverified.

## Goal

The owner asked how Princz.Outbox can beat Wolverine in every scenario, then asked for three things:

1. **Change 1:** give the dispatcher its own data source with `synchronous_commit=off`.
2. **Change 2:** raise the default publish parallelism from 4 to 64.
3. **Fair benchmark:** add Wolverine's real RabbitMQ sender and batch-write path to the comparison.

They also asked for the options to be tested and written up in a detailed document, committed with the code. **That document does not exist yet, and no final measurements have been run.** The README already links to its planned path, `docs/reviews/2026-11-03-wolverine-performance-options.md`, so that link is dangling until it's written.

## Repository and branches

- Repository: `tamasprincz97-dot/Outbox` (private), default branch `main`, still at the initial commit `b910f6a`.
- `codex/feature-outbox-reliability-performance`: the owner's open pull request, at `f294511`. **Leave this branch alone.** The owner agreed to do this work on a separate branch so the pull request stays as it is.
- `codex/feature-wolverine-fair-benchmarks`: this work, branched from `f294511`. Continue here.

Rules from the owner:

- Don't add Claude or Anthropic attribution to commits or pull request descriptions in this repository. They had earlier commits rewritten to remove it.
- Merging the pull request is the owner's job.
- Don't use keys or credentials belonging to other projects. Reading other repositories' credentials was refused earlier and must not be worked around.

## State of the work

This branch is **work in progress**. The owner moved the work to their client machine, so the workflow that was building and reviewing it on the VPS was stopped partway, before its review stage began. Nothing from it remains outside this branch.

| Item | State |
|---|---|
| Default parallelism 64 (`OutboxOptions.cs`) | Done, not independently reviewed |
| `dispatchDataSource` on `AddNpgsqlOutboxServices` | Done, not independently reviewed |
| README section "Faster dispatch commits" | Done, links to the missing document |
| Library tests (`OutboxDispatchDataSourceTests.cs`, a 64-in-flight test in `OutboxDispatcherContractTests.cs`) | Written. The full suite last reported 167 passed, 0 failed |
| Native Wolverine rows (`WolverineNativeAdapter.cs`) | Written, smoke-tested by the agent that wrote them, not reviewed |
| Async-commit rows | Written, final check not reported |
| Crash test (`CrashComparison.cs`, `--crash`) | Written, result not reported |
| `compare_results.py` reference rows, plus a test | Done, 22 checker tests pass |
| `benchmarks/Outbox.Comparisons/README.md` lane table, row guide, crash test | Updated. The builder was stopped before reporting, so check it against the code |
| `run-ci.sh` | Not changed. Rows are added inside existing lanes, so check the runtime against the 120 minute job limit |
| Adversarial review | **Not done** |
| Repeat measurements | **Not run** |
| Options document | **Not written** |

The harness compiled with 0 errors and the checker tests passed at the last commit. `Princz.Outbox.Test` last built, and its suite last passed, before the final harness edits, which did not touch the library or its tests. Rerun both.

### Checks the stopped builder never reported

- **`Wolverine-native-recovery`:** a smoke run at 50 ms and 100 ms polling failed the harness's duplicate check, and 250 ms ran. The benchmark README explains why: `RecoverOutgoingMessagesCommand` loads rows with no lock and these commands can overlap. Polling is now fixed at 500 ms to match the README, replacing a debug variable. A short run passed at that setting. The interval is in the clock, so this row's throughput mostly shows poll delay.
- **Crash test:** written and documented, with no results seen by the author of this handoff.
- **Async-commit rows:** written, final smoke results not seen.

## What the Wolverine rows mean

These come from the harness agent reading the WolverineFx source at tag `V6.59.1`. **No reviewer has confirmed them, so check them before publishing.** `benchmarks/Outbox.Comparisons/README.md` under "How the comparison stands" has the details and says which row answers which question. Treat `Wolverine-native-pass` as the fair row for a polling dispatcher.

| Row | Lane | Path |
|---|---|---|
| `Wolverine` | endtoend, read, complete | The old adapter over a shared MassTransit publisher. Kept so the base-commit comparison still works. It is not how Wolverine sends |
| `Wolverine-native` | endtoend | Publish enlisted in a caller transaction and committed before the clock, then flush. Solo mode. The code labels this send **unconfirmed** |
| `Wolverine-native-asynccommit` | endtoend | The same, with the store on an async-commit source and saves on the durable one |
| `Wolverine-native-confirmed` | endtoend | The flush under `ServerlessWithOutbox`, labelled as confirmed publishes then one batched delete |
| `Wolverine-native-pass` | endtoend | Rows with no owner, read, sent and deleted by one on-demand durability pass |
| `Wolverine-native-recovery` | endtoend | Rows with no owner, polled by the durability agent every 500 ms. The interval is in the clock |
| `Wolverine-native-publish`, `-publish-batched`, `-store-batch` | producer | One insert per publish, one multi-row insert on enlist, and UNNEST on its own connection |

Points the document must get right:

- **The hot path does no read.** `Wolverine-native` sends from memory after commit, while Princz reads rows back. They are different work, so disclose it.
- **Confirmed and unconfirmed sends differ.** Princz's RabbitMQ publisher waits for confirms. Compare it with the confirmed row when the question is equal delivery guarantees, and show the unconfirmed row as Wolverine's default.
- **Same consumer and queue.** Native rows publish to the same raw queue and consumer as `PrinczDispatcher-*`, which removes the old MassTransit overhead from the comparison.
- **`StoreBatch` has no caller transaction,** so it can't give the outbox guarantee on its own.

`compare_results.py` now leaves `Wolverine-native*` and `*-asynccommit` rows out of the "vs others" median. Without that, the extra rows would outvote the other libraries.

## Earlier measurements

These predate the changes. They come from 6 runs of identical code on the machine below, and show Princz against the **old** `Wolverine` adapter row. Treat them as the before picture only.

| Scenario | Princz vs Wolverine | Princz wins of 6 |
|---|---|---|
| End to end, batch 100, real dispatcher p4 / p64 | 2.76–4.21x / 10.94–11.18x | 6 |
| Inbox, repository, first delivery / duplicate | 2.64x / 1.56x | 6 |
| Inbox, consumer, first delivery | 1.52x | 6 |
| Saving, 8 KB, batch 100 | 1.30–1.56x | 4–5 |
| Reading, 512 B, batch 1 / batch 100 | 0.44x / 0.47x | 0 |
| Reading, 8 KB, batch 1 | 0.68x | 1 |
| Saving, 8 KB, batch 1 (Princz / Array / Copy / V2) | 0.76x / 0.75x / 0.50x / 0.84x | 0 / 0 / 1 / 3 |
| End to end, 512 B, batch 1 | 0.48–0.75x | 2 |
| Processing, 512 B, batch 100 | 0.54x | 1 |
| Completing, 512 B, batch 100 | 0.72x | 1 |
| Completing, 8 KB, batch 1 | 0.79x | not recorded |

Other rows were coin flips. Princz allocated less almost everywhere, for example 3.6 KB against 284 KB on read.

An earlier async-commit experiment used 2 runs of 3 samples × 10 iterations, msg/s, with async commit also applied to every library and to saving outside the clock. It shows direction only:

| Cell | Princz, sync on | Princz, sync off | Wolverine, sync on |
|---|---|---|---|
| Read 512 B / 1 | 137, 101 | 158, 104 | 210, 125 |
| Read 512 B / 100 | 11959, 5665 | 8627, 10360 | 13907, 21859 |
| Read 8 KB / 1 | 55, 115 | 170, 612 | 237, 118 |
| Read 8 KB / 100 | 2316, 1459 | 5050, 3638 | 3198, 4255 |
| Complete 512 B / 1 | 121, 100 | 200, 152 | 190, 70 |
| Complete 512 B / 100 | 14754, 10461 | 13172, 20352 | 13500, 20357 |
| Complete 8 KB / 1 | 124, 145 | 261, 727 | 127, 117 |
| Complete 8 KB / 100 | 6703, 3720 | 22781, 18579 | 7805, 7447 |

So async commit helps at 8 KB and on most completion cells. Reading 512 B stays behind, because a leased `UPDATE` can't beat a plain `SELECT`.

Options discussed and **not** being built now: a single-dispatcher read mode using an advisory lock and a plain `SELECT` (the only idea likely to close the 512 B read gap), delete on complete, compression or storage changes for single 8 KB saves, and a dispatcher fast path.

## Remaining steps

1. Check the benchmark README and every `limitations` string against the code. Smoke-test every new row and `--crash`.
2. Run an independent review of the diff against `f294511`. Look at clock boundaries, leaks between rows on the shared queue, unbounded waits, crash-test accounting, and library safety at 64 in flight: outage detection, channel close and republish, and the "hanging messages look like an outage" comment in `OutboxDispatcher.cs`. Confirm no write that must be durable goes through `dispatchDataSource`. Also confirm the parameter isn't silently ignored when an `IOutboxStore` is already registered, because registration uses `TryAdd`.
3. Run the full test suite, and `python3 benchmarks/Outbox.Comparisons/test_compare_results.py`.
4. Run the full lanes repeatedly, at least 5 times, with nothing else running. Use the crash test for the durability tradeoff: acknowledged saves must never be lost, and the number of forgotten completions is what async commit costs.
5. Write `docs/reviews/2026-11-03-wolverine-performance-options.md`: method, environment, per-option results with spread and win counts, crash results, tradeoffs, which row answers which question, and a recommendation. Don't claim "beats Wolverine" for any close row.
6. Commit and push to this branch. Pushing doesn't start the benchmark workflow, which runs on pull requests, on `main`, weekly and by manual dispatch. GitHub runner results are the real check, so ask the owner about opening a pull request.

## Running it

The VPS paths don't apply on the client machine. The harness needs the .NET 10 SDK, Docker, Python 3, and these two containers. `run-ci.sh` is bash, and the README's older commands are PowerShell.

```bash
docker run -d --name outbox-comparisons-pg -e POSTGRES_PASSWORD=outbox_compare -e POSTGRES_DB=outbox_compare -p 127.0.0.1:55432:5432 postgres:17-alpine
```

```bash
docker run -d --name outbox-comparisons-rabbit -e RABBITMQ_DEFAULT_USER=compare -e RABBITMQ_DEFAULT_PASS=compare -p 127.0.0.1:55672:5672 rabbitmq:4-alpine
```

```bash
bash benchmarks/Outbox.Comparisons/run-ci.sh artifacts/comparison-results
```

```bash
python3 benchmarks/Outbox.Comparisons/compare_results.py artifacts/comparison-results artifacts/comparison-results/report.md
```

```bash
dotnet test Princz.Outbox.Test
```

Filter rows with `OUTBOX_COMPARISON_LIBRARIES`, for example `Wolverine-native,PrinczDispatcher-p64`. The crash mode kills and restarts the named PostgreSQL container, so only point it at the disposable one. Its command is in the benchmark README.

## Measurement environment

Earlier numbers came from a KVM VPS with 4 virtual CPUs (AMD EPYC) and 7.8 GB of RAM. The client, PostgreSQL and RabbitMQ share those CPUs, and the host is noisy, so close rows couldn't be settled there. Results from a different machine can't be mixed with those numbers, so rerun every row on one machine and record its specification. Compare throughput only within one run. In CI, allocations are the only gate, because throughput moved too much on identical code to judge. A previous attempt at a throughput rule raised false alarms, and a stricter one missed a planted 3x slowdown.

## Files to read first

- `Princz.Outbox/Outbox/BackgroundService/OutboxDispatcher.cs`
- `Princz.Outbox/Outbox/BackgroundService/ServiceCollectionExtensions.cs`
- `Princz.Outbox/Outbox/Storage/NpgsqlOutboxStore.cs`
- `benchmarks/Outbox.Comparisons/WolverineNativeAdapter.cs`
- `benchmarks/Outbox.Comparisons/BrokerComparison.cs`
- `benchmarks/Outbox.Comparisons/CrashComparison.cs`
- `benchmarks/Outbox.Comparisons/README.md`
- `benchmarks/Outbox.Comparisons/compare_results.py`
