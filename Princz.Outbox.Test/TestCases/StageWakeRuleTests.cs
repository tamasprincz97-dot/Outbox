using System.Data.Common;
using System.Transactions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using Princz.Outbox.Persistence.EFCore;
using Princz.Outbox.Persistence.Npgsql;
using Princz.Outbox.Test.ExampleServices.FirstMicroservice.Entities;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

/// <summary>An ordinary message: no interface of the library.</summary>
public sealed record WakeEvent(int N) : IWakeMessage
{
    public string? Note { get; set; }
}

// The 251 cases of the wake rule (Q5 in docs/design/2026-12-26-adoption-questions-q5-q30.md), each on both layouts, with
// synchronous and asynchronous calls. Each run checks the stored rows and the number of signals separately: one useful signal
// for each commit that stores events, needless ones only where a case allows them. The twelve cases that Q5 names under "What
// the rule does not see" are pinned with the result named there.
public sealed class StageWakeRuleTests(LayoutDatabases databases) : IClassFixture<LayoutDatabases>
{
    public static TheoryData<string> Cases() => new(WakeCases.All.Select(c => c.Key));

    [Fact]
    public void TheCases_Are251() => Assert.Equal(251, WakeCases.All.Count);

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task Stage_WakesTheDispatcherAsTheRuleSays(string key)
    {
        var c = WakeCases.All.Single(x => x.Key == key);
        var failures = new List<string>();
        foreach (var layout in new[] { OutboxStorageLayout.SingleTable, OutboxStorageLayout.Split })
        foreach (var isAsync in new[] { false, true })
        {
            var e = new WakeEnv(databases.Factory(layout).ConnectionString, layout == OutboxStorageLayout.Split, isAsync);
            e.Reset();
            string? error = null;
            try { await c.Run(e).WaitAsync(TimeSpan.FromSeconds(60)); }
            catch (Exception ex) { error = ex.GetType().Name + ": " + ex.Message.Split('\n')[0]; }
            var rows = e.Stored().Count;
            var missed = e.Missed();
            var useful = e.Signals - e.Needless;
            var ok = error is null && rows == c.Rows && useful == c.Want && missed == c.Missed && e.Late == c.Late
                && (c.Needless is { } needless ? e.Needless == needless : e.Needless <= c.Allowed);
            if (!ok)
                failures.Add($"{layout}/{(isAsync ? "async" : "sync")}: rows {rows}/{c.Rows}, useful {useful}/{c.Want}, needless {e.Needless}, "
                    + $"missed {missed}/{c.Missed}, late {e.Late}/{c.Late} {error}");
        }
        Assert.True(failures.Count == 0, key + "\n" + string.Join("\n", failures));
    }
}

public sealed record WakeCase(string Group, string Name, int Rows, int Want, int Allowed, Func<WakeEnv, Task> Run)
{
    public string Key => Group + ": " + Name;
    /// <summary>Pinned: the exact number of needless signals.</summary>
    public int? Needless { get; init; }
    public int Late { get; init; }
    public int Missed { get; init; }
}

/// <summary>One run: its own interceptor and notifier, and the dispatcher's view of the table.</summary>
public sealed class WakeEnv : IOutboxNotifier
{
    public const int TypeId = 9951;
    private static readonly IOutbox Outbox = new OutboxService();
    private readonly HashSet<Guid> _seen = [];
    private OutboxSaveChangesInterceptor? _w, _w2;
    private int _n;

    static WakeEnv() => MessageTypeHelper.Add(TypeId, typeof(WakeEvent));

    public WakeEnv(string cs, bool split, bool isAsync) => (Cs, SplitLayout, Async) = (cs, split, isAsync);

    public string Cs { get; }
    public bool SplitLayout { get; }
    public bool Async { get; }
    public int Signals, Needless, Late, Base;

    // One instance, as UseOutbox registers it, and a second one for the case that needs another object.
    private OutboxSaveChangesInterceptor W => _w ??= new(TestDataFactory.JsonOutboxSerializer, TimeProvider.System, notifier: this);
    private OutboxSaveChangesInterceptor W2 => _w2 ??= new(TestDataFactory.JsonOutboxSerializer, TimeProvider.System, notifier: this);
    private string Table => SplitLayout ? TestSchema.In("outbox.outbox_message_records") : TestSchema.In("outbox.outbox_messages");

    // The dispatcher: wakes and looks at the table.
    public void SignalNewMessages()
    {
        Interlocked.Increment(ref Signals);
        var stored = Stored();
        stored.ExceptWith(_seen);
        if (stored.Count == 0) Needless++;
        _seen.UnionWith(stored);
    }

    public ValueTask WaitAsync(CancellationToken ct) => ValueTask.CompletedTask;

    public int Missed() { var stored = Stored(); stored.ExceptWith(_seen); return stored.Count; }
    public void NoteLate() { if (Late == 0) Late = Missed(); }

    public HashSet<Guid> Stored()
    {
        using var c = new NpgsqlConnection(Cs + ";Enlist=false;Application Name=observer");
        c.Open();
        using var k = new NpgsqlCommand("select id from " + Table, c);
        using var r = k.ExecuteReader();
        var s = new HashSet<Guid>();
        while (r.Read()) s.Add(r.GetGuid(0));
        return s;
    }

    public void Sql(string q)
    {
        using var c = new NpgsqlConnection(Cs + ";Enlist=false;Application Name=observer");
        c.Open();
        using var k = new NpgsqlCommand(q, c);
        k.ExecuteNonQuery();
    }

    public void Reset() => Sql((SplitLayout ? TestSchema.In("truncate outbox.outbox_message_records, outbox.outbox_message_state") : TestSchema.In("truncate outbox.outbox_messages"))
        + ", data.products; create unique index if not exists products_dup on data.products (name) where name = 'dup'");

    public FirstMicroserviceDbContext Db(IInterceptor[]? before = null, IInterceptor[]? after = null, bool retry = false,
        NpgsqlConnection? conn = null, Action<DbContextOptionsBuilder>? more = null, bool own = false, bool none = false) =>
        SplitLayout ? new SplitTestDbContext(Opt<SplitTestDbContext>(before, after, retry, conn, more, own, none))
            : new TestDbContext(Opt<TestDbContext>(before, after, retry, conn, more, own, none));

