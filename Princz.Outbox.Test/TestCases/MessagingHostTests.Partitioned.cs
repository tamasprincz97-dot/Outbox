using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Princz.Messaging.RabbitMq;
using Princz.Outbox.Persistence.Npgsql;
using Princz.Outbox.Persistence.EFCore;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

// Send, schedule and Faulted<T> with outbox tables that are partitioned.
public sealed partial class MessagingHostTests
{
    [Fact]
    public async Task PartitionedOutbox_SendsSchedulesAndPublishesFaults()
    {
        const int count = 10;
        var queue = $"{_service}.take-charge";
        var name = "messaging_part_" + Guid.NewGuid().ToString("N");
        await ExecuteInAsync(TestDbContextFactory.ConnectionString, $"CREATE DATABASE {name}");
        var connectionString = new NpgsqlConnectionStringBuilder(TestDbContextFactory.ConnectionString) { Database = name }.ConnectionString;
        try
        {
            await using (var context = OutboxContentColumnsTests.CreateContext(TestLayout.Current, connectionString))
            {
                await context.Database.EnsureCreatedAsync();
                await context.Database.ExecuteSqlRawAsync(OutboxSchema.PostCreateSql(TestLayout.Current, schema: TestSchema.Current));
            }
            await ExecuteInAsync(connectionString, OutboxPartitioning.EnableSql(TestLayout.Current, TimeSpan.FromDays(1), 3, schema: TestSchema.Current));
            await ExecuteInAsync(connectionString, "CREATE TABLE host_effects (order_id uuid NOT NULL, what text NOT NULL)");
            var builder = new NpgsqlDataSourceBuilder(connectionString);
            builder.ConnectionStringBuilder.IncludeFailedBatchedCommand = true;
            await using var source = builder.Build();
            using var host = Host(m => m.SendsTo(queue).AddHandler<SendCharge>().AddHandler<TakeCharge>().AddHandler<NeverShips>().AddHandler<CancelOrder>().PublishFaults(),
                before: services => services.AddSingleton(new ChargeQueue(queue)).AddSingleton(source).AddOutboxPartitioning(TimeSpan.FromDays(1), 3),
                after: services => services.AddOutboxScheduleService(), source: source, deliveryLimit: 1);
            await host.StartAsync();

            var orders = await PublishAsync(host, count);
            var wanted = new[] { "taken recorded", "taken scheduled", $"Failed {_service}.never-ships" };
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(60);
            while (await RowsInAsync(source) < wanted.Length * count)
            {
                Assert.True(DateTime.UtcNow < deadline, "Not every effect is there in time.");
                await Task.Delay(50);
            }
            await host.StopAsync();

            foreach (var what in wanted)
            {
                Assert.Equal(orders.Order(), (await OrdersInAsync(source, what)).Order());
            }
            Assert.Equal((long)(wanted.Length * count), await RowsInAsync(source));
            // The tables really are partitioned.
            Assert.Equal('p', await ValueInAsync<char>(source, $"SELECT relkind FROM pg_class WHERE oid = '{TestLayout.Tables.FirstInsert}'::regclass"));
        }
        finally
        {
            NpgsqlConnection.ClearAllPools();
            await ExecuteInAsync(TestDbContextFactory.ConnectionString, $"DROP DATABASE {name} WITH (FORCE)");
        }
    }

    private static async Task ExecuteInAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<T> ValueInAsync<T>(NpgsqlDataSource source, string sql)
    {
        await using var command = source.CreateCommand(sql);
        return (T)(await command.ExecuteScalarAsync())!;
    }

    private static Task<long> RowsInAsync(NpgsqlDataSource source) => ValueInAsync<long>(source, "SELECT count(*) FROM host_effects");

    private static async Task<List<Guid>> OrdersInAsync(NpgsqlDataSource source, string what)
    {
        await using var command = source.CreateCommand("SELECT order_id FROM host_effects WHERE what = $1");
        command.Parameters.AddWithValue(what);
        await using var reader = await command.ExecuteReaderAsync();
        var orders = new List<Guid>();
        while (await reader.ReadAsync()) orders.Add(reader.GetGuid(0));
        return orders;
    }
}
