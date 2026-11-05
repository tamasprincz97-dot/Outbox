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
        public string? LockedBy { get; set; }         // instanceId that holds the current lease
        public DateTimeOffset? LeasedUntil { get; set; }   // lease expiry; null = not leased
        public DateTimeOffset? NextRetryAt { get; set; }   // null = ready; set after failure
        public DateTime? FailedPermanentlyOnUtc { get; set; }  // set after MaxRetries exhausted
    }

    public sealed class OutboxMessageConfiguration : IEntityTypeConfiguration<OutboxMessageEntity>
    {
        public void Configure(EntityTypeBuilder<OutboxMessageEntity> builder)
        {
            builder.HasKey(e => e.Id);

            builder.Property(e => e.Id)
                .HasColumnName("id")
                .ValueGeneratedNever();

            builder.ToTable("outbox_messages", "outbox");

            builder.Property(e => e.Id)
                .HasColumnName("id")
                .HasColumnType("uuid")
                .HasColumnOrder(0);

            builder.Property(e => e.OccurredOnUtc)
                .HasColumnName("occurred_on_utc")
                .HasColumnType("timestamptz")
                .HasColumnOrder(1)
                .IsRequired(true);

            builder.Property(e => e.ProcessedOnUtc)
                .HasColumnName("processed_on_utc")
                .HasColumnType("timestamptz")
                .HasColumnOrder(2)
                .IsRequired(false);

            builder.Property(e => e.TypeId)
                .HasColumnName("type_id")
                .HasColumnType("integer")
                .HasColumnOrder(3)
                .IsRequired(true);

            builder.Property(e => e.Error)
                .HasColumnName("error")
                .HasColumnType("text")
                .HasColumnOrder(4)
                .IsRequired(false);

            builder.Property(e => e.RetryCount)
                .HasColumnName("retry_count")
                .HasColumnType("integer")
                .HasDefaultValue(0)
                .IsRequired();

            builder.Property(e => e.LockedBy)
                .HasColumnName("locked_by")
                .HasColumnType("text")
                .IsRequired(false);

            builder.Property(e => e.LeasedUntil)
                .HasColumnName("leased_until")
                .HasColumnType("timestamptz")
                .IsRequired(false);

            builder.Property(e => e.NextRetryAt)
                .HasColumnName("next_retry_at")
                .HasColumnType("timestamptz")
                .IsRequired(false);

            builder.Property(e => e.FailedPermanentlyOnUtc)
                .HasColumnName("failed_permanently_on_utc")
                .HasColumnType("timestamptz")
                .IsRequired(false);

            builder.Property(e => e.Content)
                .HasColumnName("content")
                .HasColumnType("bytea")
                .HasColumnOrder(5)
                .IsRequired(true);

            // Payload bytes belong in the heap: wide INCLUDE values can exceed the index tuple limit.
            builder.HasIndex(e => new { e.OccurredOnUtc, e.Id })
                .HasDatabaseName("IX_outbox_messages_pending")
                .HasFilter("processed_on_utc IS NULL AND failed_permanently_on_utc IS NULL");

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