    public DbContextOptions<T> Opt<T>(IInterceptor[]? before = null, IInterceptor[]? after = null, bool retry = false,
        NpgsqlConnection? conn = null, Action<DbContextOptionsBuilder>? more = null, bool own = false, bool none = false) where T : DbContext
    {
        var b = new DbContextOptionsBuilder<T>();
        b.ConfigureWarnings(x => x.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
        void N(Npgsql.EntityFrameworkCore.PostgreSQL.Infrastructure.NpgsqlDbContextOptionsBuilder n) { if (retry) n.EnableRetryOnFailure(5, TimeSpan.FromMilliseconds(10), null); }
        if (conn is null) b.UseNpgsql(Cs, N); else b.UseNpgsql(conn, N);
        foreach (var i in before ?? []) b.AddInterceptors(i);
        if (!none) b.AddInterceptors(own ? W2 : W);
        foreach (var i in after ?? []) b.AddInterceptors(i);
        more?.Invoke(b);
        return b.Options;
    }

    public async Task<int> Save(DbContext db, bool accept = true) => Async ? await db.SaveChangesAsync(accept) : db.SaveChanges(accept);
    public async Task<IDbContextTransaction> Begin(DbContext db) => Async ? await db.Database.BeginTransactionAsync() : db.Database.BeginTransaction();
    public async Task Commit(IDbContextTransaction t) { if (Async) await t.CommitAsync(); else t.Commit(); }
    public async Task Rollback(IDbContextTransaction t) { if (Async) await t.RollbackAsync(); else t.Rollback(); }
    public static async Task<Exception?> Try(Func<Task> f) { try { await f(); return null; } catch (Exception e) { return e; } }
    public void Kill(DbContext db) => Sql($"select pg_terminate_backend({((NpgsqlConnection)db.Database.GetDbConnection()).ProcessID})");
    public Guid Stage(DbContext db, Guid? id = null) => Outbox.For(db).Stage(new WakeEvent(Interlocked.Increment(ref _n)), id ?? OutboxMessageIds.New());
    public static void Business(FirstMicroserviceDbContext db, string? name = null) => db.Products.Add(new Product { Name = name ?? Guid.NewGuid().ToString() });
}

/// <summary>Runs a hook in SavingChanges and SavedChanges, both sync and async, or answers the save.</summary>
public sealed class WakeHook(Action<DbContext>? saving = null, Action<DbContext>? saved = null, Func<int?>? answer = null) : SaveChangesInterceptor
{
    public bool On = true;
    private bool _in;
    private InterceptionResult<int> S(DbContextEventData d, InterceptionResult<int> r)
    {
        if (_in || !On) return r;
        if (saving is not null) { _in = true; try { saving(d.Context!); } finally { _in = false; } }
        return answer?.Invoke() is { } n ? InterceptionResult<int>.SuppressWithResult(n) : r;
    }
    private void D(DbContext c) { if (_in || !On || saved is null) return; _in = true; try { saved(c); } finally { _in = false; } }
    public override InterceptionResult<int> SavingChanges(DbContextEventData d, InterceptionResult<int> r) => S(d, r);
    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData d, InterceptionResult<int> r, CancellationToken ct = default) => new(S(d, r));
    public override int SavedChanges(SaveChangesCompletedEventData d, int r) { D(d.Context!); return r; }
    public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData d, int r, CancellationToken ct = default) { D(d.Context!); return new(r); }
}

/// <summary>Kills the connection right before the first n commits.</summary>
public sealed class WakeKillCommit(WakeEnv env, int n) : DbTransactionInterceptor
{
    private int _n = n;
    private void K(TransactionEventData d) { if (_n-- > 0) env.Kill(d.Context!); }
    public override InterceptionResult TransactionCommitting(DbTransaction t, TransactionEventData d, InterceptionResult r) { K(d); return r; }
    public override ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction t, TransactionEventData d, InterceptionResult r, CancellationToken ct = default) { K(d); return new(r); }
}

#pragma warning disable MA0051, S138 // One list of cases, kept as the probe that found them wrote it.
public static class WakeCases
{
    public static IReadOnlyList<WakeCase> All { get; } = Build();

    private static void Check(bool ok, string what) { if (!ok) throw new InvalidOperationException("CHECK " + what); }
    private static OutboxMessageEntity Row(FirstMicroserviceDbContext db, Guid id) => db.ChangeTracker.Entries<OutboxMessageEntity>().Single(x => x.Entity.Id == id).Entity;
    private static async Task Later(WakeEnv e, FirstMicroserviceDbContext db) { e.NoteLate(); WakeEnv.Business(db); await e.Save(db); }
    private static async Task LaterTx(WakeEnv e, FirstMicroserviceDbContext db) { e.NoteLate(); using var t = await e.Begin(db); WakeEnv.Business(db); await e.Save(db); await e.Commit(t); }
    private static async Task<FirstMicroserviceDbContext> Failed(WakeEnv e)
    {
        e.Sql("insert into data.products (name) values ('dup')"); var db = e.Db(); WakeEnv.Business(db, "dup"); e.Stage(db);
        Check(await WakeEnv.Try(() => e.Save(db)) is DbUpdateException, "23505"); return db;
    }

