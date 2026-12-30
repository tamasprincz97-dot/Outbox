using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Containers;
using DotNet.Testcontainers.Networks;
using RabbitMQ.Client;
using Testcontainers.RabbitMq;
using Xunit;

namespace Princz.Outbox.Test.TestUtils;

/// <summary>
/// Three RabbitMQ 4.4 nodes in one cluster. Tests connect to the first; a quorum queue with two members, one of them on the last
/// node, has no majority while that node is stopped, and the cluster itself keeps one.
/// </summary>
public sealed class RabbitMqClusterFixture : IAsyncLifetime
{
    private const int Nodes = 3;
    private const int CookieOwner = 100, CookieGroup = 101;
    private const UnixFileModes CookieMode = UnixFileModes.UserRead;
    private readonly INetwork _network = new NetworkBuilder().Build();
    private readonly RabbitMqContainer[] _nodes;

    public RabbitMqClusterFixture()
    {
        var discovery = "cluster_formation.peer_discovery_backend = classic_config\n" +
            string.Concat(Enumerable.Range(1, Nodes).Select(i => $"cluster_formation.classic_config.nodes.{i} = rabbit@rabbit{i}\n"));
        _nodes = Enumerable.Range(1, Nodes).Select(i => new RabbitMqBuilder("rabbitmq:4.4-alpine")
            .WithNetwork(_network).WithNetworkAliases($"rabbit{i}").WithHostname($"rabbit{i}")
            .WithResourceMapping(System.Text.Encoding.ASCII.GetBytes(discovery), "/etc/rabbitmq/conf.d/90-cluster.conf")
            .WithResourceMapping("outboxtestcluster"u8.ToArray(), "/var/lib/rabbitmq/.erlang.cookie", CookieOwner, CookieGroup, CookieMode)
            .Build()).ToArray();
    }

    public async Task InitializeAsync()
    {
        await _network.CreateAsync();
        await Task.WhenAll(_nodes.Select(node => node.StartAsync()));
        await WaitForAllNodesAsync();
    }

    public async Task DisposeAsync()
    {
        await Task.WhenAll(_nodes.Select(node => node.DisposeAsync().AsTask()));
        await _network.DisposeAsync();
    }

    /// <summary>A new connection to the first node.</summary>
    public Task<IConnection> ConnectAsync(CancellationToken ct = default) => ConnectAsync(0, ct);

    private Task<IConnection> ConnectAsync(int node, CancellationToken ct = default) =>
        new ConnectionFactory { Uri = new Uri(_nodes[node].GetConnectionString()) }.CreateConnectionAsync(ct);

    /// <summary>A quorum queue that the last node leads, with one more member.</summary>
    public async Task DeclareOnTheLastNodeAsync(string queue)
    {
        await using var connection = await ConnectAsync(Nodes - 1);
        await using var channel = await connection.CreateChannelAsync();
        await channel.QueueDeclareAsync(queue, durable: true, exclusive: false, autoDelete: false, arguments: new Dictionary<string, object?>
        {
            ["x-queue-type"] = "quorum", ["x-quorum-initial-group-size"] = 2, ["x-queue-leader-locator"] = "client-local",
        });
    }

    /// <summary>Kills the last node, as a machine that is lost.</summary>
    public async Task LoseTheLastNodeAsync() => await _nodes[^1].StopAsync();

    public async Task ReturnTheLastNodeAsync()
    {
        if (_nodes[^1].State != TestcontainersStates.Running) await _nodes[^1].StartAsync();
        await WaitForAllNodesAsync();
    }

    private async Task WaitForAllNodesAsync()
    {
        // Each node counts itself and its peers; a cluster that never formed would let the tests pass or fail for another reason.
        var deadline = DateTime.UtcNow.AddMinutes(1);
        while (true)
        {
            var result = await _nodes[0].ExecAsync(["rabbitmqctl", "eval", "length(rabbit_nodes:list_running())."]);
            if (result.Stdout.Trim() == $"{Nodes}") return;
            Assert.True(DateTime.UtcNow < deadline, $"The cluster has not formed: {result.Stdout} {result.Stderr}");
            await Task.Delay(200);
        }
    }
}
