using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Princz.Outbox.Persistence.Npgsql;

namespace Princz.Outbox.Persistence.EFCore;

/// <summary>An outbox row as EF maps it.</summary>
/// <remarks>EF does not insert the dispatch state (<see cref="ProcessedOnUtc"/>, <see cref="Error"/>, <see cref="RetryCount"/>,
/// <see cref="NextRetryAt"/>, <see cref="FailedPermanentlyOnUtc"/>): a new row starts with the column defaults whatever the
/// entity holds. An update of a tracked row still writes them.</remarks>
public sealed class OutboxMessageEntity
{
    /// <summary>A time-ordered id (ULID or UUIDv7): its first 48 bits are the enqueue time; no separate time column exists.</summary>
    public Guid Id { get; set; }
    /// <summary>An <see cref="OutboxMessageEntityType"/> id. No foreign key: every writer stores only registered ids.</summary>
    public required int TypeId { get; set; }
    public required byte[] Content { get; set; }
    /// <summary>The serializer that produced <see cref="Content"/>. Required: the column has no default.</summary>
    public required OutboxContentFormat ContentFormat { get; set; }
    /// <summary>The transformation applied on top of <see cref="ContentFormat"/>. Required: the column has no default.</summary>
    public required OutboxContentEncoding ContentEncoding { get; set; }
    /// <summary>The W3C traceparent of the Activity that enqueued the row (55 characters); null when none was recorded.</summary>
    public string? TraceParent { get; set; }
    /// <summary>Business correlation (<see cref="IOutboxCorrelated"/>); null for events without one.</summary>
    public Guid? CorrelationId { get; set; }
    /// <summary>
    /// What the wire needs beside the other columns, as JSON text whose format belongs to the library, now an outside message
    /// id (<see cref="OutboxPublishOptions.MessageId"/>); null for a message that needs nothing. Do not write it yourself.
    /// </summary>
    public string? Metadata { get; set; }
    public DateTime? ProcessedOnUtc { get; set; }
    public string? Error { get; set; }
    public int RetryCount { get; set; }           // incremented on each failed publish attempt
    public DateTime? NextRetryAt { get; set; }   // UTC; null = ready; set after failure
    public DateTime? FailedPermanentlyOnUtc { get; set; }  // set when the last of OutboxOptions.MaxAttempts fails
}

