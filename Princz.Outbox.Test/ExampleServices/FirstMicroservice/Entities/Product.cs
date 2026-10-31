using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Princz.Outbox.Test.ExampleServices.FirstMicroservice.Entities
{
    [EntityTypeConfiguration(typeof(ProductConfiguration))]
    public class Product
    {
        public int Id { get; set; }

        public required string Name { get; set; }
    }

    public class ProductConfiguration : IEntityTypeConfiguration<Product>
    {
        public void Configure(EntityTypeBuilder<Product> builder)
        {
            builder.HasKey(e => e.Id).HasName("id");

            builder.ToTable("products", "data");

            builder.Property(e => e.Id).HasColumnName("id");
            builder.Property(e => e.Name).HasColumnName("name").HasColumnType("text").IsRequired(false);
        }
    }
}
