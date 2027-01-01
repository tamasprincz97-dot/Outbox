using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using Microsoft.Extensions.Logging;

namespace Princz.Outbox;

/// <summary>
/// What a dispatcher knows about its destinations when <see cref="OutboxOptions.DestinationTimeout"/> is on, and the turns of the
/// early claim: probes of the paused ones, releases, and the sweep for rows that nobody here put off
/// (docs/design/2026-12-29-step-6-isolation.md, rules 1 to 8).
/// </summary>
/// <remarks>The pauses live in this process only. Rows that wait are found again by their mark, after a restart by the first sweep.</remarks>
#pragma warning disable CA1001 // Lives as long as its dispatcher, which is not disposable; the semaphore never makes a wait handle.
internal sealed class OutboxIsolation(IOutboxIsolatingPublisher publisher, IOutboxEarlyClaimStore store, OutboxOptions options, ILogger logger, TimeProvider clock)
#pragma warning restore CA1001
{
    private const int FirstReleases = 10, LargestRelease = 100;
    /// <summary>Where the count for <c>outbox.messages_paused</c> ends: more says no more to an operator.</summary>
    private const int MostCounted = 10_001;
    private const long NotCounted = -1;
    private static readonly TimeSpan CountLimit = TimeSpan.FromSeconds(5);
    // Those whose loop runs, for the gauges, which belong to the process.
    private static readonly ConcurrentDictionary<OutboxIsolation, byte> s_shown = new();
    private long _pausedMessages = NotCounted;
    private readonly ConcurrentDictionary<int, OutboxDestination> _byType = new();
    // Only queues that the process knows, so a row adds no entry by its text.
    private readonly ConcurrentDictionary<string, OutboxDestination> _byQueue = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, OutboxDestination> _byName = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _wake = new(0);
    private readonly Walk _sweep = new();

    internal OutboxIsolationTimes Times { get; } = options.IsolationTimes;

    internal IOutboxIsolatingPublisher Publisher => publisher;

    /// <summary>Set when the loop of the early claim starts. Without that loop nothing would end a pause, so none may begin.</summary>
    internal bool Running { get; private set; }

    /// <summary>Null when the options leave isolation off.</summary>
    /// <exception cref="InvalidOperationException">It is on, and the publisher, the store or another option cannot support it.</exception>
    internal static OutboxIsolation? Create(IOutboxPublisher publisher, IOutboxStore store, OutboxOptions options, ILogger logger, TimeProvider clock)
    {
        if (!options.IsolatesDestinations) return null;
        const string Setting = $"{nameof(OutboxOptions)}.{nameof(OutboxOptions.DestinationTimeout)}";
        if (options.BatchPublish)
            throw new InvalidOperationException($"{Setting} is set, but {nameof(OutboxOptions.BatchPublish)} has one time limit for a whole batch. Turn one of the two off.");
        if (publisher is not IOutboxIsolatingPublisher isolating)
        {
            throw new InvalidOperationException($"{Setting} is set, but {publisher.GetType().Name} cannot tell a destination that hangs from a broker " +
                $"that is down: it does not implement {nameof(IOutboxIsolatingPublisher)}. Remove the setting or use another publisher.");
        }
        if (store is not IOutboxEarlyClaimStore early)
        {
            throw new InvalidOperationException($"{Setting} is set, but {store.GetType().Name} cannot claim waiting rows early: it does not " +
                $"implement {nameof(IOutboxEarlyClaimStore)}. Remove the setting or use a built-in store.");
        }
        return new OutboxIsolation(isolating, early, options, logger, clock);
    }

    internal void Start() => Running = true;

    /// <summary>The destination of a type; its name is asked for once and kept.</summary>
    internal OutboxDestination Of(int typeId) => _byType.TryGetValue(typeId, out var known) ? known : Add(typeId);

    private OutboxDestination Add(int typeId)
    {
        var name = options.DestinationForType?.Invoke(typeId) ?? publisher.GetDestination(typeId);
        return _byType.GetOrAdd(typeId, Named(name));
    }

    /// <summary>The destination of a message: <paramref name="queue"/>, a name that the process knows, or else that of its type.</summary>
    internal OutboxDestination Of(int typeId, string? queue) =>
        queue is null ? Of(typeId) : _byQueue.TryGetValue(queue, out var known) ? known : _byQueue.GetOrAdd(queue, Named(publisher.GetDestination(queue)));

    /// <summary>As above, for a row whose metadata nobody has read yet.</summary>
    internal OutboxDestination Of(in OutboxStoredMessage message)
    {
        _ = OutboxQueues.TryRead(message, out var queue);
        return Of(message.TypeId, queue);
    }

    /// <summary>For tests: every destination that has an entry.</summary>
    internal ICollection<string> Names => _byName.Keys;

    private OutboxDestination Named(string name) => _byName.GetOrAdd(name, static (key, isolation) => new OutboxDestination(isolation, key), this);

    /// <summary>Rule 1: the setting, or three times the last answer time if that is longer, at most half of the batch's time.</summary>
    internal TimeSpan LimitOf(OutboxDestination destination, bool probe)
    {
        var limit = options.DestinationTimeout.GetValueOrDefault();
        if (probe && limit < Times.ProbeLimit) limit = Times.ProbeLimit;
        const int AnswerTimes = 3;
        var follows = destination.LastAnswerTime * AnswerTimes;
        if (limit < follows) limit = follows;
        var longest = options.PublishBatchTimeout / 2;
        return limit < longest ? limit : longest;
    }

    internal void Wake() => _wake.Release();

    internal DateTimeOffset Now => clock.GetUtcNow();

    internal void PauseStarted(OutboxDestination destination)
    {
        Wake();
        OutboxLogger.LogDestinationPaused(logger, destination.Name);
    }

    internal void PauseEnded(OutboxDestination destination, DateTimeOffset since, bool answered)
    {
        if (answered) OutboxLogger.LogDestinationAnswers(logger, destination.Name, Now - since);
        else OutboxLogger.LogPauseWithoutMessages(logger, destination.Name, Now - since);
    }

    /// <summary>The destinations paused now.</summary>
    internal List<OutboxPausedDestination> Paused()
    {
        var paused = new List<OutboxPausedDestination>();
        foreach (var (_, destination) in _byName)
            if (destination.PausedSince is { } since) paused.Add(new(destination.Name, since));
        return paused;
    }

    /// <summary>Lets the gauges report this one while its loop runs; without the loop nothing would end what they show.</summary>
    internal void Show() => s_shown.TryAdd(this, 0);

    internal void Hide() => s_shown.TryRemove(this, out _);

    /// <summary>The seconds of each pause. Two dispatchers of one process that pause the same name give its longest pause.</summary>
    internal static IEnumerable<Measurement<double>> ReadPauses()
    {
        var seconds = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var (isolation, _) in s_shown)
        {
            foreach (var pause in isolation.Paused())
                seconds[pause.Name] = Math.Max((isolation.Now - pause.Since).TotalSeconds, seconds.GetValueOrDefault(pause.Name));
        }
        return seconds.Select(static pause => new Measurement<double>(pause.Value, new KeyValuePair<string, object?>(OutboxInstrumentation.DestinationTag, pause.Key)));
    }

    /// <summary>The last count of the marked rows; the highest one when several dispatchers run in this process.</summary>
    internal static IEnumerable<Measurement<long>> ReadPausedMessages()
    {
        var most = NotCounted;
        foreach (var (isolation, _) in s_shown) most = Math.Max(most, Volatile.Read(ref isolation._pausedMessages));
        return most == NotCounted ? [] : [new Measurement<long>(most)];
    }

    /// <summary>For the gauge only, so a failure takes its value away and disturbs nothing else.</summary>
    private async Task CountPausedAsync(CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(CountLimit);
        try { Volatile.Write(ref _pausedMessages, await store.CountPausedAsync(MostCounted, deadline.Token)); }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            Volatile.Write(ref _pausedMessages, NotCounted);
        }
    }

    /// <summary>Waits for the time of the next turn, or for a pause that starts or a late answer.</summary>
    internal Task WaitAsync(TimeSpan time, CancellationToken ct) => _wake.WaitAsync(time, ct);

    /// <summary>
    /// One round: every destination whose time has come gets one probe or one batch of its release, then the sweep. Returns how
    /// long nothing is due. One caller at a time.
    /// </summary>
    internal async Task<TimeSpan> TurnAsync(OutboxDispatcher dispatcher, CancellationToken ct)
    {
        var wait = Times.Sweep;
        foreach (var (_, destination) in _byName)
        {
            var walk = destination.Walk;
            // Read before the news of a pause: one that begins between the two waits for the next round.
            var paused = destination.IsPaused;
            if (destination.TakeNewPause(out var since))
            {
                walk.StartProbes(since + Ticks(Times.Probes[0]));
                walk.RemindAt = since + Ticks(Times.Reminder);
            }
            if (paused)
            {
                if (walk.RemindAt <= Stopwatch.GetTimestamp() && destination.PausedSince is { } start)
                {
                    walk.RemindAt = Stopwatch.GetTimestamp() + Ticks(Times.Reminder);
                    OutboxLogger.LogDestinationStillPaused(logger, destination.Name, Now - start);
                }
                if (destination.TakeProbeNow()) walk.DueAt = 0;
                if (walk.IsDue) await ProbeAsync(destination, dispatcher, ct);
            }
            else
            {
                if (destination.TakeReleaseAfterSave()) walk.StartRelease(null, 0);
                if (walk.Releases && walk.IsDue) await ReleaseAsync(walk, destination.Mark, dispatcher, ct);
            }
            if (destination.IsPaused || walk.Releases) wait = Shorter(wait, walk.DueIn);
        }
        if (_sweep.IsDue)
        {
            // The next sweep starts one period after this one, however long its release takes.
            if (!_sweep.Releases)
            {
                _sweep.StartRelease(_sweep.At, Stopwatch.GetTimestamp() + Ticks(Times.Sweep));
                await CountPausedAsync(ct);
            }
            await ReleaseAsync(_sweep, null, dispatcher, ct);
        }
        return Shorter(wait, _sweep.DueIn);
    }

    /// <summary>Rule 7: one marked row, sent before its time.</summary>
    private async Task ProbeAsync(OutboxDestination destination, OutboxDispatcher dispatcher, CancellationToken ct)
    {
        var walk = destination.Walk;
        if (walk.At is null) walk.PutOffVersion = destination.PutOffVersion;
        var claim = await ClaimAsync(1, destination.Mark, walk.At, ct);
        if (claim.Batch.Messages.Count == 0)
        {
            await claim.Batch.DisposeAsync();
            OutboxInstrumentation.CountEarlyClaim(0, default);
            walk.SawMark |= claim.Found;
            walk.At = claim.Reached;
            // More rows to look at: in the next round, so that one long backlog does not hold back the others.
            if (claim.Reached is not null) return;
            // The end. Only a walk that began at the first row and met no mark proves that nothing waits.
            if (walk.SawMark || !walk.FromStart)
            {
                // A row that another process holds is that process's probe: wait for the next time instead of spinning.
                if (walk.SawMark) walk.DueAt = NextProbe(destination);
                walk.Restart();
                return;
            }
            // A batch that put rows off may still be saving them (or finished saving since the walk started): wait for those rows
            // instead of ending the pause and stranding them until the sweep. The check and pause end share one lock.
            if (!destination.TryEndPauseIfEmpty(walk.PutOffVersion, out var probeNow))
            {
                walk.DueAt = probeNow ? 0 : NextProbe(destination);
                walk.Restart();
            }
            return;
        }
        var early = new OutboxEarlyRead { Next = claim.Batch, Probe = destination };
        OutboxInstrumentation.CountEarlyClaim(1, await dispatcher.DispatchAsync(OutboxReadLane.Due, early, null, ct));
        if (early.Answered)
        {
            destination.EndPause(answered: true);
            walk.StartRelease(null, 0);
        }
        else if (early.BrokerSilent)
        {
            walk.DueAt = Stopwatch.GetTimestamp() + Ticks(Times.BrokerSilent);
        }
        else
        {
            // Silence, or a row that says nothing about this destination: the next probe takes the next row.
            walk.At = claim.Reached;
            walk.FromStart = claim.Reached is null;
            walk.SawMark = false;
            walk.DueAt = NextProbe(destination);
        }
    }

    private long NextProbe(OutboxDestination destination)
    {
        var walk = destination.Walk;
        if (walk.Probes < Times.Probes.Length - 1) walk.Probes++;
        return Stopwatch.GetTimestamp() + Ticks(Times.Probes[walk.Probes]);
    }

    /// <summary>One batch of a release: the rows of one mark, or for the sweep of every mark but those of this process's pauses.</summary>
    private async Task ReleaseAsync(Walk walk, string? mark, OutboxDispatcher dispatcher, CancellationToken ct)
    {
        var claim = await ClaimAsync(Math.Min(walk.Size, options.BatchSize), mark, walk.At, ct);
        var claimed = claim.Batch.Messages.Count;
        if (claimed == 0)
        {
            await claim.Batch.DisposeAsync();
            OutboxInstrumentation.CountEarlyClaim(0, default);
        }
        else
        {
            var early = new OutboxEarlyRead { Next = claim.Batch };
            OutboxInstrumentation.CountEarlyClaim(claimed, await dispatcher.DispatchAsync(OutboxReadLane.Due, early, null, ct));
            if (early.BrokerSilent)
            {
                walk.DueAt = Stopwatch.GetTimestamp() + Ticks(Times.BrokerSilent);
                return;
            }
        }
        walk.At = claim.Reached;
        if (claimed > 0) walk.Size = walk.Size == 1 ? FirstReleases : LargestRelease;
        // The sweep looks at one bounded part of the waiting rows per period when it finds nothing there.
        if (claim.Reached is null || (mark is null && !claim.Found)) walk.EndRelease();
        else walk.DueAt = 0;
    }

    private async Task<OutboxEarlyClaim> ClaimAsync(int limit, string? mark, OutboxEarlyPosition? after, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(options.BatchReadTimeout);
        try { return await store.ClaimEarlyAsync(limit, mark, mark is null ? PausedMarks() : [], after, deadline.Token); }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"An early claim took longer than {nameof(OutboxOptions.BatchReadTimeout)}.", ex);
        }
    }

    private List<string> PausedMarks()
    {
        var marks = new List<string>();
        foreach (var (_, destination) in _byName)
            if (destination.IsPaused) marks.Add(destination.Mark);
        return marks;
    }

    private static TimeSpan Shorter(TimeSpan a, TimeSpan b) => a < b ? a : b;

    private static long Ticks(TimeSpan time) => (long)(time.TotalSeconds * Stopwatch.Frequency);

    /// <summary>Where a probe, a release or the sweep is among the waiting rows. Only the loop touches it.</summary>
    internal sealed class Walk
    {
        private long _afterRelease;

        /// <summary>Stopwatch timestamp of the next turn; 0 is now.</summary>
        internal long DueAt;
        /// <summary>Stopwatch timestamp of the next log line about the same pause.</summary>
        internal long RemindAt;
        internal OutboxEarlyPosition? At;
        /// <summary>The destination's put-off version when this walk started at the first waiting row.</summary>
        internal long PutOffVersion;
        /// <summary>The place in <see cref="OutboxIsolationTimes.Probes"/>.</summary>
        internal int Probes;
        /// <summary>The walk began at the first waiting row.</summary>
        internal bool FromStart;
        internal bool SawMark;
        internal bool Releases { get; private set; }
        internal int Size { get; set; }

        internal bool IsDue => DueAt <= Stopwatch.GetTimestamp();
        internal TimeSpan DueIn => Stopwatch.GetTimestamp() is var now && DueAt > now ? Stopwatch.GetElapsedTime(now, DueAt) : TimeSpan.Zero;

        internal void StartProbes(long at)
        {
            Restart();
            DueAt = at;
            Probes = 0;
            Releases = false;
        }

        internal void Restart()
        {
            At = null;
            FromStart = true;
            SawMark = false;
        }

        internal void StartRelease(OutboxEarlyPosition? from, long next)
        {
            At = from;
            Size = 1;
            Releases = true;
            DueAt = 0;
            _afterRelease = next;
        }

        internal void EndRelease()
        {
            Releases = false;
            DueAt = _afterRelease;
        }
    }
}