    private static List<WakeCase> Build()
    {
        var cases = new List<WakeCase>();
        var Group = "original";
        // rows: events stored at the end. want: useful signals, one for each commit that stores events. allowed: needless signals
        // that count as correct.
        void C(string n, int rows, Func<WakeEnv, Task> f, int allowed = 0, int want = -1) => cases.Add(new(Group, n, rows, want >= 0 ? want : rows > 0 ? 1 : 0, allowed, f));
        static void B(FirstMicroserviceDbContext db, string? name = null) => WakeEnv.Business(db, name);
        var Try = WakeEnv.Try;

        C("plain save", 1, async e => { using var db = e.Db(); B(db); e.Stage(db); await e.Save(db); Check(e.Signals == 1, "at once"); await Later(e, db); });
        C("plain save, AutoDetectChanges off", 1, async e => { using var db = e.Db(); db.ChangeTracker.AutoDetectChangesEnabled = false; B(db); e.Stage(db); await e.Save(db); Check(!db.ChangeTracker.AutoDetectChangesEnabled, "flag kept"); await Later(e, db); });
        C("plain save, UseCommitWithInsert", 1, async e => { using var db = e.Db(more: o => o.UseCommitWithInsert()); B(db); e.Stage(db); await e.Save(db); await Later(e, db); });
        C("three events, one save", 3, async e => { using var db = e.Db(); B(db); e.Stage(db); e.Stage(db); e.Stage(db); await e.Save(db); });
        C("transaction, commit", 1, async e => { using var db = e.Db(); using (var t = await e.Begin(db)) { B(db); e.Stage(db); await e.Save(db); Check(e.Signals == 0, "early"); await e.Commit(t); } await Later(e, db); });
        C("transaction, commit, UseCommitWithInsert", 1, async e => { using var db = e.Db(more: o => o.UseCommitWithInsert()); using (var t = await e.Begin(db)) { B(db); e.Stage(db); await e.Save(db); await e.Commit(t); } await Later(e, db); });
        C("transaction, rollback, then other work", 0, async e => { using var db = e.Db(); using (var t = await e.Begin(db)) { B(db); e.Stage(db); await e.Save(db); await e.Rollback(t); } await LaterTx(e, db); await Later(e, db); });
        C("transaction disposed without commit, then other work", 0, async e => { using var db = e.Db(); using (var t = await e.Begin(db)) { B(db); e.Stage(db); await e.Save(db); } await LaterTx(e, db); await Later(e, db); });
        C("two saves in one transaction", 2, async e => { using var db = e.Db(); using (var t = await e.Begin(db)) { e.Stage(db); await e.Save(db); e.Stage(db); await e.Save(db); await e.Commit(t); } });
        C("event in save 1, business in save 2, one transaction", 1, async e => { using var db = e.Db(); using (var t = await e.Begin(db)) { e.Stage(db); await e.Save(db); B(db); await e.Save(db); await e.Commit(t); } });
        C("save, Clear, save, Clear, commit", 2, async e => { using var db = e.Db(); using (var t = await e.Begin(db)) { for (var i = 0; i < 2; i++) { B(db); e.Stage(db); await e.Save(db); db.ChangeTracker.Clear(); } await e.Commit(t); } await Later(e, db); });
        C("save, Clear, save, Clear, rollback, then other work", 0, async e => { using var db = e.Db(); using (var t = await e.Begin(db)) { for (var i = 0; i < 2; i++) { B(db); e.Stage(db); await e.Save(db); db.ChangeTracker.Clear(); } await e.Rollback(t); } await LaterTx(e, db); });
        C("Clear before save", 0, async e => { using var db = e.Db(); B(db); e.Stage(db); db.ChangeTracker.Clear(); await Later(e, db); });
        C("staged event removed before save", 0, async e => { using var db = e.Db(); e.Stage(db); db.Remove(db.ChangeTracker.Entries<OutboxMessageEntity>().Single().Entity); await Later(e, db); });

        C("Save(false), AcceptAllChanges", 1, async e => { using var db = e.Db(); B(db); e.Stage(db); await e.Save(db, false); Check(e.Signals == 1, "at once"); db.ChangeTracker.AcceptAllChanges(); await Later(e, db); });
        C("Save(false) in transaction, AcceptAllChanges before commit", 1, async e => { using var db = e.Db(); using (var t = await e.Begin(db)) { B(db); e.Stage(db); await e.Save(db, false); db.ChangeTracker.AcceptAllChanges(); await e.Commit(t); } await Later(e, db); });
        C("Save(false) in transaction, AcceptAllChanges after commit", 1, async e => { using var db = e.Db(); using (var t = await e.Begin(db)) { B(db); e.Stage(db); await e.Save(db, false); await e.Commit(t); } db.ChangeTracker.AcceptAllChanges(); await Later(e, db); });
        C("Save(false) in transaction, Accept, second save, commit", 2, async e => { using var db = e.Db(); using (var t = await e.Begin(db)) { e.Stage(db); await e.Save(db, false); db.ChangeTracker.AcceptAllChanges(); e.Stage(db); await e.Save(db); await e.Commit(t); } });
        // repeats after a transaction that ended without a commit
        foreach (var end in new[] { "rollback", "dispose without rollback", "commit fails (connection killed)" })
        foreach (var firstAccept in new[] { false, true })
        foreach (var accept in new[] { false, true })
        foreach (var own in new[] { true, false })
        {
            var (en, fa, a, o) = (end, firstAccept, accept, own);
            C($"Save({fa.ToString().ToLowerInvariant()}), {en}, {(fa ? "rows made Added again, " : "")}repeated Save({a.ToString().ToLowerInvariant()}) {(o ? "in a new transaction" : "without transaction")}", 1, async e =>
            {
                using var db = e.Db(); B(db); e.Stage(db);
                var t = await e.Begin(db); await e.Save(db, fa);
                if (en == "rollback") await e.Rollback(t);
                if (en.StartsWith("commit", StringComparison.Ordinal)) { e.Kill(db); Check(await Try(() => e.Commit(t)) is not null, "commit must fail"); }
                t.Dispose();
                if (fa) foreach (var x in db.ChangeTracker.Entries().ToList()) x.State = EntityState.Added;
                if (o) { using var t2 = await e.Begin(db); await e.Save(db, a); await e.Commit(t2); } else await e.Save(db, a);
                db.ChangeTracker.AcceptAllChanges(); await Later(e, db);
            });
        }
        C("Save(false), rollback, another commit, repeated save in transaction", 1, async e => { using var db = e.Db(); B(db); e.Stage(db); using (var t = await e.Begin(db)) { await e.Save(db, false); await e.Rollback(t); } using (var t = await e.Begin(db)) { db.Database.ExecuteSqlRaw("select 1"); await e.Commit(t); } using (var t = await e.Begin(db)) { await e.Save(db, false); await e.Commit(t); } db.ChangeTracker.AcceptAllChanges(); await Later(e, db); });
        C("Save(false) x3 events, rollback, one detached, repeated save", 2, async e => { using var db = e.Db(); var x = e.Stage(db); e.Stage(db); e.Stage(db); using (var t = await e.Begin(db)) { await e.Save(db, false); await e.Rollback(t); } db.ChangeTracker.Entries<OutboxMessageEntity>().Single(y => y.Entity.Id == x).State = EntityState.Detached; await e.Save(db); });
        foreach (var rb in new[] { true, false })
            C($"Save(false), {(rb ? "rollback" : "dispose")}, given up with AcceptAllChanges, other work", 0, async e => { using var db = e.Db(); B(db); e.Stage(db); using (var t = await e.Begin(db)) { await e.Save(db, false); if (rb) await e.Rollback(t); } db.ChangeTracker.AcceptAllChanges(); await LaterTx(e, db); await Later(e, db); });
        C("Save(false), rollback, failed repeat, given up with AcceptAllChanges, other work", 0, async e => { e.Sql("insert into data.products (name) values ('dup')"); using var db = e.Db(); e.Stage(db); using (var t = await e.Begin(db)) { await e.Save(db, false); await e.Rollback(t); } B(db, "dup"); Check(await Try(() => e.Save(db, false)) is DbUpdateException, "23505"); db.ChangeTracker.AcceptAllChanges(); await Later(e, db); });

        C("ExecuteInTransactionAsync, Save(false), no fault", 1, e => InTx(e, 0));
        C("ExecuteInTransactionAsync, Save(false), connection killed before commit 1", 1, e => InTx(e, 1));
        C("ExecuteInTransactionAsync, Save(false), connection killed before commits 1 and 2", 1, e => InTx(e, 2));
        C("strategy, connection killed before commit, Clear and stage again", 1, async e =>
        {
            using var db = e.Db(after: [new WakeKillCommit(e, 1)], retry: true); var id = OutboxMessageIds.New(); var n = 0;
            await db.Database.CreateExecutionStrategy().ExecuteAsync(async () => { n++; db.ChangeTracker.Clear(); using var t = await e.Begin(db); B(db); e.Stage(db, id); await e.Save(db); await e.Commit(t); });
            Check(n == 2, "attempts " + n); await Later(e, db);
        });
        C("strategy, plain save on a killed open connection", 1, async e => { using var db = e.Db(retry: true); db.Database.OpenConnection(); B(db); e.Stage(db); e.Kill(db); await e.Save(db); await Later(e, db); });

        C("failed save, then corrected save", 1, async e => { using var db = await Failed(e); db.Products.Local.Single().Name = "ok"; await e.Save(db); await Later(e, db); });
        C("failed save in a transaction, corrected save, commit", 1, async e => { e.Sql("insert into data.products (name) values ('dup')"); using var db = e.Db(); using (var t = await e.Begin(db)) { B(db, "dup"); e.Stage(db); Check(await Try(() => e.Save(db)) is DbUpdateException, "23505"); db.Products.Local.Single().Name = "ok"; await e.Save(db); await e.Commit(t); } await Later(e, db); });
        C("save with event, failed save, commit (event 1 stays)", 1, async e => { e.Sql("insert into data.products (name) values ('dup')"); using var db = e.Db(); using (var t = await e.Begin(db)) { e.Stage(db); await e.Save(db); B(db, "dup"); e.Stage(db); Check(await Try(() => e.Save(db)) is DbUpdateException, "23505"); await e.Commit(t); } db.ChangeTracker.Clear(); await Later(e, db); });
        C("failed save, Clear, other work", 0, async e => { using var db = await Failed(e); db.ChangeTracker.Clear(); await Later(e, db); });
        C("failed save, given up with AcceptAllChanges, other work", 0, async e => { using var db = await Failed(e); db.ChangeTracker.AcceptAllChanges(); await Later(e, db); });

        C("same event staged again after a save: refused, context usable", 1, async e => { using var db = e.Db(); var id = e.Stage(db); await e.Save(db); Check(await Try(async () => { await Task.Yield(); e.Stage(db, id); }) is InvalidOperationException, "refused"); await Later(e, db); });
        C("save, rollback, Clear, same event staged again, save", 1, async e => { using var db = e.Db(); var id = OutboxMessageIds.New(); using (var t = await e.Begin(db)) { e.Stage(db, id); await e.Save(db); await e.Rollback(t); } db.ChangeTracker.Clear(); e.Stage(db, id); await e.Save(db); await Later(e, db); });
        C("stage, Clear, same event staged again, save", 1, async e => { using var db = e.Db(); var id = e.Stage(db); db.ChangeTracker.Clear(); e.Stage(db, id); await e.Save(db); await Later(e, db); });
        C("Save(false) in transaction, rollback, Clear, same event staged again, save", 1, async e => { using var db = e.Db(); var id = e.Stage(db); using (var t = await e.Begin(db)) { await e.Save(db, false); await e.Rollback(t); } db.ChangeTracker.Clear(); e.Stage(db, id); await e.Save(db); await Later(e, db); });
        foreach (var tx in new[] { false, true })
            C($"duplicate event id refused, context usable{(tx ? ", in transaction" : "")}", 1, async e => { using var db = e.Db(); var t = tx ? await e.Begin(db) : null; B(db); var id = e.Stage(db); Check(await Try(async () => { await Task.Yield(); e.Stage(db, id); }) is InvalidOperationException, "refused"); await e.Save(db); if (t is not null) await e.Commit(t); await Later(e, db); });

        C("pooled context returned with pending rows, next lease saves", 0, e => Pool(e, false, false));
        C("pooled context returned with a saved, uncommitted event, next lease commits", 0, e => Pool(e, true, false));
        C("pooled context returned with pending rows, next lease stages its own", 1, e => Pool(e, false, true));

        foreach (var tx in new[] { false, true })
        foreach (var before in new[] { true, false })
        {
            var (T, Bf) = (tx, before); var s = (Bf ? " registered before" : " registered after") + (T ? ", in transaction" : "");
            async Task With(WakeEnv e, WakeHook h, Func<FirstMicroserviceDbContext, Task> f) { using var db = Bf ? e.Db(before: [h]) : e.Db(after: [h]); var t = T ? await e.Begin(db) : null; await f(db); if (t is not null) await e.Commit(t); t?.Dispose(); h.On = false; await Later(e, db); }
            C("event staged late in SavingChanges," + s, 1, e => With(e, new WakeHook(saving: c => e.Stage(c)), async db => { B(db); await e.Save(db); }));
            C("own event and one staged late in SavingChanges," + s, 2, e => With(e, new WakeHook(saving: c => e.Stage(c)), async db => { e.Stage(db); await e.Save(db); }));
            C("event staged in SavedChanges, stored by the next save," + s, 1, e => { WakeHook h = null!; h = new WakeHook(saved: c => { h.On = false; e.Stage(c); }); return With(e, h, async db => { B(db); await e.Save(db); B(db); await e.Save(db); }); });
            C("own event, second staged in SavedChanges, stored by the next save," + s, 2, e => { WakeHook h = null!; h = new WakeHook(saved: c => { h.On = false; e.Stage(c); }); return With(e, h, async db => { B(db); e.Stage(db); await e.Save(db); B(db); await e.Save(db); }); }, want: T ? 1 : 2);
            C("audit saves again from SavedChanges," + s, 1, e => With(e, new WakeHook(saved: c => { c.Add(new Product { Name = "audit" }); c.SaveChanges(); }), async db => { B(db); e.Stage(db); await e.Save(db); }));
            C("audit stages an event and saves again from SavedChanges," + s, 2, e => With(e, new WakeHook(saved: c => { c.Add(new Product { Name = "audit" }); e.Stage(c); c.SaveChanges(); }), async db => { B(db); e.Stage(db); await e.Save(db); }), want: T ? 1 : 2);
            C("audit saves first from SavingChanges," + s, 1, e => With(e, new WakeHook(saving: c => { c.Add(new Product { Name = "audit" }); c.SaveChanges(); }), async db => { B(db); e.Stage(db); await e.Save(db); }));
            C("audit saves on another context from SavedChanges," + s, 1, e => With(e, new WakeHook(saved: c => { using var o = e.Db(); o.Add(new Product { Name = "audit" }); o.SaveChanges(); }), async db => { B(db); e.Stage(db); await e.Save(db); }));
            foreach (var oce in new[] { false, true })
                C($"SavedChanges throws {(oce ? "OperationCanceledException" : "an exception")}," + s, 1, e => With(e, new WakeHook(saved: c => throw (oce ? new OperationCanceledException() : new InvalidOperationException("x"))), async db => { B(db); e.Stage(db); Check(await Try(() => e.Save(db)) is not null, "throws"); }));
            C("Save(false), SavedChanges throws, AcceptAllChanges," + s, 1, e => With(e, new WakeHook(saved: c => throw new InvalidOperationException("x")), async db => { B(db); e.Stage(db); Check(await Try(() => e.Save(db, false)) is not null, "throws"); db.ChangeTracker.AcceptAllChanges(); }));
            foreach (var answer in new[] { 0, 1, 50 })
            foreach (var accept in new[] { true, false })
                // The answered save writes nothing; the next save writes the row for real.
                C($"save({accept.ToString().ToLowerInvariant()}) answered with {answer}," + s + ", then a real save", 1, async e =>
                {
                    var h = new WakeHook(answer: () => answer); using var db = Bf ? e.Db(before: [h]) : e.Db(after: [h]); B(db); e.Stage(db);
                    var t = T ? await e.Begin(db) : null; Check(await e.Save(db, accept) == answer, "answer"); if (t is not null) await e.Commit(t); t?.Dispose();
                    h.On = false; t = T ? await e.Begin(db) : null; await e.Save(db); if (t is not null) await e.Commit(t); t?.Dispose(); await Later(e, db);
                }, allowed: !Bf && answer > 0 ? 1 : 0);
        }
        C("two events, save answered with 1 by a later interceptor, then a real save", 2, async e => { var h = new WakeHook(answer: () => 1); using var db = e.Db(after: [h]); e.Stage(db); e.Stage(db); await e.Save(db); h.On = false; await e.Save(db); });

        C("event, savepoint, second event, rollback to savepoint, commit", 1, async e => { using var db = e.Db(); using (var t = await e.Begin(db)) { e.Stage(db); await e.Save(db); t.CreateSavepoint("s"); e.Stage(db); await e.Save(db); t.RollbackToSavepoint("s"); await e.Commit(t); } });
        C("savepoint, event, rollback to savepoint, commit (nothing stored)", 0, async e => { using var db = e.Db(); using (var t = await e.Begin(db)) { t.CreateSavepoint("s"); e.Stage(db); await e.Save(db); t.RollbackToSavepoint("s"); await e.Commit(t); } await Later(e, db); });
        foreach (var a in new[] { true, false })
            C($"savepoint, Save(false), rollback to savepoint, repeated Save({a.ToString().ToLowerInvariant()}), commit", 1, async e => { using var db = e.Db(); using (var t = await e.Begin(db)) { t.CreateSavepoint("s"); e.Stage(db); await e.Save(db, false); t.RollbackToSavepoint("s"); await e.Save(db, a); await e.Commit(t); } db.ChangeTracker.AcceptAllChanges(); await Later(e, db); });

        foreach (var ok in new[] { true, false })
        {
            C($"TransactionScope {(ok ? "completed" : "not completed")}", ok ? 1 : 0, async e => { using var db = e.Db(); using (var s = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled)) { B(db); e.Stage(db); await e.Save(db); if (ok) s.Complete(); } });
            C($"EnlistTransaction {(ok ? "commit" : "rollback")}", ok ? 1 : 0, async e => { using var db = e.Db(); using (var ct = new CommittableTransaction()) { db.Database.OpenConnection(); db.Database.EnlistTransaction(ct); B(db); e.Stage(db); await e.Save(db); if (ok) ct.Commit(); else ct.Rollback(); } });
        }
        C("TransactionScope not completed after Save(false), repeated Save(true) outside", 1, async e => { using var db = e.Db(); e.Stage(db); using (new TransactionScope(TransactionScopeAsyncFlowOption.Enabled)) await e.Save(db, false); await e.Save(db); });
        C("TransactionScope not completed after Save(true), rows made Added again, repeated Save(true) outside", 1, async e => { using var db = e.Db(); e.Stage(db); using (new TransactionScope(TransactionScopeAsyncFlowOption.Enabled)) await e.Save(db); foreach (var x in db.ChangeTracker.Entries().ToList()) x.State = EntityState.Added; await e.Save(db); });
        C("TransactionScope not completed after Save(false), repeated Save(false) outside", 1, async e => { using var db = e.Db(); e.Stage(db); using (new TransactionScope(TransactionScopeAsyncFlowOption.Enabled)) await e.Save(db, false); await e.Save(db, false); });

