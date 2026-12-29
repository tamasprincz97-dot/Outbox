using System.Diagnostics;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Text.Json;
using Npgsql;

namespace Outbox.FrameworkComparison;

/// <summary>What the runner tells one process, as a JSON file. The same for every framework.</summary>
public sealed record RoleSettings
{
    public required string Role { get; init; }                  // schema, exchange, producer, dispatcher or consumer
    public required string System { get; init; }                // direct, native or library
    public bool Tuned { get; init; }
    public bool DeleteAtOnce { get; init; }                     // library only: OutboxCompletion.DeleteMessage
    public bool DispatchInProducer { get; init; }               // no dispatcher process: the producer's host dispatches
    public double CleanupIntervalSeconds { get; init; } = 300;  // library only: OutboxOptions.CleanupInterval
    public int QuorumNodes { get; init; }                       // 0: a classic queue

    public required string Database { get; init; }              // a connection string
    public required string BrokerHost { get; init; }
    public required ushort BrokerPort { get; init; }
    public required string VirtualHost { get; init; }
    public required string BrokerUser { get; init; }            // named after the role, so the broker's lists show whose channel it is
    public required string BrokerPassword { get; init; }

    /// <summary>Written at the start: the settings that are really active in this process.</summary>
    public required string ActiveFile { get; init; }
    /// <summary>The producer's ledger or the consumer's times.</summary>
    public required string OutputFile { get; init; }

    // Producer only.
    public double Rate { get; init; }
    public int Warmup { get; init; }                            // events before the measured ones, sent at the same rate
    public int Count { get; init; }                             // measured events
    public long FirstSequence { get; init; }
    public int TextBytes { get; init; } = 8192;
    public int Workers { get; init; } = 16;
    public int Queue { get; init; } = 256;
    public int RollbackEvery { get; init; }                     // every n-th transaction adds its event, saves and rolls back
    public bool Flush { get; init; }                            // each ledger line reaches the kernel at once, so a SIGKILL loses none
    public string Plant { get; init; } = "";                    // control of the harness: loss, duplicate or rolled-back

    public static RoleSettings Load(string file) =>
        JsonSerializer.Deserialize<RoleSettings>(File.ReadAllText(file), new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
}

public static class RoleProcess
{
    /// <summary>Writes what is really set in this process and says "ready".</summary>
    public static async Task ReadyAsync(RoleSettings settings, Dictionary<string, object?> active)
    {
        await using (var db = new NpgsqlConnection(settings.Database))
        {
            await db.OpenAsync();
            await using var command = new NpgsqlCommand("show synchronous_commit", db);
            active["synchronousCommit"] = (string)(await command.ExecuteScalarAsync())!;
        }
        active["stopwatchFrequency"] = Stopwatch.Frequency;
        active["serverGc"] = GCSettings.IsServerGC;
        await File.WriteAllTextAsync(settings.ActiveFile, JsonSerializer.Serialize(active, new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine("ready");
    }
}
