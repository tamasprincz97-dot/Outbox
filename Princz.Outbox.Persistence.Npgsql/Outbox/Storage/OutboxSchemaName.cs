using System.Buffers.Binary;
using System.Collections.Frozen;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using CommunityToolkit.Diagnostics;

namespace Princz.Outbox.Persistence.Npgsql;

/// <summary>
/// The rules of the one name that a service has for the schema of all its library tables, and every name and SQL text that
/// follows from it. <see cref="Default"/> gives the texts and names of a service that sets nothing.
/// </summary>
internal static partial class OutboxSchemaName
{
    internal const string Default = "outbox";

    // PostgreSQL cuts a longer identifier without an error. The longest name made from the schema is that of the publication.
    private const int MaxIdentifierLength = 63;
    private const string PublicationSuffix = "_wal";
    internal const int MaxLength = MaxIdentifierLength - 4;

    // Every keyword of PostgreSQL 14 to 18 that is not "unreserved" (pg_get_keywords, the words that quote_ident quotes). The
    // statements write the name without quotes. public and information_schema are no keywords: the first holds the migration
    // history of the default schema, the second belongs to PostgreSQL.
    private static readonly FrozenSet<string> Refused = """
        all analyse analyze and any array as asc asymmetric authorization between bigint binary bit boolean both case cast char
        character check coalesce collate collation column concurrently constraint create cross current_catalog current_date
        current_role current_schema current_time current_timestamp current_user dec decimal default deferrable desc distinct do
        else end except exists extract false fetch float for foreign freeze from full grant greatest group grouping having ilike
        in initially inner inout int integer intersect interval into is isnull join json json_array json_arrayagg json_exists
        json_object json_objectagg json_query json_scalar json_serialize json_table json_value lateral leading least left like
        limit localtime localtimestamp merge_action national natural nchar none normalize not notnull null nullif numeric offset
        on only or order out outer overlaps overlay placing position precision primary real references returning right row select
        session_user setof similar smallint some substring symmetric system_user table tablesample then time timestamp to
        trailing treat trim true union unique user using values varchar variadic verbose when where window with xmlattributes
        xmlconcat xmlelement xmlexists xmlforest xmlnamespaces xmlparse xmlpi xmlroot xmlserialize xmltable
        public information_schema
        """.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).ToFrozenSet(StringComparer.Ordinal);

    /// <summary>Returns <paramref name="schema"/>, or throws before any SQL text is built from it.</summary>
    internal static string Validate(string schema, [CallerArgumentExpression(nameof(schema))] string parameter = "schema")
    {
        ArgumentNullException.ThrowIfNull(schema, parameter);
        if (schema.Length > MaxLength || !NpgsqlOutboxNotifier.IsValidChannel(schema))
        {
            ThrowHelper.ThrowArgumentException(parameter, $"'{schema}' cannot be the schema of the library's tables: use a lowercase "
                + $"identifier ([a-z_][a-z0-9_]*) of at most {MaxLength} characters.");
        }
        if (schema.StartsWith("pg_", StringComparison.Ordinal) || Refused.Contains(schema))
        {
            ThrowHelper.ThrowArgumentException(parameter, $"'{schema}' cannot be the schema of the library's tables: PostgreSQL reserves "
                + "names that start with pg_, information_schema and its keywords, and public holds the migration history of the "
                + $"default schema. Use another name, for example {(schema.StartsWith("pg_", StringComparison.Ordinal) ? "orders" : schema)}_outbox.");
        }
        return schema;
    }

    /// <summary>The WAL watcher's publication, a name of the database, so each schema has its own.</summary>
    internal static string Publication(string schema) => schema + PublicationSuffix;

    /// <summary>The advisory lock of partition maintenance: the public number for the default schema, a stable hash for another.</summary>
    internal static long PartitionLockKey(string schema) => schema == Default
        ? OutboxPartitioning.PartitionLockKey
        : BinaryPrimitives.ReadInt64BigEndian(SHA256.HashData(Encoding.UTF8.GetBytes("Princz.Outbox partitions " + schema)));

    /// <summary>The advisory lock of the one that moves scheduled messages. Each schema has its own, so two outboxes in one database
    /// do not wait for each other.</summary>
    internal static long ScheduleLockKey(string schema) =>
        BinaryPrimitives.ReadInt64BigEndian(SHA256.HashData(Encoding.UTF8.GetBytes("Princz.Outbox schedule " + schema)));

    /// <summary>
    /// <paramref name="sql"/>, written for the default schema, in <paramref name="schema"/>; the same string for the default. It
    /// changes only a qualifier (<c>outbox.name</c>), the quoted name (<c>'outbox'</c>) and CREATE SCHEMA, so a second run
    /// changes nothing, and a message such as <c>'outbox: ...'</c> stays.
    /// </summary>
    internal static string In(string sql, string schema) => schema == Default ? sql : DefaultName().Replace(sql, schema);

    [GeneratedRegex("""(?<!\w)outbox(?=\.)|(?<=')outbox(?=')|(?<=\bSCHEMA (?:IF NOT EXISTS )?)outbox(?=;)""", RegexOptions.CultureInvariant)]
    private static partial Regex DefaultName();
}
