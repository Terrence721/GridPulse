using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace GridPulse.GridOperations.Tests;

public sealed class WorkOrderSeederTests
{
    private static GridOperationsDbContext CreateDbContext()
    {
        var options = new DbContextOptionsBuilder<GridOperationsDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;

        return new GridOperationsDbContext(options);
    }

    private static WorkOrderSeedOptions CreateSeedOptions() => new()
    {
        Enabled = true,
        HazardType = WorkOrderHazardTypes.VegetationContact,
        StreetName = "Elm St",
        StreetNumber = 100,
        Description = "Vegetation contact: a branch is brushing a live conductor."
    };

    [Fact]
    public async Task SeedAsync_WhenNotEnabled_PersistsNothing()
    {
        await using var dbContext = CreateDbContext();
        var seeder = new WorkOrderSeeder(dbContext, Options.Create(new WorkOrderSeedOptions()));

        await seeder.SeedAsync(TestContext.Current.CancellationToken);

        Assert.Equal(0, dbContext.WorkOrders.Count());
    }

    [Fact]
    public async Task SeedAsync_WithAMissingConfiguredField_PersistsNothing()
    {
        await using var dbContext = CreateDbContext();
        var options = CreateSeedOptions();
        options.HazardType = null;

        var seeder = new WorkOrderSeeder(dbContext, Options.Create(options));

        await seeder.SeedAsync(TestContext.Current.CancellationToken);

        Assert.Equal(0, dbContext.WorkOrders.Count());
    }

    [Fact]
    public async Task SeedAsync_Enabled_CreatesOneGeocodableWorkOrder()
    {
        await using var dbContext = CreateDbContext();
        var seeder = new WorkOrderSeeder(dbContext, Options.Create(CreateSeedOptions()));
        var startedAt = DateTimeOffset.UtcNow;

        await seeder.SeedAsync(TestContext.Current.CancellationToken);

        var workOrder = Assert.Single(dbContext.WorkOrders);
        Assert.Equal(WorkOrderHazardTypes.VegetationContact, workOrder.HazardType);
        // The console geocodes from StreetNumber + StreetName, and the meter id follows
        // CityBlockMeterIdFactory's "MTR-{number}-{street}" shape, so a seeded meter is
        // the address that resolves on the map.
        Assert.Equal("MTR-100-Elm St", workOrder.MeterId);
        Assert.Equal("Elm St", workOrder.StreetName);
        Assert.Equal(100, workOrder.StreetNumber);
        Assert.Equal("Vegetation contact: a branch is brushing a live conductor.", workOrder.Description);
        Assert.Equal("Reported", workOrder.Status);
        // A field report, not the Kafka anomaly path's SuspectedOutage draft: the
        // correlation processor's filter (SuspectedOutage and no outage) never sees it.
        Assert.Null(workOrder.OutageId);
        Assert.True(workOrder.CreatedAt >= startedAt);
        Assert.True(workOrder.UpdatedAt >= startedAt);
    }

    [Fact]
    public async Task SeedAsync_WithARosterCrew_AssignsIt()
    {
        await using var dbContext = CreateDbContext();
        var options = CreateSeedOptions();
        options.AssignedCrew = WorkOrderCrews.Crew3;

        var seeder = new WorkOrderSeeder(dbContext, Options.Create(options));

        await seeder.SeedAsync(TestContext.Current.CancellationToken);

        var workOrder = Assert.Single(dbContext.WorkOrders);
        Assert.Equal(WorkOrderCrews.Crew3, workOrder.AssignedCrew);
    }

    [Fact]
    public async Task SeedAsync_WithAnUnknownCrew_LeavesItUnassigned()
    {
        await using var dbContext = CreateDbContext();
        var options = CreateSeedOptions();
        options.AssignedCrew = "Crew A";

        var seeder = new WorkOrderSeeder(dbContext, Options.Create(options));

        await seeder.SeedAsync(TestContext.Current.CancellationToken);

        var workOrder = Assert.Single(dbContext.WorkOrders);
        Assert.Null(workOrder.AssignedCrew);
    }

    [Fact]
    public async Task SeedAsync_CalledTwice_DoesNotDuplicate()
    {
        await using var dbContext = CreateDbContext();
        var seeder = new WorkOrderSeeder(dbContext, Options.Create(CreateSeedOptions()));

        await seeder.SeedAsync(TestContext.Current.CancellationToken);
        await seeder.SeedAsync(TestContext.Current.CancellationToken);

        Assert.Equal(1, dbContext.WorkOrders.Count());
    }

    [Fact]
    public async Task SeedAsync_WithAnExistingMatchingWorkOrder_LeavesItUntouched()
    {
        // The live database can hold the row from an earlier run under a persisted volume;
        // the seeder's only job is to guarantee one exists, never to rewrite it.
        await using var dbContext = CreateDbContext();
        var preExisting = new WorkOrder
        {
            Id = Guid.NewGuid(),
            HazardType = WorkOrderHazardTypes.DownedWire,
            Description = "Vegetation contact: a branch is brushing a live conductor.",
            Status = "Resolved",
            CreatedAt = DateTimeOffset.UtcNow.AddDays(-1),
            UpdatedAt = DateTimeOffset.UtcNow.AddDays(-1)
        };
        dbContext.WorkOrders.Add(preExisting);
        await dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        var seeder = new WorkOrderSeeder(dbContext, Options.Create(CreateSeedOptions()));
        await seeder.SeedAsync(TestContext.Current.CancellationToken);

        var workOrder = Assert.Single(dbContext.WorkOrders);
        Assert.Equal(preExisting.Id, workOrder.Id);
        Assert.Equal("Resolved", workOrder.Status);
    }

    [Fact]
    public async Task SeedAsync_WithACancelledToken_ThrowsAndPersistsNothing()
    {
        await using var dbContext = CreateDbContext();
        var seeder = new WorkOrderSeeder(dbContext, Options.Create(CreateSeedOptions()));

        using var cancellationTokenSource = new CancellationTokenSource();
        cancellationTokenSource.Cancel();

        await Assert.ThrowsAsync<OperationCanceledException>(
            () => seeder.SeedAsync(cancellationTokenSource.Token));

        // The first AnyAsync query honors the token before any seeding happens.
        Assert.Equal(0, dbContext.WorkOrders.Count());
    }
}
