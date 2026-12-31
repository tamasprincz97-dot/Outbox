using Npgsql;
using Princz.Messaging;
using Princz.Outbox.Persistence.Npgsql;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

/// <summary>
/// The text and the values that <see cref="RecordedSql"/> sends. What a text means is asked of PostgreSQL and not of the scanner:
/// a value in a refused place would have become a part of the text, and one in an allowed place arrives.
/// </summary>
public sealed class RecordedSqlTests(TestDbInDockerFixture fixture) : TestDbTestBase(fixture), IDisposable
{
    private readonly RecordedSqlPool _pool = new();
    private readonly NpgsqlOutboxWriter _writer = new(NpgsqlOutboxWriterTests.Serializer, TimeProvider.System, null, TestLayout.Current, schema: TestSchema.Current);
    private NpgsqlRecordedBatch? _batch;

    public void Dispose() => _batch?.Dispose();

    private MessageContext Context()
    {
        var context = new MessageContext(_batch ??= new(_writer, 1), _pool);
        context.Open(Guid.NewGuid());
        return context;
    }

    private static NpgsqlBatchCommand Build(MessageContext context, [System.Runtime.CompilerServices.InterpolatedStringHandlerArgument("context")] ref RecordedSql sql) =>
        sql.Record(one: false);

    private static void AssertRecorded(NpgsqlBatchCommand command, string sql, params object[] values)
    {
        Assert.Equal(sql, command.CommandText);
        Assert.Equal(values, command.Parameters.Select(parameter => parameter.Value));
    }

    // One first part, one length and two values, but five, four and five parts.
    [Fact]
    public void TextsThatShareACommand_CanHaveDifferentNumbersOfParts_InEveryOrder()
    {
        foreach (var order in new[] { "abc", "acb", "bac", "bca", "cab", "cba" })
        {
            var context = new MessageContext(_batch ??= new(_writer, 1), new());
            context.Open(Guid.NewGuid());
            foreach (var which in order + order)
            {
                var (x, y) = (which + 1, which + 2);
                if (which == 'a') AssertRecorded(Build(context, $"SELECT {x} + 00 + {y}"), "SELECT $1 + 00 + $2", x, y);
                else if (which == 'b') AssertRecorded(Build(context, $"SELECT {x} + {y} + 00"), "SELECT $1 + $2 + 00", x, y);
                else AssertRecorded(Build(context, $"SELECT {x} + {y} + 01"), "SELECT $1 + $2 + 01", x, y);
            }
        }
    }

    [Fact]
    public void TextThatEndsWithItsValue_AndALongerOne_ShareACommand()
    {
        var context = Context();
        for (var round = 0; round < 2; round++)
        {
            AssertRecorded(Build(context, $"SELECT {1}, 1 + {2}"), "SELECT $1, 1 + $2", 1, 2);
            AssertRecorded(Build(context, $"SELECT {3}, {4} + 1"), "SELECT $1, $2 + 1", 3, 4);
            AssertRecorded(Build(context, $"SELECT {5}, {6} + 2"), "SELECT $1, $2 + 2", 5, 6);
            AssertRecorded(Build(context, $"SELECT {7}, 2 + {8}"), "SELECT $1, 2 + $2", 7, 8);
        }
    }

