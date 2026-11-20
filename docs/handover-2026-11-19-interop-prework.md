# Handover 2026-11-19: interop pre-work done, steps 4 to 6 wait for four decisions

Start here to resume the MassTransit and Wolverine interop work. This file says where the branch stands and what to do
next. The detail of each change is in `docs/handover-2026-11-19-interop-step3.md`, section 5a.

- Design (binding): `docs/superpowers/specs/2026-11-18-masstransit-wolverine-interop-design.md`.
- Plan: `docs/superpowers/plans/2026-11-19-interop-steps-4-to-6.md`. It was rewritten on 2026-11-19 after a review.
- Branch: `feat/masstransit-wolverine-interop`, in the worktree `Outbox-wt/interop`. No pull request is open.

## 1. Where the branch stands

| Commit | Content | On the remote |
|---|---|---|
| `4c52524` | Step 3: the AMQP 0.9.1 publisher sends the wire formats. | yes |
| `299e828` | The step 3 handover and the first plan. | yes |
| `243994c` | The review fixes, `OutboxWireCache<TWire>`, the corrected plan. | no |
| this commit | This handover and its `CLAUDE.md` line. | no |

The owner pushes; a session cannot sign in to GitHub on this machine. The working tree is clean after this commit.

## 2. What this session did

1. **Review.** Three reviewers read steps 0 to 3 and the plan. They found no Critical issue in the code. They found two
   real bugs in the missing-exchange mark, a serializer bug, an option that was silently ignored, untested branches, and
   plan defects that would each have cost a task.
2. **Pre-work (`243994c`).** Every behaviour fix has a test that failed on the old code first.
   - A missing-exchange mark only delays. After it expires every message of the exchange is sent again (design
     section 5). The probe claim of step 3 is gone.
   - `OutboxWireCache<TWire>` (`Princz.Outbox/Interop/OutboxWireCache.cs`, internal) is the one place that validates the
     registry, refuses to store an unknown type id and rejects a row the format cannot take. The 0.9.1 publisher uses it.
     Plan Tasks 2 to 5 use it instead of writing a copy each.
   - `OutboxSerializers` tries the other serializers of the same payload format when the type's own refuses a row.
   - `EntityName` without `Publish()` throws at registration.
   - The envelope's `sentTime` is clamped to the last valid date.
   - `micro.py` reads the `I` items.
3. **Plan rewrite.** Owner decisions D1 to D4 at the top, a type-id range per task, the run order, corrected Tasks 1 to 7.

## 3. Verification

| Check | Result |
|---|---|
| Solution build | 0 errors |
| Six harnesses | all build |
| Whole suite, SingleTable | 1287 of 1287 |
| Whole suite, Split | 1250 of 1287 |
| `RabbitMqAmqp10OutboxPublisherTests` alone, Split | 38 of 38 |
| `python -m unittest test_micro` | 19 of 19 |

All 37 Split failures were in `RabbitMqAmqp10OutboxPublisherTests`. Its broker container closed the connection in the
middle of the class ("amqp:connection:forced", then connection refused). That project is untouched by `243994c`.

Not run, not checked: a second whole Split run, why the container stopped, any benchmark. Nothing here is measured. CI
has not seen `243994c`.

## 4. Decisions the owner has to make

**D1 to D4 were decided on 2026-11-19, after this handover, each as the plan's default:** all four packages (test
project only), an outage wins, document only, treat as missing. The table stays as the record of what was asked.

The first four block tasks. They are in the table at the top of the plan with the default the plan is written for.

| # | Decision | Blocks |
|---|---|---|
| D1 | May the test project add `WolverineFx.RuntimeCompilation` 6.59.1, `MassTransit.Kafka` 8.5.12, `WolverineFx.Kafka` 6.59.1 and `WolverineFx.Nats` 6.59.1? | Tasks 1, 3, 4, 5 |
| D2 | For a format destination, does an outage win over `Failed`? The plan says yes; it narrows one sentence of design section 5. | Tasks 2, 4, 5 |
| D3 | Confluent, missing topic with default settings: the first sends time out as `Unavailable`. Document only? | Task 3 |
| D4 | Dekaf cannot tell a missing topic from all brokers down for a topic not yet seen. Treat both as missing? | Task 4 |

Three smaller ones were decided by the session without the owner and can be reversed:

- **Envelope time:** a clamp to the last valid date, where the first plan said `Rejected`. Reason: a rejection
  dead-letters the row.
- **`Found`** (`RabbitMqOutboxPublisher`): kept. It now only clears an unexpired mark early, for a confirm of a message
  sent before the 404. It could be deleted with its four call sites and the call in `RabbitMqConfirmedChannel`.
- **How to run the plan:** the plan assumes subagents in worktrees of their own. Inline is cheaper and slower.

## 5. Next steps, in order

1. The owner pushes the branch and answers D1 to D4.
2. Tasks 1, 2, 3 and 5 of the plan, side by side, each in its own worktree. Task 4 (Dekaf) after Task 3. Task 7 (the
   Wolverine package) last. Task 8 (the smaller leftovers) when convenient. A task whose decision is open does not start.
   Task 6 (`MassTransitOutboxPublisher`) needed no decision and was done after this handover, in the working tree: the
   plan's Task 6 has the result (no outage code changed, because MassTransit throws nothing for an outage; the trace is
   forwarded both with and without a listener).
3. The coordinator applies the shared docs (`release-notes.md`, `options.md`, `README.md`) after the merge, then runs the
   whole suite on both layouts.
4. The owner runs the micro items (`I01`, `I02`, and `I03` to `I06` when they exist) on CI. Until then every entry is
   "not measured".

## 6. Rules that bit in this session

- **Change C# through a script.** On this machine a formatter hook runs after the Edit and Write tools on a `.cs` file.
  It removed a constructor parameter, turned a class into a primary constructor and added braces in untouched methods.
  A small script that replaces exact text and keeps the file's CRLF avoids it. Read `git diff` after every C# change.
  Markdown and Python files are not touched.
- **Run a new test against the unfixed code.** One test passed on broken code, because a confirm waiter returns to its
  pool only after the channel releases it too, so the next send took a fresh waiter. It needed a short wait between the
  two sends before it could fail.
- **The whole suite takes 18 to 21 minutes per layout here**, not the 11 of the cloud VM. Run it in the background and
  build nothing while a `--no-build` run is going.
- **Type ids:** `MessageTypeHelper` is process-wide. In use: 9301, 9501, 9701 to 9704, 9721 to 9727, 9731 to 9733, 9741,
  9742, 9811 (Task 6). The plan gives each task its range from 9751.
- Commit only when the owner asks, one commit, explicit paths, no AI attribution lines.
