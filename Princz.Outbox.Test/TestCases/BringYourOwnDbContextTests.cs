using System.Linq;
using Princz.Outbox.EFCore;
using Princz.Outbox.Inbox;
using Princz.Outbox.Outbox.BackgroundService;
using Princz.Outbox.Outbox.Database;
using Princz.Outbox.Outbox.Options;
using Princz.Outbox.Outbox.Storage;
using Princz.Outbox.Outbox.UnitOfWork.EFCore;
using Princz.Outbox.Test.ExampleServices.IntegrationEvents;
using Princz.Outbox.Test.TestContainers;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Princz.Outbox.Test.TestCases
{
    /// <summary>
    /// Regression coverage for "bring your own DbContext": a context that does NOT derive from
    /// <see cref="OutboxDbContext"/> but implements <see cref="IOutboxDbContext"/> and maps the
    /// outbox/inbox tables via <c>modelBuilder.AddOutboxEntities()</c> must work end-to-end with
    /// <c>AddOutboxServices&lt;T&gt;</c> and its scoped outbox store.
    /// </summary>
    public class BringYourOwnDbContextTests : TestDbTestBase
    {
        public BringYourOwnDbContextTests(TestDbInDockerFixture testDbInDockerFixture) : base(testDbInDockerFixture)
        {
        }

        /// <summary>
        /// A DbContext that derives directly from <see cref="DbContext"/> (mimicking a consumer whose
        /// base type is something other than <see cref="OutboxDbContext"/>) and opts into the outbox
        /// schema purely through <see cref="IOutboxDbContext"/> + <see cref="ModelBuilderExtensions.AddOutboxEntities"/>.
        /// </summary>
        public sealed class BringYourOwnDbContext : DbContext, IOutboxDbContext
        {
            public BringYourOwnDbContext(DbContextOptions<BringYourOwnDbContext> options) : base(options) { }

            public DbSet<OutboxMessageEntity> OutboxMessages { get; set; } = null!;
            public DbSet<OutboxMessageEntityType> OutboxMessageTypes { get; set; } = null!;
            public DbSet<InboxMessageEntity> InboxMessages { get; set; } = null!;

            protected override void OnModelCreating(ModelBuilder modelBuilder)
            {
                base.OnModelCreating(modelBuilder);
                // Tier 2: the fixture database is built in TestLayout.Current, so this context maps the same layout.
                modelBuilder.AddOutboxEntities(TestLayout.Current);
            }

            protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
            {
                // Required for schema parity with OutboxDbContext: suppresses the automatic index on
                // outbox_messages.type_id. Without this a BYO context would generate an extra FK index.
                configurationBuilder.AddOutboxConventions();
            }
        }

        [Fact]
        public async Task NonOutboxDbContext_WithAddOutboxEntities_RoundTripsOutboxMessage()
        {
            // Arrange — wire AddOutboxServices against a context that does NOT derive from OutboxDbContext.
            // Reuse the fixture's container; its schema/tables were created on FirstMicroserviceDbContext.
            // This BYO context maps the same outbox tables/columns via AddOutboxEntities and the same
            // index set via AddOutboxConventions, so it reads and writes those tables compatibly.
            var byoFactory = new TestDbContextFactory<BringYourOwnDbContext>(TestDbContextFactory.ConnectionString);

            var services = new ServiceCollection();
            services.AddSingleton<IDbContextFactory<BringYourOwnDbContext>>(byoFactory);
            services.AddOutboxServices<BringYourOwnDbContext>();
            services.AddSystemTextJsonSerializer(TestDataFactory.OutboxJsonSerializerOptions);
            services.AddSingleton(TimeProvider.System);
            services.Configure<OutboxOptions>(o =>
            {
                o.OutboxProcessorBatchSize = 100;
                o.OutboxProcessorFrequencySeconds = 5;
                o.OutboxProcessorMaxParalleism = 1;
            });
            await using var sp = services.BuildServiceProvider();

            var dbFactory = sp.GetRequiredService<IDbContextFactory<BringYourOwnDbContext>>();

            // Isolate from other tests sharing this container.
            using (var truncate = dbFactory.CreateDbContext())
            {
                await truncate.Database.ExecuteSqlRawAsync(TestLayout.Tables.Truncate);
            }

            var entity = TestDataFactory.CreateRandomTestEntity();
            var evt = TestDataFactory.CreateTestEntityCreatedEvent(entity);

            // Act — write via the EF Core unit of work through the bring-your-own context.
            OutboxMessageEntity written;
            var writeContext = dbFactory.CreateDbContext();
            await using (var unitOfWork = new EFCoreOutboxUnitOfWork<BringYourOwnDbContext>(writeContext,
                await writeContext.Database.BeginTransactionAsync(), TestDataFactory.JsonOutboxSerializer, TimeProvider.System))
            {
                unitOfWork.AddOutboxMessage(evt);
                written = writeContext.OutboxMessages.Local.Single();
                await unitOfWork.CommitAsync();
            }

            // Act — read back through the scoped store, which runs on its own factory-created context.
            await using (var scope = sp.CreateAsyncScope())
            {
                var store = scope.ServiceProvider.GetRequiredService<IOutboxStore>();
                await using var batch = await store.ReadBatchAsync(10);

                // Assert — the message round-tripped through a context that never touched OutboxDbContext.
                var read = Assert.Single(batch.Messages);
                Assert.Equal(written.Id, read.Id);
                Assert.Equal(written.TypeId, read.TypeId);
                Assert.Equal(written.Content, read.Content.ToArray());

                // Every batch gets its own context and transaction, so a second read runs beside the first and skips its locked row.
                await using (var second = await store.ReadBatchAsync(10)) Assert.Empty(second.Messages);

                Assert.Equal(new OutboxSavedOutcomes(1, 0, 0), await batch.SaveAsync(new[] { read.Id }, default, [TimeSpan.FromMinutes(1)]));
            }

            using var verify = dbFactory.CreateDbContext();
            var row = await verify.OutboxMessages.SingleAsync(m => m.Id == written.Id);
            Assert.NotNull(row.ProcessedOnUtc);
            Assert.Equal(0, row.RetryCount);
        }

        [Fact]
        public void NonOutboxDbContext_Model_MapsThreeOutboxEntitiesToOutboxSchema()
        {
            // A pure model assertion that does not require a container: AddOutboxEntities must map all
            // three entities into the "outbox" schema regardless of the base type.
            var options = new DbContextOptionsBuilder<BringYourOwnDbContext>()
                .UseNpgsql("Host=localhost;Database=model_only;Username=x;Password=x")
                .Options;
            using var context = new BringYourOwnDbContext(options);

            var model = context.Model;
            foreach (var clrType in new[] { typeof(OutboxMessageEntity), typeof(OutboxMessageEntityType), typeof(InboxMessageEntity) })
            {
                var entityType = model.FindEntityType(clrType);
                Assert.NotNull(entityType);
                Assert.Equal("outbox", entityType!.GetSchema());
            }
        }

        /// <summary>
        /// A consumer's own entity (NOT part of the outbox schema) that carries a foreign key. Used to
        /// prove that <see cref="OutboxModelConventions.AddOutboxConventions"/> only suppresses the FK
        /// index on the outbox entity and leaves every other entity's automatic FK index intact.
        /// </summary>
        public sealed class ConsumerParent
        {
            public int Id { get; set; }
        }

        public sealed class ConsumerChild
        {
            public int Id { get; set; }
            public int ParentId { get; set; }
            public ConsumerParent? Parent { get; set; }
        }

        /// <summary>
        /// A bring-your-own DbContext that maps the outbox entities AND a pair of the consumer's own
        /// entities with a foreign key between them. Calls <see cref="OutboxModelConventions.AddOutboxConventions"/>.
        /// </summary>
        public sealed class ByoContextWithOwnForeignKey : DbContext, IOutboxDbContext
        {
            public ByoContextWithOwnForeignKey(DbContextOptions<ByoContextWithOwnForeignKey> options) : base(options) { }

            public DbSet<OutboxMessageEntity> OutboxMessages { get; set; } = null!;
            public DbSet<OutboxMessageEntityType> OutboxMessageTypes { get; set; } = null!;
            public DbSet<InboxMessageEntity> InboxMessages { get; set; } = null!;
            public DbSet<ConsumerParent> Parents { get; set; } = null!;
            public DbSet<ConsumerChild> Children { get; set; } = null!;

            protected override void OnModelCreating(ModelBuilder modelBuilder)
            {
                base.OnModelCreating(modelBuilder);
                modelBuilder.AddOutboxEntities();

                modelBuilder.Entity<ConsumerParent>();
                modelBuilder.Entity<ConsumerChild>()
                    .HasOne(c => c.Parent)
                    .WithMany()
                    .HasForeignKey(c => c.ParentId);
            }

            protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
            {
                configurationBuilder.AddOutboxConventions();
            }
        }

        [Fact]
        public void AddOutboxConventions_DoesNotSuppressForeignKeyIndexesOnConsumerOwnEntities()
        {
            // Regression guard for the model-wide FK-index-suppression flaw: AddOutboxConventions must
            // remove the FK index ONLY for OutboxMessageEntity. A consumer's own entity with a foreign
            // key (ConsumerChild.ParentId) must still receive its automatic FK index, while the outbox
            // entity must still have NO type_id FK index.
            using var context = new ByoContextWithOwnForeignKey(
                new DbContextOptionsBuilder<ByoContextWithOwnForeignKey>()
                    .UseNpgsql("Host=localhost;Database=model_only;Username=x;Password=x").Options);

            var childEntity = context.Model.FindEntityType(typeof(ConsumerChild))!;
            var childIndexes = childEntity.GetIndexes()
                .Select(i => string.Join(",", i.Properties.Select(p => p.GetColumnName())))
                .ToList();

            // The consumer's own FK column keeps its automatic index — proving the suppression is scoped.
            Assert.Contains(childEntity.GetForeignKeys().Single().Properties.Single().GetColumnName(), childIndexes);

            // And the outbox entity is still NOT FK-indexed on type_id.
            var outboxIndexes = DescribeOutboxMessageIndexes(context);
            Assert.DoesNotContain("type_id", string.Join(";", outboxIndexes));
        }

        [Fact]
        public void NonOutboxDbContext_Model_ProducesSameOutboxMessageIndexesAsOutboxDbContext()
        {
            // Schema-parity guard: a BYO context (AddOutboxEntities + AddOutboxConventions) must produce
            // the exact same index set on outbox_messages as the library's own OutboxDbContext. In
            // particular it must NOT carry an extra automatic index on the type_id foreign key, which
            // would otherwise diverge a consumer's generated migration from the library schema.
            const string connectionString = "Host=localhost;Database=model_only;Username=x;Password=x";

            using var byoContext = new BringYourOwnDbContext(
                new DbContextOptionsBuilder<BringYourOwnDbContext>().UseNpgsql(connectionString).Options);
            using DbContext outboxContext = TestLayout.Current == OutboxStorageLayout.Split
                ? new OutboxSplitDbContext(new DbContextOptionsBuilder<OutboxSplitDbContext>().UseNpgsql(connectionString).Options)
                : new OutboxDbContext(new DbContextOptionsBuilder<OutboxDbContext>().UseNpgsql(connectionString).Options);

            var byoIndexes = DescribeOutboxMessageIndexes(byoContext);
            var outboxIndexes = DescribeOutboxMessageIndexes(outboxContext);

            Assert.Equal(outboxIndexes, byoIndexes);

            // Be explicit that neither model indexes the FK column on its own.
            Assert.DoesNotContain("type_id", string.Join(";", byoIndexes));
        }

        /// <summary>The README's main route: a business context derived from <see cref="OutboxDbContext"/> with its own FK.</summary>
        public sealed class DerivedContextWithOwnForeignKey : OutboxDbContext
        {
            public DerivedContextWithOwnForeignKey(DbContextOptions<DerivedContextWithOwnForeignKey> options) : base(options) { }

            public DbSet<ConsumerParent> Parents { get; set; } = null!;
            public DbSet<ConsumerChild> Children { get; set; } = null!;

            protected override void OnModelCreating(ModelBuilder modelBuilder)
            {
                base.OnModelCreating(modelBuilder);
                modelBuilder.Entity<ConsumerChild>().HasOne(c => c.Parent).WithMany().HasForeignKey(c => c.ParentId);
            }
        }

        [Fact]
        public void DerivedOutboxDbContext_KeepsForeignKeyIndexesOfItsOwnEntities()
        {
            using var context = new DerivedContextWithOwnForeignKey(
                new DbContextOptionsBuilder<DerivedContextWithOwnForeignKey>()
                    .UseNpgsql("Host=localhost;Database=model_only;Username=x;Password=x").Options);

            var child = context.Model.FindEntityType(typeof(ConsumerChild))!;
            Assert.Contains(child.GetIndexes(), i => i.Properties.Single().Name == nameof(ConsumerChild.ParentId));
            Assert.DoesNotContain("type_id", string.Join(";", DescribeOutboxMessageIndexes(context)));
        }

        /// <summary>Overrides OnModelCreating without the base call, so EF maps the outbox entity by convention.</summary>
        public sealed class DerivedContextWithoutBaseCall : OutboxDbContext
        {
            public DerivedContextWithoutBaseCall(DbContextOptions<DerivedContextWithoutBaseCall> options) : base(options) { }

            protected override void OnModelCreating(ModelBuilder modelBuilder) => modelBuilder.Entity<ConsumerParent>();
        }

        [Fact]
        public async Task DerivedOutboxDbContext_WithoutBaseOnModelCreating_FailsAtStoreResolve()
        {
            var services = new ServiceCollection();
            services.AddDbContextFactory<DerivedContextWithoutBaseCall>(o =>
                o.UseNpgsql("Host=localhost;Database=model_only;Username=x;Password=x"));
            services.AddOutboxServices<DerivedContextWithoutBaseCall>();
            await using var sp = services.BuildServiceProvider();

            var error = Assert.Throws<InvalidOperationException>(() => sp.GetRequiredService<IOutboxStore>());
            Assert.Contains("base.OnModelCreating", error.Message);
        }

        private static List<string> DescribeOutboxMessageIndexes(DbContext context)
        {
            var entityType = context.Model.FindEntityType(typeof(OutboxMessageEntity))!;
            return entityType.GetIndexes()
                .Select(index =>
                    string.Join(",", index.Properties.Select(p => p.GetColumnName()))
                    + "|unique=" + index.IsUnique
                    + "|filter=" + index.GetFilter())
                .OrderBy(static description => description, StringComparer.Ordinal)
                .ToList();
        }

        [Fact]
        public async Task NonOutboxDbContext_WithInterceptor_TransactionalSave_WritesOutboxRow()
        {
            // Exercises the OutboxSaveChangesInterceptor through a context that does NOT derive from
            // OutboxDbContext. Before the interface-based guard fix the interceptor matched only the
            // concrete OutboxDbContext, so a BYO context silently wrote ZERO outbox rows on SaveChanges.
            var interceptor = new OutboxSaveChangesInterceptor(
                TestDataFactory.JsonOutboxSerializer,
                TimeProvider.System);

            BringYourOwnDbContext CreateContextWithInterceptor()
            {
                var options = new DbContextOptionsBuilder<BringYourOwnDbContext>()
                    .UseNpgsql($"{TestDbContextFactory.ConnectionString};Application Name=UnitTest.ByoInterceptor")
                    .AddInterceptors(interceptor)
                    .Options;
                return new BringYourOwnDbContext(options);
            }

            // Isolate from other tests sharing this container.
            using (var truncate = CreateContextWithInterceptor())
            {
                await truncate.Database.ExecuteSqlRawAsync(TestLayout.Tables.Truncate);
            }

            var entity = TestDataFactory.CreateRandomTestEntity();
            var evt = TestDataFactory.CreateTestEntityCreatedEvent(entity);

            // Act — buffer a pending outbox message and trigger a real transactional SaveChanges on the
            // BYO context. The interceptor must materialise it into an outbox_messages row.
            using (var writeContext = CreateContextWithInterceptor())
            {
                OutboxSaveChangesInterceptor.AddPendingMessage(evt);
                await writeContext.SaveChangesAsync();
            }

            // Assert — the interceptor wrote exactly one row through the bring-your-own context.
            using (var assertContext = CreateContextWithInterceptor())
            {
                var count = await assertContext.OutboxMessages.CountAsync();
                Assert.Equal(1, count);
            }
        }
    }
}
