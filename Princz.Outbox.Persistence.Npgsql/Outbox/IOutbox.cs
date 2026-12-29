namespace Princz.Outbox.Persistence.Npgsql;

/// <summary>
/// The publishing calls of the outbox. Inject it and name where the event goes: <c>outbox.For(db).Stage(message)</c> stages it on
/// an EF Core context (package Princz.Outbox.Persistence.EFCore), and that context's save stores it. The service holds no events
/// and belongs to no database: a handle uses the configuration of what it names. <c>AddOutboxWriter</c> and
/// <c>AddNpgsqlOutboxServices</c> register it. It is not meant to be replaced by a fake in tests: the handles are concrete.
/// </summary>
#pragma warning disable CA1040 // The calls are extension methods of the packages that know the place an event goes to.
public interface IOutbox;
#pragma warning restore CA1040

/// <summary>The one implementation of <see cref="IOutbox"/>. It has no state.</summary>
internal sealed class OutboxService : IOutbox;
