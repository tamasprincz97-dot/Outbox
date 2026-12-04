# Session summary, 2026-12-03 (second compaction)

Repo `/home/user/Outbox`, branch `ccr-797285bf-fsu7qd`, PR #27 (tamasprincz97-dot/Outbox).

Standing rules:
- **Commit identity:** `git -c user.name="Tamás Princz" -c user.email=<owner email>`.
- **No AI attribution in commits or the PR body.** This is an owner rule for PR #27. The GitHub proxy re-appends a footer to the PR body; the owner deletes it by hand.
- **Subagents:** use cheap ones (Sonnet, medium effort), at the owner's request.
- **Tooling:** use roscli for C#. Run `docker-up` before `dotnet test`.
- **Production:** Linux, server GC.
- **Owner decisions:** do not implement any without the owner's go-ahead.
- **Stop hook:** it requires committing and pushing every change.

## Branch state (working tree clean, everything pushed)

| Commit | What |
|---|---|
| baeca30, db2aef9, 2feb4ef, 75ad15c | The squashed 4-commit PR history (library, benchmarks, samples, docs). CI green on 75ad15c. |
| 497df7a | N28 inbox consumer id cache and a string-free hash. CI green. |
| 4b4924b | The single-pass `OutboxErrorText.ForStorage`, capped prefixes, and `InboxConsumer` constructor checks. CI failed: `RabbitMqOutboxPublisherTests.BrokerClosedChannel_IsRecreatedAfterExchangeIsDeclared` expected "404" in the Outage text. |
| d46c09b | Fix: outages keep their full `Describe` text again (RabbitMQ, NATS, AMQP 1.0). Only a RabbitMQ Interrupted that is not alone uses `NameOf`. Release note corrected. The test passes locally. |
| 93e99f6 | **MarkProcessed is the default completion again.** It changes `NpgsqlOutboxServiceCollectionExtensions.Completion()`, the `NpgsqlOutboxStore._completion` field and the `NpgsqlOutboxSaveCommand` constructor default. Tests updated: registration compatibility, retention (now `DeleteMessage_LeavesNothingProcessed...`, which pins DeleteMessage), processor, dispatch contract, BYO DbContext, inbox end-to-end (they now assert rows are marked processed and assert the count). `OutboxDispatchDataSourceTests` pins DeleteMessage. The Billing sample pins DeleteMessage, because smoke.sh expects an empty billing outbox. Docs updated: guide, storage-layouts, monitoring, samples README, README quick start (cleanup is now required or the table grows), release notes. |
| e967621 | Gates: `Princz` and `PrinczDispatcher-p16` (MarkProcessed) are the required O3-complete and O3-endtoend rows again; the `-delete` rows are supporting. test_gates: 36 tests OK. Comparison texts corrected. |
| 683778e | README "Performance tuning" section, plus the completion section of options.md. |

- **CI on 683778e:** running at summary time. The CI runs on d46c09b, 93e99f6 and e967621 finished in under 2 minutes, which looks like superseded runs, not real passes.
- **Full local test run** (task bikid95l4, started on the MarkProcessed tree before the README commit): the output file was still empty, so it is still running. The previous full run, on 4b4924b, was 1,546 passed and 1 failed (the 404 test, since fixed). The 261 affected tests pass on the current code.

**Expected risk:** with MarkProcessed as the default, the required O3-complete gate will likely fail at 512 B. Quiet KVM: MarkProcessed 1.823 ms vs Wolverine 1.222 ms. Tell the owner if they ask about the gates.

## README "Performance tuning" (683778e)

Subsections:
- Overview table.
- What a 4-8 KB message looks like.
- Completion mode.
- Compression.
- Waking the dispatcher: poll, LISTEN/NOTIFY, WAL watcher. This replaced the old short section.
- Dispatch data source (No Reset On Close).
- Async dispatch commits.
- CommitWithInsert.
- ClaimWithSave.
- PublishParallelism and ConcurrentBatches.

Each has numbers by size with hosts, drawbacks, why the default is what it is, and an opt-in snippet. The API names were verified against the source.

Key facts measured this session (MassTransit 8.5.12 STJ, cloud VM, PostgreSQL 17 pglz):

