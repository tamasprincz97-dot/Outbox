# Archived tracker and decision documents

These documents existed only on unmerged branches. They were copied to `main` on 2026-12-02 so the decisions and open
items in them survive if those branches are deleted. Each file starts with a note naming its source path, commit and
branch; the text after that note is unchanged. The open items they still hold are carried over into
[remaining-ideas.md](../performance/remaining-ideas.md#carried-over-from-the-2026-11-2225-trackers).

| File | What it holds | Source commit |
|---|---|---|
| [ideas-review-2026-11-22.md](ideas-review-2026-11-22.md) | First review of the performance ideas: Confluent `linger.ms`, and others | `3ace9ba` |
| [ideas-review-2026-11-22-second-pass.md](ideas-review-2026-11-22-second-pass.md) | Second pass: bounding the fresh claim by id, Server GC, and others | `3ace9ba` |
| [2026-11-22-review-fixes-and-perf-backlog.md](2026-11-22-review-fixes-and-perf-backlog.md) | The backlog plan: workstreams A to M, the K1 to K8 complexity cuts, owner measurements M1 to M8, owner decisions | `6aaa033` |
| [2026-11-14-overtake-wolverine-and-allocations.md](2026-11-14-overtake-wolverine-and-allocations.md) | The overtake plan with owner decisions O-1 to O-9 | `9408659` |
| [2026-11-23-dropped-items.md](2026-11-23-dropped-items.md) | Items dropped by earlier reviews, with reasons | `aad4fe8` |
| [2026-11-25-round3-open-items.md](2026-11-25-round3-open-items.md) | Open items after review round 3, and the rulings R-2, EF-2, M-3 | `aad4fe8` |

Two more documents came over from the same branches to the paths that other documents already cite:
[docs/2026-11-26-feature-gaps-and-interop.md](../2026-11-26-feature-gaps-and-interop.md) (`9ee4f31`, cited by the
release notes) and
[docs/performance/unmeasured-items-benchmark-guide.md](../performance/unmeasured-items-benchmark-guide.md) (`a8ae19d`,
cited by the results of 2026-11-27).

Not copied: `docs/handover-2026-11-22-review-round3.md` and the other handovers and work logs on
`origin/feat/health-checks` and `origin/bench/unmeasured-items-workstation-results`. Lead 1 is cited from the first of
them by path.

## Messaging library, earlier designs

Moved here on 2026-12-30, when the owner decided to build the full library. [The messaging library](../design/2026-12-30-messaging-library.md)
is the current design. These texts stay for their reasons and for the broker trials in the third one.

| File | What it holds |
|---|---|
| [2026-12-30-full-messaging-solution.md](2026-12-30-full-messaging-solution.md) | First draft: seven stages from a receive host to other brokers |
| [2026-12-30-messaging-runtime.md](2026-12-30-messaging-runtime.md) | Second draft: a receive runtime, five stages, eight gates |
| [2026-12-30-rabbitmq-inbox-host.md](2026-12-30-rabbitmq-inbox-host.md) | The review of both, with trials of RabbitMQ 4.4: settlement, clean stop, length limit, dead letters, moving a queue |