        foreach (var who in new[] { "owner", "joined", "both" })
        foreach (var ok in new[] { true, false })
            C($"two contexts, one transaction, events on {who}, {(ok ? "commit" : "rollback")}", !ok ? 0 : who == "both" ? 2 : 1, async e =>
            {
                using var conn = new NpgsqlConnection(e.Cs); conn.Open(); using var a = e.Db(conn: conn); using var b = e.Db(conn: conn);
                using (var t = await e.Begin(a))
                {
                    b.Database.UseTransaction(t.GetDbTransaction());
                    if (who != "joined") e.Stage(a); if (who != "owner") e.Stage(b); B(a); B(b); await e.Save(a); await e.Save(b);
                    if (ok) await e.Commit(t); else await e.Rollback(t); b.Database.UseTransaction(null);
                }
                await Later(e, b); await LaterTx(e, a);
            });
        C("transaction of the application, joined and committed through EF Core", 1, async e => { using var conn = new NpgsqlConnection(e.Cs); conn.Open(); using var a = e.Db(conn: conn); using var raw = conn.BeginTransaction(); var t = a.Database.UseTransaction(raw)!; e.Stage(a); await e.Save(a); await e.Commit(t); });
        C("8 threads, 500 Stage calls each, one save", 4000, async e => { using var db = e.Db(); var th = Enumerable.Range(0, 8).Select(_ => new Thread(() => { for (var i = 0; i < 500; i++) e.Stage(db); })).ToList(); th.ForEach(x => x.Start()); th.ForEach(x => x.Join()); await e.Save(db); await Later(e, db); });

