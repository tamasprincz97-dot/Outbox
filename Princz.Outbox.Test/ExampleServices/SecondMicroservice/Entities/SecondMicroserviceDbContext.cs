using Princz.Outbox.Outbox.Database;
using Microsoft.EntityFrameworkCore;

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

        public virtual DbSet<ProductReplica> ReplicaProducts { get; set; }
    }
}
