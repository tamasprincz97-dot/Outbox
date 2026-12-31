using System.Net.Sockets;
using Npgsql;

namespace Princz.Outbox.Persistence.Npgsql;

/// <summary>Tells a database that is away from an error of the message, for the retry policy of a consumer.</summary>
public static class NpgsqlOutage
{
    /// <summary>
    /// Whether <paramref name="exception"/>, or one inside it, says that PostgreSQL is away: a socket or IO failure of its
    /// connection, or a server that shuts down or starts (57P01, 57P02, 57P03). With several hosts, one that is away is enough. Wait
    /// and deliver the message again without counting the attempt.
    /// </summary>
    /// <remarks>
    /// It looks down <see cref="Exception.InnerException"/>, so it finds the error inside EF Core's
    /// <c>RetryLimitExceededException</c> and <c>DbUpdateException</c>. It is narrower than <see cref="NpgsqlException.IsTransient"/>:
    /// a timeout, a deadlock, a full disk or too many connections does not end when the server is back, and a message that always
    /// times out must still reach the dead-letter queue. It cannot tell two things apart: a socket or IO error of a password
    /// callback also reads as away, and PgBouncer reports a lost server as 08P01, a protocol error, which does not.
    /// <para>With several hosts, Npgsql remembers for <c>Host Recheck Seconds</c> which ones are away, and then throws without a
    /// cause. That reads as away too. It throws the same when no host fits <c>Target Session Attributes</c>, which is no fault of
    /// the message either.</para>
    /// </remarks>
    public static bool IsDatabaseAway(Exception? exception) =>
        exception is NpgsqlException { InnerException: SocketException or IOException }
            or NpgsqlException { InnerException: null, Message: NoSuitableHost }
            or PostgresException { SqlState: PostgresErrorCodes.AdminShutdown or PostgresErrorCodes.CrashShutdown or PostgresErrorCodes.CannotConnectNow }
        || (exception is AggregateException all
            ? all.InnerExceptions.Any(IsDatabaseAway)
            : exception?.InnerException is { } inner && IsDatabaseAway(inner));

    // NpgsqlMultiHostDataSource has no code for it. A test asks Npgsql for the real error.
    private const string NoSuitableHost = "No suitable host was found.";
}
