using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Princz.Outbox.Inbox
{
    [EntityTypeConfiguration(typeof(InboxMessageConfiguration))]
    public sealed class InboxMessageEntity
    {
        public required string MessageId { get; set; }
        public required string ConsumerType { get; set; }
        public DateTime ProcessedOnUtc { get; set; }
    }

    public sealed class InboxMessageConfiguration : IEntityTypeConfiguration<InboxMessageEntity>
    {
        public void Configure(EntityTypeBuilder<InboxMessageEntity> builder)
        {
            builder.ToTable("inbox_messages", "outbox",
                t => t.HasCheckConstraint("CK_inbox_messages_message_id_not_empty", "message_id <> '00000000-0000-0000-0000-000000000000'"));
            builder.HasKey(e => new { e.MessageId, e.ConsumerType });
            builder.Property(e => e.MessageId).HasColumnName("message_id").HasColumnType("text").HasColumnOrder(1).IsRequired();
            builder.Property(e => e.ConsumerType).HasColumnName("consumer_type").HasColumnType("text").HasColumnOrder(2).IsRequired();
            builder.Property(e => e.ProcessedOnUtc).HasColumnName("processed_on_utc").HasColumnType("timestamptz").HasColumnOrder(0).IsRequired();
            builder.HasIndex(e => e.ProcessedOnUtc).HasDatabaseName("IX_inbox_messages_processed");
        }
    }
}
