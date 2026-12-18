Sampled AllocationTick bytes: 1,440,686,536 in 13,180 events; window 60.0 s; alloc-rate counter sum 1,345,708,776 B over 60 intervals; GC starts 85.
Window messages: produced 83,500, dispatched 82,600, consumed 64,084. Whole process: 16,116 B per produced message, 20,999 B per consumed message.

#### Top 25 allocated types

| # | Item | Share | B/msg |
|---|---|---|---|
| 1 | `System.String` | 75.1% | 15,740 |
| 2 | `Outbox.EndToEnd.BenchmarkEvent` | 11.6% | 2,428 |
| 3 | `AsyncStateMachineBox`1[System.Boolean,Npgsql.NpgsqlDataReader+<NextResult>d__52]` | 1.8% | 368 |
| 4 | `AsyncStateMachineBox`1[Npgsql.NpgsqlDataReader,Npgsql.NpgsqlCommand+<ExecuteReader>d__122]` | 1.3% | 277 |
| 5 | `AsyncStateMachineBox`1[System.Int32,Npgsql.NpgsqlCommand+<ExecuteNonQuery>d__110]` | 0.7% | 152 |
| 6 | `AsyncStateMachineBox`1[System.Threading.Tasks.VoidTaskResult,Outbox.EndToEnd.Program+<WriteInboxBusinessAsync>d__36]` | 0.7% | 141 |
| 7 | `Npgsql.NpgsqlParameter`1[System.Guid]` | 0.6% | 136 |
| 8 | `Npgsql.NpgsqlParameter`1[System.Int32]` | 0.6% | 121 |
| 9 | `Npgsql.NpgsqlConnection` | 0.5% | 101 |
| 10 | `Npgsql.NpgsqlCommand` | 0.5% | 97 |
| 11 | `AsyncStateMachineBox`1[System.Threading.Tasks.VoidTaskResult,Npgsql.Internal.NpgsqlConnector+<ExecuteInternalCommand>d__302]` | 0.5% | 96 |
| 12 | `AsyncStateMachineBox`1[System.Threading.Tasks.VoidTaskResult,Outbox.EndToEnd.Program+Workload+<ProcessAsync>d__51]` | 0.4% | 94 |
| 13 | `Npgsql.NpgsqlBatchCommand` | 0.4% | 89 |
| 14 | `StateMachineBox`1[Princz.Outbox.IInboxProcessingSession,Princz.Outbox.Persistence.Npgsql.NpgsqlInboxRepository+<BeginProcessingAsync>d__3]` | 0.4% | 79 |
| 15 | `System.Byte[]` | 0.4% | 58 |
| 16 | `RabbitMQ.Client.ReadOnlyBasicProperties` | 0.4% | 76 |
| 17 | `AsyncStateMachineBox`1[System.Threading.Tasks.VoidTaskResult,Npgsql.NpgsqlTransaction+<Commit>d__17]` | 0.3% | 70 |
| 18 | `StateMachineBox`1[Npgsql.IBackendMessage,Npgsql.Internal.NpgsqlConnector+<ReadMessageLong>d__234]` | 0.3% | 67 |
| 19 | `AsyncStateMachineBox`1[System.Threading.Tasks.VoidTaskResult,RabbitMQ.Client.Impl.InboundFrame+<ReadFromPipeAsync>d__14]` | 0.3% | 50 |
| 20 | `Npgsql.NpgsqlParameter[]` | 0.2% | 51 |
| 21 | `Npgsql.NpgsqlParameterCollection` | 0.2% | 46 |
| 22 | `AsyncStateMachineBox`1[System.Int32,Npgsql.Internal.NpgsqlReadBuffer+<<ReadAsync>g__ReadAsyncLong|75_0>d]` | 0.2% | 35 |
| 23 | `AsyncStateMachineBox`1[System.Int32,Npgsql.Internal.NpgsqlReadBuffer+ColumnStream+<<ReadAsync>g__ReadLong|37_0>d]` | 0.2% | 35 |
| 24 | `ProcessingSession` | 0.2% | 39 |
| 25 | `RabbitMQ.Client.Events.BasicAckEventArgs` | 0.2% | 30 |

#### Owner groups

| # | Item | Share | B/msg |
|---|---|---|---|
| 1 | harness: payload decode (Validate) | 84.5% | 17,747 |
| 2 | harness | 4.4% | 904 |
| 3 | 3rd-party<-library | 4.3% | 847 |
| 4 | 3rd-party (no caller) | 2.8% | 551 |
| 5 | 3rd-party<-harness | 2.7% | 574 |
| 6 | library | 1.1% | 221 |
| 7 | BCL/runtime only | 0.1% | 17 |

