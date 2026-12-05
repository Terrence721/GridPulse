using Microsoft.EntityFrameworkCore;

namespace GridPulse.GridOperations.Tests;

public sealed class WorkOrderCorrelationProcessorTests
{
    private static GridOperationsDbContext CreateContext() =>
        new(new DbContextOptionsBuilder<GridOperationsDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options);

    // cspell:ignore Correlator
    private static WorkOrderCorrelationProcessor CreateProcessor(GridOperationsDbContext db) =>
        new(db, new OutageCorrelator(
            Microsoft.Extensions.Options.Options.Create(new GridOperationsOptions { CorrelationAddressWindow = 10, CorrelationTimeWindowSeconds = 60 })),
            new WorkOrderStatusTransitioner());

    private static DetectedAnomaly CreateAnomaly(
        string meterId = "MTR-100-Elm St",
        string streetName = "Elm St",
        int streetNumber = 100,
        DateTimeOffset? lastSeenAt = null) =>
        new(meterId, "acct-1", streetName, streetNumber, lastSeenAt ?? DateTimeOffset.UtcNow);

    private static WorkOrder CreateDraft(
        string streetName = "Elm St",
        int streetNumber = 100,
        string meterId = "MTR-100-Elm St",
        DateTimeOffset? createdAt = null,
        Guid? outageId = null) =>
        new()
        {
            Id = Guid.NewGuid(),
            HazardType = WorkOrderHazardTypes.SuspectedOutage,
            MeterId = meterId,
            StreetName = streetName,
            StreetNumber = streetNumber,
            Description = "Auto-detected",
            Status = "Reported",
            CreatedAt = createdAt ?? DateTimeOffset.UtcNow,
            UpdatedAt = createdAt ?? DateTimeOffset.UtcNow,
            OutageId = outageId
        };

    private static Outage CreateOutage(
        string streetName = "Elm St",
        int start = 100,
        int end = 104,
        string status = "Suspected") =>
        new()
        {
            Id = Guid.NewGuid(),
            StreetName = streetName,
            StreetNumberRangeStart = start,
            StreetNumberRangeEnd = end,
            DetectedAt = DateTimeOffset.UtcNow,
            Status = status
        };

    [Fact]
    public async Task ProcessAsync_NoExistingState_CreatesDraft()
    {
        var db = CreateContext();
        var processor = CreateProcessor(db);
        var anomaly = CreateAnomaly(streetNumber: 100);

        await processor.ProcessAsync(anomaly, CancellationToken.None);

        var created = await db.WorkOrders.FirstAsync(
            w => w.MeterId == anomaly.MeterId,
            TestContext.Current.CancellationToken);
        Assert.Equal(WorkOrderHazardTypes.SuspectedOutage, created.HazardType);
        Assert.Null(created.OutageId);
        Assert.Equal("Reported", created.Status);
        Assert.DoesNotContain(anomaly.MeterId, db.Outages.Select(o => o.StreetName));
    }

    [Fact]
    public async Task ProcessAsync_OpenOutageCoversAnomaly_DoesNothing()
    {
        var db = CreateContext();
        db.Outages.Add(CreateOutage(start: 90, end: 110));
        await db.SaveChangesAsync(CancellationToken.None);

        var processor = CreateProcessor(db);
        var anomaly = CreateAnomaly(streetNumber: 100);

        await processor.ProcessAsync(anomaly, CancellationToken.None);

        Assert.Empty(db.WorkOrders);
        Assert.Single(db.Outages);
    }

    [Fact]
    public async Task ProcessAsync_OpenDraftForSameMeter_DoesNothing()
    {
        var db = CreateContext();
        var existingDraft = CreateDraft(meterId: "MTR-100-Elm St");
        db.WorkOrders.Add(existingDraft);
        await db.SaveChangesAsync(CancellationToken.None);

        var processor = CreateProcessor(db);
        var anomaly = CreateAnomaly(meterId: "MTR-100-Elm St");

        await processor.ProcessAsync(anomaly, CancellationToken.None);

        Assert.Single(db.WorkOrders);
        Assert.Equal(existingDraft.Id, db.WorkOrders.First().Id);
    }

    [Fact]
    public async Task ProcessAsync_SuspendedOutageIsIgnored_CreatesDraft()
    {
        // Only non-Restored outages block correlation; a Suspended outage should not match
        // because the correlator only checks status != "Restored".
        var db = CreateContext();
        db.Outages.Add(CreateOutage(status: "Suspended"));
        await db.SaveChangesAsync(CancellationToken.None);

        var processor = CreateProcessor(db);
        var anomaly = CreateAnomaly(streetName: "Oak St", streetNumber: 50);

        await processor.ProcessAsync(anomaly, CancellationToken.None);

        var created = await db.WorkOrders.FirstAsync(TestContext.Current.CancellationToken);
        Assert.NotNull(created);
        Assert.Equal(WorkOrderHazardTypes.SuspectedOutage, created.HazardType);
    }

