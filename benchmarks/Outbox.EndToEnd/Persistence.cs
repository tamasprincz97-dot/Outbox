using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using NpgsqlTypes;
using Princz.Outbox;
using Princz.Outbox.Persistence.EFCore;
using Princz.Outbox.Persistence.Npgsql;

namespace Outbox.EndToEnd;

internal static partial class Program
{
    private static void ConfigureInbox(IServiceCollection services, NpgsqlDataSource source, Settings settings)
    {
        TimeSpan? lockWaitTimeout = settings.InboxLockTimeoutMilliseconds == 0
            ? null
            : TimeSpan.FromMilliseconds(settings.InboxLockTimeoutMilliseconds);

        switch (settings.Inbox)
        {
            case "npgsql":
                services.AddNpgsqlInboxServices(source, lockWaitTimeout);
                return;
            case "ef":
            case "ef-raw":
            case "ef-empty":
                services.AddDbContextFactory<BenchmarkInboxDbContext>(options => options.UseNpgsql(source));
                break;
            case "ef-pooled":
            case "ef-pooled-raw":
            case "ef-pooled-empty":
                services.AddPooledDbContextFactory<BenchmarkInboxDbContext>(options => options.UseNpgsql(source));
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(settings), settings.Inbox, "Unknown benchmark inbox mode.");
        }

        services.AddInboxServices<BenchmarkInboxDbContext>(lockWaitTimeout);
    }

    private static async ValueTask WriteInboxBusinessAsync(IInboxProcessingSession session, BenchmarkEvent message,
        Settings settings, CancellationToken ct)
    {
        if (settings.EmptyHandler) return;
        if (settings.Inbox is "ef" or "ef-pooled")
        {
            // The EF inbox session saves the tracked writes when it commits the claimed markers.
            var context = ((IEFCoreInboxProcessingSession)session).DbContext;
            context.Add(new InboxBusinessRow { MessageId = message.OutboxMessageId, PayloadLength = message.Text.Length });
            return;
        }

        await InsertInboxBusinessAsync((NpgsqlTransaction)session.Transaction, message, ct);
    }

    private static async ValueTask InsertInboxBusinessAsync(NpgsqlTransaction transaction, BenchmarkEvent message, CancellationToken ct)
    {
        await using var insert = new NpgsqlCommand(
            "INSERT INTO bench_business (message_id, payload_length) VALUES ($1, $2)", transaction.Connection, transaction);
        insert.Parameters.Add(new NpgsqlParameter<Guid> { NpgsqlDbType = NpgsqlDbType.Uuid, TypedValue = message.OutboxMessageId });
        insert.Parameters.Add(new NpgsqlParameter<int> { NpgsqlDbType = NpgsqlDbType.Integer, TypedValue = message.Text.Length });
        await insert.ExecuteNonQueryAsync(ct);
    }

    /// <summary>One statement for the group's new messages, as a set-based consumer writes them.</summary>
    private static async ValueTask WriteInboxBusinessGroupAsync(IInboxProcessingSession session, List<BenchmarkEvent> messages,
        CancellationToken ct)
    {
        var transaction = (NpgsqlTransaction)session.Transaction;
        await using var insert = new NpgsqlCommand(
            "INSERT INTO bench_business (message_id, payload_length) SELECT * FROM unnest($1, $2)", transaction.Connection, transaction);
        insert.Parameters.Add(new NpgsqlParameter<Guid[]>
        {
            NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid, TypedValue = [.. messages.Select(static message => message.OutboxMessageId)]
        });
        insert.Parameters.Add(new NpgsqlParameter<int[]>
        {
            NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Integer, TypedValue = [.. messages.Select(static message => message.Text.Length)]
        });
        await insert.ExecuteNonQueryAsync(ct);
    }

    private static async ValueTask WriteProducerBusinessAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        BenchmarkEvent[] messages, bool oneBusinessWritePerTransaction, CancellationToken ct)
    {
        if (oneBusinessWritePerTransaction)
        {
            // The first event's ID identifies the operation in this fixture. All its events have the same payload size.
            await using var operation = new NpgsqlCommand("""
                INSERT INTO bench_producer (operation_id, event_count, payload_length) VALUES ($1, $2, $3)
                """, connection, transaction);
            operation.Parameters.Add(new NpgsqlParameter<Guid> { NpgsqlDbType = NpgsqlDbType.Uuid, TypedValue = messages[0].OutboxMessageId });
            operation.Parameters.Add(new NpgsqlParameter<int> { NpgsqlDbType = NpgsqlDbType.Integer, TypedValue = messages.Length });
            operation.Parameters.Add(new NpgsqlParameter<int> { NpgsqlDbType = NpgsqlDbType.Integer, TypedValue = messages[0].Text.Length });
            await operation.ExecuteNonQueryAsync(ct);
            return;
        }

        var ids = new Guid[messages.Length];
        var payloadLengths = new int[messages.Length];
        for (var index = 0; index < messages.Length; index++)
        {
            ids[index] = messages[index].OutboxMessageId;
            payloadLengths[index] = messages[index].Text.Length;
        }

        await using var insert = new NpgsqlCommand("""
            INSERT INTO bench_producer (message_id, payload_length)
            SELECT message_id, payload_length
            FROM unnest($1::uuid[], $2::integer[]) AS business(message_id, payload_length)
            """, connection, transaction);
        insert.Parameters.Add(new NpgsqlParameter<Guid[]> { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid, TypedValue = ids });
        insert.Parameters.Add(new NpgsqlParameter<int[]> { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Integer, TypedValue = payloadLengths });
        await insert.ExecuteNonQueryAsync(ct);
    }

    private sealed class BenchmarkInboxDbContext : OutboxDbContext
    {
        public BenchmarkInboxDbContext(DbContextOptions<BenchmarkInboxDbContext> options) : base(options) { }

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            var business = modelBuilder.Entity<InboxBusinessRow>();
            business.ToTable("bench_business");
            business.HasKey(row => row.MessageId);
            business.Property(row => row.MessageId).HasColumnName("message_id").ValueGeneratedNever();
            business.Property(row => row.PayloadLength).HasColumnName("payload_length");
        }
    }

    private sealed class InboxBusinessRow
    {
        public Guid MessageId { get; init; }
        public int PayloadLength { get; init; }
    }
}
