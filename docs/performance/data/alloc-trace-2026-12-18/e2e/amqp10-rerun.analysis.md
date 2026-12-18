Sampled AllocationTick bytes: 3,759,571,688 in 34,448 events; window 60.0 s; alloc-rate counter sum 3,464,292,608 B over 60 intervals; GC starts 225.
Window messages: produced 120,300, dispatched 120,200, consumed 106,724. Whole process: 28,797 B per produced message, 32,460 B per consumed message.

#### Top 25 allocated types

| # | Item | Share | B/msg |
|---|---|---|---|
| 1 | `System.String` | 48.3% | 15,677 |
| 2 | `System.Byte[]` | 32.3% | 9,323 |
| 3 | `Outbox.EndToEnd.BenchmarkEvent` | 7.5% | 2,430 |
| 4 | `AsyncStateMachineBox`1[System.Boolean,Npgsql.NpgsqlDataReader+<NextResult>d__52]` | 1.2% | 384 |
| 5 | `AsyncStateMachineBox`1[Npgsql.NpgsqlDataReader,Npgsql.NpgsqlCommand+<ExecuteReader>d__122]` | 1.2% | 376 |
| 6 | `Amqp.Delivery` | 0.7% | 215 |
| 7 | `Npgsql.NpgsqlParameter`1[System.Guid]` | 0.6% | 182 |
| 8 | `Npgsql.NpgsqlParameter`1[System.Int32]` | 0.5% | 162 |
| 9 | `AsyncStateMachineBox`1[System.Int32,Npgsql.NpgsqlCommand+<ExecuteNonQuery>d__110]` | 0.5% | 161 |
| 10 | `Npgsql.NpgsqlConnection` | 0.4% | 131 |
| 11 | `AsyncStateMachineBox`1[System.Threading.Tasks.VoidTaskResult,Outbox.EndToEnd.Program+<WriteInboxBusinessAsync>d__36]` | 0.4% | 132 |
| 12 | `AsyncStateMachineBox`1[System.Threading.Tasks.VoidTaskResult,Npgsql.Internal.NpgsqlConnector+<ExecuteInternalCommand>d__302]` | 0.4% | 127 |
| 13 | `AsyncStateMachineBox`1[System.Threading.Tasks.VoidTaskResult,Outbox.EndToEnd.Program+Workload+<ProcessAsync>d__51]` | 0.3% | 112 |
| 14 | `Npgsql.NpgsqlCommand` | 0.3% | 106 |
| 15 | `AsyncStateMachineBox`1[System.Threading.Tasks.VoidTaskResult,Npgsql.NpgsqlTransaction+<Commit>d__17]` | 0.3% | 106 |
| 16 | `StateMachineBox`1[Npgsql.IBackendMessage,Npgsql.Internal.NpgsqlConnector+<ReadMessageLong>d__234]` | 0.3% | 91 |
| 17 | `RabbitMQ.Client.ReadOnlyBasicProperties` | 0.2% | 80 |
| 18 | `Npgsql.NpgsqlBatchCommand` | 0.2% | 78 |
| 19 | `StateMachineBox`1[Princz.Outbox.IInboxProcessingSession,Princz.Outbox.Persistence.Npgsql.NpgsqlInboxRepository+<BeginProcessingAsync>d__3]` | 0.2% | 76 |
| 20 | `Amqp.ByteBuffer` | 0.2% | 58 |
| 21 | `Amqp.Framing.Properties` | 0.2% | 55 |
| 22 | `Npgsql.NpgsqlParameter[]` | 0.2% | 58 |
| 23 | `Npgsql.Util.ManualResetValueTaskSource`1[Npgsql.Internal.NpgsqlConnector]` | 0.2% | 52 |
| 24 | `System.Threading.Tasks.Task`1[System.Int32]` | 0.2% | 50 |
| 25 | `System.Func`4[Outbox.EndToEnd.Program+Observation,Princz.Outbox.IInboxProcessingSession,System.Threading.CancellationToken,System.Threading.Tasks.ValueTask]` | 0.2% | 51 |

#### Owner groups

| # | Item | Share | B/msg |
|---|---|---|---|
| 1 | harness: payload decode (Validate) | 54.9% | 17,805 |
| 2 | 3rd-party<-library | 36.6% | 10,658 |
| 3 | harness | 3.3% | 1,074 |
| 4 | 3rd-party<-harness | 2.0% | 655 |
| 5 | 3rd-party (no caller) | 2.0% | 636 |
| 6 | library | 1.1% | 332 |
| 7 | BCL/runtime only | 0.1% | 16 |

#### Path split (frame nearest the allocation that names a path)

