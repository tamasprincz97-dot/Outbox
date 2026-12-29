using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.EntityFrameworkCore.Update;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Npgsql.EntityFrameworkCore.PostgreSQL.Update.Internal;

namespace Princz.Outbox.Persistence.EFCore;

/// <summary>What <see cref="OutboxWriterServiceCollectionExtensions.AddOutboxWriter"/> registers.</summary>
public sealed class OutboxWriterOptions
{
    /// <summary>Null uses the <see cref="IOutboxSerializer"/> from DI. An explicit serializer must agree with any existing registration.</summary>
    public IOutboxSerializer? Serializer { get; set; }

    /// <summary>
    /// Registers <typeparamref name="T"/> under <paramref name="id"/> in <see cref="MessageTypeHelper"/> at once. The same pair
    /// again is a no-op; a different pairing throws, so a conflict fails at startup. Any type can be registered: a message staged
    /// with <c>outbox.For(db).Stage</c> needs no interface of this library. <c>AddPendingMessage</c> and the units of work still
    /// take only <see cref="IOutboxEvent"/>.
    /// </summary>
    public OutboxWriterOptions AddType<T>(int id) where T : notnull
    {
        MessageTypeHelper.Add(id, typeof(T));
        return this;
    }
}

/// <summary>One registration for EF writers: the serializer, the type ids and the <see cref="OutboxSaveChangesInterceptor"/>.</summary>
public static class OutboxWriterServiceCollectionExtensions
{
    /// <summary>
    /// Registers a singleton <see cref="OutboxSaveChangesInterceptor"/> built from the registered <see cref="IOutboxSerializer"/>,
    /// <see cref="TimeProvider"/>, <see cref="OutboxOptions"/> id checks and, when one is registered, <see cref="IOutboxNotifier"/>.
    /// Also registers <see cref="Npgsql.IOutbox"/>, as <c>AddNpgsqlOutboxServices</c> does; the order of the two does not matter.
    /// Attach it to each context with <see cref="UseOutbox"/>. A context-bound add on a context without it throws; an ambient
    /// message that only such contexts save is dropped silently. A save with events on a
    /// context whose schema is not that of the host throws, and a host that has a context on a schema of its own but no
    /// <c>AddOutboxServices</c> needs <c>AddOutboxSchema</c> with the same name.
    /// </summary>
    /// <exception cref="InvalidOperationException">The explicit serializer conflicts with a serializer already registered.</exception>
    public static IServiceCollection AddOutboxWriter(this IServiceCollection services, Action<OutboxWriterOptions>? configure = null)
    {
        var options = new OutboxWriterOptions();
        configure?.Invoke(options);
        var configuredSerializer = options.Serializer;
        if (configuredSerializer is not null)
        {
            if (services.Any(descriptor => descriptor.ServiceType == typeof(IOutboxSerializer) && !descriptor.IsKeyedService
                && !ReferenceEquals(descriptor.ImplementationInstance, configuredSerializer)))
                throw new InvalidOperationException("An IOutboxSerializer is already registered. Omit the writer's Serializer option to reuse it.");

            services.TryAddSingleton(configuredSerializer);
        }

        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<Npgsql.IOutbox>(static sp => new Npgsql.OutboxService(sp));
        services.TryAddSingleton(sp =>
        {
            var serializer = sp.GetRequiredService<IOutboxSerializer>();
            if (configuredSerializer is not null && !ReferenceEquals(serializer, configuredSerializer))
                throw new InvalidOperationException("The configured outbox writer serializer was replaced. Register one IOutboxSerializer.");

            var outbox = sp.GetService<IOptions<OutboxOptions>>()?.Value;
            if (outbox is not null)
            {
                var validation = OutboxOptionsValidator.ValidateWriterIdOptions(outbox);
                if (validation.Failed)
                    throw new OptionsValidationException(Options.DefaultName, typeof(OutboxOptions), validation.Failures);
            }

            return new OutboxSaveChangesInterceptor(serializer, sp.GetRequiredService<TimeProvider>(),
                outbox?.MaxIdClockSkew, outbox?.MaxIdAge, sp.GetService<IOutboxNotifier>())
            {
                // Asked for at the first save: the store can come from a context that has this interceptor.
                HostSchema = () => Npgsql.NpgsqlOutboxServiceCollectionExtensions.KnownSchema(sp),
            };
        });
        return services;
    }

