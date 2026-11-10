# Review items marked "do" (104)

Pick by number. Severity H/M/L, effort S/M/L.


## behaviour-preserving

1. **[L/S] 12.1 Prepare the purge command**: PrepareAsync once per PurgeAsync call.
2. **[L/S] 3.11.5 NpgsqlInboxRepository IDisposable only sets a flag**: Drop IDisposable, _disposed and the ThrowIf (the repository holds no resources; sessions own connections).
3. **[L/S] 3.11.6 log-and-rethrow; Ben.Demystifier for one line**: Remove the log and Demystify (keep the duration record in a finally) and drop the Ben.Demystifier reference. Removes one log line, so call it out in release notes.
4. **[L/S] 3.11.7 duplicates logged at Warning**: Change to LogLevel.Debug (or Information).
5. **[L/S] 3.12.3 same object initializer written four times**: One private static T Configure<T>(T store, IServiceProvider sp, OutboxStorageLayout layout) where T : NpgsqlOutboxStore setting the five properties, called from both registrations.
6. **[L/S] 3.9.2 unregistered type -> bare KeyNotFoundException**: TryGetValue and throw InvalidOperationException("Type X is not registered; call MessageTypeHelper.Add(id, typeof(X))") via a cold throw helper. Exception type changes, so strictly a minor contract change.
7. **[L/S] 4.5.1 error text processed twice**: In ForStorage, return text unchanged unless text.AsSpan().ContainsAnyInRange('\uD800','\uDFFF'); keep the 2048 cap and the NUL removal.
8. **[L/S] 4.5.3 attributes separated by blank line**: Delete the blank line after each attribute and put a blank line before it instead.
9. **[L/S] 4.6.2 / 12.1 object locks**: Change both fields to 'private readonly Lock _gate = new();'.
10. **[L/S] 5.4 purge loop unprepared, starts at the zero uuid, batch fixed at 1000**: await command.PrepareAsync(ct) before the loop (one line). Leave the batch size and start point alone.
11. **[L/S] 9.9 delete sample application**: git rm Princz.Outbox.SampleApplication and remove it from Princz.Outbox.sln.

## contract-changing

