# Handover 2026-11-20: interop Task 6 done, D1 to D4 decided, Tasks 1 to 5 and 7 are next

This handover records the state at `c655f39`. This file stands without the conversation that wrote
it. It says where the branch stands, what the owner still has to answer, and what to do next.

The [continuation status](superpowers/plans/2026-11-19-interop-steps-4-to-6.md#continuation-on-2026-11-20)
records the work after c655f39.

- Design (binding): `docs/superpowers/specs/2026-11-18-masstransit-wolverine-interop-design.md`.
- Plan: `docs/superpowers/plans/2026-11-19-interop-steps-4-to-6.md`. Its tasks and their tests are the work list.
- Earlier handovers, for detail only: `docs/handover-2026-11-19-interop-prework.md` (the review and its fixes),
  `docs/handover-2026-11-19-interop-step3.md` (step 3 and section 5a).
- Branch: `feat/masstransit-wolverine-interop`, in the worktree `Outbox-wt/interop`. No pull request is open.

## 1. Branch state at `c655f39`

| Commit | Content | On the remote |
|---|---|---|
| `299e828` | The step 3 handover and the first plan. | yes |
| `243994c` | The review fixes, `OutboxWireCache<TWire>`, the corrected plan. | no |
| `2bae26a` | The pre-work handover. | no |
| `2a7bf51` | The owner's handover for the skills research (not library work). | no |
| `c655f39` | Task 6, the decisions D1 to D4, this handover. | no |

The branch is four commits ahead of `origin`. The owner pushes: a session cannot sign in to GitHub on this machine. The
working tree is clean after this commit, which holds:

| File | Change |
|---|---|
| `Princz.Outbox.Transport.MassTransit/Outbox/BackgroundService/MassTransitOutboxPublisher.cs` | Task 6: the trace. |
| `Princz.Outbox.Test/TestCases/MassTransitOutboxPublisherTests.cs` | New, 7 cases. |
| `docs/performance/release-notes.md`, `README.md` | Task 6 entries. |
| `docs/superpowers/plans/2026-11-19-interop-steps-4-to-6.md` | Task 6 ticked, type id 9811, D1 to D4 decided. |
| `docs/handover-2026-11-19-interop-prework.md` | Two notes that point forward to this state. |
| `docs/handover-2026-11-20-interop-task6.md`, `CLAUDE.md` | This handover and its line. |

## 2. What was done since the pre-work handover

### Task 6: `MassTransitOutboxPublisher` (design section 7, plan Task 6)

- **Trace.** A MassTransit consumer now continues the trace stored with the row. It needed two parts, and the test
  shows why:
  - The publish pipe sets the `MT-Activity-Id` header from the stored traceparent. This is the header that is sent
    when the host has no listener on MassTransit's activity source.
  - The publish runs inside an activity whose parent is the stored trace. With a listener, MassTransit runs the pipe
    first and then replaces the header with its own send activity, which takes its trace from `Activity.Current`.
  - A malformed traceparent is left out (`TraceParentUtf8.TryParse`), as the dispatcher does.
- **Outage: no code changed.** The design expected an exception to catch. MassTransit 8.5.12 throws none. With a broker
  stopped during a publish, and with a bus that never connected, the publish waits until its token ends it (seen with a
  30-second token). The dispatcher counts the `OperationCanceledException` at its deadline as an outage and spends no
  retry, as before. The tests pin both cases.
- **A failure that is no outage** (a message MassTransit cannot serialize, `SerializationException`) still throws and
  the dispatcher charges it.
- **Cost:** about 464 B more per row that has a traceparent (328 B the activity, 136 B the header text), counted with
  `GC.GetAllocatedBytesForCurrentThread` on the workstation. Not a benchmark. A row without a traceparent pays nothing
  more.
- **Limit, marked `ponytail:` in the code:** the activity has no source, so no exporter records it. With a listener,
  MassTransit's send span names a parent span that the backend does not have. The trace id is right.

### Decisions D1 to D4

The owner decided all four on 2026-11-19, each as the plan's default. No task waits for a decision any more.

| # | Decision |
|---|---|
| D1 | All four test packages may be added, to `Directory.Packages.props` and the test project only: `WolverineFx.RuntimeCompilation` 6.59.1, `MassTransit.Kafka` 8.5.12, `WolverineFx.Kafka` 6.59.1, `WolverineFx.Nats` 6.59.1. |
| D2 | For a format destination, an outage wins over `Failed`. Only "this destination is gone" is `Failed`. |
| D3 | Confluent, missing topic with default settings: document it, change no client setting. |
| D4 | Dekaf, a topic not seen yet with all brokers down: treat as missing for a flagged message, with a `ponytail:` comment and a release-note line. |

## 3. Verification

| Check | Result |
|---|---|
| Solution build (`dotnet build Princz.Outbox.sln -c Release -nologo -v q`) | 0 errors |
| `MassTransitOutboxPublisherTests` | 7 of 7 |
| With `OutboxWorkerRegressionTests`, `MessageIdentityTests`, `BrokerOutageTests`, `PayloadFormatTests`, `OutboxDispatchContractTests`, `PackageBoundaryTests`, `InboxIdempotencyTests` | 69 of 69 |

The two trace cases failed before the fix, each for the right reason: the consumer's trace id was not the stored one.

Not run, not checked: the whole suite on either layout after Task 6, any benchmark, the harness builds (no member they
use changed), CI on any of the unpushed commits. The last whole-suite runs are those of `243994c`: SingleTable
1287 of 1287; Split 1250 of 1287, where all 37 failures were one AMQP 1.0 class whose broker container stopped, and
that class passed 38 of 38 alone.

## 4. Open for the owner

1. **Push.** Four commits are not on the remote.
2. **How to run the next tasks.** The session asked and got no answer yet: subagents in worktrees of their own (each
   commits on a branch of its own, so the owner has to allow those commits and the merge), or inline, one by one, with
   no commit until asked.
3. **Design section 7** says a lost connection is charged as `Failed` through this publisher. That could not be
   reproduced (section 2). The design text is the owner's; it was left as it is, and the release notes carry the finding.
4. **No comparison row measures the trace cost.** The publishers lane sends rows without a traceparent through
   `MassTransitOutboxPublisher`. A traced row would show the 464 B; the owner decides whether it is worth a row.
5. **Still open from the pre-work handover:** delete `Found` in `RabbitMqOutboxPublisher` or keep it; the envelope's
   `sentTime` clamp where the first plan said `Rejected`; the push; the micro items `I01` and `I02` on CI.

## 5. Next steps, in order

1. The owner answers item 2 above.
2. Plan Tasks 1, 2, 3 and 5. They are independent of each other. Each task's files, tests and expected first failure
   are in the plan. Type ids per task are in the plan's table.
   - Task 1: Wolverine end-to-end tests on RabbitMQ 0.9.1 (adds `WolverineFx.RuntimeCompilation`).
   - Task 2: the AMQP 1.0 publisher honours `WireFormats`.
   - Task 3: the Confluent Kafka publisher honours `WireFormats`.
   - Task 5: the NATS publisher honours `WireFormats`.
3. Task 4 (Dekaf) after Task 3: both change `KafkaClientMessageBenchmark.cs`.
4. Merge when worktrees were used. Then the coordinator applies the shared files once: `release-notes.md`, `README.md`,
   `options.md`, `ITEMS` in `benchmarks/Outbox.Micro/micro.py` (`I03` to `I06`), `Directory.Packages.props`,
   `Princz.Outbox.Test.csproj`. Then the whole suite on both layouts. This closes design steps 4 and 5.
5. Task 7: the new package `Princz.Outbox.Transport.Wolverine`. Then the whole suite again.
6. Task 8: the smaller leftovers, when a task touches the file or the owner asks.
7. The owner runs the micro items on CI. Until then every performance entry is "not measured".

## 6. What the next agent needs to know

### Changing C# on this machine

A formatter hook runs after the Edit and Write tools on a `.cs` file and rewrites lines the change did not touch (it has
removed a parameter and turned public types internal). Change C# through a script and read `git diff` afterwards.
Markdown and Python files are safe with the normal tools. The script of this session lived in a scratch folder that is
gone with the session; this is all of it:

```python
"""Usage: python patch.py <spec.py>. The spec defines ROOT and EDITS = [(path, old, new), ...] with \n newlines.
A path with old == None is created (or replaced) with new."""
import importlib.util, pathlib, sys

spec = importlib.util.spec_from_file_location("spec", sys.argv[1])
module = importlib.util.module_from_spec(spec)
spec.loader.exec_module(module)
root = pathlib.Path(module.ROOT)
failed = False
for path, old, new in module.EDITS:
    file = root / path
    if old is None:
        file.write_bytes(new.replace("\n", "\r\n").encode("utf-8"))
        continue
    raw = file.read_bytes()
    bom = raw.startswith(b"\xef\xbb\xbf")
    text = raw.decode("utf-8-sig")
    newline = "\r\n" if "\r\n" in text else "\n"
    old, new = old.replace("\n", newline), new.replace("\n", newline)
    if text.count(old) != 1:
        print(f"FAILED  {path}: old text found {text.count(old)} times")
        failed = True
        continue
    file.write_bytes((b"\xef\xbb\xbf" if bom else b"") + text.replace(old, new).encode("utf-8"))
sys.exit(1 if failed else 0)
```

### Test facts learned in Task 6

- **Type id 1** (`ProductAddedEvent`) is registered by the database fixtures. A class without one registers it itself:
  `MessageTypeHelper.Add(TestDataFactory.ProductAddedEventTypeId, typeof(ProductAddedEvent))`. The call is safe to repeat
  for the same type. Without it every publish is `UnknownType`.
- **`TestDataFactory.OutboxJsonSerializerOptions`** uses a source-generated context that knows the existing test
  contracts only. A test with a new contract uses `JsonSerializerOptions.Default`.
- **`PausableTcpProxy.Pause()`** still forwards the read it was in. One more write can get through, so loop until a
  publish does not complete (`ABrokerStoppedWhileAPublishAwaitsItsConfirm_WaitsForTheCallersDeadline` shows it).
- **Test collections do not run in parallel** (`xunit.runner.json`), so an `ActivityListener` in one class does not
  reach another class's test.
- **A listener is process-wide.** To have a consumer activity but no producer activity in one process, refuse
  `ActivityKind.Producer` in the listener's `Sample` callback.
- **An outage test that expects a wait** watches the publish for a few seconds, then cancels and expects
  `OperationCanceledException`. An outage exception would arrive earlier and fail it.

### Rules of the repository that bit

- Commit only when the owner asks, one commit, explicit paths, no AI attribution lines. Push only when asked.
- Type ids: `MessageTypeHelper` is process-wide and throws for a second type on one id. In use: 9301, 9501, 9701 to 9704,
  9721 to 9727, 9731 to 9733, 9741, 9742, 9811. Ranges per task are in the plan.
- The whole suite takes 18 to 21 minutes per layout on this machine. Run it in the background. Do not build while a
  `dotnet test --no-build` run is going: the build overwrites the DLLs under test.
- A task that runs in parallel with others does not edit the shared files of step 4 above. It returns the text and the
  package lines in its report.
- Benchmarks longer than about a minute are the owner's to start. Docker: only containers named `outbox-*`.
- No publisher calls the registry itself. Each creates one `OutboxWireCache<TWire>` and calls `TryGet` per message
  (`RabbitMqOutboxPublisher.TryWire` is the pattern).
