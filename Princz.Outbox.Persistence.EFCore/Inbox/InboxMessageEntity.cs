using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Princz.Outbox.Persistence.Npgsql;

namespace Princz.Outbox.Persistence.EFCore;

[EntityTypeConfiguration(typeof(InboxMessageConfiguration))]
public sealed class InboxMessageEntity
{
    public Guid MessageId { get; set; }
    /// <summary>The consumer id passed to <c>InboxProcessor.ProcessAsync</c> (<c>InboxConsumer&lt;T&gt;.ConsumerId</c> for a MassTransit consumer).</summary>
    public int ConsumerId { get; set; }
    /// <summary>Stamped by the database (clock_timestamp()) when the marker is inserted.</summary>
    public DateTime ProcessedOnUtc { get; set; }
}

public sealed class InboxMessageConfiguration : IEntityTypeConfiguration<InboxMessageEntity>
{
    private readonly string _schema;

    /// <summary>For the default schema, <c>outbox</c>.</summary>
    public InboxMessageConfiguration() : this(OutboxSchemaName.Default) { }

    public InboxMessageConfiguration(string schema) => _schema = OutboxSchemaName.Validate(schema);

    public void Configure(EntityTypeBuilder<InboxMessageEntity> builder)
    {
        const int ProcessedOnUtcOrder = 0, MessageIdOrder = 1, ConsumerIdOrder = 2;
        builder.ToTable("inbox_messages", _schema,
            static t => t.HasCheckConstraint("CK_inbox_messages_message_id_not_empty", "message_id <> '00000000-0000-0000-0000-000000000000'::uuid"));
        builder.HasKey(static e => new { e.MessageId, e.ConsumerId });
        builder.Property(static e => e.MessageId).HasColumnName("message_id").HasColumnType("uuid").HasColumnOrder(MessageIdOrder).ValueGeneratedNever();
        builder.Property(static e => e.ConsumerId).HasColumnName("consumer_id").HasColumnType("integer").HasColumnOrder(ConsumerIdOrder).ValueGeneratedNever();
        builder.Property(static e => e.ProcessedOnUtc).HasColumnName("processed_on_utc").HasColumnType("timestamptz").HasColumnOrder(ProcessedOnUtcOrder)
            .HasDefaultValueSql("clock_timestamp()");
        builder.HasIndex(static e => e.ProcessedOnUtc).HasDatabaseName("IX_inbox_messages_processed");
    }
}