| Path | Share | Window bytes | Divided by | B/msg |
|---|---|---|---|---|
| write | 0.2% | 8,518,958 | 120,300 | 71 |
| dispatch | 34.6% | 1,198,991,870 | 120,200 | 9,975 |
| inbox | 64.7% | 2,240,757,225 | 106,724 | 20,996 |
| unattributed | 0.5% | 16,024,555 | 120,300 | 133 |

#### Path x owner (B/msg divided by the path count)

| Path | Owner | Share | B/msg |
|---|---|---|---|
| dispatch | 3rd-party<-library | 33.9% | 9,781 |
| dispatch | library | 0.6% | 162 |
| inbox | harness: payload decode (Validate) | 54.9% | 17,805 |
| inbox | harness | 3.2% | 1,031 |
| inbox | 3rd-party<-library | 2.7% | 863 |
| inbox | 3rd-party<-harness | 1.9% | 610 |
| inbox | 3rd-party (no caller) | 1.6% | 518 |
| inbox | library | 0.5% | 169 |
| unattributed | 3rd-party (no caller) | 0.4% | 118 |
| write | 3rd-party<-harness | 0.1% | 39 |

#### Top 25 allocating call sites (first non-BCL frame) with owner

| # | Owner | Call site | Share | B/msg |
|---|---|---|---|---|
| 1 | harness: payload decode (Validate) | Outbox: Outbox.EndToEnd.Program+Workload.Validate | 54.9% | 17,805 |
| 2 | 3rd-party<-library | RabbitMQ: RabbitMQ.AMQP.Client.Impl.AmqpPublisher.PublishAsync <- Princz.Outbox.Transport.RabbitMqAmqp10.RabbitMqAmqp10OutboxPublisher.PublishCoreAsync | 27.0% | 7,786 |
| 3 | 3rd-party<-library | Amqp: Amqp.Types.Encoder.WriteSymbol <- Princz.Outbox.Transport.RabbitMqAmqp10.RabbitMqAmqp10OutboxPublisher.PublishCoreAsync | 4.5% | 1,304 |
| 4 | harness | Outbox.EndToEnd.Program.WriteInboxBusinessAsync | 2.5% | 806 |
| 5 | 3rd-party<-library | Amqp: Amqp.Framing.Properties.WriteField <- Princz.Outbox.Transport.RabbitMqAmqp10.RabbitMqAmqp10OutboxPublisher.PublishCoreAsync | 1.6% | 452 |
| 6 | harness | Outbox.EndToEnd.Program+Workload.ProcessAsync | 0.6% | 203 |
| 7 | 3rd-party (no caller) | RabbitMQ: RabbitMQ.Client.Impl.Channel.HandleBasicDeliverAsync | 0.6% | 200 |
| 8 | 3rd-party<-library | Npgsql: Npgsql.NpgsqlDataReader.NextResult <- Princz.Outbox.Persistence.Npgsql.NpgsqlInboxInsert.TryInsertAsync | 0.6% | 192 |
| 9 | 3rd-party<-harness | Npgsql: Npgsql.NpgsqlCommand.ExecuteReader <- Outbox.EndToEnd.Program.WriteInboxBusinessAsync | 0.6% | 189 |
| 10 | 3rd-party<-harness | Npgsql: Npgsql.NpgsqlDataReader.NextResult <- Outbox.EndToEnd.Program.WriteInboxBusinessAsync | 0.6% | 184 |
| 11 | 3rd-party<-library | Npgsql: Npgsql.NpgsqlCommand.ExecuteReader <- Princz.Outbox.Persistence.Npgsql.NpgsqlInboxInsert.TryInsertAsync | 0.6% | 183 |
| 12 | 3rd-party<-harness | Npgsql: Npgsql.NpgsqlCommand.ExecuteNonQuery <- Outbox.EndToEnd.Program.WriteInboxBusinessAsync | 0.5% | 159 |
| 13 | 3rd-party<-library | Npgsql: Npgsql.NpgsqlDataSource.OpenConnectionAsync <- Princz.Outbox.Persistence.Npgsql.NpgsqlInboxRepository.BeginProcessingAsync | 0.4% | 129 |
| 14 | 3rd-party<-library | Npgsql: Npgsql.Internal.NpgsqlConnector.ExecuteInternalCommand <- Princz.Outbox.Persistence.Npgsql.NpgsqlInboxRepository+ProcessingSession.CommitAsync | 0.4% | 121 |
| 15 | library | Princz.Outbox.Persistence.Npgsql.NpgsqlInboxRepository.BeginProcessingAsync | 0.4% | 114 |
| 16 | library | Princz.Outbox.Transport.RabbitMqAmqp10.Amqp10Messages.Create | 0.3% | 97 |
| 17 | 3rd-party<-library | Npgsql: Npgsql.NpgsqlTransaction.Commit <- Princz.Outbox.Persistence.Npgsql.NpgsqlInboxRepository+ProcessingSession.CommitAsync | 0.3% | 106 |
| 18 | 3rd-party (no caller) | RabbitMQ: RabbitMQ.Client.ReadOnlyBasicProperties..ctor | 0.3% | 103 |
| 19 | 3rd-party<-library | Npgsql: Npgsql.Internal.NpgsqlConnector.ReadMessageLong <- Princz.Outbox.Persistence.Npgsql.NpgsqlInboxInsert.TryInsertAsync | 0.3% | 86 |
| 20 | 3rd-party (no caller) | Npgsql: Npgsql.BackendMessages.RowDescriptionMessage.Load | 0.3% | 75 |
| 21 | 3rd-party (no caller) | Amqp: Amqp.Session.OnDispose | 0.2% | 80 |
| 22 | 3rd-party<-library | Amqp: Amqp.Session.WriteDelivery <- Princz.Outbox.Transport.RabbitMqAmqp10.RabbitMqAmqp10OutboxPublisher.PublishCoreAsync | 0.2% | 70 |
| 23 | 3rd-party<-harness | Npgsql: Npgsql.NpgsqlCommand.TruncateStatementsToOne <- Outbox.EndToEnd.Program.WriteInboxBusinessAsync | 0.2% | 77 |
| 24 | 3rd-party (no caller) | Amqp: Amqp.TcpTransport+TcpSocket.Amqp-IAsyncTransport-ReceiveAsync | 0.2% | 51 |
| 25 | library | Princz.Outbox.Persistence.Npgsql.NpgsqlInboxInsert.TryInsertAsync | 0.2% | 49 |

