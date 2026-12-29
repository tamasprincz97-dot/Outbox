using System.Data.Common;
using System.Runtime.ExceptionServices;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Princz.Outbox.Persistence.Npgsql;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

// The two samples of "One message without business data" in docs/guide.md, copied here word for word: the retry loop over every
// sequence of outcomes, and both once on a real server.
public sealed class StandaloneOutboxRetryTests(LayoutDatabases databases) : IClassFixture<LayoutDatabases>
{
    static StandaloneOutboxRetryTests() => MessageTypeHelper.Add(9963, typeof(RefreshSearchIndex));

    public enum Outcome { Stored, AlreadyStored, Unknown, Transient, Permanent, Canceled }

    private static async Task PublishOnceAsync(IStandaloneOutbox standalone, Guid shopId, CancellationToken ct)
    {
        await standalone.PublishInNewTransactionAsync(new RefreshSearchIndex(shopId), ct);
    }

    private static async Task PublishWithRetryAsync(IStandaloneOutbox standalone, RefreshSearchIndex message, CancellationToken ct)
    {
        var eventId = OutboxMessageIds.New();              // once, before the first attempt
        OutboxCommitUnknownException? unknown = null;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                if (attempt > 1) await Task.Delay(TimeSpan.FromSeconds(attempt - 1 + Random.Shared.NextDouble()), ct);   // not all at once
                await standalone.PublishInNewTransactionAsync(message, eventId, ct);
                return;
            }
            catch (OutboxCommitUnknownException ex) when (attempt < 3) { unknown = ex; }
            catch (DbException ex) when (ex.IsTransient && attempt < 3) { }   // for example: the server is still restarting
            // A later cancellation or error must not hide that an earlier attempt may have stored the message.
            catch (Exception ex) when (unknown is not null && ex is not OutboxCommitUnknownException)
            {
                // ex is not part of what is thrown, so log it here.
                ExceptionDispatchInfo.Throw(unknown);   // keeps its stack trace
            }
        }
    }

    private sealed class Scripted(Outcome[] outcomes, CancellationTokenSource? cancelAfterFirst = null) : IStandaloneOutbox
    {
        public List<Guid> Ids { get; } = [];
        public List<Exception> Thrown { get; } = [];

        public Task<OutboxPublishReceipt> PublishInNewTransactionAsync<T>(T message, CancellationToken ct = default) where T : notnull =>
            throw new NotSupportedException("The loop must pass its id.");

        public Task<OutboxPublishReceipt> PublishInNewTransactionAsync<T>(T message, OutboxPublishOptions options, CancellationToken ct = default)
            where T : notnull => throw new NotSupportedException("The loop passes its id alone.");

        public Task<OutboxPublishReceipt> PublishInNewTransactionAsync<T>(T message, Guid eventId, CancellationToken ct = default) where T : notnull
        {
            var outcome = outcomes[Ids.Count];
            Ids.Add(eventId);
            cancelAfterFirst?.Cancel();
            Exception? ex = outcome switch
            {
                Outcome.Unknown => new OutboxCommitUnknownException([eventId], new IOException()),
                Outcome.Transient => new NpgsqlException("restarting", new IOException()),
                Outcome.Permanent => new InvalidOperationException("another message"),
                Outcome.Canceled => new OperationCanceledException(),
                _ => null,
            };
            if (ex is null) return Task.FromResult(new OutboxPublishReceipt(eventId, (OutboxStoreResult)(outcome + 1)));
            Thrown.Add(ex);
            return Task.FromException<OutboxPublishReceipt>(ex);
        }
    }

    // Success only after a success, never more than three attempts, one id, and an unknown outcome that is never hidden.
    [Fact]
    public async Task TheLoop_OverEverySequenceOfOutcomes()
    {
        var all = Enum.GetValues<Outcome>();
        var sequences = from a in all from b in all from c in all select new[] { a, b, c };
        await Task.WhenAll(sequences.Select(async sequence =>
        {
            var outbox = new Scripted(sequence);
            var error = await Record.ExceptionAsync(() => PublishWithRetryAsync(outbox, new(Guid.Empty), default));

            var end = Array.FindIndex(sequence, static o => o is not (Outcome.Unknown or Outcome.Transient));
            var attempts = end < 0 ? 3 : end + 1;
            var succeeded = end >= 0 && sequence[end] is Outcome.Stored or Outcome.AlreadyStored;
            var expected = succeeded ? null : outbox.Thrown.OfType<OutboxCommitUnknownException>().LastOrDefault() ?? outbox.Thrown[^1];
            Assert.True(ReferenceEquals(expected, error) && outbox.Ids.Count == attempts && outbox.Ids.Distinct().Count() == 1,
                TestSchema.In($"{string.Join(", ", sequence)}: {error?.GetType().Name ?? "returned"} after {outbox.Ids.Count} attempts"));
        }));
    }

    [Theory]
    [InlineData(Outcome.Unknown)]
    [InlineData(Outcome.Transient)]
    public async Task CanceledWhileTheLoopWaits_KeepsAnUnknownOutcome(Outcome first)
    {
        using var cancel = new CancellationTokenSource();
        var outbox = new Scripted([first], cancel);

        var error = await Record.ExceptionAsync(() => PublishWithRetryAsync(outbox, new(Guid.Empty), cancel.Token));

        if (first == Outcome.Unknown) Assert.Same(outbox.Thrown[0], error);
        else Assert.IsAssignableFrom<OperationCanceledException>(error);
        Assert.Single(outbox.Ids);
    }

    [Theory]
    [InlineData(OutboxStorageLayout.SingleTable)]
    [InlineData(OutboxStorageLayout.Split)]
    public async Task TheSamples_OnARealServer_StoreOneMessageEach_AlsoAfterALostAnswer(OutboxStorageLayout layout)
    {
        var cs = new NpgsqlConnectionStringBuilder(databases.Factory(layout).ConnectionString);
        await using var direct = NpgsqlDataSource.Create(cs.ConnectionString);
        await using var proxy = PausableTcpProxy.Start(cs.Host!, cs.Port);
        (cs.Host, cs.Port, cs.MaxPoolSize) = ("127.0.0.1", proxy.Port, 1);
        await using var source = NpgsqlDataSource.Create(cs.ConnectionString);
        var services = new ServiceCollection().AddSingleton(NpgsqlOutboxWriterTests.Serializer);
        services.AddOutboxStorageLayout(layout).AddTestSchema().AddStandaloneOutbox(source);
        await using var provider = services.BuildServiceProvider();
        var standalone = provider.GetRequiredService<IStandaloneOutbox>();
        async Task<long> RowsAsync()
        {
            await using var count = direct.CreateCommand($"SELECT count(*) FROM {OutboxTestTables.For(layout).FirstInsert} WHERE type_id = 9963");
            return (long)(await count.ExecuteScalarAsync())!;
        }

        await PublishOnceAsync(standalone, Guid.CreateVersion7(), default);
        Assert.Equal(1L, await RowsAsync());

        proxy.CutServerAfter(0);
        var publish = PublishWithRetryAsync(standalone, new(Guid.CreateVersion7()), default);
        // The first attempt has stored the message; the loop waits at least a second before the next one.
        for (var i = 0; i < 90 && await RowsAsync() < 2; i++) await Task.Delay(10);
        proxy.CutServerAfter(long.MaxValue);
        await publish;

        Assert.Equal(2L, await RowsAsync());
    }
}
