using Princz.Outbox.Outbox.Database;
using Microsoft.EntityFrameworkCore;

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

        public virtual DbSet<Product> Products { get; set; }
    }
}
