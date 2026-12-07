using Microsoft.Extensions.Options;

namespace GridPulse.GridOperations.Tests;

public sealed class OutageCorrelatorTests
{
    private static OutageCorrelator CreateCorrelator(int addressWindow = 10, int timeWindowSeconds = 60) =>
        new(Options.Create(new GridOperationsOptions
        {
            CorrelationAddressWindow = addressWindow,
            CorrelationTimeWindowSeconds = timeWindowSeconds
        }));

    private static DetectedAnomaly CreateAnomaly(string meterId = "MTR-100-Elm St", string streetName = "Elm St", int streetNumber = 100, DateTimeOffset? lastSeenAt = null) =>
        new(meterId, "acct-1", streetName, streetNumber, lastSeenAt ?? DateTimeOffset.UtcNow);

    private static WorkOrder CreateDraft(string meterId, string streetName, int streetNumber, DateTimeOffset createdAt) => new()
    {
        Id = Guid.NewGuid(),
        HazardType = WorkOrderHazardTypes.SuspectedOutage,
        MeterId = meterId,
        StreetName = streetName,
        StreetNumber = streetNumber,
        Description = "Auto-detected",
        Status = "Reported",
        CreatedAt = createdAt,
        UpdatedAt = createdAt
    };

    [Fact]
    public void Correlate_NoExistingState_ReturnsCreateDraft()
    {
        var correlator = CreateCorrelator();
        var result = correlator.Correlate(CreateAnomaly(), [], []);

        Assert.Equal(CorrelationOutcome.CreateDraft, result.Outcome);
    }

    [Fact]
    public void Correlate_ExistingDraftForSameMeter_ReturnsAlreadyCovered()
    {
        var correlator = CreateCorrelator();
        var anomaly = CreateAnomaly(meterId: "MTR-100-Elm St");
        var existingDraft = CreateDraft("MTR-100-Elm St", "Elm St", 100, DateTimeOffset.UtcNow);

        var result = correlator.Correlate(anomaly, [], [existingDraft]);

        Assert.Equal(CorrelationOutcome.AlreadyCovered, result.Outcome);
    }

    [Fact]
    public void Correlate_ExistingOutageCoversStreetNumber_ReturnsAlreadyCovered()
    {
        var correlator = CreateCorrelator();
        var anomaly = CreateAnomaly(streetNumber: 104);
        var outage = new Outage
        {
            Id = Guid.NewGuid(),
            StreetName = "Elm St",
            StreetNumberRangeStart = 100,
            StreetNumberRangeEnd = 106,
            DetectedAt = DateTimeOffset.UtcNow,
            Status = "Suspected"
        };

        var result = correlator.Correlate(anomaly, [outage], []);

        Assert.Equal(CorrelationOutcome.AlreadyCovered, result.Outcome);
    }

    [Fact]
    public void Correlate_NearbyDraftWithinWindow_ReturnsCreateOutage()
    {
        var correlator = CreateCorrelator(addressWindow: 10, timeWindowSeconds: 60);
        var now = DateTimeOffset.UtcNow;
        var existingDraft = CreateDraft("MTR-100-Elm St", "Elm St", 100, now);
        var anomaly = CreateAnomaly(meterId: "MTR-104-Elm St", streetNumber: 104, lastSeenAt: now.AddSeconds(10));

        var result = correlator.Correlate(anomaly, [], [existingDraft]);

        Assert.Equal(CorrelationOutcome.CreateOutage, result.Outcome);
        Assert.Contains(existingDraft, result.NearbyDrafts!);
    }

    [Fact]
    public void Correlate_NearbyOutageWithinWindow_ReturnsExtendOutage()
    {
        var correlator = CreateCorrelator(addressWindow: 10, timeWindowSeconds: 60);
        var outage = new Outage
        {
            Id = Guid.NewGuid(),
            StreetName = "Elm St",
            StreetNumberRangeStart = 100,
            StreetNumberRangeEnd = 104,
            DetectedAt = DateTimeOffset.UtcNow,
            Status = "Suspected"
        };
        var anomaly = CreateAnomaly(meterId: "MTR-108-Elm St", streetNumber: 108);

        var result = correlator.Correlate(anomaly, [outage], []);

        Assert.Equal(CorrelationOutcome.ExtendOutage, result.Outcome);
        Assert.Same(outage, result.Outage);
    }

    [Fact]
    public void Correlate_NearbyOutageWithOrphanedDraftInWidenedRange_AbsorbsTheOrphan()
    {
        var correlator = CreateCorrelator(addressWindow: 10, timeWindowSeconds: 60);
        var now = DateTimeOffset.UtcNow;
        var outage = new Outage
        {
            Id = Guid.NewGuid(),
            StreetName = "Elm St",
            StreetNumberRangeStart = 100,
            StreetNumberRangeEnd = 108,
            DetectedAt = now,
            Status = "Suspected"
        };
        var orphanedDraft = CreateDraft("MTR-104-Elm St", "Elm St", 104, now);
        var anomaly = CreateAnomaly(meterId: "MTR-112-Elm St", streetNumber: 112, lastSeenAt: now);

        var result = correlator.Correlate(anomaly, [outage], [orphanedDraft]);

        Assert.Equal(CorrelationOutcome.ExtendOutage, result.Outcome);
        Assert.Contains(orphanedDraft, result.NearbyDrafts!);
    }