#### Path split (frame nearest the allocation that names a path)

| Path | Share | Window bytes | Divided by | B/msg |
|---|---|---|---|---|
| write | 0.6% | 7,758,349 | 83,500 | 93 |
| dispatch | 1.5% | 20,721,400 | 82,600 | 251 |
| inbox | 97.1% | 1,306,913,009 | 64,084 | 20,394 |
| unattributed | 0.8% | 10,316,018 | 83,500 | 124 |

#### Path x owner (B/msg divided by the path count)

| Path | Owner | Share | B/msg |
|---|---|---|---|
| dispatch | 3rd-party<-library | 0.8% | 126 |
| dispatch | library | 0.4% | 62 |
| dispatch | 3rd-party (no caller) | 0.2% | 30 |
| dispatch | harness | 0.1% | 23 |
| inbox | harness: payload decode (Validate) | 84.5% | 17,747 |
| inbox | harness | 4.1% | 862 |
| inbox | 3rd-party<-library | 3.1% | 648 |
| inbox | 3rd-party<-harness | 2.7% | 565 |
| inbox | 3rd-party (no caller) | 2.0% | 415 |
| inbox | library | 0.8% | 158 |
| unattributed | 3rd-party (no caller) | 0.7% | 107 |
| unattributed | BCL/runtime only | 0.1% | 17 |
| write | 3rd-party<-library | 0.5% | 73 |
| write | harness | 0.1% | 19 |

#### Top 25 allocating call sites (first non-BCL frame) with owner

| # | Owner | Call site | Share | B/msg |
|---|---|---|---|---|
| 1 | harness: payload decode (Validate) | MessagePack: MessagePack.Formatters.NullableStringFormatter.Deserialize | 73.0% | 15,319 |
| 2 | harness: payload decode (Validate) | MessagePack: MessagePack.Formatters.Outbox_EndToEnd_BenchmarkEventFormatter1.Deserialize | 11.6% | 2,428 |
| 3 | harness | Outbox.EndToEnd.Program.WriteInboxBusinessAsync | 3.3% | 692 |
| 4 | 3rd-party (no caller) | RabbitMQ: RabbitMQ.Client.Impl.Channel.HandleBasicDeliverAsync | 1.1% | 230 |
| 5 | 3rd-party<-harness | Npgsql: Npgsql.NpgsqlDataReader.NextResult <- Outbox.EndToEnd.Program.WriteInboxBusinessAsync | 0.9% | 183 |
| 6 | 3rd-party<-library | Npgsql: Npgsql.NpgsqlDataReader.NextResult <- Princz.Outbox.Persistence.Npgsql.NpgsqlInboxInsert.TryInsertAsync | 0.9% | 179 |
| 7 | harness | Outbox.EndToEnd.Program+Workload.ProcessAsync | 0.7% | 156 |
| 8 | 3rd-party<-harness | Npgsql: Npgsql.NpgsqlCommand.ExecuteNonQuery <- Outbox.EndToEnd.Program.WriteInboxBusinessAsync | 0.7% | 147 |
| 9 | 3rd-party<-harness | Npgsql: Npgsql.NpgsqlCommand.ExecuteReader <- Outbox.EndToEnd.Program.WriteInboxBusinessAsync | 0.7% | 147 |
| 10 | 3rd-party (no caller) | RabbitMQ: RabbitMQ.Client.ReadOnlyBasicProperties..ctor | 0.7% | 147 |
| 11 | 3rd-party<-library | Npgsql: Npgsql.NpgsqlCommand.ExecuteReader <- Princz.Outbox.Persistence.Npgsql.NpgsqlInboxInsert.TryInsertAsync | 0.6% | 125 |
| 12 | library | Princz.Outbox.Persistence.Npgsql.NpgsqlInboxRepository.BeginProcessingAsync | 0.6% | 118 |
| 13 | 3rd-party<-library | Npgsql: Npgsql.NpgsqlDataSource.OpenConnectionAsync <- Princz.Outbox.Persistence.Npgsql.NpgsqlInboxRepository.BeginProcessingAsync | 0.5% | 96 |
| 14 | 3rd-party<-library | Npgsql: Npgsql.Internal.NpgsqlConnector.ExecuteInternalCommand <- Princz.Outbox.Persistence.Npgsql.NpgsqlInboxRepository+ProcessingSession.CommitAsync | 0.4% | 94 |
| 15 | 3rd-party<-harness | Npgsql: Npgsql.NpgsqlCommand.TruncateStatementsToOne <- Outbox.EndToEnd.Program.WriteInboxBusinessAsync | 0.4% | 88 |
| 16 | 3rd-party<-library | DotNext: DotNext.Buffers.PoolingArrayBufferWriter.Resize <- Princz.Outbox.Serialization.MessagePack.MessagePackOutboxSerializer.Serialize | 0.4% | 57 |
| 17 | 3rd-party (no caller) | Npgsql: Npgsql.BackendMessages.RowDescriptionMessage.Load | 0.4% | 57 |
| 18 | library | Princz.Outbox.Transport.RabbitMq.RabbitMqConfirmedChannel+ConfirmWaiter.Arm | 0.3% | 54 |
| 19 | 3rd-party<-library | Npgsql: Npgsql.NpgsqlTransaction.Commit <- Princz.Outbox.Persistence.Npgsql.NpgsqlInboxRepository+ProcessingSession.CommitAsync | 0.3% | 70 |
| 20 | 3rd-party (no caller) | RabbitMQ: RabbitMQ.Client.Impl.InboundFrame.ReadFromPipeAsync | 0.3% | 50 |
| 21 | 3rd-party<-library | Npgsql: Npgsql.Internal.NpgsqlConnector.ReadMessageLong <- Princz.Outbox.Persistence.Npgsql.NpgsqlInboxInsert.TryInsertAsync | 0.3% | 62 |
| 22 | 3rd-party<-library | Npgsql: Npgsql.Internal.NpgsqlReadBuffer+<ReadAsync.ReadAsyncLong>d <- Princz.Outbox.Persistence.Npgsql.NpgsqlOutboxStore.ReadMessagesAsync | 0.2% | 35 |
| 23 | 3rd-party<-library | Npgsql: Npgsql.Internal.NpgsqlReadBuffer+ColumnStream+<ReadAsync.ReadLong>d <- Princz.Outbox.Persistence.Npgsql.NpgsqlOutboxStore.ReadMessagesAsync | 0.2% | 35 |
| 24 | 3rd-party (no caller) | RabbitMQ: RabbitMQ.Client.Impl.Channel.HandleBasicAckAsync | 0.2% | 30 |
| 25 | 3rd-party (no caller) | RabbitMQ: RabbitMQ.Client.Events.AsyncEventingBasicConsumer.HandleBasicDeliverAsync | 0.2% | 37 |