#### Top 15 call sites with type

| # | Owner | Call site | Share | B/msg |
|---|---|---|---|---|
| 1 | harness: payload decode (Validate) | Outbox: Outbox.EndToEnd.Program+Workload.Validate -> `System.String` | 47.3% | 15,355 |
| 2 | 3rd-party<-library | RabbitMQ: RabbitMQ.AMQP.Client.Impl.AmqpPublisher.PublishAsync <- Princz.Outbox.Transport.RabbitMqAmqp10.RabbitMqAmqp10OutboxPublisher.PublishCoreAsync -> `System.Byte[]` | 26.0% | 7,496 |
| 3 | harness: payload decode (Validate) | Outbox: Outbox.EndToEnd.Program+Workload.Validate -> `Outbox.EndToEnd.BenchmarkEvent` | 7.5% | 2,430 |
| 4 | 3rd-party<-library | Amqp: Amqp.Types.Encoder.WriteSymbol <- Princz.Outbox.Transport.RabbitMqAmqp10.RabbitMqAmqp10OutboxPublisher.PublishCoreAsync -> `System.Byte[]` | 4.5% | 1,304 |
| 5 | 3rd-party<-library | Amqp: Amqp.Framing.Properties.WriteField <- Princz.Outbox.Transport.RabbitMqAmqp10.RabbitMqAmqp10OutboxPublisher.PublishCoreAsync -> `System.Byte[]` | 1.6% | 452 |
| 6 | 3rd-party<-library | RabbitMQ: RabbitMQ.AMQP.Client.Impl.AmqpPublisher.PublishAsync <- Princz.Outbox.Transport.RabbitMqAmqp10.RabbitMqAmqp10OutboxPublisher.PublishCoreAsync -> `Amqp.Delivery` | 0.7% | 215 |
| 7 | 3rd-party<-library | Npgsql: Npgsql.NpgsqlDataReader.NextResult <- Princz.Outbox.Persistence.Npgsql.NpgsqlInboxInsert.TryInsertAsync -> `AsyncStateMachineBox`1[System.Boolean,Npgsql.NpgsqlDataReader+<NextResult>d__52]` | 0.6% | 192 |
| 8 | 3rd-party<-harness | Npgsql: Npgsql.NpgsqlCommand.ExecuteReader <- Outbox.EndToEnd.Program.WriteInboxBusinessAsync -> `AsyncStateMachineBox`1[Npgsql.NpgsqlDataReader,Npgsql.NpgsqlCommand+<ExecuteReader>d__122]` | 0.6% | 189 |
| 9 | 3rd-party<-harness | Npgsql: Npgsql.NpgsqlDataReader.NextResult <- Outbox.EndToEnd.Program.WriteInboxBusinessAsync -> `AsyncStateMachineBox`1[System.Boolean,Npgsql.NpgsqlDataReader+<NextResult>d__52]` | 0.6% | 184 |
| 10 | 3rd-party<-library | Npgsql: Npgsql.NpgsqlCommand.ExecuteReader <- Princz.Outbox.Persistence.Npgsql.NpgsqlInboxInsert.TryInsertAsync -> `AsyncStateMachineBox`1[Npgsql.NpgsqlDataReader,Npgsql.NpgsqlCommand+<ExecuteReader>d__122]` | 0.6% | 183 |
| 11 | harness | Outbox.EndToEnd.Program.WriteInboxBusinessAsync -> `Npgsql.NpgsqlParameter`1[System.Guid]` | 0.6% | 182 |
| 12 | harness | Outbox.EndToEnd.Program.WriteInboxBusinessAsync -> `Npgsql.NpgsqlParameter`1[System.Int32]` | 0.5% | 162 |
| 13 | 3rd-party<-harness | Npgsql: Npgsql.NpgsqlCommand.ExecuteNonQuery <- Outbox.EndToEnd.Program.WriteInboxBusinessAsync -> `AsyncStateMachineBox`1[System.Int32,Npgsql.NpgsqlCommand+<ExecuteNonQuery>d__110]` | 0.5% | 159 |
| 14 | harness | Outbox.EndToEnd.Program.WriteInboxBusinessAsync -> `AsyncStateMachineBox`1[System.Threading.Tasks.VoidTaskResult,Outbox.EndToEnd.Program+<WriteInboxBusinessAsync>d__36]` | 0.4% | 132 |
| 15 | 3rd-party<-library | Npgsql: Npgsql.NpgsqlDataSource.OpenConnectionAsync <- Princz.Outbox.Persistence.Npgsql.NpgsqlInboxRepository.BeginProcessingAsync -> `Npgsql.NpgsqlConnection` | 0.4% | 129 |

