using System.Diagnostics;
using System.Globalization;
using System.Runtime;
using System.Text;
using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Diagnosers;
using BenchmarkDotNet.Exporters;
using BenchmarkDotNet.Exporters.Csv;
using BenchmarkDotNet.Jobs;
using BenchmarkDotNet.Reports;
using BenchmarkDotNet.Running;
using Npgsql;
using NpgsqlTypes;
using Outbox.PayloadCodecs;
using Perfolizer.Horology;
using Perfolizer.Metrology;

CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;

var projectDir = FindProjectDir();
var resultsDir = Path.Combine(projectDir, "results");
var artifactsDir = Path.Combine(projectDir, "BenchmarkDotNet.Artifacts");
Directory.CreateDirectory(resultsDir);

if (args.Contains("--sizes")) { SizeReport.Run(resultsDir); return; }
if (args.Contains("--report")) { SummaryReport.Run(resultsDir, Path.Combine(artifactsDir, "results")); return; }

var serializerCases = Serializers.Names.Length * Bench.Events.Length * 2;
var compressorCases = 2 * Compressors.Names.Length * Bench.Events.Length * 2;
Console.WriteLine($"Full suite: {serializerCases + compressorCases} cases ({serializerCases} SerializerBenchmarks + {compressorCases} CompressorBenchmarks).");
Console.WriteLine($"Estimate with the Codec job (process start + pilot + 3 warmup + 10 iterations of ~0.25-0.4 s, estimated ~7 s per case; 500 ms iterations measured ~11 s): ~{(serializerCases + compressorCases) * 7 / 60} min. --filter runs fewer.");
Console.WriteLine(Env.GcMode);

var style = new SummaryStyle(CultureInfo.InvariantCulture, printUnitsInHeader: true, sizeUnit: SizeUnit.B, timeUnit: TimeUnit.Nanosecond, printUnitsInContent: false);
// 250 ms iterations (BDN default 500 ms) keep the full suite near 30 min; at 64 messages per op every iteration is still thousands of messages.
var codecJob = Job.Default.WithWarmupCount(3).WithIterationCount(10).WithLaunchCount(1)
    .WithIterationTime(TimeInterval.FromMilliseconds(250)).WithId("Codec");
var config = ManualConfig.CreateMinimumViable()
    .AddJob(args.Contains("--job") ? [] : [codecJob]) // BDN merges --job into a config job instead of replacing it
    .AddDiagnoser(MemoryDiagnoser.Default)
    .AddValidator(DefaultConfig.Instance.GetValidators().ToArray())
    .AddAnalyser(DefaultConfig.Instance.GetAnalysers().ToArray())
    .AddExporter(MarkdownExporter.GitHub, new CsvExporter(CsvSeparator.Semicolon, style))
    .WithSummaryStyle(style)
    .WithArtifactsPath(artifactsDir);
BenchmarkSwitcher.FromTypes([typeof(SerializerBenchmarks), typeof(CompressorBenchmarks)]).Run(args, config);

static string FindProjectDir()
{
    for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        if (File.Exists(Path.Combine(dir.FullName, "Outbox.PayloadCodecs.csproj"))) return dir.FullName;
    return Directory.GetCurrentDirectory();
}

internal static class Env
{
    public static string GcMode =>
        $"Runtime {Environment.Version}, {System.Runtime.InteropServices.RuntimeInformation.OSDescription}, {Environment.ProcessorCount} logical CPUs; " +
        $"GC: {(GCSettings.IsServerGC ? "Server" : "Workstation")}, latency mode {GCSettings.LatencyMode} " +
        $"(concurrent={AppContext.GetData("System.GC.Concurrent") ?? "default(true)"}), default settings.";
}

