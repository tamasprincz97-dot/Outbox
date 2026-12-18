Sampled AllocationTick bytes: 1,705,400,152 in 15,983 events; window 59.1 s; alloc-rate counter sum 1,685,934,432 B over 60 intervals; GC starts 102.
Window messages: produced 117,800, dispatched 117,800, consumed 90,472. Whole process: 14,312 B per produced message, 18,635 B per consumed message.

#### Top 25 allocated types

| # | Item | Share | B/msg |
|---|---|---|---|
| 1 | `System.String` | 47.3% | 8,790 |
| 2 | `System.Byte[]` | 22.6% | 4,163 |
| 3 | `AsyncStateMachineBox`1[System.Boolean,Npgsql.NpgsqlDataReader+<NextResult>d__52]` | 2.5% | 467 |
| 4 | `Npgsql.NpgsqlParameter`1[System.Guid]` | 2.0% | 369 |
| 5 | `<>z__ReadOnlyList`1[Outbox.EndToEnd.Program+Observation]` | 2.0% | 369 |
| 6 | `StateMachineBox`1[System.Threading.Tasks.VoidTaskResult,Princz.Outbox.InboxProcessor+<AttemptAsync>d__1`1[Outbox.EndToEnd.Program+Observation]]` | 2.0% | 365 |
| 7 | `Confluent.Kafka.Impl.rd_kafka_message` | 1.7% | 289 |
| 8 | `AsyncStateMachineBox`1[Npgsql.NpgsqlDataReader,Npgsql.NpgsqlCommand+<ExecuteReader>d__122]` | 1.6% | 303 |
| 9 | `StateMachineBox`1[Npgsql.IBackendMessage,Npgsql.Internal.NpgsqlConnector+<ReadMessageLong>d__234]` | 1.3% | 248 |
| 10 | `StateMachineBox`1[Princz.Outbox.IInboxProcessingSession,Princz.Outbox.Persistence.Npgsql.NpgsqlInboxRepository+<BeginProcessingAsync>d__3]` | 1.2% | 229 |
| 11 | `Npgsql.NpgsqlCommand` | 1.0% | 194 |
| 12 | `AsyncStateMachineBox`1[System.Int32,Npgsql.NpgsqlCommand+<ExecuteNonQuery>d__110]` | 0.9% | 164 |
| 13 | `Npgsql.NpgsqlParameter`1[System.Int32]` | 0.8% | 151 |
| 14 | `AsyncStateMachineBox`1[System.Threading.Tasks.VoidTaskResult,Npgsql.Internal.NpgsqlConnector+<ExecuteInternalCommand>d__302]` | 0.8% | 147 |
| 15 | `StateMachineBox`1[System.Boolean,Princz.Outbox.Persistence.Npgsql.NpgsqlInboxInsert+<TryInsertAsync>d__6]` | 0.8% | 143 |
| 16 | `Confluent.Kafka.Message`2[System.Byte[],System.Byte[]]` | 0.7% | 102 |
| 17 | `AsyncStateMachineBox`1[System.Threading.Tasks.VoidTaskResult,Outbox.EndToEnd.Program+<WriteInboxBusinessAsync>d__36]` | 0.7% | 128 |
| 18 | `AsyncStateMachineBox`1[System.Threading.Tasks.VoidTaskResult,Npgsql.NpgsqlTransaction+<Commit>d__17]` | 0.7% | 122 |
| 19 | `Npgsql.NpgsqlConnection` | 0.5% | 94 |
| 20 | `Npgsql.NpgsqlBatchCommand` | 0.4% | 82 |
| 21 | `TypedDeliveryHandlerShim_Action[System.Byte[],System.Byte[]]` | 0.4% | 62 |
| 22 | `Confluent.Kafka.Message`2[Confluent.Kafka.Null,Confluent.Kafka.Null]` | 0.4% | 60 |
| 23 | `Npgsql.Util.ManualResetValueTaskSource`1[Npgsql.Internal.NpgsqlConnector]` | 0.4% | 72 |
| 24 | `Npgsql.NpgsqlParameter[]` | 0.4% | 70 |
| 25 | `Confluent.Kafka.DeliveryReport`2[Confluent.Kafka.Null,Confluent.Kafka.Null]` | 0.4% | 52 |

#### Owner groups

| # | Item | Share | B/msg |
|---|---|---|---|
| 1 | harness: payload decode (Validate) | 43.7% | 8,151 |
| 2 | 3rd-party<-harness | 30.4% | 5,662 |
| 3 | harness | 10.6% | 1,964 |
| 4 | 3rd-party<-library | 7.6% | 1,303 |
| 5 | library | 4.4% | 816 |
| 6 | 3rd-party (no caller) | 3.1% | 446 |
| 7 | BCL/runtime only | 0.1% | 13 |

