using Npgsql;

namespace Princz.Outbox.Outbox.UnitOfWork.Npgsql;

/// <summary>
/// Enlists business commands in the same transaction as outbox insertion. Use CommitAsync on the
/// unit of work; callers must not commit/dispose its connection or transaction independently.
/// </summary>
public interface INpgsqlOutboxUnitOfWork : IOutboxUnitOfWork
{
    NpgsqlConnection Connection { get; }
    NpgsqlTransaction Transaction { get; }
}
