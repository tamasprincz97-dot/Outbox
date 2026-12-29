using Npgsql;

namespace Outbox.EndToEnd;

/// <summary>
/// Thrown by every check that finds an event or its effect lost, doubled, wrong or unfinished. The type decides, not the text:
/// the run then writes <see cref="Program.EffectMarker"/>, and quiet_run.py counts it as a failure of the measured path and not as
/// an error of the harness, which would only repeat the pair.
/// </summary>
internal sealed class EffectException(string message, Exception? inner = null) : Exception(message, inner);

internal static partial class Program
{
    /// <summary>quiet_run.py looks for this text (EFFECT_MARKER there).</summary>
    internal const string EffectMarker = "EFFECT FAILURE";

    private static bool IsEffectFailure(Exception? error) => error switch
    {
        null => false,
        EffectException or DrainDeadlineExceededException => true,
        // A second business row of the same event: the primary key saw a doubled effect.
        PostgresException { TableName: "bench_business" } => true,
        AggregateException all => all.InnerExceptions.Any(IsEffectFailure),
        _ => IsEffectFailure(error.InnerException)
    };

    /// <summary>Checks the marker's decision without a broker or a database.</summary>
    private static void CheckEffectFailures(Workload workload, byte[] body)
    {
        var row = workload.Measured[0];
        var wrong = body.ToArray();
        wrong[^3] = wrong[^3] == 'x' ? (byte)'y' : (byte)'x'; // inside the text, so the event still decodes
        foreach (var deliver in new Action[]
        {
            () => workload.Validate(Guid.NewGuid(), workload.ContentType, body),
            () => workload.Validate(row.Message.OutboxMessageId, workload.ContentType, wrong),
            () => workload.Validate(row.Message.OutboxMessageId, workload.ContentType, new byte[body.Length])
        })
        {
            try { deliver(); }
            catch (Exception error) when (IsEffectFailure(error)) { continue; }
            throw new InvalidOperationException("A wrong delivery is not counted as an effect failure.");
        }

        var doubled = new PostgresException("duplicate key", "ERROR", "ERROR", PostgresErrorCodes.UniqueViolation, tableName: "bench_business");
        var drained = new DrainDeadlineExceededException("1 committed message awaits settlement", new TimeoutException());
        if (!IsEffectFailure(new AggregateException(new IOException("closed"), new InvalidOperationException("save failed", doubled)))
            || !IsEffectFailure(drained) || IsEffectFailure(new IOException("closed", new TimeoutException())))
            throw new InvalidOperationException("The effect marker is wrong for a doubled effect, an unfinished one or a broken connection.");
    }
}
