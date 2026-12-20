"""Steps 2-3: map every sampled e2e allocation stack to an inventory id, per arm and stage, then normalize once.

usage: python match.py <data dir> [work dir]   reads sites.json (from sites.py) and writes match.json in the work dir, by default this folder
Each rule: (inventory id, stage, Princz frame regex, type regex, first non-BCL site regex). First match wins.
Rules match on the raw rows, so a row keeps its tick weight and tick count whatever happens to it. Every row lands in one bucket:
  matched      caused by the library, or a transport/Npgsql loop without a managed caller, and mapped to an inventory id
  unmatched    the same, without a rule
  not-library  owned by the harness, or BCL-only stacks
The weights of the three buckets add up to the window's total weight, which is asserted per arm. `linked` is False for a
stack without a managed caller. per_message is the only place where a weight becomes bytes per message.
"""
import json, os, re, sys

R = [
    # store read path (dispatch)
    ('ST-06', 'dispatch', r'ReadMessagesAsync', r'ManualResetEventSlim|SocketAsyncContext', ''),
    ('ST-01', 'dispatch', r'ReadMessagesAsync', r'ColumnStream|ReadAsyncLong|ReadWithTimeoutAsync|ReadMessageSequential|NpgsqlDataReader\+<Read>|EnsureLong', ''),
    ('ST-13', 'dispatch', r'', r'StateMachineBox.*(ReadBatchAsync|ReadMessagesAsync|<SaveAsync>|<OpenAsync>|ReadAtLeastAsyncCore|<EndAsync>|<DisposeAsync>)', r'Princz|Stream'),
    ('ST-11', 'dispatch', r'SaveAsync', r'WriteState', ''),
    ('ST-10', 'dispatch', r'OutboxReadBatch.SaveAsync', r'ExecuteNonQuery|ExecuteReader|NextResult|ReadMessageLong|ReadAsyncLong|ReadWithTimeout', ''),
    ('ST-09', 'dispatch', r'', r'EndInBackgroundAsync', ''),
    ('ST-08', 'dispatch', r'EndAsync|EndInBackground', r'Rollback|DisposeAsyncInternal|ExecuteInternalCommand|Object\[\]|System.Int32$|ReadMessageLong', ''),
    ('ST-03', 'dispatch', r'ReadBatchAsync|OpenAsync', r'DisplayClass167', ''),
    ('ST-02', 'dispatch', r'ReadBatchAsync|OpenAsync', r'^Npgsql.NpgsqlConnection$', ''),
    ('ST-04', 'dispatch', r'ReadBatchAsync', r'ExecuteReader', ''),
    ('ST-05', 'dispatch', r'ReadBatchAsync', r'NextResult|ReadMessageLong', ''),
    ('ST-07', 'dispatch', r'', r'NpgsqlOutboxReadBatch$', ''),
    # dispatcher and worker
    ('DB-01', 'dispatch', r'', r'StateMachineBox.*<DispatchAsync>', ''),
    ('DB-02', 'dispatch', r'', r'StateMachineBox.*<PublishInWindowAsync>', ''),
    ('DB-03', 'dispatch', r'', r'StateMachineBox.*<PublishAtAsync>', ''),
    ('DB-04', 'dispatch', r'', r'StateMachineBox.*<PublishBatchAsync>', ''),
    ('DL-03', 'dispatch', r'', r'StateMachineBox.*Drain\+<RunLaneAsync>', ''),
    ('DL-05', 'dispatch', r'', r'StateMachineBox.*(Drain\+<(RunAsync|RunWaveAsync|RunRelayedAsync)>|OutboxBackgroundService)', ''),
    ('DL-01', 'dispatch', r'OutboxNotifier.WaitAsync', r'AsyncOperation|BlockedRead', ''),
    ('DL-18', 'dispatch', r'', r'QueueUserWorkItemCallbackDefaultContext', r'Amqp|Nats|Dekaf|SharedPool'),
    ('DB-05', 'dispatch', r'', r'QueueUserWorkItemCallbackDefaultContext', ''),
    # RabbitMQ classic
    ('RQ-01', 'dispatch', r'ConfirmWaiter.Arm', r'^System.String$', ''),
    ('RQ-03', 'dispatch', r'', r'PublisherConfirmationInfo', ''),
    ('RQ-04', 'dispatch', r'', r'BasicAckEventArgs', ''),
    ('RQ-07', 'dispatch', r'RabbitMq', r'StateMachineBox', ''),
    ('RQ-08', 'dispatch', r'', r'', r'BasicPublishCoreAsync|BoundedChannel'),
    ('RQ-16', 'dispatch', r'', r'Byte\[\]', r'SerializeToFrames|RentedMemory'),
    # Kafka (Confluent)
    ('KF-03', 'dispatch', r'', r'Byte\[\]', r'marshalHeaders'),
    ('KF-04', 'dispatch', r'', r'TypedDeliveryHandlerShim', ''),
    ('KF-05', 'dispatch', r'', r'rd_kafka_message', ''),
    ('KF-02', 'dispatch', r'', r'DeliveryReport|Confluent.Kafka.Error$|Confluent.Kafka.Message|TopicPartitionOffset|Confluent.Kafka.Headers', ''),
    ('KF-01', 'dispatch', r'KafkaMessageScratch', r'Byte\[\]', ''),
    # Dekaf
    ('KF-08', 'dispatch', r'Dekaf', r'FlushAtCheckpoint|WaitForFlushCheckpoint', ''),
    ('KF-R02', 'dispatch', r'Dekaf', r'StateMachineBox', ''),
    # AMQP 1.0
    ('AM-01', 'dispatch', r'', r'CancellationPromise.*PublishResult', ''),
    ('AM-02', 'dispatch', r'Amqp10', r'CompletionActionInvoker', ''),
    ('AM-03', 'dispatch', r'', r'Amqp.Framing.Properties$', ''),
    ('AM-04', 'dispatch', r'Amqp10Messages', r'^System.String$', ''),
    ('AM-06', 'dispatch', r'Amqp10Messages', r'System.Guid$', ''),
    ('AM-07', 'dispatch', r'', r'^Amqp.Message$', ''),
    ('AM-09', 'dispatch', r'Amqp10Messages.Body', r'Amqp.Framing.Data|Amqp.ByteBuffer', ''),
    ('AM-14', 'dispatch', r'', r'RabbitMQ.AMQP.Client.Impl.AmqpMessage$', ''),
    ('AM-15', 'dispatch', r'', r'DisplayClass|Action`|Func`', r'AmqpPublisher'),
    ('AM-16', 'dispatch', r'', r'TaskCompletionSource.*PublishResult|Task`1\[RabbitMQ.AMQP', ''),
    ('AM-17', 'dispatch', r'', r'PublishOutcome|PublishResult$', ''),
    ('AM-20', 'dispatch', r'', r'Byte\[\]|Amqp.ByteBuffer', r'Session.WriteDelivery'),
    ('AM-21', 'dispatch', r'', r'System.UInt16$|System.Int32$', r'Session.WriteDelivery|SendCommand'),
    ('AM-23', 'dispatch', r'', r'', r'IAsyncTransport.SendAsync|TransportWriter'),
    ('AM-15', 'dispatch', r'', r'OutcomeCallback', ''),
    # The content-type symbol is sampled under Properties.WriteField, where WriteSymbol is inlined; all these arrays are 40 B.
    ('AM-22', 'dispatch', r'', r'Byte\[\]', r'WriteSymbol|Properties.WriteField'),
    ('AM-21', 'dispatch', r'', r'System.UInt16$|System.Int32$', r'Amqp.Connection.SendCommand'),
    ('AM-20', 'dispatch', r'', r'Amqp.Framing.Transfer|WrappedByteBuffer', ''),
    ('AM-19', 'dispatch', r'', r'Amqp.Delivery$', ''),
    ('AM-18', 'dispatch', r'', r'Byte\[\]|Amqp.ByteBuffer', r'Amqp\.Message\.Encode|AmqpBitConverter|Amqp.ByteBuffer|Amqp.Types.Encoder|Amqp.Framing|Amqp\.Message|SenderLink|AmqpPublisher'),
    ('AM-24', 'dispatch', r'', r'', r'Amqp.AsyncPump|Amqp.Session.OnDispose|Amqp.Framing.Disposition|Amqp.Link'),
    ('AM-23', 'dispatch', r'', r'', r'TransportWriter'),
    # NATS JetStream
    ('TO-13', 'dispatch', r'', r'', r'CreateReplyTask|ReplyTask..ctor'),
    ('TO-17', 'dispatch', r'', r'TaskNode|ValueTaskSourceAsTask', r'CommandWriter'),
    ('TO-11', 'dispatch', r'', r'RequestAsync', ''),
    ('TO-12', 'dispatch', r'', r'GetResultAsync', ''),
    ('TO-13', 'dispatch', r'', r'ReplyTask|TaskCompletionSource', r'CreateReplyTask|ReplyTask'),
    ('TO-17', 'dispatch', r'', r'PublishStateMachineAsync|SemaphoreSlim', ''),
    ('TO-01', 'dispatch', r'FillHeaders', r'^System.String$', ''),
    ('TO-14', 'dispatch', r'', r'CancellationPromise|TimerQueueTimer', r'Nats|ReplyTask|WaitAsync'),
    ('TO-10', 'dispatch', r'NatsPubAckReader', r'', ''),
    ('TO-16', 'dispatch', r'', r'^System.String$', r'ParseMessage|NatsReadProtocol'),
    ('M-03', '', r'', r'Exception|StackFrameIterator|StackTrace', r'NATS|Nats'),
    # write path
    ('WN-07', 'write', r'', r'WriteState', ''),
    ('WN-04', 'write', r'', r'^Npgsql.NpgsqlConnection$', ''),
    ('WN-01', 'write', r'NpgsqlArrayOutboxUnitOfWork|NpgsqlOutboxUnitOfWork|CreateUnitOfWork', r'Npgsql|DisplayClass167', ''),
    ('WN-R01', 'write', r'', r'StateMachineBox.*(CommitAsync|CreateUnitOfWork)', ''),
    ('WN-16', 'write', r'', r'Byte\[\]', r'PoolingArrayBufferWriter'),
    # inbox
    # The EF Core inbox first: its frames would also satisfy the Npgsql inbox rules below. IN-33 is the whole commit group.
    ('IN-33', 'inbox', r'EFCoreInbox.*ProcessingSession.CommitAsync', r'', ''),
    ('IN-16', 'inbox', r'EFCoreInbox', r'^ProcessingSession', ''),
    ('IN-37', 'inbox', r'EFCoreInbox', r'^Princz.*EFCoreInboxRepository`1', ''),
    ('IN-29', 'inbox', r'EFCoreInbox', r'ExecutionStrategy$', ''),
    ('IN-32', 'inbox', r'EFCoreInbox', r'DatabaseFacade$', ''),
    ('IN-32', 'inbox', r'EFCoreInbox.*BeginProcessingAsync', r'', r'EntityFrameworkCore|Npgsql:'),
    ('IN-18', 'inbox', r'EFCoreInbox', r'StateMachineBox.*Princz', ''),
    ('IN-38', 'inbox', r'EFCoreInbox', r'', ''),
    ('IN-20', 'inbox', r'TryInsertAsync', r'ExecuteReader|NextResult|ReadMessageLong|EnsureLong|ReadAsyncLong|ReadWithTimeout|ExecuteNonQuery', ''),
    ('IN-19', 'inbox', r'BeginProcessingAsync', r'^Npgsql.NpgsqlConnection$', ''),
    ('M-01', 'inbox', r'BeginProcessingAsync', r'DisplayClass167', ''),
    ('IN-45', 'inbox', r'BeginProcessingAsync', r'ManualResetValueTaskSource|AsyncOperation|<Open|OpenAsync|PoolingAsyncValueTaskMethodBuilder.*NpgsqlConnection', ''),
    ('IN-21', 'inbox', r'CommitAsync', r'Commit|ExecuteInternalCommand|ReadMessageLong', ''),
    ('IN-22', 'inbox', r'EndDuplicate|Rollback', r'Rollback|ExecuteInternalCommand', ''),
    ('IN-17', 'inbox', r'', r'EndDuplicateAsync', ''),
    ('IN-15', 'inbox', r'', r'NpgsqlInboxRepository\+ProcessingSession$|^ProcessingSession$', ''),
    ('IN-18', 'inbox', r'', r'StateMachineBox.*(AttemptAsync|BeginProcessingAsync|TryInsertAsync|ProcessAsync|ExecuteProcessingAsync|<CommitAsync>|<DisposeAsync>)', r'Princz'),
    ('M-02', 'inbox', r'TryInsertAsync', r'^System.String$', r'RowDescription'),
    ('IN-25', 'inbox', r'TryInsertAsync', r'CallbackNode|Registrations', ''),
    ('IN-R02', 'inbox', r'', r'Enumerator', r'NpgsqlPreparation'),
]
CR = [(i, p, re.compile(l), re.compile(t), re.compile(s)) for i, p, l, t, s in R]
LINKED = ('library', '3rd-party<-library')
NO_CALLER = '3rd-party (no caller)'