        Group = "same id";
        // An older event is detached, and another one is staged: with the same id or with a new one.
        foreach (var how in new[] { "same id as a new row", "same row added again by the application", "another id" })
        foreach (var place in new[] { "older", "newest" })
        foreach (var mode in new[] { "Save", "Save(false), Accept", "Save(false)", "transaction", "transaction, Save(false), Accept", "transaction, Accept after commit" })
        {
            var (h, pl, m) = (how, place, mode);
            C($"two events, the {pl} detached, {h}; {m}", 2, async e =>
            {
                using var db = e.Db(); var a = e.Stage(db); var b = e.Stage(db); var x = Row(db, pl == "older" ? a : b); db.Entry(x).State = EntityState.Detached;
                if (h[0] == 's' && h.Contains("new row", StringComparison.Ordinal)) e.Stage(db, x.Id); else if (h[0] == 's') db.Add(x); else e.Stage(db);
                var t = m.StartsWith("tr", StringComparison.Ordinal) ? await e.Begin(db) : null;
                await e.Save(db, !m.Contains("Save(false)", StringComparison.Ordinal) && !m.Contains("Accept", StringComparison.Ordinal));
                if (m.EndsWith("), Accept", StringComparison.Ordinal)) db.ChangeTracker.AcceptAllChanges();
                if (t is not null) { await e.Commit(t); t.Dispose(); }
                if (m.EndsWith("commit", StringComparison.Ordinal)) db.ChangeTracker.AcceptAllChanges();
                if (m != "Save(false)") { await Later(e, db); await LaterTx(e, db); }
            });
        }
        foreach (var commit in new[] { true, false })
            C($"saved in a transaction, {(commit ? "detached and another staged, second save, commit" : "rollback, detached, same id staged again, saved in a new transaction")}", commit ? 3 : 1, async e =>
            {
                using var db = e.Db(); Guid a;
                using (var t = await e.Begin(db)) { a = e.Stage(db); if (commit) e.Stage(db); await e.Save(db); if (commit) { db.Entry(Row(db, a)).State = EntityState.Detached; e.Stage(db); await e.Save(db); await e.Commit(t); } else await e.Rollback(t); }
                if (!commit) { db.Entry(Row(db, a)).State = EntityState.Detached; e.Stage(db, a); using var t = await e.Begin(db); await e.Save(db); await e.Commit(t); }
                await Later(e, db);
            });
        C("Save(false) in a transaction, rollback, detached, same id staged again, Save(false), commit, Accept", 1, async e => { using var db = e.Db(); var a = e.Stage(db); using (var t = await e.Begin(db)) { await e.Save(db, false); await e.Rollback(t); } db.Entry(Row(db, a)).State = EntityState.Detached; e.Stage(db, a); using (var t = await e.Begin(db)) { await e.Save(db, false); await e.Commit(t); } db.ChangeTracker.AcceptAllChanges(); await Later(e, db); });
        C("failed save, older event detached, another staged, corrected save", 1, async e => { using var db = await Failed(e); db.Entry(db.OutboxMessages.Local.Single()).State = EntityState.Detached; db.Products.Local.Single().Name = "ok"; e.Stage(db); await e.Save(db); await Later(e, db); });
        C("sliding loop: 200 staged, each detaches the one before, save", 1, async e => { using var db = e.Db(); Guid? p = null; for (var i = 0; i < 200; i++) { var n = e.Stage(db); if (p is { } q) db.Entry(Row(db, q)).State = EntityState.Detached; p = n; } await e.Save(db); await Later(e, db); });
        C("50 times: two staged, the older detached, save", 50, async e => { using var db = e.Db(); for (var i = 0; i < 50; i++) { var a = e.Stage(db); e.Stage(db); db.Entry(Row(db, a)).State = EntityState.Detached; await e.Save(db); } await Later(e, db); }, want: 50);