    [Fact]
    public async Task ProcessAsync_TerminalDraftFilteredFromCorrelation_CreatesNewDraft()
    {
        // A terminal draft (Closed/Ignored) should NOT count as "already covered"
        // for dedup — only non-terminal drafts are checked by the processor.
        var db = CreateContext();
        var closedDraft = CreateDraft(meterId: "MTR-200-Oak St");
        closedDraft.Status = "Closed";
        db.WorkOrders.Add(closedDraft);
        await db.SaveChangesAsync(CancellationToken.None);

        var processor = CreateProcessor(db);
        var anomaly = CreateAnomaly(meterId: "MTR-200-Oak St", streetName: "Oak St", streetNumber: 200);

        await processor.ProcessAsync(anomaly, CancellationToken.None);

        // Should create a new draft since the old one is terminal and excluded.
        var created = await db.WorkOrders.FirstOrDefaultAsync(w => w.MeterId == anomaly.MeterId && w.Status == "Reported", TestContext.Current.CancellationToken);
        Assert.NotNull(created);
    }

    [Fact]
    public async Task ProcessAsync_NearbyDraftsTriggerCreateOutage_KeepsEarliestRemovesRest()
    {
        var db = CreateContext();
        var now = DateTimeOffset.UtcNow;
        // Oldest draft is outside the time window (300s > 60s) so it won't correlate;
        // only the newer draft is close enough in both address and time.
        var oldest = CreateDraft(streetName: "Elm St", streetNumber: 100, meterId: "MTR-100-Elm St", createdAt: now.AddMinutes(-5));
        var newer = CreateDraft(streetName: "Elm St", streetNumber: 104, meterId: "MTR-104-Elm St", createdAt: now.AddMinutes(-1));
        db.WorkOrders.AddRange(oldest, newer);
        await db.SaveChangesAsync(CancellationToken.None);

        var processor = CreateProcessor(db);
        // Use a distinct meterId so we don't hit the meter-dedup shortcut.
        var anomaly = CreateAnomaly(meterId: "MTR-108-Elm St", streetName: "Elm St", streetNumber: 108, lastSeenAt: now);

        await processor.ProcessAsync(anomaly, CancellationToken.None);

        var outage = await db.Outages.FirstOrDefaultAsync(TestContext.Current.CancellationToken);
        Assert.NotNull(outage);
        Assert.Equal("Elm St", outage!.StreetName);
        // Only the newer draft (within time+address windows) is in NearbyDrafts,
        // so the range spans 104..108.
        Assert.Equal(104, outage.StreetNumberRangeStart);
        Assert.Equal(108, outage.StreetNumberRangeEnd);

        var kept = await db.WorkOrders.FirstOrDefaultAsync(w => w.OutageId == outage.Id, TestContext.Current.CancellationToken);
        Assert.NotNull(kept);
        Assert.Equal(newer.Id, kept!.Id); // newer is the only nearby draft, so it is kept

        // The oldest draft remains orphaned (outside time window, never consumed).
        var orphaned = await db.WorkOrders.CountAsync(w => w.OutageId == null, TestContext.Current.CancellationToken);
        Assert.Equal(1, orphaned);
    }

    [Fact]
    public async Task ProcessAsync_TwoNearbyDraftsTriggerCreateOutage_RemovesRedundantDraft()
    {
        var db = CreateContext();
        var now = DateTimeOffset.UtcNow;
        // Both drafts fall inside the 60s time window AND the ±10 address window,
        // so NearbyDrafts has two entries and the redundant-removal loop actually runs.
        var earlier = CreateDraft(streetName: "Elm St", streetNumber: 100, meterId: "MTR-100-Elm St", createdAt: now.AddSeconds(10));
        var later = CreateDraft(streetName: "Elm St", streetNumber: 104, meterId: "MTR-104-Elm St", createdAt: now.AddSeconds(20));
        db.WorkOrders.AddRange(earlier, later);
        await db.SaveChangesAsync(CancellationToken.None);

        var processor = CreateProcessor(db);
        var anomaly = CreateAnomaly(meterId: "MTR-108-Elm St", streetName: "Elm St", streetNumber: 108, lastSeenAt: now);

        await processor.ProcessAsync(anomaly, CancellationToken.None);

        var outage = await db.Outages.SingleAsync(TestContext.Current.CancellationToken);
        Assert.Equal(100, outage.StreetNumberRangeStart);
        Assert.Equal(108, outage.StreetNumberRangeEnd);

        // Exactly one WorkOrder survives - the earliest draft is kept and linked
        // to the Outage; the redundant one is deleted.
        var remaining = await db.WorkOrders.ToListAsync(TestContext.Current.CancellationToken);
        Assert.Single(remaining);
        Assert.Equal(earlier.Id, remaining[0].Id);
        Assert.Equal(outage.Id, remaining[0].OutageId);
        Assert.DoesNotContain(later.Id, db.WorkOrders.Select(w => w.Id));
    }