12. **[M/M] 12.2 Inbox schema row (uuid, consumer id, BRIN, column default)**: uuid message_id, integer consumer_id and DEFAULT clock_timestamp(). Keep the B-tree. No migration shim.
13. **[M/S] 12.2 Startup check fails on missing Split fresh index or present FK**: As in 5.5.
14. **[M/S] 3.4.1 CreateUnitOfWork has no CancellationToken and no Async suffix**: Rename to 'CreateUnitOfWorkAsync(CancellationToken ct = default)' and pass ct to the four calls. Breaking is allowed.
15. **[M/S] 3.6.2 STJ buffer path ignores JsonSerializerOptions writer settings; static pool**: Build an instance JsonWriterOptions from jsonSerializerOptions (Encoder, Indented=WriteIndented, MaxDepth, SkipValidation=true) and make the pool an instance field whose policy creates writers with it. There is no existing database, so changed bytes need no migration.
16. **[M/S] 5.3.1 inbox message_id stored as text**: Make message_id uuid (CHECK ... <> '00000000-...'::uuid) and bind NpgsqlParameter<Guid>. No data migration is needed (no existing DB).
17. **[M/M] 5.3.2 consumer_type full type name per row**: Store an integer consumer_id. A stable hash of the name (e.g. XxHash32 of FullName) needs no lookup table. Name collisions are possible but negligible; a small lookup table avoids them if that matters.
18. **[M/S] 5.5 Split can run without its fresh index or with EF's linking FK**: In CheckSchemaAsync, under Split, throw when to_regclass('outbox."IX_outbox_message_state_fresh"') IS NULL or pg_constraint has FK_outbox_message_state_outbox_message_records_id. One catalog query; add the test from 10.2 item 13.
19. **[M/M] Exec#6 inbox is the neglected hot path**: First prepare the insert (reuse NpgsqlCommandPool/EnsurePreparedAsync as the dispatch path does) and bind uuid; then the uuid + consumer_id schema.
20. **[M/S] Exec#9 Split can silently run without fresh-lane index**: Startup check, as in 5.5.
21. **[L/S] 12.2 Cap dead-letter count in the gauge query**: LIMIT inside a subquery, as above.
22. **[L/S] 12.2 Poll and cleanup interval as TimeSpan; option renames**: Separate CleanupInterval TimeSpan (5.8b). Poll interval and renames belong to 3.13/4.2.
23. **[L/S] 12.2 abstract ConsumeMessage; plain BeginProcessingAsync**: See 3.11.2a/3.11.2b.
24. **[L/S] 12.2 option renames + TimeSpan poll/cleanup intervals**: One commit renaming options plus the validator messages (OutboxOptions.cs:125-170) and OutboxOptionsValidatorTests.
25. **[L/S] 12.2 removal row (singleDispatcher, compatibility overloads, MessageTypeHelper.ClearCache, AddOutboxConventions, Lanes)**: Remove only singleDispatcher, the bool-flag/compat overloads and AddOutboxCleanupService<T>; make ClearCache internal (benchmarks see internals per prior review) or delete it with the registry change. Keep AddOutboxConventions and Lanes.
26. **[L/S] 3.1.2 MassTransit.RabbitMQ where only abstractions are used**: Replace PackageReference MassTransit.RabbitMQ with MassTransit (abstractions). Hosts that relied on it transitively (sample app, tests calling UsingRabbitMq) add their own reference.
27. **[L/S] 3.11.2a ConsumeMessage(T) virtual and throws**: Make the session-aware overload abstract and delete the one-arg overload (breaking changes allowed); update the ~7 test consumers to the 3-arg signature.
28. **[L/S] 3.11.2b BeginProcessingAsync default interface method throws**: Remove the default body and the compatibility remark; breaking changes are allowed and no external implementations need shims.
29. **[L/S] 3.11.4 AddNpgsqlInboxServices registers caller's data source as DI singleton**: Delete line 44.
30. **[L/S] 3.11.8 inbox stamps DateTime.UtcNow instead of TimeProvider**: Add HasDefaultValueSql("clock_timestamp()") on processed_on_utc and drop the column from both INSERTs (no existing DB, so regenerate the initial migration). Affects the inbox retention tests that use a fake clock, if any.
31. **[L/S] 3.12.1 fourteen void registration methods, none chainable**: Cheapest step: return IServiceCollection from each (source compatible for callers, binary breaking only). Full builder is 3.12 proposed shape.
32. **[L/S] 3.12.4 bool flags plus enum for one writer choice**: Delete the bool overload and flags; extend OutboxWriterMode with ArrayInsert/BinaryCopy members. Whether two of the three writers are removed (section 9) is a separate decision.
33. **[L/S] 3.12.5 singleDispatcher parameter exists only to throw**: Remove the parameter and the throw (breaking changes allowed).
34. **[L/S] 3.12.6 compatibility overload AddOutboxCleanupService<T>**: Delete it; update callers to the non-generic one.
35. **[L/S] 3.12.7 two classes named ServiceCollectionExtensions**: Rename to OutboxServiceCollectionExtensions and InboxServiceCollectionExtensions (only breaks callers that invoke them as static methods).
36. **[L/S] 3.13.1 / 6.2-14 misspelled OutboxProcessorMaxParalleism and other identifiers**: Rename (public one is a config-binding break, allowed). demistifiedException disappears if 3.11.6 is done.
37. **[L/S] 3.13.2 poll frequency int seconds vs TimeSpan elsewhere**: Replace with TimeSpan PollInterval (also allows sub-second polling, see 4.2).
38. **[L/S] 3.13.3 inconsistent option prefixes**: Rename to PollInterval, PublishParallelism, BatchSize together with 3.13.1/3.13.2 in one change.
39. **[L/S] 3.13.5 cleanup period hidden function of poll frequency**: Add TimeSpan CleanupInterval option (default 5 min, the current effective value) and fix the wrong doc comment at OutboxCleanupService.cs:13.
40. **[L/S] 3.2.4 two methods for one query**: Delete GetOldestPendingAsync from IOutboxStore and NpgsqlOutboxStore. Make GetBacklogAsync abstract (no default). Delete OutboxBacklog.FromOldestAsync and update the doc cref at IOutboxStore.cs:21.
41. **[L/S] 3.4.2 provider constructor has eleven parameters, three select one writer**: Delete useArrayInsert and useBinaryCopy and keep writerMode. SelectMode then shrinks to the commitWithInsert && Copy check. Update the callers in ServiceCollectionExtensions and the tests.
42. **[L/S] 3.4.3 OutboxWriterMode.Compatibility name and default**: Rename Compatibility to Batch (per-message INSERTs in one NpgsqlBatch) and add one-line docs per member. Changing the default needs a measurement.
43. **[L/S] 5.2.4 mixed DateTime/DateTimeOffset for timestamptz**: Make NextRetryAt a DateTime? (UTC) to match the other two. Breaking changes are allowed and there is no database to migrate.
44. **[L/S] 5.3.3 inbox PK text under default collation**: Moot once 5.3.1 and 5.3.2 land (uuid plus integer). Otherwise add UseCollation("C") on both columns.
45. **[L/S] 5.4 backlog gauge counts dead letters without a bound**: (SELECT count(*) FROM (SELECT 1 FROM ... WHERE failed_permanently_on_utc IS NOT NULL LIMIT 10001) d). The gauge saturates at the cap.
46. **[L/S] 5.8b cleanup period hidden behind the poll frequency**: Add OutboxOptions.CleanupInterval (TimeSpan, default 5 min) and return it from CleanupPeriod. One property, one line changed.
47. **[L/S] 6.2-10 contracts enforced by throwing default members**: Duplicate of 3.11.2a/b.
48. **[L/S] 9.11a delete singleDispatcher**: Remove the parameter from both overloads and delete the test.
49. **[L/S] 9.11b delete AddOutboxCleanupService<T>**: Delete lines 291-294.
50. **[L/S] 9.11d delete OutboxConstants**: Delete the file.
51. **[L/S] 9.11f delete NpgsqlInboxRepository IDisposable**: Remove IDisposable, _disposed and the two ThrowIf checks.

