namespace Princz.Outbox.Persistence.Npgsql;

public readonly partial struct TransactionOutbox
{
    /// <summary>
    /// Stores <paramref name="message"/> in the transaction, to be sent at <paramref name="dueAt"/> or soon after, never before, and
    /// returns its id for <see cref="CancelScheduledAsync"/>. The id is also the message id on the wire. A process of the service
    /// must run <c>AddOutboxScheduleService</c>.
    /// </summary>
    /// <remarks>
    /// <para>The clock of the database decides when the message is due. A time in the past sends it as soon as possible. The
    /// message is serialized now, so a dispatcher must still know its type and format when it is sent.</para>
    /// <para>Everything else is as for <see cref="InsertAsync{T}(T, CancellationToken)"/>.</para>
    /// </remarks>
    /// <param name="message">The message, of any registered type.</param>
    /// <param name="dueAt">The earliest time at which it is sent.</param>
    /// <param name="ct">Cancels the insert; a cancellation while it runs aborts the transaction.</param>
    /// <exception cref="ArgumentNullException"><paramref name="message"/> is null.</exception>
    /// <exception cref="ArgumentException">As for <see cref="InsertAsync{T}(T, CancellationToken)"/>.</exception>
    /// <exception cref="InvalidOperationException">As for <see cref="InsertAsync{T}(T, CancellationToken)"/>.</exception>
    public ValueTask<Guid> ScheduleAsync<T>(T message, DateTimeOffset dueAt, CancellationToken ct = default) where T : notnull =>
        Writer.ScheduleAsync(_connection!, _transaction!, message, dueAt, null, ct);

    /// <summary>
    /// Schedules <paramref name="message"/> with <paramref name="options"/>, for example headers. Otherwise as
    /// <see cref="ScheduleAsync{T}(T, DateTimeOffset, CancellationToken)"/>. The call returns the event id, also when
    /// <see cref="OutboxPublishOptions.MessageId"/> sets another id for the wire.
    /// </summary>
    /// <param name="message">The message, of any registered type.</param>
    /// <param name="dueAt">The earliest time at which it is sent.</param>
    /// <param name="options">What goes with the message.</param>
    /// <param name="ct">Cancels the insert; a cancellation while it runs aborts the transaction.</param>
    /// <exception cref="ArgumentNullException"><paramref name="message"/> or <paramref name="options"/> is null.</exception>
    /// <exception cref="ArgumentException">As for <see cref="InsertAsync{T}(T, OutboxPublishOptions, CancellationToken)"/>.</exception>
    /// <exception cref="InvalidOperationException">As for <see cref="InsertAsync{T}(T, CancellationToken)"/>.</exception>
    public ValueTask<Guid> ScheduleAsync<T>(T message, DateTimeOffset dueAt, OutboxPublishOptions options, CancellationToken ct = default)
        where T : notnull
    {
        ArgumentNullException.ThrowIfNull(options);
        return Writer.ScheduleAsync(_connection!, _transaction!, message, dueAt, options, ct);
    }

    /// <summary>
    /// Cancels the scheduled message <paramref name="id"/> in the transaction. True: it was in time, and the message is never sent
    /// if the transaction commits. False: too late, the message is sent or about to be; also for an id that is not known.
    /// </summary>
    /// <remarks>
    /// When the message is on its way into the outbox at this moment, the call waits for the result, usually a few milliseconds.
    /// In a transaction above READ COMMITTED it can then fail with 40001: roll back and try again.
    /// </remarks>
    /// <param name="id">What <see cref="ScheduleAsync{T}(T, DateTimeOffset, CancellationToken)"/> returned.</param>
    /// <param name="ct">Cancels the statement; a cancellation while it runs aborts the transaction.</param>
    /// <exception cref="ArgumentException">The transaction is not the active one of its connection.</exception>
    /// <exception cref="InvalidOperationException">The handle is empty, or the transaction has ended.</exception>
    public ValueTask<bool> CancelScheduledAsync(Guid id, CancellationToken ct = default) =>
        Writer.CancelScheduledAsync(_connection!, _transaction!, id, ct);
}