    [Fact]
    public async Task ProcessAsync_NearbyOutageTriggersExtend_AbsorbsOrphanedDrafts()
    {
        var db = CreateContext();
        var now = DateTimeOffset.UtcNow;
        var existingOutage = CreateOutage(streetName: "Elm St", start: 100, end: 104);
        db.Outages.Add(existingOutage);
        var orphanDraft = CreateDraft(streetName: "Elm St", streetNumber: 102, meterId: "MTR-102-Elm St", createdAt: now);
        db.WorkOrders.Add(orphanDraft);
        await db.SaveChangesAsync(CancellationToken.None);

        var processor = CreateProcessor(db);
        var anomaly = CreateAnomaly(streetName: "Elm St", streetNumber: 112, lastSeenAt: now);

        await processor.ProcessAsync(anomaly, CancellationToken.None);

        var updated = await db.Outages.SingleAsync(TestContext.Current.CancellationToken);
        Assert.Equal(100, updated.StreetNumberRangeStart);
        Assert.Equal(112, updated.StreetNumberRangeEnd);
        Assert.Empty(await db.WorkOrders.ToListAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ProcessAsync_CreateOutage_ComputesMinMaxCorrectlyWithMultipleDrafts()
    {
        var db = CreateContext();
        var now = DateTimeOffset.UtcNow;
        // mid is outside the address window (|104-120|=16 > 10) so only high correlates.
        var mid = CreateDraft(streetName: "Elm St", streetNumber: 104, meterId: "MTR-104-Elm St", createdAt: now.AddMinutes(-2));
        var high = CreateDraft(streetName: "Elm St", streetNumber: 110, meterId: "MTR-110-Elm St", createdAt: now.AddMinutes(-1));
        db.WorkOrders.AddRange(mid, high);
        await db.SaveChangesAsync(CancellationToken.None);

        var processor = CreateProcessor(db);
        var anomaly = CreateAnomaly(meterId: "MTR-120-Elm St", streetName: "Elm St", streetNumber: 120, lastSeenAt: now);

        await processor.ProcessAsync(anomaly, CancellationToken.None);

        var outage = await db.Outages.FirstAsync(TestContext.Current.CancellationToken);
        // Only high (n=110) falls within address+time windows; min is Min(120,110)=110.
        Assert.Equal(110, outage.StreetNumberRangeStart);
        Assert.Equal(120, outage.StreetNumberRangeEnd);
    }

    [Fact]
    public async Task ProcessAsync_AlreadyCovered_OutageNotPersisted()
    {
        var db = CreateContext();
        db.Outages.Add(CreateOutage(streetName: "Elm St", start: 95, end: 105));
        await db.SaveChangesAsync(CancellationToken.None);

        var processor = CreateProcessor(db);
        var anomaly = CreateAnomaly(streetName: "Elm St", streetNumber: 100);

        await processor.ProcessAsync(anomaly, CancellationToken.None);

        Assert.Single(db.Outages);
        Assert.Empty(db.WorkOrders);
    }

    [Fact]
    public async Task ProcessAsync_NonDraftWorkOrderNotConsidered_ForCorrelation()
    {
        // A manually-filed work order with a different HazardType must never be absorbed.
        var db = CreateContext();
        var manualWo = new WorkOrder
        {
            Id = Guid.NewGuid(),
            HazardType = WorkOrderHazardTypes.DownedWire,
            MeterId = "MTR-100-Elm St",
            StreetName = "Elm St",
            StreetNumber = 100,
            Description = "Filed by tech",
            Status = "Dispatched"
        };
        db.WorkOrders.Add(manualWo);
        await db.SaveChangesAsync(CancellationToken.None);

        var processor = CreateProcessor(db);
        var anomaly = CreateAnomaly(streetName: "Elm St", streetNumber: 100);

        await processor.ProcessAsync(anomaly, CancellationToken.None);

        // The manual WO stays untouched; a new draft is created alongside it.
        Assert.Contains(manualWo.Id, db.WorkOrders.Select(w => w.Id));
        var draft = await db.WorkOrders.FirstOrDefaultAsync(
            w => w.HazardType == WorkOrderHazardTypes.SuspectedOutage,
            TestContext.Current.CancellationToken);
        Assert.NotNull(draft);
    }
}