/// <summary>The times of rules 5, 7 and 8. Constants for an application; tests shorten them.</summary>
internal sealed record OutboxIsolationTimes
{
    internal static readonly OutboxIsolationTimes Default = new();

    /// <summary>From the start of a pause to the first probe, then between probes; the last one repeats.</summary>
    internal TimeSpan[] Probes { get; init; } = [TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(40), TimeSpan.FromSeconds(60)];
    internal TimeSpan ProbeLimit { get; init; } = TimeSpan.FromSeconds(5);
    /// <summary>After a probe or a release that found the broker silent.</summary>
    internal TimeSpan BrokerSilent { get; init; } = TimeSpan.FromSeconds(1);
    internal TimeSpan Sweep { get; init; } = TimeSpan.FromSeconds(60);
    /// <summary>What a send needs beyond its limit, for the questions to the broker.</summary>
    internal TimeSpan Questions { get; init; } = TimeSpan.FromSeconds(2);
    /// <summary>How long a row is put off, and how long once its event is older than that.</summary>
    internal TimeSpan PutOff { get; init; } = TimeSpan.FromMinutes(15);
    internal TimeSpan PutOffAgain { get; init; } = TimeSpan.FromHours(1);
    /// <summary>How often the log repeats a pause that lasts.</summary>
    internal TimeSpan Reminder { get; init; } = TimeSpan.FromMinutes(5);
}

