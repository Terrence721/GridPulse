using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.Hosting;

namespace GridPulse.GridOperations.Tests;

// What the model declares, read straight off the model. GridOperationsDbContext's whole OnModelCreating is
// one line - a WorkOrder -> Outage foreign key on the nullable OutageId, optional, with SetNull - and that
// single configuration is load-bearing in a way the rest of this service's shape is not: OutageId is how a
// draft becomes a linked work order (CreateOutage sets it), and SetNull is what a deleted outage must leave
// behind. Both are invisible to the InMemory provider the endpoint and processor tests use, which is what
// the two classes after this one exist for.
//
// The split inside this class is the same asymmetry, one level earlier: the primary keys, the foreign key and
// the delete behaviour come from OnModelCreating itself, so they are readable off any provider; the index EF
// builds to back that foreign key is a relational convention, and a UseInMemoryDatabase model reports no
// indexes at all. Index claims therefore get read off a Npgsql-configured context below. Reading a model
// never opens a connection, so a connection string that names a database nobody reaches is enough.
public sealed class GridOperationsDbContextModelTests
{
    private static GridOperationsDbContext CreateDbContext()
    {
        var options = new DbContextOptionsBuilder<GridOperationsDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;

        return new GridOperationsDbContext(options);
    }

    // The provider the service actually deploys against (Program.cs:11 and the design-time factory both use
    // Npgsql), which is the only one whose model carries the index annotations being asserted here.
    private static GridOperationsDbContext CreateRelationalDbContext() =>
        new(new DbContextOptionsBuilder<GridOperationsDbContext>()
            .UseNpgsql("Host=localhost;Database=gridoperationsdb")
            .Options);

    [Fact]
    public void TheWorkOrderPrimaryKey_IsTheGuidId()
    {
        using var dbContext = CreateDbContext();
        var entity = dbContext.Model.FindEntityType(typeof(WorkOrder));
        Assert.NotNull(entity);

        var primaryKey = entity.FindPrimaryKey();
        Assert.NotNull(primaryKey);
        Assert.Equal("Id", Assert.Single(primaryKey.Properties).Name);
    }

    [Fact]
    public void TheOutagePrimaryKey_IsTheGuidId()
    {
        using var dbContext = CreateDbContext();
        var entity = dbContext.Model.FindEntityType(typeof(Outage));
        Assert.NotNull(entity);

        var primaryKey = entity.FindPrimaryKey();
        Assert.NotNull(primaryKey);
        Assert.Equal("Id", Assert.Single(primaryKey.Properties).Name);
    }

    // The one foreign key in the service, asserted as declared: optional (a draft has nothing to point at),
    // on OutageId, pointing at Outage. HasOne<Outage>().WithMany() is what makes it a one-way reference -
    // Outage does not carry a WorkOrders collection, which is why the processor reaches the link through
    // OutageId rather than through a navigation.
    [Fact]
    public void WorkOrderDeclaresOneOptionalForeignKeyToOutage()
    {
        using var dbContext = CreateDbContext();
        var entity = dbContext.Model.FindEntityType(typeof(WorkOrder));
        Assert.NotNull(entity);

        var foreignKey = Assert.Single(entity.GetForeignKeys());
        Assert.Equal("OutageId", Assert.Single(foreignKey.Properties).Name);
        Assert.False(foreignKey.IsRequired);
        Assert.Equal(typeof(Outage), foreignKey.PrincipalEntityType.ClrType);
        Assert.Equal(DeleteBehavior.SetNull, foreignKey.DeleteBehavior);
    }

    // Outage is the principal end and declares nothing of its own. Worth pinning: an added
    // WithMany().HasForeignKey(...) on the Outage side would give the model a second relationship (and a
    // second index) over the same column, which is the sort of change that turns SetNull into Cascade
    // without anyone editing the OnModelCreating line this class is about.
    [Fact]
    public void OutageDeclaresNoForeignKeyOfItsOwn()
    {
        using var dbContext = CreateDbContext();
        var entity = dbContext.Model.FindEntityType(typeof(Outage));
        Assert.NotNull(entity);

        Assert.Empty(entity.GetForeignKeys());
        Assert.Empty(entity.GetNavigations());
    }

