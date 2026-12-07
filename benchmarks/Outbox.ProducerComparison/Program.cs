using CommunityToolkit.Diagnostics;
using System.Buffers;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Npgsql;
using NpgsqlTypes;
using Princz.Outbox;
using Princz.Outbox.Persistence.Npgsql;

namespace Outbox.Tuning;

public sealed class ProducerEvent : IOutboxEvent
{
    public Guid OutboxMessageId { get; set; }
    public string Text { get; set; } = "";
}

internal static class Program
{
    private const int TypeId = 9102;
    private const long MaximumTransactionBytes = 16L * 1024 * 1024;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private static readonly string[] Writers = ["array", "copy", "two-trip-array", "one-trip-array"];

    internal static async Task<string?> Scalar(NpgsqlDataSource source, string text)
    {
        await using var command = source.CreateCommand(text);
        return (await command.ExecuteScalarAsync())?.ToString();
    }

    public static async Task Main(string[] args)
    {
        string Arg(string name, string fallback) => Array.IndexOf(args, name) is var index && index >= 0 ? args[index + 1] : fallback;
        var writer = Arg("--writer", "array");
        var count = int.Parse(Arg("--batch", "100"));
        var serializer = new SystemTextJsonOutboxSerializer(new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var characters = int.Parse(Arg("--chars", "8192"));
        int? payloadBytes = null;
        if (args.Contains("--bytes", StringComparer.Ordinal))
        {
            if (args.Contains("--chars", StringComparer.Ordinal))
                ThrowHelper.ThrowArgumentException("Select either --bytes or --chars.");
            payloadBytes = int.Parse(Arg("--bytes", "8192"));
            if (payloadBytes is < 512 or > 16 * 1024)
                ThrowHelper.ThrowArgumentException("--bytes must be between 512 and 16384.");
            characters = payloadBytes.Value - serializer.Serialize(new ProducerEvent()).Content.Length;
        }
        var warmups = int.Parse(Arg("--warmups", "5"));
        var iterations = int.Parse(Arg("--iterations", "20"));
        var output = Path.GetFullPath(Arg("--output", "artifacts/producer-comparison/result.json"));
        var random = args.Contains("--random");
        if (!Writers.Contains(writer) || count < 1 || characters < 1 || warmups < 0 || iterations < 1)
            ThrowHelper.ThrowArgumentException("Select a supported writer and positive batch/payload/iterations.");
        var connectionString = Environment.GetEnvironmentVariable("OUTBOX_PRODUCER_CONNECTION")
            ?? ThrowHelper.ThrowInvalidOperationException<string>("Set OUTBOX_PRODUCER_CONNECTION to a disposable database; its value is never printed.");
        var sourceOptions = new NpgsqlConnectionStringBuilder(connectionString)
        {
            ApplicationName = "outbox-producer-" + writer, MaxPoolSize = 15, MinPoolSize = 0,
            Multiplexing = false, MaxAutoPrepare = 0
        };
        if (sourceOptions.Database?.StartsWith("outbox_producer", StringComparison.Ordinal) != true)
            ThrowHelper.ThrowInvalidOperationException("Use a disposable database whose name starts with outbox_producer; this harness truncates outbox rows.");
        var adminOptions = new NpgsqlConnectionStringBuilder(sourceOptions.ConnectionString) { ApplicationName = "outbox-producer-admin", MaxPoolSize = 1 };
        await using var admin = NpgsqlDataSource.Create(adminOptions.ConnectionString);
        await using var source = NpgsqlDataSource.Create(sourceOptions.ConnectionString);
        MessageTypeHelper.Add(TypeId, typeof(ProducerEvent));
        var database = await TuningDatabase.Prepare(admin, TypeId);
        await SetupBusiness(admin);
        var payload = Payload(characters, random);
        if (payloadBytes is not null) payload = payload.Replace('+', '-'); // The JSON encoder escapes '+' in Base64.
        var messages = Enumerable.Range(0, count).Select(_ => new ProducerEvent { Text = payload }).ToArray();
        var ids = new SequenceIds(messages);
        ids.Prepare(1);
        var wireBytes = serializer.Serialize(messages[0]).Content.Length;
        if (payloadBytes is not null && wireBytes != payloadBytes)
            ThrowHelper.ThrowInvalidOperationException("Actual serialized size differs from --bytes.");
        var transactionBytes = (long)wireBytes * count;
        if (args.Contains("--check"))
        {
            var checks = await Check(admin, source, serializer);
            await Write(output, new { kind = "correctness", checks, count = checks.Count, database, provenance = Provenance() });
            Console.WriteLine($"Producer checks passed: {checks.Count}");
            return;
        }
        if (transactionBytes > MaximumTransactionBytes)
        {
            await Write(output, new { skipped = true, writer, batch = count, characters, random,
                wireBytesPerMessage = wireBytes, transactionBytes, maximumTransactionBytes = MaximumTransactionBytes,
                reason = "Actual serialized batch exceeds the 16 MiB transaction byte cap.", provenance = Provenance() });
            Console.WriteLine("Skipped oversized producer cell.");
            return;
        }
        var factory = Factory(source, serializer, writer);
        await Reset(admin);
        for (var operation = 0; operation < warmups; operation++)
        {
            ids.Prepare(operation + 1);
            await Commit(factory, messages);
        }
        if (warmups > 0) await VerifyAll(admin, serializer, payload, count, warmups);
        var retainedBefore = CollectRetained();
        var observations = new List<Observation>(iterations);
        var measureLsn = await Scalar(admin, "SELECT pg_current_wal_insert_lsn()::text");
        using var process = Process.GetCurrentProcess();
        for (var operation = 0; operation < iterations; operation++)
        {
            ids.Prepare(warmups + operation + 1);
            var cpuBefore = process.TotalProcessorTime;
            var allocatedBefore = GC.GetTotalAllocatedBytes(precise: true);
            var started = Stopwatch.GetTimestamp();
            await Commit(factory, messages);
            var elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            var allocated = GC.GetTotalAllocatedBytes(precise: true) - allocatedBefore;
            var cpu = (process.TotalProcessorTime - cpuBefore).TotalMilliseconds;
            observations.Add(new(operation, elapsed, allocated, cpu));
        }
        var walBytes = await WalSince(admin, measureLsn!);
        var expectedCount = (long)(warmups + iterations) * count;
        var actualCount = long.Parse((await Scalar(admin, "SELECT count(*) FROM outbox.outbox_messages"))!);
        if (actualCount != expectedCount) ThrowHelper.ThrowInvalidOperationException("Final committed count mismatch.");
        var connectionCounts = await Connections(admin, sourceOptions.ApplicationName!);
        await source.DisposeAsync();
        var retainedAfter = CollectRetained();
        await VerifyAll(admin, serializer, payload, count, warmups + iterations);
        var milliseconds = observations.Sum(o => o.Milliseconds);
        var result = new
        {
            kind = "producer-only", skipped = false, writer, batch = count, characters, random,
            wireBytesPerMessage = wireBytes, transactionBytes, maximumTransactionBytes = MaximumTransactionBytes,
            warmups, iterations, verified = true, expectedCount, actualCount,
            messagesPerSecond = count * iterations / (milliseconds / 1000),
            millisecondsPerTransaction = milliseconds / iterations,
            p50Milliseconds = Percentile(observations.Select(o => o.Milliseconds), .50),
            p95Milliseconds = Percentile(observations.Select(o => o.Milliseconds), .95),
            p99Milliseconds = Percentile(observations.Select(o => o.Milliseconds), .99),
            allocatedBytesPerMessage = observations.Sum(o => o.ManagedAllocatedBytes) / (double)(count * iterations),
            clientCpuMillisecondsPerMessage = observations.Sum(o => o.ClientCpuMilliseconds) / (count * iterations),
            serverGlobalWalBytesPerMessage = walBytes / (count * (double)iterations),
            connectionBudget = new { workerMaximum = sourceOptions.MaxPoolSize, observerMaximum = adminOptions.MaxPoolSize, totalConfiguredMaximum = sourceOptions.MaxPoolSize + adminOptions.MaxPoolSize, nativeAutoPrepare = sourceOptions.MaxAutoPrepare, connectionCounts },
            retainedBefore, retainedAfterSourceDispose = retainedAfter, observations, database,
            provenance = Provenance(),
            scope = "Each timed transaction creates/disposes the actual UoW or paired prototype, serializes prebuilt events into pooled memory, executes one business UPDATE in that same transaction, inserts and commits. Prebuilt objects/text and deterministic IDs are prepared outside the counters; JSON serialization is timed. Warm rows are verified once before measurement; all committed rows/IDs/full JSON bytes and final business counter are verified after the measured loop, outside counters. No full-payload verification runs between timed operations. Outbox is truncated once before the cell; warm and measured rows then append, so history grows equally by operation index. Timed-operation-sum throughput excludes verification pauses and is not sustained-arrival throughput. All-thread managed allocations include driver/background activity; The WAL delta spans the measured loop only, before post-measurement verification, and is server-global so can contain background WAL. CPU is client-process only. Quantiles from these short cell samples are diagnostic, not credible production tail estimates. Retained memory is whole-process after collections; the final sample follows worker-source disposal and precedes final verification, not exact pool attribution; provider metadata/ArrayPool/JSON/runtime state can remain. No broker/consumer/claim work, business object creation, power-loss or uncertain-commit replay test is measured."
        };
        await Write(output, result);
        Console.WriteLine($"{writer} b{count} c{characters}: {result.messagesPerSecond:F1} msg/s; {result.allocatedBytesPerMessage:F1} B/msg; verified {actualCount} rows");
        GC.KeepAlive(factory); GC.KeepAlive(messages); GC.KeepAlive(serializer);
    }

    private static Func<ValueTask<IOutboxUnitOfWork>> Factory(NpgsqlDataSource source,
        IOutboxSerializer serializer, string writer)
    {
        if (writer is "one-trip-array" or "two-trip-array")
        {
            var prototype = new ArrayCommitPrototype(source, serializer, writer == "one-trip-array");
            return prototype.Create;
        }
        var provider = new NpgsqlOutboxUnitOfWorkProvider(source, serializer, TimeProvider.System,
            writerMode: writer == "copy" ? OutboxWriterMode.Copy : OutboxWriterMode.Array);
        return () => provider.CreateUnitOfWorkAsync();
    }

    private static async Task Commit(Func<ValueTask<IOutboxUnitOfWork>> factory, ProducerEvent[] messages)
    {
        await using var owned = await factory();
        var unit = (INpgsqlOutboxUnitOfWork)owned;
        foreach (var message in messages) unit.AddOutboxMessage(message);
        await Business(unit);
        await unit.CommitAsync();
    }

    private static async Task Business(INpgsqlOutboxUnitOfWork unit, bool badParent = false)
    {
        await using var command = new NpgsqlCommand("UPDATE public.outbox_producer_business SET value=value+1, parent_id=$1 WHERE id=1", unit.Connection, unit.Transaction);
        command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = badParent ? 999 : 1 });
        if (await command.ExecuteNonQueryAsync() != 1) ThrowHelper.ThrowInvalidOperationException("Business update count mismatch.");
    }

    private static async Task SetupBusiness(NpgsqlDataSource source) => await Sql(source, """
        CREATE TABLE IF NOT EXISTS public.outbox_producer_parent(id integer PRIMARY KEY);
        INSERT INTO public.outbox_producer_parent VALUES(1) ON CONFLICT DO NOTHING;
        CREATE TABLE IF NOT EXISTS public.outbox_producer_business(
          id integer PRIMARY KEY, value bigint NOT NULL, parent_id integer NOT NULL
          REFERENCES public.outbox_producer_parent(id) DEFERRABLE INITIALLY DEFERRED);
        INSERT INTO public.outbox_producer_business VALUES(1,0,1) ON CONFLICT DO NOTHING;
        """);

    private static async Task Reset(NpgsqlDataSource source) => await Sql(source,
        "TRUNCATE outbox.outbox_messages; UPDATE public.outbox_producer_business SET value=0,parent_id=1 WHERE id=1");

    private static async Task Verify(NpgsqlDataSource source, IOutboxSerializer serializer, ProducerEvent[] messages, long business)
    {
        var expected = messages.ToDictionary(m => m.OutboxMessageId, m => serializer.Serialize(m).Content);
        await using var command = source.CreateCommand("SELECT id,content,type_id,processed_on_utc FROM outbox.outbox_messages WHERE id=ANY($1)");
        command.Parameters.Add(new NpgsqlParameter<Guid[]> { TypedValue = messages.Select(m => m.OutboxMessageId).ToArray() });
        await using (var reader = await command.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                if (!expected.Remove(reader.GetGuid(0), out var bytes) || !reader.GetFieldValue<byte[]>(1).AsSpan().SequenceEqual(bytes)
                    || reader.GetInt32(2) != TypeId || !reader.IsDBNull(3))
                    ThrowHelper.ThrowInvalidOperationException("Committed ID/payload/type/state mismatch.");
            }
        }
        if (expected.Count != 0) ThrowHelper.ThrowInvalidOperationException("Missing committed rows.");
        if (long.Parse((await Scalar(source, "SELECT value FROM public.outbox_producer_business WHERE id=1"))!) != business)
            ThrowHelper.ThrowInvalidOperationException("Business update and outbox commit are not atomic.");
    }

    private static async Task VerifyAll(NpgsqlDataSource source, IOutboxSerializer serializer, string payload, int batch, int operations)
    {
        var remaining = new HashSet<Guid>();
        for (var operation = 1; operation <= operations; operation++)
        for (var index = 0; index < batch; index++)
            remaining.Add(new Guid(operation, (short)index, (short)(index >> 16), 0x56, 0x78, 0x90, 0xab, 0xcd, 0xef, 0x12, 0x34));
        var expected = new ArrayBufferWriter<byte>();
        var value = new ProducerEvent { Text = payload };
        byte[]? scratch = null;
        try
        {
            await using var command = source.CreateCommand("SELECT id,type_id,processed_on_utc,octet_length(content),content FROM outbox.outbox_messages");
            await using var reader = await command.ExecuteReaderAsync(System.Data.CommandBehavior.SequentialAccess);
            while (await reader.ReadAsync())
            {
                var id = reader.GetGuid(0);
                if (!remaining.Remove(id) || reader.GetInt32(1) != TypeId || !reader.IsDBNull(2))
                    ThrowHelper.ThrowInvalidOperationException("Unexpected or incorrectly typed/state committed row.");
                var length = reader.GetInt32(3);
                value.OutboxMessageId = id;
                expected.ResetWrittenCount();
                serializer.Serialize(value, expected);
                if (expected.WrittenCount != length) ThrowHelper.ThrowInvalidOperationException("Committed payload length mismatch.");
                if (scratch is null || scratch.Length < length)
                {
                    if (scratch is not null) ArrayPool<byte>.Shared.Return(scratch);
                    scratch = ArrayPool<byte>.Shared.Rent(length);
                }
                await using (var stream = reader.GetStream(4)) await stream.ReadExactlyAsync(scratch.AsMemory(0, length));
                if (!scratch.AsSpan(0, length).SequenceEqual(expected.WrittenSpan)) ThrowHelper.ThrowInvalidOperationException("Committed payload bytes mismatch.");
            }
        }
        finally { if (scratch is not null) ArrayPool<byte>.Shared.Return(scratch); }
        if (remaining.Count != 0) ThrowHelper.ThrowInvalidOperationException("Committed IDs missing.");
        if (long.Parse((await Scalar(source, "SELECT value FROM public.outbox_producer_business WHERE id=1"))!) != operations)
            ThrowHelper.ThrowInvalidOperationException("Final business counter mismatch.");
    }

    private static async Task AssertEmpty(NpgsqlDataSource source)
    {
        if (await Scalar(source, "SELECT count(*) FROM outbox.outbox_messages") != "0"
            || await Scalar(source, "SELECT value FROM public.outbox_producer_business WHERE id=1") != "0")
            ThrowHelper.ThrowInvalidOperationException("Failure or disposal committed business/outbox data.");
    }

    private static async Task<List<string>> Check(NpgsqlDataSource admin, NpgsqlDataSource source, IOutboxSerializer serializer)
    {
        var checks = new List<string>();
        foreach (var writer in Writers)
        {
            var messages = new[] { new ProducerEvent { Text = "check" }, new ProducerEvent { Text = "check-two" } };
            var ids = new SequenceIds(messages); ids.Prepare(1);
            var factory = Factory(source, serializer, writer);
            await Reset(admin);
            await Commit(factory, messages);
            await Verify(admin, serializer, messages, 1);
            checks.Add(writer + ":commit-business-outbox-exact-bytes");

            await Reset(admin); ids.Prepare(2);
            await using (var owned = await factory())
            {
                var unit = (INpgsqlOutboxUnitOfWork)owned;
                foreach (var message in messages) unit.AddOutboxMessage(message);
                await Business(unit);
            }
            await AssertEmpty(admin); checks.Add(writer + ":dispose-rolls-back");

            await Reset(admin); ids.Prepare(3); messages[1].OutboxMessageId = messages[0].OutboxMessageId;
            await using (var owned = await factory())
            {
                var unit = (INpgsqlOutboxUnitOfWork)owned;
                foreach (var message in messages) unit.AddOutboxMessage(message);
                await Business(unit);
                await ExpectSql(() => unit.CommitAsync().AsTask(), PostgresErrorCodes.UniqueViolation);
            }
            await AssertEmpty(admin); checks.Add(writer + ":insert-failure-rolls-back-business");

            await Reset(admin); ids.Prepare(4);
            await using (var owned = await factory())
            {
                var unit = (INpgsqlOutboxUnitOfWork)owned;
                foreach (var message in messages) unit.AddOutboxMessage(message);
                await Business(unit, badParent: true);
                await ExpectSql(() => unit.CommitAsync().AsTask(), PostgresErrorCodes.ForeignKeyViolation);
            }
            await AssertEmpty(admin); checks.Add(writer + ":deferred-commit-failure");

            await Reset(admin); ids.Prepare(5);
            await using (var owned = await factory())
            {
                var unit = (INpgsqlOutboxUnitOfWork)owned;
                foreach (var message in messages) unit.AddOutboxMessage(message);
                await Business(unit);
                using var cancellation = new CancellationTokenSource(); cancellation.Cancel();
                try { await unit.CommitAsync(cancellation.Token); ThrowHelper.ThrowInvalidOperationException("Pre-cancel accepted."); }
                catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
            }
            await AssertEmpty(admin); checks.Add(writer + ":pre-cancel-rolls-back");

            await Reset(admin); ids.Prepare(6);
            await using (var owned = await factory())
            {
                var unit = (INpgsqlOutboxUnitOfWork)owned;
                foreach (var message in messages) unit.AddOutboxMessage(message);
                await Business(unit);
                await using var abort = new NpgsqlCommand("SELECT 1/0", unit.Connection, unit.Transaction);
                await ExpectSql(async () => { await abort.ExecuteNonQueryAsync(); }, PostgresErrorCodes.DivisionByZero);
                await ExpectSql(() => unit.CommitAsync().AsTask(), PostgresErrorCodes.InFailedSqlTransaction);
            }
            await AssertEmpty(admin); checks.Add(writer + ":already-aborted-rejected");

            await Reset(admin); ids.Prepare(7);
            await using (var owned = await factory())
            {
                var unit = (INpgsqlOutboxUnitOfWork)owned;
                foreach (var message in messages) unit.AddOutboxMessage(message);
                await Business(unit);
                var pid = unit.Connection.ProcessID;
                await using var blocker = await source.OpenConnectionAsync();
                await using var transaction = await blocker.BeginTransactionAsync();
                await using (var command = new NpgsqlCommand("LOCK TABLE outbox.outbox_messages IN ACCESS EXCLUSIVE MODE", blocker, transaction))
                    await command.ExecuteNonQueryAsync();
                using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                var pending = unit.CommitAsync(cancellation.Token);
                try
                {
                    await WaitForLock(admin, pid);
                    cancellation.Cancel();
                    try { await pending; ThrowHelper.ThrowInvalidOperationException("Blocked commit ignored cancellation."); }
                    catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
                    catch (PostgresException error) when (cancellation.IsCancellationRequested && error.SqlState == PostgresErrorCodes.QueryCanceled) { }
                }
                finally
                {
                    cancellation.Cancel();
                    await transaction.RollbackAsync();
                    try { await pending; } catch (OperationCanceledException) { } catch (PostgresException) { }
                }
            }
            await AssertEmpty(admin); checks.Add(writer + ":in-flight-lock-cancellation");

            await Reset(admin); ids.Prepare(8);
            await using (var owned = await factory()) { var unit = (INpgsqlOutboxUnitOfWork)owned; await Business(unit); await unit.CommitAsync(); }
            if (await Scalar(admin, "SELECT count(*) FROM outbox.outbox_messages") != "0"
                || await Scalar(admin, "SELECT value FROM public.outbox_producer_business WHERE id=1") != "1")
                ThrowHelper.ThrowInvalidOperationException("Empty outbox failed business commit.");
            checks.Add(writer + ":empty-outbox-business-commit");
        }
        await Reset(admin);
        return checks;
    }

    private static async Task WaitForLock(NpgsqlDataSource source, int pid)
    {
        var timeout = Stopwatch.StartNew();
        while (timeout.Elapsed < TimeSpan.FromSeconds(10))
        {
            await using var query = source.CreateCommand("SELECT wait_event_type='Lock' FROM pg_stat_activity WHERE pid=$1");
            query.Parameters.Add(new NpgsqlParameter<int> { TypedValue = pid });
            if (await query.ExecuteScalarAsync() is true) return;
            await Task.Delay(10);
        }
        ThrowHelper.ThrowTimeoutException("Commit never reached a database lock wait.");
    }

    private static async Task ExpectSql(Func<Task> operation, string state)
    {
        try { await operation(); ThrowHelper.ThrowInvalidOperationException("Expected SQL failure " + state); }
        catch (PostgresException error) when (error.SqlState == state) { }
    }

    private static async Task<double> WalSince(NpgsqlDataSource source, string lsn)
    {
        await using var query = source.CreateCommand("SELECT pg_wal_lsn_diff(pg_current_wal_insert_lsn(),$1::pg_lsn)::double precision");
        query.Parameters.Add(new NpgsqlParameter<string> { TypedValue = lsn });
        return (double)(await query.ExecuteScalarAsync())!;
    }

    private static async Task<JsonElement> Connections(NpgsqlDataSource source, string application)
    {
        await using var query = source.CreateCommand("SELECT json_build_object('total',count(*),'idle',count(*)FILTER(WHERE state='idle'),'active',count(*)FILTER(WHERE state='active'))::text FROM pg_stat_activity WHERE application_name=$1");
        query.Parameters.Add(new NpgsqlParameter<string> { TypedValue = application });
        using var document = JsonDocument.Parse((string)(await query.ExecuteScalarAsync())!);
        return document.RootElement.Clone();
    }

    private static string Payload(int characters, bool random)
    {
        if (!random) return new string('x', characters);
        var bytes = new byte[(characters * 3 + 3) / 4]; new Random(349 + characters).NextBytes(bytes);
        return Convert.ToBase64String(bytes)[..characters];
    }

    private static double Percentile(IEnumerable<double> observations, double fraction)
    {
        var values = observations.Order().ToArray();
        return values[Math.Clamp((int)Math.Ceiling(values.Length * fraction) - 1, 0, values.Length - 1)];
    }

    private static object CollectRetained()
    {
        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
        using var process = Process.GetCurrentProcess();
        return new { liveManagedBytes = GC.GetTotalMemory(forceFullCollection: true), workingSetBytes = process.WorkingSet64 };
    }

    private static object Provenance()
    {
        var assembly = typeof(NpgsqlOutboxUnitOfWorkProvider).Assembly;
        var own = Assembly.GetExecutingAssembly();
        return new { runtime = RuntimeInformation.FrameworkDescription, os = RuntimeInformation.OSDescription,
            architecture = RuntimeInformation.ProcessArchitecture.ToString(), processorCount = Environment.ProcessorCount,
            npgsql = typeof(NpgsqlConnection).Assembly.GetName().Version?.ToString(),
            coreAssemblySha256 = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(assembly.Location))),
            harnessAssemblySha256 = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(own.Location))),
            friendAssembly = own.GetName().Name,
            nativeComponents = "Actual core Array/Copy providers; paired prototype directly uses actual internal core NpgsqlArrayWriteBuffer/Policy and OutboxWriterLifetime through the existing Outbox.Tuning friend boundary. No copied production helpers or production source edits." };
    }

    private static async Task Sql(NpgsqlDataSource source, string text)
    { await using var command = source.CreateCommand(text); await command.ExecuteNonQueryAsync(); }
    private static async Task Write(string path, object value)
    { Directory.CreateDirectory(Path.GetDirectoryName(path)!); await File.WriteAllTextAsync(path, JsonSerializer.Serialize(value, Json)); }

    private readonly record struct Observation(int Operation, double Milliseconds, long ManagedAllocatedBytes, double ClientCpuMilliseconds);
    /// <summary>Gives each operation's events fresh, time-ordered ids; an event's id is its row id.</summary>
    private sealed class SequenceIds(ProducerEvent[] messages)
    {
        internal void Prepare(int operation)
        {
            for (var index = 0; index < messages.Length; index++)
                messages[index].OutboxMessageId = Princz.Outbox.OutboxMessageIds.New();
        }
    }
}
