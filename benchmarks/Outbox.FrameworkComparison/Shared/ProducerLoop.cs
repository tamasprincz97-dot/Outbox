using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Threading.Channels;

namespace Outbox.FrameworkComparison;

/// <summary>
/// An open load: event n is due at start + n / rate whether or not the ones before it are finished, so the time an event waits
/// for a free worker counts. An event that finds the queue full is dropped, and the run then fails.
/// The ledger has a line before and after each transaction, so a killed producer leaves a "b" without an end: unknown.
/// <code>
///   b sequence orderId fingerprint headers      before the transaction
///   c sequence due committed                    the commit was confirmed (times of Stopwatch)
///   r sequence                                  rolled back after the event was added and saved
///   e sequence                                  an error; whether it committed is unknown
///   d sequence                                  dropped, never started
/// </code>
/// </summary>
public sealed class ProducerLoop(RoleSettings settings, ProducerLoop.WriteAsync write)
{
    /// <summary>One business transaction with its event. Calls <paramref name="committed"/> right after the commit was confirmed.</summary>
    public delegate Task WriteAsync(OrderPlaced message, Dictionary<string, object> headers, bool rollback, Action committed);

    private readonly StreamWriter _ledger = new(settings.OutputFile) { AutoFlush = settings.Flush };

    public async Task RunAsync(CancellationToken stop)
    {
        var queue = Channel.CreateBounded<(long Sequence, long Due)>(settings.Queue);
        var workers = Enumerable.Range(0, settings.Workers).Select(_ => Task.Run(() => WorkAsync(queue.Reader))).ToArray();
        var start = Stopwatch.GetTimestamp();
        for (var n = 0; n < settings.Warmup + settings.Count && !stop.IsCancellationRequested; n++)
        {
            var due = start + (long)(n * Stopwatch.Frequency / settings.Rate);
            // A delay ends up to a millisecond or two late. That is part of the wait before the commit, for every arm alike.
            while (Stopwatch.GetElapsedTime(Stopwatch.GetTimestamp(), due) is { Ticks: > 0 } wait)
                await Task.Delay((int)Math.Ceiling(wait.TotalMilliseconds));
            if (n == settings.Warmup) Console.WriteLine("measuring");
            if (!queue.Writer.TryWrite((settings.FirstSequence + n, due))) Line($"d {settings.FirstSequence + n}");
        }
        queue.Writer.Complete();
        await Task.WhenAll(workers);
        await _ledger.DisposeAsync();
        Console.WriteLine("done");
    }

    private async Task WorkAsync(ChannelReader<(long Sequence, long Due)> queue)
    {
        await foreach (var (sequence, due) in queue.ReadAllAsync())
        {
            var message = OrderPlaced.Create(sequence, settings.TextBytes);
            var headers = EventHeaders.Of(sequence);
            Line($"b {sequence} {message.OrderId} {message.Fingerprint()} {EventHeaders.Text(headers[EventHeaders.Tenant], headers[EventHeaders.Attempt])}");
            var rollback = settings.RollbackEvery > 0 && sequence % settings.RollbackEvery == 0;
            var committed = false;
            try
            {
                await write(message, headers, rollback, () =>
                {
                    var at = Stopwatch.GetTimestamp();
                    committed = true;
                    Line($"c {sequence} {due} {at}");
                });
                if (rollback) Line($"r {sequence}");
            }
            catch (Exception error)
            {
                // After the commit only the direct arm can fail, in its send. The transaction is committed all the same.
                if (!committed) Line($"e {sequence}");
                Console.Error.WriteLine($"{DateTime.UtcNow:HH:mm:ss.fff} event {sequence}, {(committed ? "after" : "before")} its commit: {error.GetType().Name}: {error.Message}");
            }
        }
    }

    private void Line(FormattableString line)
    {
        var text = line.ToString(CultureInfo.InvariantCulture);
        lock (_ledger) _ledger.WriteLine(text);
    }
}

/// <summary>When each delivery was committed, or left the consumer's pipe after its commit. Kept in memory and written at the stop.</summary>
public sealed class ConsumerTimes
{
    private readonly ConcurrentQueue<(string MessageId, long Done)> _done = new();
    public void Add(string messageId) => _done.Enqueue((messageId, Stopwatch.GetTimestamp()));
    public void Write(string file) => File.WriteAllLines(file, _done.Select(static d => $"{d.MessageId} {d.Done}"));
}