#### Top 15 call sites with type

| # | Owner | Call site | Share | B/msg |
|---|---|---|---|---|
| 1 | harness: payload decode (Validate) | MessagePack: MessagePack.Formatters.NullableStringFormatter.Deserialize -> `System.String` | 73.0% | 15,319 |
| 2 | harness: payload decode (Validate) | MessagePack: MessagePack.Formatters.Outbox_EndToEnd_BenchmarkEventFormatter1.Deserialize -> `Outbox.EndToEnd.BenchmarkEvent` | 11.6% | 2,428 |
| 3 | 3rd-party<-harness | Npgsql: Npgsql.NpgsqlDataReader.NextResult <- Outbox.EndToEnd.Program.WriteInboxBusinessAsync -> `AsyncStateMachineBox`1[System.Boolean,Npgsql.NpgsqlDataReader+<NextResult>d__52]` | 0.9% | 183 |
| 4 | 3rd-party<-library | Npgsql: Npgsql.NpgsqlDataReader.NextResult <- Princz.Outbox.Persistence.Npgsql.NpgsqlInboxInsert.TryInsertAsync -> `AsyncStateMachineBox`1[System.Boolean,Npgsql.NpgsqlDataReader+<NextResult>d__52]` | 0.9% | 179 |
| 5 | 3rd-party (no caller) | RabbitMQ: RabbitMQ.Client.Impl.Channel.HandleBasicDeliverAsync -> `System.String` | 0.7% | 155 |
| 6 | 3rd-party<-harness | Npgsql: Npgsql.NpgsqlCommand.ExecuteNonQuery <- Outbox.EndToEnd.Program.WriteInboxBusinessAsync -> `AsyncStateMachineBox`1[System.Int32,Npgsql.NpgsqlCommand+<ExecuteNonQuery>d__110]` | 0.7% | 147 |
| 7 | 3rd-party<-harness | Npgsql: Npgsql.NpgsqlCommand.ExecuteReader <- Outbox.EndToEnd.Program.WriteInboxBusinessAsync -> `AsyncStateMachineBox`1[Npgsql.NpgsqlDataReader,Npgsql.NpgsqlCommand+<ExecuteReader>d__122]` | 0.7% | 147 |
| 8 | 3rd-party (no caller) | RabbitMQ: RabbitMQ.Client.ReadOnlyBasicProperties..ctor -> `System.String` | 0.7% | 147 |
| 9 | harness | Outbox.EndToEnd.Program.WriteInboxBusinessAsync -> `AsyncStateMachineBox`1[System.Threading.Tasks.VoidTaskResult,Outbox.EndToEnd.Program+<WriteInboxBusinessAsync>d__36]` | 0.7% | 141 |
| 10 | harness | Outbox.EndToEnd.Program.WriteInboxBusinessAsync -> `Npgsql.NpgsqlParameter`1[System.Guid]` | 0.6% | 136 |
| 11 | 3rd-party<-library | Npgsql: Npgsql.NpgsqlCommand.ExecuteReader <- Princz.Outbox.Persistence.Npgsql.NpgsqlInboxInsert.TryInsertAsync -> `AsyncStateMachineBox`1[Npgsql.NpgsqlDataReader,Npgsql.NpgsqlCommand+<ExecuteReader>d__122]` | 0.6% | 125 |
| 12 | harness | Outbox.EndToEnd.Program.WriteInboxBusinessAsync -> `Npgsql.NpgsqlParameter`1[System.Int32]` | 0.6% | 121 |
| 13 | harness | Outbox.EndToEnd.Program.WriteInboxBusinessAsync -> `Npgsql.NpgsqlCommand` | 0.5% | 97 |
| 14 | 3rd-party<-library | Npgsql: Npgsql.NpgsqlDataSource.OpenConnectionAsync <- Princz.Outbox.Persistence.Npgsql.NpgsqlInboxRepository.BeginProcessingAsync -> `Npgsql.NpgsqlConnection` | 0.5% | 96 |
| 15 | harness | Outbox.EndToEnd.Program+Workload.ProcessAsync -> `AsyncStateMachineBox`1[System.Threading.Tasks.VoidTaskResult,Outbox.EndToEnd.Program+Workload+<ProcessAsync>d__51]` | 0.4% | 94 |

#### Princz.Outbox frames, inclusive (rooted view)

| # | Frame | Share | B/msg |
|---|---|---|---|
| 1 | Princz.Outbox.InboxProcessor.AttemptAsync | 10.4% | 2,185 |
| 2 | Princz.Outbox.Persistence.Npgsql.NpgsqlInboxRepository.BeginProcessingAsync | 9.0% | 1,894 |
| 3 | Princz.Outbox.Persistence.Npgsql.NpgsqlInboxInsert.TryInsertAsync | 8.1% | 1,699 |
| 4 | Princz.Outbox.InboxProcessor.ProcessAsync | 2.9% | 603 |
| 5 | Princz.Outbox.Persistence.Npgsql.NpgsqlInboxRepository.ExecuteProcessingAsync | 2.9% | 603 |
| 6 | Princz.Outbox.Persistence.Npgsql.NpgsqlInboxRepository+ProcessingSession.CommitAsync | 0.8% | 164 |
| 7 | Princz.Outbox.Persistence.Npgsql.NpgsqlOutboxStore.ReadMessagesAsync | 0.7% | 112 |
| 8 | Princz.Outbox.OutboxDispatcher.PublishInWindowAsync | 0.5% | 78 |
| 9 | Princz.Outbox.Transport.RabbitMq.RabbitMqOutboxPublisher.PublishAsync | 0.4% | 73 |
| 10 | Princz.Outbox.Transport.RabbitMq.RabbitMqConfirmedChannel.TrySend | 0.4% | 73 |
| 11 | Princz.Outbox.OutboxDispatcher+PublishWindow.Add | 0.4% | 73 |
| 12 | Princz.Outbox.Serialization.MessagePack.MessagePackOutboxSerializer.Serialize | 0.4% | 57 |
| 13 | Princz.Outbox.Persistence.Npgsql.NpgsqlArrayOutboxUnitOfWork.AddOutboxMessage | 0.4% | 57 |
| 14 | Princz.Outbox.Transport.RabbitMq.RabbitMqConfirmedChannel+ConfirmWaiter.Arm | 0.3% | 54 |
| 15 | Princz.Outbox.Persistence.Npgsql.NpgsqlArrayOutboxUnitOfWork.CommitAsync | 0.3% | 46 |
| 16 | Princz.Outbox.Persistence.Npgsql.NpgsqlOutboxStore.ReadBatchAsync | 0.3% | 41 |
| 17 | Princz.Outbox.OutboxDispatcher.DispatchAsync | 0.2% | 36 |
| 18 | Princz.Outbox.Persistence.Npgsql.NpgsqlOutboxReadBatch.SaveAsync | 0.1% | 11 |
| 19 | Princz.Outbox.OutboxPipeline+Drain.RunWaveAsync | 0.1% | 10 |
| 20 | Princz.Outbox.Persistence.Npgsql.NpgsqlOutboxReadBatch.EndInBackgroundAsync | 0.0% | 7 |

