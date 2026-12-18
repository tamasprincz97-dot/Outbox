Sampled AllocationTick bytes: 998,339,928 in 9,155 events; window 59.3 s; alloc-rate counter sum 932,940,608 B over 60 intervals; GC starts 60.
Window messages: produced 67,700, dispatched 63,600, consumed 44,154. Whole process: 13,781 B per produced message, 21,129 B per consumed message.

#### Top 25 allocated types

| # | Item | Share | B/msg |
|---|---|---|---|
| 1 | `System.String` | 74.1% | 15,603 |
| 2 | `Outbox.EndToEnd.BenchmarkEvent` | 12.5% | 2,639 |
| 3 | `AsyncStateMachineBox`1[System.Boolean,Npgsql.NpgsqlDataReader+<NextResult>d__52]` | 1.8% | 378 |
| 4 | `AsyncStateMachineBox`1[Npgsql.NpgsqlDataReader,Npgsql.NpgsqlCommand+<ExecuteReader>d__122]` | 1.6% | 330 |
| 5 | `AsyncStateMachineBox`1[System.Int32,Npgsql.NpgsqlCommand+<ExecuteNonQuery>d__110]` | 0.8% | 159 |
| 6 | `Npgsql.NpgsqlParameter`1[System.Guid]` | 0.7% | 149 |
| 7 | `Npgsql.NpgsqlParameter`1[System.Int32]` | 0.6% | 121 |
| 8 | `AsyncStateMachineBox`1[System.Threading.Tasks.VoidTaskResult,Outbox.EndToEnd.Program+<WriteInboxBusinessAsync>d__36]` | 0.6% | 121 |
| 9 | `AsyncStateMachineBox`1[System.Threading.Tasks.VoidTaskResult,Npgsql.Internal.NpgsqlConnector+<ExecuteInternalCommand>d__302]` | 0.5% | 112 |
| 10 | `Npgsql.NpgsqlCommand` | 0.5% | 110 |
| 11 | `RabbitMQ.Client.ReadOnlyBasicProperties` | 0.4% | 94 |
| 12 | `AsyncStateMachineBox`1[System.Threading.Tasks.VoidTaskResult,Npgsql.NpgsqlTransaction+<Commit>d__17]` | 0.4% | 91 |
| 13 | `Npgsql.NpgsqlConnection` | 0.4% | 88 |
| 14 | `StateMachineBox`1[Npgsql.IBackendMessage,Npgsql.Internal.NpgsqlConnector+<ReadMessageLong>d__234]` | 0.4% | 79 |
| 15 | `Npgsql.NpgsqlBatchCommand` | 0.4% | 76 |
| 16 | `AsyncStateMachineBox`1[System.Threading.Tasks.VoidTaskResult,Outbox.EndToEnd.Program+Workload+<ProcessAsync>d__51]` | 0.4% | 76 |
| 17 | `AsyncStateMachineBox`1[System.Threading.Tasks.VoidTaskResult,RabbitMQ.Client.Impl.InboundFrame+<ReadFromPipeAsync>d__14]` | 0.3% | 42 |
| 18 | `<>c__DisplayClass51_0` | 0.2% | 52 |
| 19 | `StateMachineBox`1[Princz.Outbox.IInboxProcessingSession,Princz.Outbox.Persistence.Npgsql.NpgsqlInboxRepository+<BeginProcessingAsync>d__3]` | 0.2% | 52 |
| 20 | `Npgsql.NpgsqlParameter[]` | 0.2% | 49 |
| 21 | `System.Byte[]` | 0.2% | 30 |
| 22 | `Npgsql.Util.ManualResetValueTaskSource`1[Npgsql.Internal.NpgsqlConnector]` | 0.2% | 45 |
| 23 | `AsyncStateMachineBox`1[System.Int32,Npgsql.Internal.NpgsqlReadBuffer+ColumnStream+<<ReadAsync>g__ReadLong|37_0>d]` | 0.2% | 28 |
| 24 | `<>c__DisplayClass167_0` | 0.2% | 40 |
| 25 | `RabbitMQ.Client.Events.BasicDeliverEventArgs` | 0.2% | 36 |

#### Owner groups

| # | Item | Share | B/msg |
|---|---|---|---|
| 1 | harness: payload decode (Validate) | 84.7% | 17,893 |
| 2 | 3rd-party<-library | 4.2% | 840 |
| 3 | harness | 4.1% | 859 |
| 4 | 3rd-party<-harness | 3.2% | 660 |
| 5 | 3rd-party (no caller) | 2.5% | 486 |
| 6 | library | 0.9% | 163 |
| 7 | BCL/runtime only | 0.2% | 34 |

