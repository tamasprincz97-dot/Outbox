Sampled AllocationTick bytes: 2,136,232,400 in 19,538 events; window 60.0 s; alloc-rate counter sum 2,009,954,624 B over 60 intervals; GC starts 128.
Window messages: produced 117,600, dispatched 117,500, consumed 95,761. Whole process: 17,091 B per produced message, 20,989 B per consumed message.

#### Top 25 allocated types

| # | Item | Share | B/msg |
|---|---|---|---|
| 1 | `System.String` | 75.6% | 15,833 |
| 2 | `Outbox.EndToEnd.BenchmarkEvent` | 9.9% | 2,073 |
| 3 | `AsyncStateMachineBox`1[System.Boolean,Npgsql.NpgsqlDataReader+<NextResult>d__52]` | 2.0% | 414 |
| 4 | `AsyncStateMachineBox`1[Npgsql.NpgsqlDataReader,Npgsql.NpgsqlCommand+<ExecuteReader>d__122]` | 1.7% | 346 |
| 5 | `AsyncStateMachineBox`1[System.Threading.Tasks.VoidTaskResult,Outbox.EndToEnd.Program+<WriteInboxBusinessAsync>d__36]` | 0.8% | 159 |
| 6 | `Npgsql.NpgsqlParameter`1[System.Int32]` | 0.7% | 152 |
| 7 | `Npgsql.NpgsqlParameter`1[System.Guid]` | 0.7% | 142 |
| 8 | `AsyncStateMachineBox`1[System.Int32,Npgsql.NpgsqlCommand+<ExecuteNonQuery>d__110]` | 0.7% | 138 |
| 9 | `Npgsql.NpgsqlConnection` | 0.6% | 132 |
| 10 | `AsyncStateMachineBox`1[System.Threading.Tasks.VoidTaskResult,Outbox.EndToEnd.Program+Workload+<ProcessAsync>d__51]` | 0.6% | 124 |
| 11 | `Npgsql.NpgsqlCommand` | 0.6% | 119 |
| 12 | `AsyncStateMachineBox`1[System.Threading.Tasks.VoidTaskResult,Npgsql.Internal.NpgsqlConnector+<ExecuteInternalCommand>d__302]` | 0.6% | 115 |
| 13 | `AsyncStateMachineBox`1[System.Threading.Tasks.VoidTaskResult,Npgsql.NpgsqlTransaction+<Commit>d__17]` | 0.5% | 100 |
| 14 | `StateMachineBox`1[Npgsql.IBackendMessage,Npgsql.Internal.NpgsqlConnector+<ReadMessageLong>d__234]` | 0.4% | 82 |
| 15 | `Npgsql.NpgsqlBatchCommand` | 0.3% | 72 |
| 16 | `RabbitMQ.Client.ReadOnlyBasicProperties` | 0.3% | 63 |
| 17 | `AsyncStateMachineBox`1[System.Int32,Npgsql.Internal.NpgsqlReadBuffer+ColumnStream+<<ReadAsync>g__ReadLong|37_0>d]` | 0.3% | 49 |
| 18 | `StateMachineBox`1[Princz.Outbox.IInboxProcessingSession,Princz.Outbox.Persistence.Npgsql.NpgsqlInboxRepository+<BeginProcessingAsync>d__3]` | 0.3% | 58 |
| 19 | `Npgsql.NpgsqlParameter[]` | 0.2% | 49 |
| 20 | `StateMachineBox`1[System.Boolean,Princz.Outbox.Persistence.Npgsql.NpgsqlInboxInsert+<TryInsertAsync>d__6]` | 0.2% | 49 |
| 21 | `Npgsql.Util.ManualResetValueTaskSource`1[Npgsql.Internal.NpgsqlConnector]` | 0.2% | 48 |
| 22 | `<>c__DisplayClass51_0` | 0.2% | 47 |
| 23 | `System.Func`4[Outbox.EndToEnd.Program+Observation,Princz.Outbox.IInboxProcessingSession,System.Threading.CancellationToken,System.Threading.Tasks.ValueTask]` | 0.2% | 42 |
| 24 | `AsyncStateMachineBox`1[System.Int32,Npgsql.Internal.NpgsqlReadBuffer+<ReadWithTimeoutAsync>d__50]` | 0.2% | 32 |
| 25 | `Npgsql.NpgsqlParameterCollection` | 0.2% | 38 |

#### Owner groups

| # | Item | Share | B/msg |
|---|---|---|---|
| 1 | harness: payload decode (Validate) | 83.5% | 17,525 |
| 2 | harness | 5.1% | 1,057 |
| 3 | 3rd-party<-library | 4.9% | 984 |
| 4 | 3rd-party<-harness | 3.0% | 624 |
| 5 | 3rd-party (no caller) | 2.4% | 482 |
| 6 | library | 1.1% | 209 |
| 7 | BCL/runtime only | 0.1% | 11 |