internal sealed record SizeRow(string Serializer, string Compressor, string Set, int Count, double Mean, int P50, int P95, int Max, double Over2032)
{
    public static SizeRow From(string serializer, string compressor, string set, IEnumerable<int> lengths)
    {
        var s = lengths.Order().ToArray();
        int Rank(double p) => s[Math.Max(0, (int)Math.Ceiling(p * s.Length) - 1)];
        return new(serializer, compressor, set, s.Length, s.Average(), Rank(0.50), Rank(0.95), s[^1], s.Count(x => x > SizeReport.ToastThreshold) * 100.0 / s.Length);
    }
}

internal static class SizeReport
{
    public const int ToastThreshold = 2032;
    private const int Count = 2000;
    private static readonly string[] CompressedInputs = [Serializers.Stj, Serializers.MpStd, "S3-MP-Native", Serializers.MemPackUtf8];
    private static readonly string[] PostgresInputs = [Serializers.Stj, Serializers.MpStd, Serializers.MemPackUtf8];

    public static void Run(string resultsDir)
    {
        var total = Stopwatch.StartNew();
        var rows = new List<SizeRow>();
        var dictionaries = new List<(string Serializer, string Set, int Bytes)>();
        var mixRaw = new Dictionary<string, byte[][]>();
        foreach (var set in Data.Sets)
        {
            var events = Data.Events(set, 0, Count);
            byte[][]? std = null;
            foreach (var name in Serializers.Names)
            {
                var raw = Serializers.Create(name).SerializeChecked(events);
                if (name == Serializers.MpStd) std = raw;
                if (std is not null) Serializers.AssertShape(name, raw[0], std[0]);
                if (set == "Mix" && PostgresInputs.Contains(name)) mixRaw[name] = raw;
                rows.Add(SizeRow.From(name, "none", set, raw.Select(r => r.Length)));
                if (!CompressedInputs.Contains(name)) continue;
                foreach (var compressorName in Compressors.Names)
                {
                    var sw = Stopwatch.StartNew();
                    var compressor = Compressors.Create(compressorName, () =>
                    {
                        var d = Compressors.TrainDictionary(name, set);
                        dictionaries.Add((name, set, d.Length));
                        return d;
                    });
                    var stored = compressor.CompressChecked(raw, $"{name}/{set}");
                    rows.Add(SizeRow.From(name, compressorName, set, stored.Select(c => c.Length)));
                    if (sw.ElapsedMilliseconds > 3000) Console.WriteLine($"  slow: {set} {name} {compressorName} {sw.Elapsed.TotalSeconds:F1} s");
                }
            }
            Console.WriteLine($"{set}: done at {total.Elapsed.TotalSeconds:F0} s");
        }

        var csv = new StringBuilder("serializer,compressor,set,count,mean,p50,p95,max,over2032pct\n");
        foreach (var r in rows) csv.AppendLine(CultureInfo.InvariantCulture, $"{r.Serializer},{r.Compressor},{r.Set},{r.Count},{r.Mean:F1},{r.P50},{r.P95},{r.Max},{r.Over2032:F2}");
        File.WriteAllText(Path.Combine(resultsDir, "sizes.csv"), csv.ToString());

        var md = new StringBuilder();
        md.AppendLine("# Payload sizes").AppendLine();
        md.AppendLine(CultureInfo.InvariantCulture, $"Generated {DateTimeOffset.Now:yyyy-MM-dd HH:mm zzz} by `dotnet run -c Release -- --sizes`. {Env.GcMode}").AppendLine();
        md.AppendLine($"{Count:N0} distinct messages per set (indexes 0..{Count - 1}); every message round-tripped through each serializer and compressor. " +
            "Stored bytes = what would go into the `content` column (including the 4-byte length prefix for raw LZ4 blocks and LZMA). " +
            "\">2032\" = share of messages above PostgreSQL's TOAST_TUPLE_THRESHOLD (2,032 bytes), i.e. rows PostgreSQL would try to compress or move out of line. " +
            "Compressors were applied to S1, S2, S3 and S8 only. Sorted by mean within each set.").AppendLine();
        md.AppendLine("Zstd dictionaries (ZstdSharp DictBuilder, 1,000 training messages from indexes 100000..100999, capacity = clamp(sample bytes / 20, 4 KB, 110 KB)):").AppendLine();
        md.AppendLine("| Serializer | Set | Dictionary bytes |").AppendLine("|---|---|---:|");
        foreach (var d in dictionaries) md.AppendLine(CultureInfo.InvariantCulture, $"| {d.Serializer} | {d.Set} | {d.Bytes:N0} |");
        foreach (var set in Data.Sets)
        {
            var baseline = rows.Single(r => r.Set == set && r.Serializer == Serializers.Stj && r.Compressor == "none").Mean;
            md.AppendLine().AppendLine(CultureInfo.InvariantCulture, $"## {set}").AppendLine();
            md.AppendLine("| Serializer | Compressor | Mean B | % of S1 | p50 | p95 | Max | >2032 |").AppendLine("|---|---|---:|---:|---:|---:|---:|---:|");
            foreach (var r in rows.Where(r => r.Set == set).OrderBy(r => r.Mean))
                md.AppendLine(CultureInfo.InvariantCulture, $"| {r.Serializer} | {r.Compressor} | {r.Mean:N0} | {r.Mean * 100 / baseline:F0}% | {r.P50:N0} | {r.P95:N0} | {r.Max:N0} | {r.Over2032:F1}% |");
        }
        md.AppendLine().AppendLine("## PostgreSQL TOAST (uncompressed payloads, Mix)").AppendLine();
        md.Append(Postgres(mixRaw));
        File.WriteAllText(Path.Combine(resultsDir, "sizes.md"), md.ToString());
        Console.WriteLine($"Wrote results/sizes.csv and results/sizes.md in {total.Elapsed.TotalSeconds:F0} s");
    }

