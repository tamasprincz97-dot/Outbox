# Remove the Cross-Batch Publish Limiter

**Status:** Implemented on 2026-11-07 in `perf: remove the cross-batch publish gate`.

## Goal and decision

Remove `OutboxPublishConcurrency` and the shared restriction on simultaneous broker publishes across overlapping batches. Keep `ConcurrentBatches` and keep limiting publishes inside each `OutboxDispatcher` with its existing `Parallel.ForAsync`.

`OutboxProcessorMaxParalleism` will become a **per-batch** limit. For one pipeline wave or drain, the normal upper bound will therefore be:

```text
ConcurrentBatches * OutboxProcessorMaxParalleism
```

The property name stays unchanged for API compatibility. Concurrent broker publishing is supported already; this change removes pipeline-level coordination, not per-batch bounds.

## Behavioral consequences

- Multiple batches may publish concurrently up to the multiplied limit instead of the current single shared limit.
- More broker confirmations may be in flight. A broker stall or channel failure can consequently affect more messages and increase retry/duplicate volume.
- `PublishIsolatedAsync` will guarantee isolation only from sibling publishes in the same batch. Another batch may publish during that retry, so a shared-channel failure caused by another batch can be attributed to the retrying message. The current cross-batch poison-message isolation guarantee is intentionally dropped along with the coordinator.
- Database behavior does not change: batches retain independent scopes, transactions, row locks and outcome commits.

## Implementation steps

1. **Change dispatcher publishing.** In `OutboxDispatcher`, remove the nullable `OutboxPublishConcurrency` parameter and call `IOutboxPublisher.PublishAsync` or `PublishIsolatedAsync` directly for every batch. Preserve the existing per-batch parallel loop, sequential isolated-retry loop, cancellation, outcome classification and durable save behavior.
2. **Change pipeline construction.** In `OutboxPipeline`, stop creating and passing `OutboxPublishConcurrency`; simplify `RunBatchAsync` accordingly. Keep the existing overlapping batch scheduling and result/error aggregation. The single-batch fast path may remain because it avoids the outer parallel-wave machinery.
3. **Remove gate-only code.** Delete `OutboxPublishConcurrency`. Remove `OutboxPublishDeferredException`, its throw helper and the dispatcher catch only if no uses remain after the gate is gone; update the corresponding allocation/contract tests rather than retaining dead gate behavior.
4. **Update the option contract.** Revise `OutboxOptions` XML documentation so `OutboxProcessorMaxParalleism` is explicitly per batch and `ConcurrentBatches` states the multiplied upper bound. Update `README.md`, `docs/performance/options.md` and the release notes to describe the higher possible in-flight count, increased failure blast radius and batch-only retry isolation.
5. **Update concurrency tests.** Replace assertions for a global publish cap with assertions that overlapping batches retain independent ownership and may use their own per-batch limits. In particular, adapt `Pipeline_OverlapsBatches_RespectsGlobalConcurrencyAndOwnership` and `OverlappingBatches_EachHoldTheirOwnTransaction_WithinThePublishLimit` to the new contract.
6. **Update retry tests.** Keep a single-batch test proving that interrupted messages are retried without same-batch siblings. Remove the cross-batch `ConcurrentRetry` exclusion from `OverlappingBatches_RetryInterruptedRowsInIsolation`; add or adjust coverage so the batch-only isolation semantics are explicit.
7. **Verify.** Run the dispatcher, pipeline, RabbitMQ and row-lock ownership tests, then the full test suite and Release build. Confirm that the only intended behavioral changes are the multiplied publish bound and removal of cross-batch retry isolation.

## Acceptance criteria

- No shared publish semaphore or coordinator remains between batches.
- Each batch still has at most `OutboxProcessorMaxParalleism` ordinary publishes in flight and retries its interrupted messages sequentially.
- Tests demonstrate overlapping batches can exceed the old global cap without sharing database ownership.
- Documentation no longer describes `OutboxProcessorMaxParalleism` as a processor-wide total or promises cross-batch isolated retries.
- No changes to message durability, outcome commits, retry delays, cancellation deadlines or `ConcurrentBatches` scheduling.
