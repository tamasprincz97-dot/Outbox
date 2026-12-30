using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Experiments.Shared;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;
using Princz.Outbox;
using Princz.Outbox.Persistence.Npgsql;
using Princz.Outbox.Serialization.MessagePack;
using Princz.Outbox.Threading;

namespace Outbox.EndToEnd;

internal static partial class Program
{
    private const int ConsumerId = 1;
    private const int MinBodyBytes = 512;
    private const int MaxBodyBytes = 16_384;

    public static async Task<int> Main(string[] args)
    {
        if (args is ["--help"])
        {
            Console.WriteLine(Settings.Help);
            return 0;
        }

        if (args is ["--check-counters"])
            return CheckCounters(SystemTextJsonOutboxSerializer.CreateSourceGenerated(new JsonSerializerOptions(JsonSerializerDefaults.Web),
                BenchmarkJsonContext.Default));
        if (args is ["--check-event-ids"])
            return CheckEventIds(SystemTextJsonOutboxSerializer.CreateSourceGenerated(new JsonSerializerOptions(JsonSerializerDefaults.Web),
                BenchmarkJsonContext.Default));

        if (args is ["--check-allocations"])
            return CheckAllocations();

        var settings = Settings.Parse(args);
        IOutboxSerializer serializer = settings.Codec == "json"
            ? SystemTextJsonOutboxSerializer.CreateSourceGenerated(new JsonSerializerOptions(JsonSerializerDefaults.Web),
                BenchmarkJsonContext.Default)
            : MessagePackOutboxSerializer.CreateRabbitMqDefault();

        string text;
        string? fixtureSha256 = null;
        if (settings.PayloadFile is { } fixture)
        {
            if (new FileInfo(fixture).Length > MaxBodyBytes)
                throw new ArgumentException($"The payload fixture file must be {MaxBodyBytes} bytes or smaller.");
            text = await File.ReadAllTextAsync(fixture);
            var encodedBytes = serializer.Serialize(new BenchmarkEvent(OutboxMessageIds.New(), text)).Content.Length;
            if (encodedBytes is < MinBodyBytes or > MaxBodyBytes)
                throw new ArgumentException($"The fixture encoded to {encodedBytes} bytes. Supported sizes are {MinBodyBytes} to {MaxBodyBytes}.");
            settings = settings with { Bytes = encodedBytes };
            fixtureSha256 = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
        }
        else
        {
            // The size target is the complete, encoded event. A fixed seed keeps the payload reproducible.
            text = MakeText(serializer, settings.Bytes);
        }
        var databaseName = "outbox_e2e_" + Guid.NewGuid().ToString("N");
        var target = new NpgsqlConnectionStringBuilder(
            Environment.GetEnvironmentVariable("OUTBOX_COMPARISON_CONNECTION")
            ?? "Host=127.0.0.1;Port=55432;Username=postgres;Password=outbox_compare");
        // The run's database name as application name lets the disturbance check skip this admin connection.
        var admin = new NpgsqlConnectionStringBuilder(target.ConnectionString)
            { Database = "postgres", Pooling = false, ApplicationName = databaseName };
        target.Database = databaseName;
        target.NoResetOnClose = false;
        // The producer, inbox and dispatcher connections all derive from this string, so one option reaches all three.
        if (settings.AsyncCommit)
            target.Options = $"{target.Options} -c synchronous_commit=off".TrimStart();
        await using var control = new NpgsqlConnection(admin.ConnectionString);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(settings.RunTimeoutSeconds));

