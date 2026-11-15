using Princz.Outbox.Test.ExampleServices.FirstMicroservice.Entities;
using Princz.Outbox.Test.TestContainers;
using Xunit;

namespace Princz.Outbox.Test.TestUtils.PostgreSql;

public abstract class TestDbTestBase(TestDbInDockerFixture testDbInDockerFixture) : IClassFixture<TestDbInDockerFixture>
{
    private readonly TestDbInDockerFixture _testDbInDockerFixture = testDbInDockerFixture;

    protected TestDbContextFactory<FirstMicroserviceDbContext> TestDbContextFactory => _testDbInDockerFixture.TestDbInDocker.TestDbContextFactory;
}