#### Path split (frame nearest the allocation that names a path)

| Path | Share | Window bytes | Divided by | B/msg |
|---|---|---|---|---|
| write | 0.4% | 4,126,193 | 67,700 | 61 |
| dispatch | 1.6% | 14,664,227 | 63,600 | 231 |
| inbox | 97.2% | 906,412,191 | 44,154 | 20,528 |
| unattributed | 0.8% | 7,737,997 | 67,700 | 114 |

#### Path x owner (B/msg divided by the path count)

| Path | Owner | Share | B/msg |
|---|---|---|---|
| dispatch | 3rd-party<-library | 0.7% | 107 |
| dispatch | library | 0.5% | 69 |
| dispatch | 3rd-party (no caller) | 0.2% | 23 |
| dispatch | 3rd-party<-harness | 0.1% | 16 |
| dispatch | harness | 0.1% | 16 |
| inbox | harness: payload decode (Validate) | 84.7% | 17,893 |
| inbox | harness | 3.9% | 831 |
| inbox | 3rd-party<-library | 3.4% | 714 |
| inbox | 3rd-party<-harness | 2.9% | 615 |
| inbox | 3rd-party (no caller) | 1.8% | 382 |
| inbox | library | 0.4% | 94 |
| unattributed | 3rd-party (no caller) | 0.6% | 81 |
| unattributed | BCL/runtime only | 0.2% | 34 |
| write | 3rd-party<-harness | 0.2% | 29 |
| write | 3rd-party<-library | 0.1% | 19 |

#### Top 25 allocating call sites (first non-BCL frame) with owner

| # | Owner | Call site | Share | B/msg |
|---|---|---|---|---|
| 1 | harness: payload decode (Validate) | Outbox: Outbox.EndToEnd.Program+Workload.Validate | 84.7% | 17,893 |
| 2 | harness | Outbox.EndToEnd.Program.WriteInboxBusinessAsync | 3.1% | 662 |
| 3 | 3rd-party<-harness | Npgsql: Npgsql.NpgsqlDataReader.NextResult <- Outbox.EndToEnd.Program.WriteInboxBusinessAsync | 1.0% | 220 |
| 4 | 3rd-party (no caller) | RabbitMQ: RabbitMQ.Client.Impl.Channel.HandleBasicDeliverAsync | 1.0% | 218 |
| 5 | 3rd-party<-harness | Npgsql: Npgsql.NpgsqlCommand.ExecuteReader <- Outbox.EndToEnd.Program.WriteInboxBusinessAsync | 0.8% | 164 |
| 6 | harness | Outbox.EndToEnd.Program+Workload.ProcessAsync | 0.8% | 162 |
| 7 | 3rd-party<-harness | Npgsql: Npgsql.NpgsqlCommand.ExecuteNonQuery <- Outbox.EndToEnd.Program.WriteInboxBusinessAsync | 0.7% | 157 |
| 8 | 3rd-party<-library | Npgsql: Npgsql.NpgsqlCommand.ExecuteReader <- Princz.Outbox.Persistence.Npgsql.NpgsqlInboxInsert.TryInsertAsync | 0.7% | 155 |
| 9 | 3rd-party<-library | Npgsql: Npgsql.NpgsqlDataReader.NextResult <- Princz.Outbox.Persistence.Npgsql.NpgsqlInboxInsert.TryInsertAsync | 0.7% | 150 |
| 10 | 3rd-party (no caller) | RabbitMQ: RabbitMQ.Client.ReadOnlyBasicProperties..ctor | 0.6% | 128 |
| 11 | 3rd-party<-library | Npgsql: Npgsql.Internal.NpgsqlConnector.ExecuteInternalCommand <- Princz.Outbox.Persistence.Npgsql.NpgsqlInboxRepository+ProcessingSession.CommitAsync | 0.5% | 112 |
| 12 | library | Princz.Outbox.Transport.RabbitMq.RabbitMqConfirmedChannel+ConfirmWaiter.Arm | 0.4% | 65 |
| 13 | 3rd-party<-library | Npgsql: Npgsql.NpgsqlTransaction.Commit <- Princz.Outbox.Persistence.Npgsql.NpgsqlInboxRepository+ProcessingSession.CommitAsync | 0.4% | 90 |
| 14 | 3rd-party<-library | Npgsql: Npgsql.NpgsqlDataSource.OpenConnectionAsync <- Princz.Outbox.Persistence.Npgsql.NpgsqlInboxRepository.BeginProcessingAsync | 0.4% | 85 |
| 15 | 3rd-party<-library | Npgsql: Npgsql.Internal.NpgsqlConnector.ReadMessageLong <- Princz.Outbox.Persistence.Npgsql.NpgsqlInboxInsert.TryInsertAsync | 0.4% | 76 |
| 16 | 3rd-party<-harness | Npgsql: Npgsql.NpgsqlCommand.TruncateStatementsToOne <- Outbox.EndToEnd.Program.WriteInboxBusinessAsync | 0.4% | 74 |
| 17 | library | Princz.Outbox.Persistence.Npgsql.NpgsqlInboxRepository.BeginProcessingAsync | 0.4% | 74 |
| 18 | 3rd-party (no caller) | RabbitMQ: RabbitMQ.Client.Impl.InboundFrame.ReadFromPipeAsync | 0.3% | 42 |
| 19 | 3rd-party (no caller) | Npgsql: Npgsql.BackendMessages.RowDescriptionMessage.Load | 0.3% | 38 |
| 20 | BCL/runtime only | (no user frame) | 0.2% | 34 |
| 21 | 3rd-party<-harness | DotNext: DotNext.Buffers.PoolingArrayBufferWriter.Resize <- Outbox.EndToEnd.BenchmarkJsonContext.BenchmarkEventSerializeHandler | 0.2% | 29 |
| 22 | 3rd-party<-library | Npgsql: Npgsql.Internal.NpgsqlReadBuffer+ColumnStream+<ReadAsync.ReadLong>d <- Princz.Outbox.Persistence.Npgsql.NpgsqlOutboxStore.ReadMessagesAsync | 0.2% | 28 |
| 23 | 3rd-party<-library | Npgsql: Npgsql.NpgsqlConnection.BeginTransaction <- Princz.Outbox.Persistence.Npgsql.NpgsqlInboxRepository.BeginProcessingAsync | 0.2% | 40 |
| 24 | 3rd-party (no caller) | RabbitMQ: RabbitMQ.Client.Events.AsyncEventingBasicConsumer.HandleBasicDeliverAsync | 0.2% | 36 |
| 25 | 3rd-party (no caller) | RabbitMQ: RabbitMQ.Client.Impl.Channel.HandleBasicAckAsync | 0.2% | 23 |

