Sampled AllocationTick bytes: 4,202,413,720 in 39,143 events; window 60.0 s; alloc-rate counter sum 3,970,979,784 B over 60 intervals; GC starts 251.
Window messages: produced 74,800, dispatched 73,900, consumed 53,150. Whole process: 53,088 B per produced message, 74,713 B per consumed message.

#### Top 25 allocated types

| # | Item | Share | B/msg |
|---|---|---|---|
| 1 | `System.String` | 23.0% | 16,872 |
| 2 | `Entry[Microsoft.Extensions.DependencyInjection.ServiceLookup.ServiceCacheKey,System.Object][]` | 17.8% | 13,303 |
| 3 | `System.Int32[]` | 7.6% | 5,603 |
| 4 | `Outbox.EndToEnd.BenchmarkEvent` | 4.3% | 3,240 |
| 5 | `Node[System.Int32,System.ValueTuple`2[System.Nullable`1[Microsoft.EntityFrameworkCore.WarningBehavior],System.Nullable`1[Microsoft.Extensions.Logging.LogLevel]]]` | 2.6% | 1,953 |
| 6 | `System.ValueTuple`2[System.Nullable`1[Microsoft.EntityFrameworkCore.WarningBehavior],System.Nullable`1[Microsoft.Extensions.Logging.LogLevel]]` | 2.3% | 1,713 |
| 7 | `System.Collections.Generic.KeyValuePair`2[System.Int32,System.ValueTuple`2[System.Nullable`1[Microsoft.EntityFrameworkCore.WarningBehavior],System.Nullable`1[Microsoft.Extensions.Logging.LogLevel]]]` | 2.2% | 1,668 |
| 8 | `Microsoft.EntityFrameworkCore.Query.ShapedQueryCompilingExpressionVisitorDependencies` | 2.2% | 1,627 |
| 9 | `System.Int32` | 1.8% | 1,267 |
| 10 | `System.Collections.Immutable.ImmutableSortedDictionary`2[System.Int32,System.ValueTuple`2[System.Nullable`1[Microsoft.EntityFrameworkCore.WarningBehavior],System.Nullable`1[Microsoft.Extensions.Logging.LogLevel]]]` | 1.1% | 855 |
| 11 | `System.Reflection.FieldInfo[]` | 1.1% | 822 |
| 12 | `OrderedIterator`2[System.ValueTuple`2[Microsoft.EntityFrameworkCore.Infrastructure.IDbContextOptionsExtension,System.Int32],System.Int32]` | 0.9% | 685 |
| 13 | `Microsoft.EntityFrameworkCore.Query.IMethodCallTranslator[]` | 0.9% | 651 |
| 14 | `Enumerator[System.Int32,System.ValueTuple`2[System.Nullable`1[Microsoft.EntityFrameworkCore.WarningBehavior],System.Nullable`1[Microsoft.Extensions.Logging.LogLevel]]]` | 0.8% | 628 |
| 15 | `Microsoft.EntityFrameworkCore.Diagnostics.WarningsConfiguration` | 0.7% | 520 |
| 16 | `Enumerator[System.Type,System.ValueTuple`2[Microsoft.EntityFrameworkCore.Infrastructure.IDbContextOptionsExtension,System.Int32]]` | 0.7% | 489 |
| 17 | `System.Char[]` | 0.6% | 344 |
| 18 | `Enumerator[Microsoft.EntityFrameworkCore.Update.IReadOnlyModificationCommand]` | 0.6% | 305 |
| 19 | `System.Collections.Generic.Dictionary`2[System.Object,System.Collections.Generic.List`1[Microsoft.EntityFrameworkCore.Update.IReadOnlyModificationCommand]]` | 0.5% | 274 |
| 20 | `Enumerator[Microsoft.Extensions.Logging.EventId]` | 0.5% | 386 |
| 21 | `Infrastructure` | 0.5% | 337 |
| 22 | `System.Text.StringBuilder` | 0.4% | 247 |
| 23 | `Node[System.Collections.Generic.KeyValuePair`2[System.String,Microsoft.EntityFrameworkCore.Metadata.Internal.UniqueConstraint]][]` | 0.4% | 222 |
| 24 | `Microsoft.EntityFrameworkCore.Infrastructure.CoreOptionsExtension` | 0.4% | 308 |
| 25 | `IteratorSelectIterator`2[System.ValueTuple`2[Microsoft.EntityFrameworkCore.Infrastructure.IDbContextOptionsExtension,System.Int32],Microsoft.EntityFrameworkCore.Infrastructure.IDbContextOptionsExtension]` | 0.4% | 261 |

#### Owner groups

| # | Item | Share | B/msg |
|---|---|---|---|
| 1 | 3rd-party<-library | 69.8% | 49,129 |
| 2 | harness: payload decode (Validate) | 25.5% | 19,065 |
| 3 | 3rd-party<-harness | 2.2% | 1,583 |
| 4 | 3rd-party (no caller) | 1.4% | 887 |
| 5 | harness | 0.7% | 478 |
| 6 | library | 0.4% | 292 |
| 7 | BCL/runtime only | 0.0% | 16 |

#### Path split (frame nearest the allocation that names a path)

| Path | Share | Window bytes | Divided by | B/msg |
|---|---|---|---|---|
| write | 14.2% | 564,796,182 | 74,800 | 7,551 |
| dispatch | 0.5% | 20,607,504 | 73,900 | 279 |
| inbox | 84.9% | 3,371,095,669 | 53,150 | 63,426 |
| unattributed | 0.4% | 14,480,429 | 74,800 | 194 |

#### Path x owner (B/msg divided by the path count)

| Path | Owner | Share | B/msg |
|---|---|---|---|
| dispatch | 3rd-party<-library | 0.2% | 118 |
| dispatch | library | 0.2% | 86 |
| inbox | 3rd-party<-library | 55.9% | 41,762 |
| inbox | harness: payload decode (Validate) | 25.5% | 19,065 |
| inbox | 3rd-party<-harness | 2.0% | 1,499 |
| inbox | 3rd-party (no caller) | 0.6% | 466 |
| inbox | harness | 0.6% | 428 |
| inbox | library | 0.3% | 206 |
| unattributed | 3rd-party (no caller) | 0.3% | 177 |
| write | 3rd-party<-library | 13.7% | 7,248 |
| write | 3rd-party (no caller) | 0.4% | 214 |
| write | 3rd-party<-harness | 0.1% | 65 |

#### Top 25 allocating call sites (first non-BCL frame) with owner

| # | Owner | Call site | Share | B/msg |
|---|---|---|---|---|
| 1 | 3rd-party<-library | dynamicClass: dynamicClass.ResolveService <- Princz.Outbox.Persistence.EFCore.EFCoreInboxRepository.ExecuteProcessingAsync | 32.3% | 24,133 |
| 2 | harness: payload decode (Validate) | Outbox: Outbox.EndToEnd.Program+Workload.Validate | 25.5% | 19,065 |
| 3 | 3rd-party<-library | Microsoft.EntityFrameworkCore: Microsoft.EntityFrameworkCore.Infrastructure.CoreOptionsExtension+ExtensionInfo.ShouldUseSameServiceProvider <- Princz.Outbox.Persistence.EFCore.EFCoreInboxRepository.ExecuteProcessingAsync | 3.9% | 2,889 |
| 4 | 3rd-party<-library | Microsoft.EntityFrameworkCore: Microsoft.EntityFrameworkCore.Infrastructure.CoreOptionsExtension+ExtensionInfo.ShouldUseSameServiceProvider <- Princz.Outbox.Persistence.EFCore.EFCoreInboxServiceCollectionExtensions+<>c__DisplayClass3_0.<AddInboxServices>b__0 | 3.6% | 2,679 |
| 5 | 3rd-party<-library | Microsoft.EntityFrameworkCore: Microsoft.EntityFrameworkCore.Diagnostics.WarningsConfiguration.WithExplicit <- Princz.Outbox.Persistence.EFCore.EFCoreInboxRepository.ExecuteProcessingAsync | 3.2% | 2,358 |
| 6 | 3rd-party<-library | Microsoft.EntityFrameworkCore: Microsoft.EntityFrameworkCore.Diagnostics.WarningsConfiguration.WithExplicit <- Princz.Outbox.Persistence.EFCore.EFCoreInboxServiceCollectionExtensions+<>c__DisplayClass3_0.<AddInboxServices>b__0 | 1.9% | 1,410 |
| 7 | 3rd-party<-library | Npgsql: Npgsql.EntityFrameworkCore.PostgreSQL.Query.ExpressionTranslators.Internal.NpgsqlMethodCallTranslatorProvider..ctor <- Princz.Outbox.Persistence.EFCore.EFCoreInboxRepository.ExecuteProcessingAsync | 1.8% | 1,335 |
| 8 | 3rd-party<-library | Microsoft.EntityFrameworkCore: Microsoft.EntityFrameworkCore.DbContextOptions.get_Extensions <- Princz.Outbox.Persistence.EFCore.EFCoreInboxRepository.ExecuteProcessingAsync | 1.1% | 837 |
| 9 | 3rd-party<-library | Microsoft.EntityFrameworkCore: Microsoft.EntityFrameworkCore.Update.Internal.CommandBatchPreparer.AddUniqueValueEdges <- Princz.Outbox.Persistence.EFCore.EFCoreInboxRepository+ProcessingSession.CommitAsync[System.__Canon] | 1.1% | 591 |
| 10 | 3rd-party<-library | Microsoft.EntityFrameworkCore: Microsoft.EntityFrameworkCore.Update.ReaderModificationCommandBatch.AddCommand <- Princz.Outbox.Persistence.EFCore.EFCoreInboxRepository+ProcessingSession.CommitAsync[System.__Canon] | 1.0% | 543 |
| 11 | 3rd-party<-library | Microsoft.EntityFrameworkCore: Microsoft.EntityFrameworkCore.Storage.RelationalConnection..ctor <- Princz.Outbox.Persistence.EFCore.EFCoreInboxRepository.ExecuteProcessingAsync | 1.0% | 735 |
| 12 | 3rd-party<-library | Microsoft.EntityFrameworkCore: Microsoft.EntityFrameworkCore.Update.Internal.CommandBatchPreparer.AddForeignKeyEdges <- Princz.Outbox.Persistence.EFCore.EFCoreInboxRepository+ProcessingSession.CommitAsync[System.__Canon] | 1.0% | 518 |
| 13 | 3rd-party<-library | Microsoft.EntityFrameworkCore: Microsoft.EntityFrameworkCore.Update.ReaderModificationCommandBatch.AddParameters <- Princz.Outbox.Persistence.EFCore.EFCoreInboxRepository+ProcessingSession.CommitAsync[System.__Canon] | 0.9% | 499 |
| 14 | 3rd-party<-library | Microsoft.EntityFrameworkCore: Microsoft.EntityFrameworkCore.Storage.RelationalCommand.CreateDbCommand <- Princz.Outbox.Persistence.EFCore.EFCoreInboxRepository+ProcessingSession.CommitAsync[System.__Canon] | 0.7% | 374 |
| 15 | 3rd-party<-library | Npgsql: Npgsql.SqlQueryParser.ParseRawQuery <- Princz.Outbox.Persistence.EFCore.EFCoreInboxRepository+ProcessingSession.CommitAsync[System.__Canon] | 0.6% | 324 |
| 16 | 3rd-party<-library | Microsoft.EntityFrameworkCore: Microsoft.EntityFrameworkCore.Update.ReaderModificationCommandBatch.Complete <- Princz.Outbox.Persistence.EFCore.EFCoreInboxRepository+ProcessingSession.CommitAsync[System.__Canon] | 0.6% | 315 |
| 17 | 3rd-party<-library | Microsoft.EntityFrameworkCore: Microsoft.EntityFrameworkCore.ChangeTracking.Internal.StateManager.SaveChangesAsync <- Princz.Outbox.Persistence.EFCore.EFCoreInboxRepository+ProcessingSession.CommitAsync[System.__Canon] | 0.6% | 303 |
| 18 | 3rd-party<-library | Microsoft.EntityFrameworkCore: Microsoft.EntityFrameworkCore.Query.RelationalMethodCallTranslatorProvider..ctor <- Princz.Outbox.Persistence.EFCore.EFCoreInboxRepository.ExecuteProcessingAsync | 0.6% | 417 |
| 19 | 3rd-party<-library | Microsoft.EntityFrameworkCore: Microsoft.EntityFrameworkCore.Infrastructure.CoreOptionsExtension..ctor <- Princz.Outbox.Persistence.EFCore.EFCoreInboxRepository.ExecuteProcessingAsync | 0.5% | 392 |
| 20 | 3rd-party<-library | Microsoft.EntityFrameworkCore: Microsoft.EntityFrameworkCore.Internal.DbSetInitializer.InitializeSets <- Princz.Outbox.Persistence.EFCore.EFCoreInboxServiceCollectionExtensions+<>c__DisplayClass3_0.<AddInboxServices>b__0 | 0.5% | 375 |
| 21 | 3rd-party<-library | Microsoft.EntityFrameworkCore: Microsoft.EntityFrameworkCore.Utilities.Multigraph.TopologicalSortCore <- Princz.Outbox.Persistence.EFCore.EFCoreInboxRepository+ProcessingSession.CommitAsync[System.__Canon] | 0.5% | 265 |
| 22 | 3rd-party<-library | Npgsql: Npgsql.EntityFrameworkCore.PostgreSQL.Query.ExpressionTranslators.Internal.NpgsqlMemberTranslatorProvider..ctor <- Princz.Outbox.Persistence.EFCore.EFCoreInboxRepository.ExecuteProcessingAsync | 0.5% | 364 |
| 23 | 3rd-party<-library | Microsoft.EntityFrameworkCore: Microsoft.EntityFrameworkCore.DbContext.SaveChangesAsync <- Princz.Outbox.Persistence.EFCore.EFCoreInboxRepository+ProcessingSession.CommitAsync[System.__Canon] | 0.5% | 257 |
| 24 | 3rd-party<-library | Microsoft.EntityFrameworkCore: Microsoft.EntityFrameworkCore.Storage.RelationalExecutionStrategyFactory..ctor <- Princz.Outbox.Persistence.EFCore.EFCoreInboxRepository.ExecuteProcessingAsync | 0.5% | 360 |
| 25 | 3rd-party<-library | Microsoft.EntityFrameworkCore: Microsoft.EntityFrameworkCore.ChangeTracking.ChangeTracker..ctor <- Princz.Outbox.Persistence.EFCore.EFCoreInboxRepository+ProcessingSession.CommitAsync[System.__Canon] | 0.5% | 250 |

#### Top 15 call sites with type

| # | Owner | Call site | Share | B/msg |
|---|---|---|---|---|
| 1 | harness: payload decode (Validate) | Outbox: Outbox.EndToEnd.Program+Workload.Validate -> `System.String` | 21.1% | 15,761 |
| 2 | 3rd-party<-library | dynamicClass: dynamicClass.ResolveService <- Princz.Outbox.Persistence.EFCore.EFCoreInboxRepository.ExecuteProcessingAsync -> `Entry[Microsoft.Extensions.DependencyInjection.ServiceLookup.ServiceCacheKey,System.Object][]` | 17.7% | 13,195 |
| 3 | 3rd-party<-library | dynamicClass: dynamicClass.ResolveService <- Princz.Outbox.Persistence.EFCore.EFCoreInboxRepository.ExecuteProcessingAsync -> `System.Int32[]` | 6.7% | 4,983 |
| 4 | harness: payload decode (Validate) | Outbox: Outbox.EndToEnd.Program+Workload.Validate -> `Outbox.EndToEnd.BenchmarkEvent` | 4.3% | 3,240 |
| 5 | 3rd-party<-library | dynamicClass: dynamicClass.ResolveService <- Princz.Outbox.Persistence.EFCore.EFCoreInboxRepository.ExecuteProcessingAsync -> `Microsoft.EntityFrameworkCore.Query.ShapedQueryCompilingExpressionVisitorDependencies` | 2.2% | 1,627 |
| 6 | 3rd-party<-library | Microsoft.EntityFrameworkCore: Microsoft.EntityFrameworkCore.Diagnostics.WarningsConfiguration.WithExplicit <- Princz.Outbox.Persistence.EFCore.EFCoreInboxRepository.ExecuteProcessingAsync -> `Node[System.Int32,System.ValueTuple`2[System.Nullable`1[Microsoft.EntityFrameworkCore.WarningBehavior],System.Nullable`1[Microsoft.Extensions.Logging.LogLevel]]]` | 1.5% | 1,105 |
| 7 | 3rd-party<-library | Microsoft.EntityFrameworkCore: Microsoft.EntityFrameworkCore.Infrastructure.CoreOptionsExtension+ExtensionInfo.ShouldUseSameServiceProvider <- Princz.Outbox.Persistence.EFCore.EFCoreInboxRepository.ExecuteProcessingAsync -> `System.ValueTuple`2[System.Nullable`1[Microsoft.EntityFrameworkCore.WarningBehavior],System.Nullable`1[Microsoft.Extensions.Logging.LogLevel]]` | 1.2% | 924 |
| 8 | 3rd-party<-library | Microsoft.EntityFrameworkCore: Microsoft.EntityFrameworkCore.Infrastructure.CoreOptionsExtension+ExtensionInfo.ShouldUseSameServiceProvider <- Princz.Outbox.Persistence.EFCore.EFCoreInboxRepository.ExecuteProcessingAsync -> `System.Collections.Generic.KeyValuePair`2[System.Int32,System.ValueTuple`2[System.Nullable`1[Microsoft.EntityFrameworkCore.WarningBehavior],System.Nullable`1[Microsoft.Extensions.Logging.LogLevel]]]` | 1.2% | 863 |
| 9 | 3rd-party<-library | Microsoft.EntityFrameworkCore: Microsoft.EntityFrameworkCore.Infrastructure.CoreOptionsExtension+ExtensionInfo.ShouldUseSameServiceProvider <- Princz.Outbox.Persistence.EFCore.EFCoreInboxServiceCollectionExtensions+<>c__DisplayClass3_0.<AddInboxServices>b__0 -> `System.Collections.Generic.KeyValuePair`2[System.Int32,System.ValueTuple`2[System.Nullable`1[Microsoft.EntityFrameworkCore.WarningBehavior],System.Nullable`1[Microsoft.Extensions.Logging.LogLevel]]]` | 1.1% | 805 |
| 10 | 3rd-party<-library | Microsoft.EntityFrameworkCore: Microsoft.EntityFrameworkCore.Infrastructure.CoreOptionsExtension+ExtensionInfo.ShouldUseSameServiceProvider <- Princz.Outbox.Persistence.EFCore.EFCoreInboxServiceCollectionExtensions+<>c__DisplayClass3_0.<AddInboxServices>b__0 -> `System.ValueTuple`2[System.Nullable`1[Microsoft.EntityFrameworkCore.WarningBehavior],System.Nullable`1[Microsoft.Extensions.Logging.LogLevel]]` | 1.1% | 789 |
| 11 | 3rd-party<-library | Microsoft.EntityFrameworkCore: Microsoft.EntityFrameworkCore.Diagnostics.WarningsConfiguration.WithExplicit <- Princz.Outbox.Persistence.EFCore.EFCoreInboxServiceCollectionExtensions+<>c__DisplayClass3_0.<AddInboxServices>b__0 -> `Node[System.Int32,System.ValueTuple`2[System.Nullable`1[Microsoft.EntityFrameworkCore.WarningBehavior],System.Nullable`1[Microsoft.Extensions.Logging.LogLevel]]]` | 1.0% | 772 |
| 12 | 3rd-party<-library | Microsoft.EntityFrameworkCore: Microsoft.EntityFrameworkCore.DbContextOptions.get_Extensions <- Princz.Outbox.Persistence.EFCore.EFCoreInboxRepository.ExecuteProcessingAsync -> `OrderedIterator`2[System.ValueTuple`2[Microsoft.EntityFrameworkCore.Infrastructure.IDbContextOptionsExtension,System.Int32],System.Int32]` | 0.9% | 638 |
| 13 | 3rd-party<-library | Microsoft.EntityFrameworkCore: Microsoft.EntityFrameworkCore.Diagnostics.WarningsConfiguration.WithExplicit <- Princz.Outbox.Persistence.EFCore.EFCoreInboxRepository.ExecuteProcessingAsync -> `System.Collections.Immutable.ImmutableSortedDictionary`2[System.Int32,System.ValueTuple`2[System.Nullable`1[Microsoft.EntityFrameworkCore.WarningBehavior],System.Nullable`1[Microsoft.Extensions.Logging.LogLevel]]]` | 0.8% | 570 |
| 14 | 3rd-party<-library | Microsoft.EntityFrameworkCore: Microsoft.EntityFrameworkCore.Infrastructure.CoreOptionsExtension+ExtensionInfo.ShouldUseSameServiceProvider <- Princz.Outbox.Persistence.EFCore.EFCoreInboxServiceCollectionExtensions+<>c__DisplayClass3_0.<AddInboxServices>b__0 -> `System.Int32` | 0.8% | 562 |
| 15 | 3rd-party<-library | Microsoft.EntityFrameworkCore: Microsoft.EntityFrameworkCore.Infrastructure.CoreOptionsExtension+ExtensionInfo.ShouldUseSameServiceProvider <- Princz.Outbox.Persistence.EFCore.EFCoreInboxRepository.ExecuteProcessingAsync -> `System.Int32` | 0.7% | 545 |

#### Princz.Outbox frames, inclusive (rooted view)

| # | Frame | Share | B/msg |
|---|---|---|---|
| 1 | Princz.Outbox.InboxProcessor.AttemptAsync | 69.5% | 49,011 |
| 2 | Princz.Outbox.Persistence.EFCore.EFCoreInboxRepository+ProcessingSession.CommitAsync[System.__Canon] | 68.2% | 48,008 |
| 3 | Princz.Outbox.Persistence.EFCore.EFCoreInboxRepository.ExecuteProcessingAsync | 48.5% | 36,200 |
| 4 | Princz.Outbox.InboxProcessor.ProcessAsync | 48.5% | 36,200 |
| 5 | Princz.Outbox.Persistence.EFCore.EFCoreInboxRepository.BeginProcessingAsync[System.__Canon] | 16.0% | 8,999 |
| 6 | Princz.Outbox.Persistence.Npgsql.NpgsqlInboxInsert.TryInsertAsync | 15.8% | 8,878 |
| 7 | Princz.Outbox.Persistence.EFCore.EFCoreInboxRepository+ProcessingSession[System.__Canon].CommitAsync | 13.6% | 7,254 |
| 8 | Princz.Outbox.Persistence.EFCore.EFCoreInboxServiceCollectionExtensions+<>c__DisplayClass3_0.<AddInboxServices>b__0 | 7.1% | 5,328 |
| 9 | Princz.Outbox.OutboxDispatcher.PublishInWindowAsync | 0.2% | 102 |
| 10 | Princz.Outbox.Transport.RabbitMq.RabbitMqOutboxPublisher.PublishAsync | 0.2% | 101 |
| 11 | Princz.Outbox.OutboxDispatcher+PublishWindow.Add | 0.2% | 101 |
| 12 | Princz.Outbox.Transport.RabbitMq.RabbitMqConfirmedChannel.TrySend | 0.2% | 101 |
| 13 | Princz.Outbox.Persistence.Npgsql.NpgsqlOutboxStore.ReadMessagesAsync | 0.2% | 98 |
| 14 | Princz.Outbox.Transport.RabbitMq.RabbitMqConfirmedChannel+ConfirmWaiter.Arm | 0.2% | 84 |
| 15 | Princz.Outbox.Persistence.Npgsql.NpgsqlArrayOutboxUnitOfWork.AddOutboxMessage | 0.1% | 65 |
| 16 | Princz.Outbox.SystemTextJsonOutboxSerializer.Serialize | 0.1% | 65 |
| 17 | Princz.Outbox.Persistence.Npgsql.NpgsqlOutboxStore.ReadBatchAsync | 0.1% | 57 |
| 18 | Princz.Outbox.Persistence.Npgsql.NpgsqlArrayOutboxUnitOfWork.CommitAsync | 0.1% | 51 |
| 19 | Princz.Outbox.OutboxDispatcher.DispatchAsync | 0.1% | 50 |
| 20 | Princz.Outbox.OutboxPipeline+Drain.RunWaveAsync | 0.0% | 19 |

