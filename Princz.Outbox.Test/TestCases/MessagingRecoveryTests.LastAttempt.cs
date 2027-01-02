using System.Text;
using Princz.Outbox.Test.TestUtils;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

// The last attempt of a message, with PublishFaults: a process that is gone, and a database that is away.
public sealed partial class MessagingRecoveryTests
{
    /// <summary>The message with the number 0 of each kind.</summary>
    private Guid[] Firsts => [_published[0].Order, _published[1].Order];

    [Fact]
    public async Task ProcessKilledInTheLastAttempt_TheHandlerDoesNotRunAgain_AndOneFaultIsPublished()
    {
        await KillInTheLastAttemptAsync();

        var behaviour = new RecoveryHost.Behaviour();
        using var host = await HostAsync(behaviour, faults: true);
        await FaultedAsync(host, faults: 1, "ConnectionLost");
        Assert.All(Firsts, order => Assert.Equal(0, behaviour.RunsOf(order)));
    }

    // The fault is on its way when the process of the spare delivery ends too. When it does not arrive, the broker makes the dead letter and
    // nobody is told: the limit that docs/design/2027-01-01-faulted-messages.md states.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ProcessKilledAlsoAtTheSpareDelivery_IsOneDeadLetter_WithAFaultOnlyIfThatWasStored(bool arrives)
    {
        // One kind only: the fault of one message is on the way when the process is killed, and no other one is.
        await KillInTheLastAttemptAsync(RecoveryHost.Recorded);
        await using var proxy = ToDatabase();
        var held = proxy.HoldAt(Encoding.UTF8.GetBytes("\"ConnectionLost\""));
        using (var child = await ChildAsync(broker.ConnectionString, Through(proxy), held: "", faults: true))
        {
            await held.WaitAsync(TimeSpan.FromSeconds(30));
            await child.KillAsync();
        }
        if (arrives) proxy.Resume();
        else proxy.Cut();

        var behaviour = new RecoveryHost.Behaviour();
        using var host = await HostAsync(behaviour, faults: true);
        await FaultedAsync(host, faults: arrives ? 1 : 0, "ConnectionLost", kinds: 1);
        Assert.Equal(0, behaviour.RunsOf(Firsts[0]));
    }

    // Every message has one attempt left when the database goes. The hosts stop one after another while it is away.
    [Fact]
    public async Task DatabaseAwayAndHostsThatStop_AtTheLastAttempt_LoseNothing()
    {
        const int seconds = 60, hosts = 7;
        await using var proxy = ToDatabase();
        var away = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var behaviour = new RecoveryHost.Behaviour { FailsOnce = Messages, FailsAlways = true, SecondGate = away.Task };
        var running = new List<Microsoft.Extensions.Hosting.IHost>();
        try
        {
            for (var i = 0; i < hosts; i++) running.Add(await HostAsync(behaviour, Through(proxy), faults: true));
            await PublishAsync(Messages);
            await Polling.WaitUntil(() => _published.Count(one => behaviour.RunsOf(one.Order) > 1) > Messages && Firsts.All(order => behaviour.RunsOf(order) > 1),
                "the last attempts run");

            // Until the last check has run, however long the stops take.
            proxy.Cut(refuseFor: TimeSpan.FromMinutes(5));
            away.SetResult();
            for (var i = 0; i < hosts - 1; i++)
            {
                await Task.Delay(TimeSpan.FromSeconds(seconds / (double)(hosts - 1)));
                Assert.Equal(0, await EffectsAsync());
                using var grace = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
                await running[i].StopAsync(grace.Token);
            }
            proxy.RefuseNewConnections(TimeSpan.Zero);
            // Nothing counts while the database is away: the handler fails once more when it is back. A counted attempt would end at the
            // spare delivery, with the reason ConnectionLost.
            await FaultedAsync(running[^1], faults: 1, "Failed");
        }
        finally
        {
            foreach (var host in running) host.Dispose();
        }
    }

    /// <summary>The first message of each held kind has failed once and is in its handler for the last time when the process is killed.</summary>
    private async Task KillInTheLastAttemptAsync(string held = RecoveryHost.Both)
    {
        using var child = await ChildAsync(broker.ConnectionString, TestDbContextFactory.ConnectionString, held, faults: true);
        await PublishAsync(Messages);
        await child.ExpectAsync(RecoveryHost.Holding);
        if (held == RecoveryHost.Both) await child.ExpectAsync(RecoveryHost.Holding);
        await child.KillAsync();
    }

    /// <summary>Waits until everything is done and checks it: the first message of each failing kind is one dead letter and has no effect, and
    /// its subscriber heard of it this often. All others have their effects once.</summary>
    private async Task FaultedAsync(Microsoft.Extensions.Hosting.IHost host, int faults, string reason, int kinds = 2)
    {
        string[] failing = ["record-work", "transact-work"];
        failing = failing[..kinds];
        var firsts = Firsts[..kinds];
        var expected = (2 * (_published.Count - kinds)) + (kinds * faults);
        await WaitAsync(async () => await EffectsAsync() >= expected && await WaitingAsync() == 0 && await OpenRowsAsync() == 0 && await DeadLettersAsync() == kinds,
            "everything is done", 120);
        await host.StopAsync();
        Assert.Equal(0, await WaitingAsync());
        foreach (var queue in failing) Assert.Equal(1, await CountAsync($"{_service}.{queue}.dead-letters"));
        foreach (var queue in new[] { "finish-work", "note-fault" }) Assert.Equal(0, await CountAsync($"{_service}.{queue}.dead-letters"));
        Assert.Equal(0, await CountAsync($"{_service}.note-fault"));

        Assert.Equal(expected, await EffectsAsync());
        Guid[] others = [.. _published.Select(one => one.Order).Except(firsts)];
        Assert.Equal(others.Length, await ScalarAsync("SELECT count(*) FROM (SELECT order_id FROM recovery_effects WHERE order_id = ANY($1) GROUP BY order_id HAVING count(*) FILTER (WHERE what = 'work') = 1 AND count(*) FILTER (WHERE what = 'done') = 1) once", others));
        Assert.Equal(kinds * faults, await ScalarAsync($"SELECT count(*) FROM recovery_effects WHERE order_id = ANY($1) AND what = 'fault {reason}'", firsts));
        if (faults > 0) Assert.Equal(kinds, await ScalarAsync("SELECT count(DISTINCT order_id) FROM recovery_effects WHERE order_id = ANY($1)", firsts));

        async Task<long> DeadLettersAsync()
        {
            var dead = 0L;
            foreach (var queue in failing) dead += await CountAsync($"{_service}.{queue}.dead-letters");
            return dead;
        }
    }
}
