using Microsoft.EntityFrameworkCore;
using Princz.Outbox.Persistence.EFCore;
using Princz.Outbox.Persistence.Npgsql;

namespace Princz.Outbox.Test.ExampleServices.FirstMicroservice.Entities
{
    /// <summary>
    /// This dbContext represents the database of the microservice that is the owner of the Products entity
    /// When we add a new product here we will publish an event to let the other microservice know about the new product
    /// </summary>
    public class FirstMicroserviceDbContext : OutboxDbContext
    {
        public FirstMicroserviceDbContext(DbContextOptions<FirstMicroserviceDbContext> options)
            : base(options) { }

        /// <summary>For the per-layout test contexts, which EF models separately.</summary>
        protected FirstMicroserviceDbContext(DbContextOptions options)
            : base(options) { }

        // Tier 2: OUTBOX_TEST_LAYOUT picks the layout every suite that is not parameterized over layouts runs against.
        protected override Princz.Outbox.Persistence.Npgsql.OutboxStorageLayout StorageLayout => Princz.Outbox.Test.TestUtils.TestLayout.Current;

        public virtual DbSet<Product> Products { get; set; }
    }
}
