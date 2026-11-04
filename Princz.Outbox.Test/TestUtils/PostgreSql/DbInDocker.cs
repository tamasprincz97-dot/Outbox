using Testcontainers.PostgreSql;
using Xunit;

namespace Princz.Outbox.Test.TestUtils.PostgreSql
{
    /// <summary>
    /// Abstract base class for a DB in a docker container.
    /// </summary>
    /// <remarks>
    /// A new Postgres container is created for every test, with a clean DB. 
    /// Therefore there's no need to clean up data in DB tables.
    /// </remarks>
    public abstract class DbInDocker : IAsyncLifetime
    {

        private readonly PostgreSqlContainer _postgreSqlContainer;

        protected DbInDocker(Func<PostgreSqlBuilder, PostgreSqlBuilder>? additionalPostgreSqlBuilder = null)
        {
            var postgreSqlBuilder = new PostgreSqlBuilder().WithImage("postgres:17-alpine");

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