| Bare JSON | Envelope | Stored |
|---|---|---|
| 844 B | 2,164 B | 848 B inline |
| 2,549 B | 4,859 B | 1,618 B inline |
| 4,806 B | 8,437 B | 2,757 B TOAST |
| 9,360 B | 15,631 B | 4,973 B TOAST |

- The outbox stores the bare message; the envelope is built at send time.
- The crossover between mark and delete is around 4.5 KB of bare JSON. Mark wins out of line; delete wins inline.

## Recommendations given to the owner (no code changed for these)

- **Async commits:** keep off. Gain is 1.1-1.4x on one Windows host. Duplicates follow a crash. It needs a separate dispatch data source.
- **CommitWithInsert:** keep off. Gain is 1.2-1.3x at one message per commit. It changes retry semantics, the lost-connection case is untested, and it would break Copy-writer defaults.
- **No Reset On Close:** already on via `UseOutboxDispatchSettings`. The risk is low because only `SET LOCAL` is used; never share that source.
- **ClaimWithSave:** keep off. It never met its 10% gate.
- **PublishParallelism 16 and ConcurrentBatches 1:** keep. p32 and p64 give 1.2x and 1.4x, but p99.9 is 10x and duplicates are 2-4x.
- **LZ4:** off. 1.33x on repetitive 8 KB, 0.76x on random. Zstd with a dictionary stores 17-28% of the JSON size. PG lz4 is no better than pglz.
- **WAL watcher:** about 0.1 ms vs about 0.7 ms NOTIFY. Costs about 8% producer commits (overlapping runs), `wal_level=logical`, a REPLICATION role and one slot per dispatcher. Prefer NOTIFY.
- **Not measured yet:** an envelope-shaped 4-8 KB JSON run on a quiet Linux host (E12/E4/A1), DeleteInline, the Read Buffer Size side by side, and the lz4MinBytes sweep.

## Scratch data (this scratchpad)

- `research/*.md`: the 9 topic research reports (facts with file:line, README drafts, default recommendations): envelope-4-8kb, compression, completion, wakeup, noresetonclose, claimwithsave, asynccommit, commitwithinsert, parallelism.
- `research/mtenv/`: the MassTransit envelope measuring program.
- `readme-tuning.md`: the README section as inserted.
- `table-rows-final.json`: the finished "faster variant everywhere?" table (wf_2f0ff654-624, 106 Sonnet agents). It is not yet presented to the owner as a final table; the partial version was shown earlier.
- `OutboxErrorText.old.cs`: the old version, kept for reference.

## Owner's open requests (task list)

1. **#1 ByteAether faster for PK inserts.** Hypothesis: Cysharp `Ulid.ToGuid()` keeps the little-endian Guid layout, so its Postgres uuid order is not time-ordered and B-tree inserts land randomly. Verify with a quick program.
2. **#2 Adopt source-generated JSON.** Covers the `MessagePackOutboxSerializer.cs:77` reflection fallback, `SystemTextJsonOutboxSerializer` and the samples.
3. **#5 D1: copy ProtoPromise AsyncLock into the library.** It is MIT; keep the notice. Check how many internals it pulls in; compare with OwnSendLock (option C), N26 vs P06.
4. **#6 Settings matrix.** The PublishParallelism risk is done in the README. Still to do: a performance matrix across serialization formats, transports, storage and brokers (the `table-rows-final.json` rows help).
5. **#7 Warnings as errors.** Count with `-warnaserror:nullable`; the build has 108 warnings now (e.g. S109 in OutboxErrorText). Candidates: CS86xx, CA2012, CA2016, CA1849, IDE0005.
6. **Final faster-variant table.** Present it from `table-rows-final.json` if the owner asks again.
7. **Owner decisions from 2026-12-02 and 12-03, still not implemented:** license and RepositoryUrl, Lanes and ZeroCopyBody Obsolete with samples moved to Pooled, health checks, CI alloc gate. They are recorded in `docs/performance/changes-status-2026-12-02.md`. Whether they go on a new branch was never confirmed.

Note: the 2026-12-02 owner answer "Split: DeleteMessage" is superseded by the 2026-12-03 instruction "Make MarkProcessed default". `changes-status-2026-12-02.md` may still say DeleteMessage; it was not updated.