/// <summary>One destination: the order in which its sends began and were answered, its last answer time, and its pause.</summary>
internal sealed class OutboxDestination(OutboxIsolation isolation, string name) : IOutboxSendObserver
{
    private readonly Lock _gate = new();
    // The sends in the order they started, and the highest of them that was answered.
    private long _sent, _answered;
    // The last send that started before the latest pause: its silence belongs to that pause, also when it ends after it.
    private long _pausedUpTo;
    private long _answerTicks;
    private long _pausedSince;
    // The same moment on the application's clock, for what an operator sees.
    private DateTimeOffset _pausedAt;
    private int _savingPutOff;
    private long _putOffVersion;
    private bool _paused, _newPause, _probeNow, _probeAfterSave, _releaseAfterSave;

    internal string Name => name;

    /// <summary>When the present pause began; null without one.</summary>
    internal DateTimeOffset? PausedSince
    {
        get { lock (_gate) return _paused ? _pausedAt : null; }
    }

    /// <summary>The error text of its waiting rows, as the store keeps it.</summary>
    internal string Mark { get; } = OutboxErrorText.ForStorage(IOutboxEarlyClaimStore.MarkPrefix + name);
    internal OutboxIsolation.Walk Walk { get; } = new();
    internal bool IsPaused => Volatile.Read(ref _paused);
    internal TimeSpan LastAnswerTime => new(Volatile.Read(ref _answerTicks));
    internal long PutOffVersion { get { lock (_gate) return _putOffVersion; } }