## test-only

52. **[H/S] 10.1 T1 retry schedule never asserted (exec #12)**: One store test: RetryIntervals [1 min, 10 min, 1 h], fail the same row 4 times (forcing due between), assert next_retry_at - now() within ~5 s of the interval for each count, and pin current last-interval behaviour (finding 3.2) so the semantics decision flips a visible assertion.
53. **[H/S] 10.1 T5 regressions hang instead of failing (exec #13)**: Add '--blame-hang-timeout 5m --blame-hang-dump-type none' to tests.yml:29 and .WaitAsync(TimeSpan.FromSeconds(10)) on the listed awaits. Skip [Fact(Timeout)] on xunit 2.9.3: it is not honoured with parallelizeTestCollections=false.
54. **[H/S] 10.2 #1 retry interval per count test**: See T1.
55. **[M/S] 10.1 T13 providers and harnesses never disposed**: Change each 'var services/sp =' to 'await using var'; ServiceProvider.DisposeAsync stops the hosted harness bus. No wrapper type needed.
56. **[M/S] 10.1 T7 wall-clock bound around partition DDL**: Drop the elapsed assert; await Purge(...).AsTask().WaitAsync(TimeSpan.FromSeconds(10)) so a block fails fast instead of hanging.
57. **[M/M] 10.1 T9 shutdown and time limits untested**: Add two tests: read blocked by LOCK TABLE with BatchReadTimeout=1 s throws TimeoutException and returns the connection; StopAsync with a gated publisher saves confirmed outcomes within the 5 s grace. SaveTimeout (30 s const) needs to become injectable first, so skip it.
58. **[M/M] 10.2 #2 BatchReadTimeout/SaveTimeout/host stop during save**: See T9: BatchReadTimeout test now; SaveTimeout test only if the constant is made injectable.
59. **[M/S] 12.1 row 'Test-only work' (and 12.3 step 2)**: Do T5 (blame-hang + WaitAsync) and T13 (await using) together with T1; drop T10/T22 from the bundle. Run the suite only after E12 finishes (CPU).
60. **[L/S] 10.1 T12 layout matrix runs whole suite twice**: Add 'concurrency: {group: tests-${{ github.ref }}, cancel-in-progress: true}' and pin image tags to minor versions (postgres:17.x-alpine, rabbitmq:4.x-alpine). Skip trait-split and coverage.
61. **[L/S] 10.1 T16 InactivityTask as synchronisation**: Replace with await harness.Consumed.Any<T>(x => x.Context.MessageId == id) at the three sites.
62. **[L/S] 10.1 T19 assertions that prove little**: Delete :304 duplicate; set OutboxProcessorBatchSize = 5 in the MultiInstance test so both dispatchers contend; delete or rename OutboxProcessor_Should_ProcessOutboxMessages. Leave the rest.
63. **[L/S] 10.1 T24 naming and staleness**: Fix the two/three stale comments only (DbInDocker.cs:10, TestDataFactory.cs:137, OutboxProcessorTests.cs:85); do not delete SecondMicroservice; skip renames.
64. **[L/S] 10.1 T6 signal-wakeup test passes without the signal**: Delete the test (and its undisposed providers, T13); coverage stays in OutboxWorkerRegressionTests.cs:109,251.
65. **[L/S] 10.1 T8 absolute allocation bound**: Skip unless Release (#if DEBUG return / Skip) and keep the absolute bound; the relative 100-vs-1-message form is optional. Leave the parallel path to BenchmarkDotNet.
66. **[L/S] 10.2 #4 OutboxRetryService outage path**: Add an [InlineData] variant to OutboxWorkerRegressionTests.cs:190 running OutboxRetryService with OutagePublisher, plus one assert that GetErrorDelay(100) and GetPublisherOutageDelay(100) == 30 s.
67. **[L/S] 10.2 #5 OutboxCleanupService.ExecuteAsync**: One test: throwing retention, StartAsync, wait for two calls via fake clock, StopAsync completes.
68. **[L/S] 10.2 #7 MassTransit publisher over real RabbitMQ**: In the :845 test, publish one message through both publishers before broker.StopAsync and assert it arrives; reuses the existing broker.

## benchmark-only

69. **[H/M] 11.1 B4 end-to-end comparison not like with like**: Stop publishing 'vs others' ratios (docs and CI column) until the guarantees match. Compute read+complete as one number.
70. **[H/S] Exec#14 / 11.1 B5 CI cannot detect a time regression**: Smallest step: add a CI step 'dotnet run -c Release --project Princz.Outbox.Benchmark -- --job Dry --filter *' so every benchmark at least executes. A time gate with Mann-Whitney on a dedicated runner is a separate, larger decision.
71. **[M/S] 11.1 B14 results for deleted benchmarks; shipped id generator unbenchmarked**: Delete Princz.Outbox.Benchmark/Results/*.md (or add a historical header), add '[Benchmark] public Guid Shipped() => OutboxMessageIds.New();' to GuidBenchmark, and add a note to the doc's section 5.
72. **[M/S] 11.1 B16 GC mode differs between suites**: Write GCSettings.IsServerGC into the comparison harness environment record (one line).
73. **[M/S] 11.1 B17 environment not captured or checked**: In GlobalSetup: read SHOW fsync and SHOW synchronous_commit and throw unless both are 'on'.
74. **[M/S] 11.1 B19 allocation gate biased toward passing**: Recheck the base too and take the min on both sides. Keep the skip-on-broken-base, since its comment gives a valid reason, but make it ::error:: unless a label waives it.
75. **[L/S] 11.1 B20 legacy benchmark classes measure little**: Delete SerailizeOutboxMessageBenchmark.cs, InsertOutboxMessageBatch.cs and StringPoolBenchmark.cs, and drop "StdDev" from HideColumns. Deletion beats fixing here.
76. **[L/S] 11.1 B22 dead projects and stale results; missing .gitignore**: Add 'BenchmarkDotNet.Artifacts/' and the raw-data pattern to .gitignore. Archiving retired projects can wait.
77. **[L/S] 8.3b BenchmarkDotNet.Artifacts and experiment raw output not ignored**: Add '**/BenchmarkDotNet.Artifacts/' and the experiment raw/plans patterns to .gitignore.

## docs-only

78. **[H/S] 11.1 B2 1.2 ms read timed with one call per iteration**: Mark those conclusions in the doc as inconclusive (historical). The benchmarks behind them were deleted in 1189479, so there is nothing to rerun.
79. **[H/S] 11.2 Lanes '24-30% faster', '2.1 vs 7.5-8.4 KB', spread claims**: Replace the sentence in README.md:207 and release-notes.md:30 with 'E10 measured no end-to-end read difference on localhost', and strike the handover row.
80. **[M/S] 11.1 B11 'msg/s' for a serial cycle (Outbox.Tuning)**: Relabel the column in results-2026-11-04.md as group latency or cycles/s. No harness work.
81. **[M/S] 11.1 B13 benchmarks behind tables 1-3 not in repo; ShortRun error**: Mark tables 1-3 as ShortRun and inconclusive in the doc. The stackalloc decision costs nothing either way, so no code change.
82. **[M/S] 11.2 '16 is about 2x faster than 4 at about the same confirm p99' (README:285, options:53, release-notes:35)**: Change 'about the same confirm p99' to 'confirm p99 0.85 -> 1.21 ms on localhost' in the three places. Reverting the default to 4 is a separate owner call.
83. **[M/S] 11.2 any ratio against another library (Comparisons README, CI 'vs others')**: Remove the 'vs others' column from the CI summary and the README ratios, or label them non-comparable.
84. **[M/S] 3.9.3 library never calls MessageTypeHelper.Add; README silent on registration**: Add a 'Register message types' snippet (MessageTypeHelper.Add(1, typeof(ProductAdded))) to the README quick start.
85. **[M/S] 8.6 README does not explain type registration**: Add a short README section on registering each event type id (MessageTypeHelper.Add) before producing or dispatching. Update it if 3.9 changes to an instance registry.
86. **[L/S] 11.2 '-6%' and +27 KB (:511-512)**: Mark the section as inconclusive in the doc.
87. **[L/S] 11.2 'ByteAether 18% slower ... Cysharp stays' (:410-412)**: Add a superseded note to section 5: 'ByteAether chosen in 1189479'.
88. **[L/S] 11.2 'COMMIT costs 0.3-0.7 ms over ROLLBACK' (handover:55)**: Strike the sentence from the handover.
89. **[L/S] 11.2 'stack saves about 150 ns' (:86-89)**: Reword as 'no measurable difference'. Keep the stackalloc (it is free).
90. **[L/S] 11.2 E1 '3.2k to about 29-30k msg/s' (release-notes:23, options:61)**: Replace '~29-30k' with '20-30k' in release-notes.md:23 and options.md:61.
91. **[L/S] 11.2 E4 delete-on-complete figures (README:94, options:69, release-notes:26)**: Qualify the '~12% slower at 8 KiB' figure as within noise (3 runs, 45 s). Keep the WAL and cleanup figures.
92. **[L/S] 11.2 E6 'closed-loop measurement hides it' (experiments:199)**: Delete the clause at :199.
93. **[L/S] 11.2 LISTEN/NOTIFY 'cuts p50 about 550x' (experiments:163)**: Restate as 'p50 2.5 s (half the 5 s poll) to 4.5 ms'.
94. **[L/S] 11.2 every commit/end-to-end p99 (experiments:246-251, :298-319)**: Add a line in E2/E10 that the p99 values are bounded below by the ~15.6 ms pacer and are not comparable absolutes.
95. **[L/S] 11.2 inline 9% faster at 64 B (:237-239)**: Mark as not reproducible.
96. **[L/S] 11.2 slab 'wins on allocation' (:371-375)**: Rephrase as 'no pooling technique was measurably better'. The production read stays as is (that conclusion still holds).
97. **[L/S] 3.4.5 INpgsqlOutboxUnitOfWork exposes connection and transaction**: Add one README sentence: enlist business commands via INpgsqlOutboxUnitOfWork.Connection/Transaction, which ties that code to Npgsql.
98. **[L/S] 3.5.5 MassTransit path deserializes and reserializes; README silent on cost**: Add one sentence near README.md:303-306: MassTransitOutboxPublisher pays a deserialize, a MassTransit reserialize and one pipe allocation per message, and the raw RabbitMqOutboxPublisher sends the stored bytes as-is. Cite an existing benchmark number if one exists; do not run a new one.
99. **[L/S] 4.3.3 / 4.8 rule 15 EF paths allocate exact byte[] per message**: One README line: payloads near or above 85 KB belong on the Npgsql writers (pooled buffer), EF paths allocate one array per message.
100. **[L/S] 4.9.2 Lanes ClearPool hits shared business pool**: Document on the connections parameter that Lanes should use a dedicated dispatchDataSource, or throw when Lanes is selected without one.
101. **[L/S] 4.9.8 AddInboxServices clears the shared scoped context**: Fix the comment and document on AddInboxServices() that a failed attempt clears the scope's change tracker; point to AddInboxServices<TDbContext>() for a dedicated context.
102. **[L/S] 5.7 transaction held across publishing**: One sentence in the PublishBatchTimeout doc: the open transaction holds back vacuum database-wide for this long during a broker stall; keep it short on busy databases.
103. **[L/S] 5.8a cleanup service doc says ~1 min, actual is 5 min**: Change the comment to '~5 min by default'. Superseded if 5.8b lands.
104. **[L/S] 8.2 documents go stale**: Move the dated handovers out of the repo or mark them historical; keep one status page.