#### Path split (frame nearest the allocation that names a path)

| Path | Share | Window bytes | Divided by | B/msg |
|---|---|---|---|---|
| write | 0.3% | 6,565,250 | 117,600 | 56 |
| dispatch | 1.6% | 32,381,212 | 117,500 | 276 |
| inbox | 97.5% | 1,959,822,272 | 95,761 | 20,466 |
| unattributed | 0.6% | 11,185,889 | 117,600 | 95 |

#### Path x owner (B/msg divided by the path count)

| Path | Owner | Share | B/msg |
|---|---|---|---|
| dispatch | 3rd-party<-library | 0.9% | 150 |
| dispatch | library | 0.4% | 70 |
| dispatch | 3rd-party (no caller) | 0.1% | 24 |
| dispatch | harness | 0.1% | 23 |
| inbox | harness: payload decode (Validate) | 83.5% | 17,525 |
| inbox | harness | 4.9% | 1,022 |
| inbox | 3rd-party<-library | 3.9% | 816 |
| inbox | 3rd-party<-harness | 2.8% | 589 |
| inbox | 3rd-party (no caller) | 1.8% | 374 |
| inbox | library | 0.7% | 140 |
| unattributed | 3rd-party (no caller) | 0.5% | 84 |
| write | 3rd-party<-harness | 0.2% | 26 |
| write | 3rd-party<-library | 0.1% | 18 |

#### Top 25 allocating call sites (first non-BCL frame) with owner

| # | Owner | Call site | Share | B/msg |
|---|---|---|---|---|
| 1 | harness: payload decode (Validate) | Outbox: Outbox.EndToEnd.Program+Workload.Validate | 83.5% | 17,525 |
| 2 | harness | Outbox.EndToEnd.Program.WriteInboxBusinessAsync | 3.7% | 783 |
| 3 | 3rd-party (no caller) | RabbitMQ: RabbitMQ.Client.Impl.Channel.HandleBasicDeliverAsync | 1.0% | 219 |
| 4 | 3rd-party<-harness | Npgsql: Npgsql.NpgsqlDataReader.NextResult <- Outbox.EndToEnd.Program.WriteInboxBusinessAsync | 1.0% | 214 |
| 5 | harness | Outbox.EndToEnd.Program+Workload.ProcessAsync | 1.0% | 213 |
| 6 | 3rd-party<-library | Npgsql: Npgsql.NpgsqlDataReader.NextResult <- Princz.Outbox.Persistence.Npgsql.NpgsqlInboxInsert.TryInsertAsync | 0.9% | 194 |
| 7 | 3rd-party<-library | Npgsql: Npgsql.NpgsqlCommand.ExecuteReader <- Princz.Outbox.Persistence.Npgsql.NpgsqlInboxInsert.TryInsertAsync | 0.8% | 170 |
| 8 | 3rd-party<-harness | Npgsql: Npgsql.NpgsqlCommand.ExecuteReader <- Outbox.EndToEnd.Program.WriteInboxBusinessAsync | 0.8% | 166 |
| 9 | 3rd-party<-harness | Npgsql: Npgsql.NpgsqlCommand.ExecuteNonQuery <- Outbox.EndToEnd.Program.WriteInboxBusinessAsync | 0.7% | 137 |
| 10 | 3rd-party<-library | Npgsql: Npgsql.NpgsqlDataSource.OpenConnectionAsync <- Princz.Outbox.Persistence.Npgsql.NpgsqlInboxRepository.BeginProcessingAsync | 0.6% | 127 |
| 11 | 3rd-party (no caller) | RabbitMQ: RabbitMQ.Client.ReadOnlyBasicProperties..ctor | 0.6% | 120 |
| 12 | 3rd-party<-library | Npgsql: Npgsql.Internal.NpgsqlConnector.ExecuteInternalCommand <- Princz.Outbox.Persistence.Npgsql.NpgsqlInboxRepository+ProcessingSession.CommitAsync | 0.5% | 111 |
| 13 | 3rd-party<-library | Npgsql: Npgsql.NpgsqlTransaction.Commit <- Princz.Outbox.Persistence.Npgsql.NpgsqlInboxRepository+ProcessingSession.CommitAsync | 0.5% | 99 |
| 14 | library | Princz.Outbox.Persistence.Npgsql.NpgsqlInboxRepository.BeginProcessingAsync | 0.4% | 86 |
| 15 | 3rd-party<-library | Npgsql: Npgsql.Internal.NpgsqlConnector.ReadMessageLong <- Princz.Outbox.Persistence.Npgsql.NpgsqlInboxInsert.TryInsertAsync | 0.4% | 77 |
| 16 | 3rd-party (no caller) | Npgsql: Npgsql.BackendMessages.RowDescriptionMessage.Load | 0.4% | 61 |
| 17 | library | Princz.Outbox.Transport.RabbitMq.RabbitMqConfirmedChannel+ConfirmWaiter.Arm | 0.3% | 59 |
| 18 | 3rd-party<-harness | Npgsql: Npgsql.NpgsqlCommand.TruncateStatementsToOne <- Outbox.EndToEnd.Program.WriteInboxBusinessAsync | 0.3% | 72 |
| 19 | 3rd-party<-library | Npgsql: Npgsql.Internal.NpgsqlReadBuffer+ColumnStream+<ReadAsync.ReadLong>d <- Princz.Outbox.Persistence.Npgsql.NpgsqlOutboxStore.ReadMessagesAsync | 0.3% | 49 |
| 20 | library | Princz.Outbox.Persistence.Npgsql.NpgsqlInboxInsert.TryInsertAsync | 0.2% | 49 |
| 21 | 3rd-party<-library | Npgsql: Npgsql.Internal.NpgsqlReadBuffer.ReadWithTimeoutAsync <- Princz.Outbox.Persistence.Npgsql.NpgsqlOutboxStore.ReadMessagesAsync | 0.2% | 32 |
| 22 | 3rd-party (no caller) | RabbitMQ: RabbitMQ.Client.Events.AsyncEventingBasicConsumer.HandleBasicDeliverAsync | 0.2% | 35 |
| 23 | 3rd-party<-library | Npgsql: Npgsql.NpgsqlConnection.BeginTransaction <- Princz.Outbox.Persistence.Npgsql.NpgsqlInboxRepository.BeginProcessingAsync | 0.2% | 33 |
| 24 | 3rd-party<-library | Npgsql: Npgsql.Internal.NpgsqlReadBuffer+<ReadAsync.ReadAsyncLong>d <- Princz.Outbox.Persistence.Npgsql.NpgsqlOutboxStore.ReadMessagesAsync | 0.2% | 26 |
| 25 | 3rd-party<-harness | DotNext: DotNext.Buffers.PoolingArrayBufferWriter.Resize <- Outbox.EndToEnd.BenchmarkJsonContext.BenchmarkEventSerializeHandler | 0.2% | 26 |

