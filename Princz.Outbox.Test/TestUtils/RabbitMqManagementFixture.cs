using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Testcontainers.RabbitMq;
using Xunit;
using Amqp091 = RabbitMQ.Client;

namespace Princz.Outbox.Test.TestUtils;

/// <summary>
/// One RabbitMQ 4.4 broker with its management interface turned on, for tests that read the topology back as the broker
/// reports it and that add virtual hosts and users.
/// </summary>
public sealed class RabbitMqManagementFixture : IAsyncLifetime
{
    private const int ManagementPort = 15672;

    private readonly RabbitMqContainer _container = new RabbitMqBuilder("rabbitmq:4.4-alpine")
        .WithResourceMapping("[rabbitmq_management]."u8.ToArray(), "/etc/rabbitmq/enabled_plugins")
        .WithPortBinding(ManagementPort, true)
        .Build();

    private HttpClient? _http;
    private Uri _amqp = null!;

    private HttpClient Http => _http ?? throw new InvalidOperationException("The broker is not started.");

    public async Task InitializeAsync()
    {
        await _container.StartAsync();
        _amqp = new Uri(_container.GetConnectionString());
        _http = new HttpClient { BaseAddress = new Uri($"http://{_container.Hostname}:{_container.GetMappedPublicPort(ManagementPort)}/api/") };
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes(Uri.UnescapeDataString(_amqp.UserInfo))));
        // The management listener can start a moment after the broker reports itself started.
        for (var attempt = 0; ; attempt++)
        {
            try { (await _http.GetAsync("overview")).EnsureSuccessStatusCode(); break; }
            catch (HttpRequestException) when (attempt < 50) { await Task.Delay(200); }
        }
    }

    public async Task DisposeAsync()
    {
        _http?.Dispose();
        await _container.DisposeAsync();
    }

    /// <summary>The AMQP URI of <paramref name="vhost"/>, as the container's user or as another one.</summary>
    public Uri Amqp(string vhost, string? user = null, string? password = null)
    {
        var userInfo = user is null ? _amqp.UserInfo : $"{Uri.EscapeDataString(user)}:{Uri.EscapeDataString(password!)}";
        return new Uri($"amqp://{userInfo}@{_amqp.Host}:{_amqp.Port}/{Uri.EscapeDataString(vhost)}");
    }

    public Task<Amqp091.IConnection> ConnectAsync(string vhost, string? user = null, string? password = null) =>
        new Amqp091.ConnectionFactory { Uri = Amqp(vhost, user, password) }.CreateConnectionAsync();

    /// <summary>A new virtual host, with every right for the container's user.</summary>
    public async Task AddVirtualHostAsync(string vhost)
    {
        (await Http.PutAsync($"vhosts/{Uri.EscapeDataString(vhost)}", null)).EnsureSuccessStatusCode();
        await SetPermissionsAsync(vhost, Uri.UnescapeDataString(_amqp.UserInfo.Split(':')[0]), ".*");
    }

    /// <summary>A user with the read and write rights on <paramref name="vhost"/> and the given configure right.</summary>
    public async Task AddUserAsync(string user, string password, string vhost, string configure)
    {
        (await Http.PutAsJsonAsync($"users/{Uri.EscapeDataString(user)}", new { password, tags = "" })).EnsureSuccessStatusCode();
        await SetPermissionsAsync(vhost, user, configure);
    }

    private async Task SetPermissionsAsync(string vhost, string user, string configure) =>
        (await Http.PutAsJsonAsync($"permissions/{Uri.EscapeDataString(vhost)}/{Uri.EscapeDataString(user)}",
            new { configure, write = ".*", read = ".*" })).EnsureSuccessStatusCode();

    /// <summary>
    /// The exchanges and the bindings between exchanges of <paramref name="vhost"/>, sorted, one line each. The broker's own
    /// exchanges and those of a MassTransit bus endpoint are left out.
    /// </summary>
    public async Task<string[]> TopologyAsync(string vhost)
    {
        var path = Uri.EscapeDataString(vhost);
        List<string> lines = [];
        using (var exchanges = await JsonDocument.ParseAsync(await Http.GetStreamAsync($"exchanges/{path}")))
            foreach (var e in exchanges.RootElement.EnumerateArray())
            {
                var name = e.GetProperty("name").GetString()!;
                if (name.Length == 0 || name.StartsWith("amq.", StringComparison.Ordinal) || name.Contains("_bus_", StringComparison.Ordinal)) continue;
                lines.Add($"exchange {name} type={e.GetProperty("type")} durable={e.GetProperty("durable").GetBoolean()} " +
                    $"auto_delete={e.GetProperty("auto_delete").GetBoolean()} internal={e.GetProperty("internal").GetBoolean()} " +
                    $"arguments={e.GetProperty("arguments").GetRawText()}");
            }
        using (var bindings = await JsonDocument.ParseAsync(await Http.GetStreamAsync($"bindings/{path}")))
            foreach (var b in bindings.RootElement.EnumerateArray())
                if (b.GetProperty("destination_type").GetString() == "exchange")
                    lines.Add($"binding {b.GetProperty("source")} -> {b.GetProperty("destination")} " +
                        $"routing_key=\"{b.GetProperty("routing_key")}\" arguments={b.GetProperty("arguments").GetRawText()}");
        lines.Sort(StringComparer.Ordinal);
        return [.. lines];
    }
}