#### Path split (frame nearest the allocation that names a path)

| Path | Share | Window bytes | Divided by | B/msg |
|---|---|---|---|---|
| write | 0.5% | 8,393,276 | 117,800 | 71 |
| dispatch | 5.3% | 88,518,347 | 117,800 | 751 |
| inbox | 93.5% | 1,577,120,671 | 90,472 | 17,432 |
| unattributed | 0.7% | 11,902,138 | 117,800 | 101 |

#### Path x owner (B/msg divided by the path count)

| Path | Owner | Share | B/msg |
|---|---|---|---|
| dispatch | 3rd-party (no caller) | 2.5% | 359 |
| dispatch | 3rd-party<-library | 2.3% | 324 |
| dispatch | harness | 0.2% | 30 |
| dispatch | 3rd-party<-harness | 0.1% | 21 |
| dispatch | library | 0.1% | 18 |
| inbox | harness: payload decode (Validate) | 43.7% | 8,151 |
| inbox | 3rd-party<-harness | 30.3% | 5,641 |
| inbox | harness | 10.2% | 1,908 |
| inbox | 3rd-party<-library | 5.0% | 938 |
| inbox | library | 4.3% | 794 |
| unattributed | 3rd-party (no caller) | 0.6% | 88 |
| write | 3rd-party<-library | 0.3% | 42 |
| write | harness | 0.2% | 26 |

#### Top 25 allocating call sites (first non-BCL frame) with owner

| # | Owner | Call site | Share | B/msg |
|---|---|---|---|---|
| 1 | harness: payload decode (Validate) | MessagePack: MessagePack.Formatters.NullableStringFormatter.Deserialize | 43.6% | 8,124 |
| 2 | 3rd-party<-harness | Confluent: Confluent.Kafka.Consumer.Consume <- Outbox.EndToEnd.Program+<>c__DisplayClass23_2+<<RunKafkaAsync>b__6>d | 26.0% | 4,842 |
| 3 | harness | Outbox.EndToEnd.Program.WriteInboxBusinessAsync | 6.1% | 1,140 |
| 4 | harness | Outbox.EndToEnd.Program+<>c__DisplayClass23_2+<<RunKafkaAsync>b__6>d | 3.2% | 587 |
| 5 | library | Princz.Outbox.InboxProcessor.AttemptAsync | 2.0% | 365 |
| 6 | 3rd-party (no caller) | Confluent: Confluent.Kafka.Producer.DeliveryReportCallbackImpl | 1.7% | 236 |
| 7 | 3rd-party<-harness | Npgsql: Npgsql.NpgsqlDataReader.NextResult <- Outbox.EndToEnd.Program.WriteInboxBusinessAsync | 1.6% | 299 |
| 8 | library | Princz.Outbox.Persistence.Npgsql.NpgsqlInboxRepository.BeginProcessingAsync | 1.5% | 287 |
| 9 | 3rd-party<-library | Npgsql: Npgsql.Internal.NpgsqlConnector.ReadMessageLong <- Princz.Outbox.Persistence.Npgsql.NpgsqlInboxInsert.TryInsertAsync | 1.3% | 241 |
| 10 | 3rd-party<-library | Confluent: Confluent.Kafka.Impl.SafeKafkaHandle.marshalHeaders <- Princz.Outbox.Transport.Kafka.KafkaOutboxPublisher.TryProduce | 0.9% | 130 |
| 11 | 3rd-party<-harness | Npgsql: Npgsql.NpgsqlCommand.ExecuteReader <- Outbox.EndToEnd.Program.WriteInboxBusinessAsync | 0.9% | 160 |
| 12 | 3rd-party (no caller) | Confluent: Confluent.Kafka.Producer+TypedDeliveryHandlerShim_Action[System.__Canon,System.__Canon].HandleDeliveryReport | 0.9% | 123 |
| 13 | 3rd-party<-harness | Npgsql: Npgsql.NpgsqlCommand.ExecuteNonQuery <- Outbox.EndToEnd.Program.WriteInboxBusinessAsync | 0.9% | 158 |
| 14 | 3rd-party<-library | Npgsql: Npgsql.NpgsqlDataReader.NextResult <- Princz.Outbox.Persistence.Npgsql.NpgsqlInboxInsert.TryInsertAsync | 0.8% | 149 |
| 15 | library | Princz.Outbox.Persistence.Npgsql.NpgsqlInboxInsert.TryInsertAsync | 0.8% | 143 |
| 16 | 3rd-party<-library | Npgsql: Npgsql.Internal.NpgsqlConnector.ExecuteInternalCommand <- Princz.Outbox.Persistence.Npgsql.NpgsqlInboxRepository+ProcessingSession.CommitAsync | 0.8% | 142 |
| 17 | harness | Outbox.EndToEnd.Program+Workload.ProcessAsync | 0.7% | 133 |
| 18 | 3rd-party<-library | Npgsql: Npgsql.NpgsqlCommand.ExecuteReader <- Princz.Outbox.Persistence.Npgsql.NpgsqlInboxInsert.TryInsertAsync | 0.7% | 129 |
| 19 | 3rd-party<-library | Npgsql: Npgsql.NpgsqlTransaction.Commit <- Princz.Outbox.Persistence.Npgsql.NpgsqlInboxRepository+ProcessingSession.CommitAsync | 0.6% | 120 |
| 20 | 3rd-party (no caller) | Npgsql: Npgsql.BackendMessages.RowDescriptionMessage.Load | 0.6% | 80 |
| 21 | 3rd-party<-library | Npgsql: Npgsql.NpgsqlDataSource.OpenConnectionAsync <- Princz.Outbox.Persistence.Npgsql.NpgsqlInboxRepository.BeginProcessingAsync | 0.5% | 85 |
| 22 | 3rd-party<-library | Confluent: Confluent.Kafka.Producer.Produce <- Princz.Outbox.Transport.Kafka.KafkaOutboxPublisher.TryProduce | 0.4% | 62 |
| 23 | 3rd-party<-harness | Npgsql: Npgsql.NpgsqlCommand.TruncateStatementsToOne <- Outbox.EndToEnd.Program.WriteInboxBusinessAsync | 0.4% | 79 |
| 24 | 3rd-party<-harness | Confluent: Confluent.Kafka.Impl.SafeKafkaHandle.GetTopicPartitionOffsetErrorList <- Outbox.EndToEnd.Program+<>c__DisplayClass23_3.RunKafkaAsync.CommitPending | 0.3% | 50 |
| 25 | 3rd-party<-library | Npgsql: Npgsql.Internal.NpgsqlReadBuffer+<ReadAsync.ReadAsyncLong>d <- Princz.Outbox.Persistence.Npgsql.NpgsqlOutboxStore.ReadMessagesAsync | 0.2% | 32 |

