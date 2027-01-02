using System.Text.Json;
using System.Text.Json.Serialization;
using Npgsql;
using Princz.Messaging;
using Princz.Outbox.Persistence.Npgsql;
using Princz.Outbox.Test.TestUtils;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

// THROWAWAY: what a call that the handler did not await records, with IHandle<T> of today.
public sealed partial class GroupProcessorTests
{
    /// <summary>An event whose serialization can block in the middle.</summary>
    public sealed record SlowEvent(Guid Message, int Number)
    {
        [JsonIgnore] public Action? Inside { get; init; }
        public string Text { get { Inside?.Invoke(); return new string((char)('a' + Number), 24); } }
    }

    private const int SlowTypeId = 9877;

    private static T Wait<T>(ManualResetEventSlim entered, ManualResetEventSlim gate, T value)
    {
        entered.Set();
        if (!gate.Wait(TimeSpan.FromSeconds(30))) throw new TimeoutException("gate");
        return value;
    }

    private async Task DumpAsync(string title, List<Delivery> group)
    {
        string Name(string id) => group.FindIndex(d => d.MessageId.ToString() == id) is var i and >= 0 ? "message " + (char)('A' + i) : id.Length == 0 ? "none" : id;
        output.WriteLine($"== {title}");
        for (var i = 0; i < group.Count; i++) output.WriteLine($"  message {(char)('A' + i)}: {group[i].Settlement}, duplicate {group[i].Duplicate}");
        foreach (var row in await RowsAsync("SELECT message_id::text FROM group_effects WHERE message_id = ANY($1) ORDER BY number", group)) output.WriteLine("  row of    " + Name(row));
        foreach (var row in await RowsAsync(TestSchema.In($"SELECT message_id::text FROM outbox.inbox_messages WHERE consumer_id = {ConsumerId} AND message_id = ANY($1)"), group)) output.WriteLine("  marker of " + Name(row));
        foreach (var row in await RowsAsync($"""
            SELECT coalesce(correlation_id::text, '') || '|' || type_id || '|' || encode(content, 'escape') FROM {TestLayout.Tables.FirstInsert}
            WHERE correlation_id = ANY($1) ORDER BY id
            """, group))
        {
            var parts = row.Split('|', 3);
            var content = parts[2];
            for (var i = 0; i < group.Count; i++) content = content.Replace(group[i].MessageId.ToString(), $"<{(char)('A' + i)}>");
            string json;
            try { JsonDocument.Parse(parts[2]); json = "valid JSON"; } catch (JsonException) { json = "NOT JSON"; }
            output.WriteLine($"  event: correlation = {Name(parts[0])}, type {parts[1]}, {json}, content {content}");
        }
    }

    // A is given up (WaitAsync), its statement waits in a value; B runs; A is delivered again.
    [Theory]
    [InlineData("execute")]
    [InlineData("publish")]
    public async Task Late_CallOfAFailedMessage(string what)
    {
        await using var source = Source();
        using var entered = new ManualResetEventSlim();
        using var gate = new ManualResetEventSlim();
        Task? late = null;
        Exception? lateError = null;
        var runsOfA = 0;
        using var processor = Processor(source, async (work, context, ct) =>
        {
            if (work.Number == 1)
            {
                gate.Set();
                await late!.ContinueWith(t => lateError = t.Exception?.InnerException, TaskScheduler.Default);
                Record(work, context);
                return;
            }
            if (++runsOfA > 1) { Record(work, context); return; }
            var id = context.MessageId;
            late = Task.Run(() =>
            {
                if (what == "execute") context.Execute($"INSERT INTO group_effects VALUES ({id}, {work.Number}, {Wait(entered, gate, "late")})");
                else { Wait(entered, gate, 0); context.Publish(new WorkDone(id, work.Number)); }
            }, CancellationToken.None);
            entered.Wait(ct);
            await late.WaitAsync(TimeSpan.FromMilliseconds(20), ct);
        });
        var group = Group(2);
        foreach (var delivery in group) delivery.CorrelationId = delivery.MessageId;
        await processor.ProcessAsync(group, default);
        output.WriteLine($"late call threw: {lateError?.Message ?? "nothing"}");
        await DumpAsync($"{what}: first delivery, A gave up", group);
        await processor.ProcessAsync(group[..1], default);
        await DumpAsync($"{what}: A delivered again", group);
    }

    // A returns without an error and does not await; B then fails: what belongs to A is dropped with B.
    [Fact]
    public async Task Late_CallOfAMessageThatSucceeded_IsLostWithTheNext()
    {
        await using var source = Source();
        using var entered = new ManualResetEventSlim();
        using var gate = new ManualResetEventSlim();
        Task? late = null;
        using var processor = Processor(source, async (work, context, ct) =>
        {
            if (work.Number == 1)
            {
                gate.Set();
                await late!;
                throw new InvalidOperationException("B is bad");
            }
            var id = context.MessageId;
            late = Task.Run(() => context.Execute($"INSERT INTO group_effects VALUES ({id}, {work.Number}, {Wait(entered, gate, "late")})"), CancellationToken.None);
            entered.Wait(ct);
        });
        var group = Group(2);
        foreach (var delivery in group) delivery.CorrelationId = delivery.MessageId;
        await processor.ProcessAsync(group, default);
        await DumpAsync("A returned, B failed", group);
    }

