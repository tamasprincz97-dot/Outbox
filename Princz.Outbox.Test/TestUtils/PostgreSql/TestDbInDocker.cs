using Princz.Outbox.Test.ExampleServices.FirstMicroservice.Entities;
using Princz.Outbox.Test.TestContainers;

namespace Princz.Outbox.Test.TestUtils.PostgreSql
{
    public sealed class TestDbInDocker(Func<Testcontainers.PostgreSql.PostgreSqlBuilder, Testcontainers.PostgreSql.PostgreSqlBuilder>? configure = null)
        : DbInDocker(configure)
    {
        public TestDbContextFactory<FirstMicroserviceDbContext> TestDbContextFactory { get; private set; } = null!;

        public override async Task InitializeAsync()
        {
            await base.InitializeAsync();

            TestDbContextFactory = new TestDbContextFactory<FirstMicroserviceDbContext>(ConnectionString);
        }
    }
}
