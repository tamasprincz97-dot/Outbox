using CommunityToolkit.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Princz.Outbox.Persistence.Npgsql;

namespace Princz.Outbox.Persistence.EFCore;

/// <summary>The publishing call of <see cref="IOutbox"/> for an EF Core context.</summary>
public static class DbContextOutboxExtensions
{
    /// <summary>
    /// The handle that stages events on <paramref name="db"/>. Its normal save stores them with its other changes, and the owner of
    /// an outer transaction commits them. The handle has no save or commit of its own. It allocates nothing after the first call
    /// on a context. Do not keep it beyond the unit of work: after a pooled context went back, every call on it throws.
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="db"/> does not implement <see cref="IOutboxDbContext"/>.</exception>
    /// <exception cref="InvalidOperationException">
    /// The context has no <see cref="OutboxSaveChangesInterceptor"/> (<c>options.UseOutbox(serviceProvider)</c>), so nothing staged
    /// would ever be stored.
    /// </exception>
    public static DbContextOutbox For(this IOutbox outbox, DbContext db)
    {
        ArgumentNullException.ThrowIfNull(outbox);
        ArgumentNullException.ThrowIfNull(db);
        if (db is not IOutboxDbContext)
            ThrowHelper.ThrowArgumentException(nameof(db), $"The context must implement {nameof(IOutboxDbContext)}.");
        return new DbContextOutbox(db, OutboxSaveChangesInterceptor.StagedRowsOf(db), db.ContextId);
    }
}

/// <summary>
/// Stages events on one EF Core context, as tracked outbox rows. Get it from <c>outbox.For(db)</c>. The context's save stores
/// them; the dispatcher is woken once they are committed. An empty handle (<c>default</c>) refuses every call.
/// </summary>
public readonly struct DbContextOutbox
{
    private readonly DbContext? _db;
    private readonly StagedRows? _rows;
    private readonly DbContextId _lease;

    internal DbContextOutbox(DbContext db, StagedRows rows, DbContextId lease) => (_db, _rows, _lease) = (db, rows, lease);

    /// <summary>
    /// Stages <paramref name="message"/> as a row of the context and returns its event id: the id the event has if the save, and
    /// any transaction around it, commits. Its runtime type must be registered (<c>AddType</c>); it needs no interface of this
    /// library. The content, the trace (<c>Activity.Current</c>) and the correlation id (<see cref="IOutboxCorrelated"/>) are read
    /// now, so a later change of the object is not stored. A message with <see cref="IOutboxEvent"/> keeps its own id; another
    /// message gets a new one. Parallel calls on one context are safe with each other, but not beside other work on the context.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// The handle is empty or its pooled context went back, the type is not registered, or the context already holds an event
    /// with this id, also one added with AddPendingMessage. Or another interceptor calls this while a save runs without a
    /// transaction under <c>AutoTransactionBehavior.Never</c>. Nothing is staged, and the context stays usable.
    /// </exception>
    public Guid Stage<T>(T message) where T : notnull => StageCore(message, null, null);

    /// <summary>
    /// Stages <paramref name="message"/> under <paramref name="eventId"/>, for a caller that made the id before a first attempt.
    /// Otherwise as <see cref="Stage{T}(T)"/>. A message with <see cref="IOutboxEvent"/> must carry the same id.
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="eventId"/> is empty, or differs from the id of the message.</exception>
    /// <exception cref="InvalidOperationException">As for <see cref="Stage{T}(T)"/>.</exception>
    public Guid Stage<T>(T message, Guid eventId) where T : notnull => StageCore(message, eventId, null);

    /// <summary>
    /// Stages <paramref name="message"/> with <paramref name="options"/>: the event id, and the outside message id
    /// that goes on the wire. Otherwise as <see cref="Stage{T}(T)"/>; the call returns the event id. Write the
    /// name of the argument, <c>options: new() { ... }</c>, because a bare <c>new()</c> does not tell which overload is meant.
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="message"/> or <paramref name="options"/> is null.</exception>
    /// <exception cref="ArgumentException">The event id is empty or differs from the id of the message; the message id is
    /// empty, or the message is an <see cref="IOutboxEvent"/>, whose own id goes on the wire. Otherwise as
    /// <see cref="Stage{T}(T)"/>.</exception>
    public Guid Stage<T>(T message, OutboxPublishOptions options) where T : notnull
    {
        ArgumentNullException.ThrowIfNull(options);
        return StageCore(message, options.EventId, options.MessageId);
    }

    private Guid StageCore<T>(T message, Guid? given, Guid? messageId) where T : notnull
    {
        ArgumentNullException.ThrowIfNull(message);
        if (_db is null || _rows is null)
            ThrowHelper.ThrowInvalidOperationException("This handle is empty. Get one from outbox.For(db).");
        if (_db.ContextId != _lease)
            ThrowHelper.ThrowInvalidOperationException("The context of this handle went back to its pool. Call outbox.For(db) again.");
        if (given == Guid.Empty)
            ThrowHelper.ThrowArgumentException("eventId", "The event id is empty.");
        // Read once: a getter may give another id each time.
        Guid? own = message is IOutboxEvent outboxEvent ? OutboxEventId.Of(outboxEvent) : null;
        if (own is not null && given is not null && own != given)
            ThrowHelper.ThrowArgumentException("eventId", $"{message.GetType().Name} carries its own id, which differs from {given}.");
        var eventId = given ?? own ?? OutboxMessageIds.New();
        OutboxSaveChangesInterceptor.Stage(_db, _rows, message, eventId, OutboxEventId.MetadataOf(message, messageId));
        return eventId;
    }
}
