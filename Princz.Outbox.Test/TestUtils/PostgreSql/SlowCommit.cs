using Npgsql;

namespace Princz.Outbox.Test.TestUtils.PostgreSql;

/// <summary>
/// A COMMIT that takes long on the server: a deferred constraint trigger sleeps inside it, so a test can cut the connection,
/// cancel or end the session while the COMMIT runs.
/// </summary>
internal static class SlowCommit
{
    internal static async Task CreateAsync(NpgsqlDataSource source)
    {
        await using var create = source.CreateCommand("""
            CREATE TABLE IF NOT EXISTS slow_commits (id uuid PRIMARY KEY, seconds float8 NOT NULL);
            CREATE OR REPLACE FUNCTION slow_commit() RETURNS trigger LANGUAGE plpgsql AS
                $$ BEGIN PERFORM pg_sleep(NEW.seconds); RETURN NULL; END $$;
            DO $$ BEGIN
                CREATE CONSTRAINT TRIGGER slow_commit AFTER INSERT ON slow_commits DEFERRABLE INITIALLY DEFERRED
                    FOR EACH ROW EXECUTE FUNCTION slow_commit();
            EXCEPTION WHEN duplicate_object THEN NULL; END $$;
            """);
        await create.ExecuteNonQueryAsync();
    }

    /// <summary>A row whose deferred trigger sleeps for <paramref name="seconds"/> inside the COMMIT.</summary>
    internal static async Task AddAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, double seconds)
    {
        await using var insert = new NpgsqlCommand("INSERT INTO slow_commits VALUES ($1, $2)", connection, transaction);
        insert.Parameters.AddWithValue(Guid.CreateVersion7());
        insert.Parameters.AddWithValue(seconds);
        await insert.ExecuteNonQueryAsync();
    }

    /// <summary>Waits until the session <paramref name="pid"/> sleeps in the trigger.</summary>
    internal static async Task WaitForSleepAsync(NpgsqlDataSource source, int pid)
    {
        for (var attempt = 0; attempt < 500; attempt++)
        {
            await using var inspect = source.CreateCommand("SELECT count(*) FROM pg_stat_activity WHERE pid = $1 AND wait_event = 'PgSleep'");
            inspect.Parameters.AddWithValue(pid);
            if ((long)(await inspect.ExecuteScalarAsync())! == 1) return;
            await Task.Delay(10);
        }
        throw new TimeoutException("The COMMIT did not reach its deferred trigger.");
    }
}
