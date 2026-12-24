using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Outbox.SampleApps;

/// <summary>
/// Turns a run folder into results.md. Each percentile is computed per round and the table shows the median of the rounds
/// with the range (min to max) next to it, so a reader sees how much rounds disagree. The library's own histograms
/// (telemetry-*.csv, written by the apps at shutdown) are cut into phases by time and pooled across rounds.
/// </summary>
internal static class Report
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static DateTime T(string s) => DateTime.Parse(s, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);
    private static DateTime? Tn(string s) => s.Length == 0 ? null : T(s);
    private static double Ms(DateTime a, DateTime b) => (b - a).TotalMilliseconds;
    private static double P(double[] sorted, double q) => Program.P(sorted, q);

    public static void Write(string run)
    {
        var phases = JsonSerializer.Deserialize<List<PhaseInfo>>(File.ReadAllText(Path.Combine(run, "phases.json")), Json)!;
        var env = File.ReadAllText(Path.Combine(run, "environment.json"));
        var reqs = Rows(run, "requests.csv");
        var msgs = Rows(run, "messages.csv");
        var lives = Rows(run, "lifecycle.csv").Where(l => l["round"] != "0").ToList();
        var floors = Rows(run, "floors.csv");
        var telemetry = Directory.GetFiles(run, "telemetry-*.csv").SelectMany(f =>
        {
            var app = Path.GetFileNameWithoutExtension(f)["telemetry-".Length..];
            return File.ReadLines(f).Select(l => l.Split(',')).Where(p => p.Length == 3)
                .Select(p => (App: app, Name: p[0], At: new DateTime(long.Parse(p[1]), DateTimeKind.Utc), Value: double.Parse(p[2], CultureInfo.InvariantCulture)));
        }).ToList();
        var measured = phases.Where(p => !p.Name.StartsWith("warmup", StringComparison.Ordinal)).ToList();
        var names = measured.Select(p => p.Name).Distinct().ToList();
        var md = new StringBuilder();

        md.AppendLine("# Sample apps: operations and end-to-end flow\n");
        md.AppendLine($"Run `{Path.GetFileName(run)}`. Rounds: {measured.Select(p => p.Round).Distinct().Count()}. " +
                      "Each cell is the median over rounds of that round's percentile, with the range over rounds in brackets. " +
                      "All times in ms. One machine runs the apps, PostgreSQL, RabbitMQ and this generator, so they compete for CPU.\n");
        md.AppendLine("```json\n" + env.Trim() + "\n```\n");

        md.AppendLine("## Floors (no sample code)\n");
        md.AppendLine("| Floor | n | p50 | p95 | p99 | max |\n|---|---|---|---|---|---|");
        foreach (var g in floors.GroupBy(f => f["floor"]))
        {
            var v = g.Select(f => double.Parse(f["ms"], CultureInfo.InvariantCulture)).Order().ToArray();
            md.AppendLine($"| {g.Key} | {v.Length} | {P(v, .5):F2} | {P(v, .95):F2} | {P(v, .99):F2} | {v[^1]:F2} |");
        }
        md.AppendLine("\n`db-commit`: one autocommitted single-row INSERT on one connection (a WAL flush). `broker-confirm`: one persistent 200 B publish awaiting its confirm on one channel.\n");

        md.AppendLine("## Operations, as the client sees them\n");
        md.AppendLine("Latency from sending the request to reading the response. Open-loop phases send at a fixed rate whatever the responses do; " +
                      "`sched p99` measures from the moment a request was due, so it includes waiting in the generator when the apps fall behind.\n");
        md.AppendLine("| Phase | Op | target/s | achieved/s | p50 | p95 | p99 | max | sched p99 | errors |\n|---|---|---|---|---|---|---|---|---|---|");
        foreach (var name in names)
            foreach (var op in reqs.Where(r => r["phase"] == name).Select(r => r["op"]).Distinct())
            {
                var rounds = measured.Where(p => p.Name == name).ToList();
                var per = rounds.Select(ph =>
                {
                    var rs = reqs.Where(r => r["phase"] == name && r["op"] == op && int.Parse(r["round"]) == ph.Round).ToList();
                    var lat = rs.Select(r => Ms(T(r["start"]), T(r["end"]))).Order().ToArray();
                    var sched = rs.Select(r => Ms(T(r["scheduled"]), T(r["end"]))).Order().ToArray();
                    var ok = rs.Count(r => r["status"].StartsWith('2'));
                    return (Lat: lat, Sched: sched, Rate: ok / (ph.End - ph.Start).TotalSeconds, Errors: rs.Count - ok);
                }).ToList();
                var target = rounds[0].Kind == "open" ? rounds[0].TargetRate.ToString("F0") : $"closed x{rounds[0].Concurrency}";
                md.AppendLine($"| {name} | {op} | {target} | {Cell(per.Select(p => p.Rate), "F0")} | {Cell(per, .5)} | {Cell(per, .95)} | {Cell(per, .99)} | " +
                              $"{Cell(per.Select(p => p.Lat.LastOrDefault()), "F1")} | {Cell(per.Select(p => P(p.Sched, .99)), "F1")} | {per.Sum(p => p.Errors)} |");
            }

        md.AppendLine("\n## Delivery stages, per event\n");
        md.AppendLine("Times come from the databases and one clock: `enqueued` is the event id's UUIDv7 time (made in the handler before its commit, " +
                      "1 ms resolution), `published` the orders outbox row's `processed_on_utc` (written by the worker's save after the broker confirmed), " +
                      "`received` the consumer's inbox marker time (`clock_timestamp()` when the handler's transaction inserts it, before the business write). " +
                      "`request→received` is the end-to-end figure: from the client sending the request to the consumer starting to handle the event. " +
                      "`published→shipping` can be negative: the consumer may start before the worker's save commits.\n");
        md.AppendLine("| Phase | Event | n | enqueued→published p50 / p99 | enqueued→shipping p50 / p99 | enqueued→billing p50 / p99 | request→shipping p50 / p95 / p99 | published→shipping p50 |\n|---|---|---|---|---|---|---|---|");
        foreach (var name in names)
            foreach (var kind in msgs.Where(m => m["phase"] == name).Select(m => m["kind"]).Distinct())
            {
                var rounds = measured.Where(p => p.Name == name).Select(p => p.Round).ToList();
                List<double[]> Stage(Func<Dictionary<string, string>, double?> f) => rounds.Select(r =>
                    msgs.Where(m => m["phase"] == name && m["kind"] == kind && int.Parse(m["round"]) == r).Select(f).OfType<double>().Order().ToArray()).ToList();
                var pub = Stage(m => Tn(m["published"]) is { } p ? Ms(T(m["enqueued"]), p) : null);
                var ship = Stage(m => Tn(m["shipping_received"]) is { } s ? Ms(T(m["enqueued"]), s) : null);
                var bill = Stage(m => Tn(m["billing_received"]) is { } b ? Ms(T(m["enqueued"]), b) : null);
                var e2e = Stage(m => Tn(m["shipping_received"]) is { } s ? Ms(T(m["req_start"]), s) : null);
                var hop = Stage(m => Tn(m["published"]) is { } p && Tn(m["shipping_received"]) is { } s ? Ms(p, s) : null);
                var n = msgs.Count(m => m["phase"] == name && m["kind"] == kind);
                md.AppendLine($"| {name} | {kind} | {n} | {Two(pub)} | {Two(ship)} | {Two(bill)} | {Cell(e2e, .5)} / {Cell(e2e, .95)} / {Cell(e2e, .99)} | {Cell(hop, .5)} |");
            }

        if (lives.Count > 0)
        {
            md.AppendLine("\n## The whole flow, per order (lifecycle phase)\n");
            md.AppendLine("Place an order, wait until billing holds its pending payment, capture it, wait until shipping marks the shipment paid. " +
                          "The two waits are observed by polling the databases every 5 ms, so each is late by up to about 5 ms plus a query.\n");
            md.AppendLine("| Step | p50 | p95 | p99 | max |\n|---|---|---|---|---|");
            var rounds = lives.Select(l => l["round"]).Distinct().ToList();
            void Step(string label, Func<Dictionary<string, string>, double> f)
            {
                var per = rounds.Select(r => lives.Where(l => l["round"] == r).Select(f).Order().ToArray()).ToList();
                md.AppendLine($"| {label} | {Cell(per, .5)} | {Cell(per, .95)} | {Cell(per, .99)} | {Cell(per.Select(p => p.LastOrDefault()), "F1")} |");
            }
            Step("place (request)", l => Ms(T(l["scheduled"]), T(l["place_end"])));
            Step("→ billing holds the payment", l => Ms(T(l["place_end"]), T(l["payment_seen"])));
            Step("capture (request)", l => Ms(T(l["capture_start"]), T(l["capture_end"])));
            Step("→ shipping marks it paid", l => Ms(T(l["capture_end"]), T(l["paid_seen"])));
            Step("**total**", l => Ms(T(l["scheduled"]), T(l["paid_seen"])));
        }

        md.AppendLine("\n## Inside the library, per process\n");
        md.AppendLine("The library's own histograms, cut by phase (from the phase start until its events drained) and pooled over rounds. " +
                      "`read`, `publish`, `save` and `transaction` are per dispatch batch (`read` includes polls that found nothing); " +
                      "`message_age_at_publish` is per message, from its id's time to the end of its batch's publish; `inbox.handler_duration` is per delivery; `inbox.message_age_at_handler` is per message, from its id's time to the start of its handler.\n");
        md.AppendLine("| Phase | App | Instrument | n | p50 | p95 | p99 | max |\n|---|---|---|---|---|---|---|---|");
        foreach (var name in names)
        {
            var windows = measured.Where(p => p.Name == name).Select(p => (p.Start, p.Drained)).ToList();
            foreach (var g in telemetry.Where(t => windows.Any(w => t.At >= w.Start && t.At <= w.Drained)).GroupBy(t => (t.App, t.Name)).OrderBy(g => g.Key))
            {
                var scale = g.Key.Name is "outbox.message_age_at_publish" or "inbox.message_age_at_handler" ? 1000 : 1; // seconds
                var v = g.Select(t => t.Value * scale).Order().ToArray();
                md.AppendLine($"| {name} | {g.Key.App} | {g.Key.Name} | {v.Length} | {P(v, .5):F2} | {P(v, .95):F2} | {P(v, .99):F2} | {v[^1]:F2} |");
            }
        }
        if (telemetry.Count == 0) md.AppendLine("| (no telemetry files: the apps were not stopped gracefully, or SAMPLE_TELEMETRY_RAW was not set) |||||||");

        md.AppendLine("\n## CPU\n");
        md.AppendLine("Cores used from the phase start until its events drained: each app from /proc/<pid>/stat, and the whole host (PostgreSQL, RabbitMQ and the generator included) from /proc/stat.\n");
        var apps = measured.SelectMany(p => p.AppCpuSeconds.Keys).Distinct().Order().ToList();
        md.AppendLine("| Phase | " + string.Join(" | ", apps) + " | host |\n|---|" + string.Concat(apps.Select(_ => "---|")) + "---|");
        foreach (var name in names)
        {
            var rounds = measured.Where(p => p.Name == name).ToList();
            double Cores(PhaseInfo p, double seconds) => seconds / (p.Drained - p.Start).TotalSeconds;
            md.AppendLine($"| {name} | " + string.Join(" | ", apps.Select(a => Cell(rounds.Select(p => Cores(p, p.AppCpuSeconds.GetValueOrDefault(a))), "F2"))) +
                          $" | {Cell(rounds.Select(p => Cores(p, p.HostBusySeconds)), "F2")} |");
        }

        var missing = measured.Sum(p => p.Missing);
        md.AppendLine($"\nEvents not delivered, or delivered with no saved publish outcome, by the end of their phase's drain: {missing}. Scheduler max lag (open loop): " +
                      $"{measured.Max(p => p.SchedulerMaxLagMs):F0} ms.");
        File.WriteAllText(Path.Combine(run, "results.md"), md.ToString());
        Console.WriteLine(Path.Combine(run, "results.md"));
    }

    private static string Cell(IEnumerable<double> perRound, string format)
    {
        var v = perRound.Where(x => !double.IsNaN(x)).Order().ToArray();
        if (v.Length == 0) return "–";
        var median = v[v.Length / 2];
        return v.Length == 1 || v[0].ToString(format) == v[^1].ToString(format)
            ? median.ToString(format)
            : $"{median.ToString(format)} [{v[0].ToString(format)}–{v[^1].ToString(format)}]";
    }

    private static string Cell(IEnumerable<(double[] Lat, double[] Sched, double Rate, int Errors)> per, double q) =>
        Cell(per.Select(p => P(p.Lat, q)), "F1");

    private static string Cell(List<double[]> perRound, double q) => Cell(perRound.Select(v => P(v, q)), "F1");

    private static string Two(List<double[]> perRound) =>
        perRound.All(v => v.Length == 0) ? "–" : $"{Cell(perRound, .5)} / {Cell(perRound, .99)}";

    private static List<Dictionary<string, string>> Rows(string run, string file)
    {
        var path = Path.Combine(run, file);
        if (!File.Exists(path)) return [];
        var lines = File.ReadAllLines(path);
        var header = lines[0].Split(',');
        return lines.Skip(1).Select(l => l.Split(',')).Select(p => header.Select((h, i) => (h, p[i])).ToDictionary(x => x.h, x => x.Item2)).ToList();
    }
}