#### Princz.Outbox frames, inclusive (rooted view)

| # | Frame | Share | B/msg |
|---|---|---|---|
| 1 | Princz.Outbox.OutboxDispatcher.PublishInWindowAsync | 34.1% | 9,823 |
| 2 | Princz.Outbox.OutboxDispatcher+PublishWindow.Add | 34.1% | 9,819 |
| 3 | Princz.Outbox.Transport.RabbitMqAmqp10.RabbitMqAmqp10OutboxPublisher.PublishCoreAsync | 34.1% | 9,819 |
| 4 | Princz.Outbox.InboxProcessor.AttemptAsync | 8.0% | 2,608 |
| 5 | Princz.Outbox.Persistence.Npgsql.NpgsqlInboxRepository.BeginProcessingAsync | 6.8% | 2,215 |
| 6 | Princz.Outbox.Persistence.Npgsql.NpgsqlInboxInsert.TryInsertAsync | 6.1% | 1,969 |
| 7 | Princz.Outbox.Persistence.Npgsql.NpgsqlOutboxStore.ReadMessagesAsync | 5.6% | 1,616 |
| 8 | Princz.Outbox.Persistence.Npgsql.NpgsqlOutboxStore.ReadBatchAsync | 5.3% | 1,542 |
| 9 | Princz.Outbox.OutboxDispatcher.DispatchAsync | 5.3% | 1,533 |
| 10 | Princz.Outbox.Persistence.Npgsql.NpgsqlInboxRepository.ExecuteProcessingAsync | 2.4% | 768 |
| 11 | Princz.Outbox.InboxProcessor.ProcessAsync | 2.4% | 768 |
| 12 | Princz.Outbox.Persistence.Npgsql.NpgsqlInboxRepository+ProcessingSession.CommitAsync | 0.7% | 227 |
| 13 | Princz.Outbox.Transport.RabbitMqAmqp10.Amqp10Messages.Create | 0.5% | 130 |
| 14 | Princz.Outbox.Persistence.Npgsql.NpgsqlArrayOutboxUnitOfWork.AddOutboxMessage | 0.1% | 39 |
| 15 | Princz.Outbox.SystemTextJsonOutboxSerializer.Serialize | 0.1% | 39 |
| 16 | Princz.Outbox.Transport.RabbitMqAmqp10.Amqp10Messages.Body | 0.1% | 33 |
| 17 | Princz.Outbox.Persistence.Npgsql.NpgsqlArrayOutboxUnitOfWork.CommitAsync | 0.1% | 18 |
| 18 | Princz.Outbox.Persistence.Npgsql.NpgsqlOutboxReadBatch.EndInBackgroundAsync | 0.0% | 10 |
| 19 | Princz.Outbox.OutboxPipeline+Drain.RunWaveAsync | 0.0% | 10 |
| 20 | Princz.Outbox.Persistence.Npgsql.NpgsqlOutboxReadBatch.SaveAsync | 0.0% | 9 |

