using System.Net.Sockets;
using MassTransit;
using Npgsql;

namespace Samples.Shared;

internal static class DatabaseOutageRetry
{
    // See docs/guide.md, "A database restart on a MassTransit endpoint".
    public static void Configure(IRetryConfigurator retry)
    {
        retry.Interval(30, TimeSpan.FromSeconds(2));
        retry.Handle<Exception>(Matches);
    }

    public static bool Matches(Exception? exception) =>
        exception is NpgsqlException { InnerException: SocketException or IOException }
            or PostgresException { SqlState: "57P01" or "57P02" or "57P03" }
        || exception?.InnerException is { } inner && Matches(inner);
}