    internal long StartSend() => Interlocked.Increment(ref _sent);

    internal void BeginPutOff()
    {
        lock (_gate) _savingPutOff++;
    }

    internal void EndPutOff(bool saved)
    {
        var wake = false;
        lock (_gate)
        {
            _savingPutOff--;
            if (saved)
            {
                _putOffVersion++;
                if (!_paused && !_releaseAfterSave)
                {
                    _releaseAfterSave = true;
                    wake = true;
                }
                else if (_paused && _probeAfterSave)
                {
                    _probeAfterSave = false;
                    _probeNow = true;
                    wake = true;
                }
            }
            else if (_savingPutOff == 0 && _probeAfterSave)
            {
                _probeAfterSave = false;
                _probeNow = true;
                wake = true;
            }
        }
        if (wake) isolation.Wake();
    }

    /// <summary>
    /// Atomically checks for in-flight or newer put-off saves and ends the pause when none exist. Keeping both under one lock
    /// prevents a concurrent save from committing while the destination still looks paused and then missing an immediate release.
    /// </summary>
    internal bool TryEndPauseIfEmpty(long seenVersion, out bool probeNow)
    {
        DateTimeOffset since;
        lock (_gate)
        {
            if (_putOffVersion != seenVersion)
            {
                probeNow = true;
                return false;
            }
            if (_savingPutOff > 0)
            {
                _probeAfterSave = true;
                probeNow = false;
                return false;
            }
            probeNow = false;
            if (!_paused) return true;
            since = _pausedAt;
            _probeNow = false;
            _probeAfterSave = false;
            Volatile.Write(ref _paused, false);
        }
        isolation.PauseEnded(this, since, answered: false);
        return true;
    }

