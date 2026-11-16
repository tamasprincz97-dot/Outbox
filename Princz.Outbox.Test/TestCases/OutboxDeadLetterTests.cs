using System.Text.Json;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

/// <summary>M15 made <see cref="OutboxDeadLetter"/> a value. An admin endpoint that returns the rows as JSON must see the same
/// shape, and a row without an error must keep its null.</summary>
public class OutboxDeadLetterTests
{
    [Fact]
    public void DeadLetter_IsAValue_WithTheSameJsonShape()
    {
        Assert.True(typeof(OutboxDeadLetter).IsValueType);
        var failedOn = new DateTime(2026, 11, 16, 0, 0, 0, DateTimeKind.Utc);
        OutboxDeadLetter[] rows = [new(Guid.Empty, 3, 5, "broker said no", failedOn), new(Guid.Empty, 4, 1, null, failedOn)];

        var json = JsonSerializer.Serialize(rows);

        Assert.Equal(
            """[{"Id":"00000000-0000-0000-0000-000000000000","TypeId":3,"RetryCount":5,"Error":"broker said no","FailedOnUtc":"2026-11-16T00:00:00Z"},"""
            + """{"Id":"00000000-0000-0000-0000-000000000000","TypeId":4,"RetryCount":1,"Error":null,"FailedOnUtc":"2026-11-16T00:00:00Z"}]""",
            json);
        Assert.Equal(rows, JsonSerializer.Deserialize<OutboxDeadLetter[]>(json));
    }
}
