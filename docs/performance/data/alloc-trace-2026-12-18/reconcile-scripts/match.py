"""Step 2-3: map every sampled e2e allocation stack to inventory ids, per arm and path.

usage: python match.py <data dir>   reads sites.json (from sites.py), writes match.json
Each rule: (inventory id or NEW:<key>, path, Princz frame regex, type regex, first non-BCL site regex). First match wins.
Rows owned by the harness or by BCL-only stacks are skipped; '3rd-party (no caller)' rows are matched too (transport and
Npgsql I/O loops that the library's sends cause) but kept in a separate bucket.
"""
import collections, json, re, sys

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
    ('NEW:store-open-box', 'dispatch', r'OpenAsync|ReadBatchAsync', r'ManualResetValueTaskSource|OpenConnectionAsync|<Open>|PoolingAsyncValueTaskMethodBuilder.*NpgsqlConnection', ''),
    # dispatcher and worker
    ('DB-01', 'dispatch', r'', r'StateMachineBox.*<DispatchAsync>', ''),
    ('DB-02', 'dispatch', r'', r'StateMachineBox.*<PublishInWindowAsync>', ''),
    ('DB-03', 'dispatch', r'', r'StateMachineBox.*<PublishAtAsync>', ''),
    ('DB-04', 'dispatch', r'', r'StateMachineBox.*<PublishBatchAsync>', ''),
    ('NEW:pipeline-box', 'dispatch', r'', r'StateMachineBox.*(Drain|RunLaneAsync|RunWaveAsync|<RunAsync>|OutboxPipeline)', ''),
    ('DL-05', 'dispatch', r'', r'StateMachineBox.*OutboxBackgroundService', ''),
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
    ('AM-22', 'dispatch', r'', r'Byte\[\]', r'WriteSymbol'),
    ('AM-21', 'dispatch', r'', r'System.UInt16$|System.Int32$', r'Amqp.Connection.SendCommand'),
    ('AM-20', 'dispatch', r'', r'Amqp.Framing.Transfer|WrappedByteBuffer', ''),
    ('AM-19', 'dispatch', r'', r'Amqp.Delivery$', ''),
    ('AM-18', 'dispatch', r'', r'Byte\[\]|Amqp.ByteBuffer', r'Amqp\.Message\.Encode|AmqpBitConverter|Amqp.ByteBuffer|Amqp.Types.Encoder|Amqp.Framing|Properties.WriteField|Amqp\.Message|SenderLink|AmqpPublisher'),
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
    ('NEW:nats-exceptions', '', r'', r'Exception|StackFrameIterator|StackTrace', r'NATS|Nats'),
    ('NEW:nats-headers', 'dispatch', r'Nats', r'NatsHeaders|Dictionary|Entry\[\]|StringValues|String\[\]', ''),
    # write path
    ('WN-07', 'write', r'', r'WriteState', ''),
    ('WN-04', 'write', r'', r'^Npgsql.NpgsqlConnection$', ''),
    ('WN-01', 'write', r'NpgsqlArrayOutboxUnitOfWork|NpgsqlOutboxUnitOfWork|CreateUnitOfWork', r'Npgsql|DisplayClass167', ''),
    ('WN-R01', 'write', r'', r'StateMachineBox.*(CommitAsync|CreateUnitOfWork)', ''),
    ('NEW:dotnext-resize', 'write', r'Serializ', r'Byte\[\]', r'PoolingArrayBufferWriter'),
    ('NEW:serializer-write', 'write', r'Serializ', r'', ''),
    # inbox
    ('IN-33', 'inbox', r'EFCoreInbox.*ProcessingSession.CommitAsync|ProcessingSession.CommitAsync\[System.__Canon\]', r'', r'EntityFrameworkCore|SqlQueryParser|Npgsql|dynamicClass'),
    ('IN-20', 'inbox', r'TryInsertAsync', r'ExecuteReader|NextResult|ReadMessageLong|EnsureLong|ReadAsyncLong|ReadWithTimeout|ExecuteNonQuery', ''),
    ('IN-19', 'inbox', r'BeginProcessingAsync', r'^Npgsql.NpgsqlConnection$', ''),
    ('NEW:inbox-begintx-closure', 'inbox', r'BeginProcessingAsync', r'DisplayClass167', ''),
    ('IN-45', 'inbox', r'BeginProcessingAsync', r'ManualResetValueTaskSource|AsyncOperation|<Open|OpenAsync|PoolingAsyncValueTaskMethodBuilder.*NpgsqlConnection', ''),
    ('IN-21', 'inbox', r'CommitAsync', r'Commit|ExecuteInternalCommand|ReadMessageLong', ''),
    ('IN-22', 'inbox', r'EndDuplicate|Rollback', r'Rollback|ExecuteInternalCommand', ''),
    ('IN-17', 'inbox', r'', r'EndDuplicateAsync', ''),
    ('IN-15', 'inbox', r'', r'NpgsqlInboxRepository\+ProcessingSession$|^ProcessingSession$', ''),
    ('IN-18', 'inbox', r'', r'StateMachineBox.*(AttemptAsync|BeginProcessingAsync|TryInsertAsync|ProcessAsync|ExecuteProcessingAsync|<CommitAsync>|<DisposeAsync>)', r'Princz'),
    ('IN-25', 'inbox', r'TryInsertAsync', r'CallbackNode|Registrations', ''),
    ('IN-R02', 'inbox', r'', r'Enumerator', r'NpgsqlPreparation'),
    ('IN-R01', 'inbox', r'EFCore|Ef', r'', ''),
    ('IN-34', 'inbox', r'EFCoreInbox.*Commit', r'', ''),
]
CR = [(i, p, re.compile(l), re.compile(t), re.compile(s)) for i, p, l, t, s in R]

D = sys.argv[1]
sites = json.load(open('sites.json'))
res = {}
for arm, rows in sites.items():
    acc = collections.defaultdict(lambda: collections.Counter())
    unmatched = collections.Counter()
    for pth, own, site, lib, typ, bpm in rows:
        if own not in ('library', '3rd-party<-library', '3rd-party (no caller)'):
            continue
        if re.search(r'EFCoreInbox|ProcessingSession.CommitAsync\[System.__Canon\]', lib):
            pth = 'inbox'  # the EF inbox commit runs SaveChanges, which the path regex reads as the write path
        bucket = 'lib' if own != '3rd-party (no caller)' else 'nocaller'
        hit = None
        for i, p, l, t, s in CR:
            if p and p != pth:
                continue
            if l.pattern and not l.search(lib):
                continue
            if t.pattern and not t.search(typ):
                continue
            if s.pattern and not s.search(site):
                continue
            hit = i
            break
        if hit is None:
            if bucket == 'lib':
                unmatched[(pth, site, lib, typ)] += bpm
            else:
                acc[(pth, 'nocaller')]['UNMATCHED'] += bpm
            continue
        acc[(pth, bucket)][hit] += bpm
    res[arm] = {'matched': {f'{k[0]}|{k[1]}': dict(v) for k, v in acc.items()},
                'unmatched_lib': [[*k, round(v, 1)] for k, v in unmatched.most_common()]}
json.dump(res, open('match.json', 'w'), indent=1)
for arm, r in res.items():
    tot = {k: round(sum(v.values())) for k, v in r['matched'].items()}
    um = collections.Counter()
    for x in r['unmatched_lib']:
        um[x[0]] += x[-1]
    print(arm, 'matched', tot, 'unmatched lib', {k: round(v) for k, v in um.items()})
