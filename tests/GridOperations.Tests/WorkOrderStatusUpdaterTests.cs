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

    private static WorkOrder CreateAssignedWorkOrder(
        DateTimeOffset? crewStartedAt = null,
        DateTimeOffset? crewStoppedAt = null) => new()
    {
        Id = Guid.NewGuid(),
        HazardType = WorkOrderHazardTypes.DownedWire,
        Description = "Wire down across driveway.",
        Status = "Dispatched",
        AssignedCrew = WorkOrderCrews.Crew3,
        CrewStartedAt = crewStartedAt,
        CrewStoppedAt = crewStoppedAt,
    };

    [Fact]
    public async Task SetSession_Start_StampsCrewStartedAt()
    {
        await using var dbContext = CreateDbContext();
        var workOrder = CreateAssignedWorkOrder();
        dbContext.WorkOrders.Add(workOrder);
        await dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        var before = DateTimeOffset.UtcNow;
        var updater = new WorkOrderStatusUpdater(dbContext, new WorkOrderStatusTransitioner());
        var result = await updater.SetSessionAsync(workOrder, "start", TestContext.Current.CancellationToken);

        Assert.True(result);
        dbContext.ChangeTracker.Clear();

        var reloaded = await dbContext.WorkOrders.FindAsync([workOrder.Id], TestContext.Current.CancellationToken);
        Assert.NotNull(reloaded!.CrewStartedAt);
        Assert.Null(reloaded.CrewStoppedAt);
        Assert.True(reloaded.CrewStartedAt >= before);
    }

    [Fact]
    public async Task SetSession_Stop_StampsCrewStoppedAt()
    {
        await using var dbContext = CreateDbContext();
        var startedAt = DateTimeOffset.UtcNow.AddMinutes(-45);
        var workOrder = CreateAssignedWorkOrder(crewStartedAt: startedAt);
        dbContext.WorkOrders.Add(workOrder);
        await dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        var updater = new WorkOrderStatusUpdater(dbContext, new WorkOrderStatusTransitioner());
        var result = await updater.SetSessionAsync(workOrder, "stop", TestContext.Current.CancellationToken);

        Assert.True(result);
        dbContext.ChangeTracker.Clear();

        var reloaded = await dbContext.WorkOrders.FindAsync([workOrder.Id], TestContext.Current.CancellationToken);
        Assert.NotNull(reloaded);
        Assert.Equal(startedAt, reloaded.CrewStartedAt);
        Assert.NotNull(reloaded.CrewStoppedAt);
        Assert.True(reloaded.CrewStoppedAt > reloaded.CrewStartedAt);
    }

    [Fact]
    public async Task SetSession_Stop_WithoutStart_StillStampsCrewStoppedAt()
    {
        // A crew that turns up mid-job has no recorded start, but closing the session must
        // still persist - the stop time is the only record of the visit.
        await using var dbContext = CreateDbContext();
        var workOrder = CreateAssignedWorkOrder();
        dbContext.WorkOrders.Add(workOrder);
        await dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        var stoppedAt = DateTimeOffset.UtcNow;
        var updater = new WorkOrderStatusUpdater(dbContext, new WorkOrderStatusTransitioner());
        var result = await updater.SetSessionAsync(workOrder, "stop", TestContext.Current.CancellationToken);

        Assert.True(result);
        dbContext.ChangeTracker.Clear();

        var reloaded = await dbContext.WorkOrders.FindAsync([workOrder.Id], TestContext.Current.CancellationToken);
        Assert.NotNull(reloaded);
        Assert.Null(reloaded.CrewStartedAt);
        Assert.NotNull(reloaded.CrewStoppedAt);
        Assert.True(reloaded.CrewStoppedAt >= stoppedAt);
    }

    [Fact]
    public async Task SetSession_Start_AlreadyStarted_DoesNotOverwriteOriginalStart()
    {
        await using var dbContext = CreateDbContext();
        var originalStart = DateTimeOffset.UtcNow.AddHours(-2);
        var workOrder = CreateAssignedWorkOrder(crewStartedAt: originalStart);
        dbContext.WorkOrders.Add(workOrder);
        await dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        var updater = new WorkOrderStatusUpdater(dbContext, new WorkOrderStatusTransitioner());
        var result = await updater.SetSessionAsync(workOrder, "start", TestContext.Current.CancellationToken);

        Assert.True(result);
        dbContext.ChangeTracker.Clear();

        // Assert against the reloaded row, not the in-memory object that was just touched.
        var reloaded = await dbContext.WorkOrders.FindAsync([workOrder.Id], TestContext.Current.CancellationToken);
        Assert.Equal(originalStart, reloaded!.CrewStartedAt);
    }

    [Fact]
    public async Task SetSession_UnknownAction_ReturnsFalseAndChangesNothing()
    {
        await using var dbContext = CreateDbContext();
        var workOrder = CreateAssignedWorkOrder();
        workOrder.UpdatedAt = DateTimeOffset.UtcNow.AddMinutes(-10);
        dbContext.WorkOrders.Add(workOrder);
        await dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        var staleStamp = workOrder.UpdatedAt;
        var updater = new WorkOrderStatusUpdater(dbContext, new WorkOrderStatusTransitioner());
        var result = await updater.SetSessionAsync(workOrder, "pause", TestContext.Current.CancellationToken);

        Assert.False(result);
        dbContext.ChangeTracker.Clear();

        var reloaded = await dbContext.WorkOrders.FindAsync([workOrder.Id], TestContext.Current.CancellationToken);
        Assert.Null(reloaded!.CrewStartedAt);
        Assert.Null(reloaded.CrewStoppedAt);
        Assert.Equal(staleStamp, reloaded.UpdatedAt);
    }

    [Fact]
    public async Task SetSession_Start_AcceptsMixedCaseAction()
    {
        // The console sends "start"/"stop" in lower case, but the gateway's own IsValidAction
        // is case-insensitive; the service it forwards to has to agree, or a "Start" body would
        // 400 at GridOperations after passing the gateway.
        await using var dbContext = CreateDbContext();
        var workOrder = CreateAssignedWorkOrder();
        dbContext.WorkOrders.Add(workOrder);
        await dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        var updater = new WorkOrderStatusUpdater(dbContext, new WorkOrderStatusTransitioner());
        var result = await updater.SetSessionAsync(workOrder, "Start", TestContext.Current.CancellationToken);

        Assert.True(result);
        dbContext.ChangeTracker.Clear();

        var reloaded = await dbContext.WorkOrders.FindAsync([workOrder.Id], TestContext.Current.CancellationToken);
        Assert.NotNull(reloaded!.CrewStartedAt);
    }
}
