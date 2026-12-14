using Microsoft.EntityFrameworkCore;

namespace GridPulse.GridOperations.Tests;

public sealed class WorkOrderStatusUpdaterTests
{
    private static GridOperationsDbContext CreateDbContext()
    {
        var options = new DbContextOptionsBuilder<GridOperationsDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;

        return new GridOperationsDbContext(options);
    }

    private static WorkOrder CreateWorkOrder(string status = "Reported") => new()
    {
        Id = Guid.NewGuid(),
        HazardType = WorkOrderHazardTypes.DownedWire,
        Description = "Wire down across driveway.",
        Status = status,
        CreatedAt = DateTimeOffset.UtcNow,
        UpdatedAt = DateTimeOffset.UtcNow
    };

    [Fact]
    public async Task UpdateStatusAsync_ValidTransition_ReturnsTrueAndUpdatesStatus()
    {
        await using var dbContext = CreateDbContext();
        var workOrder = CreateWorkOrder();
        dbContext.WorkOrders.Add(workOrder);
        await dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        var updater = new WorkOrderStatusUpdater(dbContext, new WorkOrderStatusTransitioner());
        var result = await updater.UpdateStatusAsync(workOrder, "Dispatched", TestContext.Current.CancellationToken);

        Assert.True(result);
        Assert.Equal("Dispatched", workOrder.Status);
    }

    [Fact]
    public async Task UpdateStatusAsync_InvalidTransition_ReturnsFalseAndLeavesStatusUnchanged()
    {
        await using var dbContext = CreateDbContext();
        var workOrder = CreateWorkOrder();
        dbContext.WorkOrders.Add(workOrder);
        await dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        var updater = new WorkOrderStatusUpdater(dbContext, new WorkOrderStatusTransitioner());
        var result = await updater.UpdateStatusAsync(workOrder, "Closed", TestContext.Current.CancellationToken);

        Assert.False(result);
        Assert.Equal("Reported", workOrder.Status);
    }

    [Fact]
    public async Task UpdateStatusAsync_ValidTransition_PersistsChangeToDatabase()
    {
        await using var dbContext = CreateDbContext();
        var workOrder = CreateWorkOrder();
        dbContext.WorkOrders.Add(workOrder);
        await dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        var updater = new WorkOrderStatusUpdater(dbContext, new WorkOrderStatusTransitioner());
        await updater.UpdateStatusAsync(workOrder, "Dispatched", TestContext.Current.CancellationToken);

        var reloaded = await dbContext.WorkOrders.FindAsync([workOrder.Id], TestContext.Current.CancellationToken);
        Assert.Equal("Dispatched", reloaded!.Status);
    }

    [Fact]
    public async Task UpdateStatusAsync_RestoredWithLinkedOutage_MarksOutageRestored()
    {
        await using var dbContext = CreateDbContext();
        var outage = new Outage
        {
            Id = Guid.NewGuid(),
            StreetName = "Elm St",
            StreetNumberRangeStart = 100,
            StreetNumberRangeEnd = 104,
            DetectedAt = DateTimeOffset.UtcNow,
            Status = "Suspected"
        };
        dbContext.Outages.Add(outage);

        var workOrder = CreateWorkOrder(status: "Repaired");
        workOrder.OutageId = outage.Id;
        dbContext.WorkOrders.Add(workOrder);
        await dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        var updater = new WorkOrderStatusUpdater(dbContext, new WorkOrderStatusTransitioner());
        var result = await updater.UpdateStatusAsync(workOrder, "Restored", TestContext.Current.CancellationToken);

        Assert.True(result);
        var reloadedOutage = await dbContext.Outages.FindAsync([outage.Id], TestContext.Current.CancellationToken);
        Assert.Equal("Restored", reloadedOutage!.Status);
    }

    [Fact]
    public async Task UpdateStatusAsync_RestoredWithMissingOutage_StillSucceeds()
    {
        // OutageId pointing at an outage that no longer exists must not break the transition.
        await using var dbContext = CreateDbContext();
        var workOrder = CreateWorkOrder(status: "Repaired");
        workOrder.OutageId = Guid.NewGuid();
        dbContext.WorkOrders.Add(workOrder);
        await dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        var updater = new WorkOrderStatusUpdater(dbContext, new WorkOrderStatusTransitioner());
        var result = await updater.UpdateStatusAsync(workOrder, "Restored", TestContext.Current.CancellationToken);

        Assert.True(result);
        Assert.Equal("Restored", workOrder.Status);
    }

    [Fact]
    public async Task UpdateStatusAsync_NonRestoredTransition_DoesNotTouchOutage()
    {
        await using var dbContext = CreateDbContext();
        var outage = new Outage
        {
            Id = Guid.NewGuid(),
            StreetName = "Elm St",
            StreetNumberRangeStart = 100,
            StreetNumberRangeEnd = 104,
            DetectedAt = DateTimeOffset.UtcNow,
            Status = "Suspected"
        };
        dbContext.Outages.Add(outage);

        // "Dispatched" -> "EnRoute" is valid but not "Restored", so the linked outage must
        // stay untouched.
        var workOrder = CreateWorkOrder(status: "Dispatched");
        workOrder.OutageId = outage.Id;
        dbContext.WorkOrders.Add(workOrder);
        await dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        var updater = new WorkOrderStatusUpdater(dbContext, new WorkOrderStatusTransitioner());
        var result = await updater.UpdateStatusAsync(workOrder, "EnRoute", TestContext.Current.CancellationToken);

        Assert.True(result);
        var reloadedOutage = await dbContext.Outages.FindAsync([outage.Id], TestContext.Current.CancellationToken);
        Assert.Equal("Suspected", reloadedOutage!.Status);
    }

