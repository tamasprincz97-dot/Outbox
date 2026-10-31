using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Princz.Outbox.Test.ExampleServices.SecondMicroservice.Entities
{
    [EntityTypeConfiguration(typeof(ProductReplicaConfiguration))]
    public class ProductReplica
    {
        public int Id { get; set; }

        public int OriginalEntityId { get; set; }

        public required string Name { get; set; }
    }


    public class ProductReplicaConfiguration : IEntityTypeConfiguration<ProductReplica>
    {
        public void Configure(EntityTypeBuilder<ProductReplica> builder)
        {
            builder.HasKey(e => e.Id).HasName("id");

            builder.ToTable("entity", "replica");

            builder.Property(e => e.Id).HasColumnName("id");

            builder.Property(e => e.OriginalEntityId).HasColumnName("original_id");

            builder.Property(e => e.Name).HasColumnName("name").HasColumnType("text").IsRequired(false);
        }
    }
}
