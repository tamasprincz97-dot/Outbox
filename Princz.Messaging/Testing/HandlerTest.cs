using System.Text.Json;
using CommunityToolkit.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Princz.Outbox;
using Princz.Outbox.Persistence.Npgsql;

namespace Princz.Messaging.Testing;

/// <summary>
/// Runs an <see cref="IHandle{T}"/> without a database or a broker, and returns what it recorded:
/// <c>var result = await new HandlerTest().RunAsync(new ShipOrder(), new OrderPlaced(id));</c>
/// </summary>
/// <remarks>
/// <para>The handler gets the message as it is, and a context of its own that records and refuses as in production. PostgreSQL
/// never sees the statements, so whether they are right, and how many rows <see cref="MessageContext.ExecuteOne"/> changes, needs a test
/// with a database.</para>
/// <para>An exception of the handler, also of a cancellation, leaves <c>RunAsync</c> unchanged, and what was recorded is dropped as in
/// production.</para>
/// <para>An event with a <see cref="MessageAttribute"/> needs no registration here. A host must still know it, by
/// <see cref="MessagingBuilder.AddHandlers"/> or <see cref="MessagingBuilder.AddMessages"/>. The same holds for a queue and <c>SendsTo</c>.</para>
/// </remarks>
public sealed class HandlerTest
{
    // As AddMessaging.
    private static readonly IOutboxSerializer Json = new SystemTextJsonOutboxSerializer(JsonSerializerOptions.Web);

    /// <summary>The id of the message, by default the same one in every test.</summary>
#pragma warning disable MA0176 // As the text that a failed test shows.
    public Guid MessageId { get; init; } = new("01980000-0000-7000-8000-000000000001");
#pragma warning restore MA0176

    /// <summary>Serializes the events. Null for the one of the container, or else for JSON as <c>AddMessaging</c> sets it.</summary>
    public IOutboxSerializer? Serializer { get; init; }

    /// <summary>The clock that checks the ids of events, which may not lie ahead of it. Null for the one of the container, or else for the
    /// system's. A handler that needs the time takes a <see cref="TimeProvider"/> itself.</summary>
    public TimeProvider? Time { get; init; }

    /// <summary>Calls <paramref name="handler"/> once.</summary>
    /// <param name="handler">The handler.</param>
    /// <param name="message">The message.</param>
    /// <param name="ct">What the handler gets.</param>
    public Task<HandlerTestResult> RunAsync<T>(IHandle<T> handler, T message, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return RunAsync(handler, message, null, ct);
    }

    /// <summary>Takes the handler from a new scope of <paramref name="services"/>, calls it once, and ends the scope.</summary>
    /// <param name="services">Knows the handler and what it needs.</param>
    /// <param name="message">The message.</param>
    /// <param name="ct">What the handler gets.</param>
    /// <typeparam name="THandler">An <see cref="IHandle{T}"/> of <typeparamref name="T"/>.</typeparam>
    /// <typeparam name="T">The message.</typeparam>
    public async Task<HandlerTestResult> RunAsync<THandler, T>(IServiceProvider services, T message, CancellationToken ct = default) where THandler : class
    {
        ArgumentNullException.ThrowIfNull(services);
        if (MessagingBuilder.IsInTransaction(typeof(THandler))) return RefuseTransaction(typeof(THandler));
        await using var scope = services.CreateAsyncScope();
        return scope.ServiceProvider.GetRequiredService<THandler>() is IHandle<T> handler
            ? await RunAsync(handler, message, scope.ServiceProvider, ct)
            : ThrowHelper.ThrowInvalidOperationException<HandlerTestResult>($"{typeof(THandler)} is no IHandle<{typeof(T).Name}>.");
    }

    /// <summary>Always throws: an <see cref="IHandleInTransaction{T}"/> needs a real PostgreSQL.</summary>
    /// <exception cref="NotSupportedException">Always.</exception>
#pragma warning disable CA1822, S2325 // Found by the same call as the others.
    public Task<HandlerTestResult> RunAsync<T>(IHandleInTransaction<T> handler, T message, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return Task.FromResult(RefuseTransaction(handler.GetType()));
    }
#pragma warning restore CA1822, S2325

    private static HandlerTestResult RefuseTransaction(Type handler) => ThrowHelper.ThrowNotSupportedException<HandlerTestResult>(
        $"{handler} has IHandleInTransaction<T>. It works in an open transaction, so its test needs a real PostgreSQL, for example in a container. HandlerTest runs only IHandle<T>.");

    private async Task<HandlerTestResult> RunAsync<T>(IHandle<T> handler, T message, IServiceProvider? services, CancellationToken ct)
    {
        var serializer = Serializer ?? services?.GetService<IOutboxSerializer>() ?? Json;
        var writer = new NpgsqlOutboxWriter(serializer, Time ?? services?.GetService<TimeProvider>() ?? TimeProvider.System) { RegistersNamedMessages = true };
        // All of it new for each run: a context that escaped can reach no other one.
        using var batch = new NpgsqlRecordedBatch(writer, consumerId: 0);
        var pool = new RecordedSqlPool();
        var context = new MessageContext(batch, pool);
        context.Open(MessageId);
        try { await handler.HandleAsync(message, context, ct); }
        finally { context.Close(); }
        // Refuses an empty id, as it would in production.
        batch.Keep(MessageId);
        return HandlerTestResult.Copy(batch, pool, serializer);
    }
}
