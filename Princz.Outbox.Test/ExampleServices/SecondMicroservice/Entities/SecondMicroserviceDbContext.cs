using Microsoft.EntityFrameworkCore;
using Princz.Outbox.Persistence.EFCore;
using Princz.Outbox.Persistence.Npgsql;

namespace Princz.Outbox.Test.ExampleServices.SecondMicroservice.Entities
{
    /// <summary>
    /// This dbContext represents the database of the second microservice who needs to know about new products that are added
    /// The second microservice will subscribe to events about the new products and these event consumers will add new products to the database
    /// </summary>
    public class SecondMicroserviceDbContext : OutboxDbContext
    {
        public SecondMicroserviceDbContext(DbContextOptions<SecondMicroserviceDbContext> options)
            : base(options) { }

        protected override Princz.Outbox.Persistence.Npgsql.OutboxStorageLayout StorageLayout => Princz.Outbox.Test.TestUtils.TestLayout.Current;

        public virtual DbSet<ProductReplica> ReplicaProducts { get; set; }
    }
}
