using Testcontainers.PostgreSql;
using Xunit;

namespace Princz.Outbox.Test.TestUtils.PostgreSql
{
    /// <summary>
    /// Abstract base class for a DB in a docker container.
    /// </summary>
    /// <remarks>
    /// One container per fixture, shared by the tests that use it, so each test truncates the tables it reads.
    /// </remarks>
    public abstract class DbInDocker : IAsyncLifetime
    {

        private readonly PostgreSqlContainer _postgreSqlContainer;

        protected DbInDocker(Func<PostgreSqlBuilder, PostgreSqlBuilder>? additionalPostgreSqlBuilder = null)
        {
            var postgreSqlBuilder = new PostgreSqlBuilder().WithImage("postgres:17.11-alpine");

            if (additionalPostgreSqlBuilder != null)
                postgreSqlBuilder = additionalPostgreSqlBuilder(postgreSqlBuilder);

            _postgreSqlContainer = postgreSqlBuilder.Build();
        }

        public string ConnectionString => _postgreSqlContainer.GetConnectionString() + ";Include Error Detail=true;";

        public virtual async Task InitializeAsync()
        {
            await _postgreSqlContainer.StartAsync();
        }

        public virtual async Task DisposeAsync()
        {
            await _postgreSqlContainer.DisposeAsync();
        }
    }
}

