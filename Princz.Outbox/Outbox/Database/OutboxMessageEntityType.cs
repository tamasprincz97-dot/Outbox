using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Princz.Outbox.Outbox.Database
{
    [EntityTypeConfiguration(typeof(OutboxMessageEntityTypeConfiguration))]
    public sealed class OutboxMessageEntityType
    {
        public int Id { get; set; }
        public required string AssemblyQualifiedTypeName { get; set; }
    }

    public sealed class OutboxMessageEntityTypeConfiguration : IEntityTypeConfiguration<OutboxMessageEntityType>
    {
        public void Configure(EntityTypeBuilder<OutboxMessageEntityType> builder)
        {
            builder.HasKey(e => e.Id);

            builder.Property(e => e.Id)
                .HasColumnName("id")
                .ValueGeneratedNever();

            builder.ToTable("outbox_message_types", "outbox");

            builder.Property(e => e.Id)
                .HasColumnName("id")
                .HasColumnType("integer")
                .HasColumnOrder(0);

            builder.Property(e => e.AssemblyQualifiedTypeName)
                .HasColumnName("assembly_qualified_type_name")
                .HasColumnType("text")
                .HasColumnOrder(1)
                .IsRequired(true);
        }
    }
}
