using System.Reflection;
using Princz.Outbox.Persistence.Npgsql;

namespace Princz.Outbox.Test.TestUtils;

/// <summary>Every SQL text and name of a service that sets no schema, one per line, in a fixed order.</summary>
internal static class DefaultSchemaTexts
{
    private const BindingFlags Any = BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    // The members added with the schema setting are no texts of their own, and those of a paused destination are newer than it.
    private static readonly HashSet<string> Added = ["Schema", "Prefix", "InboxPurge", "EarlyWalk", "EarlyRead", "CountPaused"];

    internal static IEnumerable<string> All()
    {
        foreach (var layout in new[] { OutboxStorageLayout.SingleTable, OutboxStorageLayout.Split })
        {
            foreach (var text in Of(OutboxLayoutSql.For(layout))) yield return $"{layout} {text}";
            // What the released migration runs. PostCreateSql adds the tables of later versions.
            yield return $"{layout} post {OutboxSchema.FirstPostCreateSql(layout)}";
            yield return $"{layout} lz4 {OutboxSchema.PayloadCompressionSql(layout)}";
            yield return $"{layout} fill {OutboxSchema.ChurnFillFactorSql(layout, 80)}";
            yield return $"{layout} metadata {OutboxSchema.MetadataColumnSql(layout)}";
            yield return $"{layout} partitions {OutboxPartitioning.EnableSql(layout)}";
        }
        yield return OutboxSchema.FunctionsSql;
        yield return OutboxPartitioning.FunctionsSql;
        foreach (var type in new[] { typeof(NpgsqlInboxInsert), typeof(NpgsqlInboxInsertMany) })
            // ! Both classes have it.
            yield return (string)type.GetField("Sql", Any)!.GetRawConstantValue()!;
        yield return $"{OutboxPartitioning.PartitionLockKey} {NpgsqlOutboxNotifier.DefaultChannel} {NpgsqlWalOutboxNotifier.DefaultPublication}";
    }

    /// <summary>Every text that a layout and schema has, the ones built on first use too.</summary>
    internal static IEnumerable<string> Of(OutboxLayoutSql sql)
    {
        foreach (var member in typeof(OutboxLayoutSql).GetProperties(Any).OrderBy(static p => p.Name, StringComparer.Ordinal))
        {
            if (member.PropertyType == typeof(string) && !Added.Contains(member.Name)) yield return $"{member.Name} {member.GetValue(sql)}";
        }
        foreach (var target in sql.Copy) yield return $"Copy {target.Sql}";
        yield return $"Tables {string.Join(',', sql.Tables)}";
        foreach (var field in typeof(OutboxLayoutSql).GetFields(Any).Where(static f => f.IsLiteral && f.FieldType == typeof(string)).OrderBy(static f => f.Name, StringComparer.Ordinal))
            yield return $"{field.Name} {field.GetRawConstantValue()}";
        foreach (var field in typeof(OutboxLayoutSql).GetFields(Any).Where(static f => f is { IsStatic: true, IsLiteral: false } && f.FieldType == typeof(string)
            && !f.Name.Contains('<', StringComparison.Ordinal)).OrderBy(static f => f.Name, StringComparer.Ordinal))
            yield return $"{field.Name} {field.GetValue(null)}";
    }
}