        await control.OpenAsync(limit.Token);
        await ExecuteAsync(control, $"CREATE DATABASE {databaseName}", limit.Token);
        try
        {
            await using var source = NpgsqlDataSource.Create(target.ConnectionString);
            // A new database has no pg_stat_statements view. The library is preloaded, so this only adds the view.
            var statementsNote = await TryStatementsCommandAsync(source, "CREATE EXTENSION IF NOT EXISTS pg_stat_statements", limit.Token);
            var producerCommit = await VerifyPostgresCommitAsync(source, settings.AsyncCommit ? "off" : "on", "producer and inbox", limit.Token);
            await using var dispatchSource = settings.DispatchDataSource == "dedicated" ? CreateDispatchDataSource(target, settings) : null;
            var dispatchCommit = dispatchSource is null ? producerCommit
                : await VerifyPostgresCommitAsync(dispatchSource, settings.AsyncCommit || settings.AsyncDispatchCommit ? "off" : "on",
                    "dispatcher", limit.Token);
            if (settings.WakeMode == "wal") await VerifyWalWakeAsync(source, limit.Token);
            var layout = settings.OutboxLayout == "split" ? OutboxStorageLayout.Split : OutboxStorageLayout.SingleTable;
            var schema = layout == OutboxStorageLayout.Split ? "outbox-split.sql" : "outbox.sql";
            var ddl = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, schema), limit.Token);
            var producerSchema = settings.OneBusinessWritePerTransaction
                ? "CREATE TABLE bench_producer (operation_id uuid PRIMARY KEY, event_count integer NOT NULL, payload_length integer NOT NULL);"
                : "CREATE TABLE bench_producer (message_id uuid PRIMARY KEY, payload_length integer NOT NULL);";
            await using (var setup = source.CreateCommand($"""
                {ddl}
                {producerSchema}

                CREATE TABLE bench_business (message_id uuid PRIMARY KEY, payload_length integer NOT NULL);
                """))
                await setup.ExecuteNonQueryAsync(limit.Token);

            using var wakeLogs = settings.WakeMode is "listen-notify" or "wal"
                ? LoggerFactory.Create(logging => logging.AddSimpleConsole().SetMinimumLevel(LogLevel.Warning)) : null;
            await using var notifyProducer = settings.WakeMode == "listen-notify"
                ? new NpgsqlOutboxNotifier(source, logger: wakeLogs?.CreateLogger<NpgsqlOutboxNotifier>()) : null;
            await using var listenWorker = settings.WakeMode == "listen-notify"
                ? new NpgsqlOutboxNotifier(source, logger: wakeLogs?.CreateLogger<NpgsqlOutboxNotifier>()) : null;
            await using var walWorker = settings.WakeMode == "wal"
                ? new NpgsqlWalOutboxNotifier(target.ConnectionString, layout, logger: wakeLogs?.CreateLogger<NpgsqlWalOutboxNotifier>()) : null;
            var workerWake = (IOutboxNotifier?)listenWorker ?? walWorker;
            // Let the bus establish its listener or replication slot before starting the dispatcher. It still polls during reconnects.
            if (workerWake is not null) await workerWake.WaitAsync(limit.Token);
            var database = new BenchmarkDatabase(source, dispatchSource, workerWake, notifyProducer, layout, dispatchCommit,
                statementsNote, target.ConnectionString);
            var workload = new Workload(serializer, text, fixtureSha256, settings);
            if (settings.SeedRows > 0) await SeedAsync(source, workload, settings, limit.Token);
            try
            {
                await (settings.Broker switch
                {
                    "rabbitmq" or "rabbitmq-amqp10" => RunRabbitAsync(database, workload, settings, databaseName, limit.Token),
                    "jetstream" => RunJetStreamAsync(database, workload, settings, databaseName, limit.Token),
                    _ => RunKafkaAsync(database, workload, settings, databaseName, limit.Token)
                });
            }
            catch (Exception ex) when (settings.Output is not null)
            {
                // The run deadline is this token source; reading it here tells a deadline from a failure that cancelled.
                if (IsEffectFailure(ex) || limit.IsCancellationRequested && workload.Measured.Any(static row => row.AcknowledgedAt == 0))
                    Console.Error.WriteLine($"{EffectMarker}: {ex.GetType().Name}: {ex.Message}");
                await SaveIncompleteReportAsync(workload, settings, databaseName, ex, limit.IsCancellationRequested);
                throw;
            }
        }
        finally
        {
            // The name is generated here and never taken from the connection string.
            await ExecuteAsync(control, $"DROP DATABASE {databaseName} WITH (FORCE)", CancellationToken.None);
        }

        return 0;
    }

    private static NpgsqlDataSource CreateDispatchDataSource(NpgsqlConnectionStringBuilder target, Settings settings)
    {
        var dispatch = new NpgsqlConnectionStringBuilder(target.ConnectionString) { NoResetOnClose = settings.DispatchNoReset };
        if (settings.AsyncDispatchCommit)
            dispatch.Options = $"{dispatch.Options} -c synchronous_commit=off".TrimStart();
        return NpgsqlDataSource.Create(dispatch.ConnectionString);
    }

    private static async Task<string> VerifyPostgresCommitAsync(NpgsqlDataSource source, string expected, string role, CancellationToken ct)
    {
        await using var command = source.CreateCommand("SELECT current_setting('fsync'), current_setting('synchronous_commit')");
        await using var result = await command.ExecuteReaderAsync(ct);
        if (!await result.ReadAsync(ct) || result.GetString(0) != "on" || result.GetString(1) != expected)
            throw new InvalidOperationException($"The benchmark requires PostgreSQL fsync=on and synchronous_commit={expected} for the {role} connection.");
        return result.GetString(1);
    }

    private static async Task VerifyWalWakeAsync(NpgsqlDataSource source, CancellationToken ct)
    {
        await using var command = source.CreateCommand("""
            SELECT current_setting('wal_level') = 'logical'
                AND current_setting('max_wal_senders')::int > 0
                AND current_setting('max_replication_slots')::int > 0
                AND (rolreplication OR rolsuper)
            FROM pg_roles WHERE rolname = current_user
            """);
        if (await command.ExecuteScalarAsync(ct) is not true)
            throw new InvalidOperationException("--wake-mode wal requires wal_level=logical, configured WAL senders and replication slots, and a role with replication access.");
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(ct);
    }

    private static string MakeText(IOutboxSerializer serializer, int targetBytes)
    {
        var entropy = new byte[targetBytes];
        new Random(0xBEEF).NextBytes(entropy);
        var text = Convert.ToBase64String(entropy).Replace('+', '-').Replace('/', '_').TrimEnd('=');
        var length = targetBytes;
        for (var attempt = 0; attempt < 4; attempt++)
        {
            var candidate = text[..length];
            var encoded = serializer.Serialize(new BenchmarkEvent(OutboxMessageIds.New(), candidate)).Content.Length;
            if (encoded == targetBytes)
                return candidate;
            length += targetBytes - encoded;
        }

        throw new InvalidOperationException($"Could not create an encoded event of exactly {targetBytes} bytes.");
    }

    private sealed record BenchmarkDatabase(NpgsqlDataSource Business, NpgsqlDataSource? Dispatcher, IOutboxNotifier? WorkerWake,
        IOutboxNotifier? ProducerWake, OutboxStorageLayout Layout, string DispatchSynchronousCommit, string? StatementsNote,
        string ConnectionString);

    private static async Task MeasureAsync(BenchmarkDatabase database, Workload workload, Settings settings, string resourceName,
        IOutboxPublisher? publisher, Func<IServiceProvider, CancellationToken, Task> receive, CancellationToken ct,
        DirectSender? direct = null, Action<IServiceCollection>? registerPublisher = null, Func<int>? readConnectionsOpened = null,
        string? hangQueue = null)
    {
        var source = database.Business;
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.Logging.AddSimpleConsole();
        PauseLogCapture? pauseLogCapture = null;
        if (settings.DestinationTimeoutMilliseconds > 0)
        {
            pauseLogCapture = new PauseLogCapture();
            builder.Logging.AddProvider(pauseLogCapture);
        }
        builder.Services.AddSingleton(workload.Serializer);
        // The library's startup entry with the settings of this run.
        builder.Logging.AddFilter("Princz.Outbox.Persistence.Npgsql.OutboxSchemaCheck", LogLevel.Information);
        if (publisher is null && registerPublisher is null) builder.Services.AddSingleton(source); // the direct arm: no outbox, no dispatcher, no inbox marker
        else
        {
            if (registerPublisher is not null) registerPublisher(builder.Services);
            else builder.Services.AddSingleton(publisher!);
            ConfigureInbox(builder.Services, source, settings);
            if (database.WorkerWake is { } workerWake) builder.Services.AddSingleton(workerWake);
            builder.Services.AddOutboxStorageLayout(database.Layout);
            builder.Services.AddOutboxCompletion(settings.Completion);
            builder.Services.AddNpgsqlOutboxServices(source, writerMode: settings.OutboxWriter, dispatchDataSource: database.Dispatcher);
            builder.Services.AddOutboxProcessorBackgroundService();
        }
        if (settings.Cleanup)
        {
            builder.Services.AddOutboxCleanupService();
            builder.Services.AddSingleton<IOutboxRetention>(static sp => new TimedRetention((IOutboxRetention)sp.GetRequiredService<IOutboxStore>()));
            builder.Services.Configure<OutboxOptions>(options =>
            {
                options.CleanupInterval = TimeSpan.FromMilliseconds(settings.CleanupIntervalMilliseconds);
                options.ProcessedRetentionDuration = ProcessedRetention;
                options.FailedRetentionDuration = FailedRetention;
                options.InboxRetentionDuration = InboxRetention;
            });
        }
        builder.Services.Configure<OutboxOptions>(options =>
        {
            options.PublishParallelism = settings.PublishParallelism;
            options.ConcurrentBatches = settings.ConcurrentBatches;
            options.BatchSize = settings.BatchSize;
            options.BatchPublish = settings.BatchPublish;
            options.ClaimWithSave = settings.ClaimWithSave;
            options.CommitWithInsert = settings.CommitWithInsert;
            options.PollInterval = TimeSpan.FromMilliseconds(settings.PollMilliseconds);
            if (settings.DestinationTimeoutMilliseconds > 0)
                options.DestinationTimeout = TimeSpan.FromMilliseconds(settings.DestinationTimeoutMilliseconds);
        });
        MessageTypeHelper.Add(HealthyTypeId, typeof(BenchmarkEvent));
        MessageTypeHelper.Add(HangingTypeId, typeof(HangingBenchmarkEvent));

        var host = builder.Build();
        try
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            using var dispatchTrace = settings.DispatchTraceEvery > 0 ? new DispatchTrace(settings.DispatchTraceEvery) : null;
            using var batchSizes = new DispatchBatchSizes();
            using var inboxMetrics = new InboxMetrics();
            var statementsNote = database.StatementsNote;
            await host.StartAsync(stop.Token);
            IsolationMetrics? isolationMetrics = null;
            if (settings.DestinationTimeoutMilliseconds > 0)
            {
                var state = host.Services.GetRequiredService<OutboxDispatchState>();
                if (state.Isolation is not { Running: true })
                    throw new InvalidOperationException("Destination isolation was requested, but OutboxIsolation is not running.");
                var isolatingPublisher = (IOutboxIsolatingPublisher)host.Services.GetRequiredService<IOutboxPublisher>();
                isolationMetrics = new IsolationMetrics(state, isolatingPublisher.GetDestination(HealthyTypeId),
                    hangQueue is null ? null : isolatingPublisher.GetDestination(HangingTypeId));
                pauseLogCapture?.Attach(isolationMetrics.NotifyDestinationPaused);
            }
            var receiver = receive(host.Services, stop.Token);
            long startedAt;
            PgCounters countersBefore;
            ProducerRun producerRun;
            RunSnapshot afterWarmup;
            ScopeBoundary afterDatabaseCheck;
            ScopeBoundary verificationEnd;
            ProducerSampler? sampler = null;
            ProcessMemory? memoryBefore = null, memoryAfter = null;
            PostgresWindow? postgresWindow = null;
            IsolationReport? isolationReport = null;
            object? hangReport = null;
            Task<HangResult>? hangTask = null;
            try
            {
                // Only the in-process arm shares the worker's notifier. Poll and WAL producers send no notification.
                var options = host.Services.GetRequiredService<IOptions<OutboxOptions>>().Value;
                var producer = direct is not null ? null : settings.WakeMode == "in-process" ? host.Services.GetRequiredService<IOutboxUnitOfWorkProvider>()
                    : new NpgsqlOutboxUnitOfWorkProvider(source, workload.Serializer, host.Services.GetRequiredService<TimeProvider>(),
                        database.ProducerWake, settings.OutboxWriter, options.CommitWithInsert, database.Layout,
                        options.MaxIdClockSkew, options.MaxIdAge);
                CommitGroup commit = direct is not null
                    ? (group, _, token) => CommitDirectAsync(source, direct, group, settings, token)
                    : (group, recordStages, token) => CommitGroupAsync(producer!, group, settings.OneBusinessWritePerTransaction, recordStages, token);
                if (settings.ProbeProducerRollback)
                    await ProbeProducerRollbackAsync(source, producer!, workload.All[0].Message.Text, settings, stop.Token);

                if (settings.Warmup > 0)
                {
                    await WaitOrThrowAsync(ProduceWarmupAsync(commit, workload, settings, stop.Token), receiver, stop);
                    await CheckDatabaseAsync(source, workload.Warmup, settings, stop.Token);
                }

                if (settings.ProducerDiagnostics)
                    sampler = ProducerSampler.Open(database.ConnectionString);
                // Only this database's entries, through the run's own connection: the disturbance check counts other clients.
                statementsNote ??= await TryStatementsCommandAsync(source,
                    $"SELECT pg_stat_statements_reset(0, {RunDatabaseOid}, 0)", stop.Token);
                if (workload.WindowOpensAt is { } opens) await WaitForWindowAsync(opens, stop.Token);
                if (settings.Cleanup) memoryBefore = ProcessMemory.AfterFullCollection();
                countersBefore = await ReadPgCountersAsync(source, stop.Token);
                var edge = await ReadWindowEdgeAsync(source, stop.Token);
                // Box-pool and GC counters after the warm-up's database check, or before the measured run without a warm-up.
                afterWarmup = RunSnapshot.Take();
                startedAt = Stopwatch.GetTimestamp();
                sampler?.Start();
                dispatchTrace?.Start();
                batchSizes.Start();
                inboxMetrics.Start();
                isolationMetrics?.Start();
                var measured = ProduceMeasuredAsync(commit, workload, settings, startedAt, stop.Token);
                hangTask = settings.HangDurationSeconds > 0
                    ? new HangController(source, settings, isolationMetrics!).RunAsync(startedAt, stop.Token) : null;
                var window = settings.OfferedRate > 0 ? SampleWindowAsync(source, edge, startedAt, settings, stop.Token) : null;
                await WaitOrThrowAsync(hangTask is null ? measured : WaitWithHangAsync(measured, hangTask, stop), receiver, stop);
                // ProduceMeasuredAsync has taken the load and drain boundaries (review finding 4). Everything from here is
                // verification: the same checks as before, measured as their own scope.
                producerRun = await measured;
                var hangResult = hangTask is null ? null : await hangTask;
                sampler?.Stop();
                batchSizes.Stop();
                inboxMetrics.Stop();
                if (window is not null) postgresWindow = await window;
                if (settings.Cleanup) memoryAfter = ProcessMemory.AfterFullCollection();
                await CheckDatabaseAsync(source, workload.All.Where(static row => row.ProducerCommitAt != 0).ToArray(),
                    settings, stop.Token);
                isolationMetrics?.Stop();
                if (isolationMetrics is not null)
                {
                    var audit = await AuditOutboxStateAsync(source, settings, stop.Token);
                    var activePublisher = host.Services.GetRequiredService<IOutboxPublisher>().GetType().Name;
                    isolationReport = isolationMetrics.Capture(settings, activePublisher, readConnectionsOpened?.Invoke() ?? 0, audit);
                }
                if (hangResult is not null)
                {
                    var admittedMeasured = workload.Measured.Where(static row => row.ProducerCommitAt != 0).ToArray();
                    hangReport = BuildHangReport(admittedMeasured, workload, settings, startedAt, hangResult, isolationMetrics!.PauseEndedAt);
                }
                // The window's end before the scopes were split, kept for the reports' ...IncludingVerification values.
                afterDatabaseCheck = ScopeBoundary.Take();
                if (settings.ProbeInboxReplay)
                    await ProbeInboxReplayAsync(source, host.Services, workload, settings, stop.Token);
                if (settings.ProbeBrokerRedelivery)
                    workload.VerifyBrokerReplay();
                verificationEnd = ScopeBoundary.Take();
            }
            finally
            {
                // Repeats the stops above for a run that failed before them.
                sampler?.Stop();
                batchSizes.Stop();
                inboxMetrics.Stop();
                isolationMetrics?.Stop();
                await stop.CancelAsync();
                if (hangTask is not null)
                {
                    try { await hangTask; }
                    catch (Exception) { /* Restart cleanup already ran in HangController; original failure propagates. */ }
                }
                try { await receiver; }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
                finally
                {
                    if (isolationMetrics is not null) await isolationMetrics.DisposeAsync();
                    using var shutdown = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                    await host.StopAsync(shutdown.Token);
                }
            }

            // The PostgreSQL window is wider than the process scopes: from before the measured start until after the host stopped
            // (load, drain, verification, probes and host shutdown), and MeasureDiskAsync reads the counters after closing the
            // pools and a further pause. Its per-second figures divide by this span. The report says so in postgresDiskScope.
            var loadSeconds = Elapsed(startedAt, Stopwatch.GetTimestamp()) / 1000;
            var disk = await MeasureDiskAsync(database, countersBefore, loadSeconds, settings.Output, ct);
            if (statementsNote is null && settings.Output is not null)
            {
                statementsNote = await SaveStatementsAsync(source, Path.ChangeExtension(settings.Output, ".statements.csv"), ct);
                // The view keeps a fixed number of entries across runs; clearing this run's entries leaves room for the next.
                if (statementsNote is null &&
                    await TryStatementsCommandAsync(source, $"SELECT pg_stat_statements_reset(0, {RunDatabaseOid}, 0)", ct) is not null)
                    statementsNote = "The statements file was written, but clearing this run's pg_stat_statements entries after it failed.";
            }
            var producerDiagnostics = sampler is null ? null : await sampler.WriteAsync(workload, startedAt, settings.Output!, ct);
            await WriteReportAsync(workload, settings, resourceName, startedAt, producerRun, database.DispatchSynchronousCommit,
                dispatchTrace?.Capture(startedAt), disk, new ScopeBoundary(startedAt, afterWarmup),
                afterDatabaseCheck, verificationEnd, batchSizes.Capture(), inboxMetrics.Capture(), statementsNote, producerDiagnostics,
                new RunExtras(postgresWindow, settings.Cleanup ? ((TimedRetention)host.Services.GetRequiredService<IOutboxRetention>()).Capture(startedAt) : null,
                    memoryBefore, memoryAfter, isolationReport, hangReport), ct);
        }
        finally
        {
            if (host is IAsyncDisposable asyncHost) await asyncHost.DisposeAsync();
            else host.Dispose();
        }
    }

    private static async Task WaitWithHangAsync(Task measured, Task<HangResult> hangTask, CancellationTokenSource stop)
    {
        var first = await Task.WhenAny(measured, hangTask);
        if (first == hangTask && hangTask.IsFaulted)
        {
            await stop.CancelAsync();
            try { await measured; }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            await hangTask;
        }
        if (first == measured && !hangTask.IsCompleted)
        {
            await stop.CancelAsync();
            try { await hangTask; }
            catch (Exception) { /* Restart cleanup already ran in HangController; propagate measured outcome. */ }
            await measured;
            throw new InvalidOperationException("Measured workload ended before the planned hang finished.");
        }
        await Task.WhenAll(measured, hangTask);
    }

    private const string RunDatabaseOid = "(SELECT oid FROM pg_database WHERE datname = current_database())";

    // Returns null on success, otherwise the note the report carries instead of the statements file. A connection string
    // without superuser rights can fail to create the extension or to reset it.
    private static async Task<string?> TryStatementsCommandAsync(NpgsqlDataSource source, string sql, CancellationToken ct)
    {
        try
        {
            await using var command = source.CreateCommand(sql);
            await command.ExecuteNonQueryAsync(ct);
            return null;
        }
        catch (PostgresException ex)
        {
            return $"pg_stat_statements unavailable ({ex.SqlState}: {ex.MessageText}); no statements file was written.";
        }
    }

    // One row per statement of the run's database since the reset at the window start. The file follows RFC 4180: CRLF
    // line ends, and the query text quoted with its commas, quotes and line breaks kept.
    private static async Task<string?> SaveStatementsAsync(NpgsqlDataSource source, string path, CancellationToken ct)
    {
        var csv = new StringBuilder("queryId,query,calls,rows,totalExecMs,meanExecMs\r\n");
        try
        {
            await using var command = source.CreateCommand($"""
                SELECT queryid, query, calls, rows, total_exec_time, mean_exec_time FROM pg_stat_statements
                WHERE dbid = {RunDatabaseOid} AND query NOT LIKE '%pg_stat_statements%'
                ORDER BY total_exec_time DESC
                """);
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var queryId = reader.IsDBNull(0) ? "" : reader.GetInt64(0).ToString(CultureInfo.InvariantCulture);
                var query = reader.IsDBNull(1) ? "" : reader.GetString(1);
                csv.Append(CultureInfo.InvariantCulture,
                    $"{queryId},\"{query.Replace("\"", "\"\"")}\",{reader.GetInt64(2)},{reader.GetInt64(3)},{reader.GetDouble(4)},{reader.GetDouble(5)}\r\n");
            }
        }
        catch (PostgresException ex)
        {
            return $"pg_stat_statements unavailable ({ex.SqlState}: {ex.MessageText}); no statements file was written.";
        }

        await File.WriteAllTextAsync(path, csv.ToString(), ct);
        return null;
    }

    private sealed record PgCounters(Dictionary<string, double> Io, long Commits, long NextXid, long OtherClients, long OtherDatabaseWrites);

    // Names and units match the session's result columns: times in milliseconds, rates and the ratio against the wall time
    // from the measured start until the host stopped. WalSyncTimeRatio is the cluster's cumulative WAL sync time over that
    // wall time. Concurrent backends overlap their syncs, so it is a ratio, not a share, and can exceed 1 (review finding 4).
    // Commits includes transactions that wrote nothing: Npgsql's session reset on every reuse of a pooled connection is one.
    // WriteTransactions counts the transaction ids assigned on the server, so only transactions that wrote or locked rows.
    // The last five say whether something outside the run shared the server during its window.
    private sealed record PostgresDisk(double WalSyncs, double WalSyncMs, double WalWrites, double WalWriteMs, double WalBytes,
        long Commits, long WriteTransactions, double WalSyncsPerSecond, double? MsPerWalSync, double? CommitsPerWalSync,
        double? WriteTransactionsPerWalSync, double WalSyncTimeRatio,
        string TrackWalIoTiming, long CheckpointsInWindow, long OtherClients, long OtherDatabaseWrites, bool Disturbed,
        string? DisturbedReason);

    private readonly record struct WindowEdge(long Timed, long Requested, long WalBytes);

    /// <summary>What the server did in one half of the window. A timed checkpoint started because checkpoint_timeout passed, a
    /// requested one because the WAL reached max_wal_size or somebody asked.</summary>
    private sealed record PostgresHalf(long CheckpointsTimed, long CheckpointsRequested, long WalBytes)
    {
        public static PostgresHalf Between(WindowEdge from, WindowEdge to) =>
            new(to.Timed - from.Timed, to.Requested - from.Requested, to.WalBytes - from.WalBytes);
    }

    private sealed record PostgresWindow(PostgresHalf FirstHalf, PostgresHalf SecondHalf, string MaxWalSize, string CheckpointTimeout,
        string CheckpointCompletionTarget);

    /// <summary>What only some runs record; the report shows null for the rest.</summary>
    private sealed record RunExtras(PostgresWindow? Window, CleanupRun[]? Cleanups, ProcessMemory? MemoryBefore, ProcessMemory? MemoryAfter,
        IsolationReport? Isolation = null, object? Hang = null);

    private static async Task<WindowEdge> ReadWindowEdgeAsync(NpgsqlDataSource source, CancellationToken ct)
    {
        await using var command = source.CreateCommand(
            "SELECT num_timed, num_requested, pg_wal_lsn_diff(pg_current_wal_lsn(), '0/0')::bigint FROM pg_stat_checkpointer");
        await using var reader = await command.ExecuteReaderAsync(ct);
        await reader.ReadAsync(ct);
        return new(reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2));
    }

    /// <summary>Reads the server's checkpoints and WAL position in the middle and at the end of a paced window.</summary>
    private static async Task<PostgresWindow> SampleWindowAsync(NpgsqlDataSource source, WindowEdge start, long startedAt, Settings settings,
        CancellationToken ct)
    {
        var window = TimeSpan.FromSeconds((double)settings.Messages / settings.OfferedRate);
        var middle = await AtAsync(window / 2);
        var end = await AtAsync(window);
        await using var show = source.CreateCommand(
            "SELECT current_setting('max_wal_size'), current_setting('checkpoint_timeout'), current_setting('checkpoint_completion_target')");
        await using var reader = await show.ExecuteReaderAsync(ct);
        await reader.ReadAsync(ct);
        return new(PostgresHalf.Between(start, middle), PostgresHalf.Between(middle, end), reader.GetString(0), reader.GetString(1), reader.GetString(2));

        async Task<WindowEdge> AtAsync(TimeSpan offset)
        {
            var left = offset - Stopwatch.GetElapsedTime(startedAt);
            if (left > TimeSpan.Zero) await Task.Delay(left, ct);
            return await ReadWindowEdgeAsync(source, ct);
        }
    }

    private static async Task<PgCounters> ReadPgCountersAsync(NpgsqlDataSource source, CancellationToken ct)
    {
        var io = await PgDiagnostics.SnapshotIoAsync(source);
        // Other clients are client backends outside the run's database, except this process's admin connection, which
        // carries the run's database name as its application name.
        await using var command = source.CreateCommand("""
            SELECT (SELECT xact_commit FROM pg_stat_database WHERE datname = current_database()),
                   pg_snapshot_xmax(pg_current_snapshot())::text::bigint,
                   (SELECT count(*) FROM pg_stat_activity
                    WHERE backend_type = 'client backend' AND pid <> pg_backend_pid()
                      AND datname IS DISTINCT FROM current_database() AND application_name IS DISTINCT FROM current_database()),
                   (SELECT coalesce(sum(tup_inserted + tup_updated + tup_deleted), 0)::bigint FROM pg_stat_database
                    WHERE datname <> current_database())
            """);
        await using var reader = await command.ExecuteReaderAsync(ct);
        await reader.ReadAsync(ct);
        return new PgCounters(io, reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3));
    }

    private static async Task<PostgresDisk> MeasureDiskAsync(BenchmarkDatabase database, PgCounters before, double loadSeconds,
        string? output, CancellationToken ct)
    {
        // Backends publish their cumulative statistics (pg_stat_wal, pg_stat_io, pg_stat_database) up to about a second late,
        // and an idle pooled connection can hold its share until it closes. The host has stopped, so closing the idle pools
        // ends those backends, which flushes their counters on exit. The pause also covers the WAL writer and the checkpointer,
        // which report on their own schedule. Without both, the second snapshot misses the tail of the run.
        database.Business.Clear();
        database.Dispatcher?.Clear();
        await Task.Delay(TimeSpan.FromSeconds(1.5), ct);
        var after = await ReadPgCountersAsync(database.Business, ct);
        if (output is not null)
            await PgDiagnostics.DumpIoDeltaAsync(before.Io, after.Io, Path.ChangeExtension(output, ".pg-io.csv"),
                Path.GetFileNameWithoutExtension(output));
        await using var show = database.Business.CreateCommand("SHOW track_wal_io_timing");
        var timing = (string)(await show.ExecuteScalarAsync(ct))!;

        double Delta(string key) => after.Io.GetValueOrDefault(key) - before.Io.GetValueOrDefault(key);
        var syncs = Delta("wal:wal_sync");
        var syncMs = Delta("wal:wal_sync_time");
        var commits = after.Commits - before.Commits;
        var writes = after.NextXid - before.NextXid;
        // The run's own CREATE DATABASE comes before the first snapshot and its DROP DATABASE after the second, so in a
        // quiet run no other client or other database's write falls inside the window. A checkpoint belongs to the load, so it
        // is counted but does not make a run disturbed (Q22).
        var checkpoints = (long)(Delta("checkpointer:num_timed") + Delta("checkpointer:num_requested"));
        var otherClients = Math.Max(before.OtherClients, after.OtherClients);
        var otherWrites = after.OtherDatabaseWrites - before.OtherDatabaseWrites;
        var reasons = new List<string>();
        if (otherClients > 0) reasons.Add($"{otherClients} other client(s)");
        if (otherWrites > 0) reasons.Add($"{otherWrites} row writes in other databases");
        return new PostgresDisk(syncs, syncMs, Delta("wal:wal_write"), Delta("wal:wal_write_time"), Delta("wal:wal_bytes"), commits,
            writes, syncs / loadSeconds, syncs > 0 ? syncMs / syncs : null, syncs > 0 ? commits / syncs : null,
            syncs > 0 ? writes / syncs : null, syncMs / 1000 / loadSeconds, timing, checkpoints, otherClients, otherWrites, reasons.Count > 0, reasons.Count > 0 ? string.Join("; ", reasons) : null);
    }

    private static async Task WaitOrThrowAsync(Task producer, Task receiver, CancellationTokenSource stop)
    {
        if (await Task.WhenAny(producer, receiver) == producer)
        {
            await producer;
            return;
        }

        await stop.CancelAsync();
        try { await producer; }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        await receiver;
        throw new InvalidOperationException("The consumer stopped before receiving the expected messages.");
    }

    private static async Task CheckDatabaseAsync(NpgsqlDataSource source, Observation[] rows, Settings settings, CancellationToken ct)
    {
        var ids = rows.Select(static row => row.Message.OutboxMessageId).ToArray();
        var operationIds = settings.OneBusinessWritePerTransaction ? rows.Select(static row => row.ProducerOperationId).ToArray() : null;
        var expectedProducerRows = operationIds?.Distinct().Count() ?? rows.Length;
        var producerEvents = settings.OneBusinessWritePerTransaction ? """
            SELECT e.message_id, p.payload_length
            FROM (SELECT message_id, operation_id, count(*) OVER (PARTITION BY operation_id) AS event_count
                  FROM unnest($1::uuid[], $3::uuid[]) AS expected(message_id, operation_id)) e
            JOIN bench_producer p ON p.operation_id = e.operation_id AND p.event_count = e.event_count
            """ : "SELECT message_id, payload_length FROM bench_producer";
        // Wait for the worker's outcome save after the last delivery. These checks are outside the measured path.
        var split = settings.OutboxLayout == "split";
        var stateTable = split ? "outbox.outbox_message_state" : "outbox.outbox_messages";
        var records = split ? "outbox.outbox_message_records" : stateTable;
        var deleted = $"NOT EXISTS (SELECT 1 FROM {stateTable} o WHERE o.id = b.message_id)";
        if (split) deleted += $" AND NOT EXISTS (SELECT 1 FROM {records} r WHERE r.id = b.message_id)";
        var marked = $"EXISTS (SELECT 1 FROM {stateTable} o WHERE o.id = b.message_id AND o.processed_on_utc IS NOT NULL)";
        var completion = settings.Completion switch
        {
            OutboxCompletion.DeleteMessage => deleted,
            OutboxCompletion.DeleteInline => $"""
                ({deleted}) OR ({marked} AND EXISTS
                    (SELECT 1 FROM {records} r WHERE r.id = b.message_id AND pg_column_size(r.content) > 2000))
                """,
            _ when split => $"{marked} AND EXISTS (SELECT 1 FROM {records} r WHERE r.id = b.message_id)",
            _ => marked
        };
        // The empty-handler control still has to reconcile every producer ID, inbox marker and outbox outcome.
        var businessJoin = settings.EmptyHandler ? "" :
            "JOIN bench_business c ON c.message_id = b.message_id AND c.payload_length = b.payload_length";
        // The direct arm has no inbox marker and no outbox row to reconcile.
        var outboxJoin = settings.Direct ? "WHERE b.message_id = ANY($1)" : $"""
            JOIN outbox.inbox_messages i ON i.message_id = b.message_id AND i.consumer_id = $2
                    WHERE b.message_id = ANY($1) AND ({completion})
            """;
        await using var check = source.CreateCommand($"""
            SELECT (SELECT count(*) FROM bench_producer),
                   (SELECT count(*) FROM bench_business),
                   (SELECT count(*) FROM outbox.inbox_messages WHERE consumer_id = $2),
                   (SELECT count(*) FROM ({producerEvents}) b
                    {businessJoin}
                    {outboxJoin})
            """);
        check.CommandTimeout = 0; // the run's own limit ends it; a soak checks a million rows
        check.Parameters.Add(new NpgsqlParameter<Guid[]> { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid, TypedValue = ids });
        check.Parameters.Add(new NpgsqlParameter<int> { NpgsqlDbType = NpgsqlDbType.Integer, TypedValue = ConsumerId });
        if (operationIds is not null)
            check.Parameters.Add(new NpgsqlParameter<Guid[]> { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid, TypedValue = operationIds });
        var reconciled = -1L;
        try
        {
            while (true)
            {
                await using (var reader = await check.ExecuteReaderAsync(ct))
                {
                    if (!await reader.ReadAsync(ct) || reader.GetInt64(0) != expectedProducerRows
                        || reader.GetInt64(1) != (settings.EmptyHandler ? 0 : rows.Length) || reader.GetInt64(2) != (settings.Direct ? 0 : rows.Length))
                        throw new EffectException("The producer, inbox and business row counts did not match the committed cohort.");
                    reconciled = reader.GetInt64(3);
                    if (reconciled == rows.Length)
                        return;
                }

                await Task.Delay(TimeSpan.FromMilliseconds(20), ct);
            }
        }
        catch (OperationCanceledException ex) when (reconciled >= 0)
        {
            // The rows stayed wrong until the run's deadline: an effect that was lost or never finished.
            throw new EffectException($"The run ended while {reconciled} of {rows.Length} events had all their rows.", ex);
        }
    }

    private static double Elapsed(long start, long end) => Stopwatch.GetElapsedTime(start, end).TotalMilliseconds;

    private static double Percentile(double[] sorted, double p) => sorted[(int)Math.Ceiling(sorted.Length * p) - 1];

    private sealed class Observation(BenchmarkEvent message, bool measured, bool isHanging = false)
    {
        public BenchmarkEvent Message { get; set; } = message;
        public bool Measured { get; } = measured;
        public bool IsHanging { get; } = isHanging;
        public long ScheduledAt;
        public long OfferedAt;
        public long ProducerAdmittedAt;
        public long InsertStartedAt;
        public long ProducerCommitAt;
        public Guid ProducerOperationId;
        /// <summary>Set on the first row of a committed measured group, and only with --producer-diagnostics 1.</summary>
        public ProducerStages? Stages;
        public long BrokerReceivedAt;
        public long DecodeFinishedAt;
        public long WorkerDequeuedAt;
        public long FirstHandlerAt;
        public long BusinessCommitAt;
        public long AcknowledgedAt;
        public int HandlerAttempts;

        public void EnterHandler()
        {
            Interlocked.CompareExchange(ref FirstHandlerAt, Stopwatch.GetTimestamp(), 0);
            Interlocked.Increment(ref HandlerAttempts);
        }
    }

    /// <summary>The harness's own payload check of the measured deliveries: its calls, decoded body bytes, calls for a message
    /// already validated, and the bytes it allocated on the threads that ran it.</summary>
    private readonly record struct PayloadValidation(long Calls, long DecodedBodyBytes, long Repeats, long AllocatedBytes)
    {
        public double? AllocatedBytesPerCall => Calls == 0 ? null : (double)AllocatedBytes / Calls;
    }

    private sealed class Workload
    {
        private readonly ConcurrentDictionary<Guid, Observation> _expected;
        private readonly Settings _settings;
        private readonly Lock _ackLock = new();
        private int _warmupAcks;
        private int _measuredAcks;
        // Both only change under _ackLock. A call is added whole and a settlement copies the sum, so a copy never holds part
        // of a call, nor a call that finished after the settlement.
        private PayloadValidation _validated;
        private PayloadValidation _validatedAtLatestAck;
        private int _healthyRepeats;
        private int _hangingRepeats;
        private int _healthyRepeatsAtLatestAck;
        private int _hangingRepeatsAtLatestAck;
        private int _expectedMeasuredAcks = -1;
        private Observation? _brokerReplayRow;
        private int _brokerReplayHandlerAttempts;
        private int _brokerReplayObserved;
        public IOutboxSerializer Serializer { get; }
        public string? FixtureSha256 { get; }
        /// <summary>When the measured window must open, set with --seed-rows.</summary>
        public DateTime? WindowOpensAt { get; set; }
        public string ContentType => Serializer.GetContentType(Serializer.Format);
        public int Bytes => _settings.Bytes;
        public Observation[] Warmup { get; }
        public Observation[] Measured { get; }
        public Observation[] All { get; }
        public int[] InboxGroupSizes { get; }
        public TaskCompletionSource WarmupDone { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource MeasuredDone { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int DuplicateDeliveriesObservedThroughLastAck { get; private set; }
        public int HealthyDuplicatesThroughLastAck { get; private set; }
        public int HangingDuplicatesThroughLastAck { get; private set; }
        public PayloadValidation? ValidationThroughLastAck { get; private set; }

        public Workload(IOutboxSerializer serializer, string messageText, string? fixtureSha256, Settings settings)
        {
            _settings = settings;
            Serializer = serializer;
            FixtureSha256 = fixtureSha256;
            InboxGroupSizes = new int[settings.InboxBatch + 1];
            var share = settings.HangSharePercent;
            bool IsHangingIndex(int position) => share > 0 && ((position + 1) * share) / 100 > (position * share) / 100;
            All = [.. Enumerable.Range(0, settings.Warmup + settings.Messages).Select(index =>
            {
                var measured = index >= settings.Warmup;
                var position = measured ? index - settings.Warmup : index;
                // Warmup uses both queues evenly enough to open and warm every publisher channel before the hang starts.
                var hanging = share > 0 && (measured ? IsHangingIndex(position) : position % 2 == 1);
                return new Observation(new BenchmarkEvent(OutboxMessageIds.New(), messageText), measured, hanging);
            })];
            Warmup = All[..settings.Warmup];
            Measured = All[settings.Warmup..];
            // Sized for every event up front, so adding at admission never grows the map during the measured run.
            _expected = new(Environment.ProcessorCount, All.Length);
            // A paced run adds each measured event at its admission (Admit), so both id modes do the same map work there.
            foreach (var row in settings.OfferedRate > 0 ? Warmup : All)
                _expected[row.Message.OutboxMessageId] = row;
        }

        /// <summary>A paced run makes its offered group known to the payload check here. With --event-ids admitted each event
        /// first gets a new id, so the id carries the time its request was admitted, as an application's id does. Ids made
        /// before the warm-up are old after about 10 s, and the dispatcher then searches without its shortcut (Q7, Q22).
        /// --event-ids upfront keeps them; the two modes differ only in where the id comes from.</summary>
        public void Admit(Observation[] group)
        {
            foreach (var row in group)
            {
                // Once per event: a group offered again after a failure keeps its ids, as an application's retry must.
                if (_settings.EventIds == "admitted" && !_expected.ContainsKey(row.Message.OutboxMessageId))
                    row.Message = row.Message with { OutboxMessageId = OutboxMessageIds.New() };
                // Consumers read the map while the schedule runs, hence a concurrent one.
                _expected[row.Message.OutboxMessageId] = row;
            }
        }

        public Observation? Find(Guid id) => _expected.GetValueOrDefault(id);

        public Observation Validate(Guid transportId, string? contentType, ReadOnlyMemory<byte> body)
        {
            var received = Stopwatch.GetTimestamp();
            // Validation never awaits, so this thread's counter covers it exactly and nothing else.
            var allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
            if (!_expected.TryGetValue(transportId, out var row) || contentType != ContentType || body.Length != Bytes)
                throw new EffectException($"Unexpected broker delivery {transportId} ({contentType}, {body.Length} bytes).");
            object? decodedEvent;
            try
            {
                var targetType = row.IsHanging ? typeof(HangingBenchmarkEvent) : typeof(BenchmarkEvent);
                decodedEvent = Serializer.DeserializeMemory(body, targetType, Serializer.Format, OutboxContentEncoding.None);
            }
            catch (Exception ex) { throw new EffectException($"Delivered payload of the event {transportId} cannot be read.", ex); }
            var matches = decodedEvent switch
            {
                HangingBenchmarkEvent hanging when row.IsHanging =>
                    hanging.OutboxMessageId == row.Message.OutboxMessageId && hanging.Text == row.Message.Text,
                BenchmarkEvent healthy when !row.IsHanging => healthy == row.Message,
                _ => false
            };
            if (!matches)
                throw new EffectException($"Delivered payload does not match the event {transportId}.");
            var allocated = GC.GetAllocatedBytesForCurrentThread() - allocatedBefore;
            var decoded = Stopwatch.GetTimestamp();
            bool repeat;
            // The decoding stays outside: consumers only wait here for the few assignments, which is the cost of observing them.
            lock (_ackLock)
            {
                repeat = row.BrokerReceivedAt != 0;
                if (!repeat)
                {
                    row.BrokerReceivedAt = received;
                    row.DecodeFinishedAt = decoded;
                }

                if (row.Measured)
                {
                    _validated = new PayloadValidation(_validated.Calls + 1, _validated.DecodedBodyBytes + body.Length,
                        _validated.Repeats + (repeat ? 1 : 0), _validated.AllocatedBytes + allocated);
                    if (repeat)
                    {
                        if (row.IsHanging) _hangingRepeats++;
                        else _healthyRepeats++;
                    }
                }
            }

            if (repeat && ReferenceEquals(row, Volatile.Read(ref _brokerReplayRow)))
                Interlocked.Increment(ref _brokerReplayObserved);
            return row;
        }

        public bool TryRequestBrokerReplay(Observation row)
        {
            if (!_settings.ProbeBrokerRedelivery || !row.Measured
                || Interlocked.CompareExchange(ref _brokerReplayRow, row, null) is not null)
                return false;
            _brokerReplayHandlerAttempts = Volatile.Read(ref row.HandlerAttempts);
            return true;
        }

        public void VerifyBrokerReplay()
        {
            var row = Volatile.Read(ref _brokerReplayRow);
            if (row is null || _brokerReplayObserved == 0 || row.HandlerAttempts != _brokerReplayHandlerAttempts)
                throw new EffectException("The broker redelivery probe failed to replay a committed delivery without re-entering the handler.");
        }

        public Task HandleAsync(IServiceProvider services, IReadOnlyList<Observation> group, CancellationToken ct)
        {
            if (group[0].Measured)
                Interlocked.Increment(ref InboxGroupSizes[group.Count]);
            if (_settings.Direct)
                return HandleDirectAsync(services.GetRequiredService<NpgsqlDataSource>(), group, ct);
            return _settings.Inbox == "npgsql"
                ? HandleGroupAsync(services.GetRequiredService<IInboxRepository>(), group, ct)
                : HandleScopedAsync(services, group, ct);
        }

        public Task ReplayAsync(IServiceProvider services, Observation row, CancellationToken ct) =>
            _settings.Inbox == "npgsql"
                ? HandleGroupAsync(services.GetRequiredService<IInboxRepository>(), [row], ct)
                : HandleScopedAsync(services, [row], ct);

        public async Task ProbeGroupAsync(IServiceProvider services, IReadOnlyList<Observation> rows, CancellationToken ct)
        {
            await using var scope = services.CreateAsyncScope();
            await ProcessBatchAsync(scope.ServiceProvider.GetRequiredService<IInboxRepository>(), rows, ct);
        }

        private async Task HandleScopedAsync(IServiceProvider services, IReadOnlyList<Observation> group, CancellationToken ct)
        {
            await using var scope = services.CreateAsyncScope();
            await HandleGroupAsync(scope.ServiceProvider.GetRequiredService<IInboxRepository>(), group, ct);
        }

        private Task HandleGroupAsync(IInboxRepository inbox, IReadOnlyList<Observation> group, CancellationToken ct) =>
            _settings.InboxBatch == 1 ? ProcessAsync(inbox, group[0], ct) : ProcessBatchAsync(inbox, group, ct);

        private async Task ProcessAsync(IInboxRepository inbox, Observation row, CancellationToken ct)
        {
            var handled = false;
            await InboxProcessor.ProcessAsync(inbox, row.Message.OutboxMessageId, ConsumerId,
                (observation, session, token) =>
                {
                    observation.EnterHandler();
                    handled = true;
                    return WriteInboxBusinessAsync(session, observation.Message, _settings, token);
                }, row, NullLogger.Instance, ct);
            if (handled)
                Interlocked.CompareExchange(ref row.BusinessCommitAt, Stopwatch.GetTimestamp(), 0);
        }

        private async Task ProcessBatchAsync(IInboxRepository inbox, IReadOnlyList<Observation> deliveries, CancellationToken ct)
        {
            IReadOnlySet<Guid>? handled = null;
            await InboxProcessor.ProcessBatchAsync(inbox, [.. deliveries.Select(static row => row.Message.OutboxMessageId)], ConsumerId,
                async (rows, session, token) =>
                {
                    handled = session.NewMessageIds;
                    var remaining = handled.Count < rows.Count ? new HashSet<Guid>(handled) : null;
                    var group = _settings.OneInboxWritePerGroup ? new List<BenchmarkEvent>(handled.Count) : null;
                    foreach (var row in rows)
                    {
                        var id = row.Message.OutboxMessageId;
                        if (remaining is null ? !handled.Contains(id) : !remaining.Remove(id))
                            continue;
                        row.EnterHandler();
                        if (group is null) await WriteInboxBusinessAsync(session, row.Message, _settings, token);
                        else group.Add(row.Message);
                    }
                    if (group is not null) await WriteInboxBusinessGroupAsync(session, group, token);
                }, deliveries, ct);
            if (handled is null)
                return;

            var committed = Stopwatch.GetTimestamp();
            foreach (var row in deliveries)
            {
                if (handled.Contains(row.Message.OutboxMessageId))
                    Interlocked.CompareExchange(ref row.BusinessCommitAt, committed, 0);
            }
        }

        public void ExpectMeasuredAcks(int admitted)
        {
            lock (_ackLock)
            {
                _expectedMeasuredAcks = admitted;
                FinishMeasuredIfReady();
            }
        }

        public void Acknowledged(Observation row)
        {
            lock (_ackLock)
            {
                if (row.AcknowledgedAt != 0)
                    return;
                row.AcknowledgedAt = Stopwatch.GetTimestamp();
                if (row.Measured)
                {
                    _measuredAcks++;
                    _validatedAtLatestAck = _validated;
                    _healthyRepeatsAtLatestAck = _healthyRepeats;
                    _hangingRepeatsAtLatestAck = _hangingRepeats;
                    FinishMeasuredIfReady();
                }
                else if (++_warmupAcks == Warmup.Length)
                    WarmupDone.TrySetResult();
            }
        }

        private void FinishMeasuredIfReady()
        {
            if (_measuredAcks != _expectedMeasuredAcks)
                return;
            // A paced producer can announce the admitted count after the last settlement. The copy still ends at that settlement.
            DuplicateDeliveriesObservedThroughLastAck = (int)_validatedAtLatestAck.Calls - _measuredAcks;
            HealthyDuplicatesThroughLastAck = _healthyRepeatsAtLatestAck;
            HangingDuplicatesThroughLastAck = _hangingRepeatsAtLatestAck;
            ValidationThroughLastAck = _validatedAtLatestAck;
            MeasuredDone.TrySetResult();
        }
    }
}

// Public so MessagePack's contractless resolver can use the same event shape as JSON.
public sealed record BenchmarkEvent(Guid OutboxMessageId, string Text) : IOutboxEvent;

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(BenchmarkEvent))]
[JsonSerializable(typeof(HangingBenchmarkEvent))]
internal partial class BenchmarkJsonContext : JsonSerializerContext;
