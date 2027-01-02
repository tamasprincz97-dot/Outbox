namespace OptionA;
// As approved: MessageContext stays as it is; its MessageId throws in a group handler.
[InterpolatedStringHandler] public ref struct RecordedSql
{
    internal readonly MessageContext Context; private DefaultInterpolatedStringHandler _text;
    public RecordedSql(int l, int h, MessageContext context) { Context = context; context.EnsureOpen(); _text = new(l, h); }
    public void AppendLiteral(string value) => _text.AppendLiteral(value);
    public void AppendFormatted<T>(T value) => _text.AppendLiteral("$");
    internal string Record() => _text.ToStringAndClear();
}
public sealed class MessageContext                       // the fields of today: batch, pool, id, delivery, open, filtering, services
{
    private readonly Batch _batch; private readonly object? _pool; private Guid _messageId; private Delivery? _delivery; private bool _open = true, _group; private object? _filtering, _services;
    internal MessageContext(Batch batch, Guid? id, Delivery? delivery) { _batch = batch; (_messageId, _group, _delivery, _pool, _filtering, _services) = (id ?? default, id is null, delivery, null, null, null); }
    internal void EnsureOpen() { if (!_open) throw new InvalidOperationException("closed"); }
    internal void Close() => _open = false;
    public Guid MessageId { get { EnsureOpen(); return _group ? throw new InvalidOperationException("A group has several messages.") : _messageId; } }
    public void Execute([InterpolatedStringHandlerArgument("")] ref RecordedSql sql) { EnsureOpen(); _batch.Statements.Add(sql.Record()); }
    public void ExecuteOne([InterpolatedStringHandlerArgument("")] ref RecordedSql sql) { EnsureOpen(); _batch.Statements.Add(sql.Record()); }
    public Guid Publish<T>(T message, OutboxPublishOptions? options = null) where T : notnull { EnsureOpen(); return _batch.Publish(message, _delivery?.CorrelationId); }
    public Guid Send<T>(T message, string queue, OutboxPublishOptions? options = null) where T : notnull => Publish(message, options);
    public Guid Schedule<T>(T message, DateTimeOffset dueAt, OutboxPublishOptions? options = null) where T : notnull => Publish(message, options);
    public void CancelScheduled(Guid id) => EnsureOpen();
    internal Guid PublishFor<T>(T message, Delivery delivery) where T : notnull { EnsureOpen(); return _batch.Publish(message, delivery.CorrelationId); }
}
public interface IHandleGroup<T> { ValueTask HandleAsync(MessageGroup<T> group, MessageContext context, CancellationToken ct); }
internal struct Slot<T> { internal T Message; internal Guid Id; internal Delivery Delivery; internal Exception? Reason; }
public sealed class MessageGroup<T> : IReadOnlyList<GroupMessage<T>>
{
    internal Slot<T>[]? Slots; internal readonly MessageContext Context;
    internal MessageGroup(Slot<T>[] slots, int count, MessageContext context) { (Slots, Count, Context) = (slots, count, context); }
    internal Slot<T>[] Open => Slots ?? throw new InvalidOperationException("closed");
    internal void Close() => Slots = null;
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
    public Guid Publish<TEvent>(TEvent message, OutboxPublishOptions? options = null) where TEvent : notnull => _group.Context.PublishFor(message, _group.Open[_index].Delivery);
    public Guid Send<TEvent>(TEvent message, string queue, OutboxPublishOptions? options = null) where TEvent : notnull => Publish(message, options);
    public Guid Schedule<TEvent>(TEvent message, DateTimeOffset dueAt, OutboxPublishOptions? options = null) where TEvent : notnull => Publish(message, options);
    public void Fail(Exception reason) => _group.Open[_index].Reason ??= reason;
}
public static class Helpers
{
    public static void Audit(this MessageContext context, string what) => context.Execute($"INSERT INTO audit (what) VALUES ({what})");
    public static void AuditMessage(this MessageContext context, string what) => context.Execute($"INSERT INTO audit (message_id, what) VALUES ({context.MessageId}, {what})");
}
public sealed class ShipOrders(Func<string[], CancellationToken, ValueTask<Dictionary<string, int>>> read) : IHandleGroup<OrderPlaced>
{
    public async ValueTask HandleAsync(MessageGroup<OrderPlaced> group, MessageContext context, CancellationToken ct)
    {
        var weights = await read(group.Select(one => one.Message.Sku).Distinct().ToArray(), ct);
        foreach (var one in group)
            if (!weights.ContainsKey(one.Message.Sku)) one.Fail(new UnknownSkuException());
            else one.Publish(new OrderShipped(one.Message.OrderId));
        var ids = group.Select(one => one.MessageId).ToArray();
        var orders = group.Select(one => one.Message.OrderId).ToArray();
        context.Execute($"INSERT INTO shipments (message_id, order_id) SELECT * FROM unnest({ids}, {orders})");
        context.Audit("shipped");               // compiles and works
        try { context.AuditMessage("shipped"); } catch (InvalidOperationException e) { Console.WriteLine("A: helper with MessageId compiles, and throws at run time: " + e.Message); }
    }
}