        Group = "transaction";
        C("transaction rolled back, other work saved, rows made Added again, save", 1, async e => { using var db = e.Db(); B(db); e.Stage(db); using (var t = await e.Begin(db)) { await e.Save(db); await e.Rollback(t); } var rows = db.ChangeTracker.Entries().ToList(); await Later(e, db); foreach (var x in rows) x.State = EntityState.Added; await e.Save(db); await Later(e, db); });
        C("transaction rolled back, other work in a transaction, rows made Added again, save", 1, async e => { using var db = e.Db(); B(db); e.Stage(db); using (var t = await e.Begin(db)) { await e.Save(db); await e.Rollback(t); } var rows = db.ChangeTracker.Entries().ToList(); await LaterTx(e, db); foreach (var x in rows) x.State = EntityState.Added; await e.Save(db); await Later(e, db); });
        C("stage, save, remove the row, save, commit (nothing stored)", 0, async e => { using var db = e.Db(); using (var t = await e.Begin(db)) { var a = e.Stage(db); await e.Save(db); db.Remove(Row(db, a)); await e.Save(db); await e.Commit(t); } await Later(e, db); });
        C("transaction of the application, joined, rolled back outside EF Core, next one committed through EF Core without an event", 0, async e => { using var conn = new NpgsqlConnection(e.Cs); conn.Open(); using (var a = e.Db(conn: conn)) using (var raw = conn.BeginTransaction()) { a.Database.UseTransaction(raw); e.Stage(a); await e.Save(a); raw.Rollback(); a.Database.UseTransaction(null); } using var b = e.Db(conn: conn); using var raw2 = conn.BeginTransaction(); var t = b.Database.UseTransaction(raw2)!; B(b); await e.Save(b); await e.Commit(t); });
        C("two contexts, one transaction, each with an interceptor object of its own, event on the joined one", 1, async e =>
        {
            using var conn = new NpgsqlConnection(e.Cs); conn.Open(); using var a = e.Db(conn: conn); using var b = e.Db(conn: conn, own: true);
            using (var t = await e.Begin(a)) { b.Database.UseTransaction(t.GetDbTransaction()); e.Stage(b); B(a); await e.Save(a); await e.Save(b); await e.Commit(t); b.Database.UseTransaction(null); }
            await Later(e, b);
        });
        C("two contexts, one transaction, the owner has no interceptor of the outbox", 1, async e =>
        {
            using var conn = new NpgsqlConnection(e.Cs); conn.Open(); using var a = e.Db(conn: conn, none: true); using var b = e.Db(conn: conn);
            using (var t = await e.Begin(a)) { b.Database.UseTransaction(t.GetDbTransaction()); e.Stage(b); B(a); await e.Save(a); await e.Save(b); await e.Commit(t); b.Database.UseTransaction(null); }
        });

