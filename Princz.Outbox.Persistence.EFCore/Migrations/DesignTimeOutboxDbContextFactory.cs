using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Npgsql;

namespace Princz.Outbox.Persistence.EFCore.Migrations
{
    internal class DesignTimeOutboxDbContextFactory : IDesignTimeDbContextFactory<OutboxDbContext>
    {
        public OutboxDbContext CreateDbContext(string[] args)
        {
            var connectionStringBuilder = new NpgsqlConnectionStringBuilder
            {
                Host = "localhost",
                Port = 5432,
                Username = "postgres",
                Password = "postgres",
                Database = $"outbox-benchmark"
            };

            var optionsBuilder = new DbContextOptionsBuilder<OutboxDbContext>();
            optionsBuilder.UseNpgsql(connectionStringBuilder.ConnectionString);

            return new OutboxDbContext(optionsBuilder.Options);
        }
    }
}
