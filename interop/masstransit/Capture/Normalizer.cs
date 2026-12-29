using System.Globalization;
using System.Text.RegularExpressions;

namespace Interop.Capture;

/// <summary>Marks the values that change from run to run, so that two recordings compare equal.</summary>
sealed class Normalizer(IReadOnlyList<(string Value, string Mark)> literals, DateTimeOffset now)
{
    private static readonly TimeSpan NearNow = TimeSpan.FromDays(1);
    private static readonly Regex GuidPattern = new(@"\b[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}\b");
    private static readonly Regex TimePattern = new(@"\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(?:\.\d{1,7})?(?:Z|(?:[+-]|\\u002[Bb])\d{2}:\d{2})?");
    private static readonly Regex ProcessIdPattern = new(@"(processId\\?""\s*:\s*)[1-9]\d*", RegexOptions.IgnoreCase);
    // MassTransit names a bus's temporary endpoint {machine}_{process}_bus_{random}, with the machine name stripped of signs.
    private static readonly Regex BusEndpointPattern = new(@"[^/?""\s]*?_([A-Za-z0-9.]+)_bus_[0-9a-z]+");
    private static readonly Regex ConsumerTagPattern = new("amq\\.ctag-[A-Za-z0-9_-]+");
    private readonly Dictionary<string, string> _ids = [];

    /// <summary>Also marks this machine's name, runtime version and operating system, which MassTransit sends.</summary>
    public static Normalizer ForThisHost(IEnumerable<(string Value, string Mark)> literals) => new(
        [.. literals, (Environment.MachineName, "<machine>"), (Environment.OSVersion.ToString(), "<os>"),
            (Environment.Version.ToString(), "<runtime>")],
        DateTimeOffset.UtcNow);

    /// <summary>GUIDs other than <see cref="Fixed"/>'s become <c>&lt;id-N&gt;</c>, numbered by first appearance, so a
    /// value that appears twice keeps one mark. Times within a day of the run become <c>&lt;now&gt;</c>.</summary>
    public string Text(string text)
    {
        foreach (var (value, mark) in literals)
            if (value.Length > 0) text = text.Replace(value, mark, StringComparison.Ordinal);
        text = GuidPattern.Replace(text, m =>
        {
            var id = m.Value.ToLowerInvariant();
            if (Fixed.Guids.Contains(id)) return m.Value;
            if (!_ids.TryGetValue(id, out var mark)) _ids[id] = mark = $"<id-{_ids.Count + 1}>";
            return mark;
        });
        text = TimePattern.Replace(text, m => IsNearNow(m.Value) ? "<now>" : m.Value);
        text = ProcessIdPattern.Replace(text, "$1<pid>");
        text = ConsumerTagPattern.Replace(text, "amq.ctag-<random>");
        return BusEndpointPattern.Replace(text, "<machine>_$1_bus_<random>");
    }

    public bool IsNearNow(string? time) =>
        DateTimeOffset.TryParse(time?.Replace("\\u002B", "+", StringComparison.OrdinalIgnoreCase), CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal, out var parsed) && (parsed - now).Duration() < NearNow;

    public string Timestamp(long unixSeconds) =>
        (DateTimeOffset.FromUnixTimeSeconds(unixSeconds) - now).Duration() < NearNow ? "<now>" : unixSeconds.ToString(CultureInfo.InvariantCulture);

    /// <summary>The checks of this class; <c>Interop.Capture selfcheck</c> runs them.</summary>
    public static void SelfCheck()
    {
        var now = new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);
        var n = new Normalizer([("localhost:5999", "<broker>"), ("box1", "<machine>")], now);
        Check(n.Text("rabbitmq://localhost:5999/vh/box1_Interop_bus_abc123xyz?temporary=true"),
            "rabbitmq://<broker>/vh/<machine>_Interop_bus_<random>?temporary=true");
        Check(n.Text("\"messageId\":\"0B5D0000-1111-2222-3333-444455556666\",\"other\":\"7a5d0000-1111-2222-3333-444455556666\",\"again\":\"0b5d0000-1111-2222-3333-444455556666\""),
            "\"messageId\":\"<id-1>\",\"other\":\"<id-2>\",\"again\":\"<id-1>\"");
        Check(n.Text(Fixed.OrderId.ToString()), Fixed.OrderId.ToString());
        Check(n.Text("\"sentTime\":\"2026-12-28T11:59:58.1234567Z\",\"placed\":\"2020-01-02T03:04:05Z\""),
            "\"sentTime\":\"<now>\",\"placed\":\"2020-01-02T03:04:05Z\"");
        Check(n.Text("2026-12-28T13:00:01\\u002B01:00"), "<now>");
        Check(n.Text("{\"processId\": 4711, \"ProcessId\":12}"), "{\"processId\": <pid>, \"ProcessId\":<pid>}");
        Check(n.Text("{\\\"ProcessId\\\":4711}"), "{\\\"ProcessId\\\":<pid>}");
        Check(n.Text("{\"ProcessId\":0}"), "{\"ProcessId\":0}");
        Check(n.Text("rabbitmq://h/BOX1SANITIZED_InteropCapture_bus_8nbyyyfc?temporary=true"),
            "rabbitmq://h/<machine>_InteropCapture_bus_<random>?temporary=true");
        Check(n.Text("\"amq.ctag-sn-hBpArRFWxYVvdgxLrVA\""), "\"amq.ctag-<random>\"");
        Check(n.IsNearNow("2026-12-28T11:00:00Z") && !n.IsNearNow("7401-08-08T11:53:40Z") && !n.IsNearNow(null) ? "ok" : "wrong", "ok");
        Check(n.Timestamp(now.ToUnixTimeSeconds() - 3), "<now>");
        Check(n.Timestamp(1577934245), "1577934245");
        Console.WriteLine("selfcheck passed");
    }

    private static void Check(string actual, string expected)
    {
        if (actual != expected) throw new InvalidOperationException($"selfcheck: expected {expected}{Environment.NewLine}got {actual}");
    }
}
