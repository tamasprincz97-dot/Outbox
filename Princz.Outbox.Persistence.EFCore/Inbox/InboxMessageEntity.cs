using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Princz.Outbox.Persistence.EFCore
{
    [EntityTypeConfiguration(typeof(InboxMessageConfiguration))]
    public sealed class InboxMessageEntity
    {
        public Guid MessageId { get; set; }
        /// <summary>The consumer's <c>InboxConsumer&lt;T&gt;.ConsumerId</c>.</summary>
        public int ConsumerId { get; set; }
        /// <summary>Stamped by the database (clock_timestamp()) when the marker is inserted.</summary>
        public DateTime ProcessedOnUtc { get; set; }
    }

    public sealed class InboxMessageConfiguration : IEntityTypeConfiguration<InboxMessageEntity>
    {
        public void Configure(EntityTypeBuilder<InboxMessageEntity> builder)
        {
            builder.ToTable("inbox_messages", "outbox",
                t => t.HasCheckConstraint("CK_inbox_messages_message_id_not_empty", "message_id <> '00000000-0000-0000-0000-000000000000'::uuid"));
            builder.HasKey(e => new { e.MessageId, e.ConsumerId });
            builder.Property(e => e.MessageId).HasColumnName("message_id").HasColumnType("uuid").HasColumnOrder(1).ValueGeneratedNever();
            builder.Property(e => e.ConsumerId).HasColumnName("consumer_id").HasColumnType("integer").HasColumnOrder(2).ValueGeneratedNever();
            builder.Property(e => e.ProcessedOnUtc).HasColumnName("processed_on_utc").HasColumnType("timestamptz").HasColumnOrder(0)
                .HasDefaultValueSql("clock_timestamp()");
            builder.HasIndex(e => e.ProcessedOnUtc).HasDatabaseName("IX_inbox_messages_processed");
        }
    }
}
