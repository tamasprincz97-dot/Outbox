# Handover 2026-11-22: second review of 977238d and of the perf ideas, with probes

Branch `feat/masstransit-wolverine-interop`. This session reviewed commit `977238d` (the review of the allocation pass, the
EF concurrency fix and the six perf ideas) and looked for ideas with more effect than those six. It changed no library
code, no test and no harness. Its output is this file and `docs/performance/ideas-review-2026-11-22-second-pass.md`.

## 1. Review of 977238d

What holds: the reverts, the fail-closed trace-parent hand-off, `IndexOfAnyInRange` in `OutboxErrorText.ForStorage`, and
the design of `FaultSave` in the EF interceptor (EF does skip `SaveChangesFailed` for a concurrency exception; the three
tests that failed before the fix show it).

Open findings, none fixed here:

1. **Wolverine: the id hand-off is not fail-closed (medium, latent).**
   `Princz.Outbox.Transport.Wolverine/Outbox/BackgroundService/WolverineOutboxPublisher.cs:66-85` gives the pooled
   `SendMetadata` back in the `finally` of `SendRaw`, before the send completes. Wolverine 6.59.1 calls `Configure`
   before its first await, so this is correct today. A version that called it later would read a holder that another
   send may have taken, and stamp that send's id on the envelope. The envelope id is the dedup key. The trace parent got
   a guard against exactly this in `977238d`; the id did not. No test that pins the synchronous call was found.
   Smallest fix: a flag that `Apply` sets, and return the holder to the pool only when it is set. The pool itself is
   not measured, and it saves one small object beside `Content.ToArray()` and two strings per send.
2. **N24 measures a copy, and its winning stream is synthetic (low).** `N24_KafkaPayloadReuse` copies the logic of
   `KafkaMessageScratch` into both arms, so the benchmark can drift from the shipped code. The kept change gains only
   for two strictly alternating lengths; N24's own Jitter stream, the JSON-like one, gains nothing. Either let the
   candidate arm call `KafkaMessageScratch`, or drop the second array. The cause cannot be removed: Confluent.Kafka
   2.16.0 has no produce call that takes an offset and a length (its package documentation has spans only on the
   deserializer side).
3. **N23 (low).** Each send completes on the calling thread before the wait is awaited. That is the best case for the
   pooled builders of the `WhenAny` arm, and it still lost, so the revert is safe. Once CI has confirmed it, the
   `WhenAny` arm and the ValueTaskSupplement reference of the benchmark project can go.
4. **EF interceptor: a faulted attempt can be finished as saved (low, from reading, no test).** After a concurrency
   exception the attempt stays, marked `Faulted`, until the context's next `AddPendingMessages`. If the next
   `SaveChanges` is answered by an earlier interceptor (`result.HasResult`), `SavingChanges` skips
   `AddPendingMessages`, EF skips the save and still calls `SavedChanges`, and `FinishSave(succeeded: true)` completes
   the ambient messages and removes the bound ones, although nothing was written. The attempt also stayed open before
   the fix, so the fix did not introduce this; it does not close it either. One branch in `SavingChanges` (end a
   faulted attempt when the result is already set) would.

## 2. Verdict on the six ideas of ideas-review-2026-11-22.md

They are honest and their verification is sound. Five of the six are small: 80 to 330 B or tens of nanoseconds per
message on paths that wait for round trips. Only idea 2 (the end-of-drain barrier) and idea 1 (linger) change latency.
The search read code; it did not start from a measured bottleneck, and it did not notice that E5 never produced data.

## 3. New ideas

`docs/performance/ideas-review-2026-11-22-second-pass.md` has the detail, the probe numbers and the SQL.

1. **Bound the fresh claim by id**, with an unbounded pass as the fallback. The claim walks every completed index
   entry that vacuum has not removed. Probe: 0.65 to 0.95 ms and 1,122 buffers in the index scan after 290,000
   completions without a vacuum; 4.6 to 5.1 ms and 7,796 buffers on every claim after 100,000 completions under a
   pinned horizon; 0.06 ms and 12 buffers with the bound in both states. Not the rejected watermark completion: the
   row state stays. Do idea 2 of the first report together with it, since both change when a lane reads.
2. **Profile the two unprofiled gaps** of the sample apps (publish 3.3 against 0.64 ms, save 2.1 against 0.41 ms)
   before more micro work.
3. **One row pair under Server GC**, to learn whether allocation gains turn into msg/s in a production host.
4. **Mark as processed and drop the inline payload**: a lead with a mixed result (62% fewer WAL record bytes, 93% less
   heap growth, but full-page images took the WAL saving back in the probe). Not a recommendation.

Refuted by probe: saving by `ctid` instead of by id (at most about 0.03 ms per 100 rows). It is in the refuted list of
the first report.

## 4. What was run and what was not

- Run: `OutboxInterceptorLifecycleTests` with `OUTBOX_TEST_LAYOUT=Split`, Release: 17 of 17 passed. This closes the
  Split gap of the previous handover for that class only.
- Run: three SQL probes against a PostgreSQL 17.11 container made for them and removed afterwards. Single runs on a
  workstation in use: buffer counts and WAL sizes are exact, times are leads.
- Not run: the whole suite on either layout, any harness, any BenchmarkDotNet class, any end-to-end measurement of the
  new ideas.
- Not checked: ideas 3 to 6 of the first report line by line; the EF finding of section 1 with a test.

## 5. Next steps

1. Owner: decide on the four findings of section 1. The first is the only one that touches a delivery guarantee.
2. Owner: decide whether the claim bound gets an implementation and an arm. The measurement is in section 1 of the
   second-pass report; its deterministic metric is shared buffers hit per claim.
3. Rerun E5, which is still without data, with or without the bound.
4. Still open from the previous handover: CI timing for N23 and N24 (`[benchmark-micro]`) and the e15 dispatch rerun.