        Group = "scope";
        foreach (var kind in new[] { "TransactionScope", "EnlistTransaction" })
        foreach (var ok in new[] { true, false })
        {
            var (k, o) = (kind, ok); var end = o ? "committed" : "aborted";
            async Task In(WakeEnv e, FirstMicroserviceDbContext db, bool commit, Func<Task> f) { e.Base = e.Signals; await In2(e, db, commit, f); }
            async Task In2(WakeEnv e, FirstMicroserviceDbContext db, bool commit, Func<Task> f)
            {
                if (k[0] == 'T') { using var s = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled); await f(); Check(e.Signals == e.Base, "early signal"); if (commit) s.Complete(); }
                else { using var ct = new CommittableTransaction(); db.Database.OpenConnection(); db.Database.EnlistTransaction(ct); await f(); Check(e.Signals == e.Base, "early signal"); if (commit) ct.Commit(); db.Database.CloseConnection(); }
            }
            C($"{k} {end}, one save, other work later", o ? 1 : 0, async e => { using var db = e.Db(); await In(e, db, o, async () => { B(db); e.Stage(db); await e.Save(db); }); await Later(e, db); await LaterTx(e, db); });
            C($"{k} {end}, three saves with an event each", o ? 3 : 0, async e => { using var db = e.Db(); await In(e, db, o, async () => { for (var i = 0; i < 3; i++) { B(db); e.Stage(db); await e.Save(db); } }); await Later(e, db); });
            C($"{k} {end}, three saves with Clear() after each", o ? 3 : 0, async e => { using var db = e.Db(); await In(e, db, o, async () => { for (var i = 0; i < 3; i++) { B(db); e.Stage(db); await e.Save(db); db.ChangeTracker.Clear(); } }); await Later(e, db); });
            C($"{k} {end}, Save(false), Accept inside", o ? 1 : 0, async e => { using var db = e.Db(); await In(e, db, o, async () => { e.Stage(db); await e.Save(db, false); db.ChangeTracker.AcceptAllChanges(); }); await Later(e, db); });
            if (o) C($"{k} {end}, Save(false), Accept afterwards", 1, async e => { using var db = e.Db(); await In(e, db, o, async () => { e.Stage(db); await e.Save(db, false); }); db.ChangeTracker.AcceptAllChanges(); await Later(e, db); });
            C($"{k} {end}, saved, older event detached, same id staged again before the save", o ? 2 : 0, async e => { using var db = e.Db(); await In(e, db, o, async () => { var a = e.Stage(db); e.Stage(db); db.Entry(Row(db, a)).State = EntityState.Detached; e.Stage(db, a); await e.Save(db); }); await Later(e, db); });
            C($"{k} {end}, context disposed before the end", o ? 1 : 0, async e => { if (k[0] == 'T') { using var s = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled); using (var db = e.Db()) { e.Stage(db); await e.Save(db); } if (o) s.Complete(); } else { using var ct = new CommittableTransaction(); using (var db = e.Db()) { db.Database.OpenConnection(); db.Database.EnlistTransaction(ct); e.Stage(db); await e.Save(db); } if (o) ct.Commit(); } });
            if (!o) foreach (var again in new[] { "Save(false) again", "rows made Added again" })
                C($"{k} {end}, then {again} in a second one that commits", 1, async e => { using var db = e.Db(); var f = again[0] == 'S'; await In(e, db, false, async () => { e.Stage(db); await e.Save(db, !f); }); if (!f) foreach (var x in db.ChangeTracker.Entries().ToList()) x.State = EntityState.Added; await In(e, db, true, async () => await e.Save(db, !f)); db.ChangeTracker.AcceptAllChanges(); await Later(e, db); });
            C($"{k} {end}, then a second one that commits an event of its own", o ? 2 : 1, async e => { using var db = e.Db(); await In(e, db, o, async () => { e.Stage(db); await e.Save(db); }); await In(e, db, true, async () => { e.Stage(db); await e.Save(db); }); await Later(e, db); }, want: o ? 2 : 1);
            C($"{k} {end}, event in a first save, failed second save with a caught error", 0, async e => { e.Sql("insert into data.products (name) values ('dup')"); using var db = e.Db(); Exception? x = null; try { await In(e, db, o, async () => { e.Stage(db); await e.Save(db); B(db, "dup"); x = await Try(() => e.Save(db)); }); } catch (TransactionException) { } catch (PostgresException) { } Check(x is DbUpdateException, "23505"); db.ChangeTracker.Clear(); await Later(e, db); });
        }
        foreach (var ok in new[] { true, false })
        {
            C($"nested TransactionScope (Required), a save in each, outer {(ok ? "completed" : "not completed")}", ok ? 2 : 0, async e => { using var db = e.Db(); using (var s = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled)) { e.Stage(db); await e.Save(db); using (var i = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled)) { e.Stage(db); await e.Save(db); i.Complete(); } Check(e.Signals == 0, "early"); if (ok) s.Complete(); } await Later(e, db); });
            C($"nested TransactionScope (RequiresNew) committed on a second context, outer {(ok ? "completed" : "not completed")}", ok ? 2 : 1, async e => { using var a = e.Db(); using (var s = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled)) { e.Stage(a); await e.Save(a); using (var i = new TransactionScope(TransactionScopeOption.RequiresNew, TransactionScopeAsyncFlowOption.Enabled)) { using var b = e.Db(); e.Stage(b); await e.Save(b); i.Complete(); } Check(e.Signals == 1, "inner signal"); if (ok) s.Complete(); } await Later(e, a); }, want: ok ? 2 : 1);
            C($"two contexts on one connection string in one TransactionScope, {(ok ? "completed" : "not completed")}", ok ? 2 : 0, async e => { using (var s = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled)) { for (var i = 0; i < 2; i++) { using var db = e.Db(); e.Stage(db); await e.Save(db); } if (ok) s.Complete(); } });
        }
        foreach (var sup in new[] { false, true })
            C($"TransactionScope with Suppress inside a scope that is not completed, {(sup ? "transaction of EF Core" : "no transaction")}", 1, async e => { using var db = e.Db(); using (new TransactionScope(TransactionScopeAsyncFlowOption.Enabled)) using (var i = new TransactionScope(TransactionScopeOption.Suppress, TransactionScopeAsyncFlowOption.Enabled)) { using var t = sup ? await e.Begin(db) : null; e.Stage(db); await e.Save(db); if (t is not null) await e.Commit(t); Check(e.Signals == 1, "at once"); } await Later(e, db); });
        C("TransactionScope committed, Save(false), SavedChanges of an earlier interceptor throws, Accept", 1, async e => { var h = new WakeHook(saved: c => throw new InvalidOperationException("x")); using var db = e.Db(before: [h]); using (var s = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled)) { e.Stage(db); Check(await Try(() => e.Save(db, false)) is not null, "throws"); db.ChangeTracker.AcceptAllChanges(); s.Complete(); } h.On = false; await Later(e, db); });

        foreach (var ok in new[] { true, false })
            C($"Enlist=false in the connection string, TransactionScope {(ok ? "completed" : "not completed")}: the save commits by itself", 1, async e => { using var db = e.Db(more: o => o.UseNpgsql(e.Cs + ";Enlist=false")); using (var s = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled)) { e.Stage(db); await e.Save(db); Check(e.Signals == 1, "at once"); if (ok) s.Complete(); } });

        // What the rule does not see (Q5): eight needless wakes, three late signals, one missing signal.
        void Pin(string group, string name, int needless = 0, int late = 0, int missed = 0, int? want = null)
        {
            var i = cases.FindIndex(c => c.Group == group && c.Name == name);
            Check(i >= 0, "pinned case " + name);
            cases[i] = cases[i] with { Needless = needless, Late = late, Missed = missed, Want = want ?? cases[i].Want };
        }
        Pin("original", "Save(false), rollback, failed repeat, given up with AcceptAllChanges, other work", needless: 1);
        Pin("original", "failed save, given up with AcceptAllChanges, other work", needless: 1);
        Pin("original", "event staged in SavedChanges, stored by the next save, registered before", needless: 1);
        Pin("original", "Save(false), SavedChanges throws, AcceptAllChanges, registered before", late: 1);
        Pin("original", "Save(false), SavedChanges throws, AcceptAllChanges, registered before, in transaction", late: 1);
        Pin("original", "savepoint, event, rollback to savepoint, commit (nothing stored)", needless: 1);
        Pin("transaction", "stage, save, remove the row, save, commit (nothing stored)", needless: 1);
        Pin("transaction", "transaction of the application, joined, rolled back outside EF Core, next one committed through EF Core without an event", needless: 1);
        Pin("transaction", "two contexts, one transaction, the owner has no interceptor of the outbox", missed: 1, want: 0);
        // Npgsql 11 reports at the end of the scope that the failed save rolled the transaction back, so nobody is woken.
        Pin("scope", "TransactionScope committed, event in a first save, failed second save with a caught error",
            needless: typeof(NpgsqlConnection).Assembly.GetName().Version!.Major >= 11 ? 0 : 1);
        Pin("scope", "EnlistTransaction committed, event in a first save, failed second save with a caught error", needless: 1);
        Pin("scope", "TransactionScope committed, Save(false), SavedChanges of an earlier interceptor throws, Accept", late: 1);
        return cases;

        async Task InTx(WakeEnv e, int kills)
        {
            using var db = e.Db(after: [new WakeKillCommit(e, kills)], retry: true); B(db); var id = e.Stage(db); var n = 0; var s = db.Database.CreateExecutionStrategy();
            if (e.Async) await s.ExecuteInTransactionAsync(async () => { n++; await db.SaveChangesAsync(false); }, () => db.OutboxMessages.AsNoTracking().AnyAsync(m => m.Id == id));
            else s.ExecuteInTransaction(() => { n++; db.SaveChanges(false); }, () => db.OutboxMessages.AsNoTracking().Any(m => m.Id == id));
            db.ChangeTracker.AcceptAllChanges(); Check(n == kills + 1, "attempts " + n); await Later(e, db);
        }
        async Task Pool(WakeEnv e, bool saved, bool stage)
        {
            async Task Go<T>() where T : FirstMicroserviceDbContext
            {
                var f = new PooledDbContextFactory<T>(e.Opt<T>(), 1); var a = f.CreateDbContext(); B(a); e.Stage(a);
                if (saved) { await e.Begin(a); await e.Save(a); }
                a.Dispose(); using var b = f.CreateDbContext(); Check(ReferenceEquals(a, b), "same instance");
                if (stage) e.Stage(b); await LaterTx(e, b); await Later(e, b);
            }
            if (e.SplitLayout) await Go<SplitTestDbContext>(); else await Go<TestDbContext>();
        }
    }
}
#pragma warning restore MA0051, S138