    internal bool TakeReleaseAfterSave()
    {
        lock (_gate)
        {
            var release = _releaseAfterSave;
            _releaseAfterSave = false;
            return release;
        }
    }

    internal void Answered(long sequence, TimeSpan time)
    {
        lock (_gate)
        {
            if (sequence > _answered) _answered = sequence;
            Volatile.Write(ref _answerTicks, time.Ticks);
        }
    }

    /// <summary>Whether a send that began after this one was answered, so that silence is this message's own; not for one from before a pause.</summary>
    public bool AnsweredAfter(long sequence)
    {
        lock (_gate) return OwnFailureLocked(sequence);
    }

    /// <summary>Whether a send without an answer belongs to a pause, the present one or one that has ended since.</summary>
    internal bool BelongsToPause(long sequence)
    {
        lock (_gate) return _paused || sequence <= _pausedUpTo;
    }

    private bool OwnFailureLocked(long sequence) => !_paused && sequence > _pausedUpTo && _answered > sequence;

    /// <summary>
    /// Rule 2 for a send without an answer from a broker that answers: true when the failure is the message's own. Otherwise the
    /// destination is paused, unless it is already.
    /// </summary>
    internal bool OwnFailure(long sequence, bool recordPutOff = false)
    {
        lock (_gate)
        {
            if (OwnFailureLocked(sequence)) return true;
            if (_paused || sequence <= _pausedUpTo)
            {
                if (recordPutOff) _savingPutOff++;
                return false;
            }
            var pausedAt = isolation.Now;
            _pausedUpTo = Volatile.Read(ref _sent);
            _pausedSince = Stopwatch.GetTimestamp();
            _pausedAt = pausedAt;
            _newPause = true;
            // A late answer from before this pause is no reason to probe at once.
            _probeNow = false;
            _probeAfterSave = false;
            _releaseAfterSave = false;
            Volatile.Write(ref _paused, true);
            if (recordPutOff) _savingPutOff++;
        }
        try
        {
            isolation.PauseStarted(this);
        }
        catch
        {
            if (recordPutOff) EndPutOff(saved: false);
            throw;
        }
        return false;
    }