    [Fact]
    public void Correlate_DraftOutsideAddressWindow_ReturnsCreateDraft()
    {
        var correlator = CreateCorrelator(addressWindow: 10, timeWindowSeconds: 60);
        var now = DateTimeOffset.UtcNow;
        var existingDraft = CreateDraft("MTR-100-Elm St", "Elm St", 100, now);
        var anomaly = CreateAnomaly(meterId: "MTR-200-Elm St", streetNumber: 200, lastSeenAt: now);

        var result = correlator.Correlate(anomaly, [], [existingDraft]);

        Assert.Equal(CorrelationOutcome.CreateDraft, result.Outcome);
    }

    [Fact]
    public void Correlate_DraftOutsideTimeWindow_ReturnsCreateDraft()
    {
        var correlator = CreateCorrelator(addressWindow: 10, timeWindowSeconds: 60);
        var now = DateTimeOffset.UtcNow;
        var existingDraft = CreateDraft("MTR-100-Elm St", "Elm St", 100, now.AddMinutes(-10));
        var anomaly = CreateAnomaly(meterId: "MTR-104-Elm St", streetNumber: 104, lastSeenAt: now);

        var result = correlator.Correlate(anomaly, [], [existingDraft]);

        Assert.Equal(CorrelationOutcome.CreateDraft, result.Outcome);
    }

    [Fact]
    public void Correlate_DraftOnDifferentStreet_ReturnsCreateDraft()
    {
        var correlator = CreateCorrelator();
        var now = DateTimeOffset.UtcNow;
        var existingDraft = CreateDraft("MTR-100-Elm St", "Elm St", 100, now);
        var anomaly = CreateAnomaly(meterId: "MTR-102-Oak St", streetName: "Oak St", streetNumber: 102, lastSeenAt: now);

        var result = correlator.Correlate(anomaly, [], [existingDraft]);

        Assert.Equal(CorrelationOutcome.CreateDraft, result.Outcome);
    }

    // The `w.StreetNumber is not null` guard in the nearby-draft filter. WorkOrder.StreetNumber is nullable -
    // a draft filed from a work order without a resolved address has nothing to measure a distance against -
    // and comparing one anyway would dereference the nullable int inside Math.Abs. The guard has to keep such
    // a draft out of the correlation rather than crash it, and it must not be rescued by the meter check
    // either, so the draft carries a different meter id from the anomaly.
    [Fact]
    public void Correlate_DraftWithNullStreetNumber_IsNeitherNearbyNorCovered()
    {
        var correlator = CreateCorrelator(addressWindow: 10, timeWindowSeconds: 60);
        var now = DateTimeOffset.UtcNow;
        var incompleteDraft = new WorkOrder
        {
            Id = Guid.NewGuid(),
            HazardType = WorkOrderHazardTypes.SuspectedOutage,
            MeterId = "MTR-NOADDRESS-Elm St",
            StreetName = "Elm St",
            StreetNumber = null,
            Description = "Filed without a resolved address",
            Status = "Reported",
            CreatedAt = now,
            UpdatedAt = now
        };
        var anomaly = CreateAnomaly(meterId: "MTR-102-Elm St", streetNumber: 102, lastSeenAt: now);

        var result = correlator.Correlate(anomaly, [], [incompleteDraft]);

        Assert.Equal(CorrelationOutcome.CreateDraft, result.Outcome);
        Assert.Null(result.NearbyDrafts);
    }

    // The address window is inclusive and symmetric: Math.Abs(draft - anomaly) <= addressWindow. Testing the
    // exact distance and the distance one past it, on each side of the anomaly, is what separates an inclusive
    // <= from a < and shows the comparison is on the distance rather than on draft.StreetNumber alone. The
    // draft meter id is deliberately unrelated to the anomaly's so the result comes from the window, not from
    // the same-meter dedup that runs before it.
    [Theory]
    [InlineData(-10, true)]
    [InlineData(10, true)]
    [InlineData(-11, false)]
    [InlineData(11, false)]
    public void Correlate_DraftDistanceAgainstAddressWindow_IsNearbyOnlyWithinIt(int streetOffset, bool expectNearby)
    {
        var correlator = CreateCorrelator(addressWindow: 10, timeWindowSeconds: 60);
        var now = DateTimeOffset.UtcNow;
        var existingDraft = CreateDraft("MTR-DRAFT-Elm St", "Elm St", 100 + streetOffset, now);
        var anomaly = CreateAnomaly(meterId: "MTR-100-Elm St", streetNumber: 100, lastSeenAt: now);

        var result = correlator.Correlate(anomaly, [], [existingDraft]);

        if (expectNearby)
        {
            Assert.Equal(CorrelationOutcome.CreateOutage, result.Outcome);
            Assert.Contains(existingDraft, result.NearbyDrafts!);
        }
        else
        {
            Assert.Equal(CorrelationOutcome.CreateDraft, result.Outcome);
        }
    }