/// <summary>
/// Maps <see cref="OutboxMessageEntity"/> in the given layout. Applied by
/// <see cref="ModelBuilderExtensions.AddOutboxEntities(ModelBuilder, OutboxStorageLayout, string)"/>; the entity carries no
/// <c>[EntityTypeConfiguration]</c>, so a split model never picks up the single-table mapping.
/// </summary>
public sealed class OutboxMessageConfiguration(OutboxStorageLayout layout = OutboxStorageLayout.SingleTable, string schema = "outbox")
    : IEntityTypeConfiguration<OutboxMessageEntity>
{
    // A W3C traceparent is always 55 characters: 00-{32 hex trace id}-{16 hex span id}-{2 hex flags}.
    private const string TraceParentCheck = "traceparent IS NULL OR octet_length(traceparent) = 55";

    private readonly string _schema = OutboxSchemaName.Validate(schema);

    private static readonly string[] DispatchState =
    [
        nameof(OutboxMessageEntity.ProcessedOnUtc), nameof(OutboxMessageEntity.Error), nameof(OutboxMessageEntity.RetryCount),
        nameof(OutboxMessageEntity.NextRetryAt), nameof(OutboxMessageEntity.FailedPermanentlyOnUtc),
    ];

    public void Configure(EntityTypeBuilder<OutboxMessageEntity> builder)
    {
        builder.HasKey(e => e.Id);

        if (layout == OutboxStorageLayout.Split)
        {
            // Split by mutability. Records (main fragment) holds what never changes after insert, plus the CHECKs. State
            // (split fragment) holds what dispatch updates, plus the lane indexes. EF's linking FK (state.id -> records.id)
            // and the fresh index, which EF would also put on records, are fixed by OutboxSchema.PostCreateSql: no foreign
            // keys exist in the outbox tables, and the writers insert both rows in one statement or transaction.
            builder.ToTable("outbox_message_records", _schema, t =>
            {
                t.HasCheckConstraint("CK_outbox_message_records_id_not_empty", "id <> '00000000-0000-0000-0000-000000000000'");
                t.HasCheckConstraint("CK_outbox_message_records_traceparent", TraceParentCheck);
            });
            builder.SplitToTable("outbox_message_state", _schema, t =>
            {
                t.Property(e => e.Id);
                t.Property(e => e.ProcessedOnUtc);
                t.Property(e => e.NextRetryAt);
                t.Property(e => e.FailedPermanentlyOnUtc);
                t.Property(e => e.RetryCount);
                t.Property(e => e.Error);
            });
        }
        else if (layout == OutboxStorageLayout.SingleTable)
        {
            // Backstop for every writer, raw SQL included: an empty id would collide with every other empty id.
            builder.ToTable("outbox_messages", _schema, t =>
            {
                t.HasCheckConstraint("CK_outbox_messages_id_not_empty", "id <> '00000000-0000-0000-0000-000000000000'");
                t.HasCheckConstraint("CK_outbox_messages_traceparent", TraceParentCheck);
            });
        }
        else
        {
            CommunityToolkit.Diagnostics.ThrowHelper.ThrowArgumentOutOfRangeException(nameof(layout));
        }

        // Column order is "column tetris": 8-byte columns first, then 4- and 2-byte ones (type_id, the two smallints, then
        // retry_count, still 4-aligned), then variable-length ones, so no alignment padding sits between them.
        builder.Property(e => e.Id)
            .HasColumnName("id")
            .HasColumnOrder(ColumnOrder.Id)
            .HasColumnType("uuid")
            .ValueGeneratedNever();

        builder.Property(e => e.ProcessedOnUtc)
            .HasColumnName("processed_on_utc")
            .HasColumnOrder(ColumnOrder.ProcessedOnUtc)
            .HasColumnType("timestamptz")
            .IsRequired(false);

        builder.Property(e => e.TypeId)
            .HasColumnName("type_id")
            .HasColumnOrder(ColumnOrder.TypeId)
            .HasColumnType("integer")
            .IsRequired(true);

        // Immutable, so on records under Split, right after type_id. NOT NULL with no default: every writer sends both.
        builder.Property(e => e.ContentFormat)
            .HasColumnName("content_format")
            .HasColumnOrder(ColumnOrder.ContentFormat)
            .HasColumnType("smallint")
            .IsRequired();

        builder.Property(e => e.ContentEncoding)
            .HasColumnName("content_encoding")
            .HasColumnOrder(ColumnOrder.ContentEncoding)
            .HasColumnType("smallint")
            .IsRequired();

        // Immutable and nullable, so on records under Split; a NULL costs no bytes (it fits the tuple header's null bitmap).
        builder.Property(e => e.CorrelationId)
            .HasColumnName("correlation_id")
            .HasColumnOrder(ColumnOrder.CorrelationId)
            .HasColumnType("uuid")
            .IsRequired(false);

        builder.Property(e => e.TraceParent)
            .HasColumnName("traceparent")
            .HasColumnOrder(ColumnOrder.TraceParent)
            .HasColumnType("text")
            .IsRequired(false);

        builder.Property(e => e.Error)
            .HasColumnName("error")
            .HasColumnOrder(ColumnOrder.Error)
            .HasColumnType("text")
            .IsRequired(false);

        builder.Property(e => e.RetryCount)
            .HasColumnName("retry_count")
            .HasColumnOrder(ColumnOrder.RetryCount)
            .HasColumnType("integer")
            .HasDefaultValue(0)
            // The default fills the column, since EF leaves it out of the INSERT (below). A default alone makes EF treat
            // the column as store-generated and add RETURNING retry_count to every inserted row, hence ValueGeneratedNever.
            .ValueGeneratedNever()
            .IsRequired();

        builder.Property(e => e.NextRetryAt)
            .HasColumnName("next_retry_at")
            .HasColumnOrder(ColumnOrder.NextRetryAt)
            .HasColumnType("timestamptz")
            .IsRequired(false);

        builder.Property(e => e.FailedPermanentlyOnUtc)
            .HasColumnName("failed_permanently_on_utc")
            .HasColumnOrder(ColumnOrder.FailedPermanentlyOnUtc)
            .HasColumnType("timestamptz")
            .IsRequired(false);

        builder.Property(e => e.Content)
            .HasColumnName("content")
            .HasColumnOrder(ColumnOrder.Content)
            .HasColumnType("bytea")
            .IsRequired(true);

        // Immutable and nullable, so on records under Split. Last, where ALTER TABLE ADD COLUMN puts it (OutboxSchema.MetadataColumnSql).
        builder.Property(e => e.Metadata)
            .HasColumnName("metadata")
            .HasColumnOrder(ColumnOrder.Metadata)
            .HasColumnType("text")
            .IsRequired(false);

        // The dispatch state holds its column default at every insert, so EF leaves it out of the INSERT instead of sending
        // five parameters per row (owner decision O-6). No schema change; updates still write these columns.
        foreach (var state in DispatchState)
            builder.Property(state).Metadata.SetBeforeSaveBehavior(PropertySaveBehavior.Ignore);

        // Two dispatch streams, so neither claim walks past the other's rows (experiment E1): fresh rows in id (= write
        // time) order, and rows waiting for a retry in due order. Payload bytes belong in the heap: wide INCLUDE values can
        // exceed the index tuple limit. Retention walks the primary key by id range, so there is no processed index.
        var prefix = layout == OutboxStorageLayout.Split ? "IX_outbox_message_state" : "IX_outbox_messages";
        // Under Split the fresh index is (id) on state, which EF cannot express (it maps an index to every fragment
        // holding its key columns, and id is on records too): OutboxSchema.PostCreateSql creates it.
        if (layout == OutboxStorageLayout.SingleTable)
        {
            builder.HasIndex(e => e.Id)
                .HasDatabaseName($"{prefix}_fresh")
                .HasFilter(OutboxSchema.FreshFilter);
        }

        builder.HasIndex(e => new { e.NextRetryAt, e.Id })
            .HasDatabaseName($"{prefix}_due")
            .HasFilter("processed_on_utc IS NULL AND failed_permanently_on_utc IS NULL AND next_retry_at IS NOT NULL");

        builder.HasIndex(e => new { e.FailedPermanentlyOnUtc, e.Id })
            .HasDatabaseName($"{prefix}_dead_letters")
            .HasFilter("failed_permanently_on_utc IS NOT NULL");

        // Storage parameters (REVISION 6). Npgsql puts an entity's storage parameters on every table it maps to, so under
        // Split the model carries only what both tables share (vacuum_truncate off); OutboxSchema.PostCreateSql adds the
        // churn table's autovacuum settings to state.
        if (layout == OutboxStorageLayout.SingleTable)
        {
            foreach (var (name, value) in OutboxSchema.ChurnStorageParameters)
                builder.HasStorageParameter(name, value);
        }
        else
        {
            builder.HasStorageParameter("vacuum_truncate", false);
        }
    }

    // The physical column order: 8-byte columns, then 4- and 2-byte ones, then variable-length ones.
    private static class ColumnOrder
    {
        public const int Id = 0, ProcessedOnUtc = 1, NextRetryAt = 2, FailedPermanentlyOnUtc = 3, TypeId = 4, ContentFormat = 5,
            ContentEncoding = 6, RetryCount = 7, Error = 8, CorrelationId = 9, TraceParent = 10, Content = 11, Metadata = 12;
    }
}
