using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Princz.Outbox.Persistence.EFCore;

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
        builder.HasKey(static e => e.Id);

        builder.ToTable("outbox_message_types", "outbox");

        builder.Property(static e => e.Id)
            .HasColumnName("id")
            .HasColumnType("integer")
            .HasColumnOrder(0)
            .ValueGeneratedNever();

        builder.Property(static e => e.AssemblyQualifiedTypeName)
            .HasColumnName("assembly_qualified_type_name")
            .HasColumnType("text")
            .HasColumnOrder(1)
            .IsRequired(true);
    }
}
