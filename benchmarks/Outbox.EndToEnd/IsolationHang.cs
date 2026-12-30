using System.Diagnostics;
using System.Diagnostics.Metrics;
using Npgsql;
using Princz.Outbox;

namespace Outbox.EndToEnd;

// Second event type for destination-hang checks: routed to its own quorum queue so its hang isolates from BenchmarkEvent.
public sealed record HangingBenchmarkEvent(Guid OutboxMessageId, string Text) : IOutboxEvent;

internal static partial class Program
{
    private const int HealthyTypeId = 1;
    private const int HangingTypeId = 2;

    private sealed record HangBeforeHealSnapshot(long PausedRows, long SecondRoundRows, long RetriedRows, long DeadLetters,
        long HealthyPendingRows);

    private sealed record EndOfRunOutboxAudit(long RetriedRows, long DeadLetters);

    private sealed record IsolationReport(
        bool Active,
        int DestinationTimeoutMs,
        string PublisherType,
        int ConnectionsOpened,
        string HealthyDestination,
        string? HangingDestination,
        string[] PausedDestinationsSeen,
        bool HealthyDestinationEverPaused,
        bool HangingDestinationPaused,
        string[] PausedDestinationsAtEnd,
        Dictionary<string, double> MaxPauseDurationSecondsByDestination,
        Dictionary<string, long> MessagesPutOffByDestination,
        Dictionary<string, long> EarlyClaimsByResult,
        Dictionary<string, long> PathsReplacedByPath,
        long MessagesRetried,
        long MessagesFailedPermanently,
        long PublisherOutages,
        long PeakMessagesPausedGauge,
        long RetriedRowsAtEnd,
        long DeadLettersAtEnd);

    /// <summary>Tracks isolation counters and pauses from OutboxInstrumentation and OutboxDispatchState without altering dispatch.</summary>
    private sealed class IsolationMetrics(OutboxDispatchState state, string healthyDestination, string? hangingDestination) : IAsyncDisposable
    {
        private readonly Lock _lock = new();
        private readonly HashSet<string> _pausedSeen = new(StringComparer.Ordinal);
        private readonly Dictionary<string, double> _maxPauseSeconds = new(StringComparer.Ordinal);
        private readonly Dictionary<string, long> _putOff = new(StringComparer.Ordinal);
        private readonly Dictionary<string, long> _earlyClaims = new(StringComparer.Ordinal);
        private readonly Dictionary<string, long> _pathsReplaced = new(StringComparer.Ordinal);
        private readonly CancellationTokenSource _stop = new();
        private MeterListener? _listener;
        private Task? _sampler;
        private bool _recording;
        private long _retried;
        private long _failedPermanently;
        private long _outages;
        private long _peakPausedGauge;
        private long _hangEndedAt;
        private long _pauseEndedAt;

        public long PauseEndedAt => Volatile.Read(ref _pauseEndedAt);

        public void NotifyHangEnded(long timestamp) => Volatile.Write(ref _hangEndedAt, timestamp);

