namespace OptionB;
// Group operations on the group. The members move from MessageContext to a base that both have; only MessageId stays on MessageContext.
[InterpolatedStringHandler] public ref struct RecordedSql
{
    private DefaultInterpolatedStringHandler _text;
    public RecordedSql(int l, int h, RecordingContext context) { context.EnsureOpen(); _text = new(l, h); }
    public void AppendLiteral(string value) => _text.AppendLiteral(value);
    public void AppendFormatted<T>(T value) => _text.AppendLiteral("$");
    internal string Record() => _text.ToStringAndClear();
}
public abstract class RecordingContext
{
    private readonly Batch _batch; private bool _open = true;
    private protected RecordingContext(Batch batch) => _batch = batch;
    private protected virtual Delivery? Cause => null;
    internal void EnsureOpen() { if (!_open) throw new InvalidOperationException("closed"); }
    internal virtual void Close() => _open = false;
    public void Execute([InterpolatedStringHandlerArgument("")] ref RecordedSql sql) { EnsureOpen(); _batch.Statements.Add(sql.Record()); }
    public void ExecuteOne([InterpolatedStringHandlerArgument("")] ref RecordedSql sql) { EnsureOpen(); _batch.Statements.Add(sql.Record()); }
    public Guid Publish<T>(T message, OutboxPublishOptions? options = null) where T : notnull => PublishFor(message, Cause);
    public Guid Send<T>(T message, string queue, OutboxPublishOptions? options = null) where T : notnull => Publish(message, options);
    public Guid Schedule<T>(T message, DateTimeOffset dueAt, OutboxPublishOptions? options = null) where T : notnull => Publish(message, options);
    public void CancelScheduled(Guid id) => EnsureOpen();
    internal Guid PublishFor<T>(T message, Delivery? delivery) where T : notnull { EnsureOpen(); return _batch.Publish(message, delivery?.CorrelationId); }
}
public sealed class MessageContext : RecordingContext
{
    private readonly Delivery _delivery; private readonly Guid _id;
    internal MessageContext(Batch batch, Delivery delivery) : base(batch) => (_delivery, _id) = (delivery, delivery.MessageId);
    private protected override Delivery? Cause => _delivery;
    public Guid MessageId { get { EnsureOpen(); return _id; } }
}
public interface IHandleGroup<T> { ValueTask HandleAsync(MessageGroup<T> group, CancellationToken ct); }
internal struct Slot<T> { internal T Message; internal Guid Id; internal Delivery Delivery; internal Exception? Reason; }
public sealed class MessageGroup<T> : RecordingContext, IReadOnlyList<GroupMessage<T>>
{
    internal Slot<T>[]? Slots;
    internal MessageGroup(Slot<T>[] slots, int count, Batch batch) : base(batch) => (Slots, Count) = (slots, count);
    internal Slot<T>[] Open => Slots ?? throw new InvalidOperationException("closed");
    internal override void Close() { base.Close(); Slots = null; }
    public int Count { get; }
    public GroupMessage<T> this[int index] { get { ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((uint)index, (uint)Count); return new(this, index); } }
    public Enumerator GetEnumerator() => new(this);
    IEnumerator<GroupMessage<T>> IEnumerable<GroupMessage<T>>.GetEnumerator() => GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    public struct Enumerator(MessageGroup<T> group) : IEnumerator<GroupMessage<T>>
    {
        private int _index = -1;
        public bool MoveNext() => ++_index < group.Count;
        public readonly GroupMessage<T> Current => group[_index];
        readonly object IEnumerator.Current => Current; public void Reset() => _index = -1; public readonly void Dispose() { }
    }
}
public readonly struct GroupMessage<T>
{
    private readonly MessageGroup<T> _group; private readonly int _index;
    internal GroupMessage(MessageGroup<T> group, int index) => (_group, _index) = (group, index);
    public T Message => _group.Open[_index].Message;
    public Guid MessageId => _group.Open[_index].Id;
    public Guid Publish<TEvent>(TEvent message, OutboxPublishOptions? options = null) where TEvent : notnull => _group.PublishFor(message, _group.Open[_index].Delivery);
    public Guid Send<TEvent>(TEvent message, string queue, OutboxPublishOptions? options = null) where TEvent : notnull => Publish(message, options);
    public Guid Schedule<TEvent>(TEvent message, DateTimeOffset dueAt, OutboxPublishOptions? options = null) where TEvent : notnull => Publish(message, options);
    public void Fail(Exception reason) => _group.Open[_index].Reason ??= reason;
}
public static class Helpers
{
    public static void Audit(this RecordingContext context, string what) => context.Execute($"INSERT INTO audit (what) VALUES ({what})");
    public static void AuditMessage(this MessageContext context, string what) => context.Execute($"INSERT INTO audit (message_id, what) VALUES ({context.MessageId}, {what})");
}
public sealed class ShipOrders(Func<string[], CancellationToken, ValueTask<Dictionary<string, int>>> read) : IHandleGroup<OrderPlaced>
{
    public async ValueTask HandleAsync(MessageGroup<OrderPlaced> group, CancellationToken ct)
    {
        var weights = await read(group.Select(one => one.Message.Sku).Distinct().ToArray(), ct);
        foreach (var one in group)
            if (!weights.ContainsKey(one.Message.Sku)) one.Fail(new UnknownSkuException());
            else one.Publish(new OrderShipped(one.Message.OrderId));
        var ids = group.Select(one => one.MessageId).ToArray();
        var orders = group.Select(one => one.Message.OrderId).ToArray();
        group.Execute($"INSERT INTO shipments (message_id, order_id) SELECT * FROM unnest({ids}, {orders})");
        group.Audit("shipped");
#if HELPER_ERROR
        group.AuditMessage("shipped");          // must not compile
#endif
    }
}
