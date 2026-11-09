using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Princz.Outbox.Outbox.Database
{
    [EntityTypeConfiguration(typeof(OutboxMessageConfiguration))]
    public sealed class OutboxMessageEntity
    {
        public Guid Id { get; set; }
        public required int TypeId { get; set; }
        public OutboxMessageEntityType? Type { get; set; }
        public required byte[] Content { get; set; }
        public DateTime OccurredOnUtc { get; set; }
        public DateTime? ProcessedOnUtc { get; set; }
        public string? Error { get; set; }
        public int RetryCount { get; set; }           // incremented on each failed publish attempt
        public DateTimeOffset? NextRetryAt { get; set; }   // null = ready; set after failure
        public DateTime? FailedPermanentlyOnUtc { get; set; }  // set after MaxRetries exhausted
    }

    public sealed class OutboxMessageConfiguration : IEntityTypeConfiguration<OutboxMessageEntity>
    {
        public void Configure(EntityTypeBuilder<OutboxMessageEntity> builder)
        {
            builder.HasKey(e => e.Id);

            // Backstop for every writer, raw SQL included: an empty id would collide with every other empty id.
            builder.ToTable("outbox_messages", "outbox",
                t => t.HasCheckConstraint("CK_outbox_messages_id_not_empty", "id <> '00000000-0000-0000-0000-000000000000'"));

            // Column order is "column tetris": 8-byte columns first, then 4-byte ones, then variable-length ones, so no alignment
            // padding sits between them.
            builder.Property(e => e.Id)
                .HasColumnName("id")
                .HasColumnOrder(0)
                .HasColumnType("uuid")
                .ValueGeneratedNever();

            builder.Property(e => e.OccurredOnUtc)
                .HasColumnName("occurred_on_utc")
                .HasColumnOrder(1)
                .HasColumnType("timestamptz")
                .IsRequired(true);

            builder.Property(e => e.ProcessedOnUtc)
                .HasColumnName("processed_on_utc")
                .HasColumnOrder(2)
                .HasColumnType("timestamptz")
                .IsRequired(false);

            builder.Property(e => e.TypeId)
                .HasColumnName("type_id")
                .HasColumnOrder(5)
                .HasColumnType("integer")
                .IsRequired(true);

            builder.Property(e => e.Error)
                .HasColumnName("error")
                .HasColumnOrder(7)
                .HasColumnType("text")
                .IsRequired(false);

            builder.Property(e => e.RetryCount)
                .HasColumnName("retry_count")
                .HasColumnOrder(6)
                .HasColumnType("integer")
                .HasDefaultValue(0)
                .IsRequired();

            builder.Property(e => e.NextRetryAt)
                .HasColumnName("next_retry_at")
                .HasColumnOrder(3)
                .HasColumnType("timestamptz")
                .IsRequired(false);

            builder.Property(e => e.FailedPermanentlyOnUtc)
                .HasColumnName("failed_permanently_on_utc")
                .HasColumnOrder(4)
                .HasColumnType("timestamptz")
                .IsRequired(false);

            builder.Property(e => e.Content)
                .HasColumnName("content")
                .HasColumnOrder(8)
                .HasColumnType("bytea")
                .IsRequired(true);

            // Two dispatch streams, so neither claim walks past the other's rows (experiment E1): fresh rows in write order,
            // and rows waiting for a retry in due order. Payload bytes belong in the heap: wide INCLUDE values can exceed the
            // index tuple limit.
            builder.HasIndex(e => new { e.OccurredOnUtc, e.Id })
                .HasDatabaseName("IX_outbox_messages_fresh")
                .HasFilter("processed_on_utc IS NULL AND failed_permanently_on_utc IS NULL AND next_retry_at IS NULL");

            builder.HasIndex(e => new { e.NextRetryAt, e.OccurredOnUtc, e.Id })
                .HasDatabaseName("IX_outbox_messages_due")
                .HasFilter("processed_on_utc IS NULL AND failed_permanently_on_utc IS NULL AND next_retry_at IS NOT NULL");

            // Retention deletes and dead-letter reads would otherwise scan the whole table.
            builder.HasIndex(e => e.ProcessedOnUtc)
                .HasDatabaseName("IX_outbox_messages_processed")
                .HasFilter("processed_on_utc IS NOT NULL");

            builder.HasIndex(e => new { e.FailedPermanentlyOnUtc, e.Id })
                .HasDatabaseName("IX_outbox_messages_dead_letters")
                .HasFilter("failed_permanently_on_utc IS NOT NULL");

            builder.HasOne(e => e.Type)
                .WithMany()
                .HasForeignKey(e => e.TypeId)
                .OnDelete(DeleteBehavior.Restrict);
        }
    }
}