#### Top 15 call sites with type

| # | Owner | Call site | Share | B/msg |
|---|---|---|---|---|
| 1 | harness: payload decode (Validate) | MessagePack: MessagePack.Formatters.NullableStringFormatter.Deserialize -> `System.String` | 43.6% | 8,124 |
| 2 | 3rd-party<-harness | Confluent: Confluent.Kafka.Consumer.Consume <- Outbox.EndToEnd.Program+<>c__DisplayClass23_2+<<RunKafkaAsync>b__6>d -> `System.Byte[]` | 21.5% | 4,010 |
| 3 | 3rd-party<-harness | Confluent: Confluent.Kafka.Consumer.Consume <- Outbox.EndToEnd.Program+<>c__DisplayClass23_2+<<RunKafkaAsync>b__6>d -> `System.String` | 2.6% | 493 |
| 4 | harness | Outbox.EndToEnd.Program.WriteInboxBusinessAsync -> `Npgsql.NpgsqlParameter`1[System.Guid]` | 2.0% | 369 |
| 5 | harness | Outbox.EndToEnd.Program+<>c__DisplayClass23_2+<<RunKafkaAsync>b__6>d -> `<>z__ReadOnlyList`1[Outbox.EndToEnd.Program+Observation]` | 2.0% | 369 |
| 6 | library | Princz.Outbox.InboxProcessor.AttemptAsync -> `StateMachineBox`1[System.Threading.Tasks.VoidTaskResult,Princz.Outbox.InboxProcessor+<AttemptAsync>d__1`1[Outbox.EndToEnd.Program+Observation]]` | 2.0% | 365 |
| 7 | 3rd-party<-harness | Npgsql: Npgsql.NpgsqlDataReader.NextResult <- Outbox.EndToEnd.Program.WriteInboxBusinessAsync -> `AsyncStateMachineBox`1[System.Boolean,Npgsql.NpgsqlDataReader+<NextResult>d__52]` | 1.6% | 299 |
| 8 | 3rd-party<-library | Npgsql: Npgsql.Internal.NpgsqlConnector.ReadMessageLong <- Princz.Outbox.Persistence.Npgsql.NpgsqlInboxInsert.TryInsertAsync -> `StateMachineBox`1[Npgsql.IBackendMessage,Npgsql.Internal.NpgsqlConnector+<ReadMessageLong>d__234]` | 1.3% | 241 |
| 9 | library | Princz.Outbox.Persistence.Npgsql.NpgsqlInboxRepository.BeginProcessingAsync -> `StateMachineBox`1[Princz.Outbox.IInboxProcessingSession,Princz.Outbox.Persistence.Npgsql.NpgsqlInboxRepository+<BeginProcessingAsync>d__3]` | 1.2% | 229 |
| 10 | 3rd-party<-harness | Confluent: Confluent.Kafka.Consumer.Consume <- Outbox.EndToEnd.Program+<>c__DisplayClass23_2+<<RunKafkaAsync>b__6>d -> `Confluent.Kafka.Impl.rd_kafka_message` | 1.1% | 203 |
| 11 | harness | Outbox.EndToEnd.Program.WriteInboxBusinessAsync -> `Npgsql.NpgsqlCommand` | 1.0% | 192 |
| 12 | 3rd-party<-library | Confluent: Confluent.Kafka.Impl.SafeKafkaHandle.marshalHeaders <- Princz.Outbox.Transport.Kafka.KafkaOutboxPublisher.TryProduce -> `System.Byte[]` | 0.9% | 130 |
| 13 | 3rd-party<-harness | Npgsql: Npgsql.NpgsqlCommand.ExecuteReader <- Outbox.EndToEnd.Program.WriteInboxBusinessAsync -> `AsyncStateMachineBox`1[Npgsql.NpgsqlDataReader,Npgsql.NpgsqlCommand+<ExecuteReader>d__122]` | 0.9% | 160 |
| 14 | 3rd-party<-harness | Npgsql: Npgsql.NpgsqlCommand.ExecuteNonQuery <- Outbox.EndToEnd.Program.WriteInboxBusinessAsync -> `AsyncStateMachineBox`1[System.Int32,Npgsql.NpgsqlCommand+<ExecuteNonQuery>d__110]` | 0.9% | 158 |
| 15 | harness | Outbox.EndToEnd.Program.WriteInboxBusinessAsync -> `Npgsql.NpgsqlParameter`1[System.Int32]` | 0.8% | 151 |

#### Princz.Outbox frames, inclusive (rooted view)

| # | Frame | Share | B/msg |
|---|---|---|---|
| 1 | Princz.Outbox.InboxProcessor.AttemptAsync | 93.2% | 17,375 |
| 2 | Princz.Outbox.Persistence.Npgsql.NpgsqlInboxRepository.BeginProcessingAsync | 15.8% | 2,942 |
| 3 | Princz.Outbox.Persistence.Npgsql.NpgsqlInboxInsert.TryInsertAsync | 13.9% | 2,596 |
| 4 | Princz.Outbox.InboxProcessor.ProcessAsync | 7.6% | 1,413 |
| 5 | Princz.Outbox.Persistence.Npgsql.NpgsqlInboxRepository.ExecuteProcessingAsync | 7.6% | 1,413 |
| 6 | Princz.Outbox.OutboxDispatcher.PublishInWindowAsync | 1.4% | 203 |
| 7 | Princz.Outbox.Persistence.Npgsql.NpgsqlInboxRepository+ProcessingSession.CommitAsync | 1.4% | 262 |
| 8 | Princz.Outbox.OutboxDispatcher+PublishWindow.Add | 1.3% | 191 |
| 9 | Princz.Outbox.Transport.Kafka.KafkaOutboxPublisher.TryProduce | 1.3% | 191 |
| 10 | Princz.Outbox.Persistence.Npgsql.NpgsqlOutboxStore.ReadMessagesAsync | 0.9% | 124 |
| 11 | Princz.Outbox.Persistence.Npgsql.NpgsqlOutboxStore.ReadBatchAsync | 0.5% | 79 |
| 12 | Princz.Outbox.OutboxDispatcher.DispatchAsync | 0.5% | 74 |
| 13 | Princz.Outbox.OutboxPipeline+Drain.RunWaveAsync | 0.2% | 31 |
| 14 | Princz.Outbox.Persistence.Npgsql.NpgsqlOutboxReadBatch.SaveAsync | 0.2% | 24 |
| 15 | Princz.Outbox.Persistence.Npgsql.NpgsqlArrayOutboxUnitOfWork.AddOutboxMessage | 0.2% | 22 |
| 16 | Princz.Outbox.Serialization.MessagePack.MessagePackOutboxSerializer.Serialize | 0.2% | 22 |
| 17 | Princz.Outbox.OutboxBackgroundService.ExecuteAsync | 0.1% | 21 |
| 18 | Princz.Outbox.OutboxPipeline+Drain.RunAsync | 0.1% | 21 |
| 19 | Princz.Outbox.Persistence.Npgsql.NpgsqlArrayOutboxUnitOfWork.CommitAsync | 0.1% | 21 |
| 20 | Princz.Outbox.OutboxNotifier.WaitAsync | 0.1% | 21 |

