Sampled AllocationTick bytes: 1,569,325,688 in 14,504 events; window 58.8 s; alloc-rate counter sum 1,446,297,416 B over 60 intervals; GC starts 94.
Window messages: produced 67,400, dispatched 67,300, consumed 40,219. Whole process: 21,458 B per produced message, 35,961 B per consumed message.

#### Top 25 allocated types

| # | Item | Share | B/msg |
|---|---|---|---|
| 1 | `System.String` | 45.2% | 15,958 |
| 2 | `System.Byte[]` | 21.0% | 7,527 |
| 3 | `Outbox.EndToEnd.BenchmarkEvent` | 7.2% | 2,600 |
| 4 | `<>c__DisplayClass3_0[System.Byte[]]` | 5.6% | 2,010 |
| 5 | `AsyncStateMachineBox`1[NATS.Client.Core.NatsMsg`1[NATS.Client.JetStream.Models.PubAckResponse],NATS.Client.Core.NatsConnection+<RequestAsync>d__146`2[System.ReadOnlyMemory`1[System.Byte],NATS.Client.JetStream.Models.PubAckResponse]]` | 2.5% | 546 |
| 6 | `AsyncStateMachineBox`1[NATS.Client.Core.NatsMsg`1[System.Object],NATS.Client.Core.NatsConnection+<RequestAsync>d__146`2[System.Buffers.ReadOnlySequence`1[System.Byte],System.Object]]` | 1.3% | 453 |
| 7 | `AsyncStateMachineBox`1[System.Boolean,Npgsql.NpgsqlDataReader+<NextResult>d__52]` | 1.1% | 390 |
| 8 | `AsyncStateMachineBox`1[Npgsql.NpgsqlDataReader,Npgsql.NpgsqlCommand+<ExecuteReader>d__122]` | 1.1% | 381 |
| 9 | `AsyncStateMachineBox`1[NATS.Client.Core.NatsMsg`1[NATS.Client.JetStream.Models.PubAckResponse],NATS.Client.Core.Internal.ReplyTask`1+<GetResultAsync>d__18[NATS.Client.JetStream.Models.PubAckResponse]]` | 0.9% | 185 |
| 10 | `System.Threading.TimerQueueTimer` | 0.8% | 212 |
| 11 | `CancellationPromise`1[System.Threading.Tasks.VoidTaskResult]` | 0.7% | 167 |
| 12 | `AsyncStateMachineBox`1[System.Threading.Tasks.VoidTaskResult,NATS.Client.JetStream.NatsJSMsg`1+<SendAckAsync>d__29[System.Byte[]]]` | 0.7% | 241 |
| 13 | `System.SByte[]` | 0.7% | 144 |
| 14 | `NATS.Client.Core.Internal.ReplyTask`1[NATS.Client.JetStream.Models.PubAckResponse]` | 0.6% | 131 |
| 15 | `StateMachineBox`1[Npgsql.IBackendMessage,Npgsql.Internal.NpgsqlConnector+<ReadMessageLong>d__234]` | 0.5% | 171 |
| 16 | `AsyncStateMachineBox`1[NATS.Client.Core.NatsMsg`1[System.Object],NATS.Client.Core.Internal.ReplyTask`1+<GetResultAsync>d__18[System.Object]]` | 0.4% | 156 |
| 17 | `Npgsql.NpgsqlConnection` | 0.4% | 135 |
| 18 | `AsyncStateMachineBox`1[System.Int32,Npgsql.NpgsqlCommand+<ExecuteNonQuery>d__110]` | 0.4% | 135 |
| 19 | `NATS.Client.Core.NatsSubOpts` | 0.4% | 127 |
| 20 | `Npgsql.NpgsqlParameter`1[System.Int32]` | 0.3% | 124 |
| 21 | `AsyncStateMachineBox`1[System.Threading.Tasks.VoidTaskResult,Npgsql.Internal.NpgsqlConnector+<ExecuteInternalCommand>d__302]` | 0.3% | 122 |
| 22 | `Npgsql.NpgsqlParameter`1[System.Guid]` | 0.3% | 122 |
| 23 | `NATS.Client.Core.Internal.ReplyTask`1[System.Object]` | 0.3% | 119 |
| 24 | `AsyncStateMachineBox`1[System.Threading.Tasks.VoidTaskResult,Outbox.EndToEnd.Program+<WriteInboxBusinessAsync>d__36]` | 0.3% | 119 |
| 25 | `AsyncStateMachineBox`1[System.Threading.Tasks.VoidTaskResult,Outbox.EndToEnd.Program+Workload+<ProcessAsync>d__51]` | 0.3% | 117 |

#### Owner groups

| # | Item | Share | B/msg |
|---|---|---|---|
| 1 | harness: payload decode (Validate) | 49.7% | 17,860 |
| 2 | 3rd-party (no caller) | 31.5% | 10,759 |
| 3 | 3rd-party<-library | 9.0% | 2,311 |
| 4 | 3rd-party<-harness | 6.0% | 2,117 |
| 5 | harness | 2.8% | 954 |
| 6 | library | 1.0% | 313 |
| 7 | BCL/runtime only | 0.1% | 22 |

#### Path split (frame nearest the allocation that names a path)

| Path | Share | Window bytes | Divided by | B/msg |
|---|---|---|---|---|
| write | 0.3% | 4,445,539 | 67,400 | 66 |
| dispatch | 7.7% | 112,009,547 | 67,300 | 1,664 |
| inbox | 88.8% | 1,284,061,662 | 40,219 | 31,927 |
| unattributed | 3.2% | 45,780,668 | 67,400 | 679 |

#### Path x owner (B/msg divided by the path count)

| Path | Owner | Share | B/msg |
|---|---|---|---|
| dispatch | 3rd-party<-library | 6.4% | 1,366 |
| dispatch | 3rd-party (no caller) | 0.7% | 160 |
| dispatch | library | 0.4% | 86 |
| dispatch | harness | 0.2% | 38 |
| inbox | harness: payload decode (Validate) | 49.7% | 17,860 |
| inbox | 3rd-party (no caller) | 27.6% | 9,942 |
| inbox | 3rd-party<-harness | 5.7% | 2,061 |
| inbox | 3rd-party<-library | 2.6% | 938 |
| inbox | harness | 2.5% | 899 |
| inbox | library | 0.6% | 227 |
| unattributed | 3rd-party (no caller) | 3.1% | 657 |
| unattributed | BCL/runtime only | 0.1% | 22 |
| write | 3rd-party<-harness | 0.2% | 41 |

#### Top 25 allocating call sites (first non-BCL frame) with owner

| # | Owner | Call site | Share | B/msg |
|---|---|---|---|---|
| 1 | harness: payload decode (Validate) | Outbox: Outbox.EndToEnd.Program+<>c__DisplayClass21_2+<RunJetStreamAsync.ReadAsync>d | 49.7% | 17,860 |
| 2 | 3rd-party (no caller) | NATS: NATS.Client.Core.NatsRawSerializer.NATS.Client.Core.INatsDeserializeWithContext<T>.Deserialize | 20.8% | 7,476 |
| 3 | 3rd-party (no caller) | NATS: NATS.Client.JetStream.Internal.NatsJSConsume.ReceiveInternalAsync[System.__Canon] | 5.8% | 2,093 |
| 4 | 3rd-party<-library | NATS: NATS.Client.Core.NatsConnection.RequestAsync,System.__Canon] <- Princz.Outbox.Transport.Nats.NatsOutboxPublisher.SendAsync | 2.5% | 546 |
| 5 | harness | Outbox.EndToEnd.Program.WriteInboxBusinessAsync | 1.8% | 635 |
| 6 | 3rd-party (no caller) | NATS: NATS.Client.Core.NatsMsg.BuildInternal | 1.5% | 454 |
| 7 | 3rd-party<-harness | NATS: NATS.Client.Core.NatsConnection.RequestAsync,System.__Canon] <- Outbox.EndToEnd.Program.RunJetStreamAsync.SettleAsync | 1.3% | 453 |
| 8 | 3rd-party (no caller) | NATS: NATS.Client.Core.NatsUtf8PrimitivesSerializer.NATS.Client.Core.INatsDeserializeWithContext<T>.Deserialize | 1.2% | 255 |
| 9 | 3rd-party<-library | NATS: NATS.Client.Core.Internal.ReplyTask.GetResultAsync[System.__Canon] <- Princz.Outbox.Transport.Nats.NatsOutboxPublisher.SendAsync | 1.1% | 245 |
| 10 | 3rd-party<-library | NATS: NATS.Client.Core.Internal.ReplyTaskFactory.CreateReplyTask <- Princz.Outbox.Transport.Nats.NatsOutboxPublisher.SendAsync | 1.1% | 243 |
| 11 | 3rd-party<-harness | NATS: NATS.Client.Core.Internal.ReplyTask.GetResultAsync[System.__Canon] <- Outbox.EndToEnd.Program.RunJetStreamAsync.SettleAsync | 0.8% | 297 |
| 12 | harness | Outbox.EndToEnd.Program+Workload.ProcessAsync | 0.7% | 258 |
| 13 | 3rd-party (no caller) | NATS: NATS.Client.Core.Internal.ReplyTask.GetResultAsync[System.__Canon] | 0.7% | 149 |
| 14 | 3rd-party<-harness | NATS: NATS.Client.Core.Internal.ReplyTaskFactory.CreateReplyTask <- Outbox.EndToEnd.Program.RunJetStreamAsync.SettleAsync | 0.7% | 246 |
| 15 | 3rd-party<-harness | NATS: NATS.Client.JetStream.NatsJSMsg.SendAckAsync[System.__Canon] <- Outbox.EndToEnd.Program.RunJetStreamAsync.SettleAsync | 0.7% | 241 |
| 16 | 3rd-party<-library | NATS: NATS.Client.Core.Commands.CommandWriter.PublishStateMachineAsync <- Princz.Outbox.Transport.Nats.NatsOutboxPublisher.SendAsync | 0.7% | 143 |
| 17 | 3rd-party<-harness | Npgsql: Npgsql.NpgsqlDataReader.NextResult <- Outbox.EndToEnd.Program.WriteInboxBusinessAsync | 0.6% | 209 |
| 18 | 3rd-party<-library | Npgsql: Npgsql.NpgsqlCommand.ExecuteReader <- Princz.Outbox.Persistence.Npgsql.NpgsqlInboxInsert.TryInsertAsync | 0.5% | 193 |
| 19 | 3rd-party<-harness | Npgsql: Npgsql.NpgsqlCommand.ExecuteReader <- Outbox.EndToEnd.Program.WriteInboxBusinessAsync | 0.5% | 185 |
| 20 | 3rd-party (no caller) | NATS: NATS.Client.Core.Internal.NatsReadProtocolProcessor.ParseMessageHeader | 0.5% | 108 |
| 21 | 3rd-party<-library | Npgsql: Npgsql.NpgsqlDataReader.NextResult <- Princz.Outbox.Persistence.Npgsql.NpgsqlInboxInsert.TryInsertAsync | 0.5% | 171 |
| 22 | 3rd-party<-library | Npgsql: Npgsql.Internal.NpgsqlConnector.ReadMessageLong <- Princz.Outbox.Persistence.Npgsql.NpgsqlInboxInsert.TryInsertAsync | 0.5% | 168 |
| 23 | 3rd-party (no caller) | NATS: NATS.Client.Core.Internal.NatsReadProtocolProcessor.ParseHMessageHeader | 0.4% | 93 |
| 24 | library | Princz.Outbox.Transport.Nats.NatsOutboxPublisher.FillHeaders | 0.4% | 84 |
| 25 | 3rd-party<-library | Npgsql: Npgsql.NpgsqlDataSource.OpenConnectionAsync <- Princz.Outbox.Persistence.Npgsql.NpgsqlInboxRepository.BeginProcessingAsync | 0.4% | 129 |

#### Top 15 call sites with type

| # | Owner | Call site | Share | B/msg |
|---|---|---|---|---|
| 1 | harness: payload decode (Validate) | Outbox: Outbox.EndToEnd.Program+<>c__DisplayClass21_2+<RunJetStreamAsync.ReadAsync>d -> `System.String` | 42.4% | 15,236 |
| 2 | 3rd-party (no caller) | NATS: NATS.Client.Core.NatsRawSerializer.NATS.Client.Core.INatsDeserializeWithContext<T>.Deserialize -> `System.Byte[]` | 20.8% | 7,476 |
| 3 | harness: payload decode (Validate) | Outbox: Outbox.EndToEnd.Program+<>c__DisplayClass21_2+<RunJetStreamAsync.ReadAsync>d -> `Outbox.EndToEnd.BenchmarkEvent` | 7.2% | 2,600 |
| 4 | 3rd-party (no caller) | NATS: NATS.Client.JetStream.Internal.NatsJSConsume.ReceiveInternalAsync[System.__Canon] -> `<>c__DisplayClass3_0[System.Byte[]]` | 5.6% | 2,010 |
| 5 | 3rd-party<-library | NATS: NATS.Client.Core.NatsConnection.RequestAsync,System.__Canon] <- Princz.Outbox.Transport.Nats.NatsOutboxPublisher.SendAsync -> `AsyncStateMachineBox`1[NATS.Client.Core.NatsMsg`1[NATS.Client.JetStream.Models.PubAckResponse],NATS.Client.Core.NatsConnection+<RequestAsync>d__146`2[System.ReadOnlyMemory`1[System.Byte],NATS.Client.JetStream.Models.PubAckResponse]]` | 2.5% | 546 |
| 6 | 3rd-party<-harness | NATS: NATS.Client.Core.NatsConnection.RequestAsync,System.__Canon] <- Outbox.EndToEnd.Program.RunJetStreamAsync.SettleAsync -> `AsyncStateMachineBox`1[NATS.Client.Core.NatsMsg`1[System.Object],NATS.Client.Core.NatsConnection+<RequestAsync>d__146`2[System.Buffers.ReadOnlySequence`1[System.Byte],System.Object]]` | 1.3% | 453 |
| 7 | 3rd-party<-harness | NATS: NATS.Client.JetStream.NatsJSMsg.SendAckAsync[System.__Canon] <- Outbox.EndToEnd.Program.RunJetStreamAsync.SettleAsync -> `AsyncStateMachineBox`1[System.Threading.Tasks.VoidTaskResult,NATS.Client.JetStream.NatsJSMsg`1+<SendAckAsync>d__29[System.Byte[]]]` | 0.7% | 241 |
| 8 | 3rd-party (no caller) | NATS: NATS.Client.Core.NatsUtf8PrimitivesSerializer.NATS.Client.Core.INatsDeserializeWithContext<T>.Deserialize -> `System.SByte[]` | 0.7% | 144 |
| 9 | 3rd-party<-library | NATS: NATS.Client.Core.Internal.ReplyTaskFactory.CreateReplyTask <- Princz.Outbox.Transport.Nats.NatsOutboxPublisher.SendAsync -> `NATS.Client.Core.Internal.ReplyTask`1[NATS.Client.JetStream.Models.PubAckResponse]` | 0.6% | 131 |
| 10 | 3rd-party<-harness | Npgsql: Npgsql.NpgsqlDataReader.NextResult <- Outbox.EndToEnd.Program.WriteInboxBusinessAsync -> `AsyncStateMachineBox`1[System.Boolean,Npgsql.NpgsqlDataReader+<NextResult>d__52]` | 0.6% | 209 |
| 11 | 3rd-party<-library | Npgsql: Npgsql.NpgsqlCommand.ExecuteReader <- Princz.Outbox.Persistence.Npgsql.NpgsqlInboxInsert.TryInsertAsync -> `AsyncStateMachineBox`1[Npgsql.NpgsqlDataReader,Npgsql.NpgsqlCommand+<ExecuteReader>d__122]` | 0.5% | 193 |
| 12 | 3rd-party<-library | NATS: NATS.Client.Core.Internal.ReplyTask.GetResultAsync[System.__Canon] <- Princz.Outbox.Transport.Nats.NatsOutboxPublisher.SendAsync -> `AsyncStateMachineBox`1[NATS.Client.Core.NatsMsg`1[NATS.Client.JetStream.Models.PubAckResponse],NATS.Client.Core.Internal.ReplyTask`1+<GetResultAsync>d__18[NATS.Client.JetStream.Models.PubAckResponse]]` | 0.5% | 115 |
| 13 | 3rd-party<-harness | Npgsql: Npgsql.NpgsqlCommand.ExecuteReader <- Outbox.EndToEnd.Program.WriteInboxBusinessAsync -> `AsyncStateMachineBox`1[Npgsql.NpgsqlDataReader,Npgsql.NpgsqlCommand+<ExecuteReader>d__122]` | 0.5% | 185 |
| 14 | 3rd-party (no caller) | NATS: NATS.Client.Core.Internal.NatsReadProtocolProcessor.ParseMessageHeader -> `System.String` | 0.5% | 108 |
| 15 | 3rd-party<-library | Npgsql: Npgsql.NpgsqlDataReader.NextResult <- Princz.Outbox.Persistence.Npgsql.NpgsqlInboxInsert.TryInsertAsync -> `AsyncStateMachineBox`1[System.Boolean,Npgsql.NpgsqlDataReader+<NextResult>d__52]` | 0.5% | 171 |

#### Princz.Outbox frames, inclusive (rooted view)

| # | Frame | Share | B/msg |
|---|---|---|---|
| 1 | Princz.Outbox.InboxProcessor.AttemptAsync | 10.7% | 3,840 |
| 2 | Princz.Outbox.OutboxDispatcher.PublishInWindowAsync | 6.3% | 1,348 |
| 3 | Princz.Outbox.Transport.Nats.NatsOutboxPublisher.SendAsync | 6.2% | 1,343 |
| 4 | Princz.Outbox.OutboxDispatcher+PublishWindow.Add | 6.2% | 1,343 |
| 5 | Princz.Outbox.Persistence.Npgsql.NpgsqlInboxRepository.BeginProcessingAsync | 5.9% | 2,114 |
| 6 | Princz.Outbox.Persistence.Npgsql.NpgsqlInboxInsert.TryInsertAsync | 5.2% | 1,876 |
| 7 | Princz.Outbox.InboxProcessor.ProcessAsync | 2.6% | 926 |
| 8 | Princz.Outbox.Persistence.Npgsql.NpgsqlInboxRepository.ExecuteProcessingAsync | 2.6% | 926 |
| 9 | Princz.Outbox.Persistence.Npgsql.NpgsqlOutboxStore.ReadMessagesAsync | 1.4% | 309 |
| 10 | Princz.Outbox.OutboxDispatcher.DispatchAsync | 1.1% | 237 |
| 11 | Princz.Outbox.Persistence.Npgsql.NpgsqlOutboxStore.ReadBatchAsync | 1.1% | 236 |
| 12 | Princz.Outbox.Persistence.Npgsql.NpgsqlInboxRepository+ProcessingSession.CommitAsync | 0.6% | 212 |
| 13 | Princz.Outbox.Transport.Nats.NatsOutboxPublisher.FillHeaders | 0.4% | 84 |
| 14 | Princz.Outbox.Persistence.Npgsql.NpgsqlArrayOutboxUnitOfWork.AddOutboxMessage | 0.2% | 41 |
| 15 | Princz.Outbox.SystemTextJsonOutboxSerializer.Serialize | 0.2% | 41 |
| 16 | Princz.Outbox.Persistence.Npgsql.NpgsqlArrayOutboxUnitOfWork.CommitAsync | 0.1% | 21 |
| 17 | Princz.Outbox.Persistence.Npgsql.NpgsqlOutboxReadBatch.SaveAsync | 0.0% | 10 |
| 18 | Princz.Outbox.OutboxPipeline+Drain.RunWaveAsync | 0.0% | 7 |
| 19 | Princz.Outbox.OutboxPipeline+Drain.RunAsync | 0.0% | 6 |
| 20 | Princz.Outbox.OutboxNotifier.WaitAsync | 0.0% | 6 |