    [Fact]
    public void ValueOutsideAnExpression_IsRefused()
    {
        var c = Context();
        const string V = "v";
        Refused(() => Build(c, $"SELECT '{V}'"));
        Refused(() => Build(c, $"SELECT 'it''s {V}'"));
        Refused(() => Build(c, $"SELECT '\\', '{V}'"));
        Refused(() => Build(c, $"SELECT E'a\\' {V}'"));
        Refused(() => Build(c, $"SELECT e'\\\\', '{V}'"));
        Refused(() => Build(c, $"SELECT E'a''b\\'{V}'"));
        Refused(() => Build(c, $"SELECT E'a' -- the string goes on\n 'b\\'{V}'"));
        Refused(() => Build(c, $"SELECT U&'d\\0061t{V}'"));
        Refused(() => Build(c, $"SELECT $${V}$$"));
        Refused(() => Build(c, $"SELECT {V}, $tag${V}$tag$, {V}"));
        Refused(() => Build(c, $"SELECT $a$ $b$ $ $A$ {V} $a$"));
        Refused(() => Build(c, $"SELECT $ő$ {V} $ő$"));
        Refused(() => Build(c, $"SELECT $${V}"));
        Refused(() => Build(c, $"SELECT 1 AS \"{V}\""));
        Refused(() => Build(c, $"SELECT 1 AS \"a\"\"{V}\""));
        Refused(() => Build(c, $"SELECT 1 -- {V}"));
        Refused(() => Build(c, $"SELECT 1 /* {V} */"));
        Refused(() => Build(c, $"SELECT 1 /* a /* b */ {V} */"));
        // Two texts that the compiler leaves apart.
        Refused(() => Build(c, $"SELECT $ta" + $"g$ {V} $tag$"));
        // PostgreSQL would read a name, another number, or the start of a quote.
        Refused(() => Build(c, $"SELECT name{V}"));
        Refused(() => Build(c, $"SELECT ${V}"));
        Refused(() => Build(c, $"SELECT {V}0"));
        Refused(() => Build(c, $"SELECT {V}AS a"));
        Refused(() => Build(c, $"SELECT {V}{V}"));
    }

    private static void Refused(Action record)
    {
        var error = Assert.Throws<ArgumentException>(record);
        Assert.Contains("in braces", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ValueInAnExpression_Arrives_WhateverStandsAroundIt()
    {
        var c = Context();
        const string V = "o'v$1\\";
        await StoresAsync(Build(c, $"SELECT {V}"), V);
        await StoresAsync(Build(c, $"SELECT 'a' || {V} || 'it''s'"), "a" + V + "it's");
        await StoresAsync(Build(c, $"SELECT 'a\\' || {V}"), "a\\" + V);
        await StoresAsync(Build(c, $"SELECT E'a\\'b''\\\\' || {V}"), "a'b'\\" + V);
        await StoresAsync(Build(c, $"SELECT E'a'\n'\\'' || {V}"), "a'" + V);
        await StoresAsync(Build(c, $"SELECT 'a'\n'\\' || {V}"), "a\\" + V);
        await StoresAsync(Build(c, $"SELECT U&'\\0061' || {V}"), "a" + V);
        await StoresAsync(Build(c, $"SELECT $$a'\"--/*$$ || {V} || $t$$$ $T$ $t$"), "a'\"--/*" + V + "$$ $T$ ");
        await StoresAsync(Build(c, $"SELECT {V}||$ő$'$ő$"), V + "'");
        await StoresAsync(Build(c, $"SELECT a$b$c || {V} FROM (SELECT 'n'::text) AS n(a$b$c)"), "n" + V);
        await StoresAsync(Build(c, $"SELECT \"a'\"\"--\" || {V} FROM (SELECT 'n'::text) AS n(\"a'\"\"--\")"), "n" + V);
        await StoresAsync(Build(c, $"SELECT 'a' /* ' /* \" */ $$ */ || {V} -- it's {{braces}}"), "a" + V);
        await StoresAsync(Build(c, $"SELECT 'a' -- it's\r || {V}"), "a" + V);
        await StoresAsync(Build(c, $"SELECT ({V}::text)"), V);
        await StoresAsync(Build(c, $"SELECT (ARRAY[{V},{V}])[2]"), V);
        // The same text a second time comes from the pool.
        await StoresAsync(Build(c, $"SELECT 'a' || {V} || 'it''s'"), "a" + V + "it's");
    }

    private async Task StoresAsync(NpgsqlBatchCommand recorded, string expected)
    {
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        await using var connection = await source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using (var create = new NpgsqlCommand("CREATE TEMP TABLE stored (value text) ON COMMIT DROP", connection)) await create.ExecuteNonQueryAsync();
        await using (var insert = new NpgsqlCommand("INSERT INTO stored " + recorded.CommandText, connection))
        {
            foreach (var parameter in recorded.Parameters) insert.Parameters.Add(((ICloneable)parameter).Clone());
            await insert.ExecuteNonQueryAsync();
        }
        await using var read = new NpgsqlCommand("SELECT value FROM stored", connection);
        Assert.Equal(expected, await read.ExecuteScalarAsync());
    }
}
