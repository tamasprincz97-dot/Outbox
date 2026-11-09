using Princz.Outbox.Outbox.Database;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Npgsql;

namespace Princz.Outbox.Migrations.Split
{
    internal class DesignTimeOutboxSplitDbContextFactory : IDesignTimeDbContextFactory<OutboxSplitDbContext>
    {
        public OutboxSplitDbContext CreateDbContext(string[] args)
        {
            var connectionStringBuilder = new NpgsqlConnectionStringBuilder
            {
                Host = "localhost",
                Port = 5432,
                Username = "postgres",
                Password = "postgres",
                Database = "outbox-benchmark"
            };

            var optionsBuilder = new DbContextOptionsBuilder<OutboxSplitDbContext>();
            optionsBuilder.UseNpgsql(connectionStringBuilder.ConnectionString);

            return new OutboxSplitDbContext(optionsBuilder.Options);
        }
    }
}