def match(row):
    """The inventory id of one row from sites.json, or None."""
    for i, stage, library, typ, site in CR:
        if (not stage or stage == row['stage']) and library.search(row['library']) and typ.search(row['type']) and site.search(row['site']):
            return i
    return None


def per_message(window, stage, weight):
    """Counter-scaled bytes per message of the stage. None for an invalid window and for a stage without a message count."""
    count = window['counts'].get(stage)
    if window['status'] == 'invalid' or not count:
        return None
    return window['counter'] * weight / window['weight'] / count


def ledger(window, rows):
    out = []
    for row in rows:
        linked = row['owner'] in LINKED
        i = match(row) if linked or row['owner'] == NO_CALLER else None
        bucket = 'matched' if i else 'unmatched' if linked or row['owner'] == NO_CALLER else 'not-library'
        out.append(dict(row, bucket=bucket, id=i, linked=linked, bytesPerMessage=per_message(window, row['stage'], row['weight'])))
    buckets = {b: sum(r['weight'] for r in out if r['bucket'] == b) for b in ('matched', 'unmatched', 'not-library')}
    if sum(buckets.values()) != window['weight']:
        raise ValueError(f"{buckets} does not add up to the window's weight {window['weight']}")
    return dict(window=window, buckets=buckets, rows=out)


if __name__ == '__main__':
    W = sys.argv[2] if len(sys.argv) > 2 else os.path.dirname(os.path.abspath(__file__))
    res = {arm: ledger(a['window'], a['rows']) for arm, a in json.load(open(os.path.join(W, 'sites.json'))).items()}
    json.dump(res, open(os.path.join(W, 'match.json'), 'w'), indent=0)
    for arm, r in res.items():
        print(f"{arm} ({r['window']['status']}) weight {r['window']['weight']:,} =", ' + '.join(f'{v:,} {b}' for b, v in r['buckets'].items()))
        for x in r['rows']:
            if x['bucket'] == 'unmatched' and x['linked']:
                print('   unmatched', x['stage'], x['ticks'], x['site'], '|', x['type'])
