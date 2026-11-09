using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Npgsql;
using NpgsqlTypes;
using Outbox.Tuning;
using Princz.Outbox.Outbox.BackgroundService;
using Princz.Outbox.Outbox.Storage;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace Outbox.StreamingComparison;

internal static class ComparisonProgram
{
    private const int TypeId = 9103;
    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(2);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public static async Task Main(string[] args)
    {
        string Arg(string name, string fallback) => Array.IndexOf(args, name) is var i && i >= 0 ? args[i + 1] : fallback;
        var mode = Arg("--mode", "batch");
        var publishMode = Arg("--publisher", "noop");
        var batchSize = int.Parse(Arg("--batch", "100"));
        var bytes = int.Parse(Arg("--bytes", "8192"));
        var iterations = int.Parse(Arg("--iterations", "20"));
        var warmups = int.Parse(Arg("--warmups", "10"));
        var sample = int.Parse(Arg("--sample", "0"));
        var checkOnly = args.Contains("--check-only");
        var output = Path.GetFullPath(Arg("--output", "artifacts/streaming-comparison/result.json"));
        if (mode is not ("batch" or "paired-full" or "incremental") || publishMode is not ("noop" or "rabbitmq")) throw new ArgumentException("Unknown mode/publisher");
        if (batchSize is < 1 or > 1000 || bytes is < 1 or > 131072 || iterations <= 0 || warmups < 0) throw new ArgumentOutOfRangeException(nameof(args));
        var raw = Environment.GetEnvironmentVariable("OUTBOX_STREAMING_CONNECTION") ?? "Host=127.0.0.1;Port=55432;Database=outbox_streaming;Username=postgres;Password=outbox_compare";
        if (new NpgsqlConnectionStringBuilder(raw).Database?.StartsWith("outbox_streaming", StringComparison.Ordinal) != true)
            throw new InvalidOperationException("Use a dedicated outbox_streaming-prefixed database; this harness truncates its outbox rows");
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        var applicationName = "outbox-stream-" + Guid.NewGuid().ToString("N")[..12];
        await using var admin = NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(raw)
        { MaxPoolSize = 1, ApplicationName = applicationName + "-observer", Multiplexing = false }.ConnectionString);
        var database = await TuningDatabase.Prepare(admin, TypeId);
        await using var source = NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(raw)
        { MaxPoolSize = 1, ApplicationName = applicationName, Multiplexing = false, MaxAutoPrepare = 0 }.ConnectionString);
        var payload = new byte[bytes];
        new Random(3919).NextBytes(payload); // Incompressible bytes isolate payload reading from serialization/compression.
        var expectedIds = Enumerable.Range(0, batchSize).Select(_ => Guid.NewGuid()).ToArray();
        var expectedSet = expectedIds.ToHashSet();
        var completionIds = new Guid[batchSize];
        var seen = new HashSet<Guid>(batchSize);
        var token = applicationName + "/owner";
        await Seed(admin, expectedIds, payload);
        await using var core = new NpgsqlPooledOutboxStore(source);
        using var incremental = new IncrementalClaimReader(source);
        var checks = await Checks(admin, source, core, incremental, expectedIds, payload, token);
        await using var broker = publishMode == "rabbitmq" ? await Broker.Create(payload, expectedSet) : null;
        var observations = new List<Observation>(iterations);
        using var process = Process.GetCurrentProcess();
        await Reset(admin);
        await RunCycle(validateBytes: true);
        await VerifyDatabase(admin, batchSize);
        checks.Add("cold-identity-type-retry-full-payload-and-completion");
        for (var i = 0; i < warmups; i++)
        {
            await Reset(admin);
            await RunCycle(validateBytes: false);
        }
        var afterWarm = Snapshot();
        if (!checkOnly)
        {
            for (var i = 0; i < iterations; i++)
            {
                await Reset(admin);
                process.Refresh();
                var cpuBefore = process.TotalProcessorTime;
                var allocatedBefore = GC.GetTotalAllocatedBytes(true);
                var start = Stopwatch.GetTimestamp();
                var cycle = await RunCycle(validateBytes: false);
                var elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                var allocated = GC.GetTotalAllocatedBytes(true) - allocatedBefore;
                process.Refresh();
                observations.Add(new(i, elapsed, allocated, (process.TotalProcessorTime - cpuBefore).TotalMilliseconds,
                    cycle.FirstPublishStartMilliseconds, cycle.FirstConfirmedMilliseconds, cycle.PeakPayloadBytes,
                    cycle.DatabaseReadScopeMilliseconds));
                await VerifyDatabase(admin, batchSize);
            }
        }
        await Reset(admin);
        await RunCycle(validateBytes: true);
        await VerifyDatabase(admin, batchSize);
        checks.Add("post-measure-identity-type-retry-full-payload-and-completion;all-rows-processed-no-locks");
        var afterMeasure = Snapshot();
        var elapsedTotal = observations.Sum(x => x.Milliseconds);
        var messageCount = observations.Count * batchSize;
        var times = observations.Select(x => x.Milliseconds).Order().ToArray();
        var result = new
        {
            mode, publisher = publishMode, batchSize, payloadBytes = bytes, sample, iterations = observations.Count, warmups, checks, observations,
            messagesPerSecond = messageCount == 0 ? (double?)null : messageCount / (elapsedTotal / 1000),
            allocatedBytesPerMessage = messageCount == 0 ? (double?)null : observations.Sum(x => x.AllocatedBytes) / (double)messageCount,
            cpuMillisecondsPerMessage = messageCount == 0 ? (double?)null : observations.Sum(x => x.CpuMilliseconds) / messageCount,
            medianCycleMilliseconds = Percentile(times, .5), p95CycleMilliseconds = Percentile(times, .95),
            medianFirstPublishStartMilliseconds = Percentile(observations.Select(x => x.FirstPublishStartMilliseconds).Order().ToArray(), .5),
            medianFirstConfirmedMilliseconds = Percentile(observations.Select(x => x.FirstConfirmedMilliseconds).Order().ToArray(), .5),
            maxOwnedPayloadBytes = observations.Count == 0 ? 0 : observations.Max(x => x.PeakPayloadBytes),
            medianDatabaseReadScopeMilliseconds = Percentile(observations.Select(x => x.DatabaseReadScopeMilliseconds).Order().ToArray(), .5),
            afterWarm, afterMeasure, database, runtime = RuntimeInformation.FrameworkDescription, processorCount = Environment.ProcessorCount,
            sharedArrayPoolMaxArraysPerPartition = Environment.GetEnvironmentVariable("DOTNET_SYSTEM_BUFFERS_SHAREDARRAYPOOL_MAXARRAYSPERPARTITION") ?? "runtime-default",
            assemblyHashes = new[] { typeof(ComparisonProgram).Assembly, typeof(NpgsqlOutboxStore).Assembly, typeof(NpgsqlConnection).Assembly, typeof(ConnectionFactory).Assembly }
                .ToDictionary(a => Path.GetFileName(a.Location), a => Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(a.Location)))),
            limits = "Single sequential publication lane in both modes. Current production ClaimAsync versus benchmark-only committed ID claim + token/ID-fenced IAsyncEnumerable SELECT. Both explicitly prepare typed commands, await publication, close readers before fenced completion, and use the same completion buffer. Seed/reset/verification are outside counters. Payloads are seeded once, deterministic random bytes, no producer serialization/compression in scope. Rabbit mode uses durable classic queue, persistent mandatory confirmed publishing, single-channel consumer full-byte/ID verification and manual ACK; consumer allocations are included in whole-process counters. Noop is a synchronously completed ValueTask isolating reader overhead. Live rented payload bytes exclude descriptors, completion IDs, Npgsql internal buffers, broker memory and retained pool buffers; process snapshots include the whole process. Read scope is pool acquisition through reader/connection disposal, not an exact server active-connection trace; incremental includes broker backpressure while SELECT reader stays open. Claim lease is two minutes, each cycle is cancelled after 30 seconds, no lease renewal implemented in this benchmark. Guarding expiry does not protect an in-flight publish; this is not a production streaming store. Three or more fresh processes should be independent replication units; iteration percentiles are diagnostic, not reliable tail estimates."
        };
        await File.WriteAllTextAsync(output, JsonSerializer.Serialize(result, Json));
        Console.WriteLine($"{mode}/{publishMode} b{batchSize} bytes{bytes}: {observations.Count} observations, {checks.Count} check groups passed");

        async ValueTask<Cycle> RunCycle(bool validateBytes)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var ct = timeout.Token;
            broker?.Reset();
            incremental.ResetMetrics();
            seen.Clear();
            var started = Stopwatch.GetTimestamp();
            var firstStart = 0d;
            var firstConfirmed = 0d;
            var peak = 0L;
            var readScope = 0d;
            var count = 0;
            var claimed = 0;
            var completed = false;
            try
            {
                if (mode == "batch")
                {
                    var readStarted = Stopwatch.GetTimestamp();
                    using var batch = await core.ClaimAsync(batchSize, token, Lease, ct);
                    readScope = Stopwatch.GetElapsedTime(readStarted).TotalMilliseconds;
                    claimed = batch.Count;
                    for (var i = 0; i < batch.Count; i++)
                    {
                        completionIds[i] = batch[i].Id;
                        if (!MemoryMarshal.TryGetArray(batch[i].Content, out var segment)) throw new Exception("Expected pooled payload");
                        peak += segment.Array!.Length;
                    }
                    for (var i = 0; i < batch.Count; i++) await Publish(batch[i]);
                }
                else if (mode == "paired-full")
                {
                    claimed = await incremental.ClaimIdsAsync(completionIds, token, Lease, ct);
                    using var batch = await incremental.ReadFullBatchAsync(completionIds.AsMemory(0, claimed), token, ct);
                    readScope = incremental.MetadataReadScopeMilliseconds + incremental.PayloadReadScopeMilliseconds;
                    for (var i = 0; i < batch.Count; i++)
                    {
                        if (!MemoryMarshal.TryGetArray(batch[i].Content, out var segment)) throw new Exception("Expected pooled payload");
                        peak += segment.Array!.Length;
                    }
                    for (var i = 0; i < batch.Count; i++)
                    {
                        incremental.EnsureLeaseNotExpired();
                        await Publish(batch[i]);
                    }
                }
                else
                {
                    claimed = await incremental.ClaimIdsAsync(completionIds, token, Lease, ct);
                    await foreach (var item in incremental.ReadClaimedAsync(completionIds.AsMemory(0, claimed), token, ct))
                    {
                        incremental.EnsureLeaseNotExpired();
                        await Publish(item);
                    }
                    if (incremental.OutstandingPayloadBytes != 0 || incremental.ActiveReaders != 0 || incremental.PayloadRents != incremental.PayloadReturns)
                        throw new Exception("Streaming resource leak");
                    peak = incremental.PeakPayloadBytes;
                    readScope = incremental.MetadataReadScopeMilliseconds + incremental.PayloadReadScopeMilliseconds;
                }
                if (claimed != batchSize || count != claimed || seen.Count != claimed) throw new Exception("Claim/read identity count mismatch");
                if (await core.CompleteAsync(completionIds.AsMemory(0, claimed), token, ct) != claimed) throw new Exception("Completion affected-row count mismatch");
                completed = true;
                if (broker is not null) await broker.Wait(ct);
                return new(firstStart, firstConfirmed, peak, readScope);
            }
            finally
            {
                // Including publisher/cancellation failures: release every claimed ID, even rows not yet yielded.
                if (!completed && claimed != 0) await core.ReleaseAsync(completionIds.AsMemory(0, claimed), token, CancellationToken.None);
            }

            async ValueTask Publish(OutboxLeasedMessage item)
            {
                if (!expectedSet.Contains(item.Id) || !seen.Add(item.Id) || item.TypeId != TypeId || item.RetryCount != 0)
                    throw new Exception("Unexpected/duplicate identity or metadata");
                if (validateBytes && !item.Content.Span.SequenceEqual(payload)) throw new Exception("Payload mismatch");
                if (Stopwatch.GetElapsedTime(started) >= Lease) throw new InvalidOperationException("Claim expired");
                if (count == 0) firstStart = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                if (broker is not null) await broker.Publisher.PublishAsync(item, ct);
                if (count++ == 0) firstConfirmed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            }
        }
    }

    private static async Task<List<string>> Checks(NpgsqlDataSource admin, NpgsqlDataSource source, NpgsqlOutboxStore core,
        IncrementalClaimReader incremental, Guid[] expectedIds, byte[] payload, string token)
    {
        var checks = new List<string>();
        var ids = new Guid[expectedIds.Length];
        await Reset(admin);
        using (var cancellation = new CancellationTokenSource())
        {
            cancellation.Cancel();
            try { await incremental.ClaimIdsAsync(ids, token, Lease, cancellation.Token); throw new Exception("Precancelled claim succeeded"); }
            catch (OperationCanceledException) { }
        }
        checks.Add("pre-cancelled-claim");
        await Reset(admin);
        var claimed = await incremental.ClaimIdsAsync(ids, token, Lease);
        if (claimed != ids.Length) throw new Exception("Claim metadata count");
        // Separate physical observer connection proves ownership committed before any payload can be published.
        await using (var command = admin.CreateCommand("SELECT count(*) FROM outbox.outbox_messages WHERE locked_by=$1 AND leased_until>clock_timestamp()"))
        {
            command.Parameters.AddWithValue(token);
            if ((long)(await command.ExecuteScalarAsync())! != claimed) throw new Exception("Claim was not visible/committed before yield");
        }
        checks.Add("ownership-visible-on-other-connection-before-first-yield");
        incremental.ResetMetrics();
        var seen = new HashSet<Guid>();
        await foreach (var item in incremental.ReadClaimedAsync(ids.AsMemory(0, claimed), token))
        {
            if (!seen.Add(item.Id) || !expectedIds.Contains(item.Id) || item.TypeId != TypeId || item.RetryCount != 0 || !item.Content.Span.SequenceEqual(payload))
                throw new Exception("Streaming full bytes/identity mismatch");
        }
        if (seen.Count != claimed || incremental.PayloadRents != claimed || incremental.PayloadReturns != claimed || incremental.OutstandingPayloadBytes != 0 || incremental.ActiveReaders != 0)
            throw new Exception("Streaming ownership/count mismatch");
        if (await core.CompleteAsync(ids, token + "/wrong") != 0 || await core.CompleteAsync(ids, token) != claimed) throw new Exception("Completion fence broken");
        checks.Add("exact-id-type-retry-full-bytes-one-rent-return-per-row;wrong-token-zero-completion");
        await Reset(admin);
        claimed = await incremental.ClaimIdsAsync(ids, token, Lease);
        incremental.ResetMetrics();
        await foreach (var _ in incremental.ReadClaimedAsync(ids, token)) break;
        AssertReleased();
        using (var reuseTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(3)))
        {
            // The source pool has exactly one slot, so a leaked logical connection cannot
            // be hidden by spare capacity. The observer uses a separate pool.
            await using var reusable = await source.OpenConnectionAsync(reuseTimeout.Token);
            await using var command = new NpgsqlCommand("SELECT 1", reusable);
            if ((int)(await command.ExecuteScalarAsync(reuseTimeout.Token))! != 1) throw new Exception("Connection not reusable after early disposal");
        }
        if (await core.ReleaseAsync(ids, token) != claimed) throw new Exception("Early break did not release all claims");
        checks.Add("early-break-returns-payload-closes-reader-connection-reusable-releases-all-claims");
        await Reset(admin);
        claimed = await incremental.ClaimIdsAsync(ids, token, Lease);
        using (var cancellation = new CancellationTokenSource())
        {
            try
            {
                await foreach (var _ in incremental.ReadClaimedAsync(ids, token, cancellation.Token)) cancellation.Cancel();
                throw new Exception("Mid-enumeration cancellation succeeded");
            }
            catch (OperationCanceledException) { }
        }
        AssertReleased();
        if (await core.ReleaseAsync(ids, token) != claimed) throw new Exception("Cancellation did not release all claims");
        checks.Add("mid-enumeration-cancellation-returns-payload-closes-reader-releases-all-claims");
        await Reset(admin);
        claimed = await incremental.ClaimIdsAsync(ids, token, Lease);
        try
        {
            await foreach (var _ in incremental.ReadClaimedAsync(ids, token)) throw new InjectedPublishException();
        }
        catch (InjectedPublishException) { }
        AssertReleased();
        if (await core.ReleaseAsync(ids, token) != claimed) throw new Exception("Publish failure did not release not-yet-read claims");
        checks.Add("publisher-failure-returns-payload-closes-reader-releases-all-including-unread-claims");
        await Reset(admin);
        claimed = await incremental.ClaimIdsAsync(ids, token, Lease);
        var yieldedWrongToken = 0;
        await foreach (var _ in incremental.ReadClaimedAsync(ids, token + "/wrong")) yieldedWrongToken++;
        if (yieldedWrongToken != 0) throw new Exception("Payload SELECT token fence broken");
        if (await core.ReleaseAsync(ids, token + "/wrong") != 0 || await core.ReleaseAsync(ids, token) != claimed) throw new Exception("Release fence broken");
        checks.Add("payload-select-and-release-wrong-token-fenced");
        await Reset(admin);
        claimed = await incremental.ClaimIdsAsync(ids, token, Lease);
        await using (var steal = admin.CreateCommand("UPDATE outbox.outbox_messages SET locked_by=$1 WHERE id=$2"))
        {
            steal.Parameters.AddWithValue(token + "/new-owner");
            steal.Parameters.AddWithValue(ids[0]);
            await steal.ExecuteNonQueryAsync();
        }
        var oldOwnerRows = 0;
        await foreach (var item in incremental.ReadClaimedAsync(ids, token))
        {
            if (item.Id == ids[0]) throw new Exception("Reclaimed payload reached stale owner");
            oldOwnerRows++;
        }
        if (oldOwnerRows != claimed - 1 || await core.CompleteAsync(ids, token) != claimed - 1 ||
            await core.CompleteAsync(ids.AsMemory(0, 1), token + "/new-owner") != 1)
            throw new Exception("Reclaimed-row read/completion fence broken");
        checks.Add("reclaimed-row-filtered-before-payload-select;stale-owner-cannot-complete-reclaimed-row");
        await Reset(admin);
        claimed = await incremental.ClaimIdsAsync(ids, token, TimeSpan.FromMilliseconds(50));
        await Task.Delay(75);
        try { incremental.EnsureLeaseNotExpired(); throw new Exception("Expired lease guard succeeded"); }
        catch (InvalidOperationException ex) when (ex.Message == "Benchmark claim lease expired before publication") { }
        var expiredRows = 0;
        await foreach (var _ in incremental.ReadClaimedAsync(ids, token)) expiredRows++;
        if (expiredRows != 0) throw new Exception("Expired claim payload yielded");
        await core.ReleaseAsync(ids, token);
        checks.Add("expired-lease-guard-and-payload-query");
        return checks;

        void AssertReleased()
        {
            if (incremental.OutstandingPayloadBytes != 0 || incremental.ActiveReaders != 0 || incremental.PayloadRents != incremental.PayloadReturns)
                throw new Exception("Iterator disposal leaked payload/reader");
        }
    }

    private static async Task Seed(NpgsqlDataSource source, Guid[] ids, byte[] payload)
    {
        await using var connection = await source.OpenConnectionAsync();
        await using (var clear = new NpgsqlCommand("TRUNCATE outbox.outbox_messages", connection)) await clear.ExecuteNonQueryAsync();
        await using var importer = await connection.BeginBinaryImportAsync("COPY outbox.outbox_messages(id,occurred_on_utc,type_id,content) FROM STDIN (FORMAT BINARY)");
        foreach (var id in ids)
        {
            await importer.StartRowAsync();
            await importer.WriteAsync(id, NpgsqlDbType.Uuid);
            await importer.WriteAsync(DateTimeOffset.UtcNow, NpgsqlDbType.TimestampTz);
            await importer.WriteAsync(TypeId, NpgsqlDbType.Integer);
            await importer.WriteAsync(payload, NpgsqlDbType.Bytea);
        }
        await importer.CompleteAsync();
    }
    private static async Task Reset(NpgsqlDataSource source)
    {
        await using var command = source.CreateCommand("UPDATE outbox.outbox_messages SET processed_on_utc=NULL,locked_by=NULL,leased_until=NULL,retry_count=0,next_retry_at=NULL,failed_permanently_on_utc=NULL");
        await command.ExecuteNonQueryAsync();
    }
    private static async Task VerifyDatabase(NpgsqlDataSource source, int count)
    {
        await using var command = source.CreateCommand("SELECT count(*) FILTER(WHERE processed_on_utc IS NOT NULL),count(*) FILTER(WHERE locked_by IS NOT NULL OR leased_until IS NOT NULL) FROM outbox.outbox_messages");
        await using var reader = await command.ExecuteReaderAsync();
        await reader.ReadAsync();
        if (reader.GetInt64(0) != count || reader.GetInt64(1) != 0) throw new Exception("Persisted completion/lock state mismatch");
    }
    private static object Snapshot()
    {
        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
        using var process = Process.GetCurrentProcess();
        return new { liveManagedBytes = GC.GetTotalMemory(true), workingSetBytes = process.WorkingSet64, privateBytes = process.PrivateMemorySize64 };
    }
    private static double? Percentile(double[] sorted, double fraction) => sorted.Length == 0 ? null : sorted[Math.Clamp((int)Math.Ceiling(sorted.Length * fraction) - 1, 0, sorted.Length - 1)];
    private sealed class InjectedPublishException : Exception;
    private readonly record struct Cycle(double FirstPublishStartMilliseconds, double FirstConfirmedMilliseconds, long PeakPayloadBytes, double DatabaseReadScopeMilliseconds);
    private sealed record Observation(int Index, double Milliseconds, long AllocatedBytes, double CpuMilliseconds,
        double FirstPublishStartMilliseconds, double FirstConfirmedMilliseconds, long PeakPayloadBytes, double DatabaseReadScopeMilliseconds);

    private sealed class Broker(IConnection connection, IChannel receiver, string queue, RabbitMqOutboxPublisher publisher,
        byte[] expectedPayload, HashSet<Guid> expectedIds) : IAsyncDisposable
    {
        internal RabbitMqOutboxPublisher Publisher => publisher;
        private readonly HashSet<Guid> _seen = new(expectedIds.Count);
        private TaskCompletionSource _completed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal void Reset() { _seen.Clear(); _completed = new(TaskCreationOptions.RunContinuationsAsynchronously); }
        internal Task Wait(CancellationToken ct) => _completed.Task.WaitAsync(ct);
        internal static async Task<Broker> Create(byte[] payload, HashSet<Guid> ids)
        {
            var connection = await new ConnectionFactory
            { Uri = new Uri(Environment.GetEnvironmentVariable("OUTBOX_STREAMING_AMQP") ?? "amqp://compare:compare@127.0.0.1:55672/") }.CreateConnectionAsync();
            var receiver = await connection.CreateChannelAsync();
            var queue = (await receiver.QueueDeclareAsync("outbox-streaming-" + Guid.NewGuid().ToString("N"), durable: true, exclusive: false, autoDelete: false,
                arguments: new Dictionary<string, object?> { ["x-queue-type"] = "classic" })).QueueName;
            var publisher = await RabbitMqOutboxPublisher.CreateAsync(connection,
                new RabbitMqOutboxPublisherOptions { RoutingKey = queue, ChannelCount = 1, ContentType = "application/octet-stream" });
            var broker = new Broker(connection, receiver, queue, publisher, payload, ids);
            var consumer = new AsyncEventingBasicConsumer(receiver);
            consumer.ReceivedAsync += broker.Receive;
            await receiver.BasicConsumeAsync(queue, autoAck: false, consumer);
            return broker;
        }
        private async Task Receive(object sender, BasicDeliverEventArgs delivery)
        {
            try
            {
                if (!Guid.TryParse(delivery.BasicProperties.MessageId, out var id) || !expectedIds.Contains(id) || !_seen.Add(id) ||
                    !delivery.Body.Span.SequenceEqual(expectedPayload) || delivery.BasicProperties.ContentType != "application/octet-stream" || !delivery.BasicProperties.Persistent)
                    throw new Exception("Consumer identity/full-payload/persistence/content-type mismatch");
                await receiver.BasicAckAsync(delivery.DeliveryTag, false);
                if (_seen.Count == expectedIds.Count) _completed.TrySetResult();
            }
            catch (Exception ex) { _completed.TrySetException(ex); }
        }
        public async ValueTask DisposeAsync()
        {
            await publisher.DisposeAsync();
            if (receiver.IsOpen) await receiver.QueueDeleteAsync(queue);
            await receiver.DisposeAsync();
            await connection.DisposeAsync();
        }
    }
}