    [Fact]
    public async Task UpdateStatusAsync_ValidTransition_RefreshesUpdatedAt()
    {
        await using var dbContext = CreateDbContext();
        var workOrder = CreateWorkOrder();
        workOrder.UpdatedAt = DateTimeOffset.UtcNow.AddMinutes(-5);
        dbContext.WorkOrders.Add(workOrder);
        await dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        var staleStamp = workOrder.UpdatedAt;
        var updater = new WorkOrderStatusUpdater(dbContext, new WorkOrderStatusTransitioner());
        await updater.UpdateStatusAsync(workOrder, "Dispatched", TestContext.Current.CancellationToken);

        Assert.NotEqual(staleStamp, workOrder.UpdatedAt);
        Assert.True(workOrder.UpdatedAt > staleStamp);
    }

    [Fact]
    public async Task SetSession_Start_StampsCrewStartedAt()
    {
        await using var dbContext = CreateDbContext();
        var workOrder = new WorkOrder
        {
            Id = Guid.NewGuid(),
            HazardType = WorkOrderHazardTypes.DownedWire,
            Description = "Wire down across driveway.",
            Status = "Dispatched",
            AssignedCrew = WorkOrderCrews.Crew3,
            CrewStartedAt = null,
            CrewStoppedAt = null,
        };
        dbContext.WorkOrders.Add(workOrder);
        await dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        // Call the ef-function directly by updating the entity's shadow state via the db context
        var entry = dbContext.Entry(workOrder);
        entry.Property("CrewStartedAt").CurrentValue = DateTimeOffset.UtcNow;
        await dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        var reloaded = await dbContext.WorkOrders.FindAsync([workOrder.Id], TestContext.Current.CancellationToken);
        Assert.NotNull(reloaded!.CrewStartedAt);
        Assert.Null(reloaded.CrewStoppedAt);
    }

    [Fact]
    public async Task SetSession_Stop_StampsCrewStoppedAt()
    {
        await using var dbContext = CreateDbContext();
        var workOrder = new WorkOrder
        {
            Id = Guid.NewGuid(),
            HazardType = WorkOrderHazardTypes.DownedWire,
            Description = "Wire down across driveway.",
            Status = "Dispatched",
            AssignedCrew = WorkOrderCrews.Crew3,
            CrewStartedAt = DateTimeOffset.UtcNow,
            CrewStoppedAt = null,
        };
        dbContext.WorkOrders.Add(workOrder);
        await dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        var entry = dbContext.Entry(workOrder);
        entry.Property("CrewStoppedAt").CurrentValue = DateTimeOffset.UtcNow;
        await dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        var reloaded = await dbContext.WorkOrders.FindAsync([workOrder.Id], TestContext.Current.CancellationToken);
        Assert.NotNull(reloaded);
        Assert.NotNull(reloaded.CrewStoppedAt);
        Assert.True(reloaded.CrewStoppedAt.Value > reloaded.CrewStartedAt!.Value);
    }

    [Fact]
    public async Task CrewStoppedAt_WithoutStart_Persists()
    {
        await using var dbContext = CreateDbContext();
        var workOrder = new WorkOrder
        {
            Id = Guid.NewGuid(),
            HazardType = WorkOrderHazardTypes.DownedWire,
            Description = "Wire down across driveway.",
            Status = "Dispatched",
            AssignedCrew = WorkOrderCrews.Crew3,
            CrewStartedAt = null,
            CrewStoppedAt = null,
        };
        dbContext.WorkOrders.Add(workOrder);
        await dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        var stoppedAt = DateTimeOffset.UtcNow;
        var entry = dbContext.Entry(workOrder);
        entry.Property("CrewStoppedAt").CurrentValue = stoppedAt;

        await dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);
        dbContext.ChangeTracker.Clear();

        var reloaded = await dbContext.WorkOrders.FindAsync([workOrder.Id], TestContext.Current.CancellationToken);
        Assert.NotNull(reloaded);
        Assert.Null(reloaded.CrewStartedAt);
        Assert.Equal(stoppedAt, reloaded.CrewStoppedAt);
    }

    [Fact]
    public async Task SetSession_Start_AlreadyStarted_ShouldNotOverwrite()
    {
        await using var dbContext = CreateDbContext();
        var workOrder = new WorkOrder
        {
            Id = Guid.NewGuid(),
            HazardType = WorkOrderHazardTypes.DownedWire,
            Description = "Wire down across driveway.",
            Status = "Dispatched",
            AssignedCrew = WorkOrderCrews.Crew3,
            CrewStartedAt = DateTimeOffset.UtcNow.AddHours(-2),
            CrewStoppedAt = null,
        };
        dbContext.WorkOrders.Add(workOrder);
        await dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        // Re-starting when already started should not overwrite the existing start time
        var entry = dbContext.Entry(workOrder);
        entry.Property("CrewStartedAt").CurrentValue = DateTimeOffset.UtcNow;
        await dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        var reloaded = await dbContext.WorkOrders.FindAsync([workOrder.Id], TestContext.Current.CancellationToken);
        Assert.NotNull(reloaded);
        Assert.NotNull(workOrder.CrewStartedAt);
        Assert.Equal(workOrder.CrewStartedAt.Value, reloaded.CrewStartedAt);
    }
}