    private static string Postgres(Dictionary<string, byte[][]> mixRaw)
    {
        var connectionString = Environment.GetEnvironmentVariable("OUTBOX_COMPARISON_CONNECTION")
            ?? "Host=127.0.0.1;Port=55432;Database=outbox_compare;Username=postgres;Password=outbox_compare";
        var sb = new StringBuilder();
        NpgsqlConnection connection;
        try
        {
            connection = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(connectionString) { Timeout = 3 }.ConnectionString);
            connection.Open();
        }
        catch (Exception ex) when (ex is NpgsqlException or InvalidOperationException or TimeoutException or System.Net.Sockets.SocketException)
        {
            var message = $"PostgreSQL not reachable ({ex.GetType().Name}: {ex.Message.Split('\n')[0]}); this part was skipped.";
            Console.WriteLine(message);
            return message + "\n";
        }

        using (connection)
        {
            using (var version = new NpgsqlCommand("show server_version", connection))
                sb.AppendLine($"Server {version.ExecuteScalar()}. Each table: `(id int, content bytea COMPRESSION <method>)`, {Count:N0} Mix rows inserted with binary COPY. " +
                    "`pg_column_size` is the on-disk datum size (compressed size if TOAST compressed it, plus the varlena header); " +
                    "\"Compressed\" = share of rows where `pg_column_compression` is not null. PostgreSQL only tries to compress when the row exceeds ~2 KB, " +
                    "and keeps the compressed form only if it saves at least 25%.").AppendLine();
            sb.AppendLine("| Serializer | Column compression | Avg octet_length | Avg pg_column_size | Compressed | Heap bytes | TOAST bytes |").AppendLine("|---|---|---:|---:|---:|---:|---:|");
            foreach (var serializer in PostgresInputs)
                foreach (var method in new[] { "pglz", "lz4" })
                {
                    try
                    {
                        using (var create = new NpgsqlCommand($"drop table if exists payload_size; create temp table payload_size(id int, content bytea compression {method})", connection))
                            create.ExecuteNonQuery();
                        using (var import = connection.BeginBinaryImport("copy payload_size(id, content) from stdin (format binary)"))
                        {
                            var raw = mixRaw[serializer];
                            for (var i = 0; i < raw.Length; i++)
                            {
                                import.StartRow();
                                import.Write(i, NpgsqlDbType.Integer);
                                import.Write(raw[i], NpgsqlDbType.Bytea);
                            }
                            import.Complete();
                        }
                        using var query = new NpgsqlCommand("""
                            select avg(octet_length(content))::float8, avg(pg_column_size(content))::float8,
                                   avg(case when pg_column_compression(content) is null then 0 else 1 end)::float8 * 100,
                                   pg_relation_size('payload_size'),
                                   pg_relation_size((select reltoastrelid from pg_class where oid = 'payload_size'::regclass))
                            from payload_size
                            """, connection);
                        using var reader = query.ExecuteReader();
                        reader.Read();
                        sb.AppendLine(CultureInfo.InvariantCulture, $"| {serializer} | {method} | {reader.GetDouble(0):N0} | {reader.GetDouble(1):N0} | {reader.GetDouble(2):F1}% | {reader.GetInt64(3):N0} | {reader.GetInt64(4):N0} |");
                    }
                    catch (PostgresException ex)
                    {
                        sb.AppendLine(CultureInfo.InvariantCulture, $"| {serializer} | {method} | error: {ex.MessageText} | | | | |");
                    }
                }
        }
        return sb.ToString();
    }
}