        public void Start()
        {
            lock (_lock) _recording = true;
            _listener = new MeterListener
            {
                InstrumentPublished = static (instrument, listener) =>
                {
                    if (instrument.Meter.Name != OutboxInstrumentation.MeterName) return;
                    if (instrument.Name is "outbox.messages_put_off" or "outbox.early_claims" or "outbox.paths_replaced"
                        or "outbox.messages_retried" or "outbox.messages_failed_permanently" or "outbox.publisher_outages"
                        or "outbox.messages_paused" or "outbox.destinations_paused")
                    {
                        listener.EnableMeasurementEvents(instrument);
                    }
                }
            };
            _listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
            {
                lock (_lock)
                {
                    if (!_recording) return;
                    switch (instrument.Name)
                    {
                        case "outbox.messages_put_off":
                            AddByTag(_putOff, tags, "outbox.destination", value);
                            break;
                        case "outbox.early_claims":
                            AddByTag(_earlyClaims, tags, "outbox.result", value);
                            break;
                        case "outbox.paths_replaced":
                            AddByTag(_pathsReplaced, tags, "outbox.path", value);
                            break;
                        case "outbox.messages_retried":
                            _retried += value;
                            break;
                        case "outbox.messages_failed_permanently":
                            _failedPermanently += value;
                            break;
                        case "outbox.publisher_outages":
                            _outages += value;
                            break;
                        case "outbox.messages_paused":
                            if (value > _peakPausedGauge) _peakPausedGauge = value;
                            break;
                    }
                }
            });
            _listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) =>
            {
                if (instrument.Name != "outbox.destinations_paused") return;
                var destination = FindTag(tags, "outbox.destination");
                if (destination is null) return;
                lock (_lock)
                {
                    if (!_recording) return;
                    _pausedSeen.Add(destination);
                    if (value > _maxPauseSeconds.GetValueOrDefault(destination)) _maxPauseSeconds[destination] = value;
                }
            });
            _listener.Start();
            _sampler = Task.Run(SampleAsync);
        }

        public void Stop()
        {
            SampleStateOnce();
            lock (_lock) _recording = false;
        }

        private async Task SampleAsync()
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(250));
            var ticks = 0;
            try
            {
                while (await timer.WaitForNextTickAsync(_stop.Token))
                {
                    SampleStateOnce();
                    if (++ticks % 4 == 0) _listener?.RecordObservableInstruments();
                }
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        }

        private void SampleStateOnce()
        {
            var paused = state.PausedDestinations;
            var now = DateTimeOffset.UtcNow;
            var hangEnded = Volatile.Read(ref _hangEndedAt);
            var hangingCurrentlyPaused = false;
            lock (_lock)
            {
                if (!_recording) return;
                foreach (var entry in paused)
                {
                    _pausedSeen.Add(entry.Name);
                    var seconds = Math.Max(0, (now - entry.Since).TotalSeconds);
                    if (seconds > _maxPauseSeconds.GetValueOrDefault(entry.Name)) _maxPauseSeconds[entry.Name] = seconds;
                    if (hangingDestination is not null && entry.Name == hangingDestination) hangingCurrentlyPaused = true;
                }
                if (hangEnded != 0 && _pauseEndedAt == 0 && hangingDestination is not null
                    && _pausedSeen.Contains(hangingDestination) && !hangingCurrentlyPaused)
                {
                    Volatile.Write(ref _pauseEndedAt, Stopwatch.GetTimestamp());
                }
            }
        }

        public IsolationReport Capture(Settings settings, string publisherType, int connectionsOpened, EndOfRunOutboxAudit audit)
        {
            var pausedAtEnd = state.PausedDestinations.Select(static d => d.Name).Order(StringComparer.Ordinal).ToArray();
            lock (_lock)
            {
                foreach (var (dest, count) in _putOff)
                {
                    if (count > 0) _pausedSeen.Add(dest);
                }
                return new IsolationReport(
                    Active: state.Isolation is { Running: true },
                    DestinationTimeoutMs: settings.DestinationTimeoutMilliseconds,
                    PublisherType: publisherType,
                    ConnectionsOpened: connectionsOpened,
                    HealthyDestination: healthyDestination,
                    HangingDestination: hangingDestination,
                    PausedDestinationsSeen: [.. _pausedSeen.Order(StringComparer.Ordinal)],
                    HealthyDestinationEverPaused: _pausedSeen.Contains(healthyDestination),
                    HangingDestinationPaused: hangingDestination is not null && _pausedSeen.Contains(hangingDestination),
                    PausedDestinationsAtEnd: pausedAtEnd,
                    MaxPauseDurationSecondsByDestination: new(_maxPauseSeconds, StringComparer.Ordinal),
                    MessagesPutOffByDestination: new(_putOff, StringComparer.Ordinal),
                    EarlyClaimsByResult: new(_earlyClaims, StringComparer.Ordinal),
                    PathsReplacedByPath: new(_pathsReplaced, StringComparer.Ordinal),
                    MessagesRetried: _retried,
                    MessagesFailedPermanently: _failedPermanently,
                    PublisherOutages: _outages,
                    PeakMessagesPausedGauge: _peakPausedGauge,
                    RetriedRowsAtEnd: audit.RetriedRows,
                    DeadLettersAtEnd: audit.DeadLetters);
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            if (_sampler is not null)
            {
                try { await _sampler; }
                catch (OperationCanceledException) { }
            }
            _listener?.Dispose();
            _stop.Dispose();
        }

        private static string? FindTag(ReadOnlySpan<KeyValuePair<string, object?>> tags, string key)
        {
            foreach (var tag in tags)
            {
                if (tag.Key == key) return tag.Value?.ToString();
            }
            return null;
        }

        private static void AddByTag(Dictionary<string, long> map, ReadOnlySpan<KeyValuePair<string, object?>> tags, string key, long value)
        {
            var name = FindTag(tags, key) ?? "(none)";
            map[name] = map.GetValueOrDefault(name) + value;
        }
    }

    private sealed record HangResult(
        long HangStartedAt,
        long HangEndedAt,
        long NodeReturnedAt,
        HangBeforeHealSnapshot BeforeHeal);

    /// <summary>Stops the configured RabbitMQ node during the measured window, snapshots PostgreSQL before healing, and restarts it.</summary>
    private sealed class HangController(NpgsqlDataSource source, Settings settings, IsolationMetrics isolationMetrics)
    {
        private bool _nodeStopped;

        public async Task<HangResult> RunAsync(long startedAt, CancellationToken ct)
        {
            var node = settings.HangNode!;
            var startAt = TimeSpan.FromSeconds(settings.HangAfterSeconds);
            var remaining = startAt - Stopwatch.GetElapsedTime(startedAt);
            if (remaining > TimeSpan.Zero) await Task.Delay(remaining, ct);

            // Stamped before killing the node so any initial stall belongs to the first 10 s and the hang window.
            var hangStartedAt = Stopwatch.GetTimestamp();
            await RunDockerAsync(["kill", "-s", "KILL", node], ct);
            _nodeStopped = true;
            var stopCompletedAt = Stopwatch.GetTimestamp();
            try
            {
                // Hold the node down for at least the full planned hang duration after it stopped.
                var wait = TimeSpan.FromSeconds(settings.HangDurationSeconds) - Stopwatch.GetElapsedTime(stopCompletedAt);
                if (wait > TimeSpan.Zero) await Task.Delay(wait, ct);

                var beforeHeal = await SnapshotBeforeHealAsync(source, settings, ct);
                // Stamped before starting the node so recovery includes the node start and cluster rejoin.
                var hangEndedAt = Stopwatch.GetTimestamp();
                isolationMetrics.NotifyHangEnded(hangEndedAt);
                await RunDockerAsync(["start", node], ct);
                _nodeStopped = false;
                var nodeReturnedAt = Stopwatch.GetTimestamp();
                return new HangResult(hangStartedAt, hangEndedAt, nodeReturnedAt, beforeHeal);
            }
            catch
            {
                if (_nodeStopped)
                {
                    try { await RunDockerAsync(["start", node], CancellationToken.None); }
                    catch (Exception ex) { Console.Error.WriteLine($"Could not restart {node}: {ex.Message}"); }
                    _nodeStopped = false;
                }
                throw;
            }
        }

        private static async Task RunDockerAsync(string[] arguments, CancellationToken ct)
        {
            var info = new ProcessStartInfo("docker")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };
            foreach (var arg in arguments) info.ArgumentList.Add(arg);
            using var process = Process.Start(info) ?? throw new InvalidOperationException("Could not start docker.");
            var stdout = process.StandardOutput.ReadToEndAsync(ct);
            var stderr = process.StandardError.ReadToEndAsync(ct);
            await process.WaitForExitAsync(ct);
            var err = await stderr;
            _ = await stdout;
            if (process.ExitCode != 0)
                throw new InvalidOperationException($"docker {string.Join(' ', arguments)} failed ({process.ExitCode}): {err.Trim()}");
        }
    }

    private static async Task<HangBeforeHealSnapshot> SnapshotBeforeHealAsync(NpgsqlDataSource source, Settings settings, CancellationToken ct)
    {
        var split = settings.OutboxLayout == "split";
        var stateTable = split ? "outbox.outbox_message_state" : "outbox.outbox_messages";
        // Match the exact predicates of the partial indexes (IX_*_due, IX_*_fresh, IX_*_dead_letters) so this snapshot never
        // sequentially scans processed rows while live traffic is running. Full retry_count auditing happens in AuditOutboxStateAsync.
        var healthyFresh = split
            ? "SELECT count(*) FROM outbox.outbox_message_state s JOIN outbox.outbox_message_records r ON r.id = s.id WHERE s.processed_on_utc IS NULL AND s.failed_permanently_on_utc IS NULL AND s.next_retry_at IS NULL AND r.type_id = $1"
            : "SELECT count(*) FROM outbox.outbox_messages WHERE processed_on_utc IS NULL AND failed_permanently_on_utc IS NULL AND next_retry_at IS NULL AND type_id = $1";
        var healthyDue = split
            ? "SELECT count(*) FROM outbox.outbox_message_state s JOIN outbox.outbox_message_records r ON r.id = s.id WHERE s.processed_on_utc IS NULL AND s.failed_permanently_on_utc IS NULL AND s.next_retry_at IS NOT NULL AND r.type_id = $1"
            : "SELECT count(*) FROM outbox.outbox_messages WHERE processed_on_utc IS NULL AND failed_permanently_on_utc IS NULL AND next_retry_at IS NOT NULL AND type_id = $1";
        await using var command = source.CreateCommand($"""
            SELECT
                count(*) FILTER (WHERE starts_with(error, 'Paused: ')),
                count(*) FILTER (WHERE starts_with(error, 'Paused: ') AND next_retry_at > now() + interval '30 minutes'),
                count(*) FILTER (WHERE retry_count > 0),
                (SELECT count(*) FROM {stateTable} WHERE failed_permanently_on_utc IS NOT NULL),
                ({healthyFresh}) + ({healthyDue})
            FROM {stateTable}
            WHERE processed_on_utc IS NULL AND failed_permanently_on_utc IS NULL AND next_retry_at IS NOT NULL
            """);
        command.CommandTimeout = 0;
        command.Parameters.AddWithValue(HealthyTypeId);
        await using var reader = await command.ExecuteReaderAsync(ct);
        await reader.ReadAsync(ct);
        return new HangBeforeHealSnapshot(reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3), reader.GetInt64(4));
    }

    private static async Task<EndOfRunOutboxAudit> AuditOutboxStateAsync(NpgsqlDataSource source, Settings settings, CancellationToken ct)
    {
        var stateTable = settings.OutboxLayout == "split" ? "outbox.outbox_message_state" : "outbox.outbox_messages";
        await using var command = source.CreateCommand($"""
            SELECT count(*) FILTER (WHERE retry_count > 0),
                   count(*) FILTER (WHERE failed_permanently_on_utc IS NOT NULL)
            FROM {stateTable}
            """);
        command.CommandTimeout = 0;
        await using var reader = await command.ExecuteReaderAsync(ct);
        await reader.ReadAsync(ct);
        return new EndOfRunOutboxAudit(reader.GetInt64(0), reader.GetInt64(1));
    }

    private static object BuildHangReport(Observation[] admitted, Workload workload, Settings settings, long startedAt,
        HangResult hang, long pauseEndedAt)
    {
        var first10sEnd = hang.HangStartedAt + 10L * Stopwatch.Frequency;
        var healthy = admitted.Where(static r => !r.IsHanging).ToArray();
        var hanging = admitted.Where(static r => r.IsHanging).ToArray();
        // Healthy and hanging messages committed during the hang window.
        var healthyDuringHang = healthy.Where(r => r.ProducerCommitAt >= hang.HangStartedAt && r.ProducerCommitAt < hang.HangEndedAt).ToArray();
        var hangingDuringHang = hanging.Where(r => r.ProducerCommitAt >= hang.HangStartedAt && r.ProducerCommitAt < hang.HangEndedAt).ToArray();
        // First 10 s of the hang: healthy messages committed in [hangStart, hangStart + 10 s) or still entering handler at hangStart.
        var healthyFirst10s = healthy.Where(r => r.FirstHandlerAt >= hang.HangStartedAt && r.ProducerCommitAt < first10sEnd).ToArray();
        var healthyAfterFirst10s = healthy.Where(r => r.ProducerCommitAt >= first10sEnd && r.ProducerCommitAt < hang.HangEndedAt).ToArray();

        var first10sCommitToHandler = Summarize(healthyFirst10s.Select(static r => Elapsed(r.ProducerCommitAt, r.FirstHandlerAt)));
        var first10sScheduledToBusiness = Summarize(healthyFirst10s.Where(static r => r.ScheduledAt != 0)
            .Select(static r => Elapsed(r.ScheduledAt, r.BusinessCommitAt)));
        var lastHangingCommit = hanging.Length == 0 ? 0L : hanging.Max(static r => r.BusinessCommitAt);
        var lastHangingAck = hanging.Length == 0 ? 0L : hanging.Max(static r => r.AcknowledgedAt);

        return new
        {
            hangSharePercent = settings.HangSharePercent,
            hangNode = settings.HangNode,
            hangAfterSeconds = settings.HangAfterSeconds,
            plannedHangSeconds = settings.HangDurationSeconds,
            hangStartedAtMs = Elapsed(startedAt, hang.HangStartedAt),
            hangEndedAtMs = Elapsed(startedAt, hang.HangEndedAt),
            actualHangSeconds = Stopwatch.GetElapsedTime(hang.HangStartedAt, hang.HangEndedAt).TotalSeconds,
            nodeReturnedAtMs = Elapsed(startedAt, hang.NodeReturnedAt),
            pauseEndedAtMs = pauseEndedAt == 0 ? (double?)null : Elapsed(startedAt, pauseEndedAt),
            healthyCount = healthy.Length,
            hangingCount = hanging.Length,
            healthyDuringHangCount = healthyDuringHang.Length,
            hangingDuringHangCount = hangingDuringHang.Length,
            healthyDuplicates = workload.HealthyDuplicatesThroughLastAck,
            hangingDuplicates = workload.HangingDuplicatesThroughLastAck,
            healthyFirst10s = new
            {
                samples = healthyFirst10s.Length,
                oldestCommitToHandlerMs = first10sCommitToHandler?.Max,
                oldestScheduledToBusinessCommitMs = first10sScheduledToBusiness?.Max,
                commitToHandlerMs = first10sCommitToHandler
            },
            healthyDuringHang = new
            {
                samples = healthyDuringHang.Length,
                commitToHandlerMs = Summarize(healthyDuringHang.Select(static r => Elapsed(r.ProducerCommitAt, r.FirstHandlerAt))),
                scheduledToProducerCommitMs = Summarize(healthyDuringHang.Where(static r => r.ScheduledAt != 0)
                    .Select(static r => Elapsed(r.ScheduledAt, r.ProducerCommitAt))),
                scheduledToBusinessCommitMs = Summarize(healthyDuringHang.Where(static r => r.ScheduledAt != 0)
                    .Select(static r => Elapsed(r.ScheduledAt, r.BusinessCommitAt)))
            },
            healthyAfterFirst10s = new
            {
                samples = healthyAfterFirst10s.Length,
                commitToHandlerMs = Summarize(healthyAfterFirst10s.Select(static r => Elapsed(r.ProducerCommitAt, r.FirstHandlerAt)))
            },
            healthyWholeRun = new
            {
                samples = healthy.Length,
                commitToHandlerMs = Summarize(healthy.Select(static r => Elapsed(r.ProducerCommitAt, r.FirstHandlerAt)))
            },
            hangingWholeRun = new
            {
                samples = hanging.Length,
                commitToHandlerMs = Summarize(hanging.Select(static r => Elapsed(r.ProducerCommitAt, r.FirstHandlerAt)))
            },
            beforeHeal = new
            {
                pausedRows = hang.BeforeHeal.PausedRows,
                secondRoundRows = hang.BeforeHeal.SecondRoundRows,
                retriedRows = hang.BeforeHeal.RetriedRows,
                deadLetters = hang.BeforeHeal.DeadLetters,
                healthyPendingRows = hang.BeforeHeal.HealthyPendingRows
            },
            recovery = new
            {
                lastHangingBusinessCommitAtMs = lastHangingCommit == 0 ? (double?)null : Elapsed(startedAt, lastHangingCommit),
                lastHangingAcknowledgedAtMs = lastHangingAck == 0 ? (double?)null : Elapsed(startedAt, lastHangingAck),
                toLastBusinessCommitSeconds = lastHangingCommit == 0 ? (double?)null : Math.Max(0, Stopwatch.GetElapsedTime(hang.HangEndedAt, lastHangingCommit).TotalSeconds),
                toLastAcknowledgementSeconds = lastHangingAck == 0 ? (double?)null : Math.Max(0, Stopwatch.GetElapsedTime(hang.HangEndedAt, lastHangingAck).TotalSeconds)
            }
        };
    }
}