    public void AnsweredLate(TimeSpan answerTime)
    {
        lock (_gate)
        {
            Volatile.Write(ref _answerTicks, answerTime.Ticks);
            if (!_paused) return;
            _probeNow = true;
        }
        isolation.Wake();
    }

    /// <summary>True once per pause, for the loop to start its probes.</summary>
    internal bool TakeNewPause(out long since)
    {
        lock (_gate)
        {
            since = _pausedSince;
            var started = _newPause;
            _newPause = false;
            return started;
        }
    }

    internal bool TakeProbeNow()
    {
        lock (_gate)
        {
            var now = _probeNow;
            _probeNow = false;
            return now;
        }
    }

    /// <param name="answered">False when the pause ends because no message waits for the destination.</param>
    internal void EndPause(bool answered)
    {
        DateTimeOffset since;
        lock (_gate)
        {
            since = _pausedAt;
            _probeNow = false;
            _probeAfterSave = false;
            Volatile.Write(ref _paused, false);
        }
        isolation.PauseEnded(this, since, answered);
    }
}

/// <summary>A batch of the early claim on its way through the dispatcher, and what it said. Nothing of it is written for a silence.</summary>
internal sealed class OutboxEarlyRead : OutboxChainedRead
{
    /// <summary>The paused destination this batch probes; null for a release.</summary>
    internal OutboxDestination? Probe { get; init; }
    /// <summary>The probed destination gave an answer of any kind.</summary>
    internal bool Answered;
    /// <summary>A send of the batch found no broker.</summary>
    internal bool BrokerSilent;
}