internal static class SummaryReport
{
    private static readonly (string Set, double Weight)[] MixWeights = [("Small", 0.6), ("Medium", 0.3), ("Large", 0.1)];

    private sealed record Measure(double MeanNs, double AllocatedBytes);

    private sealed record Row(string Serializer, string Compressor, double Stored, double? Write, double? Read, double? AllocWrite, double? AllocRead)
    {
        public bool Pareto { get; set; }
    }

    public static void Run(string resultsDir, string bdnResultsDir)
    {
        var sizesPath = Path.Combine(resultsDir, "sizes.csv");
        if (!File.Exists(sizesPath)) { Console.WriteLine("results/sizes.csv missing: run --sizes first."); return; }
        var sizes = File.ReadAllLines(sizesPath).Skip(1).Select(l => l.Split(','))
            .ToDictionary(p => (p[0], p[1], p[2]), p => double.Parse(p[4], CultureInfo.InvariantCulture));

        var measures = new Dictionary<string, Measure>();
        var jobs = new HashSet<string>();
        var csvFiles = Directory.Exists(bdnResultsDir) ? Directory.GetFiles(bdnResultsDir, "*-report.csv") : [];
        foreach (var file in csvFiles)
        {
            var lines = File.ReadAllLines(file);
            var header = lines[0].Split(';');
            int Col(string name) => Array.FindIndex(header, h => h == name || h.StartsWith(name + " [", StringComparison.Ordinal));
            int method = Col("Method"), job = Col("Job"), mean = Col("Mean"), alloc = Col("Allocated");
            int serializer = Col("Serializer"), input = Col("Input"), compressor = Col("Compressor"), ev = Col("Event");
            foreach (var line in lines.Skip(1))
            {
                var p = line.Split(';');
                if (job >= 0) jobs.Add(p[job]);
                var key = serializer >= 0 ? $"ser|{p[serializer]}|none|{p[ev]}|{p[method]}" : $"cmp|{p[input]}|{p[compressor]}|{p[ev]}|{p[method]}";
                if (Number(p[mean]) is { } m) measures[key] = new Measure(m, alloc >= 0 ? Number(p[alloc]) ?? 0 : 0);
            }
        }

        Measure? Get(string kind, string a, string b, string set, string method)
        {
            if (set != "Mix") return measures.GetValueOrDefault($"{kind}|{a}|{b}|{set}|{method}");
            double t = 0, al = 0;
            foreach (var (s, w) in MixWeights)
            {
                if (Get(kind, a, b, s, method) is not { } x) return null;
                t += w * x.MeanNs;
                al += w * x.AllocatedBytes;
            }
            return new Measure(t, al);
        }

        var md = new StringBuilder("# Payload codec summary\n\n");
        md.AppendLine(CultureInfo.InvariantCulture, $"Generated {DateTimeOffset.Now:yyyy-MM-dd HH:mm zzz} by `--report` from {csvFiles.Length} BenchmarkDotNet CSV file(s) (jobs: {string.Join(", ", jobs)}) and results/sizes.csv.");
        if (jobs.Contains("Dry")) md.AppendLine().AppendLine("> **WARNING: these timings come from a Dry job (one cold invocation). They only prove the pipeline works; do not read them as performance.**");
        md.AppendLine().AppendLine("Per message. Stored = mean bytes over 2,000 messages (sizes.csv). Write = serialize + compress, Read = decompress + deserialize, " +
            "from the BDN means (64 distinct messages per invocation). Fused rows (S6, S7, S10) time serialize+compress as one step. " +
            "Mix = 60/30/10 weighting of the Small/Medium/Large timings; its stored bytes are the measured Mix mean. " +
            "Pareto = no other row is at least as good on stored bytes, write time and read time and better on one. n/a = that case was not benchmarked.");
        foreach (var set in Data.Sets)
        {
            var rows = new List<Row>();
            void Add(string serializer, string compressor, Measure? sw, Measure? sr, Measure? cw, Measure? cr)
            {
                if (!sizes.TryGetValue((serializer, compressor, set), out var stored)) return;
                var hasCodec = compressor != "none";
                var ok = sw is not null && sr is not null && (!hasCodec || (cw is not null && cr is not null));
                rows.Add(new Row(serializer, compressor, stored,
                    ok ? sw!.MeanNs + (cw?.MeanNs ?? 0) : null, ok ? sr!.MeanNs + (cr?.MeanNs ?? 0) : null,
                    ok ? sw!.AllocatedBytes + (cw?.AllocatedBytes ?? 0) : null, ok ? sr!.AllocatedBytes + (cr?.AllocatedBytes ?? 0) : null));
            }
            foreach (var s in Serializers.Names)
                Add(s, "none", Get("ser", s, "none", set, "Serialize"), Get("ser", s, "none", set, "Deserialize"), null, null);
            foreach (var input in CompressorBenchmarks.InputNames)
                foreach (var c in Compressors.Names)
                    Add(input, c, Get("ser", input, "none", set, "Serialize"), Get("ser", input, "none", set, "Deserialize"),
                        Get("cmp", input, c, set, "Compress"), Get("cmp", input, c, set, "Decompress"));

            var timed = rows.Where(r => r.Write is not null).ToList();
            foreach (var r in timed)
                r.Pareto = !timed.Any(o => o != r && o.Stored <= r.Stored && o.Write <= r.Write && o.Read <= r.Read
                    && (o.Stored < r.Stored || o.Write < r.Write || o.Read < r.Read));

            md.AppendLine().AppendLine(CultureInfo.InvariantCulture, $"## {set}").AppendLine();
            md.AppendLine("| Serializer | Compressor | Stored B | Write ns | Read ns | Alloc write B | Alloc read B | Pareto |").AppendLine("|---|---|---:|---:|---:|---:|---:|:-:|");
            foreach (var r in rows.OrderBy(r => r.Stored))
                md.AppendLine(CultureInfo.InvariantCulture, $"| {r.Serializer} | {(Serializers.IsFused(r.Serializer) ? "(fused)" : r.Compressor)} | {r.Stored:N0} | {F(r.Write)} | {F(r.Read)} | {F(r.AllocWrite)} | {F(r.AllocRead)} | {(r.Pareto ? "**yes**" : "")} |");
        }
        File.WriteAllText(Path.Combine(resultsDir, "summary.md"), md.ToString());
        Console.WriteLine($"Wrote results/summary.md ({measures.Count} BDN measurements, jobs: {string.Join(", ", jobs)})");
    }

    private static string F(double? v) => v is { } x ? x.ToString("N0", CultureInfo.InvariantCulture) : "n/a";

    private static double? Number(string text)
    {
        text = text.Trim().Replace(",", "", StringComparison.Ordinal);
        if (text == "-") return 0;
        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && double.IsFinite(v) ? v : null;
    }
}
