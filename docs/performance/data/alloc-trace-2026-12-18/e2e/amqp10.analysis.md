Sampled AllocationTick bytes: 2,649,572,120 in 24,281 events; window 60.0 s; alloc-rate counter sum 2,458,485,784 B over 60 intervals; GC starts 158.
Window messages: produced 95,600, dispatched 95,500, consumed 70,662. Whole process: 25,716 B per produced message, 34,792 B per consumed message.

#### Top 25 allocated types

| # | Item | Share | B/msg |
|---|---|---|---|
| 1 | `System.String` | 45.3% | 15,726 |
| 2 | `System.Byte[]` | 35.7% | 9,193 |
| 3 | `Outbox.EndToEnd.BenchmarkEvent` | 7.2% | 2,489 |
| 4 | `AsyncStateMachineBox`1[System.Boolean,Npgsql.NpgsqlDataReader+<NextResult>d__52]` | 1.2% | 427 |
| 5 | `Amqp.Delivery` | 1.0% | 268 |
| 6 | `AsyncStateMachineBox`1[Npgsql.NpgsqlDataReader,Npgsql.NpgsqlCommand+<ExecuteReader>d__122]` | 1.0% | 355 |
| 7 | `Npgsql.NpgsqlParameter`1[System.Guid]` | 0.5% | 177 |
| 8 | `AsyncStateMachineBox`1[System.Int32,Npgsql.NpgsqlCommand+<ExecuteNonQuery>d__110]` | 0.5% | 169 |
| 9 | `Npgsql.NpgsqlParameter`1[System.Int32]` | 0.4% | 137 |
| 10 | `Npgsql.NpgsqlConnection` | 0.4% | 136 |
| 11 | `AsyncStateMachineBox`1[System.Threading.Tasks.VoidTaskResult,Npgsql.Internal.NpgsqlConnector+<ExecuteInternalCommand>d__302]` | 0.4% | 123 |
| 12 | `AsyncStateMachineBox`1[System.Threading.Tasks.VoidTaskResult,Outbox.EndToEnd.Program+<WriteInboxBusinessAsync>d__36]` | 0.3% | 116 |
| 13 | `AsyncStateMachineBox`1[System.Threading.Tasks.VoidTaskResult,Npgsql.NpgsqlTransaction+<Commit>d__17]` | 0.3% | 97 |
| 14 | `AsyncStateMachineBox`1[System.Threading.Tasks.VoidTaskResult,Outbox.EndToEnd.Program+Workload+<ProcessAsync>d__51]` | 0.3% | 96 |
| 15 | `Npgsql.NpgsqlCommand` | 0.3% | 88 |
| 16 | `RabbitMQ.Client.ReadOnlyBasicProperties` | 0.2% | 85 |
| 17 | `Npgsql.NpgsqlBatchCommand` | 0.2% | 82 |
| 18 | `StateMachineBox`1[Npgsql.IBackendMessage,Npgsql.Internal.NpgsqlConnector+<ReadMessageLong>d__234]` | 0.2% | 79 |
| 19 | `StateMachineBox`1[Princz.Outbox.IInboxProcessingSession,Princz.Outbox.Persistence.Npgsql.NpgsqlInboxRepository+<BeginProcessingAsync>d__3]` | 0.2% | 80 |
| 20 | `Amqp.ByteBuffer` | 0.2% | 61 |
| 21 | `System.Threading.Tasks.Task`1[System.Int32]` | 0.2% | 61 |
| 22 | `Amqp.Framing.Properties` | 0.2% | 47 |
| 23 | `CancellationPromise`1[RabbitMQ.AMQP.Client.PublishResult]` | 0.2% | 41 |
| 24 | `Npgsql.Util.ManualResetValueTaskSource`1[Npgsql.Internal.NpgsqlConnector]` | 0.1% | 52 |
| 25 | `System.Func`4[Outbox.EndToEnd.Program+Observation,Princz.Outbox.IInboxProcessingSession,System.Threading.CancellationToken,System.Threading.Tasks.ValueTask]` | 0.1% | 48 |

#### Owner groups

| # | Item | Share | B/msg |
|---|---|---|---|
| 1 | harness: payload decode (Validate) | 51.5% | 17,914 |
| 2 | 3rd-party<-library | 40.3% | 10,600 |
| 3 | harness | 2.8% | 972 |
| 4 | 3rd-party (no caller) | 2.1% | 690 |
| 5 | 3rd-party<-harness | 2.0% | 687 |
| 6 | library | 1.2% | 344 |
| 7 | BCL/runtime only | 0.1% | 16 |

#### Path split (frame nearest the allocation that names a path)

| Path | Share | Window bytes | Divided by | B/msg |
|---|---|---|---|---|
| write | 0.2% | 5,530,456 | 95,600 | 58 |
| dispatch | 38.8% | 954,603,917 | 95,500 | 9,996 |
| inbox | 60.5% | 1,488,539,975 | 70,662 | 21,066 |
| unattributed | 0.4% | 9,811,436 | 95,600 | 103 |

#### Path x owner (B/msg divided by the path count)

| Path | Owner | Share | B/msg |
|---|---|---|---|
| dispatch | 3rd-party<-library | 37.9% | 9,764 |
| dispatch | library | 0.7% | 189 |
| dispatch | harness | 0.1% | 26 |
| inbox | harness: payload decode (Validate) | 51.5% | 17,914 |
| inbox | harness | 2.7% | 926 |
| inbox | 3rd-party<-library | 2.4% | 820 |
| inbox | 3rd-party<-harness | 1.9% | 648 |
| inbox | 3rd-party (no caller) | 1.7% | 603 |
| inbox | library | 0.4% | 154 |
| unattributed | 3rd-party (no caller) | 0.3% | 87 |

#### Top 25 allocating call sites (first non-BCL frame) with owner

| # | Owner | Call site | Share | B/msg |
|---|---|---|---|---|
| 1 | harness: payload decode (Validate) | Outbox: Outbox.EndToEnd.Program+Workload.Validate | 51.5% | 17,914 |
| 2 | 3rd-party<-library | RabbitMQ: RabbitMQ.AMQP.Client.Impl.AmqpPublisher.PublishAsync <- Princz.Outbox.Transport.RabbitMqAmqp10.RabbitMqAmqp10OutboxPublisher.PublishCoreAsync | 30.8% | 7,938 |
| 3 | 3rd-party<-library | Amqp: Amqp.Types.Encoder.WriteSymbol <- Princz.Outbox.Transport.RabbitMqAmqp10.RabbitMqAmqp10OutboxPublisher.PublishCoreAsync | 4.4% | 1,143 |
| 4 | harness | Outbox.EndToEnd.Program.WriteInboxBusinessAsync | 2.1% | 719 |
| 5 | 3rd-party<-library | Amqp: Amqp.Framing.Properties.WriteField <- Princz.Outbox.Transport.RabbitMqAmqp10.RabbitMqAmqp10OutboxPublisher.PublishCoreAsync | 1.5% | 395 |
| 6 | 3rd-party (no caller) | RabbitMQ: RabbitMQ.Client.Impl.Channel.HandleBasicDeliverAsync | 0.7% | 229 |
| 7 | 3rd-party<-harness | Npgsql: Npgsql.NpgsqlDataReader.NextResult <- Outbox.EndToEnd.Program.WriteInboxBusinessAsync | 0.6% | 212 |
| 8 | 3rd-party<-library | Npgsql: Npgsql.NpgsqlDataReader.NextResult <- Princz.Outbox.Persistence.Npgsql.NpgsqlInboxInsert.TryInsertAsync | 0.6% | 205 |
| 9 | 3rd-party<-harness | Npgsql: Npgsql.NpgsqlCommand.ExecuteReader <- Outbox.EndToEnd.Program.WriteInboxBusinessAsync | 0.5% | 189 |
| 10 | harness | Outbox.EndToEnd.Program+Workload.ProcessAsync | 0.5% | 184 |
| 11 | 3rd-party<-harness | Npgsql: Npgsql.NpgsqlCommand.ExecuteNonQuery <- Outbox.EndToEnd.Program.WriteInboxBusinessAsync | 0.5% | 167 |
| 12 | 3rd-party<-library | Npgsql: Npgsql.NpgsqlCommand.ExecuteReader <- Princz.Outbox.Persistence.Npgsql.NpgsqlInboxInsert.TryInsertAsync | 0.5% | 157 |
| 13 | library | Princz.Outbox.Transport.RabbitMqAmqp10.Amqp10Messages.Create | 0.4% | 115 |
| 14 | 3rd-party<-library | Amqp: Amqp.Session.WriteDelivery <- Princz.Outbox.Transport.RabbitMqAmqp10.RabbitMqAmqp10OutboxPublisher.PublishCoreAsync | 0.4% | 105 |
| 15 | 3rd-party<-library | Npgsql: Npgsql.NpgsqlDataSource.OpenConnectionAsync <- Princz.Outbox.Persistence.Npgsql.NpgsqlInboxRepository.BeginProcessingAsync | 0.4% | 133 |
| 16 | 3rd-party<-library | Npgsql: Npgsql.Internal.NpgsqlConnector.ExecuteInternalCommand <- Princz.Outbox.Persistence.Npgsql.NpgsqlInboxRepository+ProcessingSession.CommitAsync | 0.3% | 120 |
| 17 | library | Princz.Outbox.Persistence.Npgsql.NpgsqlInboxRepository.BeginProcessingAsync | 0.3% | 112 |
| 18 | 3rd-party (no caller) | Amqp: Amqp.Session.OnDispose | 0.3% | 105 |
| 19 | 3rd-party<-library | Npgsql: Npgsql.NpgsqlTransaction.Commit <- Princz.Outbox.Persistence.Npgsql.NpgsqlInboxRepository+ProcessingSession.CommitAsync | 0.3% | 94 |
| 20 | 3rd-party (no caller) | RabbitMQ: RabbitMQ.Client.ReadOnlyBasicProperties..ctor | 0.3% | 93 |
| 21 | 3rd-party<-harness | Npgsql: Npgsql.NpgsqlCommand.TruncateStatementsToOne <- Outbox.EndToEnd.Program.WriteInboxBusinessAsync | 0.2% | 81 |
| 22 | 3rd-party (no caller) | Amqp: Amqp.TcpTransport+TcpSocket.Amqp-IAsyncTransport-ReceiveAsync | 0.2% | 75 |
| 23 | 3rd-party (no caller) | Npgsql: Npgsql.BackendMessages.RowDescriptionMessage.Load | 0.2% | 55 |
| 24 | 3rd-party<-library | Npgsql: Npgsql.Internal.NpgsqlConnector.ReadMessageLong <- Princz.Outbox.Persistence.Npgsql.NpgsqlInboxInsert.TryInsertAsync | 0.2% | 73 |
| 25 | 3rd-party<-library | Amqp: Amqp.TcpTransport+TcpSocket.Amqp.IAsyncTransport.SendAsync <- Princz.Outbox.Transport.RabbitMqAmqp10.RabbitMqAmqp10OutboxPublisher.PublishCoreAsync | 0.2% | 44 |

#### Top 15 call sites with type

| # | Owner | Call site | Share | B/msg |
|---|---|---|---|---|
| 1 | harness: payload decode (Validate) | Outbox: Outbox.EndToEnd.Program+Workload.Validate -> `System.String` | 44.3% | 15,402 |
| 2 | 3rd-party<-library | RabbitMQ: RabbitMQ.AMQP.Client.Impl.AmqpPublisher.PublishAsync <- Princz.Outbox.Transport.RabbitMqAmqp10.RabbitMqAmqp10OutboxPublisher.PublishCoreAsync -> `System.Byte[]` | 29.4% | 7,580 |
| 3 | harness: payload decode (Validate) | Outbox: Outbox.EndToEnd.Program+Workload.Validate -> `Outbox.EndToEnd.BenchmarkEvent` | 7.2% | 2,489 |
| 4 | 3rd-party<-library | Amqp: Amqp.Types.Encoder.WriteSymbol <- Princz.Outbox.Transport.RabbitMqAmqp10.RabbitMqAmqp10OutboxPublisher.PublishCoreAsync -> `System.Byte[]` | 4.4% | 1,143 |
| 5 | 3rd-party<-library | Amqp: Amqp.Framing.Properties.WriteField <- Princz.Outbox.Transport.RabbitMqAmqp10.RabbitMqAmqp10OutboxPublisher.PublishCoreAsync -> `System.Byte[]` | 1.5% | 395 |
| 6 | 3rd-party<-library | RabbitMQ: RabbitMQ.AMQP.Client.Impl.AmqpPublisher.PublishAsync <- Princz.Outbox.Transport.RabbitMqAmqp10.RabbitMqAmqp10OutboxPublisher.PublishCoreAsync -> `Amqp.Delivery` | 1.0% | 268 |
| 7 | 3rd-party<-harness | Npgsql: Npgsql.NpgsqlDataReader.NextResult <- Outbox.EndToEnd.Program.WriteInboxBusinessAsync -> `AsyncStateMachineBox`1[System.Boolean,Npgsql.NpgsqlDataReader+<NextResult>d__52]` | 0.6% | 212 |
| 8 | 3rd-party<-library | Npgsql: Npgsql.NpgsqlDataReader.NextResult <- Princz.Outbox.Persistence.Npgsql.NpgsqlInboxInsert.TryInsertAsync -> `AsyncStateMachineBox`1[System.Boolean,Npgsql.NpgsqlDataReader+<NextResult>d__52]` | 0.6% | 205 |
| 9 | 3rd-party<-harness | Npgsql: Npgsql.NpgsqlCommand.ExecuteReader <- Outbox.EndToEnd.Program.WriteInboxBusinessAsync -> `AsyncStateMachineBox`1[Npgsql.NpgsqlDataReader,Npgsql.NpgsqlCommand+<ExecuteReader>d__122]` | 0.5% | 189 |
| 10 | harness | Outbox.EndToEnd.Program.WriteInboxBusinessAsync -> `Npgsql.NpgsqlParameter`1[System.Guid]` | 0.5% | 177 |
| 11 | 3rd-party<-harness | Npgsql: Npgsql.NpgsqlCommand.ExecuteNonQuery <- Outbox.EndToEnd.Program.WriteInboxBusinessAsync -> `AsyncStateMachineBox`1[System.Int32,Npgsql.NpgsqlCommand+<ExecuteNonQuery>d__110]` | 0.5% | 167 |
| 12 | 3rd-party<-library | Npgsql: Npgsql.NpgsqlCommand.ExecuteReader <- Princz.Outbox.Persistence.Npgsql.NpgsqlInboxInsert.TryInsertAsync -> `AsyncStateMachineBox`1[Npgsql.NpgsqlDataReader,Npgsql.NpgsqlCommand+<ExecuteReader>d__122]` | 0.5% | 157 |
| 13 | 3rd-party (no caller) | RabbitMQ: RabbitMQ.Client.Impl.Channel.HandleBasicDeliverAsync -> `System.String` | 0.4% | 144 |
| 14 | harness | Outbox.EndToEnd.Program.WriteInboxBusinessAsync -> `Npgsql.NpgsqlParameter`1[System.Int32]` | 0.4% | 137 |
| 15 | 3rd-party<-library | Npgsql: Npgsql.NpgsqlDataSource.OpenConnectionAsync <- Princz.Outbox.Persistence.Npgsql.NpgsqlInboxRepository.BeginProcessingAsync -> `Npgsql.NpgsqlConnection` | 0.4% | 133 |