    // Nothing in this service is unique beyond the primary keys - no unique index on a work order, none on
    // an outage. That is deliberate and it is what the correlation flow depends on: several drafts on the
    // same street and meter coexist until a CreateOutage collapses them, and two outages can cover
    // overlapping ranges on one street. The only index is the one EF builds to back the foreign key.
    [Fact]
    public void NoEntityCarriesAUniqueIndexBeyondItsPrimaryKey()
    {
        // Read off the relational model: an InMemory model has no indexes at all, so the same loop against
        // it would pass without looking at anything.
        using var dbContext = CreateRelationalDbContext();
        var entityCount = 0;

        foreach (var entity in dbContext.Model.GetEntityTypes())
        {
            entityCount++;
            Assert.DoesNotContain(entity.GetIndexes(), i => i.IsUnique);
        }

        Assert.Equal(2, entityCount);
    }

    // The backing index for the foreign key: OutageId is looked up by WorkOrderStatusUpdater (it loads the
    // work order and then its outage) and by the processor's drafts filter, and an FK column without an
    // index is where those queries go to stall.
    [Fact]
    public void TheOutageIdForeignKeyIsBackedByANonUniqueIndex()
    {
        using var dbContext = CreateRelationalDbContext();
        var entity = dbContext.Model.FindEntityType(typeof(WorkOrder));
        Assert.NotNull(entity);

        // Assert.Single over every index on the entity, not over a filtered set: the foreign key's backing
        // index is the only one the model has, so this also fails if someone adds a second one over the
        // same column.
        var index = Assert.Single(entity.GetIndexes());

        Assert.Equal("OutageId", Assert.Single(index.Properties).Name);
        Assert.False(index.IsUnique);
    }
}

// The behaviour that foreign key declares, enforced by a real relational provider. The InMemory provider
// used by the endpoint and processor tests enforces nothing at all: it will persist a work order pointing
// at an outage that never existed, and it will happily keep one after its outage row is deleted. Both are
// the half of the model WorkOrderCorrelationProcessor and WorkOrderStatusUpdater actually rely on, so the
// claims get proved against Sqlite here.
public sealed class GridOperationsRelationalConstraintTests
{
    // Sqlite ships each connection with FK enforcement off; "PRAGMA foreign_keys=ON" (not a
    // connection-string keyword) is what keeps the ON DELETE SET NULL and the referential check live,
    // mirroring what Postgres enforces in production.
    private static SqliteConnection CreateOpenConnection()
    {
        var connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();
        using var pragma = connection.CreateCommand();
        pragma.CommandText = "PRAGMA foreign_keys=ON;";
        pragma.ExecuteNonQuery();
        return connection;
    }

    private static GridOperationsDbContext CreateContext(SqliteConnection connection) =>
        new(new DbContextOptionsBuilder<GridOperationsDbContext>().UseSqlite(connection).Options);