    // Same for the time window, and in both directions on the clock. draft.CreatedAt - anomaly.LastSeenAt is
    // negative whenever the draft predates the anomaly, which is the normal case in production - so the
    // Math.Abs is what makes a six-month-old... a 60-second-old draft count, and the negative rows here are
    // what prove the comparison is on the elapsed gap rather than on a signed subtraction. 61 seconds on
    // either side is rejected.
    [Theory]
    [InlineData(0, true)]
    [InlineData(-60, true)]
    [InlineData(60, true)]
    [InlineData(-61, false)]
    [InlineData(61, false)]
    public void Correlate_DraftTimeGapAgainstTimeWindow_IsNearbyOnlyWithinIt(int secondsOffset, bool expectNearby)
    {
        var correlator = CreateCorrelator(addressWindow: 10, timeWindowSeconds: 60);
        var lastSeenAt = DateTimeOffset.UtcNow;
        var existingDraft = CreateDraft("MTR-DRAFT-Elm St", "Elm St", 100, lastSeenAt.AddSeconds(secondsOffset));
        var anomaly = CreateAnomaly(meterId: "MTR-100-Elm St", streetNumber: 100, lastSeenAt: lastSeenAt);

        var result = correlator.Correlate(anomaly, [], [existingDraft]);

        if (expectNearby)
        {
            Assert.Equal(CorrelationOutcome.CreateOutage, result.Outcome);
            Assert.Contains(existingDraft, result.NearbyDrafts!);
        }
        else
        {
            Assert.Equal(CorrelationOutcome.CreateDraft, result.Outcome);
        }
    }

    // The exact edges of "covered": anomaly.StreetNumber >= RangeStart && <= RangeEnd. A house number sitting
    // on either boundary is already inside the incident, so the correlator must stop there instead of
    // extending an outage that already reaches it.
    [Theory]
    [InlineData(100)]
    [InlineData(104)]
    public void Correlate_AnomalyOnExactEdgeOfOutageRange_IsAlreadyCovered(int streetNumber)
    {
        var correlator = CreateCorrelator();
        var outage = new Outage
        {
            Id = Guid.NewGuid(),
            StreetName = "Elm St",
            StreetNumberRangeStart = 100,
            StreetNumberRangeEnd = 104,
            DetectedAt = DateTimeOffset.UtcNow,
            Status = "Suspected"
        };
        var anomaly = CreateAnomaly(meterId: $"MTR-{streetNumber}-Elm St", streetNumber: streetNumber);

        var result = correlator.Correlate(anomaly, [outage], []);

        Assert.Equal(CorrelationOutcome.AlreadyCovered, result.Outcome);
    }

    // One house number outside that range, and the widened window picks it up instead: RangeStart - 10 and
    // RangeEnd + 10 are inclusive too, so 99 and 105 grow the incident rather than starting a new one. The
    // same outage object is handed back because the processor mutates its range in place.
    [Theory]
    [InlineData(99)]
    [InlineData(105)]
    public void Correlate_AnomalyOnePastOutageRange_ExtendsThatOutage(int streetNumber)
    {
        var correlator = CreateCorrelator(addressWindow: 10, timeWindowSeconds: 60);
        var outage = new Outage
        {
            Id = Guid.NewGuid(),
            StreetName = "Elm St",
            StreetNumberRangeStart = 100,
            StreetNumberRangeEnd = 104,
            DetectedAt = DateTimeOffset.UtcNow,
            Status = "Suspected"
        };
        var anomaly = CreateAnomaly(meterId: $"MTR-{streetNumber}-Elm St", streetNumber: streetNumber);

        var result = correlator.Correlate(anomaly, [outage], []);

        Assert.Equal(CorrelationOutcome.ExtendOutage, result.Outcome);
        Assert.Same(outage, result.Outage);
    }

    // And one past the widened window on each side, where the margin stops: 89 and 115 are 11 house numbers
    // out, so nothing existing is close enough and the anomaly starts its own draft.
    [Theory]
    [InlineData(89)]
    [InlineData(115)]
    public void Correlate_AnomalyPastWidenedOutageWindow_ReturnsCreateDraft(int streetNumber)
    {
        var correlator = CreateCorrelator(addressWindow: 10, timeWindowSeconds: 60);
        var outage = new Outage
        {
            Id = Guid.NewGuid(),
            StreetName = "Elm St",
            StreetNumberRangeStart = 100,
            StreetNumberRangeEnd = 104,
            DetectedAt = DateTimeOffset.UtcNow,
            Status = "Suspected"
        };
        var anomaly = CreateAnomaly(meterId: $"MTR-{streetNumber}-Elm St", streetNumber: streetNumber);

        var result = correlator.Correlate(anomaly, [outage], []);

        Assert.Equal(CorrelationOutcome.CreateDraft, result.Outcome);
    }
}