#### Princz.Outbox frames, inclusive (rooted view)

| # | Frame | Share | B/msg |
|---|---|---|---|
| 1 | Princz.Outbox.OutboxDispatcher.PublishInWindowAsync | 38.3% | 9,855 |
| 2 | Princz.Outbox.OutboxDispatcher+PublishWindow.Add | 38.3% | 9,851 |
| 3 | Princz.Outbox.Transport.RabbitMqAmqp10.RabbitMqAmqp10OutboxPublisher.PublishCoreAsync | 38.3% | 9,851 |
| 4 | Princz.Outbox.InboxProcessor.AttemptAsync | 7.2% | 2,491 |
| 5 | Princz.Outbox.Persistence.Npgsql.NpgsqlOutboxStore.ReadMessagesAsync | 6.2% | 1,601 |
| 6 | Princz.Outbox.Persistence.Npgsql.NpgsqlInboxRepository.BeginProcessingAsync | 6.1% | 2,122 |
| 7 | Princz.Outbox.Persistence.Npgsql.NpgsqlOutboxStore.ReadBatchAsync | 6.0% | 1,542 |
| 8 | Princz.Outbox.OutboxDispatcher.DispatchAsync | 6.0% | 1,538 |
| 9 | Princz.Outbox.Persistence.Npgsql.NpgsqlInboxInsert.TryInsertAsync | 5.4% | 1,874 |
| 10 | Princz.Outbox.Persistence.Npgsql.NpgsqlInboxRepository.ExecuteProcessingAsync | 2.1% | 728 |
| 11 | Princz.Outbox.InboxProcessor.ProcessAsync | 2.1% | 728 |
| 12 | Princz.Outbox.Persistence.Npgsql.NpgsqlInboxRepository+ProcessingSession.CommitAsync | 0.6% | 214 |
| 13 | Princz.Outbox.Transport.RabbitMqAmqp10.Amqp10Messages.Create | 0.5% | 140 |
| 14 | Princz.Outbox.Transport.RabbitMqAmqp10.Amqp10Messages.Body | 0.1% | 25 |
| 15 | Princz.Outbox.Persistence.Npgsql.NpgsqlArrayOutboxUnitOfWork.CommitAsync | 0.1% | 24 |
| 16 | Princz.Outbox.Persistence.Npgsql.NpgsqlArrayOutboxUnitOfWork.AddOutboxMessage | 0.1% | 22 |
| 17 | Princz.Outbox.SystemTextJsonOutboxSerializer.Serialize | 0.1% | 22 |
| 18 | Princz.Outbox.OutboxPipeline+Drain.RunWaveAsync | 0.0% | 12 |
| 19 | Princz.Outbox.OutboxNotifier.WaitAsync | 0.0% | 9 |
| 20 | Princz.Outbox.OutboxPipeline+Drain.RunAsync | 0.0% | 9 |