    // The context is closed when the value is there: between two groups.
    [Fact]
    public async Task Late_ExecuteWhileTheContextIsClosed_GoesWithTheNextGroup()
    {
        await using var source = Source();
        using var entered = new ManualResetEventSlim();
        using var gate = new ManualResetEventSlim();
        Task? late = null;
        using var processor = Processor(source, (work, context, ct) =>
        {
            if (work.Number == 1) { Record(work, context); return ValueTask.CompletedTask; }
            var id = context.MessageId;
            late = Task.Run(() => context.Execute($"INSERT INTO group_effects VALUES ({id}, {work.Number}, {Wait(entered, gate, "late")})"), CancellationToken.None);
            entered.Wait(ct);
            return ValueTask.CompletedTask;
        });
        var group = Group(2);
        foreach (var delivery in group) delivery.CorrelationId = delivery.MessageId;
        await processor.ProcessAsync(group[..1], default);
        gate.Set();
        var error = await Record2Async(late!);
        output.WriteLine($"late call threw: {error?.Message ?? "nothing"}");
        await processor.ProcessAsync(group[1..], default);
        await DumpAsync("Closed at the append", group);
    }

    private static async Task<Exception?> Record2Async(Task task)
    {
        try { await task; return null; }
        catch (Exception e) { return e; }
    }

    // The publish of A passed the check and is serializing when A ends; B publishes meanwhile.
    [Fact]
    public async Task Late_PublishInsideItsSerialization_AndTheEventOfTheNext()
    {
        MessageTypeHelper.Add(SlowTypeId, typeof(SlowEvent));
        await using var source = Source();
        using var entered = new ManualResetEventSlim();
        using var gate = new ManualResetEventSlim();
        Task? late = null;
        Exception? lateError = null;
        using var processor = Processor(source, async (work, context, ct) =>
        {
            if (work.Number == 1)
            {
                context.Publish(new SlowEvent(context.MessageId, 1));
                gate.Set();
                lateError = await Record2Async(late!);
                return;
            }
            var id = context.MessageId;
            late = Task.Run(() => context.Publish(new SlowEvent(id, 0) { Inside = () => Wait(entered, gate, 0) }), CancellationToken.None);
            entered.Wait(ct);
            await late.WaitAsync(TimeSpan.FromMilliseconds(20), ct);
        });
        var group = Group(2);
        foreach (var delivery in group) delivery.CorrelationId = delivery.MessageId;
        await processor.ProcessAsync(group, default);
        output.WriteLine($"late call threw: {lateError?.ToString() ?? "nothing"}");
        await DumpAsync("Publish in flight", group);
    }

    // Overlapping calls inside one handler, which the remarks forbid.
    [Theory]
    [InlineData("publish")]
    [InlineData("execute")]
    public async Task Late_TwoThreadsInOneHandler(string what)
    {
        MessageTypeHelper.Add(SlowTypeId, typeof(SlowEvent));
        await using var source = Source();
        const int Each = 200, Rounds = 40;
        var published = new (Guid Id, int Number)[2 * Each];
        using var processor = Processor(source, async (work, context, ct) =>
        {
            var id = context.MessageId;
            using var barrier = new Barrier(2);
            await Task.WhenAll(Enumerable.Range(0, 2).Select(t => Task.Run(() =>
            {
                barrier.SignalAndWait();
                for (var i = 0; i < Each; i++)
                {
                    var n = (t * Each) + i;
                    if (what == "publish") published[n] = (context.Publish(new WorkDone(id, n)), n);
                    else context.Execute($"INSERT INTO group_effects VALUES ({id}, {n}, 'x')");
                }
            }, CancellationToken.None)));
        }, count: false);
        var (committed, silent, lost, wrong) = (0, 0, 0, 0);
        var errors = new Dictionary<string, int>();
        for (var round = 0; round < Rounds; round++)
        {
            var group = Group(1);
            await processor.ProcessAsync(group, default);
            if (group[0].Settlement != Settlement.Acknowledge)
            {
                errors[group[0].Settlement.ToString()] = errors.GetValueOrDefault(group[0].Settlement.ToString()) + 1;
                continue;
            }
            committed++;
            var (lostNow, wrongNow) = (0, 0);
            if (what == "publish")
            {
                var rows = await RowsAsync($"SELECT id::text || '|' || encode(content, 'escape') FROM {TestLayout.Tables.FirstInsert} WHERE id = ANY($1)",
                    [.. published.Select(p => new Delivery { MessageId = p.Id })]);
                var stored = rows.Select(r => r.Split('|', 2)).ToDictionary(r => r[0], r => r[1]);
                foreach (var (eventId, n) in published)
                {
                    if (!stored.TryGetValue(eventId.ToString(), out var content)) lostNow++;
                    else if (content != JsonSerializer.Serialize(new WorkDone(group[0].MessageId, n))) wrongNow++;
                }
            }
            else
            {
                lostNow = (2 * Each) - (await RowsAsync("SELECT DISTINCT number::text FROM group_effects WHERE message_id = ANY($1)", group)).Count;
            }
            if (lostNow + wrongNow > 0) silent++;
            (lost, wrong) = (lost + lostNow, wrong + wrongNow);
        }
        output.WriteLine($"{what}: {Rounds} handlers with 2 x {Each} calls; not committed: {string.Join(", ", errors.Select(e => $"{e.Key} {e.Value}"))}; committed {committed}, of these {silent} damaged without an error: {lost} effects lost, {wrong} events with a wrong content");
    }
}