#### Top 15 call sites with type

| # | Owner | Call site | Share | B/msg |
|---|---|---|---|---|
| 1 | harness: payload decode (Validate) | Outbox: Outbox.EndToEnd.Program+Workload.Validate -> `System.String` | 73.5% | 15,432 |
| 2 | harness: payload decode (Validate) | Outbox: Outbox.EndToEnd.Program+Workload.Validate -> `Outbox.EndToEnd.BenchmarkEvent` | 9.9% | 2,073 |
| 3 | 3rd-party<-harness | Npgsql: Npgsql.NpgsqlDataReader.NextResult <- Outbox.EndToEnd.Program.WriteInboxBusinessAsync -> `AsyncStateMachineBox`1[System.Boolean,Npgsql.NpgsqlDataReader+<NextResult>d__52]` | 1.0% | 214 |
| 4 | 3rd-party<-library | Npgsql: Npgsql.NpgsqlDataReader.NextResult <- Princz.Outbox.Persistence.Npgsql.NpgsqlInboxInsert.TryInsertAsync -> `AsyncStateMachineBox`1[System.Boolean,Npgsql.NpgsqlDataReader+<NextResult>d__52]` | 0.9% | 194 |
| 5 | 3rd-party<-library | Npgsql: Npgsql.NpgsqlCommand.ExecuteReader <- Princz.Outbox.Persistence.Npgsql.NpgsqlInboxInsert.TryInsertAsync -> `AsyncStateMachineBox`1[Npgsql.NpgsqlDataReader,Npgsql.NpgsqlCommand+<ExecuteReader>d__122]` | 0.8% | 170 |
| 6 | 3rd-party<-harness | Npgsql: Npgsql.NpgsqlCommand.ExecuteReader <- Outbox.EndToEnd.Program.WriteInboxBusinessAsync -> `AsyncStateMachineBox`1[Npgsql.NpgsqlDataReader,Npgsql.NpgsqlCommand+<ExecuteReader>d__122]` | 0.8% | 166 |
| 7 | harness | Outbox.EndToEnd.Program.WriteInboxBusinessAsync -> `AsyncStateMachineBox`1[System.Threading.Tasks.VoidTaskResult,Outbox.EndToEnd.Program+<WriteInboxBusinessAsync>d__36]` | 0.8% | 159 |
| 8 | 3rd-party (no caller) | RabbitMQ: RabbitMQ.Client.Impl.Channel.HandleBasicDeliverAsync -> `System.String` | 0.7% | 156 |
| 9 | harness | Outbox.EndToEnd.Program.WriteInboxBusinessAsync -> `Npgsql.NpgsqlParameter`1[System.Int32]` | 0.7% | 152 |
| 10 | harness | Outbox.EndToEnd.Program.WriteInboxBusinessAsync -> `Npgsql.NpgsqlParameter`1[System.Guid]` | 0.7% | 142 |
| 11 | 3rd-party<-harness | Npgsql: Npgsql.NpgsqlCommand.ExecuteNonQuery <- Outbox.EndToEnd.Program.WriteInboxBusinessAsync -> `AsyncStateMachineBox`1[System.Int32,Npgsql.NpgsqlCommand+<ExecuteNonQuery>d__110]` | 0.7% | 137 |
| 12 | 3rd-party<-library | Npgsql: Npgsql.NpgsqlDataSource.OpenConnectionAsync <- Princz.Outbox.Persistence.Npgsql.NpgsqlInboxRepository.BeginProcessingAsync -> `Npgsql.NpgsqlConnection` | 0.6% | 127 |
| 13 | harness | Outbox.EndToEnd.Program+Workload.ProcessAsync -> `AsyncStateMachineBox`1[System.Threading.Tasks.VoidTaskResult,Outbox.EndToEnd.Program+Workload+<ProcessAsync>d__51]` | 0.6% | 124 |
| 14 | 3rd-party (no caller) | RabbitMQ: RabbitMQ.Client.ReadOnlyBasicProperties..ctor -> `System.String` | 0.6% | 120 |
| 15 | harness | Outbox.EndToEnd.Program.WriteInboxBusinessAsync -> `Npgsql.NpgsqlCommand` | 0.6% | 119 |

#### Princz.Outbox frames, inclusive (rooted view)

| # | Frame | Share | B/msg |
|---|---|---|---|
| 1 | Princz.Outbox.InboxProcessor.AttemptAsync | 12.0% | 2,519 |
| 2 | Princz.Outbox.Persistence.Npgsql.NpgsqlInboxRepository.BeginProcessingAsync | 10.1% | 2,114 |
| 3 | Princz.Outbox.Persistence.Npgsql.NpgsqlInboxInsert.TryInsertAsync | 9.0% | 1,894 |
| 4 | Princz.Outbox.InboxProcessor.ProcessAsync | 3.4% | 720 |
| 5 | Princz.Outbox.Persistence.Npgsql.NpgsqlInboxRepository.ExecuteProcessingAsync | 3.4% | 720 |
| 6 | Princz.Outbox.Persistence.Npgsql.NpgsqlInboxRepository+ProcessingSession.CommitAsync | 1.0% | 210 |
| 7 | Princz.Outbox.Persistence.Npgsql.NpgsqlOutboxStore.ReadMessagesAsync | 0.8% | 129 |
| 8 | Princz.Outbox.OutboxDispatcher.PublishInWindowAsync | 0.5% | 85 |
| 9 | Princz.Outbox.Transport.RabbitMq.RabbitMqConfirmedChannel.TrySend | 0.5% | 80 |
| 10 | Princz.Outbox.Transport.RabbitMq.RabbitMqOutboxPublisher.PublishAsync | 0.5% | 80 |
| 11 | Princz.Outbox.OutboxDispatcher+PublishWindow.Add | 0.5% | 80 |
| 12 | Princz.Outbox.Transport.RabbitMq.RabbitMqConfirmedChannel+ConfirmWaiter.Arm | 0.3% | 59 |
| 13 | Princz.Outbox.Persistence.Npgsql.NpgsqlOutboxStore.ReadBatchAsync | 0.2% | 42 |
| 14 | Princz.Outbox.OutboxDispatcher.DispatchAsync | 0.2% | 34 |
| 15 | Princz.Outbox.Persistence.Npgsql.NpgsqlArrayOutboxUnitOfWork.AddOutboxMessage | 0.2% | 26 |
| 16 | Princz.Outbox.SystemTextJsonOutboxSerializer.Serialize | 0.2% | 26 |
| 17 | Princz.Outbox.Persistence.Npgsql.NpgsqlArrayOutboxUnitOfWork.CommitAsync | 0.1% | 23 |
| 18 | Princz.Outbox.OutboxPipeline+Drain.RunWaveAsync | 0.1% | 14 |
| 19 | Princz.Outbox.Persistence.Npgsql.NpgsqlOutboxReadBatch.SaveAsync | 0.1% | 11 |
| 20 | Princz.Outbox.OutboxPipeline+Drain.RunAsync | 0.1% | 10 |

