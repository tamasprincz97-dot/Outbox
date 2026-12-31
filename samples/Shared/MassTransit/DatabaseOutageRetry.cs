using MassTransit;
using Princz.Outbox.Persistence.Npgsql;

namespace Samples.Shared;

internal static class DatabaseOutageRetry
{
    // See docs/guide.md, "A database restart on a MassTransit endpoint".
    public static void Configure(IRetryConfigurator retry)
    {
        retry.Interval(30, TimeSpan.FromSeconds(2));
        retry.Handle<Exception>(NpgsqlOutage.IsDatabaseAway);
    }
}