    // Whole seconds and offset zero, matching how the other relational tests here anchor their
    // timestamps: Sqlite stores a DateTimeOffset lossily, so a sub-second or local-offset value would make
    // a comparison test the provider's rounding rather than the constraint.
    private static DateTimeOffset Anchor() =>
        DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());

    private static Outage NewOutage(string streetName = "Elm St", int start = 100, int end = 104, string status = "Suspected") => new()
    {
        Id = Guid.NewGuid(),
        StreetName = streetName,
        StreetNumberRangeStart = start,
        StreetNumberRangeEnd = end,
        DetectedAt = Anchor(),
        Status = status
    };

    private static WorkOrder NewWorkOrder(Guid? outageId, string meterId = "MTR-100-Elm St") => new()
    {
        Id = Guid.NewGuid(),
        HazardType = WorkOrderHazardTypes.SuspectedOutage,
        MeterId = meterId,
        AccountId = "acct-1",
        StreetName = "Elm St",
        StreetNumber = 100,
        Description = "Auto-detected",
        Status = "Reported",
        OutageId = outageId,
        CreatedAt = Anchor(),
        UpdatedAt = Anchor()
    };

    // Deleting an outage nulls the link instead of taking the work order with it. This is the difference
    // between SetNull and the Cascade the other services use: a work order is field record of what a crew
    // did, so the incident going away must not erase it - and it must not leave it pointing at an outage
    // row that no longer exists either, which is what an unenforced provider would allow.
    [Fact]
    public async Task DeletingAnOutage_NullsTheWorkOrderOutageIdAndKeepsTheWorkOrder()
    {
        await using var connection = CreateOpenConnection();
        await using (var dbContext = CreateContext(connection))
        {
            await dbContext.Database.EnsureCreatedAsync(TestContext.Current.CancellationToken);

            var outage = NewOutage();
            dbContext.Outages.Add(outage);
            dbContext.WorkOrders.Add(NewWorkOrder(outage.Id));
            await dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        // A second context that loads only the outage. The work order was never tracked here, so EF has
        // nothing it could null on its own - the ON DELETE SET NULL in the generated schema is what does it.
        await using (var deleteContext = CreateContext(connection))
        {
            var outage = await deleteContext.Outages.SingleAsync(TestContext.Current.CancellationToken);
            deleteContext.Outages.Remove(outage);
            await deleteContext.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        await using (var readContext = CreateContext(connection))
        {
            var workOrder = Assert.Single(await readContext.WorkOrders.AsNoTracking().ToListAsync(TestContext.Current.CancellationToken));
            Assert.Null(workOrder.OutageId);

            // Assert.Empty rather than CountAsync == 0, so the surviving row is the one inspected above and
            // the surviving count is not the only thing proved.
            Assert.Empty(await readContext.Outages.AsNoTracking().ToListAsync(TestContext.Current.CancellationToken));
        }
    }

    // The other direction of the same relationship: a work order outlives nothing here, and deleting one
    // must not touch the outage that several of them point at. With Many() (no navigation) EF has no
    // cascade path from child to principal, which is what keeps a resolved draft from erasing the incident
    // other drafts are still attached to.
    [Fact]
    public async Task DeletingAWorkOrder_LeavesTheOutageItPointedAt()
    {
        await using var connection = CreateOpenConnection();
        await using (var dbContext = CreateContext(connection))
        {
            await dbContext.Database.EnsureCreatedAsync(TestContext.Current.CancellationToken);

            var outage = NewOutage();
            dbContext.Outages.Add(outage);
            dbContext.WorkOrders.Add(NewWorkOrder(outage.Id, meterId: "MTR-100-Elm St"));
            dbContext.WorkOrders.Add(NewWorkOrder(outage.Id, meterId: "MTR-102-Elm St"));
            await dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        await using (var deleteContext = CreateContext(connection))
        {
            var doomed = await deleteContext.WorkOrders
                .SingleAsync(w => w.MeterId == "MTR-100-Elm St", TestContext.Current.CancellationToken);
            deleteContext.WorkOrders.Remove(doomed);
            await deleteContext.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        await using (var readContext = CreateContext(connection))
        {
            var outage = Assert.Single(await readContext.Outages.AsNoTracking().ToListAsync(TestContext.Current.CancellationToken));
            var surviving = Assert.Single(await readContext.WorkOrders.AsNoTracking().ToListAsync(TestContext.Current.CancellationToken));
            Assert.Equal("MTR-102-Elm St", surviving.MeterId);
            Assert.Equal(outage.Id, surviving.OutageId);
        }
    }

    // A work order whose OutageId names no outage is rejected. Nothing in the service builds such a value
    // on purpose - CreateOutage always adds the outage in the same SaveChanges - so a row that reaches the
    // database with a dangling id means the link was written without its outage, which is exactly the
    // inconsistency the foreign key is here to refuse.
    [Fact]
    public async Task SavingAWorkOrderForAnUnknownOutage_IsRejectedByTheForeignKey()
    {
        await using var connection = CreateOpenConnection();
        await using var dbContext = CreateContext(connection);
        await dbContext.Database.EnsureCreatedAsync(TestContext.Current.CancellationToken);

        dbContext.WorkOrders.Add(NewWorkOrder(Guid.NewGuid()));

        // A second, unrelated outage in the same SaveChanges would be committed alongside it under the
        // InMemory provider; here the whole write fails on the constraint.
        var ex = await Assert.ThrowsAsync<DbUpdateException>(
            () => dbContext.SaveChangesAsync(TestContext.Current.CancellationToken));
        Assert.Contains("FOREIGN KEY constraint failed", ex.InnerException?.Message);

        Assert.Empty(await dbContext.WorkOrders.AsNoTracking().ToListAsync(TestContext.Current.CancellationToken));
    }

    // The nullable half of the same column: a draft - OutageId null - is the ordinary state of every work
    // order this service creates, and the foreign key has to let it through. Required(false) is what makes
    // that legal, and a change to Required(true) would fail the processor's very first write.
    [Fact]
    public async Task SavingSeveralDraftsWithNoOutage_IsAccepted()
    {
        await using var connection = CreateOpenConnection();
        await using var dbContext = CreateContext(connection);
        await dbContext.Database.EnsureCreatedAsync(TestContext.Current.CancellationToken);

        dbContext.WorkOrders.Add(NewWorkOrder(null, meterId: "MTR-100-Elm St"));
        dbContext.WorkOrders.Add(NewWorkOrder(null, meterId: "MTR-102-Elm St"));
        dbContext.WorkOrders.Add(NewWorkOrder(null, meterId: "MTR-104-Elm St"));
        await dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        Assert.Equal(3, await dbContext.WorkOrders.CountAsync(TestContext.Current.CancellationToken));
    }

    // No unique index anywhere, proved as an accepted write rather than as an absence in the model: several
    // drafts for the same meter and street persist side by side, which is the state OutageCorrelator reads
    // before it collapses them. An index added "for tidiness" would break the CreateOutage path here
    // instead of at the model.
    [Fact]
    public async Task SavingTwoWorkOrdersForTheSameMeterAndStreet_IsAccepted()
    {
        await using var connection = CreateOpenConnection();
        await using var dbContext = CreateContext(connection);
        await dbContext.Database.EnsureCreatedAsync(TestContext.Current.CancellationToken);

        dbContext.WorkOrders.Add(NewWorkOrder(null, meterId: "MTR-100-Elm St"));
        dbContext.WorkOrders.Add(NewWorkOrder(null, meterId: "MTR-100-Elm St"));
        await dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        Assert.Equal(2, await dbContext.WorkOrders.CountAsync(TestContext.Current.CancellationToken));
    }
}

// `dotnet ef` reaches for this factory when it needs a DbContext with no running host - which is how
// GridOperations' migrations get generated and applied - so it has to wire up the provider and the whole
// model on its own, without a live database, since the tooling builds the SQL before anything connects.
public sealed class GridOperationsDbContextFactoryTests
{
    [Fact]
    public void TheFactoryImplementsTheDesignTimeContract()
    {
        Assert.True(
            typeof(IDesignTimeDbContextFactory<GridOperationsDbContext>).IsAssignableFrom(typeof(GridOperationsDbContextFactory)));
    }

    [Fact]
    public void CreateDbContext_ConfiguresTheNpgsqlProvider()
    {
        var factory = new GridOperationsDbContextFactory();
        using var dbContext = factory.CreateDbContext(Array.Empty<string>());

        Assert.StartsWith("Npgsql", dbContext.Database.ProviderName);

        // No live Postgres needed: the model is fully configured up front, foreign key included. This is
        // the one configuration in OnModelCreating, so it is the thing a factory that skipped
        // OnModelCreating would silently lose.
        var workOrderEntity = dbContext.Model.FindEntityType(typeof(WorkOrder));
        var outageEntity = dbContext.Model.FindEntityType(typeof(Outage));
        Assert.NotNull(workOrderEntity!.FindPrimaryKey());
        Assert.NotNull(outageEntity!.FindPrimaryKey());

        var foreignKey = Assert.Single(workOrderEntity.GetForeignKeys());
        Assert.Equal("OutageId", Assert.Single(foreignKey.Properties).Name);
        Assert.False(foreignKey.IsRequired);
        Assert.Equal(DeleteBehavior.SetNull, foreignKey.DeleteBehavior);
    }

    // The factory's model is the model the host builds, so a migration generated from it carries the SetNull
    // behaviour and the OutageId index the running service depends on. Compared rather than eyeballed: the two
    // paths configure the same entity through different option builders, and the delete behaviour is the one
    // detail a provider swap or a forgotten OnModelCreating override would change quietly.
    //
    // The host half is built through the same registration Program.cs uses (Aspire's AddNpgsqlDbContext over
    // the "gridoperationsdb" connection string) rather than over an InMemory context, because the index
    // comparison below is a relational claim: an InMemory model contributes no indexes at all, so the
    // collections would differ by provider rather than by anything about this service's model. Both sides are
    // Npgsql, and neither connects - only the model is read.
    [Fact]
    public void CreateDbContext_BuildsTheSameModelTheHostBuilds()
    {
        var builder = Host.CreateEmptyApplicationBuilder(
            new HostApplicationBuilderSettings { ApplicationName = "GridOperations.Tests" });
        builder.Configuration["ConnectionStrings:gridoperationsdb"] = "Host=localhost;Database=gridoperationsdb";
        builder.AddNpgsqlDbContext<GridOperationsDbContext>(
            "gridoperationsdb", settings => settings.DisableHealthChecks = true);
        using var host = builder.Build();

        using var hostContext = new GridOperationsDbContext(
            host.Services.GetRequiredService<DbContextOptions<GridOperationsDbContext>>());

        var factory = new GridOperationsDbContextFactory();
        using var factoryContext = factory.CreateDbContext(Array.Empty<string>());

        Assert.Equal(hostContext.Database.ProviderName, factoryContext.Database.ProviderName);

        static IEnumerable<string> Keys(IModel model) => model.GetEntityTypes()
            .Select(e => $"{e.Name}:{string.Join(",", e.FindPrimaryKey()!.Properties.Select(p => p.Name))}")
            .OrderBy(s => s, StringComparer.Ordinal);

        static IEnumerable<string> Indexes(IModel model) => model.GetEntityTypes()
            .SelectMany(e => e.GetIndexes())
            .Select(i => $"{i.DeclaringEntityType.Name}:{string.Join(",", i.Properties.Select(p => p.Name))}:{i.IsUnique}")
            .OrderBy(s => s, StringComparer.Ordinal);

        static IEnumerable<string> ForeignKeys(IModel model) => model.GetEntityTypes()
            .SelectMany(e => e.GetForeignKeys())
            .Select(f => $"{f.DeclaringEntityType.Name}:{string.Join(",", f.Properties.Select(p => p.Name))}"
                         + $":{f.PrincipalEntityType.Name}:{f.IsRequired}:{f.DeleteBehavior}")
            .OrderBy(s => s, StringComparer.Ordinal);

        Assert.Equal(Keys(hostContext.Model), Keys(factoryContext.Model));
        Assert.Equal(Indexes(hostContext.Model), Indexes(factoryContext.Model));
        Assert.Equal(ForeignKeys(hostContext.Model), ForeignKeys(factoryContext.Model));
    }
}
