using Testcontainers.PostgreSql;
using Xunit;

namespace Princz.Outbox.Test.TestUtils.PostgreSql;

/// <summary>
/// Abstract base class for a DB in a docker container.
/// </summary>
/// <remarks>
/// One container per fixture, shared by the tests that use it, so each test truncates the tables it reads.
/// </remarks>
public abstract class DbInDocker : IAsyncLifetime
{

    /// <summary>The PostgreSQL image; OUTBOX_TEST_POSTGRES_IMAGE chooses another one, for example postgres:18-alpine.</summary>
    private static string Image { get; } = Environment.GetEnvironmentVariable("OUTBOX_TEST_POSTGRES_IMAGE") is { Length: > 0 } image
        ? image
        : "postgres:17.11-alpine";

    private readonly PostgreSqlContainer _postgreSqlContainer;

    protected DbInDocker(Func<PostgreSqlBuilder, PostgreSqlBuilder>? additionalPostgreSqlBuilder = null)
    {
        var postgreSqlBuilder = new PostgreSqlBuilder(Image);

        if (additionalPostgreSqlBuilder != null)
            postgreSqlBuilder = additionalPostgreSqlBuilder(postgreSqlBuilder);

        _postgreSqlContainer = postgreSqlBuilder.Build();
    }

    public string ConnectionString => _postgreSqlContainer.GetConnectionString() + ";Include Error Detail=true;";

    public virtual async Task InitializeAsync()
    {
        await _postgreSqlContainer.StartAsync();
    }

    /// <summary>Stops the server, for an outage. Keep the connection string valid across a restart with a fixed port binding.</summary>
    public Task StopAsync() => _postgreSqlContainer.StopAsync();

    /// <summary>Starts a stopped server again with its data.</summary>
    public Task StartAsync() => _postgreSqlContainer.StartAsync();

    public virtual async Task DisposeAsync()
    {
        await _postgreSqlContainer.DisposeAsync();
    }
}