#### Top 15 call sites with type

| # | Owner | Call site | Share | B/msg |
|---|---|---|---|---|
| 1 | harness: payload decode (Validate) | Outbox: Outbox.EndToEnd.Program+Workload.Validate -> `System.String` | 72.1% | 15,224 |
| 2 | harness: payload decode (Validate) | Outbox: Outbox.EndToEnd.Program+Workload.Validate -> `Outbox.EndToEnd.BenchmarkEvent` | 12.5% | 2,639 |
| 3 | 3rd-party<-harness | Npgsql: Npgsql.NpgsqlDataReader.NextResult <- Outbox.EndToEnd.Program.WriteInboxBusinessAsync -> `AsyncStateMachineBox`1[System.Boolean,Npgsql.NpgsqlDataReader+<NextResult>d__52]` | 1.0% | 220 |
| 4 | 3rd-party<-harness | Npgsql: Npgsql.NpgsqlCommand.ExecuteReader <- Outbox.EndToEnd.Program.WriteInboxBusinessAsync -> `AsyncStateMachineBox`1[Npgsql.NpgsqlDataReader,Npgsql.NpgsqlCommand+<ExecuteReader>d__122]` | 0.8% | 164 |
| 5 | 3rd-party<-harness | Npgsql: Npgsql.NpgsqlCommand.ExecuteNonQuery <- Outbox.EndToEnd.Program.WriteInboxBusinessAsync -> `AsyncStateMachineBox`1[System.Int32,Npgsql.NpgsqlCommand+<ExecuteNonQuery>d__110]` | 0.7% | 157 |
| 6 | 3rd-party<-library | Npgsql: Npgsql.NpgsqlCommand.ExecuteReader <- Princz.Outbox.Persistence.Npgsql.NpgsqlInboxInsert.TryInsertAsync -> `AsyncStateMachineBox`1[Npgsql.NpgsqlDataReader,Npgsql.NpgsqlCommand+<ExecuteReader>d__122]` | 0.7% | 155 |
| 7 | 3rd-party<-library | Npgsql: Npgsql.NpgsqlDataReader.NextResult <- Princz.Outbox.Persistence.Npgsql.NpgsqlInboxInsert.TryInsertAsync -> `AsyncStateMachineBox`1[System.Boolean,Npgsql.NpgsqlDataReader+<NextResult>d__52]` | 0.7% | 150 |
| 8 | harness | Outbox.EndToEnd.Program.WriteInboxBusinessAsync -> `Npgsql.NpgsqlParameter`1[System.Guid]` | 0.7% | 146 |
| 9 | 3rd-party (no caller) | RabbitMQ: RabbitMQ.Client.ReadOnlyBasicProperties..ctor -> `System.String` | 0.6% | 128 |
| 10 | 3rd-party (no caller) | RabbitMQ: RabbitMQ.Client.Impl.Channel.HandleBasicDeliverAsync -> `System.String` | 0.6% | 123 |
| 11 | harness | Outbox.EndToEnd.Program.WriteInboxBusinessAsync -> `AsyncStateMachineBox`1[System.Threading.Tasks.VoidTaskResult,Outbox.EndToEnd.Program+<WriteInboxBusinessAsync>d__36]` | 0.6% | 121 |
| 12 | harness | Outbox.EndToEnd.Program.WriteInboxBusinessAsync -> `Npgsql.NpgsqlParameter`1[System.Int32]` | 0.6% | 119 |
| 13 | 3rd-party<-library | Npgsql: Npgsql.Internal.NpgsqlConnector.ExecuteInternalCommand <- Princz.Outbox.Persistence.Npgsql.NpgsqlInboxRepository+ProcessingSession.CommitAsync -> `AsyncStateMachineBox`1[System.Threading.Tasks.VoidTaskResult,Npgsql.Internal.NpgsqlConnector+<ExecuteInternalCommand>d__302]` | 0.5% | 112 |
| 14 | harness | Outbox.EndToEnd.Program.WriteInboxBusinessAsync -> `Npgsql.NpgsqlCommand` | 0.5% | 110 |
| 15 | 3rd-party (no caller) | RabbitMQ: RabbitMQ.Client.Impl.Channel.HandleBasicDeliverAsync -> `RabbitMQ.Client.ReadOnlyBasicProperties` | 0.4% | 94 |

#### Princz.Outbox frames, inclusive (rooted view)

| # | Frame | Share | B/msg |
|---|---|---|---|
| 1 | Princz.Outbox.InboxProcessor.AttemptAsync | 10.6% | 2,230 |
| 2 | Princz.Outbox.Persistence.Npgsql.NpgsqlInboxRepository.BeginProcessingAsync | 8.9% | 1,881 |
| 3 | Princz.Outbox.Persistence.Npgsql.NpgsqlInboxInsert.TryInsertAsync | 8.1% | 1,704 |
| 4 | Princz.Outbox.InboxProcessor.ProcessAsync | 2.8% | 584 |
| 5 | Princz.Outbox.Persistence.Npgsql.NpgsqlInboxRepository.ExecuteProcessingAsync | 2.8% | 584 |
| 6 | Princz.Outbox.Persistence.Npgsql.NpgsqlInboxRepository+ProcessingSession.CommitAsync | 1.0% | 202 |
| 7 | Princz.Outbox.Persistence.Npgsql.NpgsqlOutboxStore.ReadMessagesAsync | 0.7% | 98 |
| 8 | Princz.Outbox.OutboxDispatcher.PublishInWindowAsync | 0.6% | 90 |
| 9 | Princz.Outbox.Transport.RabbitMq.RabbitMqOutboxPublisher.PublishAsync | 0.6% | 83 |
| 10 | Princz.Outbox.OutboxDispatcher+PublishWindow.Add | 0.6% | 83 |
| 11 | Princz.Outbox.Transport.RabbitMq.RabbitMqConfirmedChannel.TrySend | 0.6% | 83 |
| 12 | Princz.Outbox.Transport.RabbitMq.RabbitMqConfirmedChannel+ConfirmWaiter.Arm | 0.4% | 65 |
| 13 | Princz.Outbox.Persistence.Npgsql.NpgsqlOutboxStore.ReadBatchAsync | 0.2% | 36 |
| 14 | Princz.Outbox.OutboxDispatcher.DispatchAsync | 0.2% | 34 |
| 15 | Princz.Outbox.Persistence.Npgsql.NpgsqlOutboxUnitOfWork.CommitAsync | 0.2% | 32 |
| 16 | Princz.Outbox.Persistence.Npgsql.NpgsqlOutboxUnitOfWork.AddOutboxMessage | 0.2% | 29 |
| 17 | Princz.Outbox.SystemTextJsonOutboxSerializer.Serialize | 0.2% | 29 |
| 18 | Princz.Outbox.Persistence.Npgsql.NpgsqlOutboxUnitOfWork.WriteCopyAsync | 0.1% | 18 |
| 19 | Princz.Outbox.Persistence.Npgsql.NpgsqlOutboxReadBatch.SaveAsync | 0.1% | 12 |
| 20 | Princz.Outbox.OutboxPipeline+Drain.RunLaneAsync | 0.0% | 5 |

