Sampled AllocationTick bytes: 661,264,464 in 6,203 events; window 60.0 s; alloc-rate counter sum 649,384,928 B over 60 intervals; GC starts 39.
Window messages: produced 120,300, dispatched 120,300, consumed 120,230. Whole process: 5,398 B per produced message, 5,401 B per consumed message.

#### Top 25 allocated types

| # | Item | Share | B/msg |
|---|---|---|---|
| 1 | `System.String` | 27.3% | 1,477 |
| 2 | `AsyncStateMachineBox`1[System.Boolean,Npgsql.NpgsqlDataReader+<NextResult>d__52]` | 9.9% | 534 |
| 3 | `AsyncStateMachineBox`1[Npgsql.NpgsqlDataReader,Npgsql.NpgsqlCommand+<ExecuteReader>d__122]` | 9.0% | 488 |
| 4 | `Npgsql.NpgsqlParameter`1[System.Guid]` | 4.1% | 224 |
| 5 | `Npgsql.NpgsqlParameter`1[System.Int32]` | 3.9% | 210 |
| 6 | `AsyncStateMachineBox`1[System.Int32,Npgsql.NpgsqlCommand+<ExecuteNonQuery>d__110]` | 3.6% | 196 |
| 7 | `Npgsql.NpgsqlConnection` | 3.5% | 188 |
| 8 | `AsyncStateMachineBox`1[System.Threading.Tasks.VoidTaskResult,Outbox.EndToEnd.Program+<WriteInboxBusinessAsync>d__36]` | 3.2% | 173 |
| 9 | `AsyncStateMachineBox`1[System.Threading.Tasks.VoidTaskResult,Outbox.EndToEnd.Program+Workload+<ProcessAsync>d__51]` | 2.9% | 156 |
| 10 | `Npgsql.NpgsqlCommand` | 2.7% | 145 |
| 11 | `AsyncStateMachineBox`1[System.Threading.Tasks.VoidTaskResult,Npgsql.Internal.NpgsqlConnector+<ExecuteInternalCommand>d__302]` | 2.6% | 140 |
| 12 | `StateMachineBox`1[Npgsql.IBackendMessage,Npgsql.Internal.NpgsqlConnector+<ReadMessageLong>d__234]` | 2.4% | 128 |
| 13 | `AsyncStateMachineBox`1[System.Threading.Tasks.VoidTaskResult,Npgsql.NpgsqlTransaction+<Commit>d__17]` | 2.1% | 113 |
| 14 | `RabbitMQ.Client.ReadOnlyBasicProperties` | 2.0% | 111 |
| 15 | `Npgsql.NpgsqlBatchCommand` | 1.6% | 88 |
| 16 | `RabbitMQ.Client.Events.BasicDeliverEventArgs` | 1.6% | 84 |
| 17 | `StateMachineBox`1[Princz.Outbox.IInboxProcessingSession,Princz.Outbox.Persistence.Npgsql.NpgsqlInboxRepository+<BeginProcessingAsync>d__3]` | 1.5% | 84 |
| 18 | `Npgsql.NpgsqlParameter[]` | 1.3% | 68 |
| 19 | `System.Func`4[Outbox.EndToEnd.Program+Observation,Princz.Outbox.IInboxProcessingSession,System.Threading.CancellationToken,System.Threading.Tasks.ValueTask]` | 1.1% | 61 |
| 20 | `Npgsql.Util.ManualResetValueTaskSource`1[Npgsql.Internal.NpgsqlConnector]` | 1.1% | 57 |
| 21 | `AsyncStateMachineBox`1[System.Threading.Tasks.VoidTaskResult,RabbitMQ.Client.Impl.InboundFrame+<ReadFromPipeAsync>d__14]` | 1.1% | 57 |
| 22 | `<>c__DisplayClass167_0` | 1.0% | 56 |
| 23 | `System.Text.Json.ArgumentState` | 0.9% | 50 |
| 24 | `StateMachineBox`1[System.Boolean,Princz.Outbox.Persistence.Npgsql.NpgsqlInboxInsert+<TryInsertAsync>d__6]` | 0.8% | 44 |
| 25 | `ProcessingSession` | 0.8% | 43 |

#### Owner groups

| # | Item | Share | B/msg |
|---|---|---|---|
| 1 | harness | 24.8% | 1,342 |
| 2 | 3rd-party<-library | 22.1% | 1,194 |
| 3 | harness: payload decode (Validate) | 18.8% | 1,013 |
| 4 | 3rd-party<-harness | 14.7% | 794 |
| 5 | 3rd-party (no caller) | 14.0% | 756 |
| 6 | library | 5.4% | 291 |
| 7 | BCL/runtime only | 0.2% | 11 |

#### Path split (frame nearest the allocation that names a path)

| Path | Share | Window bytes | Divided by | B/msg |
|---|---|---|---|---|
| write | 0.7% | 4,641,530 | 120,300 | 39 |
| dispatch | 4.6% | 30,158,244 | 120,300 | 251 |
| inbox | 91.7% | 595,745,031 | 120,230 | 4,955 |
| unattributed | 2.9% | 18,840,124 | 120,300 | 157 |

#### Path x owner (B/msg divided by the path count)

| Path | Owner | Share | B/msg |
|---|---|---|---|
| dispatch | library | 2.0% | 107 |
| dispatch | 3rd-party<-library | 1.4% | 76 |
| dispatch | 3rd-party (no caller) | 0.5% | 25 |
| dispatch | harness | 0.4% | 23 |
| dispatch | 3rd-party<-harness | 0.4% | 19 |
| inbox | harness | 23.9% | 1,291 |
| inbox | 3rd-party<-library | 20.6% | 1,110 |
| inbox | harness: payload decode (Validate) | 18.8% | 1,013 |
| inbox | 3rd-party<-harness | 14.3% | 773 |
| inbox | 3rd-party (no caller) | 10.8% | 585 |
| inbox | library | 3.4% | 182 |
| unattributed | 3rd-party (no caller) | 2.7% | 145 |
| unattributed | BCL/runtime only | 0.2% | 11 |
| write | harness | 0.5% | 27 |
| write | 3rd-party<-library | 0.1% | 8 |

#### Top 25 allocating call sites (first non-BCL frame) with owner

| # | Owner | Call site | Share | B/msg |
|---|---|---|---|---|
| 1 | harness | Outbox.EndToEnd.Program.WriteInboxBusinessAsync | 19.0% | 1,026 |
| 2 | harness: payload decode (Validate) | Outbox: Outbox.EndToEnd.Program+Workload.Validate | 18.8% | 1,013 |
| 3 | 3rd-party (no caller) | RabbitMQ: RabbitMQ.Client.Impl.Channel.HandleBasicDeliverAsync | 5.5% | 295 |
| 4 | 3rd-party<-library | Npgsql: Npgsql.NpgsqlDataReader.NextResult <- Princz.Outbox.Persistence.Npgsql.NpgsqlInboxInsert.TryInsertAsync | 5.0% | 271 |
| 5 | 3rd-party<-harness | Npgsql: Npgsql.NpgsqlDataReader.NextResult <- Outbox.EndToEnd.Program.WriteInboxBusinessAsync | 4.6% | 251 |
| 6 | harness | Outbox.EndToEnd.Program+Workload.ProcessAsync | 4.6% | 250 |
| 7 | 3rd-party<-harness | Npgsql: Npgsql.NpgsqlCommand.ExecuteReader <- Outbox.EndToEnd.Program.WriteInboxBusinessAsync | 4.5% | 245 |
| 8 | 3rd-party<-library | Npgsql: Npgsql.NpgsqlCommand.ExecuteReader <- Princz.Outbox.Persistence.Npgsql.NpgsqlInboxInsert.TryInsertAsync | 4.2% | 227 |
| 9 | 3rd-party (no caller) | RabbitMQ: RabbitMQ.Client.ReadOnlyBasicProperties..ctor | 3.8% | 205 |
| 10 | 3rd-party<-harness | Npgsql: Npgsql.NpgsqlCommand.ExecuteNonQuery <- Outbox.EndToEnd.Program.WriteInboxBusinessAsync | 3.5% | 190 |
| 11 | 3rd-party<-library | Npgsql: Npgsql.NpgsqlDataSource.OpenConnectionAsync <- Princz.Outbox.Persistence.Npgsql.NpgsqlInboxRepository.BeginProcessingAsync | 3.3% | 178 |
| 12 | 3rd-party<-library | Npgsql: Npgsql.Internal.NpgsqlConnector.ExecuteInternalCommand <- Princz.Outbox.Persistence.Npgsql.NpgsqlInboxRepository+ProcessingSession.CommitAsync | 2.5% | 138 |
| 13 | library | Princz.Outbox.Persistence.Npgsql.NpgsqlInboxRepository.BeginProcessingAsync | 2.3% | 126 |
| 14 | 3rd-party<-library | Npgsql: Npgsql.Internal.NpgsqlConnector.ReadMessageLong <- Princz.Outbox.Persistence.Npgsql.NpgsqlInboxInsert.TryInsertAsync | 2.3% | 124 |
| 15 | 3rd-party<-library | Npgsql: Npgsql.NpgsqlTransaction.Commit <- Princz.Outbox.Persistence.Npgsql.NpgsqlInboxRepository+ProcessingSession.CommitAsync | 2.1% | 113 |
| 16 | library | Princz.Outbox.Transport.RabbitMq.RabbitMqConfirmedChannel+ConfirmWaiter.Arm | 1.8% | 98 |
| 17 | 3rd-party<-harness | Npgsql: Npgsql.NpgsqlCommand.TruncateStatementsToOne <- Outbox.EndToEnd.Program.WriteInboxBusinessAsync | 1.6% | 88 |
| 18 | 3rd-party (no caller) | Npgsql: Npgsql.BackendMessages.RowDescriptionMessage.Load | 1.6% | 88 |
| 19 | 3rd-party (no caller) | RabbitMQ: RabbitMQ.Client.Events.AsyncEventingBasicConsumer.HandleBasicDeliverAsync | 1.6% | 84 |
| 20 | 3rd-party (no caller) | RabbitMQ: RabbitMQ.Client.Impl.InboundFrame.ReadFromPipeAsync | 1.1% | 57 |
| 21 | 3rd-party<-library | Npgsql: Npgsql.NpgsqlConnection.BeginTransaction <- Princz.Outbox.Persistence.Npgsql.NpgsqlInboxRepository.BeginProcessingAsync | 1.0% | 55 |
| 22 | library | Princz.Outbox.Persistence.Npgsql.NpgsqlInboxInsert.TryInsertAsync | 0.8% | 44 |
| 23 | 3rd-party<-library | RabbitMQ: RabbitMQ.Client.Impl.Channel.BasicPublishCoreAsync <- Princz.Outbox.Transport.RabbitMq.RabbitMqConfirmedChannel.TrySend | 0.7% | 37 |
| 24 | 3rd-party (no caller) | RabbitMQ: RabbitMQ.Client.Impl.Channel.HandleBasicAckAsync | 0.5% | 25 |
| 25 | harness | Outbox.EndToEnd.Program.WriteProducerBusinessAsync | 0.4% | 23 |

#### Top 15 call sites with type

| # | Owner | Call site | Share | B/msg |
|---|---|---|---|---|
| 1 | harness: payload decode (Validate) | Outbox: Outbox.EndToEnd.Program+Workload.Validate -> `System.String` | 16.6% | 894 |
| 2 | 3rd-party<-library | Npgsql: Npgsql.NpgsqlDataReader.NextResult <- Princz.Outbox.Persistence.Npgsql.NpgsqlInboxInsert.TryInsertAsync -> `AsyncStateMachineBox`1[System.Boolean,Npgsql.NpgsqlDataReader+<NextResult>d__52]` | 5.0% | 271 |
| 3 | 3rd-party<-harness | Npgsql: Npgsql.NpgsqlDataReader.NextResult <- Outbox.EndToEnd.Program.WriteInboxBusinessAsync -> `AsyncStateMachineBox`1[System.Boolean,Npgsql.NpgsqlDataReader+<NextResult>d__52]` | 4.6% | 251 |
| 4 | 3rd-party<-harness | Npgsql: Npgsql.NpgsqlCommand.ExecuteReader <- Outbox.EndToEnd.Program.WriteInboxBusinessAsync -> `AsyncStateMachineBox`1[Npgsql.NpgsqlDataReader,Npgsql.NpgsqlCommand+<ExecuteReader>d__122]` | 4.5% | 245 |
| 5 | 3rd-party<-library | Npgsql: Npgsql.NpgsqlCommand.ExecuteReader <- Princz.Outbox.Persistence.Npgsql.NpgsqlInboxInsert.TryInsertAsync -> `AsyncStateMachineBox`1[Npgsql.NpgsqlDataReader,Npgsql.NpgsqlCommand+<ExecuteReader>d__122]` | 4.2% | 227 |
| 6 | harness | Outbox.EndToEnd.Program.WriteInboxBusinessAsync -> `Npgsql.NpgsqlParameter`1[System.Guid]` | 4.1% | 224 |
| 7 | harness | Outbox.EndToEnd.Program.WriteInboxBusinessAsync -> `Npgsql.NpgsqlParameter`1[System.Int32]` | 3.9% | 210 |
| 8 | 3rd-party (no caller) | RabbitMQ: RabbitMQ.Client.ReadOnlyBasicProperties..ctor -> `System.String` | 3.8% | 205 |
| 9 | 3rd-party<-harness | Npgsql: Npgsql.NpgsqlCommand.ExecuteNonQuery <- Outbox.EndToEnd.Program.WriteInboxBusinessAsync -> `AsyncStateMachineBox`1[System.Int32,Npgsql.NpgsqlCommand+<ExecuteNonQuery>d__110]` | 3.5% | 190 |
| 10 | 3rd-party (no caller) | RabbitMQ: RabbitMQ.Client.Impl.Channel.HandleBasicDeliverAsync -> `System.String` | 3.4% | 185 |
| 11 | 3rd-party<-library | Npgsql: Npgsql.NpgsqlDataSource.OpenConnectionAsync <- Princz.Outbox.Persistence.Npgsql.NpgsqlInboxRepository.BeginProcessingAsync -> `Npgsql.NpgsqlConnection` | 3.3% | 178 |
| 12 | harness | Outbox.EndToEnd.Program.WriteInboxBusinessAsync -> `AsyncStateMachineBox`1[System.Threading.Tasks.VoidTaskResult,Outbox.EndToEnd.Program+<WriteInboxBusinessAsync>d__36]` | 3.2% | 173 |
| 13 | harness | Outbox.EndToEnd.Program+Workload.ProcessAsync -> `AsyncStateMachineBox`1[System.Threading.Tasks.VoidTaskResult,Outbox.EndToEnd.Program+Workload+<ProcessAsync>d__51]` | 2.9% | 156 |
| 14 | harness | Outbox.EndToEnd.Program.WriteInboxBusinessAsync -> `Npgsql.NpgsqlCommand` | 2.7% | 144 |
| 15 | 3rd-party<-library | Npgsql: Npgsql.Internal.NpgsqlConnector.ExecuteInternalCommand <- Princz.Outbox.Persistence.Npgsql.NpgsqlInboxRepository+ProcessingSession.CommitAsync -> `AsyncStateMachineBox`1[System.Threading.Tasks.VoidTaskResult,Npgsql.Internal.NpgsqlConnector+<ExecuteInternalCommand>d__302]` | 2.5% | 138 |

#### Princz.Outbox frames, inclusive (rooted view)

| # | Frame | Share | B/msg |
|---|---|---|---|
| 1 | Princz.Outbox.InboxProcessor.AttemptAsync | 60.9% | 3,289 |
| 2 | Princz.Outbox.Persistence.Npgsql.NpgsqlInboxRepository.BeginProcessingAsync | 52.4% | 2,828 |
| 3 | Princz.Outbox.Persistence.Npgsql.NpgsqlInboxInsert.TryInsertAsync | 46.5% | 2,512 |
| 4 | Princz.Outbox.Persistence.Npgsql.NpgsqlInboxRepository.ExecuteProcessingAsync | 18.5% | 999 |
| 5 | Princz.Outbox.InboxProcessor.ProcessAsync | 18.5% | 999 |
| 6 | Princz.Outbox.Persistence.Npgsql.NpgsqlInboxRepository+ProcessingSession.CommitAsync | 4.6% | 251 |
| 7 | Princz.Outbox.OutboxDispatcher.PublishInWindowAsync | 2.7% | 148 |
| 8 | Princz.Outbox.Transport.RabbitMq.RabbitMqOutboxPublisher.PublishAsync | 2.5% | 136 |
| 9 | Princz.Outbox.OutboxDispatcher+PublishWindow.Add | 2.5% | 136 |
| 10 | Princz.Outbox.Transport.RabbitMq.RabbitMqConfirmedChannel.TrySend | 2.5% | 136 |
| 11 | Princz.Outbox.Transport.RabbitMq.RabbitMqConfirmedChannel+ConfirmWaiter.Arm | 1.8% | 98 |
| 12 | Princz.Outbox.OutboxDispatcher.DispatchAsync | 1.4% | 73 |
| 13 | Princz.Outbox.Persistence.Npgsql.NpgsqlOutboxStore.ReadBatchAsync | 1.3% | 68 |
| 14 | Princz.Outbox.Persistence.Npgsql.NpgsqlOutboxReadBatch.SaveAsync | 0.5% | 26 |
| 15 | Princz.Outbox.OutboxPipeline+Drain.RunWaveAsync | 0.5% | 25 |
| 16 | Princz.Outbox.OutboxPipeline+Drain.RunLaneAsync | 0.3% | 15 |
| 17 | Princz.Outbox.Persistence.Npgsql.NpgsqlOutboxStore.ReadMessagesAsync | 0.3% | 14 |
| 18 | Princz.Outbox.OutboxBackgroundService.ExecuteAsync | 0.2% | 11 |
| 19 | Princz.Outbox.OutboxNotifier.WaitAsync | 0.2% | 11 |
| 20 | Princz.Outbox.OutboxPipeline+Drain.RunAsync | 0.2% | 11 |

