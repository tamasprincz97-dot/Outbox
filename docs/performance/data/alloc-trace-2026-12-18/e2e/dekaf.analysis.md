Sampled AllocationTick bytes: 1,964,069,480 in 18,420 events; window 59.8 s; alloc-rate counter sum 1,942,748,760 B over 60 intervals; GC starts 118.
Window messages: produced 119,700, dispatched 119,600, consumed 108,233. Whole process: 16,230 B per produced message, 17,950 B per consumed message.

#### Top 25 allocated types

| # | Item | Share | B/msg |
|---|---|---|---|
| 1 | `System.String` | 48.8% | 8,743 |
| 2 | `System.Byte[]` | 22.9% | 4,105 |
| 3 | `AsyncStateMachineBox`1[System.Boolean,Npgsql.NpgsqlDataReader+<NextResult>d__52]` | 2.6% | 473 |
| 4 | `Npgsql.NpgsqlParameter`1[System.Guid]` | 2.3% | 417 |
| 5 | `StateMachineBox`1[System.Threading.Tasks.VoidTaskResult,Princz.Outbox.InboxProcessor+<AttemptAsync>d__1`1[Outbox.EndToEnd.Program+Observation]]` | 2.2% | 403 |
| 6 | `AsyncStateMachineBox`1[Npgsql.NpgsqlDataReader,Npgsql.NpgsqlCommand+<ExecuteReader>d__122]` | 2.0% | 359 |
| 7 | `<>z__ReadOnlyList`1[Outbox.EndToEnd.Program+Observation]` | 2.0% | 352 |
| 8 | `StateMachineBox`1[Npgsql.IBackendMessage,Npgsql.Internal.NpgsqlConnector+<ReadMessageLong>d__234]` | 1.3% | 241 |
| 9 | `StateMachineBox`1[Princz.Outbox.IInboxProcessingSession,Princz.Outbox.Persistence.Npgsql.NpgsqlInboxRepository+<BeginProcessingAsync>d__3]` | 1.3% | 228 |
| 10 | `Npgsql.NpgsqlParameter`1[System.Int32]` | 0.9% | 158 |
| 11 | `Npgsql.NpgsqlCommand` | 0.8% | 151 |
| 12 | `Confluent.Kafka.Impl.rd_kafka_message` | 0.8% | 149 |
| 13 | `AsyncStateMachineBox`1[System.Threading.Tasks.VoidTaskResult,Npgsql.Internal.NpgsqlConnector+<ExecuteInternalCommand>d__302]` | 0.8% | 145 |
| 14 | `AsyncStateMachineBox`1[System.Int32,Npgsql.NpgsqlCommand+<ExecuteNonQuery>d__110]` | 0.7% | 131 |
| 15 | `AsyncStateMachineBox`1[System.Threading.Tasks.VoidTaskResult,Outbox.EndToEnd.Program+<WriteInboxBusinessAsync>d__36]` | 0.7% | 131 |
| 16 | `AsyncStateMachineBox`1[System.Threading.Tasks.VoidTaskResult,Npgsql.NpgsqlTransaction+<Commit>d__17]` | 0.7% | 130 |
| 17 | `StateMachineBox`1[System.Boolean,Princz.Outbox.Persistence.Npgsql.NpgsqlInboxInsert+<TryInsertAsync>d__6]` | 0.7% | 121 |
| 18 | `AsyncStateMachineBox`1[System.Threading.Tasks.VoidTaskResult,Outbox.EndToEnd.Program+Workload+<ProcessAsync>d__51]` | 0.5% | 97 |
| 19 | `Npgsql.NpgsqlConnection` | 0.5% | 82 |
| 20 | `Npgsql.NpgsqlBatchCommand` | 0.4% | 77 |
| 21 | `Npgsql.NpgsqlParameter[]` | 0.4% | 68 |
| 22 | `Npgsql.Util.ManualResetValueTaskSource`1[Npgsql.Internal.NpgsqlConnector]` | 0.4% | 65 |
| 23 | `KafkaDelivery[]` | 0.3% | 55 |
| 24 | `Observation[]` | 0.3% | 52 |
| 25 | `ProcessingSession` | 0.3% | 54 |

#### Owner groups

| # | Item | Share | B/msg |
|---|---|---|---|
| 1 | harness: payload decode (Validate) | 44.9% | 8,067 |
| 2 | 3rd-party<-harness | 32.1% | 5,754 |
| 3 | harness | 11.1% | 1,985 |
| 4 | 3rd-party<-library | 6.3% | 1,116 |
| 5 | library | 4.6% | 816 |
| 6 | 3rd-party (no caller) | 0.9% | 151 |
| 7 | BCL/runtime only | 0.1% | 18 |

#### Path split (frame nearest the allocation that names a path)

| Path | Share | Window bytes | Divided by | B/msg |
|---|---|---|---|---|
| write | 0.3% | 5,466,812 | 119,700 | 46 |
| dispatch | 1.6% | 31,209,349 | 119,600 | 261 |
| inbox | 97.5% | 1,893,633,330 | 108,233 | 17,496 |
| unattributed | 0.6% | 12,439,269 | 119,700 | 104 |

#### Path x owner (B/msg divided by the path count)

| Path | Owner | Share | B/msg |
|---|---|---|---|
| dispatch | 3rd-party<-library | 0.9% | 144 |
| dispatch | 3rd-party (no caller) | 0.4% | 64 |
| dispatch | harness | 0.2% | 28 |
| inbox | harness: payload decode (Validate) | 44.9% | 8,067 |
| inbox | 3rd-party<-harness | 32.0% | 5,739 |
| inbox | harness | 10.8% | 1,934 |
| inbox | 3rd-party<-library | 5.3% | 951 |
| inbox | library | 4.5% | 806 |
| unattributed | 3rd-party (no caller) | 0.5% | 86 |
| unattributed | BCL/runtime only | 0.1% | 18 |
| write | harness | 0.1% | 23 |
| write | 3rd-party<-library | 0.1% | 22 |

#### Top 25 allocating call sites (first non-BCL frame) with owner

| # | Owner | Call site | Share | B/msg |
|---|---|---|---|---|
| 1 | harness: payload decode (Validate) | MessagePack: MessagePack.Formatters.NullableStringFormatter.Deserialize | 44.8% | 8,043 |
| 2 | 3rd-party<-harness | Confluent: Confluent.Kafka.Consumer.Consume <- Outbox.EndToEnd.Program+<>c__DisplayClass23_2+<<RunKafkaAsync>b__6>d | 27.5% | 4,929 |
| 3 | harness | Outbox.EndToEnd.Program.WriteInboxBusinessAsync | 6.2% | 1,115 |
| 4 | harness | Outbox.EndToEnd.Program+<>c__DisplayClass23_2+<<RunKafkaAsync>b__6>d | 3.3% | 600 |
| 5 | library | Princz.Outbox.InboxProcessor.AttemptAsync | 2.2% | 403 |
| 6 | 3rd-party<-harness | Npgsql: Npgsql.NpgsqlDataReader.NextResult <- Outbox.EndToEnd.Program.WriteInboxBusinessAsync | 1.7% | 312 |
| 7 | library | Princz.Outbox.Persistence.Npgsql.NpgsqlInboxRepository.BeginProcessingAsync | 1.6% | 282 |
| 8 | 3rd-party<-library | Npgsql: Npgsql.Internal.NpgsqlConnector.ReadMessageLong <- Princz.Outbox.Persistence.Npgsql.NpgsqlInboxInsert.TryInsertAsync | 1.3% | 233 |
| 9 | 3rd-party<-harness | Npgsql: Npgsql.NpgsqlCommand.ExecuteReader <- Outbox.EndToEnd.Program.WriteInboxBusinessAsync | 1.1% | 190 |
| 10 | 3rd-party<-library | Npgsql: Npgsql.NpgsqlCommand.ExecuteReader <- Princz.Outbox.Persistence.Npgsql.NpgsqlInboxInsert.TryInsertAsync | 0.9% | 156 |
| 11 | harness | Outbox.EndToEnd.Program+Workload.ProcessAsync | 0.9% | 153 |
| 12 | 3rd-party<-library | Npgsql: Npgsql.NpgsqlDataReader.NextResult <- Princz.Outbox.Persistence.Npgsql.NpgsqlInboxInsert.TryInsertAsync | 0.8% | 145 |
| 13 | 3rd-party<-library | Npgsql: Npgsql.Internal.NpgsqlConnector.ExecuteInternalCommand <- Princz.Outbox.Persistence.Npgsql.NpgsqlInboxRepository+ProcessingSession.CommitAsync | 0.8% | 141 |
| 14 | 3rd-party<-library | Npgsql: Npgsql.NpgsqlTransaction.Commit <- Princz.Outbox.Persistence.Npgsql.NpgsqlInboxRepository+ProcessingSession.CommitAsync | 0.7% | 130 |
| 15 | 3rd-party<-harness | Npgsql: Npgsql.NpgsqlCommand.ExecuteNonQuery <- Outbox.EndToEnd.Program.WriteInboxBusinessAsync | 0.7% | 125 |
| 16 | library | Princz.Outbox.Persistence.Npgsql.NpgsqlInboxInsert.TryInsertAsync | 0.7% | 121 |
| 17 | 3rd-party (no caller) | Npgsql: Npgsql.BackendMessages.RowDescriptionMessage.Load | 0.5% | 78 |
| 18 | 3rd-party<-library | Npgsql: Npgsql.NpgsqlDataSource.OpenConnectionAsync <- Princz.Outbox.Persistence.Npgsql.NpgsqlInboxRepository.BeginProcessingAsync | 0.4% | 75 |
| 19 | 3rd-party<-harness | Npgsql: Npgsql.NpgsqlCommand.TruncateStatementsToOne <- Outbox.EndToEnd.Program.WriteInboxBusinessAsync | 0.4% | 74 |
| 20 | 3rd-party<-harness | Confluent: Confluent.Kafka.Impl.SafeKafkaHandle.GetTopicPartitionOffsetErrorList <- Outbox.EndToEnd.Program+<>c__DisplayClass23_3.RunKafkaAsync.CommitPending | 0.3% | 56 |
| 21 | 3rd-party<-library | Npgsql: Npgsql.Internal.NpgsqlReadBuffer+<Ensure.EnsureLong>d <- Princz.Outbox.Persistence.Npgsql.NpgsqlInboxInsert.TryInsertAsync | 0.3% | 47 |
| 22 | 3rd-party<-library | Npgsql: Npgsql.Internal.NpgsqlReadBuffer+ColumnStream+<ReadAsync.ReadLong>d <- Princz.Outbox.Persistence.Npgsql.NpgsqlOutboxStore.ReadMessagesAsync | 0.2% | 39 |
| 23 | 3rd-party<-library | Npgsql: Npgsql.Internal.NpgsqlReadBuffer+<ReadAsync.ReadAsyncLong>d <- Princz.Outbox.Persistence.Npgsql.NpgsqlOutboxStore.ReadMessagesAsync | 0.2% | 34 |
| 24 | 3rd-party (no caller) | Dekaf: Dekaf.Producer.PooledCompletionSource.TrySetResultAsynchronous | 0.2% | 33 |
| 25 | harness | Outbox.EndToEnd.Program.ProcessKafkaPollAsync | 0.2% | 36 |

#### Top 15 call sites with type

| # | Owner | Call site | Share | B/msg |
|---|---|---|---|---|
| 1 | harness: payload decode (Validate) | MessagePack: MessagePack.Formatters.NullableStringFormatter.Deserialize -> `System.String` | 44.8% | 8,043 |
| 2 | 3rd-party<-harness | Confluent: Confluent.Kafka.Consumer.Consume <- Outbox.EndToEnd.Program+<>c__DisplayClass23_2+<<RunKafkaAsync>b__6>d -> `System.Byte[]` | 22.8% | 4,095 |
| 3 | 3rd-party<-harness | Confluent: Confluent.Kafka.Consumer.Consume <- Outbox.EndToEnd.Program+<>c__DisplayClass23_2+<<RunKafkaAsync>b__6>d -> `System.String` | 2.9% | 521 |
| 4 | harness | Outbox.EndToEnd.Program.WriteInboxBusinessAsync -> `Npgsql.NpgsqlParameter`1[System.Guid]` | 2.3% | 417 |
| 5 | library | Princz.Outbox.InboxProcessor.AttemptAsync -> `StateMachineBox`1[System.Threading.Tasks.VoidTaskResult,Princz.Outbox.InboxProcessor+<AttemptAsync>d__1`1[Outbox.EndToEnd.Program+Observation]]` | 2.2% | 403 |
| 6 | harness | Outbox.EndToEnd.Program+<>c__DisplayClass23_2+<<RunKafkaAsync>b__6>d -> `<>z__ReadOnlyList`1[Outbox.EndToEnd.Program+Observation]` | 2.0% | 352 |
| 7 | 3rd-party<-harness | Npgsql: Npgsql.NpgsqlDataReader.NextResult <- Outbox.EndToEnd.Program.WriteInboxBusinessAsync -> `AsyncStateMachineBox`1[System.Boolean,Npgsql.NpgsqlDataReader+<NextResult>d__52]` | 1.7% | 312 |
| 8 | 3rd-party<-library | Npgsql: Npgsql.Internal.NpgsqlConnector.ReadMessageLong <- Princz.Outbox.Persistence.Npgsql.NpgsqlInboxInsert.TryInsertAsync -> `StateMachineBox`1[Npgsql.IBackendMessage,Npgsql.Internal.NpgsqlConnector+<ReadMessageLong>d__234]` | 1.3% | 233 |
| 9 | library | Princz.Outbox.Persistence.Npgsql.NpgsqlInboxRepository.BeginProcessingAsync -> `StateMachineBox`1[Princz.Outbox.IInboxProcessingSession,Princz.Outbox.Persistence.Npgsql.NpgsqlInboxRepository+<BeginProcessingAsync>d__3]` | 1.3% | 228 |
| 10 | 3rd-party<-harness | Npgsql: Npgsql.NpgsqlCommand.ExecuteReader <- Outbox.EndToEnd.Program.WriteInboxBusinessAsync -> `AsyncStateMachineBox`1[Npgsql.NpgsqlDataReader,Npgsql.NpgsqlCommand+<ExecuteReader>d__122]` | 1.1% | 190 |
| 11 | harness | Outbox.EndToEnd.Program.WriteInboxBusinessAsync -> `Npgsql.NpgsqlParameter`1[System.Int32]` | 0.9% | 158 |
| 12 | 3rd-party<-library | Npgsql: Npgsql.NpgsqlCommand.ExecuteReader <- Princz.Outbox.Persistence.Npgsql.NpgsqlInboxInsert.TryInsertAsync -> `AsyncStateMachineBox`1[Npgsql.NpgsqlDataReader,Npgsql.NpgsqlCommand+<ExecuteReader>d__122]` | 0.9% | 156 |
| 13 | 3rd-party<-harness | Confluent: Confluent.Kafka.Consumer.Consume <- Outbox.EndToEnd.Program+<>c__DisplayClass23_2+<<RunKafkaAsync>b__6>d -> `Confluent.Kafka.Impl.rd_kafka_message` | 0.8% | 149 |
| 14 | harness | Outbox.EndToEnd.Program.WriteInboxBusinessAsync -> `Npgsql.NpgsqlCommand` | 0.8% | 149 |
| 15 | 3rd-party<-library | Npgsql: Npgsql.NpgsqlDataReader.NextResult <- Princz.Outbox.Persistence.Npgsql.NpgsqlInboxInsert.TryInsertAsync -> `AsyncStateMachineBox`1[System.Boolean,Npgsql.NpgsqlDataReader+<NextResult>d__52]` | 0.8% | 145 |

#### Princz.Outbox frames, inclusive (rooted view)

| # | Frame | Share | B/msg |
|---|---|---|---|
| 1 | Princz.Outbox.InboxProcessor.AttemptAsync | 97.2% | 17,440 |
| 2 | Princz.Outbox.Persistence.Npgsql.NpgsqlInboxRepository.BeginProcessingAsync | 16.1% | 2,898 |
| 3 | Princz.Outbox.Persistence.Npgsql.NpgsqlInboxInsert.TryInsertAsync | 14.3% | 2,571 |
| 4 | Princz.Outbox.Persistence.Npgsql.NpgsqlInboxRepository.ExecuteProcessingAsync | 8.0% | 1,432 |
| 5 | Princz.Outbox.InboxProcessor.ProcessAsync | 8.0% | 1,432 |
| 6 | Princz.Outbox.Persistence.Npgsql.NpgsqlInboxRepository+ProcessingSession.CommitAsync | 1.5% | 271 |
| 7 | Princz.Outbox.Persistence.Npgsql.NpgsqlOutboxStore.ReadMessagesAsync | 0.7% | 108 |
| 8 | Princz.Outbox.Persistence.Npgsql.NpgsqlOutboxStore.ReadBatchAsync | 0.3% | 49 |
| 9 | Princz.Outbox.OutboxDispatcher.DispatchAsync | 0.2% | 37 |
| 10 | Princz.Outbox.OutboxPipeline+Drain.RunWaveAsync | 0.2% | 25 |
| 11 | Princz.Outbox.Persistence.Npgsql.NpgsqlOutboxReadBatch.SaveAsync | 0.1% | 19 |
| 12 | Princz.Outbox.Persistence.Npgsql.NpgsqlArrayOutboxUnitOfWork.CommitAsync | 0.1% | 16 |
| 13 | Princz.Outbox.OutboxNotifier.WaitAsync | 0.1% | 16 |
| 14 | Princz.Outbox.OutboxPipeline+Drain.RunAsync | 0.1% | 16 |
| 15 | Princz.Outbox.OutboxBackgroundService.ExecuteAsync | 0.1% | 16 |
| 16 | Princz.Outbox.OutboxPipeline+Drain.RunLaneAsync | 0.1% | 11 |
| 17 | Princz.Outbox.OutboxDispatcher.PublishInWindowAsync | 0.1% | 10 |
| 18 | Princz.Outbox.Persistence.Npgsql.NpgsqlOutboxReadBatch.EndInBackgroundAsync | 0.1% | 10 |
| 19 | Princz.Outbox.Serialization.MessagePack.MessagePackOutboxSerializer.Serialize | 0.1% | 9 |
| 20 | Princz.Outbox.Persistence.Npgsql.NpgsqlArrayOutboxUnitOfWork.AddOutboxMessage | 0.1% | 9 |