    /// <summary>
    /// Registers <see cref="IStandaloneOutbox"/>, the one-line call for a message without business data, on the database of
    /// <typeparamref name="TContext"/>. Each call takes a context from a new scope, uses only its connection and gives both back.
    /// Any registration of the context works, the pooled ones included; when the scope has none, an
    /// <see cref="IDbContextFactory{TContext}"/> of the application is asked. The table layout and schema come from the model. It works
    /// alone, also in a job process without a dispatcher and without <see cref="UseOutbox"/>; it needs a registered
    /// <see cref="IOutboxSerializer"/> and message types, which <see cref="AddOutboxWriter"/> brings.
    /// </summary>
    /// <remarks>
    /// <para>Values that the application sets on the context of a request, such as a tenant, are missing in the new scope, and with
    /// a pooled context they can be those of an earlier request. Do not use it for a context that chooses its database or schema
    /// from such a value.</para>
    /// <para>The errors are those of <c>AddStandaloneOutbox(dataSource)</c>: the execution strategy of the context is not used, so it
    /// neither repeats the call nor wraps an error. A context that comes with an open connection is refused. The database role
    /// needs INSERT and SELECT on the outbox tables. A host that runs the worker logs an Error at start when this database or layout
    /// is not the one that it dispatches.</para>
    /// </remarks>
    /// <exception cref="InvalidOperationException">An <see cref="IStandaloneOutbox"/> is already registered.</exception>
    public static IServiceCollection AddStandaloneOutbox<TContext>(this IServiceCollection services) where TContext : DbContext, IOutboxDbContext =>
        Npgsql.NpgsqlOutboxServiceCollectionExtensions.AddStandaloneOutbox(services, $"{nameof(AddStandaloneOutbox)}<{typeof(TContext).Name}>",
            static sp => new EFCoreStandaloneOutbox<TContext>(sp.GetRequiredService<IServiceScopeFactory>(),
                Npgsql.OutboxService.NewWriter(sp, EFCoreStandaloneOutbox<TContext>.Sql(sp))),
            EFCoreStandaloneOutbox<TContext>.Target);

    /// <summary>Adds the interceptor that <see cref="AddOutboxWriter"/> registered to this context's options.</summary>
    public static DbContextOptionsBuilder UseOutbox(this DbContextOptionsBuilder builder, IServiceProvider serviceProvider) =>
        builder.AddInterceptors(serviceProvider.GetRequiredService<OutboxSaveChangesInterceptor>());

    /// <summary>
    /// Lets a <c>SaveChanges</c> that only inserts, outside a transaction, run in one round trip: EF sends its batch without
    /// <c>BEGIN</c> and <c>COMMIT</c>, and PostgreSQL runs a batch with one Sync as one implicit transaction, so the save
    /// stays atomic. Off unless called; the same idea as <see cref="OutboxOptions.CommitWithInsert"/> for the Npgsql writers.
    /// A batch with an update or a delete, more than one batch, an explicit, ambient or <c>Always</c> transaction and a
    /// retrying execution strategy keep EF's transaction. PostgreSQL has committed before EF reads the results, so any error
    /// raised after that (a row a trigger dropped, a generated value EF cannot read, a command interceptor that throws) fails
    /// the save with its rows stored, and a connection lost after the batch was sent leaves the outcome unknown. Do not save
    /// again on the same context after such an error; check what was stored first. It replaces the provider-internal
    /// <c>NpgsqlModificationCommandBatchFactory</c>, so a provider update can break it.
    /// </summary>
    public static DbContextOptionsBuilder UseCommitWithInsert(this DbContextOptionsBuilder builder) =>
        builder.ReplaceService<IModificationCommandBatchFactory, CommitWithInsertBatchFactory>();
}

// EF1001: Npgsql's batch types are internal API; UseCommitWithInsert says a provider update can break it. IDE0290: a primary
// constructor would keep the dependencies twice, here and in the base (CS9107).
#pragma warning disable EF1001, IDE0290
/// <summary>Npgsql's batches, of which an insert-only one needs no transaction unless a retrying strategy runs the save.</summary>
internal sealed class CommitWithInsertBatchFactory : NpgsqlModificationCommandBatchFactory
{
    private const int DefaultMaxBatchSize = 1000;
    private readonly ModificationCommandBatchFactoryDependencies _dependencies;
    private readonly IExecutionStrategy _strategy;
    private readonly int _maxBatchSize;

    public CommitWithInsertBatchFactory(ModificationCommandBatchFactoryDependencies dependencies, IDbContextOptions options,
        IExecutionStrategy strategy) : base(dependencies, options)
    {
        _dependencies = dependencies;
        _strategy = strategy;
        // The limit NpgsqlModificationCommandBatchFactory reads; its constructor has validated it.
        _maxBatchSize = RelationalOptionsExtension.Extract(options).MaxBatchSize ?? DefaultMaxBatchSize;
    }

    // A caller's strategy around the save is ExecutionStrategy.Current; a retrying one would repeat a batch whose outcome a
    // lost connection left unknown. Read per batch: one AsyncLocal read and a virtual call.
    public override ModificationCommandBatch Create() =>
        ((IExecutionStrategy?)ExecutionStrategy.Current ?? _strategy).RetriesOnFailure
            ? base.Create()
            : new InsertOnlyBatch(_dependencies, _maxBatchSize);

    private sealed class InsertOnlyBatch(ModificationCommandBatchFactoryDependencies dependencies, int maxBatchSize)
        : NpgsqlModificationCommandBatch(dependencies, maxBatchSize)
    {
        // EF checks the row count of an UPDATE or DELETE after the batch, which would then be committed already.
        public override bool RequiresTransaction
        {
            get
            {
                var commands = ModificationCommands;
                for (var i = 0; i < commands.Count; i++)
                {
                    if (commands[i].EntityState != EntityState.Added) return base.RequiresTransaction;
                }
                return false;
            }
        }
    }
}
#pragma warning restore EF1001, IDE0290
